using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TradingAgent.Agent.Mcp;
using TradingAgent.Core;
using TradingAgent.Core.Agent;
using TradingAgent.Core.Hosting;
using TradingAgent.Core.Memory;
using TradingAgent.Core.Settings;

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
/// trusted. Recall asks for trusted items only, and the manager drops any item not marked so.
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
public sealed partial class Mem0Service : IBackgroundService, IMemoryProvider, IChatFactExtraction
{
    public const string ProviderName = "mem0";

    public const string SwitchedOff = "The memory service is switched off.";

    public const string NoLocalEmbedder =
        "The memory service needs an embedding model on this computer. In Settings, choose Ollama, LM Studio, Llama or a custom address on this computer for search by meaning.";

    public const string NoEmbeddingModel = "The memory service needs the address and the model of an embedding server, and the settings for search by meaning do not name both.";

    public const string NotLocal =
        "The memory service talks only to model servers on this computer, and an address in its settings is not on this computer.";

    public const string KitMissing = "The memory kit is not part of this installation.";

    public const string ModelServerDown = "The model server does not answer. The memory service tries again in a moment.";

    public const string StartingUp = "The memory service is starting.";

    public const string ReadyWithChat = "The memory service is ready.";

    public const string ReadyWithoutChat = "The memory service is ready without a chat model: facts are not extracted from chats.";

    public const string StoppedUnexpectedly = "The memory service stopped unexpectedly. It is started again in a moment.";

    /// <summary>The longest text the kit takes in one argument.</summary>
    public const int MaxTextCharacters = 8000;

    /// <summary>The longest wait for <c>add_turn</c>: a local chat model reads a long extraction prompt.</summary>
    public static readonly TimeSpan TurnTimeout = TimeSpan.FromMinutes(5);

    /// <summary>How long a start may take, the embedding probe of the kit included.</summary>
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan[] _restartDelays =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60)];

    private static readonly TimeSpan _readyPoll = TimeSpan.FromSeconds(2);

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
    private readonly AppInfo _info;
    private readonly TimeProvider _time;
    private readonly ILogger<Mem0Service> _logger;
    private readonly Lock _sync = new();

    /// <summary>Removals asked for while the kit was not running. Done at the next start, before it is ready.</summary>
    private readonly ConcurrentQueue<(string Tool, string Arguments)> _pendingRemovals = new();

    private CancellationTokenSource? _stopping;
    private Task _supervisor = Task.CompletedTask;
    private TaskCompletionSource _restart = NewSignal();
    private volatile McpClient? _client;
    private volatile State _state = new(ProviderStatus.Stopped, MemoryAvailability.Missing(SwitchedOff), SwitchedOff, false);
    private volatile Wanted? _running;
    private volatile bool _needsFeeding;

    /// <param name="launcher">Starts the kit.</param>
    /// <param name="settings">Tells whether the kit is wanted and how it is started, and when that changes.</param>
    /// <param name="ledger">The kit's ids of what the app fed it.</param>
    /// <param name="info">The app's version, told to the kit.</param>
    /// <param name="time">Clock for the waits between restarts.</param>
    /// <param name="logger">Receives states, counts and failure kinds. Never text.</param>
    public Mem0Service(
        IMemoryKitLauncher launcher,
        ISettingsStore settings,
        IMemoryProviderLedger ledger,
        AppInfo info,
        TimeProvider time,
        ILogger<Mem0Service> logger)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _launcher = launcher;
        _settings = settings;
        _ledger = ledger;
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

    /// <summary>The longest wait for a call other than <c>add_turn</c>. Tests set a shorter one.</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(10);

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
        await stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _supervisor.WaitAsync(deadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The app will not wait longer; the job object ends the process when the app exits.
        }

        stopping.Dispose();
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
    /// A fed item comes back under its own kind and id, so the manager drops it when the built-in
    /// provider found it too. A fact comes back as <see cref="KnowledgeKinds.Fact"/> under the kit's id.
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
            var result = await CallAsync(client, "search", writer => WriteSearch(writer, request.Query, request.Limit, kinds: null, trustedOnly: true), wait, cancellationToken)
                .ConfigureAwait(false);
            return Results(result);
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
            var result = await CallAsync(client, "search", writer => WriteSearch(writer, request.Query, request.Limit, kinds, trustedOnly: false), CallTimeout, cancellationToken)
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
    /// <c>add_turn</c>. When the app stops between them, a fact stays as it was stored: not trusted, so
    /// never recalled unasked, and shown to the user, who can delete it. That is the safe side.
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

        var user = Cut(turn.UserText);
        var reply = Cut(turn.ReplyText);
        var result = await CallAsync(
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
            await CallAsync(client, "delete", writer => WriteIds(writer, bad), CallTimeout, cancellationToken).ConfigureAwait(false);
        }

        if (good.Count > 0)
        {
            await CallAsync(client, "trust", writer => WriteIds(writer, good), CallTimeout, cancellationToken).ConfigureAwait(false);
        }

        LogTurnChecked(_logger, turn.SessionId, good.Count, bad.Count);
    }

    /// <summary>Does nothing: the kit keeps nothing per session that must be let go.</summary>
    public Task EndSessionAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Stores a copy of a memory under its id, in place of the copy stored before.</summary>
    /// <remarks>
    /// Its trust follows its origin (<see cref="MemoryTrust"/>). While the kit is not running nothing is
    /// stored: the feeder gives the kit what it missed.
    /// </remarks>
    public Task MemoryWrittenAsync(MemoryNote memory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(memory);
        return ReplaceAsync(KnowledgeKinds.Memory, memory.Id, memory.Text, MemoryWire.Name(memory.Origin), MemoryTrust.IsTrusted(memory.Origin), cancellationToken);
    }

    /// <summary>Removes the copy of a memory. While the kit is not running, the removal waits for its next start.</summary>
    public Task MemoryDeletedAsync(string memoryId, CancellationToken cancellationToken) =>
        RemoveAsync(KnowledgeKinds.Memory, memoryId, cancellationToken);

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
                    facts.Add(new ProviderFact(id, text, UnixMilliseconds(Text(item, "updated_at") ?? Text(item, "created_at"))));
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
            CallTimeout,
            cancellationToken).ConfigureAwait(false);
        return result.TryGetProperty("updated", out var updated) && updated.ValueKind == JsonValueKind.True;
    }

    /// <summary>Removes one fact for good.</summary>
    /// <exception cref="MemoryKitException">The kit is not ready, or failed.</exception>
    public async Task<bool> DeleteFactAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var client = ReadyClient();
        var result = await CallAsync(client, "delete", writer => WriteIds(writer, [id]), CallTimeout, cancellationToken).ConfigureAwait(false);
        return result.TryGetProperty("deleted", out var deleted) && deleted.TryGetInt32(out var count) && count > 0;
    }

    /// <summary>Stores one thing the app knows, in place of what was stored for it before.</summary>
    /// <remarks>An item that is not trusted stays so in the kit for good, and recall never returns it.</remarks>
    public Task FeedAsync(KnowledgeItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.Kind == KnowledgeKinds.Fact
            ? Task.CompletedTask
            : ReplaceAsync(item.Kind, item.Id, item.Text, "app", item.Trusted, cancellationToken);
    }

    /// <summary>
    /// Removes what was stored for one item. While the kit is not running, or when the call fails, the
    /// removal waits for its next start: the kit is not ready again before it is done.
    /// </summary>
    public async Task RemoveAsync(string kind, string itemId, CancellationToken cancellationToken)
    {
        var ids = _ledger.Find(kind, itemId);
        if (ids.Count == 0)
        {
            return;
        }

        _ledger.Forget(kind, itemId);
        await RemoveOrQueueAsync("delete", Json(writer => WriteIds(writer, ids)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes everything of one kind, or everything. While the kit is not running, or when the call
    /// fails, the removal waits for its next start.
    /// </summary>
    public async Task WipeAsync(string? kind, CancellationToken cancellationToken)
    {
        string? kitKind = null;
        if (kind is not null && (kitKind = MemoryKitKinds.ToKit(kind)) is null)
        {
            return;
        }

        _ledger.ForgetAll(kind);
        await RemoveOrQueueAsync(
            "wipe",
            Json(writer =>
            {
                writer.WriteStartObject();
                if (kitKind is not null)
                {
                    writer.WriteString("kind", kitKind);
                }

                writer.WriteEndObject();
            }),
            cancellationToken).ConfigureAwait(false);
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

    private static void WriteSearch(Utf8JsonWriter writer, string query, int limit, IReadOnlyList<string>? kinds, bool trustedOnly)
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
    /// The client waits five minutes for any request (<see cref="TurnTimeout"/>), the wait of the slowest
    /// tool. Shorter waits are made here with a token: the client takes one timeout for all its requests,
    /// and one connection carries every call.
    /// </remarks>
    private static Task<JsonElement> CallAsync(McpClient client, string tool, Action<Utf8JsonWriter> write, TimeSpan timeout, CancellationToken cancellationToken) =>
        CallAsync(client, tool, Json(write), timeout, cancellationToken);

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, string arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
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

    /// <summary>Stores a text under an item, after removing what was stored for it before.</summary>
    /// <remarks>
    /// The old copy goes first: the app's store is the truth, and a second, stale copy that could still be
    /// recalled is worse than none for a moment.
    /// </remarks>
    private async Task ReplaceAsync(string kind, string itemId, string text, string origin, bool trusted, CancellationToken cancellationToken)
    {
        if (MemoryKitKinds.ToKit(kind) is not { } kitKind || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        await RemoveAsync(kind, itemId, cancellationToken).ConfigureAwait(false);
        if (_client is not { } client || _state.Status != ProviderStatus.Ready)
        {
            return;
        }

        var result = await CallAsync(
            client,
            "add_item",
            writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("kind", kitKind);
                writer.WriteString("item_id", itemId);
                writer.WriteString("origin", origin);
                writer.WriteBoolean("trusted", trusted);
                writer.WriteString("text", Cut(text));
                writer.WriteEndObject();
            },
            CallTimeout,
            cancellationToken).ConfigureAwait(false);

        var ids = new List<string>();
        if (result.TryGetProperty("ids", out var given) && given.ValueKind == JsonValueKind.Array)
        {
            ids.AddRange(given.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString()!).Where(id => id.Length > 0));
        }

        _ledger.Record(kind, itemId, ids);
    }

    /// <summary>Sends a removal now, or keeps it for the next start when the kit is not running or the call fails.</summary>
    private async Task RemoveOrQueueAsync(string tool, string arguments, CancellationToken cancellationToken)
    {
        if (_client is { } client && _state.Status == ProviderStatus.Ready)
        {
            try
            {
                await CallAsync(client, tool, arguments, CallTimeout, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (MemoryKitException ex)
            {
                LogCallFailed(_logger, tool, ex.Code);
            }
        }

        _pendingRemovals.Enqueue((tool, arguments));
    }

    private void OnSettingChanged(object? sender, SettingChangedEventArgs e)
    {
        // Only a change that gives another start restarts: saving the same address again does not.
        if (_watched.Contains(e.Key) && Read() != _running)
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
            var wanted = Read();
            _running = wanted;
            try
            {
                if (!wanted.Enabled || wanted.Options is null)
                {
                    var reason = wanted.Reason ?? SwitchedOff;
                    SetState(wanted.Enabled ? ProviderStatus.Failed : ProviderStatus.Stopped, MemoryAvailability.Missing(reason), reason, hasChat: false);
                    // Nothing changes until the user changes a setting.
                    await WaitAsync(restart.Task, Timeout.InfiniteTimeSpan, stopping).ConfigureAwait(false);
                }
                else
                {
                    SetState(ProviderStatus.Starting, MemoryAvailability.Usable, StartingUp, hasChat: false);
                    var transport = await _launcher.LaunchAsync(wanted.Options, stopping).ConfigureAwait(false);
                    var client = new McpClient(transport, _logger, TurnTimeout);
                    try
                    {
                        await StartKitAsync(client, stopping).ConfigureAwait(false);
                        _client = client;
                        failures = 0;
                        var hasChat = wanted.Options.HasChat;
                        LogReady(_logger, hasChat);
                        SetState(ProviderStatus.Ready, MemoryAvailability.Usable, hasChat ? ReadyWithChat : ReadyWithoutChat, hasChat);
                        if (_needsFeeding)
                        {
                            FeedingNeeded?.Invoke(this, EventArgs.Empty);
                        }

                        var ended = await Task.WhenAny(client.Closed, restart.Task, Task.Delay(Timeout.InfiniteTimeSpan, stopping)).ConfigureAwait(false);
                        if (ended == client.Closed && !stopping.IsCancellationRequested)
                        {
                            throw new MemoryKitException(MemoryKitException.Connection, StoppedUnexpectedly);
                        }
                    }
                    finally
                    {
                        _client = null;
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
    /// The handshake, the wait until the kit is ready, a wipe when its store was built with another
    /// embedding model, and the removals that waited for this start. Nothing is asked of the kit before.
    /// </summary>
    private async Task StartKitAsync(McpClient client, CancellationToken stopping)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        limit.CancelAfter(StartTimeout);
        var token = limit.Token;
        try
        {
            await client.InitializeAsync("trading-agent", _info.Version, token).ConfigureAwait(false);
            var status = await WaitReadyAsync(client, token, stopping).ConfigureAwait(false);
            var store = status.TryGetProperty("store", out var given) && given.ValueKind == JsonValueKind.Object ? given : (JsonElement?)null;
            if (store is { } built && built.TryGetProperty("matches", out var matches) && matches.ValueKind == JsonValueKind.False)
            {
                // The vectors on disk come from another model and would give wrong scores without a word.
                await CallAsync(client, "wipe", "{}", CallTimeout, token).ConfigureAwait(false);
                _ledger.ForgetAll(null);
                _pendingRemovals.Clear();
                _needsFeeding = true;
                LogStoreRenewed(_logger);
            }
            else if (store is null)
            {
                // A new store holds nothing of what the app knows.
                _ledger.ForgetAll(null);
                _needsFeeding = true;
            }

            var applied = 0;
            while (_pendingRemovals.TryPeek(out var removal))
            {
                await CallAsync(client, removal.Tool, removal.Arguments, CallTimeout, token).ConfigureAwait(false);
                _pendingRemovals.TryDequeue(out _);
                applied++;
            }

            if (applied > 0)
            {
                LogPendingApplied(_logger, applied);
            }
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
    /// Asks <c>status</c> until the kit says it is ready. A kit that never does within the start time
    /// is waiting for a model server that does not answer.
    /// </summary>
    private async Task<JsonElement> WaitReadyAsync(McpClient client, CancellationToken token, CancellationToken stopping)
    {
        try
        {
            while (true)
            {
                try
                {
                    var status = await CallAsync(client, "status", "{}", StartTimeout, token).ConfigureAwait(false);
                    if (status.TryGetProperty("ready", out var ready) && ready.ValueKind == JsonValueKind.True)
                    {
                        return status;
                    }
                }
                catch (MemoryKitException ex) when (ex.Code == MemoryKitException.NotReady)
                {
                    // Still starting: asked again below.
                }

                await Task.Delay(_readyPoll, _time, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (!stopping.IsCancellationRequested)
        {
            throw new MemoryKitException(MemoryKitException.ModelServer, ModelServerDown, ex);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The memory kit's store was built with another embedding model. It was emptied, and everything is fed to it again.")]
    private static partial void LogStoreRenewed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "The memory kit carried out {Count} removals that waited for it to start.")]
    private static partial void LogPendingApplied(ILogger logger, int count);

    /// <param name="Enabled">True when <c>memory.provider</c> is <c>mem0</c>.</param>
    /// <param name="Options">What the kit is started with; null when it cannot be.</param>
    /// <param name="Reason">Why it cannot be, for the user.</param>
    private sealed record Wanted(bool Enabled, MemoryKitLaunchOptions? Options, string? Reason);

    /// <param name="Status">Where the service is.</param>
    /// <param name="Availability">Whether it can be used at all.</param>
    /// <param name="Text">The sentence for the user.</param>
    /// <param name="HasChat">True when the running kit extracts facts from chats.</param>
    private sealed record State(ProviderStatus Status, MemoryAvailability Availability, string Text, bool HasChat);
}
