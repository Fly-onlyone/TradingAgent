namespace TradingAgent.Agent.Memory;

/// <summary>One copy an outside provider holds of an app item, without its text.</summary>
/// <param name="ProviderId">The provider's id of the copy.</param>
/// <param name="ItemId">The app item it says it is a copy of; null when it names none.</param>
public sealed record HeldCopy(string ProviderId, string? ItemId);

/// <summary>
/// Tells the feeder when an outside provider's store was made new and holds nothing of what the app
/// knows, hears from it when everything was fed again, and lets it find copies no ledger row knows.
/// </summary>
/// <remarks>
/// The one thing <see cref="ProviderFeeder"/> asks of a provider beyond <see cref="Core.Memory.IMemoryProvider"/>.
/// It is a separate interface so that the feeder does not depend on one provider's class.
/// </remarks>
public interface IProviderFeeding
{
    /// <summary>Raised when the store was made new. It may come from any thread.</summary>
    event EventHandler? FeedingNeeded;

    /// <summary>True from the moment the store was made new until <see cref="FeedingDone"/>.</summary>
    bool NeedsFeeding { get; }

    /// <summary>Called by the feeder once everything was fed again.</summary>
    void FeedingDone();

    /// <summary>Every copy the provider holds of the app's items of one kind (<see cref="Core.Memory.KnowledgeKinds"/>).</summary>
    Task<IReadOnlyList<HeldCopy>> HeldAsync(string kind, CancellationToken cancellationToken);

    /// <summary>Removes copies by the provider's own ids. An id the provider does not hold is not an error.</summary>
    Task DropAsync(IReadOnlyList<string> providerIds, CancellationToken cancellationToken);
}
