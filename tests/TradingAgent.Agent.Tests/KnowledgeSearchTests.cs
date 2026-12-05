using System.Diagnostics;
using TradingAgent.Agent.Knowledge;
using TradingAgent.Core.Memory;
using TradingAgent.Core.Settings;
using TradingAgent.Data;
using TradingAgent.Data.Knowledge;
using TradingAgent.Data.News;
using Xunit;

namespace TradingAgent.Agent.Tests;

/// <summary>How the search ranks: scores, the minimum, fading, diversity, and what is out of use.</summary>
public sealed class KnowledgeSearchTests : IDisposable
{
    private static readonly KnowledgeKind _memory = KnowledgeIndex.Find("agent_memory")!;
    private static readonly KnowledgeKind _strategy = KnowledgeIndex.Find("strategy_knowledge")!;
    private readonly KnowledgeHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task A_memory_whose_time_is_up_or_that_was_replaced_is_found_neither_by_words_nor_by_meaning()
    {
        _harness.Settings.SetValue(SettingKeys.EmbeddingProvider, EmbedderResolver.Ollama);
        var kept = _harness.Memories.Add("preference", "The user caps leverage at 3x.", MemoryOrigin.User);
        _harness.Memories.Add(
            "general", "Leverage is cheap across the market today.", MemoryOrigin.AgentChat, expiresAt: _harness.Clock.Now.AddHours(1).ToUnixTimeMilliseconds());
        var replaced = _harness.Memories.Add("preference", "The user caps leverage at 5x.", MemoryOrigin.AgentChat);
        Assert.Equal(3, await _harness.Indexer.RunOnceAsync(TestContext.Current.CancellationToken));
        // All three hold the word and have the same vector: while they are in use, all three are found.
        Assert.Equal(3, (await SearchAsync([_memory], "leverage")).Count);

        _harness.Memories.MarkReplaced(replaced.Id, kept.Id);
        _harness.Clock.Now += TimeSpan.FromHours(2);

        Assert.Equal(kept.Id, Assert.Single(await SearchAsync([_memory], "leverage")).Id);
        // No word of this question is in a memory: only the vectors answer, and they leave the two out as well.
        Assert.Equal(kept.Id, Assert.Single(await SearchAsync([_memory], "appetite for risk")).Id);
        _harness.Settings.SetValue(SettingKeys.EmbeddingProvider, EmbedderResolver.None);
        Assert.Equal(kept.Id, Assert.Single(await SearchAsync([_memory], "leverage")).Id);

        // Restored, it is found again with the vector it had.
        _harness.Memories.Restore(replaced.Id);
        _harness.Settings.SetValue(SettingKeys.EmbeddingProvider, EmbedderResolver.Ollama);
        Assert.Equal(new[] { kept.Id, replaced.Id }.Order(), (await SearchAsync([_memory], "appetite for risk")).Select(hit => hit.Id).Order());
    }

    [Fact]
    public async Task Old_market_notes_and_old_news_count_for_less_and_what_the_user_wants_or_pinned_does_not()
    {
        AddOtherMemories(10);
        var pinned = _harness.Memories.Add("market_observation", "Funding on BTC stayed high for the whole week.", MemoryOrigin.AgentChat);
        _harness.Memories.SetPinned(pinned.Id, true);
        var preference = _harness.Memories.Add("preference", "The user stays out while funding is extreme.", MemoryOrigin.User);
        var observation = _harness.Memories.Add("market_observation", "Funding on ETH turned negative overnight.", MemoryOrigin.AgentChat);
        _harness.News.AddSource("Wire", "https://news.example.com/feed");
        _harness.News.Insert(
            _harness.News.ListSources()[0].Id,
            new NewArticle("https://news.example.com/funding", "Funding rates climb", "Longs pay more.", _harness.Clock.Now.ToUnixTimeMilliseconds(), []));
        var article = _harness.News.Recent(1)[0].Id;

        var fresh = (await SearchAsync(KnowledgeIndex.Kinds, "funding")).ToDictionary(hit => hit.Id);
        _harness.Clock.Now += TimeSpan.FromDays(3 * KnowledgeSearch.HalfLifeDays);
        var old = (await SearchAsync(KnowledgeIndex.Kinds, "funding")).ToDictionary(hit => hit.Id);

        Assert.Equal(4, fresh.Count);
        Assert.Equal((true, false), (fresh[pinned.Id].Pinned, fresh[pinned.Id].Fades));
        Assert.Equal((false, false), (fresh[preference.Id].Pinned, fresh[preference.Id].Fades));
        Assert.True(fresh[observation.Id].Fades && fresh[article].Fades);
        Assert.Equal(fresh[pinned.Id].Score, old[pinned.Id].Score, 12);
        Assert.Equal(fresh[preference.Id].Score, old[preference.Id].Score, 12);
        // Three half-lives: an eighth is left.
        Assert.Equal(0.125, old[observation.Id].Score / fresh[observation.Id].Score, 9);
        Assert.Equal(0.125, old[article].Score / fresh[article].Score, 9);
    }

    [Fact]
    public async Task An_item_found_by_words_only_never_outranks_the_best_item_found_by_meaning()
    {
        const string Question = "zebra appetite";
        // The memory is barely close to the question in meaning and shares no word with it. The strategy
        // repeats a rare word of the question and is not close at all.
        _harness.Embedding.Vector = text =>
            text == Question ? [1f, 0f, 0f]
            : text.Contains("position size", StringComparison.Ordinal) ? [0.26f, 0.9656f, 0f]
            : [0f, 0f, 1f];
        var meant = _harness.Memories.Add("preference", "The user keeps the position size small.", MemoryOrigin.User);
        var worded = _harness.Strategies.Save(new StrategyDraft("Zebra", "Zebra stripes at the zebra crossing.")).Strategy;
        for (var number = 1; number <= 9; number++)
        {
            _harness.Strategies.Save(new StrategyDraft($"Filler {number}", $"Buy dip number {number} of the week."));
        }

        _harness.Settings.SetValue(SettingKeys.EmbeddingProvider, EmbedderResolver.Ollama);
        await _harness.Indexer.RunOnceAsync(TestContext.Current.CancellationToken);

        var hits = await SearchAsync([_strategy, _memory], Question);

        Assert.Equal([meant.Id, worded.Id], hits.Select(hit => hit.Id));
        Assert.True(hits[1].Score < hits[0].Score);

        // The words score alone, weighted, is more than the meaning hit got: without the cut the
        // strategy would stand first.
        _harness.Settings.SetValue(SettingKeys.EmbeddingProvider, EmbedderResolver.None);
        var byWords = Assert.Single(await SearchAsync([_strategy], Question));
        Assert.True(KnowledgeSearch.WordsWeight * byWords.Score > hits[0].Score, $"Words score {byWords.Score:F3}, meaning hit {hits[0].Score:F3}.");
    }

    [Fact]
    public async Task A_memory_with_no_vector_yet_is_found_by_its_own_words_while_meaning_is_used()
    {
        const string Question = "kraken withdrawal delay";
        // The older memory is a little close to the question in meaning; nothing else is.
        _harness.Embedding.Vector = text =>
            text == Question ? [1f, 0f, 0f]
            : text.Contains("position size", StringComparison.Ordinal) ? [0.3f, 0.9539f, 0f]
            : [0f, 0f, 1f];
        AddOtherMemories(10);
        var meant = _harness.Memories.Add("preference", "The user keeps the position size small.", MemoryOrigin.User);
        _harness.Settings.SetValue(SettingKeys.EmbeddingProvider, EmbedderResolver.Ollama);
        await _harness.Indexer.RunOnceAsync(TestContext.Current.CancellationToken);

        // Saved after the indexer ran, as while embedding waits for a game to end: it has no vector.
        var saved = _harness.Memories.Add("general", "The Kraken withdrawal delay lasted two days in May.", MemoryOrigin.User);

        var hits = await SearchAsync([_memory], Question);

        // Its score is cut below the meaning hit, and it is shown all the same: every word asked is in it.
        Assert.Equal([meant.Id, saved.Id], hits.Select(hit => hit.Id));
        Assert.True(hits[1].Score < KnowledgeSearch.MinimumWordsScore);
    }

    [Fact]
    public async Task Two_memories_that_say_nearly_the_same_do_not_both_stand_before_a_different_one()
    {
        AddOtherMemories(6);
        var first = _harness.Memories.Add("general", "Funding rate note: the BTC funding rate is very high this week.", MemoryOrigin.AgentChat);
        var again = _harness.Memories.Add("general", "Funding rate note: the BTC funding rate is very high this week again.", MemoryOrigin.AgentChat);
        var different = _harness.Memories.Add(
            "general", "A negative funding rate pays the shorts who hold a position through the next settlement.", MemoryOrigin.AgentChat);

        var hits = await SearchAsync([_memory], "funding rate");
        var two = await _harness.Search.SearchAsync([_memory], "funding rate", 2, TestContext.Current.CancellationToken);

        Assert.Equal([first.Id, different.Id, again.Id], hits.Select(hit => hit.Id));
        // By score alone the near-duplicate would be second.
        Assert.True(hits[2].Score > hits[1].Score);
        Assert.Equal([first.Id, different.Id], two.Select(hit => hit.Id));
    }

    [Fact]
    public async Task Without_a_provider_the_score_is_the_words_score_and_nothing_is_embedded()
    {
        AddOtherMemories(6);
        var strong = _harness.Memories.Add("preference", "The user caps leverage: leverage of 3x, never more leverage.", MemoryOrigin.User);
        var weak = _harness.Memories.Add("lesson", "Never raise leverage after a loss on any open position during the same month.", MemoryOrigin.AgentChat);

        var keyword = _harness.Index.Keyword(_memory, "leverage", 40);
        var hits = await SearchAsync([_memory], "leverage");

        Assert.Equal([strong.Id, weak.Id], keyword.Select(hit => hit.Id));
        Assert.Equal(keyword.Select(hit => hit.Id), hits.Select(hit => hit.Id));
        for (var position = 0; position < hits.Count; position++)
        {
            // r / (1 + r) with r = -bm25.
            Assert.Equal(-keyword[position].Bm25 / (1 - keyword[position].Bm25), hits[position].Score, 12);
        }

        Assert.Empty(_harness.Embedding.Requests);
    }

    [Fact]
    public async Task A_word_most_items_hold_is_no_match_beside_a_better_one_and_is_all_there_is_without_one()
    {
        AddOtherMemories(6);
        for (var number = 1; number <= 5; number++)
        {
            _harness.Memories.Add("general", $"BTC held the daily close of day {number}.", MemoryOrigin.AgentChat);
        }

        var strong = _harness.Memories.Add("general", "A BTC liquidation cascade wiped out the late longs.", MemoryOrigin.AgentChat);

        var both = await _harness.Search.SearchAsync([_memory], "btc liquidation", 20, TestContext.Current.CancellationToken);
        var common = await _harness.Search.SearchAsync([_memory], "btc", 20, TestContext.Current.CancellationToken);

        Assert.Equal(strong.Id, Assert.Single(both).Id);
        // Half of the memories hold "BTC": its score is close to zero for each. Nothing is better, so they stay.
        Assert.Equal(6, common.Count);
        Assert.All(common, hit => Assert.True(hit.Score < KnowledgeSearch.MinimumWordsScore));
    }

    [Fact]
    public async Task A_strategy_is_found_by_words_that_stand_only_in_its_rules_and_changed_rules_are_cut_again()
    {
        var strategy = _harness.Strategies.Save(new StrategyDraft(
            "Breakout retest",
            "Enter on the retest of a broken range high.",
            """["Wait for a bullish engulfing candle on the retest"]""",
            """{"stop":"below the swing low"}""")).Strategy;
        // No rules and a short description: the strategy's own index covers all of it, so it gets no piece.
        _harness.Strategies.Save(new StrategyDraft("Dip buying", "Buy red days."));

        // The rules are in no index until the indexer has cut the pieces.
        Assert.Empty(await SearchAsync([_strategy], "engulfing"));
        // No provider: nothing is embedded, and the pieces are cut all the same.
        Assert.Equal(0, await _harness.Indexer.RunOnceAsync(TestContext.Current.CancellationToken));

        Assert.Equal(
            "Enter on the retest of a broken range high.\n\nEntry rules: Wait for a bullish engulfing candle on the retest\n\nExit rules: stop: below the swing low",
            Assert.Single(Pieces()));
        var found = Assert.Single(await SearchAsync([_strategy], "engulfing swing"));
        Assert.Equal((strategy.Id, "Breakout retest", "Enter on the retest of a broken range high."), (found.Id, found.Title, found.Body));
        // Found in its own text and in its piece: the result is the strategy, once.
        Assert.Equal(strategy.Id, Assert.Single(await SearchAsync([_strategy], "breakout engulfing")).Id);

        _harness.Database.Execute(
            "UPDATE strategy_knowledge SET entry_rules = $rules WHERE id = $id;",
            ("$rules", """["Wait for a hammer candle"]"""),
            ("$id", strategy.Id));
        await _harness.Indexer.RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Empty(await SearchAsync([_strategy], "engulfing"));
        Assert.Equal(strategy.Id, Assert.Single(await SearchAsync([_strategy], "hammer")).Id);
        Assert.Contains("hammer", Assert.Single(Pieces()), StringComparison.Ordinal);

        // Unchanged rules are not cut again: the row of the piece stays the same.
        var row = _harness.Count("SELECT max(seq) FROM search_chunks;");
        await _harness.Indexer.RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(row, _harness.Count("SELECT max(seq) FROM search_chunks;"));

        // Rules taken away: no piece is left.
        _harness.Database.Execute("UPDATE strategy_knowledge SET entry_rules = '{}', exit_rules = '{}' WHERE id = $id;", ("$id", strategy.Id));
        await _harness.Indexer.RunOnceAsync(TestContext.Current.CancellationToken);
        Assert.Empty(Pieces());
    }

    [Fact]
    public async Task With_a_provider_a_piece_is_embedded_with_the_items_and_a_strategy_is_found_by_what_a_rule_means()
    {
        var strategy = _harness.Strategies.Save(new StrategyDraft(
            "Breakout retest",
            "Enter on the retest of a broken range high.",
            RiskParamsJson: """{"max_risk":"1% of equity per trade"}""")).Strategy;
        _harness.Settings.SetValue(SettingKeys.EmbeddingProvider, EmbedderResolver.Ollama);

        // One item; the piece is not counted, and it went in the same request.
        Assert.Equal(1, await _harness.Indexer.RunOnceAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, Assert.Single(_harness.Embedding.Requests).Texts);
        Assert.Contains("1 items and 1 pieces", _harness.Indexer.LastResult, StringComparison.Ordinal);
        Assert.Equal(1, _harness.Count("SELECT count(*) FROM search_chunks WHERE embedder = 'ollama:nomic-embed-text' AND dim = 2;"));
        // Nothing waits any more.
        Assert.Equal(0, await _harness.Indexer.RunOnceAsync(TestContext.Current.CancellationToken));
        Assert.Single(_harness.Embedding.Requests);

        // The stub puts "risk" beside "leverage". Only the rule speaks of risk, and no word of the
        // question is anywhere in the strategy: the vector of the piece alone finds it.
        var found = Assert.Single(await SearchAsync([_strategy], "leverage appetite"));

        Assert.Equal(strategy.Id, found.Id);
        Assert.Equal(KnowledgeSearch.MeaningWeight, found.Score, 6);
    }

    [Fact]
    public async Task While_a_game_runs_nothing_is_embedded_and_the_next_look_comes_after_the_minutes_set()
    {
        _harness.Memories.Add("general", "The user likes range trading.", MemoryOrigin.User);
        _harness.Strategies.Save(new StrategyDraft("Breakout", "Buy the breakout.", """["close above the range high"]"""));
        _harness.Settings.SetValue(SettingKeys.EmbeddingProvider, EmbedderResolver.Ollama);
        _harness.Settings.SetValue(SettingKeys.EmbeddingDeferWhenGaming, true);
        // This test process stands for the game. The setting holds file names, hence the ending.
        using var self = Process.GetCurrentProcess();
        _harness.Settings.SetValue(SettingKeys.EmbeddingGamingProcesses, [self.ProcessName + ".exe"]);
        var usual = _harness.Indexer.NextPassIn;

        Assert.Equal(0, await _harness.Indexer.RunOnceAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Waiting: a game is running.", _harness.Indexer.LastResult);
        Assert.Empty(_harness.Embedding.Requests);
        // Cutting pieces costs nothing a game would miss.
        Assert.Single(Pieces());
        Assert.Equal(TimeSpan.FromMinutes(10), usual);
        Assert.Equal(TimeSpan.FromMinutes(SettingKeys.EmbeddingGamingCheckMinutes.DefaultValue), _harness.Indexer.NextPassIn);
        _harness.Settings.SetValue(SettingKeys.EmbeddingGamingCheckMinutes, 7);
        Assert.Equal(TimeSpan.FromMinutes(7), _harness.Indexer.NextPassIn);
        _harness.Settings.SetValue(SettingKeys.EmbeddingGamingCheckMinutes, 0);
        Assert.Equal(TimeSpan.FromMinutes(1), _harness.Indexer.NextPassIn);

        // The game is over: the work is done and the wait is the usual one again.
        _harness.Settings.SetValue(SettingKeys.EmbeddingDeferWhenGaming, false);
        Assert.Equal(2, await _harness.Indexer.RunOnceAsync(TestContext.Current.CancellationToken));
        Assert.Equal(usual, _harness.Indexer.NextPassIn);
    }

    private Task<IReadOnlyList<KnowledgeHit>> SearchAsync(IReadOnlyList<KnowledgeKind> kinds, string query) =>
        _harness.Search.SearchAsync(kinds, query, 10, TestContext.Current.CancellationToken);

    private List<string> Pieces() =>
        _harness.Database.Query("SELECT text FROM search_chunks ORDER BY item_id, position;", reader => reader.GetString(0));

    /// <summary>
    /// Memories that share no word with what the tests ask. In a table of one or two rows the full-text
    /// score of every word is close to zero; with these rows a rare word scores more than a common one.
    /// </summary>
    private void AddOtherMemories(int count)
    {
        for (var number = 1; number <= count; number++)
        {
            _harness.Memories.Add("general", $"Unrelated remark {number + 10} on the morning routine.", MemoryOrigin.User);
        }
    }
}

public sealed class ChunkerTests
{
    [Fact]
    public void A_text_that_fits_is_one_piece_and_a_text_without_a_word_is_none()
    {
        var exact = new string('x', Chunker.PieceLength);

        Assert.Empty(Chunker.Split(null));
        Assert.Empty(Chunker.Split("  \n "));
        Assert.Equal(["Buy the breakout."], Chunker.Split("  Buy the breakout.\r\n"));
        Assert.Equal([exact], Chunker.Split(exact));
        // An overlap of half a piece or more could make a piece begin where the one before began.
        Assert.Throws<ArgumentOutOfRangeException>(() => Chunker.Split("x", length: 100, overlap: 50));
    }

    [Fact]
    public void A_long_text_is_cut_where_a_paragraph_ends_and_the_next_piece_repeats_the_end_of_the_one_before()
    {
        var paragraphs = Enumerable.Range(1, 12)
            .Select(paragraph => string.Join(' ', Enumerable.Range(1, 4).Select(sentence =>
                $"Paragraph {paragraph} sentence {sentence} says that the stop goes under the low of the signal candle and never moves away.")))
            .ToList();
        var text = string.Join("\n\n", paragraphs);

        var pieces = Chunker.Split(text);

        Assert.True(pieces.Count >= 4);
        AssertCovers(text, pieces, Chunker.PieceLength, Chunker.Overlap);
        Assert.All(pieces, piece => Assert.Contains(paragraphs, paragraph => piece.EndsWith(paragraph, StringComparison.Ordinal)));
    }

    [Fact]
    public void Without_paragraphs_a_piece_ends_with_a_sentence_and_without_sentences_with_a_word()
    {
        var sentences = string.Join(' ', Enumerable.Range(1, 30).Select(number => $"Rule {number} is to wait for the close above 0.05 percent."));
        var words = string.Join(' ', Enumerable.Range(1, 200).Select(number => $"word{number}"));

        var bySentence = Chunker.Split(sentences, length: 200, overlap: 40);
        var byWord = Chunker.Split(words, length: 200, overlap: 40);

        AssertCovers(sentences, bySentence, 200, 40);
        Assert.All(bySentence, piece => Assert.EndsWith("percent.", piece, StringComparison.Ordinal));
        AssertCovers(words, byWord, 200, 40);
        var known = words.Split(' ').ToHashSet(StringComparer.Ordinal);
        Assert.All(byWord, piece => Assert.All(piece.Split(' '), word => Assert.Contains(word, known)));
    }

    [Fact]
    public void A_run_of_letters_longer_than_a_piece_is_cut_inside_and_the_cutting_ends()
    {
        var pieces = Chunker.Split(new string('a', 1000), length: 200, overlap: 40);

        // Each begins 160 letters after the one before: at 0, 160, 320, 480, 640 and 800.
        Assert.Equal(6, pieces.Count);
        Assert.All(pieces, piece => Assert.Equal(200, piece.Length));
    }

    [Fact]
    public void The_rules_of_a_strategy_are_read_as_words_and_a_short_strategy_without_rules_needs_no_piece()
    {
        Assert.Equal("close above range high; volume above average", StrategyText.Readable("""["close above range high","volume above average"]"""));
        Assert.Equal("stop: range mid; max risk: 1", StrategyText.Readable("""{"stop":"range mid","max_risk":1,"notes":null,"extra":{}}"""));
        // What a person typed was wrapped as {"text": ...} to fit the column; the name says nothing.
        Assert.Equal("stop under the retest low", StrategyText.Readable("""{"text":"stop under the retest low"}"""));
        Assert.Equal(string.Empty, StrategyText.Readable("{}"));
        Assert.Equal("not json", StrategyText.Readable(" not json "));

        Assert.Equal(string.Empty, StrategyText.ForPieces("Buy the breakout.", "{}", "[]", null));
        Assert.Equal(
            "Buy the breakout.\n\nEntry rules: close above range high\n\nRisk: max risk: 1",
            StrategyText.ForPieces(" Buy the breakout. ", """["close above range high"]""", "{}", """{"max_risk":1}"""));
        // One vector says little about a long description, rules or not.
        Assert.Equal(Chunker.PieceLength + 1, StrategyText.ForPieces(new string('x', Chunker.PieceLength + 1), null, null, null).Length);
    }

    /// <summary>
    /// Every piece is a part of the text no longer than allowed; the first begins where the text begins,
    /// the last ends where it ends, and each other one begins inside the piece before it, at the start of
    /// a word and at most <paramref name="overlap"/> characters before that piece ends.
    /// </summary>
    private static void AssertCovers(string text, IReadOnlyList<string> pieces, int length, int overlap)
    {
        var start = -1;
        var end = 0;
        foreach (var piece in pieces)
        {
            Assert.InRange(piece.Length, 1, length);
            var at = text.IndexOf(piece, Math.Max(start, 0), StringComparison.Ordinal);
            Assert.True(at > start, "A piece is not in the text after the one before it.");
            if (start < 0)
            {
                Assert.Equal(0, at);
            }
            else
            {
                Assert.InRange(end - at, 1, overlap);
                Assert.True(char.IsWhiteSpace(text[at - 1]), "A piece begins inside a word.");
            }

            start = at;
            end = at + piece.Length;
        }

        Assert.Equal(text.Length, end);
    }
}
