using System.Globalization;
using TradingAgent.Agent.Knowledge;
using TradingAgent.Agent.Memory;
using TradingAgent.Core.Memory;
using TradingAgent.Data.Knowledge;
using Xunit;

namespace TradingAgent.Agent.Tests;

/// <summary>
/// The check of the recall bar: what <see cref="BuiltInMemoryProvider.RecallAsync"/> attaches to the
/// questions of the recall check, and to small talk, and how the words score of an answer grows with
/// the collection. It exists so that the constants of the bar are changed by numbers. Run it on its own with
/// <c>dotnet test tests/TradingAgent.Agent.Tests --filter "FullyQualifiedName~RecallBar"</c>; the tables
/// go to the test output.
/// </summary>
/// <remarks>
/// The corpus is the one of <see cref="RecallCheckTests"/>. News is never recalled, so a question that
/// only a news article answers is expected to recall nothing. The stub vectors are not a model: the
/// numbers of that mode say that the bar is applied, not that it is right for a real model.
/// </remarks>
public sealed class RecallBarTests(ITestOutputHelper output)
{
    /// <summary>
    /// Of the 22 questions, how many recall an answer by words alone (measured: 11). Five questions
    /// are answered by a news article only and are meant to recall nothing. Of the other six that
    /// fail, five are paraphrases, which words cannot find.
    /// </summary>
    internal const int WordsOnlyFloor = 11;

    /// <summary>
    /// Of the 8 questions that use the words of an answer that is not news, how many recall it by words
    /// alone (measured: 7). The eighth, "maximum leverage allowed", shares one word with its answer and
    /// has three telling words, so the rule of shared words leaves it out.
    /// </summary>
    internal const int WordsOnlySharingWordsFloor = 7;

    /// <summary>Messages that ask for nothing the app could remember.</summary>
    internal static readonly string[] SmallTalk =
    [
        "hello",
        "thanks, that helps",
        "what time is it",
        "ok great, thank you",
        "good morning",
        "can you help me?",
        "yes please do that",
        "how are you doing today",
        "that's all for now, bye",
    ];

    /// <summary>Pointed questions of one or two telling words, each with the items that answer it.</summary>
    internal static readonly RecallQuestion[] ShortQuestions =
    [
        new("what's my max leverage?", true, "m-leverage"),
        new("should I buy SOL?", true, "m-sol-beta", "m-watchlist"),
        new("how is the BTC funding?", true, "m-funding", "p-funding", "s-funding", "l-funding"),
        new("and on the weekend?", true, "m-weekend", "l-weekend", "p-weekend"),
    ];

    /// <summary>
    /// Questions that each share two or three telling words with the one memory of the corpus that
    /// answers them. With these the score is measured as the collection grows.
    /// </summary>
    internal static readonly RecallQuestion[] SizeProbes =
    [
        new("what is my leverage limit on a position?", true, "m-leverage"),
        new("is the funding on BTC high?", true, "m-funding"),
        new("do I trade on weekends with thin books?", true, "m-weekend"),
        new("where should the stop loss go?", true, "m-stop"),
        new("what reward to risk ratio do I ask for", true, "m-reward"),
        new("daily loss limit stop opening new positions", true, "m-daily-loss"),
        new("which timeframe do I prefer for entries", true, "m-timeframe"),
        new("can I trade around the CPI release", true, "m-macro"),
    ];

    /// <summary>The numbers of stored memories at which the score of an answer is measured.</summary>
    private static readonly int[] _sizes = [1, 2, 3, 4, 5, 6, 8, 10, 15, 20, 30, 40];

    private static readonly KnowledgeKind[] _kinds =
    [
        KnowledgeIndex.Find(KnowledgeKinds.Memory)!,
        KnowledgeIndex.Find(KnowledgeKinds.TradeLesson)!,
        KnowledgeIndex.Find(KnowledgeKinds.Pattern)!,
        KnowledgeIndex.Find(KnowledgeKinds.Strategy)!,
    ];

    [Fact]
    public async Task By_words_small_talk_recalls_nothing_and_a_question_in_the_words_of_its_answer_recalls_it()
    {
        using var scenario = await RecallScenario.WordsOnlyAsync(TestContext.Current.CancellationToken);

        var score = await ScoreAsync(scenario);

        Assert.Equal(0, score.SmallTalkItems);
        Assert.Equal(0, score.News);
        Assert.True(
            score.AnsweredSharingWords >= WordsOnlySharingWordsFloor,
            $"Only {score.AnsweredSharingWords} questions in the words of their answer recalled it; the floor is {WordsOnlySharingWordsFloor}.");
        Assert.True(score.Answered >= WordsOnlyFloor, $"Only {score.Answered} questions recalled an answer; the floor is {WordsOnlyFloor}.");
        Assert.Equal(ShortQuestions.Length, score.ShortAnswered);
    }

    [Fact]
    public async Task With_stub_vectors_small_talk_recalls_nothing_and_no_question_recalls_less_than_by_words()
    {
        using var words = await RecallScenario.WordsOnlyAsync(TestContext.Current.CancellationToken);
        using var stub = await RecallScenario.StubAsync(TestContext.Current.CancellationToken);

        var byWords = await ScoreAsync(words);
        var byBoth = await ScoreAsync(stub);

        Assert.Equal(0, byBoth.SmallTalkItems);
        Assert.Equal(0, byBoth.News);
        // Measured: 14 of 22 with the stub vectors, 11 without.
        Assert.True(byBoth.Answered >= byWords.Answered, $"{byBoth.Answered} questions recalled their answer with vectors, {byWords.Answered} without.");
        Assert.Equal(ShortQuestions.Length, byBoth.ShortAnswered);
    }

    [Fact]
    public async Task Lessons_patterns_strategies_and_memories_are_recalled_each_under_its_own_kind()
    {
        using var scenario = await RecallScenario.WordsOnlyAsync(TestContext.Current.CancellationToken);

        var stops = await scenario.Provider.RecallAsync(
            new RecallRequest("stop loss moved further away after entry", MemoryManager.RecallLimit),
            TestContext.Current.CancellationToken);
        var rsi = await scenario.Provider.RecallAsync(
            new RecallRequest("RSI below 30 bounce", MemoryManager.RecallLimit),
            TestContext.Current.CancellationToken);

        Assert.Equal(KnowledgeKinds.Memory, stops.Single(item => scenario.KeyOf(item.Id) == "m-stop").Kind);
        var lesson = stops.Single(item => scenario.KeyOf(item.Id) == "l-moved-stop");
        Assert.Equal((KnowledgeKinds.TradeLesson, true), (lesson.Kind, lesson.Trusted));
        Assert.StartsWith("SOL-USDT loss: Moved the stop loss lower after entry", lesson.Text, StringComparison.Ordinal);
        Assert.Equal(KnowledgeKinds.Pattern, rsi.Single(item => scenario.KeyOf(item.Id) == "p-rsi-low").Kind);
        Assert.Equal(KnowledgeKinds.Strategy, rsi.Single(item => scenario.KeyOf(item.Id) == "s-rsi").Kind);
        Assert.Contains(
            "- (lesson) SOL-USDT loss: Moved the stop loss lower after entry",
            MemoryManager.Format([stops]),
            StringComparison.Ordinal);
    }

    // ---- how many items a kind must hold before its words score is asked ----

    /// <summary>
    /// The check behind <see cref="BuiltInMemoryProvider.RecallScoredFromItems"/>: the words score of
    /// the memory that answers a question, as the collection grows around it. The other memories are
    /// the rest of the corpus, on other subjects.
    /// </summary>
    [Fact]
    public async Task The_words_score_of_an_answer_says_nothing_in_a_small_collection_and_is_steady_from_the_size_the_bar_names()
    {
        var lowest = _sizes.ToDictionary(size => size, _ => 1.0);
        foreach (var probe in SizeProbes)
        {
            var answer = RecallCorpus.Items.First(item => item.Key == probe.Answers[0]);
            var scores = await ScoresBySizeAsync(probe.Text, answer, [.. RecallCorpus.Items.Where(item => item != answer)]);
            output.WriteLine($"{probe.Answers[0],-13}{string.Join(' ', _sizes.Select(size => $"{size}:{Number(scores[size])}"))}");
            foreach (var size in _sizes)
            {
                lowest[size] = Math.Min(lowest[size], scores[size]);
            }
        }

        output.WriteLine($"{"lowest",-13}{string.Join(' ', _sizes.Select(size => $"{size}:{Number(lowest[size])}"))}");
        // Measured, the lowest of the eight: 0.00 at 1 to 4, 0.40 at 5, 0.54 at 6, 0.65 at 8, 0.71 at 10, 0.74 at 40.
        Assert.All(_sizes.Where(size => size <= 5), size => Assert.True(
            lowest[size] < BuiltInMemoryProvider.RecallMinimumWordsScore,
            $"With {size} memories every answer scored {Number(lowest[size])} or more: the score could be asked there."));
        Assert.All(_sizes.Where(size => size >= BuiltInMemoryProvider.RecallScoredFromItems), size => Assert.True(
            lowest[size] >= BuiltInMemoryProvider.RecallMinimumWordsScore + 0.15,
            $"With {size} memories an answer scored only {Number(lowest[size])}: the score is asked too early."));
    }

    /// <summary>
    /// The harder case, and the usual one: a new user's memories are about few subjects. Two more
    /// memories hold both words that the question shares with its answer.
    /// </summary>
    [Fact]
    public async Task Two_more_memories_on_its_subject_keep_an_answer_under_the_score_bar_until_the_size_the_bar_names()
    {
        const string Question = "where does my stop loss go on a BTC long";
        var answer = RecallCorpus.Items.First(item => item.Key == "m-stop");
        string[] onTheSubject = ["m-risk", "l-tight-stop"];
        RecallItem[] others =
        [
            .. onTheSubject.Select(key => RecallCorpus.Items.First(item => item.Key == key)),
            .. RecallCorpus.Items.Where(item => RecallWords.Shared(["stop", "loss"], item.Text) == 0),
        ];

        var scores = await ScoresBySizeAsync(Question, answer, others);

        output.WriteLine($"{"m-stop",-13}{string.Join(' ', scores.Select(score => $"{score.Key}:{Number(score.Value)}"))}");
        // Measured: 0.00 up to 6, 0.47 at 8, 0.60 at 10, 0.72 at 15, 0.80 at 30.
        Assert.All(scores.Where(score => score.Key < BuiltInMemoryProvider.RecallScoredFromItems), score => Assert.True(
            score.Value < BuiltInMemoryProvider.RecallMinimumWordsScore,
            $"With {score.Key} memories the answer scored {Number(score.Value)}: the score could be asked earlier."));
        Assert.All(scores.Where(score => score.Key >= BuiltInMemoryProvider.RecallScoredFromItems), score => Assert.True(
            score.Value >= BuiltInMemoryProvider.RecallMinimumWordsScore,
            $"With {score.Key} memories the answer scored only {Number(score.Value)}: the score is asked too early."));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(10)]
    public async Task With_few_memories_two_shared_words_recall_one_and_another_subject_and_small_talk_recall_nothing(int memories)
    {
        using var harness = new KnowledgeHarness();
        var leverage = harness.Memories.Add("trading_context", "The user never uses more than 3x leverage on any position.", MemoryOrigin.AgentChat);
        // What else a first week leaves: the memories of the corpus on other subjects.
        foreach (var other in RecallCorpus.Items.Where(item => item.Kind == RecallCorpus.Memory && !item.Key.StartsWith("m-leverage", StringComparison.Ordinal)).Take(memories - 1))
        {
            harness.Memories.Add(other.Title, other.Text, MemoryOrigin.AgentChat);
        }

        Assert.Equal(memories, harness.Count("SELECT count(*) FROM agent_memories;"));

        // Four telling words: leverage, position, eth, week. The memory holds two of them.
        var recalled = await RecallAsync(harness, "How much leverage is right for a position on ETH this week?");

        // Among ten, the watchlist memory holds "ETH" and no other of the four. One word of four is not enough.
        Assert.Equal(leverage.Id, Assert.Single(recalled).Id);
        Assert.Empty(await RecallAsync(harness, "the sunset over the harbour was lovely"));
        foreach (var message in SmallTalk)
        {
            Assert.Empty(await RecallAsync(harness, message));
        }
    }

    private static Task<IReadOnlyList<RecalledItem>> RecallAsync(KnowledgeHarness harness, string message) =>
        harness.Provider.RecallAsync(
            new RecallRequest(message, MemoryManager.RecallLimit) { PromptCharacters = MemoryManager.PromptCharacters },
            TestContext.Current.CancellationToken);

    /// <summary>
    /// The words score of <paramref name="answer"/> for <paramref name="question"/>, stored as a memory,
    /// at each number of <see cref="_sizes"/> that the others can fill. The collection grows by
    /// <paramref name="others"/> in their order. Zero when words did not find the answer.
    /// </summary>
    private static async Task<SortedDictionary<int, double>> ScoresBySizeAsync(string question, RecallItem answer, RecallItem[] others)
    {
        using var harness = new KnowledgeHarness();
        var id = harness.Memories.Add("general", answer.Text, MemoryOrigin.User).Id;
        var words = string.Join(' ', RecallWords.Of(question));
        var scores = new SortedDictionary<int, double>();
        var stored = 1;
        foreach (var size in _sizes.Where(size => size <= others.Length + 1))
        {
            for (; stored < size; stored++)
            {
                harness.Memories.Add("general", others[stored - 1].Text, MemoryOrigin.User);
            }

            // A judge that keeps everything: the search then asks no minimum of its own, and the
            // answer is seen with whatever score it has.
            var hits = await harness.Search.SearchAsync(
                [_kinds[0]],
                question,
                _sizes[^1],
                new SearchOptions { Words = words, Judge = hit => hit },
                TestContext.Current.CancellationToken);
            scores[size] = hits.FirstOrDefault(hit => hit.Id == id)?.Words ?? 0;
        }

        return scores;
    }

    private async Task<BarScore> ScoreAsync(RecallScenario scenario)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var answered = 0;
        var answeredSharingWords = 0;
        var attached = 0;
        var news = 0;
        output.WriteLine($"--- {scenario.Mode}: words >= {Number(BuiltInMemoryProvider.RecallMinimumWordsScore)} with {BuiltInMemoryProvider.RecallMinimumSharedWords} shared words, or meaning >= {Number(BuiltInMemoryProvider.RecallMinimumSimilarity)}");
        foreach (var question in RecallCorpus.Questions)
        {
            var recalled = await RecallAsync(scenario, question.Text);
            var hit = recalled.Any(item => scenario.IsAnswer(item.Id, question));
            answered += hit ? 1 : 0;
            answeredSharingWords += hit && question.SharesWords ? 1 : 0;
            attached += recalled.Count;
            news += recalled.Count(item => item.Kind == KnowledgeKinds.News);
            output.WriteLine($"{(hit ? "+" : " ")} [{(question.SharesWords ? "words  " : "meaning")}] {question.Text}");
            output.WriteLine($"      recalled: {string.Join(", ", recalled.Select(item => scenario.KeyOf(item.Id)))}");
            output.WriteLine($"      evidence: {await EvidenceAsync(scenario, question.Text)}");
        }

        var shortAnswered = 0;
        foreach (var question in ShortQuestions)
        {
            var recalled = await RecallAsync(scenario, question.Text);
            shortAnswered += recalled.Any(item => scenario.IsAnswer(item.Id, question)) ? 1 : 0;
            output.WriteLine($"  [short      ] {question.Text}");
            output.WriteLine($"      recalled: {string.Join(", ", recalled.Select(item => scenario.KeyOf(item.Id)))}");
            output.WriteLine($"      evidence: {await EvidenceAsync(scenario, question.Text)}");
        }

        var smallTalk = 0;
        foreach (var message in SmallTalk)
        {
            var recalled = await RecallAsync(scenario, message);
            smallTalk += recalled.Count;
            output.WriteLine($"  [small talk] {message}");
            output.WriteLine($"      recalled: {string.Join(", ", recalled.Select(item => scenario.KeyOf(item.Id)))}");
            output.WriteLine($"      evidence: {await EvidenceAsync(scenario, message)}");
        }

        output.WriteLine($"{scenario.Mode}: {answered} of {RecallCorpus.Questions.Count} questions recalled an answer ({answeredSharingWords} of those that share words), {attached} items attached in all, {smallTalk} to small talk.");
        return new BarScore(answered, answeredSharingWords, shortAnswered, attached, smallTalk, news);

        Task<IReadOnlyList<RecalledItem>> RecallAsync(RecallScenario inScenario, string text) =>
            // No prompt block: the corpus is judged whole, also the preferences a real run has in its prompt.
            inScenario.Provider.RecallAsync(new RecallRequest(text, MemoryManager.RecallLimit), cancellation);
    }

    /// <summary>What the search gives recall to judge: for each candidate its words score, its likeness and the words it shares.</summary>
    private static async Task<string> EvidenceAsync(RecallScenario scenario, string text)
    {
        var words = RecallWords.Of(text);
        if (words.Count == 0)
        {
            return "(no telling word: not searched)";
        }

        var hits = await scenario.Search.SearchAsync(
            _kinds,
            text,
            MemoryManager.RecallLimit * 3,
            new SearchOptions { Words = string.Join(' ', words) },
            TestContext.Current.CancellationToken);
        return $"[{string.Join(' ', words)}] " + string.Join(
            "; ",
            hits.Take(6).Select(hit =>
                $"{scenario.KeyOf(hit.Id)} w={Number(hit.Words)} m={Number(hit.Meaning)} s={RecallWords.Shared(words, hit.Title + " " + hit.Body)}"));
    }

    private static string Number(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private sealed record BarScore(int Answered, int AnsweredSharingWords, int ShortAnswered, int Attached, int SmallTalkItems, int News);
}
