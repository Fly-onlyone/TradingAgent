namespace TradingAgent.Core.Memory;

/// <summary>Who wrote a memory.</summary>
/// <remarks>
/// A memory is read back into later conversations, so where it came from decides how far it can be
/// trusted. Every writer names its origin; there is no default to fall back on.
/// </remarks>
public enum MemoryOrigin
{
    /// <summary>The user typed it on the Memory page.</summary>
    User,

    /// <summary>The agent saved it in a conversation with the user.</summary>
    AgentChat,

    /// <summary>Written from the outcome of a closed trade.</summary>
    Trade,

    /// <summary>Written by the app from what happened, with nobody asking.</summary>
    Auto,

    /// <summary>Carried over from the model provider's own memory.</summary>
    Provider,

    /// <summary>The agent saved it in a scheduled task run.</summary>
    Task,

    /// <summary>Made by merging other memories.</summary>
    Consolidation,
}

/// <summary>The names under which <see cref="MemoryOrigin"/> is stored.</summary>
public static class MemoryWire
{
    public static string Name(MemoryOrigin origin) => origin switch
    {
        MemoryOrigin.User => "user",
        MemoryOrigin.AgentChat => "agent_chat",
        MemoryOrigin.Trade => "trade",
        MemoryOrigin.Auto => "auto",
        MemoryOrigin.Provider => "provider",
        MemoryOrigin.Task => "task",
        MemoryOrigin.Consolidation => "consolidation",
        _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, null),
    };

    public static MemoryOrigin ParseOrigin(string name) => name switch
    {
        "user" => MemoryOrigin.User,
        "agent_chat" => MemoryOrigin.AgentChat,
        "trade" => MemoryOrigin.Trade,
        "auto" => MemoryOrigin.Auto,
        "provider" => MemoryOrigin.Provider,
        "task" => MemoryOrigin.Task,
        "consolidation" => MemoryOrigin.Consolidation,
        _ => throw new FormatException($"Unknown memory origin '{name}'."),
    };
}
