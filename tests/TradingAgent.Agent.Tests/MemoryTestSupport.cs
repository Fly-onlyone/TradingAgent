using Microsoft.Extensions.Logging;
using TradingAgent.Agent.Memory;
using TradingAgent.Core.Memory;

namespace TradingAgent.Agent.Tests;

/// <summary>One line a logger was given: the text as written, the template, the values put into it, and the exception.</summary>
internal sealed record LoggedLine(LogLevel Level, string Message, string Template, IReadOnlyList<object?> Values, Exception? Exception);

/// <summary>A logger that keeps what it is given, so that a test can read what would reach the log.</summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly List<LoggedLine> _lines = [];

    public IReadOnlyList<LoggedLine> Lines
    {
        get
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        var template = string.Empty;
        var values = new List<object?>();
        if (state is IReadOnlyList<KeyValuePair<string, object?>> pairs)
        {
            foreach (var (name, value) in pairs)
            {
                if (name == "{OriginalFormat}")
                {
                    template = value as string ?? string.Empty;
                }
                else
                {
                    values.Add(value);
                }
            }
        }

        lock (_lines)
        {
            _lines.Add(new LoggedLine(logLevel, formatter(state, exception), template, values, exception));
        }
    }
}

/// <summary>A memory provider whose answers a test sets. It counts what it was asked.</summary>
internal sealed class FakeMemoryProvider(string name = "fake") : IMemoryProvider, ITurnSyncLimit
{
    /// <summary>The limit it says for a turn's sync; zero says none, and the manager's own applies.</summary>
    public TimeSpan TurnSyncLimit { get; set; }

#pragma warning disable CS0067 // Part of the interface; nothing here raises it.
    public event EventHandler? StatusChanged;
#pragma warning restore CS0067

    /// <summary>When set, reading <see cref="Name"/> throws it: a faulty provider.</summary>
    public Exception? NameFailure { get; set; }

    public string Name => NameFailure is null ? name : throw NameFailure;

    public MemoryAvailability Availability { get; set; } = MemoryAvailability.Usable;

    public ProviderStatus Status { get; set; } = ProviderStatus.Ready;

    /// <summary>What a recall answers. The default finds nothing.</summary>
    public Func<RecallRequest, CancellationToken, Task<IReadOnlyList<RecalledItem>>> Recall { get; set; } =
        (_, _) => Task.FromResult<IReadOnlyList<RecalledItem>>([]);

    /// <summary>What happens when a turn is passed on. The default does nothing.</summary>
    public Func<TurnRecord, CancellationToken, Task> Sync { get; set; } = (_, _) => Task.CompletedTask;

    public string Block { get; set; } = string.Empty;

    public List<RecallRequest> Recalls { get; } = [];

    public List<TurnRecord> Turns { get; } = [];

    public static RecalledItem Item(string id, string text, string kind = KnowledgeKinds.Memory, string? category = "general", bool trusted = true) =>
        new(kind, id, text) { Category = category, Trusted = trusted };

    public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public string PromptBlock(int maxCharacters) => Block;

    public Task<IReadOnlyList<RecalledItem>> RecallAsync(RecallRequest request, CancellationToken cancellationToken)
    {
        lock (Recalls)
        {
            Recalls.Add(request);
        }

        return Recall(request, cancellationToken);
    }

    /// <summary>What a search answers. The default finds nothing.</summary>
    public Func<MemorySearchRequest, CancellationToken, Task<IReadOnlyList<RecalledItem>>> Search { get; set; } =
        (_, _) => Task.FromResult<IReadOnlyList<RecalledItem>>([]);

    public List<MemorySearchRequest> Searches { get; } = [];

    public Task<IReadOnlyList<RecalledItem>> SearchAsync(MemorySearchRequest request, CancellationToken cancellationToken)
    {
        lock (Searches)
        {
            Searches.Add(request);
        }

        return Search(request, cancellationToken);
    }

    public Task SyncTurnAsync(TurnRecord turn, CancellationToken cancellationToken)
    {
        lock (Turns)
        {
            Turns.Add(turn);
        }

        return Sync(turn, cancellationToken);
    }

    public Task EndSessionAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task MemoryWrittenAsync(MemoryNote memory, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task MemoryDeletedAsync(string memoryId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<IReadOnlyList<ProviderFact>> ListFactsAsync(int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ProviderFact>>([]);

    public Task<bool> UpdateFactAsync(string id, string text, CancellationToken cancellationToken) => Task.FromResult(false);

    public Task<bool> DeleteFactAsync(string id, CancellationToken cancellationToken) => Task.FromResult(false);

    public Task FeedAsync(KnowledgeItem item, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task RemoveAsync(string kind, string itemId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task WipeAsync(string? kind, CancellationToken cancellationToken) => Task.CompletedTask;
}
