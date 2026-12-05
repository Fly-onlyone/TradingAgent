using TradingAgent.Core.Agent;

namespace TradingAgent.Data.Agent;

/// <summary>The best match of one conversation for a search.</summary>
/// <param name="SessionId">The conversation.</param>
/// <param name="Title">Its title; empty when it has none.</param>
/// <param name="Purpose">Chat or task: no other purpose is ever returned.</param>
/// <param name="LastActivity">When the conversation last had a message, in Unix milliseconds.</param>
/// <param name="MessageId">The message that matched best.</param>
/// <param name="Role">Who wrote that message.</param>
/// <param name="Timestamp">When that message was written, in Unix milliseconds.</param>
/// <param name="Snippet">A few words around the match.</param>
/// <param name="MatchingMessages">How many messages of the conversation match.</param>
public sealed record ChatHit(
    string SessionId,
    string Title,
    SessionPurpose Purpose,
    long LastActivity,
    string MessageId,
    MessageRole Role,
    long Timestamp,
    string Snippet,
    int MatchingMessages);

/// <summary>One message of a conversation as a person read it.</summary>
public sealed record ChatLine(string MessageId, MessageRole Role, long Timestamp, string Text);

/// <summary>A run of messages of one conversation.</summary>
/// <param name="SessionId">The conversation.</param>
/// <param name="Title">Its title; empty when it has none.</param>
/// <param name="Purpose">Chat or task.</param>
/// <param name="Messages">The messages, oldest first.</param>
/// <param name="HasEarlier">True when the conversation has messages before the first one returned.</param>
/// <param name="HasLater">True when it has messages after the last one returned.</param>
public sealed record ChatWindow(
    string SessionId,
    string Title,
    SessionPurpose Purpose,
    IReadOnlyList<ChatLine> Messages,
    bool HasEarlier,
    bool HasLater);

/// <summary>Searches and reads what was said in earlier conversations.</summary>
/// <remarks>
/// Only sessions of purpose chat and task are visible. A discovery or an import holds text written by
/// strangers (web pages), so it is never handed back as "what was said". A memory or consolidation
/// session is the app talking to itself. The check is in every query, not in the caller: a new caller
/// cannot forget it.
/// </remarks>
public sealed class ChatSearchRepository(Database database)
{
    /// <summary>Most conversations one search returns.</summary>
    public const int MaxHits = 20;

    /// <summary>Most messages one read returns.</summary>
    public const int MaxMessages = 100;

    private const string Readable = "s.purpose IN ('chat', 'task')";

    /// <summary>
    /// Finds conversations that mention the words of <paramref name="query"/>. Chats come before task
    /// runs, each by how well they match; a conversation appears once, with its best message and the
    /// number of messages that match, so one long chat cannot fill the list.
    /// </summary>
    /// <param name="query">Typed by a person or a model; it reaches the index only through <see cref="FtsQuery"/>.</param>
    /// <param name="limit">How many conversations, 1 to <see cref="MaxHits"/>.</param>
    /// <param name="excludeSessionId">A conversation to leave out, normally the one being held now.</param>
    public IReadOnlyList<ChatHit> Search(string? query, int limit, string? excludeSessionId = null)
    {
        if (FtsQuery.From(query) is not { } match)
        {
            return [];
        }

        // One row per conversation. The scores are worked out first, in a table of their own: bm25() works
        // only on the rows of the match itself, not inside an aggregate. SQLite then fills the plain
        // columns of an aggregate query that uses MIN() from the row that has the minimum, so the message
        // columns belong to the best message (bm25 is lowest for the best match). The snippet is read in
        // a second step, for the same reason.
        var best = database.Query(
            $"""
            WITH matches AS MATERIALIZED (
                SELECT cs.session_id AS session_id, cs.seq AS seq, cs.message_id AS message_id, cs.role AS role,
                       cs.timestamp AS timestamp, bm25(chat_search_fts) AS score
                FROM chat_search_fts
                JOIN chat_search cs ON cs.seq = chat_search_fts.rowid
                WHERE chat_search_fts MATCH $match AND cs.session_id <> $exclude
            )
            SELECT m.session_id, COALESCE(s.title, ''), s.purpose, COALESCE(s.last_message_at, s.started_at),
                   m.seq, m.message_id, m.role, m.timestamp, MIN(m.score) AS score, COUNT(*) AS matches
            FROM matches m
            JOIN agent_sessions s ON s.id = m.session_id
            WHERE {Readable}
            GROUP BY m.session_id
            ORDER BY CASE s.purpose WHEN 'chat' THEN 0 ELSE 1 END, score, m.session_id
            LIMIT $limit;
            """,
            reader => (
                SessionId: reader.GetString(0),
                Title: reader.GetString(1),
                Purpose: AgentWire.ParseSessionPurpose(reader.GetString(2)),
                LastActivity: reader.GetInt64(3),
                Seq: reader.GetInt64(4),
                MessageId: reader.GetString(5),
                Role: AgentWire.ParseMessageRole(reader.GetString(6)),
                Timestamp: reader.GetInt64(7),
                Matches: reader.GetInt32(9)),
            ("$match", match),
            ("$exclude", excludeSessionId ?? string.Empty),
            ("$limit", Math.Clamp(limit, 1, MaxHits)));

        return [.. best.Select(row => new ChatHit(
            row.SessionId,
            row.Title,
            row.Purpose,
            row.LastActivity,
            row.MessageId,
            row.Role,
            row.Timestamp,
            Snippet(match, row.Seq),
            row.Matches))];
    }

    /// <summary>
    /// The newest messages of one conversation, oldest first. Null when there is no such conversation or
    /// it is not a chat or a task run.
    /// </summary>
    /// <param name="sessionId">The conversation.</param>
    /// <param name="limit">How many messages, 1 to <see cref="MaxMessages"/>.</param>
    public ChatWindow? ReadSession(string sessionId, int limit)
    {
        if (Header(sessionId) is not { } header)
        {
            return null;
        }

        var size = Math.Clamp(limit, 1, MaxMessages);
        var newest = Lines(
            "session_id = $session ORDER BY timestamp DESC, message_id DESC LIMIT $limit",
            ("$session", sessionId),
            ("$limit", size + 1));
        var hasEarlier = newest.Count > size;
        newest = [.. newest.Take(size)];
        newest.Reverse();
        return new ChatWindow(sessionId, header.Title, header.Purpose, newest, hasEarlier, HasLater: false);
    }

    /// <summary>
    /// The messages around one message of a conversation, oldest first, with the message itself. Null when
    /// the conversation is not a chat or a task run, or the message is not in it.
    /// </summary>
    /// <param name="sessionId">The conversation.</param>
    /// <param name="messageId">The message to read around.</param>
    /// <param name="before">How many messages before it, 0 to <see cref="MaxMessages"/>.</param>
    /// <param name="after">How many messages after it, 0 to <see cref="MaxMessages"/>.</param>
    public ChatWindow? ReadAround(string sessionId, string messageId, int before, int after)
    {
        if (Header(sessionId) is not { } header)
        {
            return null;
        }

        var anchor = Lines("session_id = $session AND message_id = $message", ("$session", sessionId), ("$message", messageId));
        if (anchor.Count == 0)
        {
            return null;
        }

        var wantedBefore = Math.Clamp(before, 0, MaxMessages);
        var wantedAfter = Math.Clamp(after, 0, MaxMessages);
        var earlier = Lines(
            "session_id = $session AND (timestamp, message_id) < ($time, $message) ORDER BY timestamp DESC, message_id DESC LIMIT $limit",
            ("$session", sessionId),
            ("$time", anchor[0].Timestamp),
            ("$message", messageId),
            ("$limit", wantedBefore + 1));
        var later = Lines(
            "session_id = $session AND (timestamp, message_id) > ($time, $message) ORDER BY timestamp, message_id LIMIT $limit",
            ("$session", sessionId),
            ("$time", anchor[0].Timestamp),
            ("$message", messageId),
            ("$limit", wantedAfter + 1));

        var hasEarlier = earlier.Count > wantedBefore;
        var hasLater = later.Count > wantedAfter;
        List<ChatLine> lines = [.. earlier.Take(wantedBefore).Reverse(), anchor[0], .. later.Take(wantedAfter)];
        return new ChatWindow(sessionId, header.Title, header.Purpose, lines, hasEarlier, hasLater);
    }

    private string Snippet(string match, long seq) =>
        database.First(
            "SELECT snippet(chat_search_fts, 0, '', '', '...', 24) FROM chat_search_fts WHERE chat_search_fts MATCH $match AND rowid = $seq;",
            reader => reader.GetString(0),
            ("$match", match),
            ("$seq", seq)) ?? string.Empty;

    private (string Title, SessionPurpose Purpose)? Header(string sessionId)
    {
        var rows = database.Query(
            $"SELECT COALESCE(s.title, ''), s.purpose FROM agent_sessions s WHERE s.id = $session AND {Readable};",
            reader => (Title: reader.GetString(0), Purpose: AgentWire.ParseSessionPurpose(reader.GetString(1))),
            ("$session", sessionId));
        return rows.Count == 0 ? null : rows[0];
    }

    private List<ChatLine> Lines(string clause, params (string Name, object? Value)[] parameters) =>
        database.Query(
            $"SELECT message_id, role, timestamp, text FROM chat_search WHERE {clause};",
            reader => new ChatLine(
                reader.GetString(0),
                AgentWire.ParseMessageRole(reader.GetString(1)),
                reader.GetInt64(2),
                reader.GetString(3)),
            parameters);
}
