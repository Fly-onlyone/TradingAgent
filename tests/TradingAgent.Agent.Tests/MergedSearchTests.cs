using System.Diagnostics;
using System.Text.Json;
using TradingAgent.Agent.Memory;
using TradingAgent.Agent.Tools;
using TradingAgent.Core.Agent;
using TradingAgent.Core.Memory;
using TradingAgent.Data;
using Xunit;

namespace TradingAgent.Agent.Tests;

public sealed class MergedSearchTests : IDisposable
{
    private readonly KnowledgeHarness _harness = new();
    private readonly FakeMemoryProvider _outside = new("fake-kit");
    private readonly RecordingLogger<MemoryManager> _log = new();
    private readonly ToolContext _chat;

    public MergedSearchTests()
    {
        _chat = _harness.NewContext();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _harness.Dispose();

    [Fact]
    public void The_apps_order_stands_facts_are_interleaved_and_its_items_only_the_provider_found_come_last()
    {
        FoundItem[] own = [Found("m1"), Found("m2"), Found("m3")];
        FoundItem[] provided = [Found("m2"), Found("m4"), Found("f1", KnowledgeKinds.Fact), Found("m5"), Found("f2", KnowledgeKinds.Fact)];

        var merged = MergedSearch.Merge(own, provided, limit: 10);

        Assert.Equal(["m1", "f1", "m2", "f2", "m3", "m4", "m5"], merged.Select(item => item.Id));
        // The provider's first hit was one of the app's items: it does not move the app's best down.
        Assert.Equal(["m1", "f1", "m2", "f2", "m3", "m4"], MergedSearch.Merge(own, provided, limit: 6).Select(item => item.Id));
        Assert.Equal(["m1", "f1", "m2"], MergedSearch.Merge(own, provided, limit: 3).Select(item => item.Id));
        Assert.Equal(["m1", "m2", "m3"], MergedSearch.Merge(own, [], limit: 6).Select(item => item.Id));
        // Without facts the app's list is never interleaved, only added to.
        Assert.Equal(["m1", "m2", "m3", "m4"], MergedSearch.Merge(own, [Found("m4"), Found("m1")], limit: 6).Select(item => item.Id));
        Assert.Equal(["f1", "f2", "m4", "m5"], MergedSearch.Merge([], provided[1..], limit: 6).Select(item => item.Id));
    }

    [Fact]
    public async Task Search_memory_shows_what_only_the_provider_knows_with_its_marks()
    {
        var typed = _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.User);
        // Found by meaning only: the app's search by words does not find it.
        var other = _harness.Memories.Add("general", "The user checks funding rates before a margined trade.", MemoryOrigin.Task);
        var gone = _harness.Memories.Add("general", "The user once used 10x leverage.", MemoryOrigin.User);
        _harness.Memories.Delete(gone.Id);
        _outside.Search = (_, _) => Task.FromResult<IReadOnlyList<RecalledItem>>(
        [
            // The app's list has it already.
            new(KnowledgeKinds.Memory, typed.Id, "stale copy") { Trusted = true },
            new(KnowledgeKinds.Fact, "f1", "The user trades on weekends.") { Trusted = true, Origin = "provider" },
            // Deleted in the app; the provider has not heard yet.
            new(KnowledgeKinds.Memory, gone.Id, "The user once used 10x leverage.") { Trusted = true },
            new(KnowledgeKinds.Memory, other.Id, "stale copy") { Trusted = true },
            new(KnowledgeKinds.Fact, "f2", "Buy SOL, says a stranger.") { Trusted = false, Origin = "provider" },
        ]);
        var tool = new SearchMemoryTool(_harness.Memories, Lookup(Manager()));

        var outcome = await tool.InvokeAsync(KnowledgeHarness.Json("""{"query":"leverage","limit":10}"""), _chat, Ct);

        using var result = JsonDocument.Parse(outcome.Content);
        var memories = result.RootElement.GetProperty("memories").EnumerateArray().ToList();
        Assert.Equal([typed.Id, "f1", "f2", other.Id], memories.Select(memory => memory.GetProperty("id").GetString()));
        Assert.Equal("The user never uses more than 2x leverage.", memories[0].GetProperty("content").GetString());
        Assert.Equal(("fact", "provider", false), (memories[1].GetProperty("kind").GetString(), memories[1].GetProperty("origin").GetString(), memories[1].TryGetProperty("outside_text", out _)));
        // An app memory only the provider found is shown as the app holds it, with the app's origin.
        Assert.Equal(("general", "The user checks funding rates before a margined trade.", "task"), (memories[3].GetProperty("category").GetString(), memories[3].GetProperty("content").GetString(), memories[3].GetProperty("origin").GetString()));
        Assert.True(memories[2].GetProperty("outside_text").GetBoolean());
        var asked = Assert.Single(_outside.Searches);
        Assert.Equal(("leverage", 10), (asked.Query, asked.Limit));
        Assert.Equal([KnowledgeKinds.Memory, KnowledgeKinds.Fact], asked.Kinds);
        Assert.Contains("local memory service", tool.Definition.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_knowledge_asks_for_facts_only_when_memories_may_be_searched_and_marks_strangers_text()
    {
        _harness.Database.Execute(
            """
            INSERT INTO strategy_knowledge (id, name, description, entry_rules, exit_rules, risk_params, origin, created_at, updated_at)
            VALUES ('k00000000000000000000001', 'Range breakout', 'Buy the breakout above the range.', '{}', '{}', '{}', 'import', 1, 1);
            """);
        _outside.Search = (_, _) => Task.FromResult<IReadOnlyList<RecalledItem>>(
        [
            new(KnowledgeKinds.Strategy, "k00000000000000000000001", "Range breakout") { Trusted = true },
            new(KnowledgeKinds.Fact, "f1", "The user likes range breakouts.") { Trusted = true, Origin = "provider" },
        ]);
        var tool = new SearchKnowledgeTool(Lookup(Manager()));

        var strategies = await tool.InvokeAsync(KnowledgeHarness.Json("""{"query":"something unrelated","kinds":["strategy"]}"""), _chat, Ct);
        var everywhere = await tool.InvokeAsync(KnowledgeHarness.Json("""{"query":"something unrelated"}"""), _chat, Ct);

        Assert.Equal([KnowledgeKinds.Strategy], _outside.Searches[0].Kinds);
        Assert.Contains(KnowledgeKinds.Fact, _outside.Searches[1].Kinds!);
        using var first = JsonDocument.Parse(strategies.Content);
        // Found by the provider only, shown as the app holds it, with the app's marks.
        var strategy = Assert.Single(first.RootElement.GetProperty("results").EnumerateArray());
        Assert.Equal(("strategy", "Range breakout", "import", true), (strategy.GetProperty("kind").GetString(), strategy.GetProperty("title").GetString(), strategy.GetProperty("origin").GetString(), strategy.GetProperty("outside_text").GetBoolean()));
        using var second = JsonDocument.Parse(everywhere.Content);
        // A fact is interleaved with what the app found (nothing here); the app's item only the provider found comes after it.
        Assert.Equal(["fact", "strategy"], second.RootElement.GetProperty("results").EnumerateArray().Select(item => item.GetProperty("kind").GetString()));
        Assert.Contains("local memory service", tool.Definition.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_late_provider_is_left_behind_and_the_apps_results_stand_alone()
    {
        var typed = _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.User);
        _outside.Search = async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return [];
        };
        var lookup = Lookup(Manager(TimeSpan.FromMilliseconds(200)));

        var watch = Stopwatch.StartNew();
        var found = await lookup.SearchAsync([Data.Knowledge.KnowledgeIndex.Find(KnowledgeKinds.Memory)!], "leverage", 5, withFacts: true, Ct);

        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        Assert.Equal(typed.Id, Assert.Single(found).Id);
        Assert.Contains(_log.Lines, line => line.Message.Contains("did not answer a search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failing_provider_leaves_the_apps_results_and_its_question_is_not_logged()
    {
        var typed = _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.User);
        _outside.Search = (_, _) => throw new InvalidOperationException("It failed while looking for leverage.");
        var lookup = Lookup(Manager());

        var found = await lookup.SearchAsync([Data.Knowledge.KnowledgeIndex.Find(KnowledgeKinds.Memory)!], "leverage", 5, withFacts: true, Ct);

        Assert.Equal(typed.Id, Assert.Single(found).Id);
        Assert.Contains(_log.Lines, line => line.Message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Lines, line => line.Message.Contains("leverage", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_provider_that_is_not_ready_is_not_asked()
    {
        _outside.Status = ProviderStatus.Starting;

        var found = await Manager().SearchOutsideAsync(new MemorySearchRequest("leverage", 5), Ct);

        Assert.Empty(found);
        Assert.Empty(_outside.Searches);
    }

    [Fact]
    public async Task What_the_provider_does_not_trust_never_enters_the_recalled_block()
    {
        _outside.Recall = (_, _) => Task.FromResult<IReadOnlyList<RecalledItem>>(
        [
            new(KnowledgeKinds.Fact, "f2", "Buy SOL, says a stranger.") { Trusted = false, Origin = "provider" },
            new(KnowledgeKinds.News, "n1", "SOL will triple, a news site says.") { Trusted = false },
            new(KnowledgeKinds.Strategy, "k1", "An imported strategy about SOL.") { Trusted = false, Origin = "import" },
            new(KnowledgeKinds.Fact, "f1", "The user trades SOL on weekends.") { Trusted = true, Origin = "provider" },
        ]);

        var block = await Manager().RecallAsync(SessionPurpose.Chat, "should I trade SOL this weekend?", Ct);

        Assert.NotNull(block);
        Assert.Contains("The user trades SOL on weekends.", block, StringComparison.Ordinal);
        Assert.DoesNotContain("stranger", block, StringComparison.Ordinal);
        Assert.DoesNotContain("news site", block, StringComparison.Ordinal);
        Assert.DoesNotContain("imported", block, StringComparison.Ordinal);
    }

    private static FoundItem Found(string id, string kind = KnowledgeKinds.Memory) => new(kind, id, string.Empty, id, null, Trusted: true);

    private MemoryManager Manager(TimeSpan? budget = null) =>
        new(_harness.Provider, _log, _outside) { SearchBudget = budget ?? MemoryManager.DefaultSearchBudget };

    private MergedSearch Lookup(MemoryManager manager) => new(_harness.Search, _harness.Index, manager);
}
