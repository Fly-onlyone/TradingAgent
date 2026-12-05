using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TradingAgent.Agent.Knowledge;
using TradingAgent.Agent.Mcp;
using TradingAgent.Core;
using TradingAgent.Core.Agent;
using TradingAgent.Core.Hosting;
using TradingAgent.Core.Memory;
using TradingAgent.Core.Settings;
using TradingAgent.Data.Knowledge;

namespace TradingAgent.Agent.Memory.Mem0;

/// <summary>
/// The memory kit (Mem0 in a Node program on this computer) as the app's outside memory provider: it
/// runs the kit for as long as the app runs and answers <see cref="IMemoryProvider"/> through it.
/// </summary>
/// <remarks>
/// <para>
/// One child process, supervised like the trade kit: restarted with a growing wait when it dies, and
/// again when a setting it was started with changes. It runs only when <c>memory.provider</c> is
/// <c>mem0</c> and every address it would use is on this computer (<see cref="LoopbackAddress"/>).
/// </para>
/// <para>
/// <b>Trust is decided here, not in the kit.</b> What the kit extracts from a chat turn arrives as not
/// trusted. Each fact is checked in this class (<see cref="SyncTurnAsync"/>), and only then marked as
/// trusted; a fact left unchecked is swept. Recall asks for trusted items only, reads a copy of the
/// app's own items from the app's tables (<see cref="ProviderHits"/>), and the manager drops any item
/// not marked so.
/// </para>
/// <para>
/// <b>Nothing a member is given or returns is logged</b>: no question, no memory, no turn, and no
/// exception object, whose message may repeat them. The kit's error stream is filtered by the launcher.
/// </para>
/// <para>
/// A failure never reaches a turn: recall and search answer an empty list when the kit is not ready,
/// fails or is late. The members the pages use (facts, wipe) throw <see cref="MemoryKitException"/>
/// with a sentence fit to show.
/// </para>
/// </remarks>
public sealed partial class Mem0Service : IBackgroundService, IMemoryService, IChatFactExtraction, IProviderFeeding, IMemoryServicePause, ITurnSyncLimit
{
    public const string ProviderName = "mem0";

    public const string SwitchedOff = "The memory service is switched off.";

    public const string NoLocalEmbedder =
        "The memory service needs an embedding model on this computer. On the Knowledge page, under Search by meaning, choose Ollama, LM Studio, Llama or a custom address on this computer.";

    public const string NoEmbeddingModel = "The memory service needs the address and the model of an embedding server, and the settings for search by meaning do not name both.";

    public const string NotLocal =
        "The memory service talks only to model servers on this computer, and an address in its settings is not on this computer.";

    public const string KitMissing = "The memory kit is not part of this installation.";

    public const string ModelNameTooLong = "The memory service takes model names of at most 300 characters, and a model name in its settings is longer.";

    public const string ModelServerDown = "The model server does not answer. The memory service tries again in a moment.";

    public const string StartingUp = "The memory service is starting.";

    public const string ReadyWithChat = "The memory service is ready.";

    public const string ReadyWithoutChat = "The memory service is ready without a chat model: facts are not extracted from chats.";

    public const string StoppedUnexpectedly = "The memory service stopped unexpectedly. It is started again in a moment.";

    public const string PausedForBackup = "The memory service is paused while a backup is made.";

    public const string CloudModel =
        "The memory service does not use cloud models: a model whose name ends in -cloud, or whose tag holds cloud, runs at another company, and the text would leave this computer.";

    public const string StoreNotMoved =
        "The memory service could not move its facts to the new embedding model. Switch back to the embedding model it had, or press \"Remove everything from the service\" on the Knowledge page.";

    /// <summary>The longest text the kit takes in one argument.</summary>
    public const int MaxTextCharacters = 8000;

    /// <summary>The most ids the kit takes in one <c>delete</c>.</summary>
    public const int MaxIdsPerCall = 500;

    /// <summary>The longest wait for <c>add_turn</c>: a local chat model reads a long extraction prompt.</summary>
    public static readonly TimeSpan TurnTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The longest wait for <c>rebuild</c>, which embeds every fact again with the new model, one call each.
    /// </summary>
    public static readonly TimeSpan RebuildTimeout = TimeSpan.FromMinutes(10);

    /// <summary>How long the watched settings must be quiet before a change of them starts the kit again.</summary>
    /// <remarks>
    /// The Knowledge page saves a model name or an address at every key the user types. Without the wait,
    /// typing "nomic-embed-text" would start the kit sixteen times, each start probing the model server.
    /// </remarks>
    public static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(2);

    /// <summary>How long the kit must stay ready before its restart wait goes back to the shortest.</summary>
    /// <remarks>A kit that dies right after each start would otherwise be started every 2 seconds for ever.</remarks>
    public static readonly TimeSpan StableAfter = TimeSpan.FromMinutes(1);

    /// <summary>How often a ready kit is swept for facts the app's check never trusted.</summary>
    public static readonly TimeSpan FactSweepInterval = TimeSpan.FromMinutes(5);

    /// <summary>How old a fact that is not trusted must be before the sweep deletes it.</summary>
    /// <remarks>
    /// Longer than the moment between <c>add_turn</c> storing a fact and <see cref="SyncTurnAsync"/>
    /// checking it, as a rule. Not always: marking facts trusted costs one embedding call each, so a
    /// turn of many facts on a slow embedder can still be at it after this. So the sweep also waits
    /// while a turn sync is under way (<see cref="SweepUncheckedFactsAsync"/>).
    /// </remarks>
    public static readonly TimeSpan UncheckedFactAge = TimeSpan.FromMinutes(10);

    /// <summary>The longest wait for the kit to stop so that its store can be removed (<see cref="ForgetFactsIfAskedAsync"/>).</summary>
    private static readonly TimeSpan _forgetPauseLimit = TimeSpan.FromSeconds(20);

    /// <summary>What a turn's sync may take beyond its three calls.</summary>
    private static readonly TimeSpan _syncMargin = TimeSpan.FromSeconds(30);

    /// <summary>How much longer the client waits for a request than the longest wait of any call.</summary>
    private static readonly TimeSpan _clientMargin = TimeSpan.FromMinutes(1);

    /// <summary>How long the handshake of a start may take.</summary>
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The longest wait for a call that may wait for the embedding server: <c>status</c> (the kit's
    /// probe), every write that embeds, and the calls that queue behind one.
    /// </summary>
    /// <remarks>
    /// The kit gives one embedding request 60 s and tries it once more, so such a call can take two
    /// minutes while the server hangs. A shorter wait here gives up while the kit goes on: an item
    /// would then be stored without the ledger knowing its id, a copy that no removal ever finds.
    /// </remarks>
    public static readonly TimeSpan ModelCallTimeout = TimeSpan.FromSeconds(150);

    /// <summary>The longest pause between two questions whether the kit is ready.</summary>
    private static readonly TimeSpan _longestReadyPoll = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan[] _restartDelays =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60)];

    /// <summary>The settings a running kit was started from. A change of one of them may need a new start.</summary>
    private static readonly HashSet<string> _watched = new(StringComparer.Ordinal)
    {
        SettingKeys.MemoryProvider.Name,
        SettingKeys.MemoryProviderChatUrl.Name,
        SettingKeys.MemoryProviderChatModel.Name,
        SettingKeys.EmbeddingProvider.Name,
        SettingKeys.EmbeddingBaseUrl.Name,
        SettingKeys.EmbeddingModel.Name,
    };

    private readonly IMemoryKitLauncher _launcher;
    private readonly ISettingsStore _settings;
    private readonly IMemoryProviderLedger _ledger;
    private readonly KnowledgeIndex _index;
    private readonly AppInfo _info;
    private readonly TimeProvider _time;
    private readonly ILogger<Mem0Service> _logger;
    private readonly Lock _sync = new();

    private CancellationTokenSource? _stopping;
    private Task _supervisor = Task.CompletedTask;
    private TaskCompletionSource _restart = NewSignal();
    private volatile McpClient? _client;

    /// <summary>
    /// The kit whose store was built with another embedding model and whose facts could not be moved.
    /// Only a full wipe is asked of it (<see cref="WipeAsync"/>), the user's choice.
    /// </summary>
    private volatile McpClient? _stuck;

    /// <summary>Starts the kit again once the watched settings were quiet for <see cref="SettleTime"/>. Guarded by <see cref="_sync"/>.</summary>
    private ITimer? _settle;

    private volatile State _state = new(ProviderStatus.Stopped, MemoryAvailability.Missing(SwitchedOff), SwitchedOff, false);
    private volatile Wanted? _running;
    private volatile bool _needsFeeding;

    /// <summary>Pauses under way (<see cref="PauseAsync"/>). Guarded by <see cref="_sync"/>.</summary>
    private int _holds;

    /// <summary>Completed once the kit is down and held. Guarded by <see cref="_sync"/>; new after the last pause ended.</summary>
    private TaskCompletionSource _held = NewSignal();

    /// <summary>1 while the facts are being removed (<see cref="ForgetFactsIfAskedAsync"/>).</summary>
    private int _forgetting;

    /// <summary>Turn syncs under way (<see cref="SyncTurnAsync"/>); the sweep of unchecked facts waits for them.</summary>
    private int _turnSyncs;

    /// <summary>1 when a sweep was put off for a turn sync; the last sync to end then wakes the sweep.</summary>
    private int _sweepPutOff;

    /// <summary>Completed when a sweep that was put off may run now. New after each wake.</summary>
    private TaskCompletionSource _sweepAgain = NewSignal();

    /// <param name="launcher">Starts the kit.</param>
    /// <param name="settings">Tells whether the kit is wanted and how it is started, and when that changes.</param>
    /// <param name="ledger">The kit's ids of what the app fed it, under <see cref="ProviderName"/>.</param>
    /// <param name="index">The app's own items: a recall hit for one of them is read from here, not from the kit.</param>
    /// <param name="info">The app's version, told to the kit.</param>
    /// <param name="time">Clock for the waits between restarts, the settling of settings and the sweeps.</param>
    /// <param name="logger">Receives states, counts and failure kinds. Never text.</param>
    public Mem0Service(
        IMemoryKitLauncher launcher,
        ISettingsStore settings,
        IMemoryProviderLedger ledger,
        KnowledgeIndex index,
        AppInfo info,
        TimeProvider time,
        ILogger<Mem0Service> logger)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _launcher = launcher;
        _settings = settings;
        _ledger = ledger;
        _index = index;
        _info = info;
        _time = time;
        _logger = logger;
    }

    /// <summary>Raised after <see cref="Status"/>, <see cref="Availability"/> or <see cref="StatusText"/> changed, on the thread that changed it.</summary>
    public event EventHandler? StatusChanged;

    /// <summary>
    /// Raised when the kit's store was made new (first start, or after a change of the embedding model)
    /// and holds nothing of what the app knows. The feeder answers it by feeding everything again.
    /// </summary>
    public event EventHandler? FeedingNeeded;

    string IBackgroundService.Name => "Memory kit";

    string IMemoryProvider.Name => ProviderName;

    public MemoryAvailability Availability => _state.Availability;

    public ProviderStatus Status => _state.Status;

    /// <summary>Where the service is, in one sentence for the user: why it is not running, or that it is ready.</summary>
    public string StatusText => _state.Text;

    /// <inheritdoc/>
    /// <remarks>Read by <see cref="MemoryAutoSaver"/>, which stands down for chats while this is true.</remarks>
    public bool ExtractsFromChats => _state is { Status: ProviderStatus.Ready, HasChat: true } && _client is not null;

    /// <summary>
    /// True from the moment the store was made new until <see cref="FeedingDone"/>: everything the app
    /// knows must be fed again.
    /// </summary>
    public bool NeedsFeeding => _needsFeeding;

    /// <summary>The longest wait for a call that reads only (<c>search</c>, <c>list</c>). Tests set a shorter one.</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The longest wait for a call that writes, or asks whether the kit is ready. Tests set a shorter one.</summary>
    /// <remarks>See <see cref="ModelCallTimeout"/>, its value outside tests.</remarks>
    public TimeSpan WriteTimeout { get; init; } = ModelCallTimeout;

    /// <summary>The first pause between two questions whether the kit is ready; it doubles up to 30 s. Tests set a shorter one.</summary>
    public TimeSpan ReadyPoll { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long the watched settings must be quiet before the kit is started again. Tests set a shorter one.</summary>
    /// <remarks>See <see cref="SettleDelay"/>, its value outside tests.</remarks>
    public TimeSpan SettleTime { get; init; } = SettleDelay;

    /// <inheritdoc/>
    /// <remarks>
    /// <c>add_turn</c>, then <c>delete</c> and <c>trust</c>, each with its own wait, and a margin. The
    /// manager's own limit is shorter than an extraction may take; given up there, the kit would go on
    /// and store facts nobody checks.
    /// </remarks>
    public TimeSpan TurnSyncLimit => TurnTimeout + WriteTimeout + WriteTimeout + _syncMargin;

    /// <summary>The client's own limit for one request: longer than the wait of any call.</summary>
    /// <remarks>
    /// The client takes one limit for every request on the connection. Were it shorter than a call's own
    /// wait (a rebuild's ten minutes), the client would end that call first, as a failed connection, and
    /// the kit would be started again and rebuild again, for ever. Longer, the call's own wait ends it,
    /// as a timeout.
    /// </remarks>
    internal TimeSpan ClientRequestLimit => new[] { TurnTimeout, RebuildTimeout, StartTimeout, WriteTimeout, CallTimeout }.Max() + _clientMargin;

    /// <summary>Called by the feeder once everything was fed again.</summary>
    public void FeedingDone() => _needsFeeding = false;

    public Task StartAsync(CancellationToken stopping)
    {
        lock (_sync)
        {
            if (_stopping is not null)
            {
                return Task.CompletedTask;
            }

            _stopping = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            _settings.Changed += OnSettingChanged;
            var token = _stopping.Token;
            // Not awaited: the kit takes seconds to start and the app must not wait for it.
            _supervisor = Task.Run(() => SuperviseAsync(token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken deadline)
    {
        CancellationTokenSource? stopping;
        lock (_sync)
        {
            stopping = _stopping;
            _stopping = null;
        }

        if (stopping is null)
        {
            return;
        }

        _settings.Changed -= OnSettingChanged;
        lock (_sync)
        {
            _settle?.Dispose();
            _settle = null;
        }

        await stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _supervisor.WaitAsync(deadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The app will not wait longer; the job object ends the process when the app exits.
        }

        lock (_sync)
        {
            if (_holds > 0 && _supervisor.IsCompleted)
            {
                // No supervisor, so no kit: a pause that waits has what it asked for.
                _held.TrySetResult();
            }
        }

        stopping.Dispose();
    }

    /// <summary>Stops the kit for a backup of its files, and keeps it stopped until the handle is disposed.</summary>
    /// <exception cref="TimeoutException">The kit did not stop within <paramref name="limit"/>; nothing is held.</exception>
    /// <remarks>
    /// <para>
    /// The supervisor ends the kit as the app's exit does: its input closes, a call under way gets
    /// <see cref="MemoryKitLauncher.GracefulExit"/> to finish, then the kit is ended by force. The pause
    /// is had once the process is gone. While it lasts the supervisor starts nothing, whatever a setting
    /// says; recall and search answer empty and the feeder waits, as for a kit that is down.
    /// </para>
    /// <para>
    /// The kit has no call that closes its files, so stopping it is the one way to be sure it writes
    /// nothing while they are copied.
    /// </para>
    /// </remarks>
    public async Task<IAsyncDisposable> PauseAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        Task held;
        lock (_sync)
        {
            _holds++;
            if (_stopping is null && _supervisor.IsCompleted)
            {
                // Not started, or stopped: nothing runs, and a start now holds at once.
                _held.TrySetResult();
            }

            held = _held.Task;
        }

        var hold = new Hold(this);
        Reload();
        try
        {
            await held.WaitAsync(limit, _time, cancellationToken).ConfigureAwait(false);
            return hold;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            await hold.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Starts the kit again with the settings as they are now.</summary>
    public void Reload() => Volatile.Read(ref _restart).TrySetResult();

    /// <summary>Does nothing: the background service host starts the kit, not a turn.</summary>
    public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Always empty: only the app decides what stands in the system prompt.</summary>
    public string PromptBlock(int maxCharacters) => string.Empty;

    /// <summary>
    /// The trusted items the kit finds for the message, within the request's budget. Empty when the kit is
    /// not ready, fails or is late; never an exception.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A fed item comes back under its own kind and id, so the manager drops it when the built-in
    /// provider found it too. Its text and its trust are the app's, read again from the app's tables
    /// (<see cref="ProviderHits.Resolve"/>): the kit's copy may be stray or stale (stored when the app
    /// stopped before it noted the copy, or of an item edited or deleted since). A hit whose item is gone,
    /// out of use, or not trusted by the app's rule is dropped. A fact comes back as
    /// <see cref="KnowledgeKinds.Fact"/> under the kit's id, with the kit's mark, which only the app's own
    /// check sets.
    /// </para>
    /// <para>
    /// The kit is asked for the bar of the built-in recall
    /// (<see cref="BuiltInMemoryProvider.RecallMinimumSimilarity"/>): both compare vectors of the same
    /// embedding model by cosine. Mem0's own bar is 0.1, and a real model calls small talk and a trading
    /// note about 0.3 alike, so without it every "thanks" would recall the closest notes.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<RecalledItem>> RecallAsync(RecallRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_client is not { } client || request.Limit <= 0 || string.IsNullOrWhiteSpace(request.Query))
        {
            return [];
        }

        var wait = request.Budget == Timeout.InfiniteTimeSpan || request.Budget > CallTimeout ? CallTimeout : request.Budget;
        if (wait <= TimeSpan.Zero)
        {
            return [];
        }

        try
        {
            var result = await CallAsync(
                    client,
                    "search",
                    writer => WriteSearch(writer, request.Query, request.Limit, kinds: null, trustedOnly: true, BuiltInMemoryProvider.RecallMinimumSimilarity),
                    wait,
                    cancellationToken)
                .ConfigureAwait(false);
            return Admitted(ProviderHits.Resolve(_index, Results(result)));
        }
#pragma warning disable CA1031 // Recall helps a turn and must never stop one, whatever went wrong.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                LogCallFailed(_logger, "recall", Failure(ex));
            }

            return [];
        }
    }

    /// <summary>
    /// What the kit finds for a question the agent asked, trusted or not, each marked. Empty when the kit
    /// is not ready, fails or is late.
    /// </summary>
    /// <remarks>
    /// With the bar of the built-in search (<see cref="KnowledgeSearch.MinimumSimilarity"/>), for the
    /// reason given at <see cref="RecallAsync"/>: the results are interleaved with the built-in ones, and
    /// what Mem0's bar of 0.1 lets through would push those down.
    /// </remarks>
    public async Task<IReadOnlyList<RecalledItem>> SearchAsync(MemorySearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_client is not { } client || request.Limit <= 0 || string.IsNullOrWhiteSpace(request.Query))
        {
            return [];
        }

        List<string>? kinds = null;
        if (request.Kinds is { } asked)
        {
            kinds = [.. asked.Select(MemoryKitKinds.ToKit).OfType<string>().Distinct(StringComparer.Ordinal)];
            if (kinds.Count == 0)
            {
                return [];
            }
        }

        try
        {
            var result = await CallAsync(
                    client,
                    "search",
                    writer => WriteSearch(writer, request.Query, request.Limit, kinds, trustedOnly: false, KnowledgeSearch.MinimumSimilarity),
                    CallTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
            return Results(result);
        }
#pragma warning disable CA1031 // A search the agent asked for answers nothing rather than fail the tool.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                LogCallFailed(_logger, "search", Failure(ex));
            }

            return [];
        }
    }

    /// <summary>
    /// Has the kit extract facts from a completed chat turn, then checks each fact here: it is trusted only
    /// when <see cref="MemoryGuard"/> lets it pass and it rests on the user's own words; any other is deleted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only a turn of a chat with the user, and only with a chat model. The kit is sent the user's words as
    /// the chat shows them (<see cref="TurnRecord.UserText"/>), never the text the model was given with
    /// the recalled block in it: recalled text the kit read back would come out as a fact about the user.
    /// </para>
    /// <para>
    /// The check is the auto-saver's: at least <see cref="MemoryAutoSaver.MinUserWords"/> of a fact's words
    /// must occur in what the user typed in this turn, "the" and "user" not counted. A fact that only the
    /// reply said (a web page the agent read, a stranger's sentence it repeated) fails it.
    /// </para>
    /// <para>
    /// The kit stores every fact as not trusted, and <c>trust</c> and <c>delete</c> come after
    /// <c>add_turn</c>. When the app stops between them, or gives up waiting while the kit goes on, a
    /// fact stays as it was stored: not trusted, so never recalled unasked, and deleted by the next sweep
    /// once it is <see cref="UncheckedFactAge"/> old (<see cref="SweepUncheckedFactsAsync"/>).
    /// </para>
    /// <para>
    /// A kit that answers <c>busy</c> holds too many turns already: this turn is skipped, which is not a
    /// failure of the kit, and nothing of it is stored.
    /// </para>
    /// </remarks>
    public async Task SyncTurnAsync(TurnRecord turn, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(turn);
        if (!turn.Completed || turn.Purpose != SessionPurpose.Chat || string.IsNullOrWhiteSpace(turn.UserText)
            || _client is not { } client || !ExtractsFromChats)
        {
            return;
        }

        Interlocked.Increment(ref _turnSyncs);
        try
        {
            await SyncCheckedAsync(client, turn, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TurnSyncEnded();
        }
    }

    /// <summary>The work of <see cref="SyncTurnAsync"/>, counted as under way by it.</summary>
    private async Task SyncCheckedAsync(McpClient client, TurnRecord turn, CancellationToken cancellationToken)
    {
        var user = Cut(turn.UserText);
        var reply = Cut(turn.ReplyText);
        JsonElement result;
        try
        {
            result = await CallAsync(
                client,
                "add_turn",
                writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("session_id", turn.SessionId);
                    writer.WriteString("user", user);
                    writer.WriteString("assistant", reply);
                    writer.WriteEndObject();
                },
                TurnTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        catch (MemoryKitException ex) when (ex.Code == MemoryKitException.Busy)
        {
            LogTurnSkipped(_logger, turn.SessionId);
            return;
        }

        var own = MemoryRun.WordsOf([user]);
        var good = new List<string>();
        var bad = new List<string>();
        if (result.TryGetProperty("facts", out var facts) && facts.ValueKind == JsonValueKind.Array)
        {
            foreach (var fact in facts.EnumerateArray())
            {
                if (Text(fact, "id") is not { } id)
                {
                    continue;
                }

                var text = Text(fact, "text");
                var passes = text is not null
                    && MemoryGuard.Check(text) is null
                    && MemoryRun.RestsOn(text, own, MemoryAutoSaver.MinUserWords, MemoryAutoSaver.NotCounted);
                (passes ? good : bad).Add(id);
            }
        }

        // Deleted first: should the trust call then fail, nothing that failed the check is left behind.
        if (bad.Count > 0)
        {
            await CallAsync(client, "delete", writer => WriteIds(writer, bad), WriteTimeout, cancellationToken).ConfigureAwait(false);
        }

        if (good.Count > 0)
        {
            // Each trusted fact costs the kit one embedding call: it re-embeds on a change of marks.
            await CallAsync(client, "trust", writer => WriteIds(writer, good), WriteTimeout, cancellationToken).ConfigureAwait(false);
        }

        LogTurnChecked(_logger, turn.SessionId, good.Count, bad.Count);
    }

    /// <summary>Counts a turn sync as ended; the last one wakes a sweep that was put off for it.</summary>
    private void TurnSyncEnded()
    {
        if (Interlocked.Decrement(ref _turnSyncs) == 0 && Interlocked.Exchange(ref _sweepPutOff, 0) == 1)
        {
            Volatile.Read(ref _sweepAgain).TrySetResult();
        }
    }

    /// <summary>Does nothing: the kit keeps nothing per session that must be let go.</summary>
    public Task EndSessionAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Does nothing: <see cref="ProviderFeeder"/> mirrors the memories from the app's store.</summary>
    /// <remarks>
    /// One path for every change: the feeder compares the app's tables with the ledger and is woken
    /// wherever the app saves something. A second path here would race it for the same ledger row.
    /// </remarks>
    public Task MemoryWrittenAsync(MemoryNote memory, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Does nothing: <see cref="ProviderFeeder"/> finds the deleted memory by its ledger row and removes it,
    /// also when the kit was down when it was deleted.
    /// </summary>
    public Task MemoryDeletedAsync(string memoryId, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The facts the kit extracted from chats, newest first, trusted or not.</summary>
    /// <exception cref="MemoryKitException">The kit is not ready, or failed.</exception>
    public async Task<IReadOnlyList<ProviderFact>> ListFactsAsync(int limit, CancellationToken cancellationToken)
    {
        var client = ReadyClient();
        var result = await CallAsync(
            client,
            "list",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("kind", MemoryKitKinds.Fact);
                writer.WriteNumber("limit", Math.Clamp(limit, 1, 500));
                writer.WriteEndObject();
            },
            CallTimeout,
            cancellationToken).ConfigureAwait(false);

        var facts = new List<ProviderFact>();
        if (result.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (Text(item, "id") is { } id && Text(item, "text") is { } text)
                {
                    // Only an explicit true counts, as in a search result.
                    var trusted = item.TryGetProperty("trusted", out var mark) && mark.ValueKind == JsonValueKind.True;
                    facts.Add(new ProviderFact(id, text, UnixMilliseconds(Text(item, "updated_at") ?? Text(item, "created_at")), trusted));
                }
            }
        }

        return facts;
    }

    /// <summary>Changes the text of one fact, after <see cref="MemoryGuard"/> let the new text pass.</summary>
    /// <exception cref="MemoryRefusedException">The guard refused the text; the message is its sentence.</exception>
    /// <exception cref="MemoryKitException">The kit is not ready, or failed.</exception>
    public async Task<bool> UpdateFactAsync(string id, string text, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(text);
        if (MemoryGuard.Check(text) is { } refused)
        {
            throw new MemoryRefusedException(refused);
        }

        var client = ReadyClient();
        var result = await CallAsync(
            client,
            "update",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("id", id);
                writer.WriteString("text", Cut(text));
                writer.WriteEndObject();
            },
            WriteTimeout,
            cancellationToken).ConfigureAwait(false);
        return result.TryGetProperty("updated", out var updated) && updated.ValueKind == JsonValueKind.True;
    }

    /// <summary>Removes one fact for good.</summary>
    /// <exception cref="MemoryKitException">The kit is not ready, or failed.</exception>
    public async Task<bool> DeleteFactAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var client = ReadyClient();
        var result = await CallAsync(client, "delete", writer => WriteIds(writer, [id]), WriteTimeout, cancellationToken).ConfigureAwait(false);
        return result.TryGetProperty("deleted", out var deleted) && deleted.TryGetInt32(out var count) && count > 0;
    }

    /// <summary>
    /// Stores one thing the app knows word for word, in place of what was stored for it before, and notes
    /// the kit's ids for it in the ledger.
    /// </summary>
    /// <exception cref="MemoryKitException">The kit is not ready, or failed. Nothing new was noted.</exception>
    /// <remarks>
    /// <para>
    /// An item that is not trusted stays so in the kit for good, and recall never returns it. The origin
    /// sent is the item's own (<see cref="KnowledgeItem.Origin"/>), or <c>app</c> for a kind that keeps none.
    /// </para>
    /// <para>
    /// The old copy goes first: the app's store is the truth, and a second, stale copy that could still be
    /// recalled is worse than none for a moment.
    /// </para>
    /// </remarks>
    public async Task FeedAsync(KnowledgeItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Kind == KnowledgeKinds.Fact || MemoryKitKinds.ToKit(item.Kind) is not { } kitKind || string.IsNullOrWhiteSpace(item.Text))
        {
            return;
        }

        var client = ReadyClient();
        await RemoveAsync(item.Kind, item.Id, cancellationToken).ConfigureAwait(false);
        var result = await CallAsync(
            client,
            "add_item",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("kind", kitKind);
                writer.WriteString("item_id", item.Id);
                writer.WriteString("origin", item.Origin ?? "app");
                writer.WriteBoolean("trusted", item.Trusted);
                writer.WriteString("text", Cut(item.Text));
                writer.WriteEndObject();
            },
            WriteTimeout,
            cancellationToken).ConfigureAwait(false);

        var ids = new List<string>();
        if (result.TryGetProperty("ids", out var given) && given.ValueKind == JsonValueKind.Array)
        {
            ids.AddRange(given.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString()!).Where(id => id.Length > 0));
        }

        _ledger.Record(ProviderName, item.Kind, item.Id, ids);
    }

    /// <summary>
    /// Removes what was stored for one item, by the ids the ledger noted, and then forgets them. An item
    /// the kit never got is not an error.
    /// </summary>
    /// <exception cref="MemoryKitException">The kit is not ready, or failed. The ledger keeps the ids, so the feeder tries again.</exception>
    public async Task RemoveAsync(string kind, string itemId, CancellationToken cancellationToken)
    {
        var ids = _ledger.Find(ProviderName, kind, itemId);
        if (ids.Count > 0)
        {
            var client = ReadyClient();
            await CallAsync(client, "delete", writer => WriteIds(writer, ids), WriteTimeout, cancellationToken).ConfigureAwait(false);
        }

        // Only after the kit took it: a removal that failed must still be found in the ledger.
        _ledger.Forget(ProviderName, kind, itemId);
    }

    /// <summary>
    /// Removes everything of one kind, or everything, and forgets the ledger's rows of it. What the app
    /// still holds of that kind is fed again by the feeder: the app's store is the truth.
    /// </summary>
    /// <exception cref="MemoryKitException">The kit is not ready, or failed; the message says why, for the user.</exception>
    /// <remarks>
    /// A full wipe also works on a kit whose store was built with another embedding model and whose facts
    /// could not be moved (<see cref="StoreNotMoved"/>): that is the choice the user is offered. The kit is
    /// then started again, finds a store that matches, and is fed everything.
    /// </remarks>
    public async Task WipeAsync(string? kind, CancellationToken cancellationToken)
    {
        string? kitKind = null;
        if (kind is not null && (kitKind = MemoryKitKinds.ToKit(kind)) is null)
        {
            return;
        }

        if (kitKind is null && _client is null && _stuck is { } stuck)
        {
            await CallAsync(stuck, "wipe", "{}", TurnTimeout, cancellationToken).ConfigureAwait(false);
            _ledger.ForgetAll(ProviderName, null);
            _needsFeeding = true;
            LogStoreRenewed(_logger);
            Reload();
            return;
        }

        var client = ReadyClient();
        await CallAsync(
            client,
            "wipe",
            writer =>
            {
                writer.WriteStartObject();
                if (kitKind is not null)
                {
                    writer.WriteString("kind", kitKind);
                }

                writer.WriteEndObject();
            },
            // A full wipe waits in the kit for every call under way, a chat turn's extraction too.
            kitKind is null ? TurnTimeout : WriteTimeout,
            cancellationToken).ConfigureAwait(false);
        _ledger.ForgetAll(ProviderName, kind);
    }

    /// <summary>Every copy the kit holds of the app's items of one kind, by the kit's ids. Empty for a kind the kit does not mirror.</summary>
    /// <exception cref="MemoryKitException">The kit is not ready, or failed.</exception>
    public async Task<IReadOnlyList<HeldCopy>> HeldAsync(string kind, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (kind == KnowledgeKinds.Fact || MemoryKitKinds.ToKit(kind) is not { } kitKind)
        {
            return [];
        }

        var items = await IdsAsync(ReadyClient(), kitKind, cancellationToken).ConfigureAwait(false);
        return [.. items.Select(item => new HeldCopy(item.Id, item.ItemId))];
    }

    /// <summary>Removes copies by the kit's ids, at most <see cref="MaxIdsPerCall"/> in one call.</summary>
    /// <exception cref="MemoryKitException">The kit is not ready, or failed.</exception>
    public async Task DropAsync(IReadOnlyList<string> providerIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(providerIds);
        if (providerIds.Count == 0)
        {
            return;
        }

        var client = ReadyClient();
        foreach (var chunk in providerIds.Chunk(MaxIdsPerCall))
        {
            await CallAsync(client, "delete", writer => WriteIds(writer, chunk), WriteTimeout, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deletes the facts the app's check never trusted that are older than <see cref="UncheckedFactAge"/>.
    /// Returns how many; a failure is logged and waits for the next sweep.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A fact that is not trusted either failed the check (and its deletion did not get through) or was
    /// never checked: the app stopped, or stopped waiting, while the kit extracted it. Neither may be kept.
    /// It would never be recalled unasked, but the agent's search returns it, and the kit's chat model is
    /// shown it as a stored fact when it extracts the next ones.
    /// </para>
    /// <para>
    /// While a turn sync of this service is under way the sweep does nothing: the sync may still be
    /// marking facts trusted that are older than <see cref="UncheckedFactAge"/>. The last sync to end
    /// wakes the sweep (<see cref="SweepFactsWhileReadyAsync"/>).
    /// </para>
    /// </remarks>
    internal async Task<int> SweepUncheckedFactsAsync(McpClient client, CancellationToken cancellationToken)
    {
        // Said first, looked at second: a sync that ends between the two lines still sees it and wakes the sweep.
        Interlocked.Exchange(ref _sweepPutOff, 1);
        if (Volatile.Read(ref _turnSyncs) > 0)
        {
            LogSweepPutOff(_logger);
            return 0;
        }

        Interlocked.Exchange(ref _sweepPutOff, 0);
        try
        {
            var cutoff = _time.GetUtcNow() - UncheckedFactAge;
            // A fact whose time cannot be read is old: the kit writes one for every fact it stores.
            var stale = (await IdsAsync(client, MemoryKitKinds.Fact, cancellationToken).ConfigureAwait(false))
                .Where(item => !item.Trusted && (item.CreatedAt is not { } created || created < cutoff))
                .Select(item => item.Id)
                .ToList();
            foreach (var chunk in stale.Chunk(MaxIdsPerCall))
            {
                await CallAsync(client, "delete", writer => WriteIds(writer, chunk), WriteTimeout, cancellationToken).ConfigureAwait(false);
            }

            if (stale.Count > 0)
            {
                LogUncheckedFactsSwept(_logger, stale.Count);
            }

            return stale.Count;
        }
        catch (MemoryKitException ex)
        {
            LogCallFailed(_logger, "the sweep of unchecked facts", ex.Code);
            return 0;
        }
    }

    /// <summary>The kit's <c>ids</c> of one kind: no text, only ids, trust and time.</summary>
    private async Task<List<KitItem>> IdsAsync(McpClient client, string kitKind, CancellationToken cancellationToken)
    {
        // Reads every row of the kind; slower than a search on a large store, so the wait of a write.
        var result = await CallAsync(
            client,
            "ids",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("kind", kitKind);
                writer.WriteEndObject();
            },
            WriteTimeout,
            cancellationToken).ConfigureAwait(false);

        var items = new List<KitItem>();
        if (result.TryGetProperty("items", out var given) && given.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in given.EnumerateArray())
            {
                if (Text(item, "id") is { } id)
                {
                    var created = Text(item, "created_at") is { } time
                        && DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                            ? parsed
                            : (DateTimeOffset?)null;
                    // Only an explicit true counts, as in a search result.
                    items.Add(new KitItem(id, Text(item, "item_id"), item.TryGetProperty("trusted", out var mark) && mark.ValueKind == JsonValueKind.True, created));
                }
            }
        }

        return items;
    }

    /// <summary>
    /// Sweeps unchecked facts now and then every <see cref="FactSweepInterval"/>, while this kit is ready,
    /// and once more as soon as the turn syncs a sweep was put off for have ended.
    /// </summary>
    private async Task SweepFactsWhileReadyAsync(McpClient client, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // Taken before the sweep: a wake while it runs is not lost.
                var again = Volatile.Read(ref _sweepAgain);
                await SweepUncheckedFactsAsync(client, cancellationToken).ConfigureAwait(false);
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    await Task.WhenAny(Task.Delay(FactSweepInterval, _time, wait.Token), again.Task).ConfigureAwait(false);
                    await wait.CancelAsync().ConfigureAwait(false);
                }

                if (again.Task.IsCompleted)
                {
                    Interlocked.CompareExchange(ref _sweepAgain, NewSignal(), again);
                }

                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException)
        {
            // This kit is no longer ready, or the app is closing.
        }
    }

    /// <summary>The text of a member; null when it is missing, not text, or blank.</summary>
    private static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text)
            ? text
            : null;

    private static long UnixMilliseconds(string? time) =>
        time is not null && DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUnixTimeMilliseconds()
            : 0;

    /// <summary>At most <see cref="MaxTextCharacters"/> characters, never half of a character that takes two.</summary>
    private static string Cut(string text)
    {
        if (text.Length <= MaxTextCharacters)
        {
            return text;
        }

        return text[..(char.IsHighSurrogate(text[MaxTextCharacters - 1]) ? MaxTextCharacters - 1 : MaxTextCharacters)];
    }

    private static void WriteIds(Utf8JsonWriter writer, IReadOnlyList<string> ids)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("ids");
        foreach (var id in ids)
        {
            writer.WriteStringValue(id);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteSearch(Utf8JsonWriter writer, string query, int limit, IReadOnlyList<string>? kinds, bool trustedOnly, double minSimilarity)
    {
        writer.WriteStartObject();
        writer.WriteString("query", Cut(query));
        writer.WriteNumber("limit", Math.Clamp(limit, 1, 50));
        if (kinds is not null)
        {
            writer.WriteStartArray("kinds");
            foreach (var kind in kinds)
            {
                writer.WriteStringValue(kind);
            }

            writer.WriteEndArray();
        }

        writer.WriteBoolean("trusted_only", trustedOnly);
        writer.WriteNumber("min_similarity", minSimilarity);
        writer.WriteEndObject();
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>The results of a search, best first, in the app's kinds. A result of a kind the app does not know is dropped.</summary>
    /// <remarks>
    /// <see cref="RecalledItem.Trusted"/> is true only when the kit says <c>true</c>: anything else, a
    /// missing member included, counts as not trusted.
    /// </remarks>
    private static List<RecalledItem> Results(JsonElement result)
    {
        var items = new List<RecalledItem>();
        if (!result.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            return items;
        }

        foreach (var hit in results.EnumerateArray())
        {
            if (MemoryKitKinds.FromKit(Text(hit, "kind")) is not { } kind
                || Text(hit, "text") is not { } text
                || (kind == KnowledgeKinds.Fact ? Text(hit, "id") : Text(hit, "item_id")) is not { } id)
            {
                continue;
            }

            items.Add(new RecalledItem(kind, id, text)
            {
                Score = hit.TryGetProperty("score", out var score) && score.TryGetDouble(out var value) ? value : 0,
                Trusted = hit.TryGetProperty("trusted", out var trusted) && trusted.ValueKind == JsonValueKind.True,
                Origin = Text(hit, "origin"),
            });
        }

        return items;
    }

    /// <summary>
    /// What recall may give the manager: facts as the kit marks them, and the app's own items as the app
    /// holds them and the built-in recall shows them, only when the app's rule trusts them.
    /// </summary>
    private static List<RecalledItem> Admitted(List<ResolvedHit> hits) =>
    [
        .. hits
            .Where(hit => hit.Own is null || hit.Trusted)
            .Select(hit => hit.Own is { } own ? BuiltInMemoryProvider.ToItem(own) with { Score = hit.Hit.Score } : hit.Hit),
    ];

    /// <summary>The kind of a failure, for the log: the code of the kit's answer, or the type of the exception.</summary>
    private static string Failure(Exception exception) => exception is MemoryKitException kit ? kit.Code : exception.GetType().Name;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The client of a kit that is ready.</summary>
    /// <exception cref="MemoryKitException">The kit is not ready; the message says why, for the user.</exception>
    private McpClient ReadyClient() =>
        _client is { } client && _state.Status == ProviderStatus.Ready
            ? client
            : throw new MemoryKitException(MemoryKitException.NotReady, _state.Text);

    /// <summary>Calls one tool of the kit and returns the object its text holds.</summary>
    /// <param name="client">The connection.</param>
    /// <param name="tool">The kit's tool.</param>
    /// <param name="write">Writes the arguments, one JSON object.</param>
    /// <param name="timeout">The longest wait.</param>
    /// <param name="cancellationToken">The caller's token. When it is cancelled, this throws <see cref="OperationCanceledException"/>.</param>
    /// <exception cref="MemoryKitException">The kit answered with an error, was late, or the connection failed.</exception>
    /// <remarks>
    /// The client waits longer for any request than any call does (<see cref="ClientRequestLimit"/>).
    /// Each call's own wait is made here with a token: the client takes one timeout for all its requests,
    /// and one connection carries every call.
    /// </remarks>
    private static Task<JsonElement> CallAsync(McpClient client, string tool, Action<Utf8JsonWriter> write, TimeSpan timeout, CancellationToken cancellationToken) =>
        CallAsync(client, tool, Json(write), timeout, cancellationToken);

    /// <param name="clock">The clock of the wait; real time when null.</param>
    private static async Task<JsonElement> CallAsync(
        McpClient client, string tool, string arguments, TimeSpan timeout, CancellationToken cancellationToken, TimeProvider? clock = null)
    {
        using var timer = new CancellationTokenSource(timeout, clock ?? TimeProvider.System);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        McpCallResult result;
        try
        {
            result = await client.CallToolAsync(tool, arguments, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MemoryKitException(MemoryKitException.Timeout, "The memory service did not answer in time.", ex);
        }
        catch (McpException ex)
        {
            throw new MemoryKitException(MemoryKitException.Connection, "The memory service could not be reached.", ex);
        }

        try
        {
            using var document = JsonDocument.Parse(result.Text);
            var root = document.RootElement;
            if (result.IsError)
            {
                throw MemoryKitException.FromCode(Text(root, "error"));
            }

            return root.ValueKind == JsonValueKind.Object
                ? root.Clone()
                : throw new MemoryKitException(MemoryKitException.Internal, "The memory service's answer could not be read.");
        }
        catch (JsonException ex)
        {
            throw new MemoryKitException(MemoryKitException.Internal, "The memory service's answer could not be read.", ex);
        }
    }

    /// <summary>Ends one pause; after the last one the supervisor starts the kit again.</summary>
    private void Release()
    {
        lock (_sync)
        {
            if (--_holds == 0)
            {
                _held = NewSignal();
            }
        }

        Reload();
    }

    /// <summary>True while a pause is asked for; then it also tells the pauses that the kit is down.</summary>
    /// <remarks>Called by the supervisor only between two kits, when no process of it runs.</remarks>
    private bool HoldIfAsked()
    {
        lock (_sync)
        {
            if (_holds == 0)
            {
                return false;
            }

            _held.TrySetResult();
            return true;
        }
    }

    /// <summary>
    /// Removes the facts the kit extracted from chats when <see cref="SettingKeys.MemoryProviderForgetFacts"/>
    /// asks for it, then clears the setting. A ready kit wipes its facts. A kit that is switched off or not
    /// ready has its whole store removed from the disk at once, under a pause, so that no process holds the
    /// files. When either fails the setting stays, and this runs again when the kit is next ready.
    /// </summary>
    /// <remarks>
    /// Waiting for a service that is off until it is next on would leave the deleted facts on the disk, and
    /// in every backup made meanwhile. The store removed with them also held the copies of the app's items:
    /// the ledger is forgotten, and a new store is fed everything when the service is next on.
    /// </remarks>
    private async Task ForgetFactsIfAskedAsync(CancellationToken cancellationToken)
    {
        if (!_settings.GetValue(SettingKeys.MemoryProviderForgetFacts) || Interlocked.Exchange(ref _forgetting, 1) == 1)
        {
            return;
        }

        try
        {
            if (_state.Status == ProviderStatus.Ready)
            {
                await WipeAsync(KnowledgeKinds.Fact, cancellationToken).ConfigureAwait(false);
            }
            else if (!await RemoveStoreAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            _settings.SetValue(SettingKeys.MemoryProviderForgetFacts, false);
            LogFactsForgotten(_logger);
        }
        catch (MemoryKitException ex)
        {
            LogCallFailed(_logger, "forgetting facts", ex.Code);
        }
        catch (TimeoutException)
        {
            LogCallFailed(_logger, "forgetting facts", MemoryKitException.Timeout);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopping; the setting stays for the next start.
        }
        finally
        {
            Volatile.Write(ref _forgetting, 0);
        }
    }

    /// <summary>Removes the kit's store folder while the kit is held down. False when it could not be removed.</summary>
    /// <exception cref="TimeoutException">The kit did not stop in time; nothing was removed.</exception>
    /// <remarks>
    /// The folders a rebuild uses beside the store go too: a kit ended in the middle of a rebuild leaves
    /// the old store in <c>store.old</c>, and would put it back at its next start, facts and all.
    /// </remarks>
    private async Task<bool> RemoveStoreAsync(CancellationToken cancellationToken)
    {
        if (_launcher.StoreDirectory is not { } store)
        {
            return false;
        }

        var pause = await PauseAsync(_forgetPauseLimit, cancellationToken).ConfigureAwait(false);
        await using (pause.ConfigureAwait(false))
        {
            try
            {
                var trimmed = Path.TrimEndingDirectorySeparator(store);
                // The old store first: when it cannot go, the store stays too and the request is tried again.
                foreach (var folder in new[] { trimmed + ".old", trimmed + ".rebuild", trimmed })
                {
                    if (Directory.Exists(folder))
                    {
                        Directory.Delete(folder, recursive: true);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogCallFailed(_logger, "removing the store", ex.GetType().Name);
                return false;
            }

            _ledger.ForgetAll(ProviderName, null);
            _needsFeeding = true;
            return true;
        }
    }

    private void OnSettingChanged(object? sender, SettingChangedEventArgs e)
    {
        if (e.Key == SettingKeys.MemoryProviderForgetFacts.Name)
        {
            CancellationToken token;
            lock (_sync)
            {
                if (_stopping is null)
                {
                    return;
                }

                token = _stopping.Token;
            }

            // Not on the thread that saved the setting: that is the Admin page's deletion.
            _ = Task.Run(() => ForgetFactsIfAskedAsync(token), CancellationToken.None);
            return;
        }

        if (_watched.Contains(e.Key))
        {
            // Each change moves the moment on: a model name typed key by key is one restart, not one a key.
            lock (_sync)
            {
                if (_stopping is null)
                {
                    return;
                }

                _settle ??= _time.CreateTimer(_ => Settled(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _settle.Change(SettleTime, Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>The watched settings were quiet for <see cref="SettleTime"/>.</summary>
    private void Settled()
    {
        // Only a change that gives another start restarts: saving the same address again does not.
        if (Read() != _running)
        {
            Reload();
        }
    }

    /// <summary>What the settings ask for now.</summary>
    private Wanted Read()
    {
        if (!string.Equals(_settings.GetValue(SettingKeys.MemoryProvider).Trim(), MemoryKitConfiguration.Mem0, StringComparison.OrdinalIgnoreCase))
        {
            return new Wanted(false, null, SwitchedOff);
        }

        var options = MemoryKitConfiguration.Read(_settings, out var reason);
        return new Wanted(true, options, reason);
    }

    private async Task SuperviseAsync(CancellationToken stopping)
    {
        var failures = 0;
        while (!stopping.IsCancellationRequested)
        {
            var restart = Volatile.Read(ref _restart);
            if (restart.Task.IsCompleted)
            {
                // Asked for before this pass read the settings, which it does now: answered already.
                Interlocked.CompareExchange(ref _restart, NewSignal(), restart);
                restart = Volatile.Read(ref _restart);
            }

            if (HoldIfAsked())
            {
                SetState(ProviderStatus.Stopped, MemoryAvailability.Usable, PausedForBackup, hasChat: false);
                await WaitAsync(restart.Task, Timeout.InfiniteTimeSpan, stopping).ConfigureAwait(false);
                if (restart.Task.IsCompleted)
                {
                    Interlocked.CompareExchange(ref _restart, NewSignal(), restart);
                }

                continue;
            }

            var wanted = Read();
            _running = wanted;
            try
            {
                if (!wanted.Enabled || wanted.Options is null)
                {
                    var reason = wanted.Reason ?? SwitchedOff;
                    SetState(wanted.Enabled ? ProviderStatus.Failed : ProviderStatus.Stopped, MemoryAvailability.Missing(reason), reason, hasChat: false);
                    // Asked for while the app was closing, or before this start: no kit will run to do it.
                    _ = Task.Run(() => ForgetFactsIfAskedAsync(stopping), CancellationToken.None);
                    // Nothing changes until the user changes a setting.
                    await WaitAsync(restart.Task, Timeout.InfiniteTimeSpan, stopping).ConfigureAwait(false);
                }
                else
                {
                    SetState(ProviderStatus.Starting, MemoryAvailability.Usable, StartingUp, hasChat: false);
                    var transport = await _launcher.LaunchAsync(wanted.Options, stopping).ConfigureAwait(false);
                    var client = new McpClient(transport, _logger, ClientRequestLimit);
                    try
                    {
                        var started = await StartKitAsync(client, restart.Task, stopping).ConfigureAwait(false);
                        if (started.Outcome == KitStart.Ready)
                        {
                            var readySince = _time.GetUtcNow();
                            try
                            {
                                await RunReadyAsync(client, wanted.Options.HasChat, restart.Task, stopping).ConfigureAwait(false);
                            }
                            finally
                            {
                                // Only a kit that stayed up a while counts as healthy again; one that dies at
                                // once keeps the growing wait.
                                if (_time.GetUtcNow() - readySince >= StableAfter)
                                {
                                    failures = 0;
                                }
                            }
                        }
                        else if (started.Outcome == KitStart.Stuck)
                        {
                            await WaitStuckAsync(client, restart.Task, stopping).ConfigureAwait(false);
                        }

                        // KitStart.Restart: a setting changed while the kit waited for its model server.
                    }
                    finally
                    {
                        _client = null;
                        _stuck = null;
                        await client.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                break;
            }
            catch (MemoryKitUnavailableException ex)
            {
                LogUnavailable(_logger, ex.Message);
                SetState(ProviderStatus.Failed, MemoryAvailability.Missing(ex.Message), ex.Message, hasChat: false);
                // Trying again would find the same: wait until the user changes something.
                await WaitAsync(restart.Task, Timeout.InfiniteTimeSpan, stopping).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Whatever broke the kit, the supervisor must live on and try again.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                var delay = _restartDelays[Math.Min(failures, _restartDelays.Length - 1)];
                failures++;
                LogFailed(_logger, Failure(ex), delay.TotalSeconds);
                var text = ex is MemoryKitException { Code: MemoryKitException.ModelServer } ? ModelServerDown : StoppedUnexpectedly;
                SetState(ProviderStatus.Failed, MemoryAvailability.Usable, text, hasChat: false);
                await WaitAsync(restart.Task, delay, stopping).ConfigureAwait(false);
            }

            if (restart.Task.IsCompleted)
            {
                // Replaced only here, so a request made during a restart is not lost.
                Interlocked.CompareExchange(ref _restart, NewSignal(), restart);
            }
        }

        _running = null;
        SetState(ProviderStatus.Stopped, MemoryAvailability.Missing(SwitchedOff), SwitchedOff, hasChat: false);
    }

    /// <summary>
    /// The time a kit is ready: it is told so, feeding and forgetting are started, and unchecked facts are
    /// swept until the kit closes or a restart is asked for.
    /// </summary>
    /// <exception cref="MemoryKitException">The kit closed by itself.</exception>
    private async Task RunReadyAsync(McpClient client, bool hasChat, Task restart, CancellationToken stopping)
    {
        _client = client;
        LogReady(_logger, hasChat);
        SetState(ProviderStatus.Ready, MemoryAvailability.Usable, hasChat ? ReadyWithChat : ReadyWithoutChat, hasChat);
        if (_needsFeeding)
        {
            FeedingNeeded?.Invoke(this, EventArgs.Empty);
        }

        // All memories were deleted while the kit was off or down: their facts go now.
        _ = Task.Run(() => ForgetFactsIfAskedAsync(stopping), CancellationToken.None);

        using var sweeps = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var sweeping = Task.Run(() => SweepFactsWhileReadyAsync(client, sweeps.Token), CancellationToken.None);
        try
        {
            var ended = await Task.WhenAny(client.Closed, restart, Task.Delay(Timeout.InfiniteTimeSpan, stopping)).ConfigureAwait(false);
            if (ended == client.Closed && !stopping.IsCancellationRequested)
            {
                throw new MemoryKitException(MemoryKitException.Connection, StoppedUnexpectedly);
            }
        }
        finally
        {
            await sweeps.CancelAsync().ConfigureAwait(false);
            await sweeping.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// The time a kit holds a store of another embedding model whose facts could not be moved: not ready,
    /// and the user is told the choice (<see cref="StoreNotMoved"/>). It ends when a setting changes, or
    /// when the user wiped the store (<see cref="WipeAsync"/>), and not by itself.
    /// </summary>
    /// <remarks>
    /// Whatever made the rebuild fail (a wait, the model server, the store), it is not tried again on its
    /// own: each try embeds every fact again, and a rebuild that takes longer than its limit, or fails on
    /// the same fact, would do so round after round. A kit that went away is another matter: the
    /// supervisor starts it again.
    /// </remarks>
    /// <exception cref="MemoryKitException">The kit closed by itself.</exception>
    private async Task WaitStuckAsync(McpClient client, Task restart, CancellationToken stopping)
    {
        _stuck = client;
        SetState(ProviderStatus.Failed, MemoryAvailability.Usable, StoreNotMoved, hasChat: false);
        var ended = await Task.WhenAny(client.Closed, restart, Task.Delay(Timeout.InfiniteTimeSpan, stopping)).ConfigureAwait(false);
        if (ended == client.Closed && !stopping.IsCancellationRequested)
        {
            throw new MemoryKitException(MemoryKitException.Connection, StoppedUnexpectedly);
        }
    }

    /// <summary>
    /// The handshake, the wait until the kit is ready, and a rebuild when its store was built with another
    /// embedding model. Nothing is asked of the kit before.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Removals that the kit could not take while it was down wait in the ledger, not here: the feeder
    /// carries them out when the kit is ready, also after the app was closed in between.
    /// </para>
    /// <para>
    /// The kit answers <c>status</c> with <c>store: null</c> while its store holds nothing, and with
    /// <c>matches: false</c> when it was built with another embedding model. Until that store is made new
    /// the kit refuses every search and every addition (<c>not_ready</c>). <c>rebuild</c> makes it new and
    /// keeps the facts, which only the kit knows; the app's items are fed again. A wipe would lose the
    /// facts, so it is never made here: when the rebuild fails, the kit stays not ready until the user
    /// chooses (<see cref="StoreNotMoved"/>).
    /// </para>
    /// <para>
    /// The ledger is forgotten before the rebuild, whatever comes of it: a copy the old store still holds
    /// is a stray from then on, and the feeder's sweep removes it once the store is usable again.
    /// </para>
    /// </remarks>
    private async Task<(KitStart Outcome, string Failure)> StartKitAsync(McpClient client, Task restart, CancellationToken stopping)
    {
        try
        {
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping))
            {
                limit.CancelAfter(StartTimeout);
                await client.InitializeAsync("trading-agent", _info.Version, limit.Token).ConfigureAwait(false);
            }

            if (await WaitReadyAsync(client, restart, stopping).ConfigureAwait(false) is not { } status)
            {
                return (KitStart.Restart, string.Empty);
            }

            var store = status.TryGetProperty("store", out var given) && given.ValueKind == JsonValueKind.Object ? given : (JsonElement?)null;
            if (store is { } built && built.TryGetProperty("matches", out var matches) && matches.ValueKind == JsonValueKind.False)
            {
                // The vectors on disk come from another model and would give wrong scores without a word.
                _ledger.ForgetAll(ProviderName, null);
                _needsFeeding = true;
                try
                {
                    // On the service's clock, so that a test can let the ten minutes pass.
                    var rebuilt = await CallAsync(client, "rebuild", "{}", RebuildTimeout, stopping, _time).ConfigureAwait(false);
                    LogStoreRebuilt(_logger, rebuilt.TryGetProperty("kept", out var kept) && kept.TryGetInt32(out var count) ? count : 0);
                }
                catch (MemoryKitException ex) when (ex.Code != MemoryKitException.Connection)
                {
                    LogRebuildFailed(_logger, ex.Code);
                    return (KitStart.Stuck, ex.Code);
                }
            }
            else if (store is null)
            {
                // A new store holds nothing of what the app knows.
                _ledger.ForgetAll(ProviderName, null);
                _needsFeeding = true;
            }

            return (KitStart.Ready, string.Empty);
        }
        catch (OperationCanceledException ex) when (!stopping.IsCancellationRequested)
        {
            throw new MemoryKitException(MemoryKitException.Timeout, StoppedUnexpectedly, ex);
        }
        catch (McpException ex)
        {
            throw new MemoryKitException(MemoryKitException.Connection, StoppedUnexpectedly, ex);
        }
    }

    /// <summary>
    /// Asks <c>status</c> until the kit says it is ready, with a pause that doubles up to 30 s. Null when a
    /// restart was asked for meanwhile.
    /// </summary>
    /// <remarks>
    /// A kit whose embedding server did not answer at its start stays up and answers <c>ready: false</c>
    /// (with <c>dimension</c>, <c>store</c> and <c>count</c> null, and <c>error: model_server</c>); it
    /// becomes ready by itself at a later call once the server answers. So it is asked again, not
    /// started again, and the user is told that the model server does not answer. Each question makes
    /// the kit try the server once more. A kit that names another error is started again.
    /// </remarks>
    /// <exception cref="MemoryKitException">The kit stopped, failed or did not answer.</exception>
    private async Task<JsonElement?> WaitReadyAsync(McpClient client, Task restart, CancellationToken stopping)
    {
        var pause = ReadyPoll;
        var waiting = false;
        while (true)
        {
            JsonElement? status = null;
            try
            {
                status = await CallAsync(client, "status", "{}", WriteTimeout, stopping).ConfigureAwait(false);
            }
            catch (MemoryKitException ex) when (ex.Code == MemoryKitException.NotReady)
            {
                // Still loading: asked again below.
            }

            if (status is { } answer)
            {
                if (answer.TryGetProperty("ready", out var ready) && ready.ValueKind == JsonValueKind.True)
                {
                    return answer;
                }

                // The store failed to open (its database, or a Node that does not fit the native module):
                // no model server fixes that, so the kit is started again, after a growing wait.
                if (Text(answer, "error") is { } code && code != MemoryKitException.ModelServer)
                {
                    throw MemoryKitException.FromCode(code);
                }

                if (!waiting)
                {
                    waiting = true;
                    LogWaitingForModelServer(_logger);
                }

                SetState(ProviderStatus.Failed, MemoryAvailability.Usable, ModelServerDown, hasChat: false);
            }

            var ended = await Task.WhenAny(client.Closed, restart, Task.Delay(pause, _time, stopping)).ConfigureAwait(false);
            stopping.ThrowIfCancellationRequested();
            if (ended == restart)
            {
                return null;
            }

            if (ended == client.Closed)
            {
                throw new MemoryKitException(MemoryKitException.Connection, StoppedUnexpectedly);
            }

            pause = pause * 2 < _longestReadyPoll ? pause * 2 : _longestReadyPoll;
        }
    }

    private async Task WaitAsync(Task signal, TimeSpan delay, CancellationToken stopping)
    {
        try
        {
            await Task.WhenAny(signal, Task.Delay(delay, _time, stopping)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopping; the loop sees it.
        }
    }

    private void SetState(ProviderStatus status, MemoryAvailability availability, string text, bool hasChat)
    {
        var next = new State(status, availability, text, hasChat);
        if (next == _state)
        {
            return;
        }

        _state = next;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The memory kit is ready (chat model: {HasChat}).")]
    private static partial void LogReady(ILogger logger, bool hasChat);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The memory kit is not available: {Reason}")]
    private static partial void LogUnavailable(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The memory kit failed ({Failure}); next attempt in {Seconds} s.")]
    private static partial void LogFailed(ILogger logger, string failure, double seconds);

    // No text of a memory, a question or a turn, and no exception object: its message may hold such text.
    [LoggerMessage(Level = LogLevel.Warning, Message = "A call to the memory kit failed during {Operation} ({Failure}).")]
    private static partial void LogCallFailed(ILogger logger, string operation, string failure);

    [LoggerMessage(Level = LogLevel.Information, Message = "The memory kit extracted facts from a turn of chat {SessionId}: {Trusted} trusted, {Removed} removed by the check.")]
    private static partial void LogTurnChecked(ILogger logger, string sessionId, int trusted, int removed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The memory kit is up and waits for its embedding server, which does not answer.")]
    private static partial void LogWaitingForModelServer(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The memory kit's store was emptied, as the user chose, and everything is fed to it again.")]
    private static partial void LogStoreRenewed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The memory kit's store was built with another embedding model. It was made new with {Kept} facts kept, and everything else is fed to it again.")]
    private static partial void LogStoreRebuilt(ILogger logger, int kept);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The memory kit's store was built with another embedding model and could not be made new ({Failure}). It is left as it is until the user chooses.")]
    private static partial void LogRebuildFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Information, Message = "The memory kit removed the facts it extracted from chats, as asked when all memories were deleted.")]
    private static partial void LogFactsForgotten(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "The memory kit was busy with other turns; a turn of chat {SessionId} was skipped.")]
    private static partial void LogTurnSkipped(ILogger logger, string sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The memory kit deleted {Count} facts the app's check never trusted.")]
    private static partial void LogUncheckedFactsSwept(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The sweep of unchecked facts waits until the facts of a chat turn are checked.")]
    private static partial void LogSweepPutOff(ILogger logger);

    /// <param name="Enabled">True when <c>memory.provider</c> is <c>mem0</c>.</param>
    /// <param name="Options">What the kit is started with; null when it cannot be.</param>
    /// <param name="Reason">Why it cannot be, for the user.</param>
    private sealed record Wanted(bool Enabled, MemoryKitLaunchOptions? Options, string? Reason);

    /// <param name="Status">Where the service is.</param>
    /// <param name="Availability">Whether it can be used at all.</param>
    /// <param name="Text">The sentence for the user.</param>
    /// <param name="HasChat">True when the running kit extracts facts from chats.</param>
    private sealed record State(ProviderStatus Status, MemoryAvailability Availability, string Text, bool HasChat);

    /// <param name="Id">The kit's id.</param>
    /// <param name="ItemId">The app item it is a copy of; null for a fact.</param>
    /// <param name="Trusted">The kit's mark.</param>
    /// <param name="CreatedAt">When the kit stored it; null when it does not say.</param>
    private sealed record KitItem(string Id, string? ItemId, bool Trusted, DateTimeOffset? CreatedAt);

    /// <summary>How a start of the kit ended.</summary>
    private enum KitStart
    {
        /// <summary>Ready to be asked.</summary>
        Ready,

        /// <summary>A restart was asked for while it waited for its model server.</summary>
        Restart,

        /// <summary>Its store is of another embedding model and could not be made new.</summary>
        Stuck,
    }

    /// <summary>One pause; disposing it more than once ends it once.</summary>
    private sealed class Hold(Mem0Service service) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                service.Release();
            }

            return ValueTask.CompletedTask;
        }
    }
}
