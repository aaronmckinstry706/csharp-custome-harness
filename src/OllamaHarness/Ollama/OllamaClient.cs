using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace OllamaHarness.Ollama;

public sealed class OllamaException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Minimal client for Ollama's /api/chat streaming endpoint.</summary>
public sealed class OllamaClient(HttpClient http) : IDisposable
{
    public OllamaClient(Uri baseAddress)
        : this(new HttpClient { BaseAddress = baseAddress, Timeout = Timeout.InfiniteTimeSpan }) { }

    /// <summary>
    /// POST /api/chat with stream=true; yields each NDJSON chunk as it arrives.
    /// Response is read with ResponseHeadersRead so tokens surface immediately.
    /// </summary>
    public async IAsyncEnumerable<ChatChunk> ChatStreamAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/chat")
        {
            Content = JsonContent.Create(request, options: OllamaJson.Options),
        };

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new OllamaException($"Cannot reach Ollama at {http.BaseAddress}: {ex.Message}", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                throw new OllamaException($"Ollama returned {(int)response.StatusCode} {response.ReasonPhrase}: {ExtractError(body)}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);

            while (await ReadLineAsync(reader, ct) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                ChatChunk? chunk;
                try
                {
                    chunk = JsonSerializer.Deserialize<ChatChunk>(line, OllamaJson.Options);
                }
                catch (JsonException ex)
                {
                    throw new OllamaException($"Malformed stream line: {line}", ex);
                }

                if (chunk is null) continue;
                if (chunk.Error is not null) throw new OllamaException($"Ollama stream error: {chunk.Error}");

                yield return chunk;
                if (chunk.Done) yield break;
            }
            // Without a done chunk the reply is partial (server crashed / connection closed): don't pass it off as complete.
            throw new OllamaException("Ollama stream ended before the response was complete");
        }
    }

    /// <summary>Connection drops mid-stream surface as IOException/HttpRequestException: report them like other Ollama failures.</summary>
    private static async Task<string?> ReadLineAsync(StreamReader reader, CancellationToken ct)
    {
        try { return await reader.ReadLineAsync(ct); }
        catch (Exception ex) when (ex is IOException or HttpRequestException && !ct.IsCancellationRequested)
        {
            throw new OllamaException($"Connection to Ollama lost mid-response: {ex.Message}", ex);
        }
    }

    private static string ExtractError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err)) return err.GetString() ?? body;
        }
        catch (JsonException) { }
        return body;
    }

    public void Dispose() => http.Dispose();
}
