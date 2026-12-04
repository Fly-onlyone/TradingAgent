using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using TradingAgent.Core.Hosting;
using TradingAgent.Core.Secrets;
using TradingAgent.Core.Settings;
using TradingAgent.Data.Knowledge;

namespace TradingAgent.Agent.Knowledge;

/// <summary>Turns text into vectors that are close when the texts mean similar things.</summary>
public interface IEmbedder
{
    /// <summary>Provider and model, for example <c>ollama:nomic-embed-text</c>. Stored with every vector.</summary>
    string Name { get; }

    /// <summary>One vector of length one per text, in the order given.</summary>
    /// <exception cref="EmbeddingException">The provider did not answer with usable vectors.</exception>
    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken);
}

/// <summary>An embedding provider could not be used. The message is fit to show.</summary>
public sealed class EmbeddingException : Exception
{
    public EmbeddingException()
    {
    }

    public EmbeddingException(string message)
        : base(message)
    {
    }

    public EmbeddingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// An embedding provider that speaks the OpenAI embeddings API: OpenAI itself, and Ollama,
/// LM Studio and llama.cpp servers on this computer.
/// </summary>
public sealed class OpenAiCompatibleEmbedder(HttpClient http, string name, string baseUrl, string model, string? apiKey) : IEmbedder
{
    /// <summary>Longest text sent for one item, in characters. Embedding models read a few thousand tokens at most.</summary>
    public const int MaxTextLength = 6000;

    public string Name { get; } = name;

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(texts);
        using var body = new MemoryStream();
        using (var writer = new Utf8JsonWriter(body))
        {
            writer.WriteStartObject();
            writer.WriteString("model", model);
            writer.WriteStartArray("input");
            foreach (var text in texts)
            {
                writer.WriteStringValue(text.Length <= MaxTextLength ? text : text[..MaxTextLength]);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/embeddings")
        {
            Content = new ByteArrayContent(body.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } },
        };
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new EmbeddingException($"The embedding provider answered {(int)response.StatusCode}. Check its address, the model name and the key.");
            }

            using var document = JsonDocument.Parse(payload);
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != texts.Count)
            {
                throw new EmbeddingException("The embedding provider's answer does not hold one vector per text.");
            }

            var vectors = new float[texts.Count][];
            var position = 0;
            foreach (var item in data.EnumerateArray())
            {
                var index = item.TryGetProperty("index", out var given) && given.TryGetInt32(out var number) ? number : position;
                if (index < 0 || index >= vectors.Length || !item.TryGetProperty("embedding", out var embedding) || embedding.ValueKind != JsonValueKind.Array)
                {
                    throw new EmbeddingException("The embedding provider's answer is not in the expected form.");
                }

                vectors[index] = Normalize([.. embedding.EnumerateArray().Select(value => value.GetSingle())]);
                position++;
            }

            return vectors.Any(vector => vector is null || vector.Length == 0)
                ? throw new EmbeddingException("The embedding provider left a text without a vector.")
                : vectors;
        }
        catch (HttpRequestException ex)
        {
            throw new EmbeddingException("The embedding provider cannot be reached. Is it running?", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new EmbeddingException("The embedding provider took too long to answer.", ex);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            throw new EmbeddingException("The embedding provider's answer could not be read.", ex);
        }
    }

    private static float[] Normalize(float[] vector)
    {
        double sum = 0;
        foreach (var value in vector)
        {
            sum += (double)value * value;
        }

        var length = Math.Sqrt(sum);
        if (length > 0)
        {
            for (var index = 0; index < vector.Length; index++)
            {
                vector[index] = (float)(vector[index] / length);
            }
        }

        return vector;
    }
}

/// <summary>Finds the embedding provider the settings name. None is set until the user picks one.</summary>
public sealed class EmbedderResolver(ISettingsStore settings, ISecretStore secrets, HttpClient http)
{
    public const string None = "none";
    public const string Ollama = "ollama";
    public const string LmStudio = "lmstudio";
    public const string Llama = "llama";
    public const string OpenAi = "openai";
    public const string Custom = "custom";

    public static IReadOnlyList<string> Providers { get; } = [None, Ollama, LmStudio, Llama, OpenAi, Custom];

    /// <summary>The address and model a provider is used with when the settings leave them empty.</summary>
    public static (string BaseUrl, string Model) DefaultsFor(string provider) => provider switch
    {
        Ollama => ("http://localhost:11434/v1", "nomic-embed-text"),
        LmStudio => ("http://localhost:1234/v1", "text-embedding-nomic-embed-text-v1.5"),
        // No default model: a llama.cpp server serves whatever model the user loaded. Port 9931 is the
        // one the Hugging Face Llama app starts its server on; a plain llama.cpp server uses 8080.
        Llama => ("http://127.0.0.1:9931/v1", string.Empty),
        OpenAi => ("https://api.openai.com/v1", "text-embedding-3-small"),
        _ => (string.Empty, string.Empty),
    };

    /// <summary>The embedder to use now; null when none is set or what is set is not complete.</summary>
    public IEmbedder? Resolve()
    {
        var provider = settings.GetValue(SettingKeys.EmbeddingProvider);
        if (provider is not (Ollama or LmStudio or Llama or OpenAi or Custom))
        {
            return null;
        }

        var (defaultUrl, defaultModel) = DefaultsFor(provider);
        var baseUrl = settings.GetValue(SettingKeys.EmbeddingBaseUrl) is { Length: > 0 } url ? url.Trim() : defaultUrl;
        var model = settings.GetValue(SettingKeys.EmbeddingModel) is { Length: > 0 } name ? name.Trim() : defaultModel;
        if (baseUrl.Length == 0 || model.Length == 0 || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return null;
        }

        // The OpenAI key goes to OpenAI only, never to an address the user typed.
        var key = provider == OpenAi ? secrets.Reveal(SecretNames.OpenAiApiKey) : null;
        if (provider == OpenAi && string.IsNullOrEmpty(key))
        {
            return null;
        }

        return new OpenAiCompatibleEmbedder(http, $"{provider}:{model}", provider == OpenAi ? defaultUrl : baseUrl, model, key);
    }
}

/// <summary>
/// Keeps what the search reads up to date, in the background: the pieces of long texts, and the
/// embeddings of what has none yet (new memories, strategies, news, lessons and patterns, and
/// everything again after the user changes the embedding model).
/// </summary>
public sealed partial class EmbeddingIndexer(
    KnowledgeIndex index,
    EmbedderResolver embedders,
    ISettingsStore settings,
    ILogger<EmbeddingIndexer> logger)
    : IBackgroundService, IDisposable
{
    /// <summary>Texts sent to the provider in one request.</summary>
    public const int BatchSize = 16;

    /// <summary>Most texts embedded in one pass, so that a pass over a large backlog ends.</summary>
    public const int PassLimit = 2000;

    private static readonly TimeSpan _interval = TimeSpan.FromMinutes(10);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _pass = new(1, 1);
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private volatile bool _waitingForGame;

    public string Name => "Embedding indexer";

    /// <summary>What the last pass did, in words for the Knowledge page.</summary>
    public string LastResult { get; private set; } = "No pass has run yet.";

    public Task StartAsync(CancellationToken stopping)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _loop = Task.Run(() => LoopAsync(_stop.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken deadline)
    {
        if (_stop is not null)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }

        if (_loop is not null)
        {
            await _loop.WaitAsync(deadline).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public void Dispose()
    {
        _wake.Dispose();
        _pass.Dispose();
        _stop?.Dispose();
    }

    /// <summary>
    /// Raised by every <see cref="Request"/>, on the caller's thread: what else mirrors the same items
    /// (<see cref="Memory.ProviderFeeder"/>) hears of a change at the same moment. A handler must return at once.
    /// </summary>
    /// <remarks>
    /// An event rather than a second call at every place that saves something: those places, pages
    /// included, already ask this indexer, and a new place cannot forget one of the two.
    /// </remarks>
    public event EventHandler? Requested;

    /// <summary>Asks for a pass soon. Cheap; safe to call after every save.</summary>
    public void Request()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A pass is asked for already.
        }

        Requested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// How long the loop waits for the next pass when nobody asks for one. After a pass that waited for
    /// a game it is the user's <c>embedding.gaming_check_minutes</c>, so that the work goes on soon after
    /// the game ends; otherwise ten minutes.
    /// </summary>
    public TimeSpan NextPassIn => _waitingForGame
        // At least a minute: a zero typed into the setting would make the loop spin.
        ? TimeSpan.FromMinutes(Math.Clamp(settings.GetValue(SettingKeys.EmbeddingGamingCheckMinutes), 1, 24 * 60))
        : _interval;

    /// <summary>
    /// Cuts the long texts that changed into pieces, then embeds what has no embedding yet. Returns how
    /// many items it embedded; pieces are not counted.
    /// </summary>
    /// <remarks>
    /// The pieces come first, before anything that can end the pass: they are searched by words too,
    /// and that needs no provider. Cutting them costs little, so it does not wait for a game either.
    /// </remarks>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        await _pass.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _waitingForGame = false;
            BuildPieces();

            if (embedders.Resolve() is not { } embedder)
            {
                LastResult = "No embedding provider is set: search uses words only.";
                return 0;
            }

            if (IsGaming())
            {
                _waitingForGame = true;
                LastResult = "Waiting: a game is running.";
                return 0;
            }

            var items = 0;
            var pieces = 0;
            foreach (var kind in KnowledgeIndex.Kinds)
            {
                while (items + pieces < PassLimit)
                {
                    // Items first; pieces fill what is left of the batch, so that both go in one request.
                    var pendingItems = index.Pending(kind, embedder.Name, BatchSize);
                    var pendingPieces = kind.HasPieces && pendingItems.Count < BatchSize
                        ? index.PendingPieces(kind, embedder.Name, BatchSize - pendingItems.Count)
                        : [];
                    if (pendingItems.Count + pendingPieces.Count == 0)
                    {
                        break;
                    }

                    var vectors = await embedder
                        .EmbedAsync([.. pendingItems.Select(item => item.Text), .. pendingPieces.Select(piece => piece.Text)], cancellationToken)
                        .ConfigureAwait(false);
                    for (var position = 0; position < pendingItems.Count; position++)
                    {
                        index.Store(kind, pendingItems[position].Id, embedder.Name, pendingItems[position].Text, vectors[position]);
                    }

                    for (var position = 0; position < pendingPieces.Count; position++)
                    {
                        index.StorePieceVector(pendingPieces[position], embedder.Name, vectors[pendingItems.Count + position]);
                    }

                    items += pendingItems.Count;
                    pieces += pendingPieces.Count;
                }
            }

            LastResult = pieces == 0
                ? $"Embedded {items} items with {embedder.Name}."
                : $"Embedded {items} items and {pieces} pieces of long texts with {embedder.Name}.";
            return items;
        }
        catch (EmbeddingException ex)
        {
            LastResult = ex.Message;
            LogFailed(logger, ex);
            return 0;
        }
        finally
        {
            _pass.Release();
        }
    }

    /// <summary>
    /// Cuts every strategy whose text changed into pieces again. The hash of the whole text tells. The
    /// database drops the pieces itself only when the name or the description changes; a change of the
    /// rules is noticed here and nowhere else.
    /// </summary>
    private void BuildPieces()
    {
        var kind = KnowledgeIndex.Find("strategy_knowledge")!;
        foreach (var strategy in index.StrategySources())
        {
            var text = StrategyText.ForPieces(strategy.Description, strategy.EntryRulesJson, strategy.ExitRulesJson, strategy.RiskParamsJson);
            var hash = text.Length == 0 ? null : KnowledgeIndex.SourceHash(text);
            if (hash != strategy.PieceHash)
            {
                index.ReplacePieces(kind, strategy.Id, hash ?? string.Empty, hash is null ? [] : Chunker.Split(text));
            }
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // Whichever comes first: somebody saved something, or the wait is over.
                await _wake.WaitAsync(NextPassIn, cancellationToken).ConfigureAwait(false);
                try
                {
                    await RunOnceAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (SqliteException ex)
                {
                    // Every pass reads the database now, also without a provider. A database that is
                    // busy for a moment must not end the loop: the next pass may work.
                    LogPassFailed(logger, ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The app is closing.
        }
    }

    private bool IsGaming()
    {
        if (!settings.GetValue(SettingKeys.EmbeddingDeferWhenGaming))
        {
            return false;
        }

        foreach (var name in settings.GetValue(SettingKeys.EmbeddingGamingProcesses))
        {
            var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name));
            var running = processes.Length > 0;
            foreach (var process in processes)
            {
                process.Dispose();
            }

            if (running)
            {
                return true;
            }
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Embedding stopped: the provider could not be used.")]
    private static partial void LogFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An indexing pass failed: the database could not be used. The next pass tries again.")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}

/// <summary>
/// Searches what the app knows by words and, when an embedding provider is set, by meaning. Each way
/// gives a score between zero and one; the two are added with fixed weights. Old market notes and old
/// news then count for less, and of two results that say nearly the same only one stays near the top.
/// </summary>
/// <remarks>
/// The ranking is modelled on the hybrid search of OpenClaw's memory. The search before it joined the
/// two rankings by rank alone. A rank does not say how good a match is: the tenth word hit counted the
/// same whether it shared every word or one, and no result could be called too weak to show.
/// </remarks>
public sealed partial class KnowledgeSearch(
    KnowledgeIndex index,
    EmbedderResolver embedders,
    TimeProvider time,
    ILogger<KnowledgeSearch> logger)
{
    /// <summary>How much of a score comes from meaning when both ways were used.</summary>
    public const double MeaningWeight = 0.7;

    /// <summary>How much of a score comes from words when both ways were used.</summary>
    public const double WordsWeight = 0.3;

    /// <summary>The lowest words score of a result that only words found.</summary>
    /// <remarks>
    /// <para>
    /// Chosen with the recall check (<c>RecallCheckTests</c>, words only): it loses no answer up to 0.49
    /// and its first at 0.51. Half of that is used, because 41 items say little about a larger
    /// collection. One word that about four in ten items of a kind hold scores this much, so the minimum
    /// removes the items that share only such a word, when the kind has a better match.
    /// </para>
    /// <para>
    /// It is asked of the words score itself, also when meaning was used and the score shown is the cut
    /// one. A memory saved a moment ago has no vector yet, and neither has one saved while embedding
    /// waits for a game to end. Its exact words must still find it. A result that meaning found needs
    /// no minimum here: it was at least <see cref="MinimumSimilarity"/> alike.
    /// </para>
    /// </remarks>
    public const double MinimumWordsScore = 0.25;

    /// <summary>After this many days a result that fades counts half.</summary>
    public const double HalfLifeDays = 30;

    /// <summary>Vectors less alike than this are not a match at all.</summary>
    /// <remarks>The memory kit's search is asked for the same bar: it compares vectors of the same model.</remarks>
    public const double MinimumSimilarity = 0.25;

    /// <summary>
    /// Each way of searching brings this many times the results asked for, per kind. The final order is
    /// decided after joining, so an item that is fifth by words and fifth by meaning must get that far.
    /// </summary>
    private const int CandidatesPerResult = 4;

    /// <summary>
    /// How much the match counts against likeness to what is already chosen, when the final list is
    /// put together. One would choose by match alone.
    /// </summary>
    private const double DiversityLambda = 0.7;

    private const double MillisecondsPerDay = 86_400_000;

    /// <summary>
    /// The best matches over the given kinds, in the order to show them: the best first, and a result
    /// that says nearly the same as one above it after a different one that matches a little less.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The score is <see cref="MeaningWeight"/> times the likeness in meaning plus
    /// <see cref="WordsWeight"/> times the words score. With no provider, a failed call to it, or nothing
    /// that is close in meaning, it is the words score alone.
    /// </para>
    /// <para>
    /// An item found by words only never outranks the best item found by meaning: its words score is
    /// cut to its share of the strongest words hit, times the best meaning score. Without that, one rare
    /// word shared by chance would beat a result that answers the question in other words.
    /// </para>
    /// <para>
    /// The minimum score never empties a kind in which words found something: when no result of the
    /// kind reaches it, the word hits stay. In a table of one or two rows the full-text score of every
    /// word is close to zero, so a fixed minimum alone would hide all that a new user has saved.
    /// </para>
    /// <para>
    /// A strategy is also found through its pieces. A piece counts for its strategy with the piece's
    /// score, the best piece wins, and the result is the strategy, once.
    /// </para>
    /// </remarks>
    public Task<IReadOnlyList<KnowledgeHit>> SearchAsync(
        IReadOnlyList<KnowledgeKind> kinds,
        string query,
        int limit,
        CancellationToken cancellationToken) =>
        SearchAsync(kinds, query, limit, SearchOptions.Usual, cancellationToken);

    /// <summary>
    /// The search of <see cref="SearchAsync(IReadOnlyList{KnowledgeKind}, string, int, CancellationToken)"/>,
    /// with what <paramref name="options"/> changes. The ranking is the same.
    /// </summary>
    public async Task<IReadOnlyList<KnowledgeHit>> SearchAsync(
        IReadOnlyList<KnowledgeKind> kinds,
        string query,
        int limit,
        SearchOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(query) || limit <= 0)
        {
            return [];
        }

        var embedder = embedders.Resolve();
        var queryVector = embedder is null
            ? null
            : await EmbedQuestionAsync(embedder, query, options.MeaningTimeout, cancellationToken).ConfigureAwait(false);

        var wordsQuery = options.Words ?? query;
        var found = new List<(KnowledgeKind Kind, Dictionary<string, double> Words, Dictionary<string, double> Meaning)>();
        foreach (var kind in kinds)
        {
            found.Add((
                kind,
                WordScores(kind, wordsQuery, limit * CandidatesPerResult),
                queryVector is null || embedder is null ? [] : MeaningScores(kind, embedder.Name, queryVector, limit * CandidatesPerResult)));
        }

        var bestWords = found.SelectMany(kind => kind.Words.Values).DefaultIfEmpty().Max();
        var bestMeaning = found.SelectMany(kind => kind.Meaning.Values).DefaultIfEmpty().Max();
        // Nothing is close in meaning, or meaning was not asked: the words score is the score.
        var hybrid = bestMeaning > 0;
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();

        var hits = new List<KnowledgeHit>();
        foreach (var (kind, words, meaning) in found)
        {
            var scored = new List<(string Id, double Score)>();
            foreach (var id in words.Keys.Concat(meaning.Keys.Where(id => !words.ContainsKey(id))))
            {
                var byWords = words.GetValueOrDefault(id);
                scored.Add((id, hybrid
                    ? (MeaningWeight * meaning.GetValueOrDefault(id)) + (WordsWeight * Math.Min(byWords, bestWords > 0 ? byWords / bestWords * bestMeaning : 0))
                    : byWords));
            }

            var shown = scored;
            if (options.Judge is null)
            {
                shown = [.. scored.Where(item => meaning.ContainsKey(item.Id) || words.GetValueOrDefault(item.Id) >= MinimumWordsScore)];
                if (shown.Count == 0)
                {
                    shown = [.. scored.Where(item => words.ContainsKey(item.Id))];
                }
            }

            var kept = index.Load(kind, shown)
                .Select(hit => hit with { Words = words.GetValueOrDefault(hit.Id), Meaning = meaning.GetValueOrDefault(hit.Id) });
            if (options.Judge is { } judge)
            {
                kept = kept.Select(judge).OfType<KnowledgeHit>();
            }

            // The minimum comes before the fading: it asks whether the text matches, not how old it is.
            // The results of a kind are chosen for difference already here. Cut by score first, two that
            // say the same could be all a kind brings to a short list.
            hits.AddRange(Diversify([.. kept.Select(hit => Fade(hit, now)).OrderByDescending(hit => hit.Score)], limit));
        }

        return Diversify([.. hits.OrderByDescending(hit => hit.Score)], limit);
    }

    /// <summary>
    /// The vector of the question, or null when the provider failed or took longer than
    /// <paramref name="timeout"/>. Null means: go on by words.
    /// </summary>
    private async Task<float[]?> EmbedQuestionAsync(IEmbedder embedder, string query, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        // On the search's clock, so that a test can say when the time for meaning is over.
        using var timer = timeout is { } wait ? new CancellationTokenSource(wait, time) : null;
        using var limit = timer is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);

        try
        {
            return (await embedder.EmbedAsync([query], limit.Token).ConfigureAwait(false))[0];
        }
        catch (EmbeddingException ex)
        {
            // Words still work.
            LogSemanticFailed(logger, ex);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The time given for meaning is over, not the search: words still work.
            LogSemanticSlow(logger);
            return null;
        }
    }

    /// <summary>
    /// The full-text score as a number between zero and one. FTS5 gives a negative number, and more
    /// negative is better.
    /// </summary>
    private static double FromBm25(double bm25)
    {
        var relevance = -bm25;
        return relevance > 0 ? relevance / (1 + relevance) : 0;
    }

    /// <summary>
    /// A result that fades counts half after <see cref="HalfLifeDays"/>, a quarter after twice as long.
    /// Whether it fades is decided where it is stored (<see cref="KnowledgeKind.FadesSql"/>).
    /// </summary>
    private static KnowledgeHit Fade(KnowledgeHit hit, long now)
    {
        if (!hit.Fades)
        {
            return hit;
        }

        // A time in the future, from a feed with a wrong clock, is today.
        var ageDays = Math.Max(0, now - hit.Time) / MillisecondsPerDay;
        return hit with { Score = hit.Score * Math.Exp(-Math.Log(2) / HalfLifeDays * ageDays) };
    }

    /// <summary>
    /// Puts the final list together one result at a time (maximal marginal relevance): each time the
    /// result with the best match that is least like those already chosen. Two memories that say the
    /// same thing therefore do not both stand at the top while a different result waits below.
    /// </summary>
    /// <remarks>
    /// Likeness is the share of words two texts have in common (Jaccard). The match is measured against
    /// the best score of the list, so that the choice does not depend on how large the scores are.
    /// </remarks>
    private static List<KnowledgeHit> Diversify(List<KnowledgeHit> ranked, int limit)
    {
        if (ranked.Count <= 2)
        {
            // Nothing to choose between: the best stays first whatever the other is like.
            return [.. ranked.Take(limit)];
        }

        var best = ranked[0].Score;
        var words = ranked.ConvertAll(hit => WordsOf(hit.Title + " " + hit.Body));
        var likeness = new double[ranked.Count];
        var left = Enumerable.Range(0, ranked.Count).ToList();
        var chosen = new List<KnowledgeHit>();
        while (chosen.Count < limit && left.Count > 0)
        {
            var pick = left[0];
            var pickValue = double.NegativeInfinity;
            foreach (var candidate in left)
            {
                var match = best > 0 ? ranked[candidate].Score / best : 1;
                var value = (DiversityLambda * match) - ((1 - DiversityLambda) * likeness[candidate]);
                // Equal values: the earlier, better ranked one stays ahead.
                if (value > pickValue)
                {
                    pick = candidate;
                    pickValue = value;
                }
            }

            chosen.Add(ranked[pick]);
            left.Remove(pick);
            foreach (var candidate in left)
            {
                likeness[candidate] = Math.Max(likeness[candidate], Jaccard(words[candidate], words[pick]));
            }
        }

        return chosen;
    }

    /// <summary>
    /// How alike two texts are, between zero and one: the share of words they have in common (Jaccard).
    /// The measure <see cref="Diversify"/> chooses by; one for texts that hold the same words.
    /// </summary>
    internal static double Likeness(string one, string other) => Jaccard(WordsOf(one), WordsOf(other));

    /// <summary>
    /// The different words of a text, in lower case: every run of letters and digits. The splitter
    /// behind <see cref="Likeness"/>, for a caller that must compare the same way.
    /// </summary>
    internal static HashSet<string> WordsOf(string text)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var start = -1;
        for (var index = 0; index <= text.Length; index++)
        {
            if (index < text.Length && char.IsLetterOrDigit(text[index]))
            {
                start = start < 0 ? index : start;
            }
            else if (start >= 0)
            {
                words.Add(text[start..index].ToLowerInvariant());
                start = -1;
            }
        }

        return words;
    }

    private static double Jaccard(HashSet<string> one, HashSet<string> other)
    {
        if (one.Count == 0 || other.Count == 0)
        {
            return 0;
        }

        var shared = one.Count(other.Contains);
        return (double)shared / (one.Count + other.Count - shared);
    }

    private static IEnumerable<(string Id, double Similarity)> Nearest(IReadOnlyList<(string Id, float[] Vector)> vectors, float[] query, int count)
    {
        var scored = new List<(string Id, double Similarity)>();
        foreach (var (id, vector) in vectors)
        {
            // A vector of another length comes from another model and cannot be compared.
            if (vector.Length != query.Length)
            {
                continue;
            }

            double dot = 0;
            for (var position = 0; position < vector.Length; position++)
            {
                dot += vector[position] * query[position];
            }

            if (dot >= MinimumSimilarity)
            {
                scored.Add((id, dot));
            }
        }

        return scored.OrderByDescending(item => item.Similarity).Take(count);
    }

    /// <summary>The words score of every item of a kind that words found, itself or in one of its pieces.</summary>
    private Dictionary<string, double> WordScores(KnowledgeKind kind, string query, int candidates)
    {
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (id, bm25) in index.Keyword(kind, query, candidates))
        {
            scores[id] = FromBm25(bm25);
        }

        if (kind.HasPieces)
        {
            foreach (var (id, bm25) in index.PieceKeyword(kind, query, candidates))
            {
                scores[id] = Math.Max(scores.GetValueOrDefault(id), FromBm25(bm25));
            }
        }

        return scores;
    }

    /// <summary>The likeness in meaning of every item of a kind that is close enough to the query, itself or in one of its pieces.</summary>
    private Dictionary<string, double> MeaningScores(KnowledgeKind kind, string embedder, float[] queryVector, int candidates)
    {
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (id, similarity) in Nearest(index.Vectors(kind, embedder), queryVector, candidates))
        {
            scores[id] = similarity;
        }

        if (kind.HasPieces)
        {
            foreach (var (id, similarity) in Nearest(index.PieceVectors(kind, embedder), queryVector, candidates))
            {
                scores[id] = Math.Max(scores.GetValueOrDefault(id), similarity);
            }
        }

        return scores;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Search by meaning failed; the search used words only.")]
    private static partial void LogSemanticFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "The embedding provider did not answer in the time a search had; the search used words only.")]
    private static partial void LogSemanticSlow(ILogger logger);
}

/// <summary>What one search does differently from the usual one.</summary>
public sealed record SearchOptions
{
    public static SearchOptions Usual { get; } = new();

    /// <summary>
    /// The longest the search waits for the embedding of the question. After that it goes on by words
    /// alone, as it does when the provider fails. Null waits as long as the provider takes.
    /// </summary>
    /// <remarks>
    /// For a search nobody asked for (recall before a turn): a slow embedding provider must not hold
    /// the user's message back.
    /// </remarks>
    public TimeSpan? MeaningTimeout { get; init; }

    /// <summary>
    /// The text the search by words reads, when that is not the question itself. The search by meaning
    /// always reads the question.
    /// </summary>
    public string? Words { get; init; }

    /// <summary>
    /// Asked of every result that words or meaning found, before the best are chosen: the result to
    /// keep, or null to drop it. The result it returns may carry another score, and is ranked by that.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With a judge the search asks no minimum words score itself. For a caller with a bar of its own
    /// (recall): dropped after the search, a result would already have taken the place of one the
    /// caller wants, in its kind and in the list of all kinds.
    /// </para>
    /// <para>
    /// The judge sees <see cref="KnowledgeHit.Words"/> and <see cref="KnowledgeHit.Meaning"/>, and the
    /// score before any fading.
    /// </para>
    /// </remarks>
    public Func<KnowledgeHit, KnowledgeHit?>? Judge { get; init; }
}

