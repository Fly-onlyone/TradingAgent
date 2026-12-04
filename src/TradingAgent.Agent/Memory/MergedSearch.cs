using TradingAgent.Agent.Knowledge;
using TradingAgent.Core.Memory;
using TradingAgent.Data.Knowledge;

namespace TradingAgent.Agent.Memory;

/// <summary>One result of a search the agent asked for.</summary>
/// <param name="Kind">One of <see cref="KnowledgeKinds"/>; <see cref="KnowledgeKinds.Fact"/> for what only the outside provider knows.</param>
/// <param name="Id">The item's id: the app's, or the provider's for a fact.</param>
/// <param name="Title">Its short text; empty for a fact.</param>
/// <param name="Text">Its long text.</param>
/// <param name="Origin">Who wrote it, as stored; <c>provider</c> for a fact.</param>
/// <param name="Trusted">The mark of <see cref="KnowledgeTrust"/>, or the provider's for a fact.</param>
public sealed record FoundItem(string Kind, string Id, string Title, string Text, string? Origin, bool Trusted);

/// <summary>
/// The search behind <c>search_knowledge</c> and <c>search_memory</c>: the app's own search, with what the
/// outside memory provider finds merged in.
/// </summary>
/// <remarks>
/// <para>
/// <b>The app's order stands.</b> The provider's scores and the app's are made differently, and the
/// provider's are not even comparable between two of its own searches, so nothing is sorted by score.
/// The app's results keep their order. Facts, which only the provider knows, are interleaved with them by
/// rank: the app's best, the best fact, the app's second, and so on. One of the app's own items that only
/// the provider found comes after all of those, while there is room.
/// </para>
/// <para>
/// The provider embeds the app's items with the same model the app's search uses, so for them it can
/// only reorder what the app found, never know better. Interleaving them pushed the app's own order
/// down: measured with a real embedding model over the recall check, the app alone found the answer in
/// its first five 95.5 % of the time with a mean reciprocal rank of 0.824; interleaved, 95.5 % and
/// 0.787. With the app's order kept, merged and alone score the same: 95.5 % and 0.824.
/// </para>
/// <para>
/// A provider hit for one of the app's own items is shown as the app holds that item now, read from the
/// app's tables, and is dropped when the app's list has it already, or when the item is gone or out of use
/// (the provider may lag behind a deletion until the next feeding pass). Its marks are the ones the app
/// gives the item. Only a fact, which the provider worked out by itself, is shown as the provider has it,
/// with <c>provider</c> as its origin.
/// </para>
/// <para>
/// None of this reaches automatic recall: it is the answer to a tool the agent called.
/// </para>
/// </remarks>
public sealed class MergedSearch(KnowledgeSearch search, KnowledgeIndex index, MemoryManager memory)
{
    /// <summary>The origin a fact is shown with.</summary>
    public const string ProviderOrigin = "provider";

    /// <summary>
    /// The best matches over <paramref name="kinds"/>, and facts when <paramref name="withFacts"/>, at most
    /// <paramref name="limit"/>. The outside provider is asked at the same time as the app's search and
    /// waited for no longer than <see cref="MemoryManager.SearchBudget"/>.
    /// </summary>
    public async Task<IReadOnlyList<FoundItem>> SearchAsync(
        IReadOnlyList<KnowledgeKind> kinds,
        string query,
        int limit,
        bool withFacts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        List<string> asked = [.. kinds.Select(kind => kind.Name)];
        if (withFacts)
        {
            asked.Add(KnowledgeKinds.Fact);
        }

        // Started first, so that the provider works while the app searches.
        var outside = memory.SearchOutsideAsync(new MemorySearchRequest(query, limit) { Kinds = asked }, cancellationToken);
        var hits = await search.SearchAsync(kinds, query, limit, cancellationToken).ConfigureAwait(false);
        var provided = await outside.ConfigureAwait(false);
        var own = hits.Select(hit => new FoundItem(hit.Kind, hit.Id, hit.Title, hit.Body, hit.Origin, KnowledgeTrust.IsTrusted(hit.Kind, hit.Origin))).ToList();
        return Merge(own, Resolve(provided, own, asked), limit);
    }

    /// <summary>
    /// The app's results in their order with the provider's facts interleaved by rank, the app's first;
    /// then the app's items that only the provider found, in its order. Each item once, at most
    /// <paramref name="limit"/>.
    /// </summary>
    internal static List<FoundItem> Merge(IReadOnlyList<FoundItem> own, IReadOnlyList<FoundItem> provided, int limit)
    {
        var merged = new List<FoundItem>();
        var seen = new HashSet<(string Kind, string Id)>();
        var facts = provided.Where(item => item.Kind == KnowledgeKinds.Fact).ToList();
        for (var position = 0; merged.Count < limit && (position < own.Count || position < facts.Count); position++)
        {
            foreach (var list in (IReadOnlyList<FoundItem>[])[own, facts])
            {
                if (position < list.Count && merged.Count < limit && seen.Add((list[position].Kind, list[position].Id)))
                {
                    merged.Add(list[position]);
                }
            }
        }

        foreach (var item in provided.Where(item => item.Kind != KnowledgeKinds.Fact))
        {
            if (merged.Count >= limit)
            {
                break;
            }

            if (seen.Add((item.Kind, item.Id)))
            {
                merged.Add(item);
            }
        }

        return merged;
    }

    /// <summary>
    /// The provider's hits as results, in its order: facts as they are, the app's items as the app holds
    /// them now. A hit the app's list has already, of a kind not asked for, or for an item that is gone,
    /// is dropped.
    /// </summary>
    private List<FoundItem> Resolve(IReadOnlyList<RecalledItem> provided, List<FoundItem> own, List<string> asked)
    {
        var known = own.Select(item => (item.Kind, item.Id)).ToHashSet();
        var wanted = provided
            .Where(item => asked.Contains(item.Kind, StringComparer.Ordinal) && !known.Contains((item.Kind, item.Id)) && !string.IsNullOrWhiteSpace(item.Text))
            .ToList();

        var current = new Dictionary<(string Kind, string Id), FoundItem>();
        foreach (var group in wanted.Where(item => item.Kind != KnowledgeKinds.Fact).GroupBy(item => item.Kind, StringComparer.Ordinal))
        {
            if (KnowledgeIndex.Find(group.Key) is not { } kind)
            {
                continue;
            }

            foreach (var hit in index.Load(kind, [.. group.Select(item => (item.Id, item.Score)).DistinctBy(item => item.Id)], inUseOnly: true))
            {
                current[(hit.Kind, hit.Id)] = new FoundItem(hit.Kind, hit.Id, hit.Title, hit.Body, hit.Origin, KnowledgeTrust.IsTrusted(hit.Kind, hit.Origin));
            }
        }

        var results = new List<FoundItem>();
        foreach (var item in wanted)
        {
            if (item.Kind == KnowledgeKinds.Fact)
            {
                results.Add(new FoundItem(KnowledgeKinds.Fact, item.Id, string.Empty, item.Text, ProviderOrigin, item.Trusted));
            }
            else if (current.TryGetValue((item.Kind, item.Id), out var found))
            {
                results.Add(found);
            }
        }

        return results;
    }
}
