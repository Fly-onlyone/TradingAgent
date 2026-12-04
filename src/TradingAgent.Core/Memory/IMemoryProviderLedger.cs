namespace TradingAgent.Core.Memory;

/// <summary>
/// What the app's own items look like inside an outside memory provider: the ids the provider gave each
/// memory, strategy, lesson, pattern or news article it was fed, and a hash of what was sent.
/// </summary>
/// <remarks>
/// <para>
/// An outside store names what it holds by its own ids. To replace or remove an item later, the app
/// must know them; without this a deleted memory would stay in the outside store and could still be
/// recalled. It is kept in the database, so that a removal the provider could not take while it was
/// down still happens after the app was closed and opened again.
/// </para>
/// <para>
/// Two writers share a row: the provider notes the ids it gave (<see cref="Record"/>), and the feeder
/// then confirms which text they stand for (<see cref="MarkSynced"/>). Between the two the hash is empty,
/// which reads as "changed": should the app stop there, the item is removed and sent again. Safe to call
/// from any thread.
/// </para>
/// </remarks>
public interface IMemoryProviderLedger
{
    /// <summary>
    /// Notes the provider's ids for one item, in place of any noted before, and marks the row as not
    /// confirmed (an empty hash). No ids is noted too: the item was sent and the provider kept nothing.
    /// </summary>
    /// <param name="provider">The provider's <see cref="IMemoryProvider.Name"/>.</param>
    /// <param name="kind">One of <see cref="KnowledgeKinds"/>.</param>
    /// <param name="itemId">The item's id in the app.</param>
    /// <param name="providerIds">The ids the provider gave it.</param>
    void Record(string provider, string kind, string itemId, IReadOnlyList<string> providerIds);

    /// <summary>
    /// Confirms that the ids of a row stand for the text whose hash is <paramref name="hash"/>. Nothing
    /// happens when there is no row: it was forgotten in the meantime, and the item must be sent again.
    /// </summary>
    void MarkSynced(string provider, string kind, string itemId, string hash);

    /// <summary>The provider's ids for one item; empty when none are noted.</summary>
    IReadOnlyList<string> Find(string provider, string kind, string itemId);

    /// <summary>Every row of one kind, in no particular order.</summary>
    IReadOnlyList<LedgerEntry> List(string provider, string kind);

    /// <summary>Forgets one item's row.</summary>
    void Forget(string provider, string kind, string itemId);

    /// <summary>Forgets the rows of every item of <paramref name="kind"/>, or of every item when it is null.</summary>
    void ForgetAll(string provider, string? kind);
}

/// <summary>One row of <see cref="IMemoryProviderLedger"/>.</summary>
/// <param name="ItemId">The item's id in the app.</param>
/// <param name="Hash">The hash of what was sent; empty when it was not confirmed.</param>
/// <param name="ProviderIds">The ids the provider gave it.</param>
public sealed record LedgerEntry(string ItemId, string Hash, IReadOnlyList<string> ProviderIds);
