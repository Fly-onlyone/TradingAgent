using TradingAgent.Core.Memory;
using TradingAgent.Data.Knowledge;

namespace TradingAgent.Agent.Memory;

/// <summary>One hit of an outside provider, with the app's own item when the hit is one of the app's kinds.</summary>
/// <param name="Hit">What the provider returned.</param>
/// <param name="Own">The item as the app holds it now; null for a fact, which only the provider knows.</param>
public sealed record ResolvedHit(RecalledItem Hit, KnowledgeHit? Own)
{
    /// <summary>
    /// The trust that counts: the app's rule (<see cref="KnowledgeTrust"/>) for one of its own items, the
    /// provider's mark for a fact. Only the app's own check of a fact sets that mark.
    /// </summary>
    public bool Trusted => Own is null ? Hit.Trusted : KnowledgeTrust.IsTrusted(Own.Kind, Own.Origin);
}

/// <summary>Reads the hits of an outside provider against the app's own tables.</summary>
/// <remarks>
/// <para>
/// The provider holds a copy of the app's items, and a copy can be wrong: stored when the app stopped
/// before it noted the copy's id, or of an item edited or deleted since. So the text and the trust of
/// such a hit never come from the provider. The app's tables are read again, and a hit whose item is
/// gone or out of use is dropped.
/// </para>
/// <para>
/// One function for the agent's search (<see cref="MergedSearch"/>) and for automatic recall
/// (<c>Mem0Service.RecallAsync</c>), so that the two cannot drift apart.
/// </para>
/// </remarks>
public static class ProviderHits
{
    /// <summary>
    /// The hits in the provider's order, each once: facts as the provider has them, the app's items with
    /// the item as the app holds it now. A hit of a kind the app does not know, or whose item is gone or
    /// out of use, is left out.
    /// </summary>
    public static List<ResolvedHit> Resolve(KnowledgeIndex index, IEnumerable<RecalledItem> hits)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(hits);
        var seen = new HashSet<(string Kind, string Id)>();
        var wanted = hits.Where(hit => seen.Add((hit.Kind, hit.Id))).ToList();

        var current = new Dictionary<(string Kind, string Id), KnowledgeHit>();
        foreach (var group in wanted.Where(hit => hit.Kind != KnowledgeKinds.Fact).GroupBy(hit => hit.Kind, StringComparer.Ordinal))
        {
            if (KnowledgeIndex.Find(group.Key) is not { } kind)
            {
                continue;
            }

            foreach (var own in index.Load(kind, [.. group.Select(hit => (hit.Id, hit.Score))], inUseOnly: true))
            {
                current[(own.Kind, own.Id)] = own;
            }
        }

        var resolved = new List<ResolvedHit>();
        foreach (var hit in wanted)
        {
            if (hit.Kind == KnowledgeKinds.Fact)
            {
                resolved.Add(new ResolvedHit(hit, null));
            }
            else if (current.TryGetValue((hit.Kind, hit.Id), out var own))
            {
                resolved.Add(new ResolvedHit(hit, own));
            }
        }

        return resolved;
    }
}
