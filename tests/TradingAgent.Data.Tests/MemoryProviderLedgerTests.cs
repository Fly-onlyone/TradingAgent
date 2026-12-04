using TradingAgent.Core.Memory;
using TradingAgent.Data.Knowledge;
using Xunit;

namespace TradingAgent.Data.Tests;

public sealed class MemoryProviderLedgerTests : IDisposable
{
    private readonly TempDatabase _temp = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
    private readonly SqliteMemoryProviderLedger _ledger;

    public MemoryProviderLedgerTests()
    {
        _ledger = new SqliteMemoryProviderLedger(_temp.Database, _time);
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Ids_are_noted_unconfirmed_then_confirmed_and_replaced_as_a_whole()
    {
        _ledger.Record("mem0", KnowledgeKinds.Memory, "m1", ["kit-1", "kit-2"]);

        Assert.Equal(["kit-1", "kit-2"], _ledger.Find("mem0", KnowledgeKinds.Memory, "m1"));
        Assert.Equal(new LedgerEntry("m1", string.Empty, ["kit-1", "kit-2"]), Assert.Single(_ledger.List("mem0", KnowledgeKinds.Memory)), Same);

        _time.Now += TimeSpan.FromMinutes(1);
        _ledger.MarkSynced("mem0", KnowledgeKinds.Memory, "m1", "hash-1");
        Assert.Equal("hash-1", Assert.Single(_ledger.List("mem0", KnowledgeKinds.Memory)).Hash);
        Assert.Equal(_time.Now.ToUnixTimeMilliseconds(), _temp.Scalar<long>("SELECT synced_at FROM memory_provider_items;"));

        // Sent again: the new ids take the place of the old ones, and the row is unconfirmed until the feeder says.
        _ledger.Record("mem0", KnowledgeKinds.Memory, "m1", ["kit-3"]);
        Assert.Equal(new LedgerEntry("m1", string.Empty, ["kit-3"]), Assert.Single(_ledger.List("mem0", KnowledgeKinds.Memory)), Same);

        // The provider kept nothing: the row says so rather than disappearing.
        _ledger.Record("mem0", KnowledgeKinds.News, "n1", []);
        Assert.Empty(_ledger.Find("mem0", KnowledgeKinds.News, "n1"));
        Assert.Single(_ledger.List("mem0", KnowledgeKinds.News));
    }

    [Fact]
    public void Confirming_a_row_that_was_forgotten_does_not_bring_it_back()
    {
        _ledger.Record("mem0", KnowledgeKinds.Memory, "m1", ["kit-1"]);
        _ledger.ForgetAll("mem0", null);

        _ledger.MarkSynced("mem0", KnowledgeKinds.Memory, "m1", "hash-1");

        Assert.Empty(_ledger.List("mem0", KnowledgeKinds.Memory));
    }

    [Fact]
    public void Forgetting_takes_one_row_one_kind_or_everything_of_one_provider()
    {
        _ledger.Record("mem0", KnowledgeKinds.Memory, "m1", ["kit-1"]);
        _ledger.Record("mem0", KnowledgeKinds.Memory, "m2", ["kit-2"]);
        _ledger.Record("mem0", KnowledgeKinds.News, "n1", ["kit-3"]);
        _ledger.Record("other", KnowledgeKinds.Memory, "m1", ["o-1"]);

        _ledger.Forget("mem0", KnowledgeKinds.Memory, "m1");
        Assert.Equal(["m2"], _ledger.List("mem0", KnowledgeKinds.Memory).Select(row => row.ItemId));

        _ledger.ForgetAll("mem0", KnowledgeKinds.News);
        Assert.Empty(_ledger.List("mem0", KnowledgeKinds.News));
        Assert.Single(_ledger.List("mem0", KnowledgeKinds.Memory));

        _ledger.ForgetAll("mem0", null);
        Assert.Empty(_ledger.List("mem0", KnowledgeKinds.Memory));
        // Another provider's rows are its own.
        Assert.Equal(["o-1"], _ledger.Find("other", KnowledgeKinds.Memory, "m1"));
    }

    [Fact]
    public void An_id_of_any_text_is_kept_as_it_was_given()
    {
        // The provider's ids are another program's: kept as data, never as SQL.
        _ledger.Record("mem0", KnowledgeKinds.Memory, "m1'; DROP TABLE memory_provider_items; --", ["a\"b", "c,d"]);

        Assert.Equal(["a\"b", "c,d"], _ledger.Find("mem0", KnowledgeKinds.Memory, "m1'; DROP TABLE memory_provider_items; --"));
    }

    private static bool Same(LedgerEntry? one, LedgerEntry? other) =>
        one is not null && other is not null && one.ItemId == other.ItemId && one.Hash == other.Hash && one.ProviderIds.SequenceEqual(other.ProviderIds);
}
