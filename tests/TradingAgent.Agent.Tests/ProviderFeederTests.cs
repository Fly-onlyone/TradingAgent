using System.Diagnostics;
using System.Globalization;
using TradingAgent.Agent.Memory;
using TradingAgent.Core;
using TradingAgent.Core.Memory;
using TradingAgent.Core.Settings;
using TradingAgent.Data;
using TradingAgent.Data.Admin;
using TradingAgent.Data.Knowledge;
using Xunit;

namespace TradingAgent.Agent.Tests;

/// <summary>
/// An outside provider over the ledger, the way the memory kit's service uses it: it notes the ids it
/// gives, removes by the noted ids, and can be down, fail one item, or have its store made new.
/// </summary>
internal sealed class FeedingFakeProvider(IMemoryProviderLedger ledger, string name = "fake-kit") : IMemoryProvider, IProviderFeeding
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, KnowledgeItem> _store = new(StringComparer.Ordinal);
    private int _next;
    private ProviderStatus _status = ProviderStatus.Ready;

    public event EventHandler? StatusChanged;

    public event EventHandler? FeedingNeeded;

    public string Name => name;

    public MemoryAvailability Availability => MemoryAvailability.Usable;

    public ProviderStatus Status
    {
        get => _status;
        set
        {
            _status = value;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool NeedsFeeding { get; private set; }

    public int FeedingDoneCalls { get; private set; }

    /// <summary>Every item sent, in order.</summary>
    public List<KnowledgeItem> Fed { get; } = [];

    /// <summary>Every provider id removed, in order.</summary>
    public List<string> Removed { get; } = [];

    /// <summary>Every call, in order: "feed kind/id" or "remove kind/id".</summary>
    public List<string> Calls { get; } = [];

    /// <summary>When it answers true for an item, sending that item fails.</summary>
    public Func<KnowledgeItem, bool> Fails { get; set; } = _ => false;

    /// <summary>When it answers true for an item id, removing that item fails.</summary>
    public Func<string, bool> RemoveFails { get; set; } = _ => false;

    /// <summary>What the provider holds now, by its own ids.</summary>
    public IReadOnlyCollection<KnowledgeItem> Held
    {
        get
        {
            lock (_sync)
            {
                return [.. _store.Values];
            }
        }
    }

    public void FeedingDone()
    {
        NeedsFeeding = false;
        FeedingDoneCalls++;
    }

    /// <summary>The store is made new: it holds nothing, and says so.</summary>
    public void Renew()
    {
        lock (_sync)
        {
            _store.Clear();
        }

        NeedsFeeding = true;
        FeedingNeeded?.Invoke(this, EventArgs.Empty);
    }

    public Task FeedAsync(KnowledgeItem item, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            Calls.Add($"feed {item.Kind}/{item.Id}");
            if (_status != ProviderStatus.Ready)
            {
                throw new InvalidOperationException("Not ready.");
            }

            if (Fails(item))
            {
                throw new InvalidOperationException("It failed.");
            }

            Fed.Add(item);
            var id = string.Create(CultureInfo.InvariantCulture, $"p-{++_next}");
            _store[id] = item;
            ledger.Record(name, item.Kind, item.Id, [id]);
        }

        return Task.CompletedTask;
    }

    public Task RemoveAsync(string kind, string itemId, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            Calls.Add($"remove {kind}/{itemId}");
            var ids = ledger.Find(name, kind, itemId);
            if (ids.Count > 0 && _status != ProviderStatus.Ready)
            {
                throw new InvalidOperationException("Not ready.");
            }

            if (RemoveFails(itemId))
            {
                throw new InvalidOperationException("It failed.");
            }

            foreach (var id in ids)
            {
                Removed.Add(id);
                _store.Remove(id);
            }

            ledger.Forget(name, kind, itemId);
        }

        return Task.CompletedTask;
    }

    public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public string PromptBlock(int maxCharacters) => string.Empty;

    public Task<IReadOnlyList<RecalledItem>> RecallAsync(RecallRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<RecalledItem>>([]);

    public Task<IReadOnlyList<RecalledItem>> SearchAsync(MemorySearchRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<RecalledItem>>([]);

    public Task SyncTurnAsync(TurnRecord turn, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task EndSessionAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task MemoryWrittenAsync(MemoryNote memory, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task MemoryDeletedAsync(string memoryId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<IReadOnlyList<ProviderFact>> ListFactsAsync(int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ProviderFact>>([]);

    public Task<bool> UpdateFactAsync(string id, string text, CancellationToken cancellationToken) => Task.FromResult(false);

    public Task<bool> DeleteFactAsync(string id, CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>Every provider id dropped as a stray, in order.</summary>
    public List<string> Dropped { get; } = [];

    /// <summary>How often the copies of a kind were listed.</summary>
    public int HeldCalls { get; private set; }

    /// <summary>When true, listing the copies fails.</summary>
    public bool HeldFails { get; set; }

    /// <summary>Stores a copy the ledger never hears of: what a call the app gave up on leaves behind.</summary>
    public string Plant(KnowledgeItem item)
    {
        lock (_sync)
        {
            var id = string.Create(CultureInfo.InvariantCulture, $"p-{++_next}");
            _store[id] = item;
            return id;
        }
    }

    public Task<IReadOnlyList<HeldCopy>> HeldAsync(string kind, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            HeldCalls++;
            if (HeldFails)
            {
                throw new InvalidOperationException("It failed.");
            }

            return Task.FromResult<IReadOnlyList<HeldCopy>>([.. _store.Where(pair => pair.Value.Kind == kind).Select(pair => new HeldCopy(pair.Key, pair.Value.Id))]);
        }
    }

    public Task DropAsync(IReadOnlyList<string> providerIds, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            foreach (var id in providerIds)
            {
                Calls.Add($"drop {id}");
                Dropped.Add(id);
                _store.Remove(id);
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>How often everything of a kind, facts included, was wiped. The feeder never does.</summary>
    public int WipeCalls { get; private set; }

    public Task WipeAsync(string? kind, CancellationToken cancellationToken)
    {
        WipeCalls++;
        return Task.CompletedTask;
    }
}

public sealed class ProviderFeederTests : IDisposable
{
    private const string Kit = "fake-kit";

    private readonly KnowledgeHarness _harness = new();
    private readonly SqliteMemoryProviderLedger _ledger;
    private readonly FeedingFakeProvider _provider;
    private readonly RecordingLogger<ProviderFeeder> _log = new();
    private readonly ProviderFeeder _feeder;

    public ProviderFeederTests()
    {
        _ledger = new SqliteMemoryProviderLedger(_harness.Database, _harness.Clock);
        _provider = new FeedingFakeProvider(_ledger, Kit);
        _feeder = NewFeeder(_provider);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _feeder.Dispose();
        _harness.Dispose();
    }

    [Fact]
    public async Task The_first_feeding_sends_every_kind_word_for_word_with_the_trust_of_the_one_rule()
    {
        var typed = _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.User);
        var byTask = _harness.Memories.Add("market_observation", "BTC funding turned negative overnight.", MemoryOrigin.Task);
        Strategy("k00000000000000000000001", "Typed breakout", "user");
        Strategy("k00000000000000000000002", "Chat breakout", "agent_chat");
        Strategy("k00000000000000000000003", "Imported breakout", "import");
        Strategy("k00000000000000000000004", "Discovered breakout", "discovery");
        Lesson("l00000000000000000000001", "Entered before the retest.");
        Pattern("p00000000000000000000001", "Double bottom");
        News(1);

        var progress = await _feeder.RunOnceAsync(Ct);

        Assert.Equal(
            [
                (KnowledgeKinds.Memory, byTask.Id, false, "task"),
                (KnowledgeKinds.Memory, typed.Id, true, "user"),
                (KnowledgeKinds.TradeLesson, "l00000000000000000000001", true, null),
                (KnowledgeKinds.Pattern, "p00000000000000000000001", true, null),
                (KnowledgeKinds.Strategy, "k00000000000000000000004", false, "discovery"),
                (KnowledgeKinds.Strategy, "k00000000000000000000003", false, "import"),
                (KnowledgeKinds.Strategy, "k00000000000000000000002", true, "agent_chat"),
                (KnowledgeKinds.Strategy, "k00000000000000000000001", true, "user"),
                (KnowledgeKinds.News, NewsId(1), false, null),
            ],
            _provider.Fed.Select(item => (item.Kind, item.Id, item.Trusted, item.Origin)));
        // The text the search indexes: the short text and the long one, a line apart.
        Assert.Equal("preference\nThe user never uses more than 2x leverage.", _provider.Fed[1].Text);
        Assert.Equal("Typed breakout\nA strategy.", _provider.Fed[^2].Text);
        Assert.Equal($"Article 1\nSummary 1.", _provider.Fed[^1].Text);
        Assert.All(progress.Kinds, kind => Assert.Equal(0, kind.ToDo + kind.Failed));
        Assert.Equal(9, progress.Kinds.Sum(kind => kind.Mirrored));
        Assert.Equal(_harness.Clock.GetUtcNow(), progress.LastPass);
        Assert.Same(progress, _feeder.Progress);
        Assert.All(_ledger.List(Kit, KnowledgeKinds.Strategy), row => Assert.NotEqual(string.Empty, row.Hash));

        // Nothing changed: nothing is sent again.
        await _feeder.RunOnceAsync(Ct);
        Assert.Equal(9, _provider.Fed.Count);
        Assert.DoesNotContain(_log.Lines, line => line.Message.Contains("leverage", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_changed_text_is_sent_again_after_its_old_copy_is_removed()
    {
        var memory = _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.AgentChat);
        await _feeder.RunOnceAsync(Ct);
        var old = Assert.Single(_ledger.Find(Kit, KnowledgeKinds.Memory, memory.Id));

        // Edited on the Memory page: new text, and the memory becomes the user's own.
        Assert.True(_harness.Memories.Update(memory.Id, "preference", "The user never uses more than 3x leverage.", MemoryEditor.User));
        await _feeder.RunOnceAsync(Ct);

        Assert.Equal([$"feed {KnowledgeKinds.Memory}/{memory.Id}", $"remove {KnowledgeKinds.Memory}/{memory.Id}", $"feed {KnowledgeKinds.Memory}/{memory.Id}"], _provider.Calls);
        Assert.Equal([old], _provider.Removed);
        var now = Assert.Single(_provider.Held);
        Assert.Equal(("preference\nThe user never uses more than 3x leverage.", "user"), (now.Text, now.Origin));
    }

    [Fact]
    public async Task A_deleted_a_replaced_and_an_expired_memory_are_removed()
    {
        var deleted = _harness.Memories.Add("general", "The user asked about funding once.", MemoryOrigin.User);
        var replaced = _harness.Memories.Add("preference", "The user caps leverage at 5x.", MemoryOrigin.User);
        var kept = _harness.Memories.Add("preference", "The user caps leverage at 3x.", MemoryOrigin.User);
        var expiring = _harness.Memories.Add("market_observation", "ETH is in a range this week.", MemoryOrigin.AgentChat, expiresAt: _harness.Clock.GetUtcNow().AddDays(1).ToUnixTimeMilliseconds());
        await _feeder.RunOnceAsync(Ct);
        Assert.Equal(4, _provider.Held.Count);

        _harness.Memories.Delete(deleted.Id);
        _harness.Memories.MarkReplaced(replaced.Id, kept.Id);
        _harness.Clock.Now += TimeSpan.FromDays(2);
        var progress = await _feeder.RunOnceAsync(Ct);

        Assert.Equal(kept.Id, Assert.Single(_provider.Held).Id);
        Assert.Equal(kept.Id, Assert.Single(_ledger.List(Kit, KnowledgeKinds.Memory)).ItemId);
        Assert.Equal(new KindProgress(KnowledgeKinds.Memory, 1, 0, 0), progress.Kinds[0]);
        Assert.Contains($"remove {KnowledgeKinds.Memory}/{expiring.Id}", _provider.Calls);
    }

    [Fact]
    public async Task Only_the_newest_news_is_mirrored_a_pass_has_a_limit_and_the_next_goes_on()
    {
        var count = ProviderFeeder.NewsCap + 1;
        News(count);

        var first = await _feeder.RunOnceAsync(Ct);

        Assert.Equal(ProviderFeeder.AdditionsPerPass, _provider.Fed.Count);
        // Newest first: the article dated last goes in the first pass.
        Assert.Equal(NewsId(count), _provider.Fed[0].Id);
        Assert.Equal(new KindProgress(KnowledgeKinds.News, ProviderFeeder.AdditionsPerPass, ProviderFeeder.NewsCap - ProviderFeeder.AdditionsPerPass, 0), first.Kinds[^1]);

        var passes = 1;
        while (_feeder.Progress.Kinds[^1].ToDo > 0 && passes < 10)
        {
            await _feeder.RunOnceAsync(Ct);
            passes++;
        }

        Assert.Equal(4, passes);
        Assert.Equal(ProviderFeeder.NewsCap, _provider.Held.Count);
        // The oldest of the 1,001 is not among the newest 1,000.
        Assert.DoesNotContain(_provider.Held, item => item.Id == NewsId(1));

        // A newer article pushes the oldest mirrored one out.
        News(1, startAt: count + 1);
        await _feeder.RunOnceAsync(Ct);

        Assert.Equal(ProviderFeeder.NewsCap, _provider.Held.Count);
        Assert.Contains(_provider.Held, item => item.Id == NewsId(count + 1));
        Assert.DoesNotContain(_provider.Held, item => item.Id == NewsId(2));
        Assert.Contains($"remove {KnowledgeKinds.News}/{NewsId(2)}", _provider.Calls);
    }

    [Fact]
    public async Task An_item_that_fails_is_counted_and_sent_again_at_the_next_pass()
    {
        Lesson("l00000000000000000000001", "Entered before the retest.");
        Lesson("l00000000000000000000002", "Took profit too early.");
        _provider.Fails = item => item.Id == "l00000000000000000000001";

        var failed = await _feeder.RunOnceAsync(Ct);

        Assert.Equal(new KindProgress(KnowledgeKinds.TradeLesson, 1, 0, 1), failed.Kinds[1]);
        Assert.Empty(_ledger.Find(Kit, KnowledgeKinds.TradeLesson, "l00000000000000000000001"));
        Assert.Contains(_log.Lines, line => line.Message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));

        _provider.Fails = _ => false;
        _harness.Clock.Now += ProviderFeeder.RetryPauses[0];
        var retried = await _feeder.RunOnceAsync(Ct);

        Assert.Equal(new KindProgress(KnowledgeKinds.TradeLesson, 2, 0, 0), retried.Kinds[1]);
        Assert.Equal(2, _provider.Held.Count);
    }

    [Fact]
    public async Task A_pass_stops_after_failures_in_a_row_and_leaves_the_rest_to_do()
    {
        for (var index = 1; index <= 6; index++)
        {
            Lesson(string.Create(CultureInfo.InvariantCulture, $"l0000000000000000000000{index}"), $"Lesson {index}.");
        }

        _provider.Fails = _ => true;

        var progress = await _feeder.RunOnceAsync(Ct);

        Assert.Equal(ProviderFeeder.MostFailuresInARow, _provider.Calls.Count);
        Assert.Equal(new KindProgress(KnowledgeKinds.TradeLesson, 0, 6 - ProviderFeeder.MostFailuresInARow, ProviderFeeder.MostFailuresInARow), progress.Kinds[1]);
    }

    [Fact]
    public async Task A_provider_that_is_not_ready_ends_the_pass_quietly()
    {
        _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.User);
        _provider.Status = ProviderStatus.Failed;

        var progress = await _feeder.RunOnceAsync(Ct);

        Assert.Same(FeedProgress.None, progress);
        Assert.Empty(_provider.Calls);
        Assert.Empty(_ledger.List(Kit, KnowledgeKinds.Memory));
        Assert.Empty(_log.Lines);

        // Down in the middle of a pass: what was sent stands, the rest waits, nothing counts as failed.
        Lesson("l00000000000000000000001", "Entered before the retest.");
        _provider.Status = ProviderStatus.Ready;
        _provider.Fails = item =>
        {
            if (item.Kind != KnowledgeKinds.TradeLesson)
            {
                return false;
            }

            _provider.Status = ProviderStatus.Failed;
            return true;
        };
        await _feeder.RunOnceAsync(Ct);

        Assert.Single(_provider.Held);
        Assert.Same(FeedProgress.None, _feeder.Progress);
        Assert.DoesNotContain(_log.Lines, line => line.Message.Contains("could not take", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_new_store_forgets_the_ledger_feeds_everything_again_and_says_it_is_done()
    {
        _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.User);
        Lesson("l00000000000000000000001", "Entered before the retest.");
        await _feeder.RunOnceAsync(Ct);
        Assert.Equal(2, _provider.Held.Count);

        _provider.Renew();
        await _feeder.RunOnceAsync(Ct);

        Assert.Equal(2, _provider.Held.Count);
        Assert.Equal(4, _provider.Fed.Count);
        // The ledger was forgotten, so nothing was removed from the new store.
        Assert.Empty(_provider.Removed);
        Assert.Equal(1, _provider.FeedingDoneCalls);
        Assert.False(_provider.NeedsFeeding);

        await _feeder.RunOnceAsync(Ct);
        Assert.Equal(1, _provider.FeedingDoneCalls);
        Assert.Equal(4, _provider.Fed.Count);
    }

    [Fact]
    public async Task Feeding_is_done_only_once_everything_was_fed_again()
    {
        News(ProviderFeeder.AdditionsPerPass + 1);
        _provider.Renew();

        await _feeder.RunOnceAsync(Ct);
        Assert.True(_provider.NeedsFeeding);
        Assert.Equal(0, _provider.FeedingDoneCalls);

        await _feeder.RunOnceAsync(Ct);
        Assert.False(_provider.NeedsFeeding);
        Assert.Equal(1, _provider.FeedingDoneCalls);
        Assert.Equal(ProviderFeeder.AdditionsPerPass + 1, _provider.Held.Count);
    }

    [Fact]
    public async Task A_deletion_while_the_provider_is_down_is_made_after_the_app_starts_again()
    {
        var memory = _harness.Memories.Add("general", "The user asked about funding once.", MemoryOrigin.User);
        await _feeder.RunOnceAsync(Ct);
        var id = Assert.Single(_ledger.Find(Kit, KnowledgeKinds.Memory, memory.Id));

        _provider.Status = ProviderStatus.Failed;
        _harness.Memories.Delete(memory.Id);
        await _feeder.RunOnceAsync(Ct);
        Assert.Empty(_provider.Removed);
        _feeder.Dispose();

        // The app is closed and opened again: a new provider and a new feeder over the same database.
        var restarted = new FeedingFakeProvider(new SqliteMemoryProviderLedger(_harness.Database, _harness.Clock), Kit);
        using var feeder = NewFeeder(restarted);
        await feeder.RunOnceAsync(Ct);

        Assert.Equal([id], restarted.Removed);
        Assert.Empty(_ledger.List(Kit, KnowledgeKinds.Memory));
    }

    [Fact]
    public async Task Deleting_a_kind_on_the_admin_page_removes_it_from_the_provider_at_the_next_pass()
    {
        News(3);
        _harness.Memories.Add("general", "The user asked about funding once.", MemoryOrigin.User);
        await _feeder.RunOnceAsync(Ct);
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "trading-agent-tests", Guid.NewGuid().ToString("N")), isDevelopmentBuild: false);

        Assert.Equal(3, new AdminStore(_harness.Database, paths, _harness.Clock, _harness.Settings).Delete("news"));
        // The ledger is not one of the kind's tables: its rows are how the feeder learns what to remove.
        Assert.Equal(3, _ledger.List(Kit, KnowledgeKinds.News).Count);
        await _feeder.RunOnceAsync(Ct);

        Assert.Equal(3, _provider.Removed.Count);
        Assert.Empty(_ledger.List(Kit, KnowledgeKinds.News));
        Assert.Equal(KnowledgeKinds.Memory, Assert.Single(_provider.Held).Kind);
    }

    [Fact]
    public async Task A_save_anywhere_the_indexer_hears_of_wakes_the_feeder()
    {
        await _feeder.StartAsync(Ct);
        try
        {
            // The first pass runs at start; then nothing until something wakes it.
            await WaitFor(() => _feeder.Progress.LastPass is not null);
            _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.User);

            _harness.Indexer.Request();

            await WaitFor(() => _provider.Held.Count == 1);
        }
        finally
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _feeder.StopAsync(deadline.Token);
        }
    }

    [Fact]
    public async Task With_the_mirror_off_nothing_is_added_and_everything_mirrored_is_removed_and_on_again_feeds()
    {
        var memory = _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.User);
        Lesson("l00000000000000000000001", "Entered before the retest.");
        News(2);
        await _feeder.RunOnceAsync(Ct);
        Assert.Equal(4, _provider.Held.Count);

        _harness.Settings.SetValue(SettingKeys.MemoryProviderMirror, false);
        // A new memory while it is off is not sent.
        _harness.Memories.Add("preference", "The user trades only in the morning.", MemoryOrigin.User);
        var off = await _feeder.RunOnceAsync(Ct);

        Assert.Empty(_provider.Held);
        Assert.Empty(_ledger.List(Kit, KnowledgeKinds.Memory));
        Assert.Empty(_ledger.List(Kit, KnowledgeKinds.News));
        Assert.All(off.Kinds, kind => Assert.Equal(new KindProgress(kind.Kind, 0, 0, 0), kind));
        Assert.Equal(4, _provider.Removed.Count);
        Assert.Equal(0, _provider.WipeCalls);

        _harness.Settings.SetValue(SettingKeys.MemoryProviderMirror, true);
        var on = await _feeder.RunOnceAsync(Ct);

        Assert.Equal(5, _provider.Held.Count);
        Assert.Equal(2, on.Kinds[0].Mirrored);
        Assert.Contains(_provider.Held, item => item.Id == memory.Id);
    }

    [Fact]
    public async Task Switching_the_mirror_wakes_a_pass_and_never_touches_the_facts()
    {
        _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.User);
        await _feeder.RunOnceAsync(Ct);
        await _feeder.StartAsync(Ct);
        try
        {
            await WaitFor(() => _feeder.Progress.LastPass is not null);
            _harness.Settings.SetValue(SettingKeys.MemoryProviderMirror, false);

            await WaitFor(() => _provider.Held.Count == 0);
        }
        finally
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _feeder.StopAsync(deadline.Token);
        }

        // Facts have no ledger row: the feeder removes by the ledger only and never wipes.
        Assert.Equal(0, _provider.WipeCalls);
    }

    [Fact]
    public async Task Without_an_outside_provider_nothing_runs()
    {
        using var feeder = new ProviderFeeder(null, null, _ledger, _harness.Index, _harness.Indexer, _harness.Settings, _harness.Clock, _log);
        _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.User);

        await feeder.StartAsync(Ct);
        var progress = await feeder.RunOnceAsync(Ct);
        await feeder.StopAsync(Ct);

        Assert.Same(FeedProgress.None, progress);
        Assert.Empty(_ledger.List(Kit, KnowledgeKinds.Memory));
    }

    [Fact]
    public void The_hash_covers_the_text_the_origin_and_the_trust()
    {
        var hash = ProviderFeeder.Hash("text", "user", trusted: true);

        Assert.NotEqual(hash, ProviderFeeder.Hash("text.", "user", trusted: true));
        Assert.NotEqual(hash, ProviderFeeder.Hash("text", "task", trusted: true));
        Assert.NotEqual(hash, ProviderFeeder.Hash("text", "user", trusted: false));
        Assert.Equal(hash, ProviderFeeder.Hash("text", "user", trusted: true));
        Assert.Equal(ProviderFeeder.MaxTextCharacters, ProviderFeeder.Cut(new string('a', ProviderFeeder.MaxTextCharacters + 5)).Length);
    }

    /// <summary>A text longer than the embedding model reads would fail at the model server at every pass.</summary>
    [Fact]
    public async Task The_text_sent_is_cut_to_the_length_the_apps_own_embedder_sends()
    {
        Lesson("l00000000000000000000001", new string('x', 7000));

        await _feeder.RunOnceAsync(Ct);

        Assert.Equal(TradingAgent.Agent.Knowledge.OpenAiCompatibleEmbedder.MaxTextLength, ProviderFeeder.MaxTextCharacters);
        Assert.Equal(6000, Assert.Single(_provider.Fed).Text.Length);
    }

    [Fact]
    public async Task Every_removal_goes_before_any_addition_and_failures_do_not_end_the_removals()
    {
        News(4);
        await _feeder.RunOnceAsync(Ct);
        _provider.Calls.Clear();
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "trading-agent-tests", Guid.NewGuid().ToString("N")), isDevelopmentBuild: false);
        new AdminStore(_harness.Database, paths, _harness.Clock, _harness.Settings).Delete("news");
        // Of the kinds fed before news; every sending fails, like a model server that is down.
        _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.User);
        _harness.Memories.Add("preference", "The user trades only in the morning.", MemoryOrigin.User);
        Lesson("l00000000000000000000001", "Entered before the retest.");
        Lesson("l00000000000000000000002", "Took profit too early.");
        _provider.Fails = _ => true;
        // The store refuses the first three removals; the fourth still goes.
        _provider.RemoveFails = id => id != NewsId(1);

        var progress = await _feeder.RunOnceAsync(Ct);

        Assert.Equal(
            [.. Enumerable.Range(1, 4).Reverse().Select(number => $"remove {KnowledgeKinds.News}/{NewsId(number)}")],
            _provider.Calls.Take(4).Order(StringComparer.Ordinal).Reverse());
        Assert.All(_provider.Calls.Skip(4), call => Assert.StartsWith("feed ", call, StringComparison.Ordinal));
        // Three sendings failed in a row: the rest of the additions wait.
        Assert.Equal(ProviderFeeder.MostFailuresInARow, _provider.Calls.Count - 4);
        Assert.Equal(new KindProgress(KnowledgeKinds.News, 0, 0, 3), progress.Kinds[^1]);
        Assert.Equal(3, _ledger.List(Kit, KnowledgeKinds.News).Count);
    }

    [Fact]
    public async Task An_item_that_fails_waits_a_growing_pause_of_its_own_and_shows_as_failed()
    {
        Lesson("l00000000000000000000001", "Entered before the retest.");
        Lesson("l00000000000000000000002", "Took profit too early.");
        _provider.Fails = item => item.Id == "l00000000000000000000001";
        int Tries() => _provider.Calls.Count(call => call == $"feed {KnowledgeKinds.TradeLesson}/l00000000000000000000001");

        await _feeder.RunOnceAsync(Ct);
        var waiting = await _feeder.RunOnceAsync(Ct);

        Assert.Equal(1, Tries());
        Assert.Equal(new KindProgress(KnowledgeKinds.TradeLesson, 1, 0, 1), waiting.Kinds[1]);

        _harness.Clock.Now += ProviderFeeder.RetryPauses[0];
        await _feeder.RunOnceAsync(Ct);
        Assert.Equal(2, Tries());

        // The second failure waits five minutes, not one.
        _harness.Clock.Now += ProviderFeeder.RetryPauses[0];
        await _feeder.RunOnceAsync(Ct);
        Assert.Equal(2, Tries());
        _harness.Clock.Now += ProviderFeeder.RetryPauses[1] - ProviderFeeder.RetryPauses[0];
        await _feeder.RunOnceAsync(Ct);
        Assert.Equal(3, Tries());
        Assert.Equal(TimeSpan.FromHours(1), ProviderFeeder.RetryPauses[^1]);
    }

    [Fact]
    public async Task Copies_no_ledger_row_knows_are_removed_once_after_each_time_the_provider_became_ready()
    {
        var memory = _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.User);
        // Left by a call the app gave up on: a second copy of a memory it holds, and one of a memory since deleted.
        var twin = _provider.Plant(new KnowledgeItem(KnowledgeKinds.Memory, memory.Id, "The user never uses more than 5x leverage.", Trusted: true));
        var orphan = _provider.Plant(new KnowledgeItem(KnowledgeKinds.Memory, "m-deleted", "The user once used 10x leverage.", Trusted: true));
        var news = _provider.Plant(new KnowledgeItem(KnowledgeKinds.News, NewsId(9), "Old news.", Trusted: false));

        await _feeder.RunOnceAsync(Ct);

        Assert.Equal([twin, orphan, news], _provider.Dropped.Order(StringComparer.Ordinal));
        var held = Assert.Single(_provider.Held);
        Assert.Equal(("preference\nThe user never uses more than 2x leverage.", memory.Id), (held.Text, held.Id));

        // Once per time it became ready, not at every pass.
        var listed = _provider.HeldCalls;
        await _feeder.RunOnceAsync(Ct);
        Assert.Equal(listed, _provider.HeldCalls);

        await _feeder.StartAsync(Ct);
        try
        {
            _provider.Status = ProviderStatus.Failed;
            var stray = _provider.Plant(new KnowledgeItem(KnowledgeKinds.TradeLesson, "l-gone", "A lesson.", Trusted: true));
            _provider.Status = ProviderStatus.Ready;
            await WaitFor(() => _provider.Dropped.Contains(stray));
        }
        finally
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _feeder.StopAsync(deadline.Token);
        }
    }

    [Fact]
    public async Task A_sweep_that_fails_is_tried_again_at_the_next_pass_and_the_pass_goes_on()
    {
        _harness.Memories.Add("preference", "The user never uses more than 2x leverage.", MemoryOrigin.User);
        _provider.HeldFails = true;

        var progress = await _feeder.RunOnceAsync(Ct);

        Assert.Equal(1, progress.Kinds[0].Mirrored);
        Assert.Contains(_log.Lines, line => line.Message.Contains("could not be compared", StringComparison.Ordinal));
        _provider.HeldFails = false;
        var orphan = _provider.Plant(new KnowledgeItem(KnowledgeKinds.Memory, "m-deleted", "The user once used 10x leverage.", Trusted: true));
        await _feeder.RunOnceAsync(Ct);
        Assert.Equal([orphan], _provider.Dropped);
    }

    private static string NewsId(int number) => string.Create(CultureInfo.InvariantCulture, $"n{number:D23}");

    private static async Task WaitFor(Func<bool> reached)
    {
        var watch = Stopwatch.StartNew();
        while (!reached())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "The feeder did not get there.");
            await Task.Delay(20, Ct);
        }
    }

    private ProviderFeeder NewFeeder(FeedingFakeProvider provider) =>
        new(provider, provider, new SqliteMemoryProviderLedger(_harness.Database, _harness.Clock), _harness.Index, _harness.Indexer, _harness.Settings, _harness.Clock, _log);

    private void Strategy(string id, string name, string origin) =>
        _harness.Database.Execute(
            """
            INSERT INTO strategy_knowledge (id, name, description, entry_rules, exit_rules, risk_params, origin, created_at, updated_at)
            VALUES ($id, $name, 'A strategy.', '{}', '{}', '{}', $origin, $now, $now);
            """,
            ("$id", id),
            ("$name", name),
            ("$origin", origin),
            ("$now", _harness.Clock.GetUtcNow().ToUnixTimeMilliseconds()));

    private void Lesson(string id, string summary) =>
        _harness.Database.Execute(
            """
            INSERT INTO trade_lessons (id, outcome, profit_pct, lesson_summary, market_context, symbol, side, entry_price, exit_price, created_at)
            VALUES ($id, 'loss', -2.5, $summary, '{}', 'BTC-USDT', 'buy', 100, 97.5, $now);
            """,
            ("$id", id),
            ("$summary", summary),
            ("$now", _harness.Clock.GetUtcNow().ToUnixTimeMilliseconds()));

    private void Pattern(string id, string name) =>
        _harness.Database.Execute(
            """
            INSERT INTO trading_patterns (id, pattern_name, pattern_type, description, conditions, success_rate, sample_count, avg_return, created_at)
            VALUES ($id, $name, 'reversal', 'Two lows at one level.', '{}', 0.6, 12, 1.5, $now);
            """,
            ("$id", id),
            ("$name", name),
            ("$now", _harness.Clock.GetUtcNow().ToUnixTimeMilliseconds()));

    /// <summary>Articles numbered from <paramref name="startAt"/>; a higher number is dated later.</summary>
    private void News(int count, int startAt = 1)
    {
        _harness.Database.Execute("INSERT INTO news_sources (id, name, domain, created_at, updated_at) VALUES ('src1', 'Feed', 'feed.example', 1, 1) ON CONFLICT DO NOTHING;");
        using var connection = _harness.Database.Open();
        using var transaction = connection.BeginTransaction();
        for (var number = startAt; number < startAt + count; number++)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO news_articles (id, source_id, url, url_hash, content_hash, title, content, summary, published_at, fetched_at, created_at)
                VALUES ($id, 'src1', $url, $url, '', $title, '', $summary, $at, $at, $at);
                """;
            DatabaseQueries.Bind(
                insert,
                [
                    ("$id", NewsId(number)),
                    ("$url", string.Create(CultureInfo.InvariantCulture, $"https://feed.example/{number}")),
                    ("$title", string.Create(CultureInfo.InvariantCulture, $"Article {number}")),
                    ("$summary", string.Create(CultureInfo.InvariantCulture, $"Summary {number}.")),
                    ("$at", 1_700_000_000_000L + (number * 60_000L)),
                ]);
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }
}
