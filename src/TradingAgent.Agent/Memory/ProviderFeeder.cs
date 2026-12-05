using System.Globalization;
using Microsoft.Extensions.Logging;
using TradingAgent.Agent.Knowledge;
using TradingAgent.Core.Hosting;
using TradingAgent.Core.Memory;
using TradingAgent.Core.Settings;
using TradingAgent.Data.Knowledge;

namespace TradingAgent.Agent.Memory;

/// <summary>How far the mirror of one kind is, after the last pass.</summary>
/// <param name="Kind">One of <see cref="KnowledgeKinds"/>.</param>
/// <param name="Mirrored">Items the provider holds as the app holds them.</param>
/// <param name="ToDo">Items still to send, and removals still to make.</param>
/// <param name="Failed">
/// Items whose sending or removal failed, in the last pass or before and still in their pause. They are
/// tried again when the pause is over.
/// </param>
public sealed record KindProgress(string Kind, int Mirrored, int ToDo, int Failed);

/// <summary>How far the mirror is, for the pages.</summary>
/// <param name="Kinds">One entry per kind that is mirrored, in the order they are fed.</param>
/// <param name="LastPass">When the last pass that reached the provider ended; null before the first.</param>
public sealed record FeedProgress(IReadOnlyList<KindProgress> Kinds, DateTimeOffset? LastPass)
{
    public static FeedProgress None { get; } = new([], null);
}

/// <summary>
/// Mirrors the app's memories, strategies, trade lessons, patterns and newest news into the outside
/// memory provider, word for word, and keeps the mirror true: what changed is sent again, what is gone
/// is removed.
/// </summary>
/// <remarks>
/// <para>
/// <b>The app's store is the truth.</b> Each pass compares the app's tables with the ledger
/// (<see cref="IMemoryProviderLedger"/>) by a hash of what is sent. Nothing else tells the provider about
/// a change: a save, an edit, a deletion on a page, the nightly tidy-up and the Admin page's deletion of
/// a kind are all found by the comparison. Because the ledger is in the database, a removal the provider
/// could not take while it was down is made after the app was closed and opened again.
/// </para>
/// <para>
/// <b>Trust is decided by the one rule</b> of <see cref="KnowledgeTrust"/>, the rule the built-in recall
/// uses: a memory by its origin, a strategy only when the user or a chat wrote it, lessons and patterns
/// always, news never. An item sent as not trusted is never recalled unasked.
/// </para>
/// <para>
/// <b>Removals first, and always.</b> Every removal of a pass, of every kind, is made before the first
/// addition, and failures do not end them: a deleted memory must not be recalled a moment longer, and a
/// removal costs no embedding.
/// </para>
/// <para>
/// <b>Bounded work.</b> Only the newest <see cref="NewsCap"/> articles are mirrored: the provider's search
/// reads every item it holds, one by one. A pass sends at most <see cref="AdditionsPerPass"/> items,
/// newest first, each one embedding call on the user's model server; the next pass, after
/// <see cref="ContinueAfter"/>, goes on. The additions of a pass also end after
/// <see cref="MostFailuresInARow"/> failures in a row, which is a model server that is down, not a bad
/// item. An item that failed waits a growing pause of its own (<see cref="RetryPauses"/>) before it is
/// tried again, so that one item the provider always refuses does not cost a call at every pass.
/// </para>
/// <para>
/// <b>Strays.</b> Once after each time the provider became ready, the copies it holds are compared with
/// the ledger, and a copy no row knows is removed: one stored when the app stopped before it noted the
/// copy's id, or by a call the app gave up waiting for.
/// </para>
/// <para>
/// Nothing here logs the text of an item: kinds, counts and the type of a failure only.
/// </para>
/// </remarks>
public sealed partial class ProviderFeeder : IBackgroundService, IMemoryMirror, IDisposable
{
    /// <summary>How many of the newest news articles are mirrored. An older one is removed from the provider.</summary>
    /// <remarks>
    /// The memory kit's search compares the question with every item it holds: about 0.09 s at 1,000
    /// items and 2.8 s at 10,000 in the spike. News is the kind that grows by itself, and the agent's
    /// search of news by the built-in index is not bounded by this.
    /// </remarks>
    public const int NewsCap = 1000;

    /// <summary>The most items sent in one pass.</summary>
    /// <remarks>
    /// Each is one embedding call. At this size a pass holds a local model server for seconds, not for
    /// the minutes a first feeding of thousands of items would take in one go.
    /// </remarks>
    public const int AdditionsPerPass = 300;

    /// <summary>Failures in a row after which a pass ends. Each may have waited for the provider's whole timeout.</summary>
    public const int MostFailuresInARow = 3;

    /// <summary>The longest text sent for one item: the length the app's own embedder sends.</summary>
    /// <remarks>
    /// An embedding model reads a few thousand tokens at most. A longer text would fail at the model server
    /// every time, and the item would never be mirrored.
    /// </remarks>
    public const int MaxTextCharacters = OpenAiCompatibleEmbedder.MaxTextLength;

    /// <summary>The pauses an item waits after its first, second, third and later failures in a row.</summary>
    public static readonly IReadOnlyList<TimeSpan> RetryPauses =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1)];

    /// <summary>How long the feeder waits between passes when nothing wakes it. A net for a change nobody announced.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    /// <summary>The pause before the next pass when the last one stopped at <see cref="AdditionsPerPass"/> or after failures.</summary>
    public static readonly TimeSpan ContinueAfter = TimeSpan.FromSeconds(15);

    /// <summary>The kinds in the order they are fed: what recall uses first, news last.</summary>
    private static readonly KnowledgeKind[] _order =
    [
        KnowledgeIndex.Find(KnowledgeKinds.Memory)!,
        KnowledgeIndex.Find(KnowledgeKinds.TradeLesson)!,
        KnowledgeIndex.Find(KnowledgeKinds.Pattern)!,
        KnowledgeIndex.Find(KnowledgeKinds.Strategy)!,
        KnowledgeIndex.Find(KnowledgeKinds.News)!,
    ];

    private readonly IMemoryProvider? _provider;
    private readonly IProviderFeeding? _feeding;
    private readonly IMemoryProviderLedger _ledger;
    private readonly KnowledgeIndex _index;
    private readonly EmbeddingIndexer? _indexer;
    private readonly ISettingsStore _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<ProviderFeeder> _logger;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _pass = new(1, 1);
    private CancellationTokenSource? _stop;
    private Task? _loop;
    /// <summary>The items that failed, and when each may be tried again. Read and written by a pass only, under <see cref="_pass"/>.</summary>
    private readonly Dictionary<(string Kind, string Id), Retry> _retries = [];
    private FeedProgress _progress = FeedProgress.None;
    private int _renewAsked;
    private bool _renewing;
    private volatile bool _moreToDo;

    /// <summary>True once the provider's copies were compared with the ledger since it last became ready.</summary>
    private volatile bool _swept;

    /// <summary>When the first item in a pause may be tried again, in UTC ticks; 0 when none waits.</summary>
    private long _nextRetry;

    /// <param name="provider">The outside provider; null when none is registered, and then nothing runs.</param>
    /// <param name="feeding">Says when the provider's store was made new; null for a provider that never says.</param>
    /// <param name="ledger">What the provider holds of the app's items.</param>
    /// <param name="index">Reads the app's items with the text the search indexes.</param>
    /// <param name="indexer">Its <see cref="EmbeddingIndexer.Requested"/> wakes the feeder whenever something is saved; null in tests.</param>
    /// <param name="settings">Says whether the app's items are mirrored at all (<see cref="SettingKeys.MemoryProviderMirror"/>), and wakes a pass when that changes.</param>
    /// <param name="time">Clock for the time of the last pass and the waits.</param>
    /// <param name="logger">Receives kinds, counts and failure types. Never text.</param>
    public ProviderFeeder(
        IMemoryProvider? provider,
        IProviderFeeding? feeding,
        IMemoryProviderLedger ledger,
        KnowledgeIndex index,
        EmbeddingIndexer? indexer,
        ISettingsStore settings,
        TimeProvider time,
        ILogger<ProviderFeeder> logger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _provider = provider;
        _feeding = feeding;
        _ledger = ledger;
        _index = index;
        _indexer = indexer;
        _settings = settings;
        _time = time;
        _logger = logger;
        if (feeding is not null)
        {
            // Subscribed at once, not at start: a store made new before the loop runs must not be missed.
            feeding.FeedingNeeded += OnFeedingNeeded;
        }
    }

    /// <summary>Raised after <see cref="Progress"/> changed, on the feeder's thread.</summary>
    public event EventHandler? ProgressChanged;

    public string Name => "Memory feeder";

    /// <summary>How far the mirror is. Safe to read from any thread.</summary>
    public FeedProgress Progress => Volatile.Read(ref _progress);

    public Task StartAsync(CancellationToken stopping)
    {
        if (_provider is null || _stop is not null)
        {
            return Task.CompletedTask;
        }

        _stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _provider.StatusChanged += OnStatusChanged;
        _settings.Changed += OnSettingChanged;
        if (_indexer is not null)
        {
            _indexer.Requested += OnRequested;
        }

        var token = _stop.Token;
        _loop = Task.Run(() => LoopAsync(token), CancellationToken.None);
        // A provider that is ready already gets its first pass now, not in ten minutes.
        Wake();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken deadline)
    {
        if (_stop is null)
        {
            return;
        }

        if (_provider is not null)
        {
            _provider.StatusChanged -= OnStatusChanged;
        }

        _settings.Changed -= OnSettingChanged;

        if (_indexer is not null)
        {
            _indexer.Requested -= OnRequested;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.WaitAsync(deadline).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public void Dispose()
    {
        if (_feeding is not null)
        {
            _feeding.FeedingNeeded -= OnFeedingNeeded;
        }

        _wake.Dispose();
        _pass.Dispose();
        _stop?.Dispose();
    }

    /// <summary>Asks for a pass soon. Cheap; a pass asked for while one runs follows it.</summary>
    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A pass is asked for already.
        }
        catch (ObjectDisposedException)
        {
            // The app is closing.
        }
    }

    /// <summary>
    /// One pass over every kind: removes what is gone, sends what is new or changed, up to
    /// <see cref="AdditionsPerPass"/>. Ends quietly when there is no provider or it is not ready.
    /// </summary>
    /// <returns>The progress after the pass; the progress before it when the provider was not ready.</returns>
    public async Task<FeedProgress> RunOnceAsync(CancellationToken cancellationToken)
    {
        if (_provider is not { } provider)
        {
            return Progress;
        }

        await _pass.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsReady(provider))
            {
                _moreToDo = false;
                return Progress;
            }

            var name = provider.Name;
            var renewAsked = Interlocked.Exchange(ref _renewAsked, 0) == 1;
            if (!_renewing && (renewAsked || _feeding?.NeedsFeeding == true))
            {
                // The store holds nothing of what the ledger says it holds. Forgotten before anything is
                // sent, so that nothing sent to the new store is forgotten with it.
                _ledger.ForgetAll(name, null);
                _renewing = true;
                LogRenewing(_logger, name);
            }

            var pass = new Pass(provider, name, _time.GetUtcNow());
            if (!_swept && _feeding is not null)
            {
                await SweepStraysAsync(pass, _feeding, cancellationToken).ConfigureAwait(false);
            }

            var plans = _order.Select(PlanOf).ToList();
            // Every removal before any addition: what is gone must go even when the additions fail.
            foreach (var plan in plans)
            {
                await RemoveGoneAsync(pass, plan, cancellationToken).ConfigureAwait(false);
            }

            foreach (var plan in plans)
            {
                await AddChangedAsync(pass, plan, cancellationToken).ConfigureAwait(false);
            }

            if (!pass.Ended)
            {
                // An item that is gone from the app and from the ledger waits for nothing any more.
                var live = plans
                    .SelectMany(plan => plan.Items.Select(item => (plan.Kind.Name, item.Id)).Concat(plan.Rows.Keys.Select(id => (plan.Kind.Name, id))))
                    .ToHashSet();
                foreach (var key in _retries.Keys.Where(key => !live.Contains(key)).ToList())
                {
                    _retries.Remove(key);
                }
            }

            var kinds = plans.Select(plan => new KindProgress(plan.Kind.Name, plan.Mirrored, plan.ToDo, plan.Failed)).ToList();
            var toDo = kinds.Sum(kind => kind.ToDo);
            var failed = kinds.Sum(kind => kind.Failed);
            Volatile.Write(ref _nextRetry, _retries.Count == 0 ? 0 : _retries.Values.Min(retry => retry.NotBefore).UtcTicks);
            // Items in their pause do not make the next pass come sooner; the loop wakes when a pause ends.
            _moreToDo = !pass.Ended && toDo > 0;
            if (pass.Ended)
            {
                // The provider went away during the pass. What was done stands; the rest waits for it.
                return Progress;
            }

            if (_renewing && toDo == 0 && failed == 0)
            {
                _renewing = false;
                _feeding?.FeedingDone();
            }

            if (pass.Added + pass.Removed + pass.Failures > 0)
            {
                LogPass(_logger, name, pass.Added, pass.Removed, failed, toDo);
            }

            var progress = new FeedProgress(kinds, _time.GetUtcNow());
            Volatile.Write(ref _progress, progress);
            ProgressChanged?.Invoke(this, EventArgs.Empty);
            return progress;
        }
        finally
        {
            _pass.Release();
        }
    }

    /// <summary>The hash of what is sent for an item: its text and the marks that travel with it.</summary>
    /// <remarks>A change of the origin or of the trust is a change too: the provider keeps both with the text.</remarks>
    internal static string Hash(string text, string? origin, bool trusted) =>
        KnowledgeIndex.SourceHash(string.Create(CultureInfo.InvariantCulture, $"{text}\0{origin}\0{(trusted ? 1 : 0)}"));

    /// <summary>At most <see cref="MaxTextCharacters"/> characters, never half of a character that takes two.</summary>
    internal static string Cut(string text) =>
        text.Length <= MaxTextCharacters
            ? text
            : text[..(char.IsHighSurrogate(text[MaxTextCharacters - 1]) ? MaxTextCharacters - 1 : MaxTextCharacters)];

    private static bool IsReady(IMemoryProvider provider)
    {
        try
        {
            return provider.Availability.Available && provider.Status == ProviderStatus.Ready;
        }
#pragma warning disable CA1031 // A provider that cannot even say how it is, is not fed.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    /// <summary>What the app holds of one kind and what the ledger says the provider holds of it.</summary>
    private Plan PlanOf(KnowledgeKind kind)
    {
        // Mirror off: the app wants nothing in the provider, so every row of the ledger is a removal and
        // nothing is added. Only the facts the provider extracted from chats are left in it.
        var items = _settings.GetValue(SettingKeys.MemoryProviderMirror)
            ? _index.InUse(kind, kind.Name == KnowledgeKinds.News ? NewsCap : -1)
            : [];
        return new Plan(kind, items, _ledger.List(_provider!.Name, kind.Name).ToDictionary(row => row.ItemId, StringComparer.Ordinal));
    }

    /// <summary>Removes from the provider what the app no longer holds, or no longer mirrors.</summary>
    /// <remarks>Failures do not end the removals; only a provider that is not ready any more does.</remarks>
    private async Task RemoveGoneAsync(Pass pass, Plan plan, CancellationToken cancellationToken)
    {
        var wanted = new HashSet<string>(plan.Items.Select(item => item.Id), StringComparer.Ordinal);
        foreach (var row in plan.Rows.Values.Where(row => !wanted.Contains(row.ItemId)))
        {
            if (pass.Ended)
            {
                plan.ToDo++;
                continue;
            }

            if (Waits(pass, plan.Kind, row.ItemId))
            {
                plan.Failed++;
                continue;
            }

            var removed = await TryAsync(pass, plan.Kind, row.ItemId, addition: false, () => pass.Provider.RemoveAsync(plan.Kind.Name, row.ItemId, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            if (removed)
            {
                pass.Removed++;
            }
            else if (pass.Ended)
            {
                plan.ToDo++;
            }
            else
            {
                plan.Failed++;
            }
        }
    }

    /// <summary>Sends what is new or changed, newest first, while the pass may still add.</summary>
    private async Task AddChangedAsync(Pass pass, Plan plan, CancellationToken cancellationToken)
    {
        var kind = plan.Kind;
        // Newest first: InUse reads them in that order.
        foreach (var item in plan.Items)
        {
            var text = Cut(item.Text);
            var trusted = KnowledgeTrust.IsTrusted(kind.Name, item.Origin);
            var hash = Hash(text, item.Origin, trusted);
            plan.Rows.TryGetValue(item.Id, out var row);
            if (row is not null && row.Hash == hash)
            {
                plan.Mirrored++;
                continue;
            }

            if (Waits(pass, kind, item.Id))
            {
                plan.Failed++;
                continue;
            }

            if (pass.Ended || pass.Tired || pass.Added >= AdditionsPerPass)
            {
                plan.ToDo++;
                continue;
            }

            var sent = await TryAsync(
                pass,
                kind,
                item.Id,
                addition: true,
                async () =>
                {
                    if (row is not null)
                    {
                        // Changed: the old copy goes before the new one comes, never two at once.
                        await pass.Provider.RemoveAsync(kind.Name, item.Id, cancellationToken).ConfigureAwait(false);
                    }

                    await pass.Provider.FeedAsync(new KnowledgeItem(kind.Name, item.Id, text, trusted) { Origin = item.Origin }, cancellationToken)
                        .ConfigureAwait(false);
                    _ledger.MarkSynced(pass.Name, kind.Name, item.Id, hash);
                },
                cancellationToken).ConfigureAwait(false);
            if (sent)
            {
                pass.Added++;
                plan.Mirrored++;
            }
            else if (pass.Ended)
            {
                plan.ToDo++;
            }
            else
            {
                plan.Failed++;
            }
        }
    }

    /// <summary>
    /// Removes the copies the provider holds that no ledger row knows, of every kind. Done once after each
    /// time the provider became ready; a failure leaves it for the next pass.
    /// </summary>
    /// <remarks>
    /// Such a copy was stored when the app stopped before it noted the copy's id, or by a call the app gave
    /// up waiting for while the provider went on. Nothing would ever remove it, and it could hold the text
    /// of an item since edited or deleted. A pass makes every call of the feeder, one at a time, so no
    /// copy can be in the middle of being noted while this compares.
    /// </remarks>
    private async Task SweepStraysAsync(Pass pass, IProviderFeeding feeding, CancellationToken cancellationToken)
    {
        var removed = 0;
        try
        {
            foreach (var kind in _order)
            {
                var known = _ledger.List(pass.Name, kind.Name).SelectMany(row => row.ProviderIds).ToHashSet(StringComparer.Ordinal);
                var strays = (await feeding.HeldAsync(kind.Name, cancellationToken).ConfigureAwait(false))
                    .Where(copy => !known.Contains(copy.ProviderId))
                    .Select(copy => copy.ProviderId)
                    .ToList();
                if (strays.Count > 0)
                {
                    await feeding.DropAsync(strays, cancellationToken).ConfigureAwait(false);
                    removed += strays.Count;
                }
            }

            _swept = true;
        }
#pragma warning disable CA1031 // The sweep is tried again at the next pass; the pass goes on.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            // The type only: the message of a provider's exception may repeat an item's text.
            LogSweepFailed(_logger, pass.Name, ex.GetType().Name);
        }

        if (removed > 0)
        {
            LogStraysRemoved(_logger, pass.Name, removed);
        }
    }

    /// <summary>True while the item is in the pause after its last failure.</summary>
    private bool Waits(Pass pass, KnowledgeKind kind, string itemId) =>
        _retries.TryGetValue((kind.Name, itemId), out var retry) && retry.NotBefore > pass.Started;

    /// <summary>
    /// Runs one call of the provider for one item. False when it failed; then <see cref="Pass.Ended"/> says
    /// whether the provider went away, and the item waits its pause before it is tried again.
    /// </summary>
    /// <param name="addition">True for a sending: its failures in a row end the pass's additions (<see cref="Pass.Tired"/>).</param>
    private async Task<bool> TryAsync(Pass pass, KnowledgeKind kind, string itemId, bool addition, Func<Task> call, CancellationToken cancellationToken)
    {
        try
        {
            await call().ConfigureAwait(false);
            _retries.Remove((kind.Name, itemId));
            if (addition)
            {
                pass.FailuresInARow = 0;
            }

            return true;
        }
#pragma warning disable CA1031 // One item that fails is tried again after its pause; the others go on.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            if (!IsReady(pass.Provider))
            {
                // Not ready any more: the pass ends quietly, and nothing counts as failed.
                pass.Ended = true;
                return false;
            }

            pass.Failures++;
            if (addition)
            {
                pass.FailuresInARow++;
            }

            var failures = _retries.TryGetValue((kind.Name, itemId), out var before) ? before.Failures + 1 : 1;
            _retries[(kind.Name, itemId)] = new Retry(failures, pass.Started + RetryPauses[Math.Min(failures, RetryPauses.Count) - 1]);
            // The type only: the message of a provider's exception may repeat the item's text.
            LogItemFailed(_logger, pass.Name, kind.Name, ex.GetType().Name);
            return false;
        }
    }

    /// <summary>How long the loop waits for the next pass when nothing wakes it.</summary>
    private TimeSpan NextWait()
    {
        if (_moreToDo)
        {
            return ContinueAfter;
        }

        var next = Volatile.Read(ref _nextRetry);
        if (next == 0)
        {
            return Interval;
        }

        var untilRetry = new DateTimeOffset(next, TimeSpan.Zero) - _time.GetUtcNow();
        return untilRetry <= TimeSpan.Zero ? ContinueAfter : untilRetry < Interval ? untilRetry : Interval;
    }

    private void OnFeedingNeeded(object? sender, EventArgs e)
    {
        Interlocked.Exchange(ref _renewAsked, 1);
        Wake();
    }

    private void OnStatusChanged(object? sender, EventArgs e)
    {
        if (_provider is { } provider && IsReady(provider))
        {
            Wake();
        }
        else
        {
            // A provider that comes back may hold copies from calls cut off while it went away.
            _swept = false;
        }
    }

    private void OnRequested(object? sender, EventArgs e) => Wake();

    private void OnSettingChanged(object? sender, SettingChangedEventArgs e)
    {
        if (e.Key == SettingKeys.MemoryProviderMirror.Name)
        {
            Wake();
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // Whichever comes first: something was saved, the provider became ready, or the wait is over.
                await _wake.WaitAsync(NextWait(), cancellationToken).ConfigureAwait(false);
                try
                {
                    await RunOnceAsync(cancellationToken).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // The database may be busy for a moment; the next pass tries again.
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    LogPassFailed(_logger, ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The app is closing.
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The store of memory provider {Provider} is new: everything is fed to it again.")]
    private static partial void LogRenewing(ILogger logger, string provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "Memory provider {Provider}: {Added} items sent, {Removed} removed, {Failed} failed, {ToDo} to do.")]
    private static partial void LogPass(ILogger logger, string provider, int added, int removed, int failed, int toDo);

    // No text of an item, and no exception object: its message may hold such text.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Memory provider {Provider} could not take an item of kind {Kind} ({Failure}). It is tried again.")]
    private static partial void LogItemFailed(ILogger logger, string provider, string kind, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A feeding pass failed ({Failure}). The next pass tries again.")]
    private static partial void LogPassFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Memory provider {Provider} could not be compared with the ledger ({Failure}). The next pass tries again.")]
    private static partial void LogSweepFailed(ILogger logger, string provider, string failure);

    [LoggerMessage(Level = LogLevel.Information, Message = "Memory provider {Provider} held {Count} copies no ledger row knew; they were removed.")]
    private static partial void LogStraysRemoved(ILogger logger, string provider, int count);

    /// <summary>One item's failures in a row, and when it may be tried again.</summary>
    private sealed record Retry(int Failures, DateTimeOffset NotBefore);

    /// <summary>One kind in one pass: what the app holds, what the ledger says, and the counts so far.</summary>
    private sealed class Plan(KnowledgeKind kind, IReadOnlyList<IndexedItem> items, Dictionary<string, LedgerEntry> rows)
    {
        public KnowledgeKind Kind { get; } = kind;

        public IReadOnlyList<IndexedItem> Items { get; } = items;

        public Dictionary<string, LedgerEntry> Rows { get; } = rows;

        public int Mirrored { get; set; }

        public int ToDo { get; set; }

        public int Failed { get; set; }
    }

    /// <summary>What one pass did so far, and whether it must stop.</summary>
    private sealed class Pass(IMemoryProvider provider, string name, DateTimeOffset started)
    {
        public IMemoryProvider Provider { get; } = provider;

        public string Name { get; } = name;

        /// <summary>When the pass began: the pauses of failed items are measured from it.</summary>
        public DateTimeOffset Started { get; } = started;

        public int Added { get; set; }

        public int Removed { get; set; }

        /// <summary>Calls that failed in this pass, additions and removals.</summary>
        public int Failures { get; set; }

        /// <summary>Additions that failed in a row.</summary>
        public int FailuresInARow { get; set; }

        /// <summary>True once the provider stopped being ready.</summary>
        public bool Ended { get; set; }

        /// <summary>True after <see cref="MostFailuresInARow"/> additions failed in a row: the rest of the additions wait.</summary>
        public bool Tired => FailuresInARow >= MostFailuresInARow;
    }
}
