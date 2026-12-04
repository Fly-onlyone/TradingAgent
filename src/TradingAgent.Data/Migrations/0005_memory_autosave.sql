-- Automatic memory saving.
--
-- Until now a memory existed only when the agent called save_memory or the user typed one. From this
-- script on the app reads a chat that went quiet and saves what it holds about the user. This script adds:
--   * agent_memories.seen_at: when the user first saw a memory on the Memory page;
--   * agent_sessions.memory_saved_through: up to which message a chat was read for memories.
--
-- New columns only: no table is rebuilt.

------------------------------------------------------------------------------------------------------
-- Memories the user has not seen yet
------------------------------------------------------------------------------------------------------

-- NULL means the user has not seen the memory on the Memory page yet. A memory the user typed is seen
-- from the start; the repository sets that, not the table.
ALTER TABLE agent_memories ADD COLUMN seen_at INTEGER;

-- Everything stored before this script counts as seen: the user had the Memory page all along, and an
-- upgrade must not mark a whole collection as new.
UPDATE agent_memories SET seen_at = CAST(strftime('%s', 'now') AS INTEGER) * 1000;

------------------------------------------------------------------------------------------------------
-- How far a chat was read for memories
------------------------------------------------------------------------------------------------------

-- The cursor is the timestamp of the last message that was read, in Unix milliseconds; 0 means nothing
-- was read. "The messages after the cursor" are those with a larger timestamp.
--
-- Why the timestamp: agent_session_messages has no integer key that stays (its key is a text id, and
-- the Admin page's VACUUM renumbers the implicit rowid), and an id holds a time and random bytes, so
-- two ids of the same millisecond say nothing about order. The timestamp does: the repository gives
-- every message of a session a timestamp larger than the last one's, in the transaction that inserts
-- it, so no two messages of a session share one and the order of the timestamps is the order of the
-- messages. A reply keeps the timestamp it was started with, however long it takes to finish; that is
-- why a chat is never read while a reply is being written in it.
ALTER TABLE agent_sessions ADD COLUMN memory_saved_through INTEGER NOT NULL DEFAULT 0;

-- No chat is read on upgrade: what is there already counts as read. A year of old conversations sent
-- to the model at the first start would cost the user money they did not agree to spend.
UPDATE agent_sessions SET memory_saved_through = coalesce(
    (SELECT max(m.timestamp) FROM agent_session_messages AS m WHERE m.session_id = agent_sessions.id),
    0);
