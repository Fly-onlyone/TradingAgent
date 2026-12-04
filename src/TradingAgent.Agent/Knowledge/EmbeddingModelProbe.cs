using System.Text.Json;

namespace TradingAgent.Agent.Knowledge;

/// <summary>What a model server answered when it was asked for its models.</summary>
public enum ProbeOutcome
{
    /// <summary>The server answered with a list of models (it may be empty).</summary>
    Found,

    /// <summary>Nothing answered at the address, or it answered with an error, a redirect or too slowly.</summary>
    NoAnswer,

    /// <summary>Something answered, but not with an OpenAI-style model list.</summary>
    NotExpected,

    /// <summary>There is no usable http or https address to ask, or the provider has no list to ask for.</summary>
    NoAddress,
}

/// <summary>The model ids a server offers, and how the question ended.</summary>
public sealed record ProbeResult(ProbeOutcome Outcome, IReadOnlyList<string> Models)
{
    public static ProbeResult Of(ProbeOutcome outcome) => new(outcome, []);
}

/// <summary>
/// Asks a local model server which models it offers (<c>GET {address}/models</c>), so that the
/// Knowledge page can offer them instead of making the user type a long model id.
/// </summary>
/// <remarks>
/// The request carries no key and no header of its own: this is a question to an address the user
/// typed, and the OpenAI key belongs to OpenAI alone. OpenAI and "none" are never asked. The client
/// given must not follow redirects (a redirect is treated as no answer) and should have a short
/// timeout; the probe adds its own as well.
/// </remarks>
public sealed class EmbeddingModelProbe(HttpClient http)
{
    /// <summary>How long a server may take to answer.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <summary>Most model ids kept from one answer.</summary>
    public const int MaxModels = 200;

    /// <summary>Largest answer read, in bytes. A list of models is small.</summary>
    private const int MaxBytes = 1_048_576;

    /// <summary>Whether the provider is a server on which a model list can be asked for.</summary>
    public static bool Supports(string provider) =>
        provider is EmbedderResolver.Ollama or EmbedderResolver.LmStudio or EmbedderResolver.Llama or EmbedderResolver.Custom;

    /// <summary>The address that is asked: the typed one, or the provider's usual one; empty when there is none.</summary>
    public static string AddressFor(string provider, string typedAddress)
    {
        var typed = typedAddress?.Trim() ?? string.Empty;
        return typed.Length > 0 ? typed : EmbedderResolver.DefaultsFor(provider).BaseUrl;
    }

    /// <summary>Asks the server of the provider for its models. Never throws for a server that misbehaves.</summary>
    public async Task<ProbeResult> FindAsync(string provider, string typedAddress, CancellationToken cancellationToken)
    {
        if (!Supports(provider))
        {
            return ProbeResult.Of(ProbeOutcome.NoAddress);
        }

        var address = AddressFor(provider, typedAddress);
        if (!Uri.TryCreate(address.TrimEnd('/') + "/models", UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return ProbeResult.Of(ProbeOutcome.NoAddress);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return ProbeResult.Of(ProbeOutcome.NoAnswer);
            }

            var payload = await ReadLimitedAsync(response, limit.Token).ConfigureAwait(false);
            return payload is null ? ProbeResult.Of(ProbeOutcome.NotExpected) : Parse(payload);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException && !cancellationToken.IsCancellationRequested)
        {
            return ProbeResult.Of(ProbeOutcome.NoAnswer);
        }
    }

    private static async Task<byte[]?> ReadLimitedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static ProbeResult Parse(byte[] payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array)
            {
                return ProbeResult.Of(ProbeOutcome.NotExpected);
            }

            var models = new List<string>();
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.String
                    && id.GetString() is { Length: > 0 } name
                    && !models.Contains(name, StringComparer.Ordinal))
                {
                    models.Add(name);
                    if (models.Count == MaxModels)
                    {
                        break;
                    }
                }
            }

            return new ProbeResult(ProbeOutcome.Found, models);
        }
        catch (JsonException)
        {
            return ProbeResult.Of(ProbeOutcome.NotExpected);
        }
    }
}
