using TradingAgent.Core.Agent;

namespace TradingAgent.Core.Memory;

/// <summary>Whether a memory provider can be used on this computer.</summary>
/// <param name="Available">False when something the provider needs is missing or switched off.</param>
/// <param name="Reason">Why not, in one sentence for the user. Null when available.</param>
public sealed record MemoryAvailability(bool Available, string? Reason = null)
{
    public static MemoryAvailability Usable { get; } = new(true);

    public static MemoryAvailability Missing(string reason) => new(false, reason);
}

/// <summary>Where a memory provider is between start and stop.</summary>
public enum ProviderStatus
{
    /// <summary>Not started, or stopped again.</summary>
    Stopped,

    /// <summary><see cref="IMemoryProvider.InitializeAsync"/> is running.</summary>
    Starting,

    /// <summary>It can be asked.</summary>
    Ready,

    /// <summary>It could not start or broke down. <see cref="IMemoryProvider.Availability"/> says why.</summary>
    Failed,
}

/// <summary>
/// The names of the kinds of things a provider is fed and returns. They are the names the app's own
/// search stores, so that the same item is known as the same item by every provider.
/// </summary>
public static class KnowledgeKinds
{
    public const string Memory = "agent_memory";
    public const string Strategy = "strategy_knowledge";
    public const string TradeLesson = "trade_lesson";
    public const string Pattern = "trading_pattern";
    public const string News = "news_article";

    /// <summary>Something an outside provider worked out by itself (<see cref="ProviderFact"/>).</summary>
    public const string Fact = "provider_fact";
}

/// <summary>Which memories may be put in front of the model without the model asking.</summary>
/// <remarks>
/// A memory written by a scheduled task was saved with nobody watching, by a run that may have read
/// the web. One carried over from a model provider's own memory was never seen by this app's checks
/// when it was written. Both are found when the agent searches, and say where they came from; neither
/// is handed to the model unasked.
/// </remarks>
public static class MemoryTrust
{
    public static bool IsTrusted(MemoryOrigin origin) =>
        origin is MemoryOrigin.User or MemoryOrigin.AgentChat or MemoryOrigin.Trade or MemoryOrigin.Auto or MemoryOrigin.Consolidation;
}

/// <summary>
/// Which of the app's own items may be put in front of the model without the model asking: the one rule
/// for the built-in recall and for what is fed to an outside provider as trusted.
/// </summary>
/// <remarks>
/// True for text the user wrote, said in a chat, or that the app made from the user's own trades. A
/// memory follows <see cref="MemoryTrust"/>. A strategy is trusted when the user or a chat wrote it; one
/// from an import or a discovery was read from a page written by a stranger. News never is. A kind this
/// rule does not know is not trusted.
/// </remarks>
public static class KnowledgeTrust
{
    private static readonly HashSet<string> _trustedMemoryOrigins =
        [.. Enum.GetValues<MemoryOrigin>().Where(MemoryTrust.IsTrusted).Select(MemoryWire.Name)];

    /// <param name="kind">One of <see cref="KnowledgeKinds"/>.</param>
    /// <param name="origin">Who wrote the item, as stored; null for a kind that does not keep it.</param>
    public static bool IsTrusted(string kind, string? origin) => kind switch
    {
        KnowledgeKinds.Memory => origin is not null && _trustedMemoryOrigins.Contains(origin),
        // The names StrategyRepository stores.
        KnowledgeKinds.Strategy => origin is "user" or "agent_chat",
        KnowledgeKinds.TradeLesson or KnowledgeKinds.Pattern => true,
        _ => false,
    };
}

/// <summary>A request for what bears on the user's message, made before a turn.</summary>
/// <param name="Query">The user's message, as typed. It is not a search expression.</param>
/// <param name="Limit">The most items to return.</param>
public sealed record RecallRequest(string Query, int Limit)
{
    /// <summary>What the session is for. Recall is asked for chats and scheduled tasks only.</summary>
    public SessionPurpose Purpose { get; init; }

    /// <summary>How long the caller waits. An answer that comes later is thrown away.</summary>
    public TimeSpan Budget { get; init; } = Timeout.InfiniteTimeSpan;

    /// <summary>
    /// The size the prompt block of this run is built with (<see cref="IMemoryProvider.PromptBlock"/>).
    /// What stands in that block is known to the model already and is not recalled again.
    /// </summary>
    public int PromptCharacters { get; init; }
}

/// <summary>A question the agent asked of what is remembered.</summary>
/// <param name="Query">What to look for.</param>
/// <param name="Limit">The most items to return.</param>
public sealed record MemorySearchRequest(string Query, int Limit)
{
    /// <summary>Only these kinds (<see cref="KnowledgeKinds"/>); null for every kind the provider holds.</summary>
    public IReadOnlyList<string>? Kinds { get; init; }
}

/// <summary>One thing a provider found.</summary>
/// <param name="Kind">What it is: one of <see cref="KnowledgeKinds"/>.</param>
/// <param name="Id">Its id within the kind. The same item has the same kind and id with every provider.</param>
/// <param name="Text">What it says, as plain text.</param>
public sealed record RecalledItem(string Kind, string Id, string Text)
{
    /// <summary>A memory's category; null for a kind that has none.</summary>
    public string? Category { get; init; }

    /// <summary>How well it matches; higher is better. Only comparable within one answer of one provider.</summary>
    public double Score { get; init; }

    /// <summary>
    /// True when the text may be shown to the model unasked. False unless the provider says otherwise:
    /// a provider that forgets to decide must not get its text into a prompt.
    /// </summary>
    public bool Trusted { get; init; }

    /// <summary>Who wrote it, as stored; null when the kind does not keep it.</summary>
    public string? Origin { get; init; }
}

/// <summary>One turn that has ended: what the user said and what the agent answered.</summary>
/// <param name="SessionId">The session it belongs to.</param>
/// <param name="Purpose">What that session is for.</param>
/// <param name="UserText">The user's own words, without anything the app attached for the model.</param>
/// <param name="ReplyText">The reply as the chat shows it.</param>
public sealed record TurnRecord(string SessionId, SessionPurpose Purpose, string UserText, string ReplyText)
{
    /// <summary>False when the reply failed or was cancelled. Such a turn is not passed to providers.</summary>
    public bool Completed { get; init; } = true;

    /// <summary>
    /// True for a turn of a chat with the user. A scheduled task ran with nobody watching and may have
    /// read the web: what is learned from its turn is not trusted.
    /// </summary>
    public bool Trusted => Purpose == SessionPurpose.Chat;
}

/// <summary>A memory of the app's own store, as a provider is told about it.</summary>
public sealed record MemoryNote(string Id, string Category, string Text, MemoryOrigin Origin, bool Pinned = false);

/// <summary>Something an outside provider worked out by itself and keeps in its own store.</summary>
/// <param name="Id">The provider's id for it.</param>
/// <param name="Text">What it says.</param>
/// <param name="UpdatedAt">Unix milliseconds; zero when the provider does not know.</param>
/// <param name="Trusted">True once the app checked it against the user's own words; only such a fact is recalled unasked.</param>
public sealed record ProviderFact(string Id, string Text, long UpdatedAt = 0, bool Trusted = false);

/// <summary>One thing the app knows, given to a provider to index.</summary>
/// <param name="Kind">One of <see cref="KnowledgeKinds"/>.</param>
/// <param name="Id">Its id within the kind.</param>
/// <param name="Text">The text that stands for it.</param>
/// <param name="Trusted">False for text written by strangers: news, and strategies from an import or a discovery.</param>
public sealed record KnowledgeItem(string Kind, string Id, string Text, bool Trusted)
{
    /// <summary>Who wrote it, as the app stores it; null for a kind that does not keep it.</summary>
    public string? Origin { get; init; }
}
