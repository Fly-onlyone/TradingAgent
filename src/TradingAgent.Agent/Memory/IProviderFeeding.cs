namespace TradingAgent.Agent.Memory;

/// <summary>
/// Tells the feeder when an outside provider's store was made new and holds nothing of what the app
/// knows, and hears from it when everything was fed again.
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
}
