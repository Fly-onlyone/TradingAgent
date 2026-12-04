-- Search of past conversations.
--
-- The chat history (agent_session_messages) had no index, so the agent could not find what was said in an
-- earlier conversation. This script adds:
--   * chat_search: one row for each message a person would read back (what the user wrote, and a reply
--     that is finished), kept in step with the messages by triggers;
--   * chat_search_fts: the full-text index over that text.
--
-- Nothing is added to agent_session_messages. A message has no integer key that stays the same, and
-- FTS5 needs one: the Admin page runs VACUUM, which renumbers the implicit rowid of a table that has
-- none. chat_search has its own key, seq, which VACUUM keeps because it is an INTEGER PRIMARY KEY.

CREATE TABLE chat_search (
    seq        INTEGER PRIMARY KEY,
    message_id TEXT NOT NULL UNIQUE REFERENCES agent_session_messages (id) ON DELETE CASCADE,
    -- Copied so that a session can be read and counted without a join. Messages never change session.
    session_id TEXT NOT NULL,
    role       TEXT NOT NULL CHECK (role IN ('user', 'assistant')),
    text       TEXT NOT NULL,
    timestamp  INTEGER NOT NULL
) STRICT;

CREATE INDEX ix_chat_search_session ON chat_search (session_id, timestamp);

CREATE VIRTUAL TABLE chat_search_fts USING fts5 (
    text,
    content = 'chat_search', content_rowid = 'seq', tokenize = 'unicode61 remove_diacritics 2'
);

CREATE TRIGGER chat_search_fts_insert AFTER INSERT ON chat_search BEGIN
    INSERT INTO chat_search_fts (rowid, text) VALUES (new.seq, new.text);
END;

CREATE TRIGGER chat_search_fts_update AFTER UPDATE OF text ON chat_search BEGIN
    INSERT INTO chat_search_fts (chat_search_fts, rowid, text) VALUES ('delete', old.seq, old.text);
    INSERT INTO chat_search_fts (rowid, text) VALUES (new.seq, new.text);
END;

-- Also what a deleted session takes with it: the session deletes its messages, a message deletes its
-- chat_search row, and this trigger drops the index entry.
CREATE TRIGGER chat_search_fts_delete AFTER DELETE ON chat_search BEGIN
    INSERT INTO chat_search_fts (chat_search_fts, rowid, text) VALUES ('delete', old.seq, old.text);
END;

------------------------------------------------------------------------------------------------------
-- Keeping chat_search in step with the messages
--
-- A message is searchable when its role is user or assistant, its reply is not still being written
-- ('running'), and its text is not blank. A reply starts empty and 'running', is rewritten while the
-- model streams, and ends 'complete', 'cancelled' or 'failed': it enters the index when it ends.
-- A message that stops qualifying (its text was blanked) leaves the index. Tabs and line breaks count
-- as blank, which SQLite's trim() does not know without being told.
------------------------------------------------------------------------------------------------------

CREATE TRIGGER agent_session_messages_chat_search_insert AFTER INSERT ON agent_session_messages
WHEN new.role IN ('user', 'assistant') AND new.status <> 'running'
     AND trim(new.content, ' ' || char(9) || char(10) || char(13)) <> ''
BEGIN
    INSERT INTO chat_search (message_id, session_id, role, text, timestamp)
    VALUES (new.id, new.session_id, new.role, new.content, new.timestamp)
    ON CONFLICT (message_id) DO UPDATE SET role = excluded.role, text = excluded.text, timestamp = excluded.timestamp;
END;

CREATE TRIGGER agent_session_messages_chat_search_update AFTER UPDATE OF content, role, status ON agent_session_messages
WHEN new.role IN ('user', 'assistant') AND new.status <> 'running'
     AND trim(new.content, ' ' || char(9) || char(10) || char(13)) <> ''
BEGIN
    INSERT INTO chat_search (message_id, session_id, role, text, timestamp)
    VALUES (new.id, new.session_id, new.role, new.content, new.timestamp)
    ON CONFLICT (message_id) DO UPDATE SET role = excluded.role, text = excluded.text, timestamp = excluded.timestamp;
END;

CREATE TRIGGER agent_session_messages_chat_search_remove AFTER UPDATE OF content, role, status ON agent_session_messages
WHEN NOT (new.role IN ('user', 'assistant') AND new.status <> 'running'
          AND trim(new.content, ' ' || char(9) || char(10) || char(13)) <> '')
BEGIN
    DELETE FROM chat_search WHERE message_id = new.id;
END;

-- What was said before this script. The triggers above exist by now, so the index fills itself.
INSERT INTO chat_search (message_id, session_id, role, text, timestamp)
SELECT id, session_id, role, content, timestamp
FROM agent_session_messages
WHERE role IN ('user', 'assistant') AND status <> 'running'
  AND trim(content, ' ' || char(9) || char(10) || char(13)) <> ''
ORDER BY timestamp, id;
