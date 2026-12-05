using TradingAgent.Core.Memory;

namespace TradingAgent.Agent.Memory.Mem0;

/// <summary>A call to the memory kit failed. The message is a fixed sentence: it never holds memory text.</summary>
/// <remarks>
/// The kit's own message is not kept. The contract says it holds no memory text, but a library inside
/// the kit wrote parts of it, and a caller may log an exception's message.
/// </remarks>
public sealed class MemoryKitException : Exception
{
    /// <summary>The kit refused the input.</summary>
    public const string BadInput = "bad_input";

    /// <summary><c>add_turn</c> without a chat model.</summary>
    public const string NoChatModel = "no_chat_model";

    /// <summary>The kit or the app's side of it is not ready.</summary>
    public const string NotReady = "not_ready";

    /// <summary>The embedding or the chat server did not answer, or refused.</summary>
    public const string ModelServer = "model_server";

    /// <summary>Too many chat turns wait in the kit already; this one was skipped. Not a failure of the kit.</summary>
    public const string Busy = "busy";

    /// <summary>The kit's database failed.</summary>
    public const string Store = "store";

    /// <summary>Something else went wrong inside the kit.</summary>
    public const string Internal = "internal";

    /// <summary>The kit did not answer in the time given.</summary>
    public const string Timeout = "timeout";

    /// <summary>The connection to the kit failed or closed.</summary>
    public const string Connection = "connection";

    public MemoryKitException()
        : this(Internal, "The memory service failed.")
    {
    }

    public MemoryKitException(string message)
        : this(Internal, message)
    {
    }

    public MemoryKitException(string message, Exception innerException)
        : this(Internal, message, innerException)
    {
    }

    public MemoryKitException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    /// <summary>One of the codes above, or a code a newer kit sends.</summary>
    public string Code { get; } = Internal;

    /// <summary>The exception for an error code the kit answered with.</summary>
    internal static MemoryKitException FromCode(string? code) => code switch
    {
        BadInput => new(BadInput, "The memory service refused the input."),
        NoChatModel => new(NoChatModel, "The memory service has no chat model to extract facts with."),
        NotReady => new(NotReady, "The memory service is not ready."),
        ModelServer => new(ModelServer, Mem0Service.ModelServerDown),
        Store => new(Store, "The memory service's store failed."),
        Busy => new(Busy, "The memory service is busy with other chat turns."),
        // Only known codes are kept: the code is logged, and it came from another program.
        _ => new(Internal, "The memory service failed."),
    };
}

/// <summary>The names the memory kit gives the kinds of things it keeps.</summary>
/// <remarks>The app's names (<see cref="KnowledgeKinds"/>) are those of its own search; the kit's are short.</remarks>
public static class MemoryKitKinds
{
    public const string Memory = "memory";
    public const string Strategy = "strategy";
    public const string Lesson = "lesson";
    public const string Pattern = "pattern";
    public const string News = "news";
    public const string Fact = "fact";

    /// <summary>The kit's name for an app kind; null for a kind the kit does not keep.</summary>
    public static string? ToKit(string kind) => kind switch
    {
        KnowledgeKinds.Memory => Memory,
        KnowledgeKinds.Strategy => Strategy,
        KnowledgeKinds.TradeLesson => Lesson,
        KnowledgeKinds.Pattern => Pattern,
        KnowledgeKinds.News => News,
        KnowledgeKinds.Fact => Fact,
        _ => null,
    };

    /// <summary>The app's name for a kit kind; null for one the app does not know, whose results are dropped.</summary>
    public static string? FromKit(string? kind) => kind switch
    {
        Memory => KnowledgeKinds.Memory,
        Strategy => KnowledgeKinds.Strategy,
        Lesson => KnowledgeKinds.TradeLesson,
        Pattern => KnowledgeKinds.Pattern,
        News => KnowledgeKinds.News,
        Fact => KnowledgeKinds.Fact,
        _ => null,
    };
}
