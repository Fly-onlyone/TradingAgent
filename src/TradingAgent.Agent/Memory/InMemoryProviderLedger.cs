using TradingAgent.Core.Memory;

namespace TradingAgent.Agent.Memory;

/// <summary>A ledger of provider ids that lives as long as the app runs.</summary>
/// <remarks>
/// A stand-in until the ids are kept in the database. After a restart it knows nothing, so an item
/// deleted then is not removed from the outside store. The feeder that comes with the database ledger
/// closes that gap; until then this is the price of the step.
/// </remarks>
public sealed class InMemoryProviderLedger : IMemoryProviderLedger
{
    private readonly Lock _sync = new();
    private readonly Dictionary<(string Kind, string ItemId), string[]> _ids = [];

    public void Record(string kind, string itemId, IReadOnlyList<string> providerIds)
    {
        ArgumentNullException.ThrowIfNull(providerIds);
        lock (_sync)
        {
            if (providerIds.Count == 0)
            {
                _ids.Remove((kind, itemId));
            }
            else
            {
                _ids[(kind, itemId)] = [.. providerIds];
            }
        }
    }

    public IReadOnlyList<string> Find(string kind, string itemId)
    {
        lock (_sync)
        {
            return _ids.TryGetValue((kind, itemId), out var ids) ? ids : [];
        }
    }

    public void Forget(string kind, string itemId)
    {
        lock (_sync)
        {
            _ids.Remove((kind, itemId));
        }
    }

    public void ForgetAll(string? kind)
    {
        lock (_sync)
        {
            if (kind is null)
            {
                _ids.Clear();
                return;
            }

            foreach (var key in _ids.Keys.Where(key => key.Kind == kind).ToList())
            {
                _ids.Remove(key);
            }
        }
    }
}
