using TradingAgent.Core.Memory;

namespace TradingAgent.Agent.Memory.Mem0;

/// <summary>
/// The memory service as the Knowledge and Memory pages see it: a memory provider that also says, in a
/// sentence fit to show, where it is.
/// </summary>
/// <remarks>
/// The members the pages use (<see cref="IMemoryProvider.ListFactsAsync"/>, <see cref="IMemoryProvider.UpdateFactAsync"/>,
/// <see cref="IMemoryProvider.DeleteFactAsync"/>, <see cref="IMemoryProvider.WipeAsync"/>) throw
/// <see cref="MemoryKitException"/> with such a sentence when the service is not ready. A separate
/// interface so that the pages can be tested without a kit.
/// </remarks>
public interface IMemoryService : IMemoryProvider
{
    /// <summary>Why the service is not running, or that it is ready, in one sentence for the user.</summary>
    string StatusText { get; }
}
