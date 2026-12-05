using Microsoft.Data.Sqlite;
using TradingAgent.Core;
using TradingAgent.Core.Memory;

namespace TradingAgent.Data.Knowledge;

/// <summary>Something the agent was told to remember, or chose to.</summary>
/// <param name="Id">24 hex characters.</param>
/// <param name="Category">One of <see cref="MemoryRepository.Categories"/>.</param>
/// <param name="Content">The sentence to remember.</param>
/// <param name="Tags">A few words to find it by.</param>
/// <param name="Origin">Who wrote it.</param>
/// <param name="Pinned">True when the user said it must stay.</param>
/// <param name="CreatedAt">Unix milliseconds.</param>
/// <param name="UpdatedAt">Unix milliseconds.</param>
/// <param name="ExpiresAt">When it stops being true, or null for never.</param>
/// <param name="ReplacedAt">When another memory took its place, or null while it is in use.</param>
/// <param name="ReplacedBy">The memory that took its place. It may have been deleted since.</param>
public sealed record Memory(
    string Id,
    string Category,
    string Content,
    IReadOnlyList<string> Tags,
    MemoryOrigin Origin,
    bool Pinned,
    long CreatedAt,
    long UpdatedAt,
    long? ExpiresAt,
    long? ReplacedAt = null,
    string? ReplacedBy = null);

/// <summary>The agent's memories: what it keeps between conversations.</summary>
/// <remarks>
/// <see cref="Add"/> and <see cref="Update"/> are the only ways a text becomes a memory, and both ask
/// <see cref="MemoryGuard"/> first. A new writer therefore cannot forget the check.
/// </remarks>
public sealed class MemoryRepository(Database database, TimeProvider time)
{
    /// <summary>Longest memory, in characters. Longer text is cut.</summary>
    public const int MaxLength = 2000;

    public const string DefaultCategory = "general";

    private const string Columns =
        "m.id, m.category, m.content, m.tags, m.origin, m.pinned, m.created_at, m.updated_at, m.expires_at, m.replaced_at, m.replaced_by";

    public static IReadOnlyList<string> Categories { get; } =
        ["preference", "watchlist", "trading_context", "market_observation", "decision_rationale", "lesson", "general"];

    /// <summary>A category the table accepts: the given one, or <see cref="DefaultCategory"/>.</summary>
    public static string Normalize(string? category) =>
        category is not null && Categories.Contains(category.Trim().ToLowerInvariant()) ? category.Trim().ToLowerInvariant() : DefaultCategory;

    /// <summary>Stores a memory.</summary>
    /// <param name="category">One of <see cref="Categories"/>; anything else becomes <see cref="DefaultCategory"/>.</param>
    /// <param name="content">The sentence to remember.</param>
    /// <param name="origin">Who writes it. There is no default: every writer says who it is.</param>
    /// <param name="tags">A few words to find it by.</param>
    /// <param name="sessionId">The session it was written in, when the agent wrote it.</param>
    /// <param name="expiresAt">When it stops being true, in Unix milliseconds.</param>
    /// <exception cref="MemoryRefusedException">The text or a tag may not be stored; the message says why.</exception>
    public Memory Add(
        string category,
        string content,
        MemoryOrigin origin,
        IReadOnlyList<string>? tags = null,
        string? sessionId = null,
        long? expiresAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        Guard(content);
        foreach (var tag in tags ?? [])
        {
            // A tag is searched and shown like the text, so it is held to the same rule.
            Guard(tag);
        }

        var now = time.GetUtcNow();
        var memory = new Memory(
            Ids.NewId(now),
            Normalize(category),
            Cut(content),
            [.. tags ?? []],
            origin,
            Pinned: false,
            now.ToUnixTimeMilliseconds(),
            now.ToUnixTimeMilliseconds(),
            expiresAt);
        database.Execute(
            """
            INSERT INTO agent_memories (id, category, content, tags, origin, session_id, expires_at, created_at, updated_at)
            VALUES ($id, $category, $content, $tags, $origin, $session, $expires, $now, $now);
            """,
            ("$id", memory.Id),
            ("$category", memory.Category),
            ("$content", memory.Content),
            ("$tags", JsonText.List(memory.Tags)),
            ("$origin", MemoryWire.Name(origin)),
            ("$session", sessionId),
            ("$expires", expiresAt),
            ("$now", memory.CreatedAt));
        return memory;
    }

    /// <summary>Changes a memory. A trigger drops its embedding, so that it is made again from the new text.</summary>
    /// <exception cref="MemoryRefusedException">The text may not be stored; the message says why.</exception>
    public bool Update(string id, string category, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        Guard(content);
        return database.Execute(
            "UPDATE agent_memories SET category = $category, content = $content, updated_at = $now WHERE id = $id;",
            ("$id", id),
            ("$category", Normalize(category)),
            ("$content", Cut(content)),
            ("$now", time.GetUtcNow().ToUnixTimeMilliseconds())) > 0;
    }

    public bool Delete(string id) => database.Execute("DELETE FROM agent_memories WHERE id = $id;", ("$id", id)) > 0;

    /// <summary>One memory by its id, also when it was replaced or its time is up.</summary>
    public Memory? Get(string id) =>
        database.First($"SELECT {Columns} FROM agent_memories AS m WHERE m.id = $id;", Read, ("$id", id));

    /// <summary>Marks a memory as one that must stay, or takes the mark away.</summary>
    public bool SetPinned(string id, bool pinned) =>
        database.Execute(
            "UPDATE agent_memories SET pinned = $pinned WHERE id = $id;",
            ("$id", id),
            ("$pinned", pinned ? 1 : 0)) > 0;

    /// <summary>
    /// Takes a memory out of use because <paramref name="replacedById"/> says it better. It is kept for a
    /// while, so that <see cref="Restore"/> can take a wrong replacement back. False when there is no such
    /// memory or it was replaced already.
    /// </summary>
    public bool MarkReplaced(string id, string replacedById) =>
        database.Execute(
            "UPDATE agent_memories SET replaced_at = $now, replaced_by = $by WHERE id = $id AND replaced_at IS NULL;",
            ("$id", id),
            ("$by", replacedById),
            ("$now", time.GetUtcNow().ToUnixTimeMilliseconds())) > 0;

    /// <summary>Puts a replaced memory back in use. False when it was not replaced.</summary>
    public bool Restore(string id) =>
        database.Execute(
            "UPDATE agent_memories SET replaced_at = NULL, replaced_by = NULL WHERE id = $id AND replaced_at IS NOT NULL;",
            ("$id", id)) > 0;

    /// <summary>
    /// The memories in use, of one category or of all, pinned ones first and then the newest. Expired and
    /// replaced ones are left out.
    /// </summary>
    public IReadOnlyList<Memory> List(string? category, int limit) =>
        database.Query(
            $"""
             SELECT {Columns} FROM agent_memories AS m
             WHERE ($category IS NULL OR m.category = $category)
               AND (m.expires_at IS NULL OR m.expires_at > $now) AND m.replaced_at IS NULL
             ORDER BY m.pinned DESC, m.updated_at DESC, m.seq DESC
             LIMIT $limit;
             """,
            Read,
            ("$category", category),
            ("$now", time.GetUtcNow().ToUnixTimeMilliseconds()),
            ("$limit", limit));

    /// <summary>
    /// The memories in use whose text, tags or category match the words of <paramref name="query"/>, best first.
    /// </summary>
    public IReadOnlyList<Memory> Search(string query, int limit)
    {
        if (FtsQuery.From(query) is not { } match)
        {
            return [];
        }

        return database.Query(
            $"""
             SELECT {Columns} FROM agent_memories_fts
             JOIN agent_memories AS m ON m.seq = agent_memories_fts.rowid
             WHERE agent_memories_fts MATCH $match
               AND (m.expires_at IS NULL OR m.expires_at > $now) AND m.replaced_at IS NULL
             ORDER BY rank
             LIMIT $limit;
             """,
            Read,
            ("$match", match),
            ("$now", time.GetUtcNow().ToUnixTimeMilliseconds()),
            ("$limit", limit));
    }

    /// <summary>The memories that were replaced and not purged yet, the latest replacement first.</summary>
    public IReadOnlyList<Memory> ListReplaced(int limit) =>
        database.Query(
            $"""
             SELECT {Columns} FROM agent_memories AS m
             WHERE m.replaced_at IS NOT NULL
             ORDER BY m.replaced_at DESC, m.seq DESC
             LIMIT $limit;
             """,
            Read,
            ("$limit", limit));

    /// <summary>Removes memories whose time is up. Returns how many.</summary>
    public int DeleteExpired() =>
        database.Execute(
            "DELETE FROM agent_memories WHERE expires_at IS NOT NULL AND expires_at <= $now;",
            ("$now", time.GetUtcNow().ToUnixTimeMilliseconds()));

    /// <summary>
    /// Removes for good the memories replaced before <paramref name="cutoffMs"/> (Unix milliseconds).
    /// After this they cannot be restored. Returns how many.
    /// </summary>
    public int PurgeReplaced(long cutoffMs) =>
        database.Execute(
            "DELETE FROM agent_memories WHERE replaced_at IS NOT NULL AND replaced_at < $cutoff;",
            ("$cutoff", cutoffMs));

    private static void Guard(string text)
    {
        if (MemoryGuard.Check(text) is { } reason)
        {
            throw new MemoryRefusedException(reason);
        }
    }

    private static string Cut(string content)
    {
        var text = content.Trim();
        return text.Length <= MaxLength ? text : text[..MaxLength];
    }

    private static Memory Read(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        JsonText.ReadList(reader.GetString(3)),
        MemoryWire.ParseOrigin(reader.GetString(4)),
        reader.GetInt64(5) != 0,
        reader.GetInt64(6),
        reader.GetInt64(7),
        reader.Whole(8),
        reader.Whole(9),
        reader.Text(10));
}
