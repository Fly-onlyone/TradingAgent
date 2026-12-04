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
/// <param name="SeenAt">When the user first saw it on the Memory page, or null while they have not.</param>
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
    string? ReplacedBy = null,
    long? SeenAt = null);

/// <summary>Who changes the text of a memory, for <see cref="MemoryRepository.Update"/>.</summary>
public enum MemoryEditor
{
    /// <summary>The user, on the Memory page. The memory becomes the user's own (origin <c>user</c>).</summary>
    User,

    /// <summary>The app itself. The memory keeps the origin it has.</summary>
    App,
}

/// <summary>The agent's memories: what it keeps between conversations.</summary>
/// <remarks>
/// <see cref="Add"/>, <see cref="AddReplacing"/> and <see cref="Update"/> are the only ways a text
/// becomes a memory, and all ask <see cref="MemoryGuard"/> first. A new writer therefore cannot forget
/// the check.
/// </remarks>
public sealed class MemoryRepository(Database database, TimeProvider time)
{
    /// <summary>Longest memory, in characters. Longer text is cut.</summary>
    public const int MaxLength = 2000;

    public const string DefaultCategory = "general";

    private const string Columns =
        "m.id, m.category, m.content, m.tags, m.origin, m.pinned, m.created_at, m.updated_at, m.expires_at, m.replaced_at, m.replaced_by, m.seen_at";

    private const string InsertSql =
        """
        INSERT INTO agent_memories (id, category, content, tags, origin, session_id, expires_at, created_at, updated_at, seen_at)
        VALUES ($id, $category, $content, $tags, $origin, $session, $expires, $now, $now, $seen);
        """;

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
    /// <remarks>
    /// A memory the user typed is seen from the start. Every other memory starts unseen, so that the
    /// Memory page can show the user what was written without them.
    /// </remarks>
    public Memory Add(
        string category,
        string content,
        MemoryOrigin origin,
        IReadOnlyList<string>? tags = null,
        string? sessionId = null,
        long? expiresAt = null)
    {
        var memory = Checked(category, content, origin, tags, expiresAt);
        database.Execute(InsertSql, InsertValues(memory, sessionId));
        return memory;
    }

    /// <summary>
    /// Stores a memory that takes the place of others, and marks each of those as replaced by it. Either
    /// all of that happens or none of it. Null when one of <paramref name="replaced"/> is no longer as
    /// given; nothing was written then.
    /// </summary>
    /// <param name="category">One of <see cref="Categories"/>; anything else becomes <see cref="DefaultCategory"/>.</param>
    /// <param name="content">The text that says what the replaced memories said.</param>
    /// <param name="origin">Who writes it.</param>
    /// <param name="tags">A few words to find it by.</param>
    /// <param name="replaced">The memories it replaces, as they were read when the replacement was planned.</param>
    /// <param name="expiresAt">When it stops being true, in Unix milliseconds.</param>
    /// <exception cref="MemoryRefusedException">The text or a tag may not be stored; the message says why. Nothing was written.</exception>
    /// <remarks>
    /// <para>
    /// The plan was made a while ago: a model was asked in between. A memory that was edited, pinned,
    /// replaced or deleted since, or whose time is up, is not the memory the plan was made for. Each one
    /// is therefore marked only while it still has the text and the time of its last change it was read
    /// with, is not pinned and is in use. When one of them is not, the whole replacement is taken back,
    /// the new memory with it: a new memory next to half of the old ones would say things twice.
    /// </para>
    /// <para>
    /// One transaction, which holds the write lock from its first statement, so nobody changes a row
    /// between the check and the mark. Nothing is deleted: <see cref="Restore"/> brings each old memory
    /// back until <see cref="PurgeReplaced"/> removes it.
    /// </para>
    /// </remarks>
    public Memory? AddReplacing(
        string category,
        string content,
        MemoryOrigin origin,
        IReadOnlyList<string>? tags,
        IReadOnlyList<Memory> replaced,
        long? expiresAt = null)
    {
        ArgumentNullException.ThrowIfNull(replaced);
        if (replaced.Count == 0)
        {
            throw new ArgumentException("A replacement must replace at least one memory.", nameof(replaced));
        }

        var memory = Checked(category, content, origin, tags, expiresAt);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        Run(connection, transaction, InsertSql, InsertValues(memory, sessionId: null));
        foreach (var old in replaced)
        {
            var marked = Run(
                connection,
                transaction,
                """
                UPDATE agent_memories SET replaced_at = $now, replaced_by = $by
                WHERE id = $id AND replaced_at IS NULL AND pinned = 0
                  AND updated_at = $updated AND content = $content
                  AND (expires_at IS NULL OR expires_at > $now);
                """,
                [("$id", old.Id), ("$by", memory.Id), ("$updated", old.UpdatedAt), ("$content", old.Content), ("$now", memory.CreatedAt)]);
            if (marked != 1)
            {
                transaction.Rollback();
                return null;
            }
        }

        transaction.Commit();
        return memory;
    }

    /// <summary>
    /// Changes a memory in use. False when there is no such memory, or another memory replaced it
    /// meanwhile; nothing was written then. A trigger drops its embedding, so that it is made again
    /// from the new text.
    /// </summary>
    /// <param name="id">The memory.</param>
    /// <param name="category">One of <see cref="Categories"/>; anything else becomes <see cref="DefaultCategory"/>.</param>
    /// <param name="content">The new text.</param>
    /// <param name="editor">Who changes it. There is no default: the caller says whether the text is the user's now.</param>
    /// <exception cref="MemoryRefusedException">The text may not be stored; the message says why.</exception>
    /// <remarks>
    /// <para>
    /// A memory the user edits becomes the user's: its origin is set to <see cref="MemoryOrigin.User"/>.
    /// The text is now what the user wrote, word for word, so the Memory page says "written by you"
    /// and a consolidation never replaces it. Only <see cref="MemoryEditor.User"/> does that. An edit
    /// the app makes keeps the origin: text the app wrote must not pass for the user's.
    /// </para>
    /// <para>
    /// A replaced memory is not changed. An edit that was typed before a merge and saved after it
    /// would land on a row that is out of use: the user would see it saved, and the agent would never
    /// read it.
    /// </para>
    /// </remarks>
    public bool Update(string id, string category, string content, MemoryEditor editor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        Guard(content);
        return database.Execute(
            """
            UPDATE agent_memories
            SET category = $category, content = $content, updated_at = $now, origin = coalesce($origin, origin)
            WHERE id = $id AND replaced_at IS NULL;
            """,
            ("$id", id),
            ("$category", Normalize(category)),
            ("$content", Cut(content)),
            ("$origin", editor == MemoryEditor.User ? MemoryWire.Name(MemoryOrigin.User) : null),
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
    /// Records that the user has seen memories on the Memory page: the given ones, or every memory when
    /// <paramref name="ids"/> is null. Returns how many were unseen until now.
    /// </summary>
    /// <remarks>
    /// The first time stays: a memory seen already is left as it is. The time of the last change is not
    /// touched either, because looking at a memory does not make it newer.
    /// </remarks>
    public int MarkSeen(IReadOnlyCollection<string>? ids = null)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        if (ids is null)
        {
            return database.Execute("UPDATE agent_memories SET seen_at = $now WHERE seen_at IS NULL;", ("$now", now));
        }

        if (ids.Count == 0)
        {
            return 0;
        }

        var parameters = ids.Select((id, index) => ($"$p{index}", (object?)id)).ToList();
        return database.Execute(
            $"UPDATE agent_memories SET seen_at = $now WHERE seen_at IS NULL AND id IN ({string.Join(", ", parameters.Select(parameter => parameter.Item1))});",
            [.. parameters, ("$now", now)]);
    }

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

    /// <summary>
    /// The memories in use that are not pinned, were written by one of <paramref name="origins"/> and
    /// are at most <paramref name="maxCharacters"/> long, the most recently changed first.
    /// </summary>
    /// <remarks>
    /// For a caller that may rewrite memories by itself. A pinned memory is never among them: the user
    /// said it must stay as it is. Which origins may be rewritten is the caller's decision, and it has
    /// to name them: there is no "all".
    /// </remarks>
    public IReadOnlyList<Memory> ListUnpinned(IReadOnlyCollection<MemoryOrigin> origins, int maxCharacters, int limit)
    {
        ArgumentNullException.ThrowIfNull(origins);
        if (origins.Count == 0)
        {
            return [];
        }

        var names = origins.Select((origin, index) => ($"$o{index}", (object?)MemoryWire.Name(origin))).ToList();
        return database.Query(
            $"""
             SELECT {Columns} FROM agent_memories AS m
             WHERE m.pinned = 0 AND m.replaced_at IS NULL
               AND (m.expires_at IS NULL OR m.expires_at > $now)
               AND length(m.content) <= $most
               AND m.origin IN ({string.Join(", ", names.Select(name => name.Item1))})
             ORDER BY m.updated_at DESC, m.seq DESC
             LIMIT $limit;
             """,
            Read,
            [.. names, ("$now", time.GetUtcNow().ToUnixTimeMilliseconds()), ("$most", maxCharacters), ("$limit", limit)]);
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

    private static (string Name, object? Value)[] InsertValues(Memory memory, string? sessionId) =>
    [
        ("$id", memory.Id),
        ("$category", memory.Category),
        ("$content", memory.Content),
        ("$tags", JsonText.List(memory.Tags)),
        ("$origin", MemoryWire.Name(memory.Origin)),
        ("$session", sessionId),
        ("$expires", memory.ExpiresAt),
        ("$now", memory.CreatedAt),
        ("$seen", memory.SeenAt),
    ];

    private static int Run(SqliteConnection connection, SqliteTransaction transaction, string sql, (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        DatabaseQueries.Bind(command, parameters);
        return command.ExecuteNonQuery();
    }

    /// <summary>A new memory that passed <see cref="MemoryGuard"/>, not stored yet.</summary>
    /// <exception cref="MemoryRefusedException">The text or a tag may not be stored.</exception>
    private Memory Checked(string category, string content, MemoryOrigin origin, IReadOnlyList<string>? tags, long? expiresAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        Guard(content);
        foreach (var tag in tags ?? [])
        {
            // A tag is searched and shown like the text, so it is held to the same rule.
            Guard(tag);
        }

        var now = time.GetUtcNow();
        return new Memory(
            Ids.NewId(now),
            Normalize(category),
            Cut(content),
            [.. tags ?? []],
            origin,
            Pinned: false,
            now.ToUnixTimeMilliseconds(),
            now.ToUnixTimeMilliseconds(),
            expiresAt,
            SeenAt: origin == MemoryOrigin.User ? now.ToUnixTimeMilliseconds() : null);
    }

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
        reader.Text(10),
        reader.Whole(11));
}
