namespace TradingAgent.Agent.Memory;

/// <summary>A memory provider that says how long it may take to learn from a turn.</summary>
/// <remarks>
/// <see cref="MemoryManager"/> cancels a turn's sync after its own limit. A provider whose work takes
/// longer by design (a local chat model that reads a long prompt) says its limit here, so that the
/// manager does not stop waiting while the provider is still working.
/// </remarks>
public interface ITurnSyncLimit
{
    /// <summary>The longest a turn's sync may take, all its calls together.</summary>
    TimeSpan TurnSyncLimit { get; }
}
