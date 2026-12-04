using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace TradingAgent.Data.Knowledge;

/// <summary>One kind of thing that can be searched: where it is stored and which text stands for it.</summary>
/// <param name="Name">The name in the <c>vectors</c> table.</param>
/// <param name="Label">The name a person reads.</param>
/// <param name="Table">The table, read as <c>t</c>.</param>
/// <param name="Fts">Its full-text index.</param>
/// <param name="TitleSql">An SQL expression for the short text.</param>
/// <param name="BodySql">An SQL expression for the long text.</param>
public sealed record KnowledgeKind(string Name, string Label, string Table, string Fts, string TitleSql, string BodySql)
{
    /// <summary>
    /// An SQL condition on <c>t</c> that holds for the items a search may return. It may read <c>$now</c>,
    /// the time of the search in Unix milliseconds.
    /// </summary>
    public string FilterSql { get; init; } = "1";

    /// <summary>An SQL expression for the time the item's text is from, in Unix milliseconds.</summary>
    public string TimeSql { get; init; } = "t.created_at";

    /// <summary>An SQL condition on <c>t</c> that holds for an item that counts for less as it gets older.</summary>
    public string FadesSql { get; init; } = "0";

    /// <summary>An SQL expression for who wrote the item; NULL for a kind that does not keep it.</summary>
    public string OriginSql { get; init; } = "NULL";

    /// <summary>An SQL condition on <c>t</c> that holds for an item the user said must stay.</summary>
    public string PinnedSql { get; init; } = "0";

    /// <summary>True when a long text of this kind is also stored in pieces (<c>search_chunks</c>).</summary>
    public bool HasPieces { get; init; }
}

/// <summary>One thing a search found.</summary>
/// <param name="Kind">The name of its <see cref="KnowledgeKind"/>.</param>
/// <param name="Label">The name of the kind a person reads.</param>
/// <param name="Id">The item.</param>
/// <param name="Title">Its short text.</param>
/// <param name="Body">Its long text.</param>
/// <param name="Score">How well it matches; higher is better. Only comparable within one search.</param>
/// <param name="Time">The time its text is from, in Unix milliseconds.</param>
/// <param name="Fades">True when it counts for less as it gets older.</param>
/// <param name="Origin">Who wrote it, as stored; null for a kind that does not keep it.</param>
/// <param name="Pinned">True for a memory the user said must stay.</param>
/// <param name="Words">
/// How well its words match, between zero and one, before any cut and any fading. Zero when the search
/// by words did not find it. <c>Score</c> orders the results; this says how strong the evidence is.
/// </param>
/// <param name="Meaning">
/// How alike it is to the question in meaning, between zero and one. Zero when the search by meaning
/// was not used or did not find it.
/// </param>
public sealed record KnowledgeHit(
    string Kind,
    string Label,
    string Id,
    string Title,
    string Body,
    double Score,
    long Time = 0,
    bool Fades = false,
    string? Origin = null,
    bool Pinned = false,
    double Words = 0,
    double Meaning = 0);

/// <summary>One thing that has no embedding yet, with the text to embed.</summary>
public sealed record EmbeddingItem(string Id, string Text);

/// <summary>One item in use, with the text the search indexes for it.</summary>
/// <param name="Id">The item.</param>
/// <param name="Text">Its short and its long text, one line apart: the text its embedding is made from.</param>
/// <param name="Origin">Who wrote it, as stored; null for a kind that does not keep it.</param>
public sealed record IndexedItem(string Id, string Text, string? Origin);

/// <summary>One piece of a long text that has no embedding yet.</summary>
/// <param name="Seq">The row of the piece in <c>search_chunks</c>.</param>
/// <param name="Text">The text to embed.</param>
public sealed record PendingPiece(long Seq, string Text);

/// <summary>A strategy as the chunker reads it.</summary>
/// <param name="Id">The id of the knowledge row.</param>
/// <param name="Description">What the strategy is.</param>
/// <param name="EntryRulesJson">When to enter, as stored.</param>
/// <param name="ExitRulesJson">When to exit, as stored.</param>
/// <param name="RiskParamsJson">How much to risk, as stored.</param>
/// <param name="PieceHash">The hash of the text its stored pieces were made from; null when it has none.</param>
public sealed record StrategySource(
    string Id,
    string Description,
    string EntryRulesJson,
    string ExitRulesJson,
    string RiskParamsJson,
    string? PieceHash);

/// <summary>
/// Search over what the app knows: strategies, trade lessons, patterns, news and memories. Words are
/// found with the full-text indexes; meaning is found with embeddings, when an embedding provider is set.
/// </summary>
/// <remarks>
/// Vectors are compared in memory, one by one. That is fast enough for the tens of thousands of items
/// one person collects, and it needs no extension of SQLite, which the Native AOT build could not load.
/// </remarks>
public sealed class KnowledgeIndex(Database database, TimeProvider time)
{
    public static IReadOnlyList<KnowledgeKind> Kinds { get; } =
    [
        new("strategy_knowledge", "Strategy", "strategy_knowledge", "strategy_knowledge_fts", "t.name", "t.description")
        {
            OriginSql = "t.origin",
            HasPieces = true,
        },
        new("trade_lesson", "Trade lesson", "trade_lessons", "trade_lessons_fts", "t.symbol || ' ' || t.outcome", "t.lesson_summary"),
        new("trading_pattern", "Pattern", "trading_patterns", "trading_patterns_fts", "t.pattern_name", "t.description"),
        new("news_article", "News", "news_articles", "news_articles_fts", "t.title", "coalesce(t.summary, '')")
        {
            // A feed that gives no date: the day the article was read stands for it.
            TimeSql = "coalesce(t.published_at, t.fetched_at)",
            FadesSql = "1",
        },
        new("agent_memory", "Memory", "agent_memories", "agent_memories_fts", "t.category", "t.content")
        {
            // The same two conditions as MemoryRepository.List: a memory whose time is up, or that another
            // memory replaced, is out of use although its row is still there.
            FilterSql = "(t.expires_at IS NULL OR t.expires_at > $now) AND t.replaced_at IS NULL",
            TimeSql = "t.updated_at",
            // What the market did and why a trade was made stop being true. What the user wants, watches
            // and learned does not, and neither does anything the user pinned.
            FadesSql = "t.pinned = 0 AND t.category IN ('market_observation', 'decision_rationale', 'trading_context')",
            OriginSql = "t.origin",
            PinnedSql = "t.pinned = 1",
        },
    ];

    public static KnowledgeKind? Find(string? name) => Kinds.FirstOrDefault(kind => kind.Name == name);

    /// <summary>
    /// The hash stored with the pieces of a text. It covers the whole text, so pieces made from an older
    /// text can be told.
    /// </summary>
    public static string SourceHash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// The items in use whose text matches the words of <paramref name="query"/>, best first, each with
    /// the <c>bm25</c> score of FTS5.
    /// </summary>
    /// <remarks>
    /// The score of FTS5 is negative, and more negative is better. In a table of one or two rows it is
    /// close to zero for every word, because a word that most rows hold tells little.
    /// </remarks>
    public IReadOnlyList<(string Id, double Bm25)> Keyword(KnowledgeKind kind, string query, int limit)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (FtsQuery.From(query) is not { } match)
        {
            return [];
        }

        return database.Query(
            $"""
             SELECT t.id, bm25({kind.Fts}) FROM {kind.Fts}
             JOIN {kind.Table} AS t ON t.seq = {kind.Fts}.rowid
             WHERE {kind.Fts} MATCH $match AND ({kind.FilterSql})
             ORDER BY rank
             LIMIT $limit;
             """,
            reader => (reader.GetString(0), reader.GetDouble(1)),
            ("$match", match),
            ("$now", Now()),
            ("$limit", limit));
    }

    /// <summary>True when at least <paramref name="count"/> items of the kind are stored.</summary>
    /// <remarks>
    /// An item out of use is counted too. The question is how much the score of
    /// <see cref="Keyword"/> says, and FTS5 works that score out over every row of its index. The
    /// count stops at <paramref name="count"/>, so a large table costs no more than a small one.
    /// </remarks>
    public bool HoldsAtLeast(KnowledgeKind kind, int count)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return database.Number($"SELECT count(*) FROM (SELECT 1 FROM {kind.Table} LIMIT $count);", ("$count", count)) >= count;
    }

    /// <summary>
    /// Reads the items with these ids, in the given order, each with the score given for it. An id that is
    /// gone is left out. An item that is out of use is read too, unless <paramref name="inUseOnly"/>: the
    /// usual caller got the ids from a search that left those out.
    /// </summary>
    /// <param name="kind">What the items are.</param>
    /// <param name="ranked">The ids, best first, with their scores.</param>
    /// <param name="inUseOnly">
    /// True to leave out what a search would not find (<see cref="KnowledgeKind.FilterSql"/>): for ids that
    /// came from somewhere else than this index, such as an outside memory provider that may lag behind.
    /// </param>
    public IReadOnlyList<KnowledgeHit> Load(KnowledgeKind kind, IReadOnlyList<(string Id, double Score)> ranked, bool inUseOnly = false)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(ranked);
        if (ranked.Count == 0)
        {
            return [];
        }

        var parameters = ranked.Select((item, index) => ($"$p{index}", (object?)item.Id)).Append(("$now", Now())).ToArray();
        var found = database
            .Query(
                $"""
                 SELECT t.id, {kind.TitleSql}, {kind.BodySql}, {kind.TimeSql}, {kind.FadesSql}, {kind.OriginSql}, {kind.PinnedSql}
                 FROM {kind.Table} AS t
                 WHERE t.id IN ({string.Join(", ", parameters.Take(ranked.Count).Select(parameter => parameter.Item1))})
                   AND ({(inUseOnly ? kind.FilterSql : "1")});
                 """,
                reader => (
                    Id: reader.GetString(0),
                    Title: reader.GetString(1),
                    Body: reader.GetString(2),
                    Time: reader.GetInt64(3),
                    Fades: reader.GetInt64(4) != 0,
                    Origin: reader.Text(5),
                    Pinned: reader.GetInt64(6) != 0),
                parameters)
            .ToDictionary(row => row.Id, StringComparer.Ordinal);

        var hits = new List<KnowledgeHit>();
        foreach (var (id, score) in ranked)
        {
            if (found.TryGetValue(id, out var row))
            {
                hits.Add(new KnowledgeHit(kind.Name, kind.Label, id, row.Title, row.Body, score, row.Time, row.Fades, row.Origin, row.Pinned));
            }
        }

        return hits;
    }

    /// <summary>The newest items that have no embedding made by <paramref name="embedder"/>.</summary>
    public IReadOnlyList<EmbeddingItem> Pending(KnowledgeKind kind, string embedder, int limit)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return database.Query(
            $"""
             SELECT t.id, {kind.TitleSql} || char(10) || {kind.BodySql} FROM {kind.Table} AS t
             LEFT JOIN vectors AS v ON v.kind = $kind AND v.item_id = t.id AND v.embedder = $embedder
             WHERE v.item_id IS NULL
             ORDER BY t.seq DESC
             LIMIT $limit;
             """,
            reader => new EmbeddingItem(reader.GetString(0), reader.GetString(1)),
            ("$kind", kind.Name),
            ("$embedder", embedder),
            ("$limit", limit));
    }

    /// <summary>
    /// The items of a kind that a search may return, newest first, each with the text its embedding is
    /// made from (<see cref="Pending"/>) and who wrote it.
    /// </summary>
    /// <param name="kind">What the items are.</param>
    /// <param name="limit">The most items; a negative number for all.</param>
    /// <remarks>Newest by the time the item's text is from (<see cref="KnowledgeKind.TimeSql"/>), so the newest news is the news a feed dated last.</remarks>
    public IReadOnlyList<IndexedItem> InUse(KnowledgeKind kind, int limit)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return database.Query(
            $"""
             SELECT t.id, {kind.TitleSql} || char(10) || {kind.BodySql}, {kind.OriginSql} FROM {kind.Table} AS t
             WHERE ({kind.FilterSql})
             ORDER BY {kind.TimeSql} DESC, t.seq DESC
             LIMIT $limit;
             """,
            reader => new IndexedItem(reader.GetString(0), reader.GetString(1), reader.Text(2)),
            ("$now", Now()),
            ("$limit", limit));
    }

    /// <summary>Stores the embedding of one item, in place of an earlier one.</summary>
    /// <param name="kind">What the item is.</param>
    /// <param name="itemId">The item.</param>
    /// <param name="embedder">The provider and model that made the vector.</param>
    /// <param name="text">The text that was embedded.</param>
    /// <param name="vector">The vector, of length one.</param>
    public void Store(KnowledgeKind kind, string itemId, string embedder, string text, float[] vector)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(vector);
        ArgumentOutOfRangeException.ThrowIfZero(vector.Length);
        database.Execute(
            """
            INSERT INTO vectors (kind, item_id, embedder, hash, dim, data, updated_at)
            VALUES ($kind, $item, $embedder, $hash, $dim, $data, $now)
            ON CONFLICT (kind, item_id) DO UPDATE SET
                embedder = excluded.embedder, hash = excluded.hash, dim = excluded.dim, data = excluded.data, updated_at = excluded.updated_at;
            """,
            ("$kind", kind.Name),
            ("$item", itemId),
            ("$embedder", embedder),
            ("$hash", SourceHash(embedder + "\n" + text)),
            ("$dim", vector.Length),
            ("$data", Bytes(vector)),
            ("$now", Now()));
    }

    /// <summary>
    /// The embeddings made by <paramref name="embedder"/> of the items of one kind that are in use.
    /// </summary>
    /// <remarks>
    /// The item's table is joined, so that a memory whose time is up or that was replaced is not found by
    /// meaning either. Its vector stays: a restored memory needs it again.
    /// </remarks>
    public IReadOnlyList<(string Id, float[] Vector)> Vectors(KnowledgeKind kind, string embedder)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return database.Query(
            $"""
             SELECT v.item_id, v.data FROM vectors AS v
             JOIN {kind.Table} AS t ON t.id = v.item_id
             WHERE v.kind = $kind AND v.embedder = $embedder AND ({kind.FilterSql});
             """,
            reader => (reader.GetString(0), Floats((byte[])reader.GetValue(1))),
            ("$kind", kind.Name),
            ("$embedder", embedder),
            ("$now", Now()));
    }

    /// <summary>How many items of a kind exist, and how many have an embedding made by <paramref name="embedder"/>.</summary>
    public (long Total, long Embedded) Counts(KnowledgeKind kind, string embedder)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return (
            database.Number($"SELECT count(*) FROM {kind.Table};"),
            database.Number(
                "SELECT count(*) FROM vectors WHERE kind = $kind AND embedder = $embedder;",
                ("$kind", kind.Name),
                ("$embedder", embedder)));
    }

    /// <summary>Every strategy with what the chunker needs, oldest first.</summary>
    /// <remarks>
    /// All of them on every call: only the reader knows the text a strategy's rules make, so only the
    /// reader can tell whether the stored pieces are from that text. One person keeps tens of strategies.
    /// </remarks>
    public IReadOnlyList<StrategySource> StrategySources() =>
        database.Query(
            """
            SELECT t.id, t.description, t.entry_rules, t.exit_rules, t.risk_params,
                   (SELECT c.source_hash FROM search_chunks AS c WHERE c.kind = 'strategy_knowledge' AND c.item_id = t.id LIMIT 1)
            FROM strategy_knowledge AS t
            ORDER BY t.seq;
            """,
            reader => new StrategySource(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.Text(5)));

    /// <summary>
    /// Stores the pieces of one item's text in place of the pieces it had. No pieces removes them.
    /// </summary>
    /// <param name="kind">What the item is.</param>
    /// <param name="itemId">The item.</param>
    /// <param name="sourceHash"><see cref="SourceHash"/> of the whole text the pieces were cut from.</param>
    /// <param name="pieces">The pieces, in the order of the text.</param>
    /// <remarks>
    /// One transaction, so that a search never sees half of the old pieces beside half of the new ones.
    /// The new pieces have no vector: the text they stand for changed.
    /// </remarks>
    public void ReplacePieces(KnowledgeKind kind, string itemId, string sourceHash, IReadOnlyList<string> pieces)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(pieces);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM search_chunks WHERE kind = $kind AND item_id = $item;";
            DatabaseQueries.Bind(delete, [("$kind", kind.Name), ("$item", itemId)]);
            delete.ExecuteNonQuery();
        }

        for (var position = 0; position < pieces.Count; position++)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO search_chunks (kind, item_id, position, text, source_hash)
                VALUES ($kind, $item, $position, $text, $hash);
                """;
            DatabaseQueries.Bind(
                insert,
                [("$kind", kind.Name), ("$item", itemId), ("$position", position), ("$text", pieces[position]), ("$hash", sourceHash)]);
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>The pieces of one kind that have no embedding made by <paramref name="embedder"/>, oldest first.</summary>
    public IReadOnlyList<PendingPiece> PendingPieces(KnowledgeKind kind, string embedder, int limit)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return database.Query(
            """
            SELECT c.seq, c.text FROM search_chunks AS c
            WHERE c.kind = $kind AND c.embedder IS NOT $embedder
            ORDER BY c.seq
            LIMIT $limit;
            """,
            reader => new PendingPiece(reader.GetInt64(0), reader.GetString(1)),
            ("$kind", kind.Name),
            ("$embedder", embedder),
            ("$limit", limit));
    }

    /// <summary>
    /// Stores the embedding of one piece. Nothing happens when the piece is gone: its item was changed
    /// or removed while the provider worked.
    /// </summary>
    /// <remarks>
    /// The text is compared too. SQLite gives the row number of a deleted piece to the next new one, and
    /// a vector must never land on a text it was not made from.
    /// </remarks>
    public void StorePieceVector(PendingPiece piece, string embedder, float[] vector)
    {
        ArgumentNullException.ThrowIfNull(piece);
        ArgumentNullException.ThrowIfNull(vector);
        ArgumentOutOfRangeException.ThrowIfZero(vector.Length);
        database.Execute(
            "UPDATE search_chunks SET embedder = $embedder, dim = $dim, data = $data WHERE seq = $seq AND text = $text;",
            ("$seq", piece.Seq),
            ("$text", piece.Text),
            ("$embedder", embedder),
            ("$dim", vector.Length),
            ("$data", Bytes(vector)));
    }

    /// <summary>
    /// The pieces whose text matches the words of <paramref name="query"/>, best first: the id of the item
    /// each piece belongs to, with the <c>bm25</c> score of the piece. An item is named once per piece found.
    /// </summary>
    public IReadOnlyList<(string ItemId, double Bm25)> PieceKeyword(KnowledgeKind kind, string query, int limit)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (FtsQuery.From(query) is not { } match)
        {
            return [];
        }

        return database.Query(
            $"""
             SELECT c.item_id, bm25(search_chunks_fts) FROM search_chunks_fts
             JOIN search_chunks AS c ON c.seq = search_chunks_fts.rowid
             JOIN {kind.Table} AS t ON t.id = c.item_id
             WHERE search_chunks_fts MATCH $match AND c.kind = $kind AND ({kind.FilterSql})
             ORDER BY rank
             LIMIT $limit;
             """,
            reader => (reader.GetString(0), reader.GetDouble(1)),
            ("$match", match),
            ("$kind", kind.Name),
            ("$now", Now()),
            ("$limit", limit));
    }

    /// <summary>
    /// The embeddings made by <paramref name="embedder"/> of the pieces of one kind: the id of the item
    /// each piece belongs to, with the vector of the piece.
    /// </summary>
    public IReadOnlyList<(string ItemId, float[] Vector)> PieceVectors(KnowledgeKind kind, string embedder)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return database.Query(
            $"""
             SELECT c.item_id, c.data FROM search_chunks AS c
             JOIN {kind.Table} AS t ON t.id = c.item_id
             WHERE c.kind = $kind AND c.embedder = $embedder AND c.data IS NOT NULL AND ({kind.FilterSql});
             """,
            reader => (reader.GetString(0), Floats((byte[])reader.GetValue(1))),
            ("$kind", kind.Name),
            ("$embedder", embedder),
            ("$now", Now()));
    }

    // Little-endian on every machine the app runs on.
    private static byte[] Bytes(float[] vector) => MemoryMarshal.AsBytes(vector.AsSpan()).ToArray();

    private static float[] Floats(byte[] bytes) => MemoryMarshal.Cast<byte, float>(bytes).ToArray();

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();
}
