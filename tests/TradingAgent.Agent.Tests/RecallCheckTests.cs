using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TradingAgent.Agent.Knowledge;
using TradingAgent.Agent.Memory;
using TradingAgent.Core.Memory;
using TradingAgent.Core.Settings;
using TradingAgent.Data;
using TradingAgent.Data.Knowledge;
using TradingAgent.Data.News;
using TradingAgent.Data.Trading;
using Xunit;

namespace TradingAgent.Agent.Tests;

/// <summary>One way to search the stored knowledge, reduced to what the check compares: ids, best first.</summary>
internal interface IRecallRetriever
{
    string Name { get; }

    Task<IReadOnlyList<string>> SearchAsync(string query, CancellationToken cancellationToken);
}

/// <summary>The production search, as it is now.</summary>
internal sealed class BuiltInRetriever(KnowledgeSearch search) : IRecallRetriever
{
    public string Name => "BuiltIn";

    public async Task<IReadOnlyList<string>> SearchAsync(string query, CancellationToken cancellationToken) =>
        [.. (await search.SearchAsync(KnowledgeIndex.Kinds, query, RecallCheckTests.ResultLimit, cancellationToken)).Select(hit => hit.Id)];
}

/// <summary>
/// A copy of what <c>KnowledgeSearch.SearchAsync</c> did when this check was written: the keyword
/// ranking and the nearest vectors joined by reciprocal rank fusion, per kind, then the best of all
/// kinds. It stays as it was when the production search changes, so that the check keeps a fixed
/// point to compare with. It calls the index and the embedder, never <c>KnowledgeSearch</c>.
/// </summary>
/// <remarks>
/// The production search was rewritten since (weighted scores, a minimum score, fading, diversity).
/// Only the calls into the index were adapted here, never the ranking: this copy is the baseline the
/// rewrite must not fall below.
/// </remarks>
internal sealed class TodayRetriever(KnowledgeIndex index, EmbedderResolver embedders) : IRecallRetriever
{
    // The constants of the search that was in production then, copied.
    private const double RankConstant = 60;
    private const double MinimumSimilarity = 0.25;

    public string Name => "Today";

    public async Task<IReadOnlyList<string>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        const int Limit = RecallCheckTests.ResultLimit;
        var embedder = embedders.Resolve();
        float[]? queryVector = null;
        if (embedder is not null)
        {
            try
            {
                queryVector = (await embedder.EmbedAsync([query], cancellationToken))[0];
            }
            catch (EmbeddingException)
            {
                // Words still work, as in production.
            }
        }

        var hits = new List<KnowledgeHit>();
        foreach (var kind in KnowledgeIndex.Kinds)
        {
            var scores = new Dictionary<string, double>(StringComparer.Ordinal);
            var rank = 0;
            foreach (var (id, _) in index.Keyword(kind, query, Limit * 3))
            {
                scores[id] = 1 / (RankConstant + ++rank);
            }

            if (queryVector is not null && embedder is not null)
            {
                rank = 0;
                foreach (var (id, _) in Nearest(index.Vectors(kind, embedder.Name), queryVector, Limit * 3))
                {
                    scores[id] = scores.GetValueOrDefault(id) + (1 / (RankConstant + ++rank));
                }
            }

            hits.AddRange(index.Load(kind, [.. scores.OrderByDescending(pair => pair.Value).Take(Limit).Select(pair => (pair.Key, pair.Value))]));
        }

        return [.. hits.OrderByDescending(hit => hit.Score).Take(Limit).Select(hit => hit.Id)];
    }

    private static IEnumerable<(string Id, double Similarity)> Nearest(IReadOnlyList<(string Id, float[] Vector)> vectors, float[] query, int count)
    {
        var scored = new List<(string Id, double Similarity)>();
        foreach (var (id, vector) in vectors)
        {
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
}

/// <summary>
/// The search behind the agent's tools when the memory kit runs: the built-in search with what the kit
/// finds merged in (<see cref="MergedSearch"/>), every kind, no facts.
/// </summary>
internal sealed class MergedRetriever(MergedSearch search) : IRecallRetriever
{
    public string Name => "Merged";

    public async Task<IReadOnlyList<string>> SearchAsync(string query, CancellationToken cancellationToken) =>
        [.. (await search.SearchAsync(KnowledgeIndex.Kinds, query, RecallCheckTests.ResultLimit, withFacts: false, cancellationToken)).Select(item => item.Id)];
}

/// <summary>What one retriever scored over all questions in one mode.</summary>
internal sealed record RecallScore(string Mode, string Retriever, double HitRateAt5, double MeanReciprocalRank, double MillisecondsPerQuery, IReadOnlyList<string> Missed);

/// <summary>
/// A temporary database holding the whole corpus, and the search set up in one of the modes. The ids
/// the repositories made are kept by key, so that a question can be checked against them.
/// </summary>
internal sealed class RecallScenario : IDisposable
{
    private readonly KnowledgeHarness _harness = new();
    private readonly HttpClient? _http;
    private readonly Dictionary<string, string> _ids = new(StringComparer.Ordinal);
    private readonly EmbeddingIndexer _indexer;

    private RecallScenario(string mode, HttpMessageHandler? handler, string? baseUrl, string? model)
    {
        Mode = mode;
        _http = handler is null ? null : new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromMinutes(2) };
        _harness.Settings.SetValue(SettingKeys.EmbeddingDeferWhenGaming, false);
        if (_http is not null)
        {
            _harness.Settings.SetValue(SettingKeys.EmbeddingProvider, EmbedderResolver.Custom);
            _harness.Settings.SetValue(SettingKeys.EmbeddingBaseUrl, baseUrl!);
            _harness.Settings.SetValue(SettingKeys.EmbeddingModel, model!);
        }

        Embedders = new EmbedderResolver(_harness.Settings, _harness.Secrets, _http ?? new HttpClient(new NoNetwork()));
        _indexer = new EmbeddingIndexer(_harness.Index, Embedders, _harness.Settings, NullLogger<EmbeddingIndexer>.Instance);
        Search = new KnowledgeSearch(_harness.Index, Embedders, _harness.Clock, NullLogger<KnowledgeSearch>.Instance);
        BuiltIn = new BuiltInRetriever(Search);
        Provider = new BuiltInMemoryProvider(_harness.Memories, Search, _harness.Index);
        Today = new TodayRetriever(_harness.Index, Embedders);
    }

    public string Mode { get; }

    public EmbedderResolver Embedders { get; }

    public KnowledgeSearch Search { get; }

    public IRecallRetriever BuiltIn { get; }

    /// <summary>The memory provider over the same corpus and the same search, for the check of the recall bar.</summary>
    public BuiltInMemoryProvider Provider { get; }

    public IRecallRetriever Today { get; }

    /// <summary>How many items got a vector. Zero in the words-only mode.</summary>
    public int Embedded { get; private set; }

    /// <summary>The database and repositories behind the scenario, for a provider that mirrors them.</summary>
    public KnowledgeHarness Harness => _harness;

    /// <summary>The key of the item with this id.</summary>
    public string KeyOf(string id) => _ids.First(pair => pair.Value == id).Key;

    public static Task<RecallScenario> WordsOnlyAsync(CancellationToken cancellationToken) =>
        CreateAsync("words only", null, null, null, cancellationToken);

    public static Task<RecallScenario> StubAsync(CancellationToken cancellationToken) =>
        CreateAsync("stub vectors", new MeaningStubHandler(), "http://meaning-stub.invalid/v1", "meaning-stub", cancellationToken);

    /// <param name="baseUrl">The embedding server.</param>
    /// <param name="model">Its model.</param>
    /// <param name="cancellationToken">Ends the indexing.</param>
    /// <param name="cacheRequests">
    /// True to answer a request the app made before from a cache, so that the retrievers share one
    /// embedding per question and the embedding server is asked less.
    /// </param>
    public static Task<RecallScenario> LiveAsync(string baseUrl, string model, CancellationToken cancellationToken, bool cacheRequests = false) =>
        CreateAsync($"live {model}", cacheRequests ? new CachingHandler(new HttpClientHandler()) : new HttpClientHandler(), baseUrl, model, cancellationToken);

    public bool IsAnswer(string id, RecallQuestion question) => question.Answers.Any(key => _ids.TryGetValue(key, out var answer) && answer == id);

    public void Dispose()
    {
        _indexer.Dispose();
        _http?.Dispose();
        _harness.Dispose();
    }

    private static async Task<RecallScenario> CreateAsync(string mode, HttpMessageHandler? handler, string? baseUrl, string? model, CancellationToken cancellationToken)
    {
        var scenario = new RecallScenario(mode, handler, baseUrl, model);
        try
        {
            scenario.Seed();
            scenario.Embedded = await scenario._indexer.RunOnceAsync(cancellationToken);
            return scenario;
        }
        catch
        {
            scenario.Dispose();
            throw;
        }
    }

    private void Seed()
    {
        var trades = new TradeRepository(_harness.Database, _harness.Clock);
        var orders = new MirrorOrderRepository(_harness.Database, _harness.Clock);
        _harness.News.AddSource("Wire", "https://news.example.com/feed");
        var source = _harness.News.ListSources()[0].Id;
        var published = _harness.Clock.Now.ToUnixTimeMilliseconds();
        var number = 0;
        foreach (var item in RecallCorpus.Items)
        {
            number++;
            switch (item.Kind)
            {
                case RecallCorpus.Memory:
                    _ids[item.Key] = _harness.Memories.Add(item.Title, item.Text, MemoryOrigin.AgentChat).Id;
                    break;
                case RecallCorpus.Strategy:
                    _ids[item.Key] = _harness.Strategies.Save(new StrategyDraft(item.Title, item.Text)).Strategy.Id;
                    break;
                case RecallCorpus.News:
                    _harness.News.Insert(source, new NewArticle($"https://news.example.com/{item.Key}", item.Title, item.Text, published, []));
                    _ids[item.Key] = _harness.News.Recent(100).First(article => article.Title == item.Title).Id;
                    break;
                case RecallCorpus.Lesson:
                    var parts = item.Title.Split('|');
                    var order = orders.Insert(
                        new ExchangeOrder($"recall-{number}", null, parts[0], "sell", "market", "filled", 1m, 1m, null, 100m, published, published),
                        null,
                        ownOrder: false);
                    var result = new TradeResult(order, parts[0], "buy", 100, parts[1] == "profit" ? 105 : 95, parts[1] == "profit" ? 5 : -5, parts[1] == "profit" ? 5 : -5, published - 3_600_000, published);
                    Assert.True(trades.InsertLesson(result, item.Text, "{}"));
                    _ids[item.Key] = _harness.Database.First("SELECT id FROM trade_lessons WHERE order_id = $order;", reader => reader.GetString(0), ("$order", order))!;
                    break;
                case RecallCorpus.Pattern:
                    var words = item.Title.Split(' ');
                    trades.ReplacePattern(item.Title, "indicator", item.Text, "{}", 0.6, 20, 0.5, 12, words[0], words[1].TrimEnd(':'));
                    _ids[item.Key] = _harness.Database.First("SELECT id FROM trading_patterns WHERE pattern_name = $name;", reader => reader.GetString(0), ("$name", item.Title))!;
                    break;
                default:
                    throw new InvalidOperationException($"Unknown kind {item.Kind}.");
            }
        }
    }

    /// <summary>Answers a request whose body it saw before with the answer it got then.</summary>
    private sealed class CachingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly Dictionary<string, (byte[] Body, string Type)> _answers = new(StringComparer.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            (byte[] Body, string Type) answer;
            bool known;
            lock (_answers)
            {
                known = _answers.TryGetValue(key, out answer);
            }

            if (!known)
            {
                using var response = await base.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    return new HttpResponseMessage(response.StatusCode) { Content = new StringContent("{}") };
                }

                answer = (await response.Content.ReadAsByteArrayAsync(cancellationToken), response.Content.Headers.ContentType?.MediaType ?? "application/json");
                lock (_answers)
                {
                    _answers[key] = answer;
                }
            }

            var content = new ByteArrayContent(answer.Body);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(answer.Type);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };
        }
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The words-only mode must not call an embedding server.");
    }
}

/// <summary>
/// An embedding server for the recall check that is not a model. A text becomes a vector of hashed
/// letter triples (so that words of one stem are close) plus a few dimensions for hand-made groups of
/// related words (so that "borrowed money multiplier" and "leverage" are close). That gives the
/// search something of meaning to find, deterministically and without a network, but it says nothing
/// about how a real model would do: the groups were written by someone who had read the questions.
/// </summary>
internal sealed class MeaningStubHandler : HttpMessageHandler
{
    private const int TripleDimensions = 256;

    private static readonly string[][] _groups =
    [
        ["leverag", "margin", "borrow", "multipl", "3x"],
        ["risk", "stake", "equity", "capital", "sizing", "size"],
        ["coin", "token", "watch", "altcoin"],
        ["rally", "surge", "pump", "spike", "chase"],
        ["liquidat", "forced", "wiped"],
        ["cpi", "inflat", "fomc", "economic", "macro", "central"],
        ["averag", "schedul", "weekly", "monday", "fixed", "regardless"],
        ["fund", "crowd", "longs", "pile"],
        ["stablecoin", "usdt", "tether", "dollar", "cash", "mint"],
        ["hack", "breach", "stole", "stolen", "attacker", "theft"],
        ["rsi", "strength", "oversold", "overbought"],
        ["revers", "fade", "against", "retrace", "pullback"],
        ["fee", "commission"],
        ["weekend", "sunday", "saturday", "thin"],
        ["stop", "stops"],
        ["resistance", "ceiling", "breakout"],
    ];

    /// <summary>The vector of a text, before the client normalizes it.</summary>
    public static float[] Vector(string text)
    {
        var vector = new float[TripleDimensions + _groups.Length];
        foreach (var word in text.ToLowerInvariant().Split([' ', '.', ',', ';', ':', '%', '-', '|', '(', ')'], StringSplitOptions.RemoveEmptyEntries))
        {
            var padded = $"^{word}$";
            for (var start = 0; start + 3 <= padded.Length; start++)
            {
                vector[(int)(Fnv(padded.AsSpan(start, 3)) % TripleDimensions)] += 1;
            }

            for (var group = 0; group < _groups.Length; group++)
            {
                if (_groups[group].Any(stem => word.StartsWith(stem, StringComparison.Ordinal)))
                {
                    vector[TripleDimensions + group] += 4;
                }
            }
        }

        return vector;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var items = body.RootElement.GetProperty("input").EnumerateArray()
            .Select((text, index) => $$"""{"index":{{index}},"embedding":[{{string.Join(',', Vector(text.GetString()!).Select(value => value.ToString(CultureInfo.InvariantCulture)))}}]}""");
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("{\"data\":[" + string.Join(',', items) + "]}", Encoding.UTF8, "application/json"),
        };
    }

    // string.GetHashCode differs between runs; a check that is repeated needs a hash that does not.
    private static uint Fnv(ReadOnlySpan<char> text)
    {
        var hash = 2166136261u;
        foreach (var character in text)
        {
            hash = (hash ^ character) * 16777619u;
        }

        return hash;
    }
}

/// <summary>
/// The recall check: how well the knowledge search finds the item that answers a question. It exists
/// so that a change to the search is judged by numbers. Run it on its own with
/// <c>dotnet test tests/TradingAgent.Agent.Tests --filter "FullyQualifiedName~RecallCheck"</c>; the
/// tables go to the test output.
/// </summary>
/// <remarks>
/// <para>
/// The live mode needs an OpenAI-compatible embedding server. Set <c>TRADINGAGENT_LIVE_EMBEDDINGS=1</c>,
/// and optionally <c>TRADINGAGENT_EMBEDDING_URL</c> (default: Ollama, <c>http://localhost:11434/v1</c>) and
/// <c>TRADINGAGENT_EMBEDDING_MODEL</c> (default <c>nomic-embed-text</c>).
/// </para>
/// <para>
/// The three-way check also runs the memory kit, with <c>TRADINGAGENT_LIVE_TESTS=1</c>; see
/// <see cref="LiveKitEnvironment"/> for what it needs and for its default embedding server.
/// </para>
/// </remarks>
[Collection(LiveKitGroup.Name)]
public sealed class RecallCheckTests(ITestOutputHelper output, LiveKitEnvironment environment)
{
    /// <summary>How many results are asked for. Hit rate at 5 looks at the first five of them.</summary>
    internal const int ResultLimit = 10;

    /// <summary>
    /// The hit rate at 5 of the words-only search (measured: 18 of 22 questions; 17 before the search
    /// ranked by score). A change that makes word search find less than this fails the check. Raise it
    /// when the search gets better.
    /// </summary>
    internal const double WordsOnlyHitRateFloor = 18.0 / 22.0;

    [Fact]
    public async Task Words_only_search_does_not_fall_below_its_floor()
    {
        using var scenario = await RecallScenario.WordsOnlyAsync(TestContext.Current.CancellationToken);

        var scores = await ScoreBothAsync(scenario);

        Assert.Equal(0, scenario.Embedded);
        Assert.True(
            scores.BuiltIn.HitRateAt5 >= WordsOnlyHitRateFloor - 1e-9,
            $"Hit rate at 5 fell to {scores.BuiltIn.HitRateAt5:F3}; the floor is {WordsOnlyHitRateFloor:F3}. Missed: {string.Join("; ", scores.BuiltIn.Missed)}");
    }

    /// <summary>
    /// The production search against the copy of the search it replaced, on the same questions. It may
    /// rank differently; it may not find less. When this fails, tune the search, not the assertion.
    /// </summary>
    [Fact]
    public async Task Built_in_is_not_worse_than_today_in_every_mode_that_runs_by_default()
    {
        foreach (var create in new Func<CancellationToken, Task<RecallScenario>>[] { RecallScenario.WordsOnlyAsync, RecallScenario.StubAsync })
        {
            using var scenario = await create(TestContext.Current.CancellationToken);

            var (today, builtIn) = await ScoreBothAsync(scenario);

            Assert.True(
                builtIn.HitRateAt5 >= today.HitRateAt5 - 1e-9,
                $"{scenario.Mode}: hit rate at 5 is {builtIn.HitRateAt5:F3}, below the {today.HitRateAt5:F3} of the search before. Missed: {string.Join("; ", builtIn.Missed)}");
            Assert.True(
                builtIn.MeanReciprocalRank >= today.MeanReciprocalRank - 1e-9,
                $"{scenario.Mode}: mean reciprocal rank is {builtIn.MeanReciprocalRank:F3}, below the {today.MeanReciprocalRank:F3} of the search before.");
        }
    }

    [Fact]
    public async Task Stub_vectors_search_prints_its_scores()
    {
        using var scenario = await RecallScenario.StubAsync(TestContext.Current.CancellationToken);

        await ScoreBothAsync(scenario);

        Assert.Equal(RecallCorpus.Items.Count, scenario.Embedded);
    }

    [Fact]
    public async Task Live_embedding_server_prints_its_scores()
    {
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("TRADINGAGENT_LIVE_EMBEDDINGS") == "1",
            "Set TRADINGAGENT_LIVE_EMBEDDINGS=1 (and TRADINGAGENT_EMBEDDING_URL, TRADINGAGENT_EMBEDDING_MODEL) to use a real embedding server.");
        var defaults = EmbedderResolver.DefaultsFor(EmbedderResolver.Ollama);
        var url = Environment.GetEnvironmentVariable("TRADINGAGENT_EMBEDDING_URL") is { Length: > 0 } given ? given : defaults.BaseUrl;
        var model = Environment.GetEnvironmentVariable("TRADINGAGENT_EMBEDDING_MODEL") is { Length: > 0 } named ? named : defaults.Model;
        using var scenario = await RecallScenario.LiveAsync(url, model, TestContext.Current.CancellationToken);

        var scores = await ScoreBothAsync(scenario);

        Assert.Equal(RecallCorpus.Items.Count, scenario.Embedded);
        Assert.True(scores.BuiltIn.HitRateAt5 > 0, "The live search found nothing.");
    }

    /// <summary>
    /// The search before the upgrade, the built-in search, and the built-in search merged with the memory
    /// kit, over the corpus mirrored into the real kit, on the real embedding server. Prints the table;
    /// asserts only that each found something.
    /// </summary>
    /// <remarks>
    /// The app's vector of each question is asked of the server once, before the retrievers run, and taken
    /// from a cache by all three: that spares the server (it is someone's own) and keeps the comparison
    /// fair. So "ms/query" leaves the app's query embedding out; its time is printed on its own. The
    /// kit's own query embedding is not cached and is part of Merged's time.
    /// </remarks>
    [Fact]
    public async Task Live_three_way_check_with_the_memory_kit_prints_its_scores()
    {
        LiveKitEnvironment.SkipUnlessLive();
        var cancellation = TestContext.Current.CancellationToken;
        var real = await environment.RealEmbeddingsAsync();
        var requests = real.Requests;
        using var scenario = await RecallScenario.LiveAsync(real.Url, LiveKitEnvironment.EmbeddingModel, cancellation, cacheRequests: true);
        Assert.Equal(RecallCorpus.Items.Count, scenario.Embedded);
        var embedder = scenario.Embedders.Resolve()!;
        var embedding = Stopwatch.StartNew();
        foreach (var question in RecallCorpus.Questions)
        {
            await embedder.EmbedAsync([question.Text], cancellation);
        }

        var embedMs = embedding.Elapsed.TotalMilliseconds / RecallCorpus.Questions.Count;
        await using var kit = new LiveKitHarness(real.Url, LiveKitEnvironment.EmbeddingModel, knowledge: scenario.Harness);
        var started = await kit.StartAsync();

        var fed = Stopwatch.StartNew();
        var before = real.Requests;
        var progress = await kit.Feeder.RunOnceAsync(cancellation);
        fed.Stop();
        var feedRequests = real.Requests - before;
        Assert.Equal(RecallCorpus.Items.Count, progress.Kinds.Sum(kind => kind.Mirrored));
        var merged = new MergedRetriever(new MergedSearch(scenario.Search, scenario.Harness.Index, kit.Manager));

        var scores = new List<RecallScore>();
        foreach (var retriever in new[] { scenario.Today, scenario.BuiltIn, merged })
        {
            scores.Add(await ScoreAsync(scenario, retriever));
        }

        output.WriteLine($"Three-way recall check, {scenario.Mode}, {RecallCorpus.Items.Count} items, {RecallCorpus.Questions.Count} questions");
        output.WriteLine($"{"retriever",-10}{"hit@5",8}{"MRR",8}{"ms/query",10}");
        foreach (var score in scores)
        {
            output.WriteLine($"{score.Retriever,-10}{score.HitRateAt5,8:F3}{score.MeanReciprocalRank,8:F3}{score.MillisecondsPerQuery,10:F2}");
        }

        output.WriteLine($"The app's query embedding, not in ms/query: {embedMs:F2} ms per question.");
        foreach (var score in scores)
        {
            foreach (var missed in score.Missed)
            {
                output.WriteLine($"  {score.Retriever} missed in the first five: {missed}");
            }
        }

        output.WriteLine($"Kit start to ready: {started.TotalMilliseconds:F0} ms. First feeding: {RecallCorpus.Items.Count} items in {fed.Elapsed.TotalSeconds:F2} s, {feedRequests} embedding requests.");
        output.WriteLine($"Embedding requests by this check: {real.Requests - requests}; by this test run so far: {real.Requests}.");
        Assert.All(scores, score => Assert.True(score.HitRateAt5 > 0, $"{score.Retriever} found nothing."));
    }

    private async Task<(RecallScore Today, RecallScore BuiltIn)> ScoreBothAsync(RecallScenario scenario)
    {
        var today = await ScoreAsync(scenario, scenario.Today);
        var builtIn = await ScoreAsync(scenario, scenario.BuiltIn);
        output.WriteLine($"{"mode",-24}{"retriever",-10}{"hit@5",8}{"MRR",8}{"ms/query",10}");
        foreach (var score in new[] { today, builtIn })
        {
            output.WriteLine($"{score.Mode,-24}{score.Retriever,-10}{score.HitRateAt5,8:F3}{score.MeanReciprocalRank,8:F3}{score.MillisecondsPerQuery,10:F2}");
        }

        foreach (var missed in builtIn.Missed)
        {
            output.WriteLine($"  missed in the first five: {missed}");
        }

        return (today, builtIn);
    }

    private static async Task<RecallScore> ScoreAsync(RecallScenario scenario, IRecallRetriever retriever)
    {
        var cancellation = TestContext.Current.CancellationToken;
        // One search first, so that the first query does not pay for start-up.
        await retriever.SearchAsync(RecallCorpus.Questions[0].Text, cancellation);

        var hits = 0;
        var reciprocal = 0.0;
        double elapsed = 0;
        var missed = new List<string>();
        foreach (var question in RecallCorpus.Questions)
        {
            var started = Stopwatch.GetTimestamp();
            var ranking = await retriever.SearchAsync(question.Text, cancellation);
            elapsed += Stopwatch.GetElapsedTime(started).TotalMilliseconds;

            var position = ranking.Select((id, index) => (id, index)).FirstOrDefault(item => scenario.IsAnswer(item.id, question), (id: string.Empty, index: -1)).index;
            if (position is >= 0 and < 5)
            {
                hits++;
            }
            else
            {
                missed.Add($"[{(question.SharesWords ? "words" : "meaning")}] {question.Text}");
            }

            if (position >= 0)
            {
                reciprocal += 1.0 / (position + 1);
            }
        }

        var count = RecallCorpus.Questions.Count;
        return new RecallScore(scenario.Mode, retriever.Name, (double)hits / count, reciprocal / count, elapsed / count, missed);
    }
}
