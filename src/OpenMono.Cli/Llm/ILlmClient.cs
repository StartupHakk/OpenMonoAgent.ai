using System.Text.Json;
using OpenMono.Session;

namespace OpenMono.Llm;

public sealed record LlmOptions
{
    public string Model { get; init; } = "";
    public double Temperature { get; init; } = 0.2;
    public int MaxTokens { get; init; } = 4096;
    public double TopP { get; init; } = 0.8;
    public int TopK { get; init; } = 20;
    public double PresencePenalty { get; init; } = 1.5;
    public double MinP { get; init; } = 0.0;
    public double RepetitionPenalty { get; init; } = 1.0;
    public bool? EnableThinking { get; init; }
    public string? ReasoningEffort { get; init; }
    public bool ReasoningEffortVerified { get; init; }
    public bool? PreserveThinking { get; init; }

    /// <summary>When set, constrains decoding to this JSON Schema (grammar-based on llama.cpp) so the
    /// response is guaranteed-valid JSON — no parsing/retry needed on providers that support it.</summary>
    public JsonElement? ResponseFormatSchema { get; init; }

    /// <summary>Called (image count, learned-from-server-rejection) when images were swapped for a text
    /// note because the model can't see them, so the surface can tell the user.</summary>
    public Func<int, bool, Task>? OnImagesDropped { get; init; }

    /// <summary>Called before the client re-sends a request (retry or recovery), e.g. to
    /// re-measure the context window. Failures are ignored.</summary>
    public Func<CancellationToken, Task>? BeforeRetry { get; init; }
}

public sealed record StreamChunk
{
    public string? ThinkingDelta { get; init; }
    public string? TextDelta { get; init; }
    public ToolCall? ToolCallDelta { get; init; }
    public string? ToolCallProgress { get; init; }
    public bool IsComplete { get; init; }
    public UsageInfo? Usage { get; init; }

    /// <summary>True when the model hit its output token limit (finish_reason=length /
    /// stop_reason=max_tokens) and in-flight tool calls were dropped to avoid storing
    /// truncated JSON in history. The caller should tell the model to retry smaller.</summary>
    public bool OutputTruncated { get; init; }

    /// <summary>Set when the stream ended with a named tool call whose accumulated arguments
    /// were NOT valid JSON (e.g. cut off by max_tokens mid-arguments). Such a call is never
    /// executed and never stored as a ToolCallDelta — it is surfaced here so the loop/user
    /// can see which call was truncated instead of it being silently dropped. A tool call
    /// with well-formed arguments is kept as a normal ToolCallDelta even when the stream
    /// also hit the output token limit.</summary>
    public TruncatedToolCallInfo? TruncatedToolCall { get; init; }
}

/// <summary>Identity of a tool call that was cut off mid-arguments: the tool name the model
/// started emitting and the length of the (invalid, non-executable) accumulated arguments.</summary>
public sealed record TruncatedToolCallInfo(string Name, int ArgsLength);

public sealed record UsageInfo
{
    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }
    public int TotalTokens => PromptTokens + CompletionTokens;

    /// <summary>Tokens served from llama.cpp's KV cache (prompt_tokens_details.cached_tokens).
    /// These were NOT freshly reprocessed — they were reused from a prior request's cached prefix.
    /// Informational for context accounting: freshly-processed tokens ≈ PromptTokens - CachedTokens.</summary>
    public int CachedTokens { get; init; }

    // Generation throughput from llama.cpp's `timings` block (when present on the response).
    // PredictedTokens/PredictedMs are accumulated for a rolling average; PredictedPerSecond is
    // the server's own live decode rate for this turn. All default to 0 on providers that omit timings.
    public int PredictedTokens { get; init; }
    public double PredictedMs { get; init; }
    public double PredictedPerSecond { get; init; }
}

public interface ILlmClient : IDisposable
{
    IAsyncEnumerable<StreamChunk> StreamChatAsync(
        IReadOnlyList<Message> messages,
        JsonElement? tools,
        LlmOptions options,
        CancellationToken ct);
}
