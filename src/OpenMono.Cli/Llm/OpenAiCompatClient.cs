using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenMono.Config;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Llm;

public sealed class OpenAiCompatClient : ILlmClient, IDisposable
{
    private readonly HttpClient _http;
    private readonly string _endpoint;
    private const int MaxRetries = 3;

    private static SemaphoreSlim? _requestGate;
    private static int _gateCapacity;
    private static readonly object _gateInitLock = new();
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(16),
    ];

    private static readonly Regex QwenFunctionRegex = new(
        @"<function=(\w+)>(.*?)</function>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex QwenParamRegex = new(
        @"<parameter=(\w+)>\s*(.*?)\s*</parameter>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    public string? ApiKey { get; init; }
    public Action<string>? OnDebug { get; set; }
    public Action<string>? OnModelReported { get; set; }
    private string? _reportedModel;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _rejectedEffortModels = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _model;

    public OpenAiCompatClient(LlmConfig config)
        : this(config, new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
    {
    }

    /// <summary>Test seam: supply the message handler (e.g. a canned-response handler).</summary>
    internal OpenAiCompatClient(LlmConfig config, HttpMessageHandler handler)
        : this(config, new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) })
    {
    }

    /// <summary>Test seam: supply the HttpClient (e.g. with a canned-response handler).</summary>
    internal OpenAiCompatClient(LlmConfig config, HttpClient http)
    {
        _endpoint = LoopbackAlias.Apply(config.Endpoint);
        _model = config.Model;
        _http = http;
        EnsureRequestGate(config.MaxConcurrentRequests);
    }

    private static SemaphoreSlim EnsureRequestGate(int requested)
    {
        var capacity = Math.Max(1, requested);
        if (_requestGate is { } existing && _gateCapacity == capacity)
            return existing;
        lock (_gateInitLock)
        {
            if (_requestGate is null || _gateCapacity != capacity)
            {
                _requestGate?.Dispose();
                _requestGate = new SemaphoreSlim(capacity, capacity);
                _gateCapacity = capacity;
            }
            return _requestGate;
        }
    }

    public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
        IReadOnlyList<Message> messages,
        JsonElement? tools,
        LlmOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var gate = _requestGate!;
        await gate.WaitAsync(ct);
        try
        {
        var lastException = default(Exception);
        TimeSpan? pendingRetryAfter = null;
        var retryDelay = TimeSpan.Zero;
        // Vision recovery: an inference server without a vision encoder answers
        // image requests with HTTP 400. On the first such rejection we strip
        // image parts from the request and retry once, transparently — the
        // text-only fallback beats a dead turn.
        IReadOnlyList<Message> requestMessages = messages;
        var visionStripped = false;
        var reasoningEffortStripped = false;
        var visionStripRequested = false;
        var reasoningStripRequested = false;

        var sentOnce = false;
        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            if (sentOnce && options.BeforeRetry is { } beforeRetry)
            {
                try { await beforeRetry(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { Log.Debug($"[LLM] before-retry hook failed ({ex.GetType().Name})"); }
            }
            sentOnce = true;

            HttpResponseMessage? response = null;
            var yieldedToCaller = false;
            string? retryableStreamError = null;
            ct.ThrowIfCancellationRequested();

            if (attempt > 0)
            {
                retryDelay = RetryPolicy.NextDelay(attempt, pendingRetryAfter, Random.Shared.NextDouble());
                await Task.Delay(retryDelay, ct);
            }

            var resolvedModel = string.IsNullOrEmpty(options.Model) ? _model : options.Model;

            // The server told us (/props modalities.vision) that this model can't take
            // images: don't send image parts at all — swap each for a short text note.
            if (ModelVision.Get(_endpoint, resolvedModel) == VisionState.No && ContainsImageParts(requestMessages))
            {
                var dropped = ModelVision.CountImages(requestMessages);
                requestMessages = StripImageParts(requestMessages);
                Log.Warn($"[OMA_VISION] {_endpoint} reports no vision for {resolvedModel}: {dropped} image(s) replaced by a text note");
                if (options.OnImagesDropped is { } onDropped) await onDropped(dropped, false);
            }

            var omitEffort = reasoningEffortStripped;
            var requestBody = BuildRequestBody(requestMessages, tools, options, _model, omitEffort);
            var requestJson = JsonSerializer.Serialize(requestBody, JsonOptions.Default);
            if (!omitEffort)
            {
                var sentEffort = SentEffort(requestJson);
                if (_rejectedEffortModels.ContainsKey($"{resolvedModel}|{sentEffort}"))
                {
                    requestBody = BuildRequestBody(requestMessages, tools, options, _model, true);
                    requestJson = JsonSerializer.Serialize(requestBody, JsonOptions.Default);
                }
            }

            if (attempt == 0)
            {
                var toolCount = tools?.ValueKind == JsonValueKind.Array ? tools.Value.GetArrayLength() : 0;
                OnDebug?.Invoke($"[LLM] POST {_endpoint}/v1/chat/completions");
                OnDebug?.Invoke($"[LLM] Model: {resolvedModel} | Messages: {messages.Count} | Tools: {toolCount} | MaxTokens: {options.MaxTokens}");
                Log.Debug($"LLM request: model={resolvedModel} messages={messages.Count} tools={toolCount} endpoint={_endpoint}");

            }
            else
            {
                OnDebug?.Invoke($"[LLM] Retry {attempt}/{MaxRetries} after {retryDelay.TotalSeconds:F1}s");
                Log.Warn($"LLM retry {attempt}/{MaxRetries} after {retryDelay.TotalSeconds:F1}s");
            }

            var content = new StringContent(requestJson, Encoding.UTF8, "application/json");

            var request = new HttpRequestMessage(HttpMethod.Post, $"{_endpoint}/v1/chat/completions")
            {
                Content = content,
            };

            if (ApiKey is not null)
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiKey);

            try
            {
                response = await _http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, ct);

                // Recoveries come first: image input on a server without vision (HTTP 500 from
                // llama-server without mmproj, 400 elsewhere) and a rejected reasoning_effort
                // (400) are fixed by changing the request, not by the generic 4xx/overflow
                // rules below, which would end the request.
                // llama-server without --mmproj answers image input with HTTP 500
                // ("image input is not supported ... provide the mmproj"); other
                // servers use 400. Either way it is permanent, not transient: record it,
                // swap the images for a text note and retry exactly once.
                if (response.StatusCode is System.Net.HttpStatusCode.InternalServerError
                        or System.Net.HttpStatusCode.BadRequest
                    && !visionStripped && ContainsImageParts(requestMessages))
                {
                    var bodyVision = await response.Content.ReadAsStringAsync(ct);
                    if (IsVisionUnsupportedError(bodyVision))
                    {
                        visionStripped = true;
                        var dropped = ModelVision.CountImages(requestMessages);
                        ModelVision.MarkUnsupported(_endpoint, resolvedModel);
                        requestMessages = StripImageParts(requestMessages);
                        Log.Warn($"[OMA_VISION] Server rejected image input (HTTP {(int)response.StatusCode}): {Truncate(bodyVision, 200)} — images replaced by a text note, retrying once");
                        OnDebug?.Invoke("[LLM] \u26a0 This model/server has no vision support \u2014 images replaced by a text note, retrying");
                        if (options.OnImagesDropped is { } onDropped) await onDropped(dropped, true);
                        response.Dispose();
                        response = null;
                        attempt--; // recovery, not a retry — does not burn a retry slot
                        continue;
                    }
                    response.Content = new StringContent(bodyVision, Encoding.UTF8, "application/json");
                }

                if (response.StatusCode == System.Net.HttpStatusCode.BadRequest && !reasoningEffortStripped
                    && requestJson.Contains("\"reasoning_effort\"", StringComparison.Ordinal))
                {
                    var body400r = await response.Content.ReadAsStringAsync(ct);
                    if (IsReasoningEffortRejected(body400r))
                    {
                        reasoningEffortStripped = true;
                        _rejectedEffortModels[$"{resolvedModel}|{SentEffort(requestJson)}"] = 0;
                        Log.Warn($"[OMA_REASONING] Server rejected reasoning_effort (HTTP 400): {Truncate(body400r, 200)} — retrying without it");
                        OnDebug?.Invoke("[LLM] \u26a0 The server rejected the reasoning level \u2014 retrying without reasoning_effort");
                        response.Dispose();
                        response = null;
                        attempt--; // recovery, not a retry
                        continue;
                    }
                    response.Content = new StringContent(body400r, Encoding.UTF8, "application/json");
                }

                if (!response.IsSuccessStatusCode)
                {
                    var status = (int)response.StatusCode;
                    var body = await response.Content.ReadAsStringAsync(ct);
                    if (ContextOverflowException.IsOverflowResponse(body, status))
                    {
                        Log.Warn($"[Overflow] Provider rejected request as context overflow (HTTP {status}): {Truncate(body, 200)}");
                        response.Dispose();
                        throw new ContextOverflowException(body.Length > 300 ? body[..300] : body);
                    }

                    // A 4xx (other than 408 timeout / 429 rate limit) is the request's fault —
                    // sending the same request again cannot succeed.
                    if (status is >= 400 and < 500 and not 408 and not 429)
                    {
                        Log.Warn($"[LLM] HTTP {status} — not retried: {Truncate(body, 200)}");
                        response.Dispose();
                        response = null;
                        throw new NonRetryableHttpException(status, body);
                    }
                    response.Content = new StringContent(body, Encoding.UTF8, "application/json");
                }

                if (IsRetryableStatus(response.StatusCode))
                {
                    lastException = new HttpRequestException(
                        $"HTTP {(int)response.StatusCode} {response.StatusCode}",
                        inner: null, response.StatusCode);
                    pendingRetryAfter = RetryPolicy.ParseRetryAfter(response);
                    response.Dispose();
                    response = null;
                    continue;
                }

                response.EnsureSuccessStatusCode();
            }
            catch (HttpRequestException ex) when (attempt < MaxRetries && ex is not NonRetryableHttpException)
            {
                lastException = ex;
                pendingRetryAfter = null;
                response?.Dispose();
                response = null;
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested && attempt < MaxRetries)
            {

                lastException = ex;
                pendingRetryAfter = null;
                response?.Dispose();
                response = null;
            }

            if (response is null)
                continue;

            var streamStarted = System.Diagnostics.Stopwatch.StartNew();
            var chunkCount = 0;
            var streamResetRetry = false;
            var sawDone = false;

            using (response)
            {
            Stream stream;
            try
            {
                stream = await response.Content.ReadAsStreamAsync(ct);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException && !ct.IsCancellationRequested)
            {
                // Reset before the body was even opened — nothing yielded, safe to retry.
                Log.Warn($"[OMA_STREAM_RESET] Stream reset before body — retryable: {ex.Message}");
                lastException = ex;
                pendingRetryAfter = null;
                continue;
            }
            using var reader = new StreamReader(stream);

            var toolCalls = new Dictionary<int, ToolCallAccumulator>();
            var malformedChunks = 0;
            var fullText = new StringBuilder();
            var suppressText = false;
            var outputTruncated = false;

            string? line;
            while (true)
            {
                try
                {
                    line = await reader.ReadLineAsync(ct);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException && !ct.IsCancellationRequested)
                {
                    // Mid-stream connection reset (IOException / HttpIOException /
                    // HttpRequestException). Once output has reached the caller, silently
                    // re-issuing the request could duplicate tool calls already dispatched
                    // from the partial stream — surface a distinct, non-retried failure.
                    if (yieldedToCaller)
                    {
                        Log.Warn($"[OMA_STREAM_RESET] Stream reset after partial output — NOT retrying (would duplicate tool calls): {ex.Message}");
                        OnDebug?.Invoke("[LLM] Stream reset after partial output — throwing LlmStreamResetException");
                        throw new LlmStreamResetException(
                            $"Connection reset while streaming after partial output: {ex.Message}",
                            partialOutputReceived: true, inner: ex);
                    }

                    // Nothing yielded yet — identical to a failed POST: retryable, capped by MaxRetries.
                    Log.Warn($"[OMA_STREAM_RESET] Stream reset before any output — retryable: {ex.Message}");
                    OnDebug?.Invoke("[LLM] Stream reset before first chunk — retrying");
                    lastException = ex;
                    pendingRetryAfter = null;
                    streamResetRetry = true;
                    break;
                }

                if (line is null) break;
                ct.ThrowIfCancellationRequested();

                if (string.IsNullOrEmpty(line)) continue;
                if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;

                var data = line["data: ".Length..];
                if (data == "[DONE]")
                {
                    sawDone = true;
                    foreach (var tc in toolCalls.Values.Where(t => t.IsComplete))
                    {
                        var decision = DecideToolCall(tc.Name, tc.Arguments.ToString(), outputTruncated);

                        if (decision.Disposition == ToolCallDisposition.Report)
                        {
                            // Not valid JSON: do NOT execute it and do NOT store it as an
                            // executable tool call (broken JSON in history 400s the next
                            // request). Report it explicitly so the loop/user sees which
                            // named call was truncated mid-arguments.
                            outputTruncated = true;
                            OnDebug?.Invoke($"[SSE] tool_call TRUNCATED (invalid JSON): {tc.Name}");
                            Log.Warn($"[OMA_TOOLCALL] Truncated tool call (invalid JSON): {tc.Name} args_len={decision.ArgsLength}");
                            yield return new StreamChunk
                            {
                                TruncatedToolCall = new TruncatedToolCallInfo(decision.Name, decision.ArgsLength),
                            };
                            continue;
                        }

                        var args = decision.Arguments!;
                        OnDebug?.Invoke($"[SSE] tool_call: {tc.Name} {{ {args[..Math.Min(100, args.Length)]} }}");
                        Log.Info($"[OMA_TOOLCALL] LLM generated tool call: id={tc.Id} {tc.Name} args={SecretScanner.Redact(args[..Math.Min(200, args.Length)])}");

                        yield return new StreamChunk
                        {
                            ToolCallDelta = new ToolCall
                            {
                                Id = tc.Id,
                                Name = tc.Name,
                                Arguments = args,
                            }
                        };
                    }

                    var elapsed = streamStarted.Elapsed;
                    OnDebug?.Invoke($"[LLM] Stream complete — {chunkCount} chunks in {elapsed.TotalSeconds:F1}s");
                    Log.Info($"[OMA_LLM] Stream complete: chunks={chunkCount} tool_calls={toolCalls.Count} elapsed={elapsed.TotalSeconds:F1}s");

                    if (toolCalls.Count == 0 && suppressText)
                    {
                        var idx = 0;
                        foreach (Match m in QwenFunctionRegex.Matches(fullText.ToString()))
                        {
                            var name = m.Groups[1].Value;
                            var body = m.Groups[2].Value;
                            var args = new Dictionary<string, string>();
                            foreach (Match p in QwenParamRegex.Matches(body))
                                args[p.Groups[1].Value] = p.Groups[2].Value.Trim();

                            yield return new StreamChunk
                            {
                                ToolCallDelta = new ToolCall
                                {
                                    Id = $"call_xml_{idx++}",
                                    Name = name,
                                    Arguments = JsonSerializer.Serialize(args),
                                }
                            };
                        }
                    }

                    if (outputTruncated)
                        Log.Warn("[OMA_LLM] Output truncated at max_tokens — tool calls with broken arguments were reported, not executed");

                    yield return new StreamChunk { IsComplete = true, OutputTruncated = outputTruncated };
                    yield break;
                }

                JsonDocument? doc;
                try
                {
                    doc = JsonDocument.Parse(data);
                }
                catch (JsonException)
                {
                    malformedChunks++;
                    if (malformedChunks > 50)
                        throw new InvalidOperationException(
                            $"Too many malformed SSE chunks ({malformedChunks}). Stream is corrupt.");
                    continue;
                }

                using (doc)
                {
                    var root = doc.RootElement;

                    if (root.TryGetProperty("error", out var errorEl))
                    {
                        var errorMsg = errorEl.TryGetProperty("message", out var msgEl)
                            ? msgEl.GetString() : "Unknown API error";

                        if (ContextOverflowException.IsOverflow(errorMsg)
                            || ContextOverflowException.IsOverflowResponse(errorEl.GetRawText(), 0))
                        {
                            Log.Warn($"[Overflow] Provider reported context overflow mid-stream: {Truncate(errorMsg, 200)}");
                            throw new ContextOverflowException(errorMsg ?? "context overflow");
                        }

                        if (!yieldedToCaller && !visionStripped &&
                            ContainsImageParts(requestMessages) && IsVisionUnsupportedError(errorMsg))
                        {
                            visionStripped = true;
                            visionStripRequested = true;
                            var droppedMid = ModelVision.CountImages(requestMessages);
                            ModelVision.MarkUnsupported(_endpoint, resolvedModel);
                            requestMessages = StripImageParts(requestMessages);
                            if (options.OnImagesDropped is { } onDroppedMid) await onDroppedMid(droppedMid, true);
                            Log.Warn($"[OMA_VISION] Server rejected image input mid-stream: {Truncate(errorMsg, 200)} — retrying without images");
                            OnDebug?.Invoke("[LLM] \u26a0 This model/server has no vision support \u2014 images removed from the request, retrying text-only");
                            break;
                        }

                        if (!yieldedToCaller && !reasoningEffortStripped && IsReasoningEffortRejected(errorMsg))
                        {
                            reasoningEffortStripped = true;
                            reasoningStripRequested = true;
                            _rejectedEffortModels[$"{resolvedModel}|{SentEffort(requestJson)}"] = 0;
                            Log.Warn($"[OMA_REASONING] Server rejected reasoning_effort mid-stream: {Truncate(errorMsg, 200)} — retrying without it");
                            OnDebug?.Invoke("[LLM] \u26a0 The server rejected the reasoning level \u2014 retrying without reasoning_effort");
                            break;
                        }

                        if (!yieldedToCaller && attempt < MaxRetries)
                        {
                            retryableStreamError = errorMsg;
                            break;
                        }

                        throw new HttpRequestException($"LLM API error: {errorMsg}");
                    }

                    chunkCount++;

                    if (root.TryGetProperty("model", out var modelEl) &&
                        modelEl.ValueKind == JsonValueKind.String &&
                        modelEl.GetString() is { Length: > 0 } reported &&
                        reported != _reportedModel)
                    {
                        _reportedModel = reported;
                        OnModelReported?.Invoke(reported);
                    }

                    UsageInfo? usage = null;
                    if (root.TryGetProperty("usage", out var usageEl) &&
                        usageEl.ValueKind == JsonValueKind.Object)
                    {
                        // llama.cpp appends a `timings` block to the same final chunk that carries `usage`.
                        // predicted_per_second = live generation rate; predicted_n/ms feed the rolling average.
                        int predictedN = 0; double predictedMs = 0, predictedPerSec = 0;
                        if (root.TryGetProperty("timings", out var tEl) && tEl.ValueKind == JsonValueKind.Object)
                        {
                            if (tEl.TryGetProperty("predicted_n", out var pn)) predictedN = pn.GetInt32();
                            if (tEl.TryGetProperty("predicted_ms", out var pms)) predictedMs = pms.GetDouble();
                            if (tEl.TryGetProperty("predicted_per_second", out var pps)) predictedPerSec = pps.GetDouble();
                        }
                        usage = new UsageInfo
                        {
                            PromptTokens = usageEl.TryGetProperty("prompt_tokens", out var pt) ? pt.GetInt32() : 0,
                            CompletionTokens = usageEl.TryGetProperty("completion_tokens", out var cpt) ? cpt.GetInt32() : 0,
                            CachedTokens = usageEl.TryGetProperty("prompt_tokens_details", out var ptd) && ptd.ValueKind == JsonValueKind.Object
                                && ptd.TryGetProperty("cached_tokens", out var ctdel) ? ctdel.GetInt32() : 0,
                            PredictedTokens = predictedN,
                            PredictedMs = predictedMs,
                            PredictedPerSecond = predictedPerSec,
                        };
                        var usageMsg = $"[SSE] usage: prompt={usage.PromptTokens} completion={usage.CompletionTokens} cached={usage.CachedTokens} total={usage.TotalTokens} gen_tps={usage.PredictedPerSecond:F1}";
                        OnDebug?.Invoke(usageMsg);
                        Log.Info(usageMsg);
                    }

                    if (!root.TryGetProperty("choices", out var choices)) continue;

                    foreach (var choice in choices.EnumerateArray())
                    {
                        if (!choice.TryGetProperty("delta", out var delta)) continue;

                        if (delta.TryGetProperty("reasoning_content", out var reasoningEl) &&
                            reasoningEl.ValueKind == JsonValueKind.String)
                        {
                            var thinking = reasoningEl.GetString();
                            if (!string.IsNullOrEmpty(thinking))
                            {
                                yieldedToCaller = true;
                                yield return new StreamChunk { ThinkingDelta = thinking };
                            }
                        }

                        if (delta.TryGetProperty("content", out var contentEl) &&
                            contentEl.ValueKind == JsonValueKind.String)
                        {
                            var text = contentEl.GetString();
                            if (!string.IsNullOrEmpty(text))
                            {
                                fullText.Append(text);
                                if (!suppressText)
                                {
                                    if (fullText.ToString().Contains("<function="))
                                        suppressText = true;
                                    else
                                    {
                                        yieldedToCaller = true;
                                        yield return new StreamChunk { TextDelta = text, Usage = usage };
                                    }
                                }
                            }
                        }

                        if (delta.TryGetProperty("tool_calls", out var toolCallsEl))
                        {
                            foreach (var tc in toolCallsEl.EnumerateArray())
                            {
                                var index = tc.GetProperty("index").GetInt32();
                                if (!toolCalls.TryGetValue(index, out var acc))
                                {
                                    acc = new ToolCallAccumulator();
                                    toolCalls[index] = acc;
                                }

                                if (tc.TryGetProperty("id", out var idEl))
                                    acc.Id = idEl.GetString() ?? $"call_{index}";

                                if (tc.TryGetProperty("function", out var fn))
                                {
                                    if (fn.TryGetProperty("name", out var nameEl))
                                        acc.Name = nameEl.GetString() ?? "";
                                    if (fn.TryGetProperty("arguments", out var argsEl))
                                        acc.Arguments.Append(argsEl.GetString() ?? "");
                                }

                                acc.IsComplete = true;
                                if (!string.IsNullOrEmpty(acc.Name))
                                    yield return new StreamChunk { ToolCallProgress = acc.Name };
                            }
                        }

                        if (choice.TryGetProperty("finish_reason", out var fr) &&
                            fr.ValueKind == JsonValueKind.String)
                        {
                            var reason = fr.GetString();
                            if (reason == "tool_calls")
                            {
                                foreach (var tc in toolCalls.Values)
                                    tc.IsComplete = true;
                            }
                            else if (reason is "length" or "max_tokens")
                            {
                                outputTruncated = true;
                                OnDebug?.Invoke($"[LLM] finish_reason={reason} — output hit the token limit");
                            }
                        }
                    }

                    if (usage is not null)
                        yield return new StreamChunk { Usage = usage };
                }
            }
            }

            if (streamResetRetry)
                continue;

            if (visionStripRequested)
            {
                visionStripRequested = false;
                attempt--; // recovery, not a retry — does not burn a retry slot
                continue;
            }

            if (reasoningStripRequested)
            {
                reasoningStripRequested = false;
                attempt--; // recovery, not a retry — does not burn a retry slot
                continue;
            }

            // Truncated SSE: the body ended cleanly (or was RST into EOF) before the [DONE]
            // sentinel — a mid-stream reset that surfaced as EOF instead of an exception.
            if (!sawDone)
            {
                if (yieldedToCaller)
                {
                    Log.Warn("[OMA_STREAM_RESET] SSE ended without [DONE] after partial output — NOT retrying (would duplicate tool calls)");
                    OnDebug?.Invoke("[LLM] Truncated SSE after partial output — throwing LlmStreamResetException");
                    throw new LlmStreamResetException(
                        "The response stream ended prematurely (no [DONE] sentinel) after partial output.",
                        partialOutputReceived: true);
                }

                if (attempt < MaxRetries)
                {
                    Log.Warn("[OMA_STREAM_RESET] SSE ended without [DONE] before any output — retryable");
                    lastException = new IOException("Response stream ended prematurely (no [DONE] sentinel) before any output.");
                    pendingRetryAfter = null;
                    continue;
                }
            }

            if (retryableStreamError is not null)
            {
                lastException = new HttpRequestException($"LLM API error: {retryableStreamError}");
                pendingRetryAfter = null;
                continue;
            }

            yield break;
        }

        throw lastException ?? new HttpRequestException("Failed to connect after retries");
        }
        finally
        {
            gate.Release();
        }
    }

    private static bool IsRetryableStatus(System.Net.HttpStatusCode status) =>
        status is System.Net.HttpStatusCode.TooManyRequests
            or System.Net.HttpStatusCode.InternalServerError
            or System.Net.HttpStatusCode.BadGateway
            or System.Net.HttpStatusCode.ServiceUnavailable
            or System.Net.HttpStatusCode.GatewayTimeout;

    private static string Truncate(string? s, int max) => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");

    /// <summary>
    /// Heuristic: does this provider error text indicate the model/server cannot
    /// accept image input (no vision encoder / multimodal disabled)?
    /// </summary>
    internal static bool IsVisionUnsupportedError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var m = message.ToLowerInvariant();
        if (m.Contains("vision") || m.Contains("mmproj") || m.Contains("multimodal")) return true;
        return m.Contains("image") &&
               (m.Contains("not support") || m.Contains("unsupported") || m.Contains("no support") ||
                m.Contains("does not") || m.Contains("without"));
    }

    /// <summary>
    /// Heuristic: does this provider error text indicate the server rejected the
    /// reasoning_effort value?
    /// </summary>
    internal static bool IsReasoningEffortRejected(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        var m = body.ToLowerInvariant();
        if (!m.Contains("reasoning_effort") && !m.Contains("reasoning effort")) return false;
        return m.Contains("not supported") || m.Contains("unsupported") || m.Contains("unexpected") ||
               m.Contains("supported levels") || m.Contains("supported efforts") || m.Contains("invalid");
    }

    private static bool ContainsImageParts(IReadOnlyList<Message> msgs) =>
        msgs.Any(m => m.ContentParts is { Count: > 0 } parts && parts.Any(p => p is ImagePart));

    /// <summary>
    /// Copy of the message list with every ImagePart replaced by a short text note
    /// ("an image was attached but this model can't see it"). The model still sees
    /// all text context and knows an image existed; session history is untouched.
    /// </summary>
    private static IReadOnlyList<Message> StripImageParts(IReadOnlyList<Message> msgs) =>
        ModelVision.ReplaceImages(msgs);

    private static string? SentEffort(string requestJson)
    {
        using var doc = JsonDocument.Parse(requestJson);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("reasoning_effort", out var effort)
                && effort.ValueKind == JsonValueKind.String)
                return effort.GetString();
            if (root.TryGetProperty("chat_template_kwargs", out var kwargs)
                && kwargs.ValueKind == JsonValueKind.Object
                && kwargs.TryGetProperty("reasoning_effort", out var kwEffort)
                && kwEffort.ValueKind == JsonValueKind.String)
                return kwEffort.GetString();
        }
        return null;
    }

    internal static object BuildRequestBody(
        IReadOnlyList<Message> messages,
        JsonElement? tools,
        LlmOptions options,
        string configModel,
        bool omitReasoningEffort = false)
    {
        var model = string.IsNullOrEmpty(options.Model) ? configModel : options.Model;
        // One decision: never send the field to a backend known to reject it.
        // Qwen4 is not on that list (the client default is reasoning_effort
        // high). omitReasoningEffort is the fallback — set on the retry after
        // a 400, and when that rejection was already seen for this model and effort.
        omitReasoningEffort = ModelReasoningProfile.OmitReasoningEffort(model, omitReasoningEffort);

        // Old sessions may hold tool-call arguments truncated mid-JSON (max_tokens cutoff),
        // which providers reject with a 400. Sanitize before serializing.
        messages = MessageSanitizer.SanitizeForRequest(messages);

        // Log message roles being sent to API
        var msgRoles = string.Join(",", messages.Select(m => m.Role.ToString()[0]));
        var systemCount = messages.Count(m => m.Role == MessageRole.System);
        Log.Info($"[OMA_LLM_REQUEST] Building request with {messages.Count} messages: {msgRoles} (system={systemCount})");

        var apiMessages = messages.Select<Message, object>(m => m.Role switch
        {
            MessageRole.System => new { role = "system", content = m.Content },
            MessageRole.User when m.ContentParts is { Count: > 0 } =>
                new { role = "user", content = (object)m.ContentParts.Select<ContentPart, object>(p => p switch {
                    TextPart t  => (object)new { type = "text", text = t.Text },
                    ImagePart i => new { type = "image_url", image_url = new { url = i.Url } },
                    _           => new { type = "text", text = "" }
                }).ToList() },
            MessageRole.User => new { role = "user", content = m.Content },
            MessageRole.Assistant when m.ToolCalls is { Count: > 0 } =>
                new
                {
                    role = "assistant",
                    content = m.Content ?? (object)"",
                    tool_calls = m.ToolCalls.Select(tc => new
                    {
                        id = tc.Id,
                        type = "function",
                        function = new { name = tc.Name, arguments = tc.Arguments }
                    })
                },
            MessageRole.Assistant => new { role = "assistant", content = m.Content },
            MessageRole.Tool => (object)new
            {
                role = "tool",
                tool_call_id = m.ToolCallId,
                content = m.Content,
            },
            _ => new { role = "user", content = m.Content },
        }).ToList();

        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = apiMessages,
            ["temperature"] = options.Temperature,
            ["max_tokens"] = options.MaxTokens,
            ["top_p"] = options.TopP,
            ["top_k"] = options.TopK,
            ["presence_penalty"] = options.PresencePenalty,
            ["min_p"] = options.MinP,
            ["repetition_penalty"] = options.RepetitionPenalty,
            ["stream"] = true,
            ["stream_options"] = new { include_usage = true },
        };

        if (options.EnableThinking.HasValue)
        {
            var kwargs = new Dictionary<string, object?>
            {
                ["enable_thinking"] = options.EnableThinking.Value,
            };
            if (!omitReasoningEffort && options.ReasoningEffort is { Length: > 0 })
            {
                var kwEffort = options.ReasoningEffortVerified
                    ? options.ReasoningEffort
                    : ModelReasoningProfile.NormalizeTemplateEffort(model, options.ReasoningEffort);
                // A verified "none" (or any off value) still must not reach a
                // template that has no off level, such as Muse Glimmer 1.5.
                kwargs["reasoning_effort"] = ModelReasoningProfile.MapOffEffort(model, kwEffort);
            }
            if (options.PreserveThinking.HasValue)
                kwargs["preserve_thinking"] = options.PreserveThinking.Value;
            body["chat_template_kwargs"] = kwargs;
        }

        // Strata (Qwen3.8-Flash-Next, see docs/STRATA.md) honors a top-level
        // "reasoning_effort" (none|low|medium|high) instead of
        // chat_template_kwargs. llama.cpp ignores unknown top-level fields, so
        // sending both keeps one client working on either backend. Never guess a
        // value: only send what the user chose (normalized when unverified), or
        // "none" when thinking is explicitly off.
        if (!omitReasoningEffort)
        {
            string? effort = null;
            if (!string.IsNullOrEmpty(options.ReasoningEffort))
            {
                effort = options.ReasoningEffortVerified ? options.ReasoningEffort : ModelReasoningProfile.NormalizeTopLevelEffort(model, options.ReasoningEffort);
                // Stall recovery passes "none" explicitly; map it for backends
                // whose template has no off level (Muse Glimmer 1.5 -> "low").
                effort = ModelReasoningProfile.MapOffEffort(model, effort);
            }
            else if (options.EnableThinking == false)
                effort = ModelReasoningProfile.OffEffort(model);
            // Thinking on with no chosen level: send nothing and let the template use its own default. Never guess a value.
            if (effort is not null) body["reasoning_effort"] = effort;
        }

        if (tools.HasValue && tools.Value.ValueKind == JsonValueKind.Array &&
            tools.Value.GetArrayLength() > 0)
        {
            body["tools"] = tools.Value;
            body["tool_choice"] = "auto";
        }

        if (options.ResponseFormatSchema is { } schema)
        {
            body["response_format"] = new
            {
                type = "json_schema",
                json_schema = new { name = "playbook_step_output", strict = true, schema },
            };
        }

        return body;
    }

    public void Dispose() => _http.Dispose();

    /// <summary>What to do with a finished tool-call accumulator whose arguments may or may not
    /// be complete JSON.</summary>
    internal enum ToolCallDisposition
    {
        /// <summary>Arguments are a valid JSON object — execute/store normally.</summary>
        Keep,
        /// <summary>Arguments are not valid JSON — report the partial (name + args length), never execute.</summary>
        Report,
    }

    internal readonly record struct ToolCallDecision(
        ToolCallDisposition Disposition,
        string Name,
        string? Arguments,
        int ArgsLength);

    /// <summary>
    /// Decides the fate of one accumulated tool call at stream end. A well-formed JSON object
    /// is kept even when the stream also hit the output token limit — max_tokens alone is not
    /// a reason to discard a complete call. Anything that is not a valid JSON object is
    /// reported rather than executed or silently dropped. We deliberately do NOT try to
    /// "conservatively complete" broken arguments: the truncation point almost always sits
    /// inside a string payload (e.g. a FileWrite body), so closing the braces would invent
    /// content.
    /// </summary>
    internal static ToolCallDecision DecideToolCall(string name, string args, bool outputTruncated)
    {
        if (MessageSanitizer.IsValidJsonObject(args))
            return new ToolCallDecision(ToolCallDisposition.Keep, name, args, args.Length);

        return new ToolCallDecision(ToolCallDisposition.Report, name, null, args.Length);
    }

    private sealed class ToolCallAccumulator
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public StringBuilder Arguments { get; } = new();
        public bool IsComplete { get; set; }
    }
}
