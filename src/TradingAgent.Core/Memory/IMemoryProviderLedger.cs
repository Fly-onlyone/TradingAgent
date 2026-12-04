namespace TradingAgent.Core.Memory;

/// <summary>
/// Which ids an outside memory provider gave the things the app fed it: one memory, strategy, lesson,
/// pattern or news article may be stored there under one id or several.
/// </summary>
/// <remarks>
/// An outside store names what it holds by its own ids. To replace or remove an item later, the app
/// must know them; without this a deleted memory would stay in the outside store and could still be
/// recalled. Safe to call from any thread.
/// </remarks>
public interface IMemoryProviderLedger
{
    /// <summary>Notes the provider's ids for one item, in place of any noted before.</summary>
    /// <param name="kind">One of <see cref="KnowledgeKinds"/>.</param>
    /// <param name="itemId">The item's id in the app.</param>
    /// <param name="providerIds">The ids the provider gave it.</param>
    void Record(string kind, string itemId, IReadOnlyList<string> providerIds);

    /// <summary>The provider's ids for one item; empty when none are noted.</summary>
    IReadOnlyList<string> Find(string kind, string itemId);

    /// <summary>Forgets one item's ids.</summary>
    void Forget(string kind, string itemId);

    /// <summary>Forgets the ids of every item of <paramref name="kind"/>, or of every item when it is null.</summary>
    void ForgetAll(string? kind);
}
