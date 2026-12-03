using System.Collections.Concurrent;
using System.Text.Json;
using OpenMono.Config;

namespace OpenMono.Llm;

/// <summary>
/// Caches one <see cref="ILlmClient"/> per backend so turns reuse the same HTTP client
/// (and its connection pool / request gate) instead of allocating a new one per request.
/// A client is rebuilt when the backend's endpoint or key actually changes. Removed
/// clients are never disposed while other sessions may still hold in-flight requests on
/// them — disposal happens only when the whole pool is disposed (process teardown).
/// </summary>
public sealed class LlmClientPool : IDisposable
{
    private sealed record Entry(ILlmClient Client, string? Signature);

    private readonly ConcurrentDictionary<string, Entry> _clients =
        new(StringComparer.OrdinalIgnoreCase);

    public ILlmClient GetOrCreate(BackendDefinition backend, string? apiKey, string? model)
    {
        var key = backend.Name;
        var signature = Signature(backend, apiKey);
        while (true)
        {
            if (_clients.TryGetValue(key, out var existing))
            {
                // Injected entries (tests) carry no signature and are trusted as-is.
                if (existing.Signature is null || existing.Signature == signature)
                    return existing.Client;
                // Endpoint/key changed: swap in a fresh client. The old one is
                // dropped WITHOUT disposing — another session may be streaming on
                // it right now; the HttpClient is reclaimed by the GC.
                var fresh = CreateClient(backend, apiKey, model);
                if (_clients.TryUpdate(key, new Entry(fresh, signature), existing))
                    return fresh;
                continue; // raced with another caller — retry
            }
            if (_clients.TryAdd(key, new Entry(CreateClient(backend, apiKey, model), signature)))
                return _clients[key].Client;
        }
    }

    /// <summary>Drops the cached client for <paramref name="name"/> (without disposing).</summary>
    public void Invalidate(string name) => _clients.TryRemove(name, out _);

    /// <summary>Injects a pre-built client (used by tests to bypass real HTTP client creation).</summary>
    public void Set(string name, ILlmClient client) => _clients[name] = new Entry(client, null);

    public void Dispose()
    {
        foreach (var entry in _clients.Values)
            entry.Client.Dispose();
        _clients.Clear();
    }

    // What actually invalidates a cached client: the endpoint and the key. The model
    // travels per-request (ChatOptions.Model), so a model change keeps the client.
    private static string Signature(BackendDefinition backend, string? apiKey)
        => $"{backend.Endpoint}|{backend.ProviderType}|{apiKey}";

    private ILlmClient CreateClient(BackendDefinition backend, string? apiKey, string? model)
    {
        // Endpoint aliasing happens in the client constructors (LoopbackAlias) — the
        // pool always caches clients built from the canonical stored endpoint.
        var llmConfig = new LlmConfig
        {
            Endpoint = backend.Endpoint.TrimEnd('/'),
            Model = string.IsNullOrWhiteSpace(model) ? backend.DefaultModel ?? "" : model,
            ApiKey = apiKey,
        };

        return backend.ProviderType.Equals("anthropic", StringComparison.OrdinalIgnoreCase)
            ? new AnthropicClient(new ProviderConfig
            {
                Name = backend.Name,
                ApiKey = apiKey,
                Endpoint = backend.Endpoint.TrimEnd('/'),
                Model = string.IsNullOrWhiteSpace(model) ? backend.DefaultModel ?? "" : model,
            })
            : new OpenAiCompatClient(llmConfig) { ApiKey = apiKey };
    }
}
