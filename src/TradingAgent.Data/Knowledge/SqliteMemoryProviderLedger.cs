using TradingAgent.Core.Memory;

namespace TradingAgent.Data.Knowledge;

/// <summary>The ledger of an outside memory provider in the table <c>memory_provider_items</c>.</summary>
/// <remarks>
/// It outlives the app's items on purpose: a row whose item is gone is how the feeder learns that the
/// provider still holds something it must remove. It is also left alone when the user deletes a kind of
/// data on the Admin page, for the same reason.
/// </remarks>
public sealed class SqliteMemoryProviderLedger(Database database, TimeProvider time) : IMemoryProviderLedger
{
    public void Record(string provider, string kind, string itemId, IReadOnlyList<string> providerIds)
    {
        ArgumentNullException.ThrowIfNull(providerIds);
        database.Execute(
            """
            INSERT INTO memory_provider_items (provider, kind, item_id, provider_ids, hash, synced_at)
            VALUES ($provider, $kind, $item, $ids, '', $now)
            ON CONFLICT (provider, kind, item_id) DO UPDATE SET
                provider_ids = excluded.provider_ids, hash = '', synced_at = excluded.synced_at;
            """,
            ("$provider", provider),
            ("$kind", kind),
            ("$item", itemId),
            ("$ids", JsonText.List(providerIds)),
            ("$now", Now()));
    }

    public void MarkSynced(string provider, string kind, string itemId, string hash) =>
        database.Execute(
            "UPDATE memory_provider_items SET hash = $hash, synced_at = $now WHERE provider = $provider AND kind = $kind AND item_id = $item;",
            ("$provider", provider),
            ("$kind", kind),
            ("$item", itemId),
            ("$hash", hash),
            ("$now", Now()));

    public IReadOnlyList<string> Find(string provider, string kind, string itemId) =>
        JsonText.ReadList(database.First(
            "SELECT provider_ids FROM memory_provider_items WHERE provider = $provider AND kind = $kind AND item_id = $item;",
            reader => reader.GetString(0),
            ("$provider", provider),
            ("$kind", kind),
            ("$item", itemId)));

    public IReadOnlyList<LedgerEntry> List(string provider, string kind) =>
        database.Query(
            "SELECT item_id, hash, provider_ids FROM memory_provider_items WHERE provider = $provider AND kind = $kind;",
            reader => new LedgerEntry(reader.GetString(0), reader.GetString(1), JsonText.ReadList(reader.GetString(2))),
            ("$provider", provider),
            ("$kind", kind));

    public void Forget(string provider, string kind, string itemId) =>
        database.Execute(
            "DELETE FROM memory_provider_items WHERE provider = $provider AND kind = $kind AND item_id = $item;",
            ("$provider", provider),
            ("$kind", kind),
            ("$item", itemId));

    public void ForgetAll(string provider, string? kind) =>
        database.Execute(
            "DELETE FROM memory_provider_items WHERE provider = $provider AND ($kind IS NULL OR kind = $kind);",
            ("$provider", provider),
            ("$kind", kind));

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();
}
