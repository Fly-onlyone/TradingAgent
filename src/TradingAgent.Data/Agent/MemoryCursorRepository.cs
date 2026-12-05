using Microsoft.Data.Sqlite;
using TradingAgent.Core.Agent;

namespace TradingAgent.Data.Agent;

/// <summary>A chat as automatic memory saving sees it.</summary>
/// <param name="SessionId">The chat.</param>
/// <param name="Title">Its title; empty when it has none.</param>
/// <param name="Cursor">The timestamp of the last message read for memories; 0 when none was.</param>
/// <param name="LastMessageAt">When its last message was started, in Unix milliseconds.</param>
/// <param name="ReplyRunning">True while a reply is being written in it.</param>
public sealed record ChatToRead(string SessionId, string Title, long Cursor, long LastMessageAt, bool ReplyRunning);

/// <summary>
/// Which chats have something new to read for memories, what that is, and how far each was read
/// (<c>agent_sessions.memory_saved_through</c>).
/// </summary>
/// <remarks>
/// <para>
/// Only sessions of purpose <c>chat</c> are ever returned. An import's chat, a task run and a discovery
/// hold text written by strangers, and a memory written by the app itself is trusted. The check is in
/// every query, not in the caller: a new caller cannot forget it.
/// </para>
/// <para>
/// What is read comes from <c>chat_search</c>: the finished messages of the user and of the assistant
/// with text in them, as the chat shows them. It holds no tool result and nothing of the model's own
/// transcript, so neither can reach a memory this way.
/// </para>
/// </remarks>
public sealed class MemoryCursorRepository(Database database)
{
    private const string ChatColumns =
        """
        s.id, coalesce(s.title, ''), s.memory_saved_through, coalesce(s.last_message_at, s.started_at),
        EXISTS (SELECT 1 FROM agent_session_messages AS r WHERE r.session_id = s.id AND r.status = 'running')
        """;

    /// <summary>
    /// The chats that hold a message the user typed after their cursor, the one that has waited longest first.
    /// </summary>
    public IReadOnlyList<ChatToRead> Unread() =>
        database.Query(
            $"""
             SELECT {ChatColumns} FROM agent_sessions AS s
             WHERE s.purpose = 'chat'
               AND EXISTS (
                   SELECT 1 FROM chat_search AS c
                   WHERE c.session_id = s.id AND c.role = 'user' AND c.timestamp > s.memory_saved_through)
             ORDER BY coalesce(s.last_message_at, s.started_at), s.id;
             """,
            ReadChat);

    /// <summary>One chat, whether it has something new or not. Null when there is no such session or it is not a chat.</summary>
    public ChatToRead? Find(string sessionId) =>
        database.First(
            $"SELECT {ChatColumns} FROM agent_sessions AS s WHERE s.id = $session AND s.purpose = 'chat';",
            ReadChat,
            ("$session", sessionId));

    /// <summary>
    /// The newest <paramref name="limit"/> messages of a chat after <paramref name="cursor"/>, oldest
    /// first. Empty when the session is not a chat.
    /// </summary>
    /// <param name="sessionId">The chat.</param>
    /// <param name="cursor">A message timestamp; 0 reads from the start.</param>
    /// <param name="limit">The most messages to return.</param>
    public IReadOnlyList<ChatLine> After(string sessionId, long cursor, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var newest = database.Query(
            """
            SELECT c.message_id, c.role, c.timestamp, c.text FROM chat_search AS c
            JOIN agent_sessions AS s ON s.id = c.session_id
            WHERE c.session_id = $session AND s.purpose = 'chat' AND c.timestamp > $cursor
            ORDER BY c.timestamp DESC, c.message_id DESC
            LIMIT $limit;
            """,
            reader => new ChatLine(
                reader.GetString(0),
                AgentWire.ParseMessageRole(reader.GetString(1)),
                reader.GetInt64(2),
                reader.GetString(3)),
            ("$session", sessionId),
            ("$cursor", cursor),
            ("$limit", limit));
        newest.Reverse();
        return newest;
    }

    /// <summary>
    /// Moves a chat's cursor to <paramref name="through"/>, the timestamp of the last message read. It
    /// never moves back. False when there is no such session or the cursor was there already.
    /// </summary>
    public bool Advance(string sessionId, long through) =>
        database.Execute(
            "UPDATE agent_sessions SET memory_saved_through = $through WHERE id = $session AND memory_saved_through < $through;",
            ("$session", sessionId),
            ("$through", through)) > 0;

    /// <summary>
    /// Moves the cursor of every chat to its newest message, so that nothing said until now is ever
    /// read for memories. Returns how many cursors moved.
    /// </summary>
    /// <remarks>
    /// For the time automatic saving is switched off. The newest message counts also while it is a
    /// reply that is still being written: it answers what was said while saving was off, and it keeps
    /// the time it was started at, so it ends at the cursor and not after it. A cursor never moves back.
    /// </remarks>
    public int SkipUnread() =>
        database.Execute(
            """
            UPDATE agent_sessions
            SET memory_saved_through = (SELECT max(m.timestamp) FROM agent_session_messages AS m WHERE m.session_id = agent_sessions.id)
            WHERE purpose = 'chat'
              AND memory_saved_through < (SELECT max(m.timestamp) FROM agent_session_messages AS m WHERE m.session_id = agent_sessions.id);
            """);

    /// <summary>
    /// Deletes the hidden sessions that runs of one kind left behind when the app stopped in the middle
    /// of one. Returns how many.
    /// </summary>
    /// <param name="purpose">
    /// <see cref="SessionPurpose.Memory"/> or <see cref="SessionPurpose.Consolidation"/>. Any other
    /// purpose is refused: its sessions are the user's to keep.
    /// </param>
    /// <remarks>
    /// Such a session holds a copy of part of a chat or of the memories, and no screen shows it, so
    /// nobody else would ever remove it. Call it only while no run of that kind is going on.
    /// </remarks>
    public int DeleteLeftoverRuns(SessionPurpose purpose)
    {
        if (purpose is not (SessionPurpose.Memory or SessionPurpose.Consolidation))
        {
            throw new ArgumentOutOfRangeException(nameof(purpose), purpose, "Only the hidden runs of memory saving and consolidation are leftovers.");
        }

        return database.Execute("DELETE FROM agent_sessions WHERE purpose = $purpose;", ("$purpose", AgentWire.Name(purpose)));
    }

    private static ChatToRead ReadChat(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetInt64(2),
        reader.GetInt64(3),
        reader.GetInt64(4) != 0);
}
