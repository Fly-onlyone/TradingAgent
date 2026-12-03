-- Memory origin and search foundations.
--
-- Until now a memory or a strategy did not say who wrote it, and a session did not say what it was for.
-- Text that came from a web page could therefore not be told from text the user typed. This script adds:
--   * the purpose of a session, so a tool can ask "is this a run that reads strangers' text?";
--   * the origin of a memory and of a strategy, a pin on a memory, and a way to replace a memory
--     without losing it at once;
--   * tags and category in the memory full-text index;
--   * triggers that drop an embedding when the text it was made from changes;
--   * a table for the pieces of a long text. Nothing reads or writes it yet.
--
-- New columns only: no table is rebuilt. The old agent_memories.source column stays and is no longer read.

------------------------------------------------------------------------------------------------------
-- What a session is for
------------------------------------------------------------------------------------------------------

-- session_kind says what started a session; purpose says what it does. An import and a discovery run
-- read text written by strangers, which session_kind ('chat', 'task_run') cannot tell.
ALTER TABLE agent_sessions ADD COLUMN purpose TEXT NOT NULL DEFAULT 'chat'
    CHECK (purpose IN ('chat', 'task', 'discovery', 'import', 'memory', 'consolidation'));

UPDATE agent_sessions SET purpose = 'discovery'
WHERE id IN (SELECT explorer_session_id FROM strategy_discovery_cycles WHERE explorer_session_id IS NOT NULL);

UPDATE agent_sessions SET purpose = 'task' WHERE session_kind = 'task_run' AND purpose = 'chat';

-- The only mark an import left on its session is the title the Strategies page gave it.
UPDATE agent_sessions SET purpose = 'import' WHERE title = 'Import a strategy' AND purpose = 'chat';

------------------------------------------------------------------------------------------------------
-- Who wrote a memory; pinned and replaced memories
------------------------------------------------------------------------------------------------------

ALTER TABLE agent_memories ADD COLUMN origin TEXT NOT NULL DEFAULT 'agent_chat'
    CHECK (origin IN ('user', 'agent_chat', 'trade', 'auto', 'provider', 'task', 'consolidation'));
ALTER TABLE agent_memories ADD COLUMN pinned INTEGER NOT NULL DEFAULT 0 CHECK (pinned IN (0, 1));
-- A replaced memory is kept for a while, so that a wrong replacement can be taken back.
-- replaced_by is the id of the memory that took its place; it may be gone by now.
ALTER TABLE agent_memories ADD COLUMN replaced_at INTEGER;
ALTER TABLE agent_memories ADD COLUMN replaced_by TEXT;

CREATE INDEX ix_agent_memories_replaced ON agent_memories (replaced_at) WHERE replaced_at IS NOT NULL;

-- The old "source" column said "conversation" or "task". A task memory stays a task memory, also when
-- its session was deleted. The Memory page wrote without a session, so a conversation memory without
-- one is the user's. Each statement overrules the one before it.
UPDATE agent_memories SET origin = 'task' WHERE source = 'task';
UPDATE agent_memories SET origin = 'user' WHERE session_id IS NULL AND source = 'conversation';
UPDATE agent_memories SET origin = 'task'
WHERE session_id IN (SELECT id FROM agent_sessions WHERE purpose IN ('task', 'discovery', 'import'));

------------------------------------------------------------------------------------------------------
-- Who wrote a strategy
------------------------------------------------------------------------------------------------------

ALTER TABLE strategy_knowledge ADD COLUMN origin TEXT NOT NULL DEFAULT 'user'
    CHECK (origin IN ('user', 'agent_chat', 'import', 'discovery'));

-- Each statement overrules the one before it: a session, then what the session was for.
UPDATE strategy_knowledge SET origin = 'agent_chat' WHERE source_session_id IS NOT NULL;
UPDATE strategy_knowledge SET origin = 'import'
WHERE source_session_id IN (SELECT id FROM agent_sessions WHERE purpose = 'import');
UPDATE strategy_knowledge SET origin = 'discovery'
WHERE id IN (SELECT knowledge_id FROM strategies WHERE auto_discovered = 1 AND knowledge_id IS NOT NULL)
   OR source_session_id IN (SELECT id FROM agent_sessions WHERE purpose = 'discovery');

------------------------------------------------------------------------------------------------------
-- Pieces of a long text
--
-- One embedding per item is too coarse for a long text. A piece has its own words and, once embedded,
-- its own vector. "kind" and "item_id" name the item as in "vectors". "source_hash" covers the text of
-- the whole item, so pieces made from an older text can be told. embedder, dim and data are empty
-- until the piece is embedded.
------------------------------------------------------------------------------------------------------

CREATE TABLE search_chunks (
    seq         INTEGER PRIMARY KEY,
    kind        TEXT NOT NULL CHECK (kind IN ('strategy_knowledge')),
    item_id     TEXT NOT NULL,
    position    INTEGER NOT NULL,
    text        TEXT NOT NULL,
    source_hash TEXT NOT NULL,
    embedder    TEXT,
    dim         INTEGER,
    data        BLOB, -- little-endian float32, dim * 4 bytes, L2-normalized
    UNIQUE (kind, item_id, position)
) STRICT;

CREATE VIRTUAL TABLE search_chunks_fts USING fts5 (
    text,
    content = 'search_chunks', content_rowid = 'seq', tokenize = 'unicode61 remove_diacritics 2'
);

CREATE TRIGGER search_chunks_fts_insert AFTER INSERT ON search_chunks BEGIN
    INSERT INTO search_chunks_fts (rowid, text) VALUES (new.seq, new.text);
END;

CREATE TRIGGER search_chunks_fts_update AFTER UPDATE OF text ON search_chunks BEGIN
    INSERT INTO search_chunks_fts (search_chunks_fts, rowid, text) VALUES ('delete', old.seq, old.text);
    INSERT INTO search_chunks_fts (rowid, text) VALUES (new.seq, new.text);
END;

CREATE TRIGGER search_chunks_fts_delete AFTER DELETE ON search_chunks BEGIN
    INSERT INTO search_chunks_fts (search_chunks_fts, rowid, text) VALUES ('delete', old.seq, old.text);
END;

CREATE TRIGGER strategy_knowledge_chunks_delete AFTER DELETE ON strategy_knowledge BEGIN
    DELETE FROM search_chunks WHERE kind = 'strategy_knowledge' AND item_id = old.id;
END;

------------------------------------------------------------------------------------------------------
-- Memory full-text index: tags and category too
--
-- A memory tagged "SOL" whose text never says SOL was not found by "SOL". An FTS5 table cannot gain a
-- column, so the index is dropped, made again and filled from the table.
------------------------------------------------------------------------------------------------------

DROP TRIGGER agent_memories_fts_insert;
DROP TRIGGER agent_memories_fts_update;
DROP TRIGGER agent_memories_fts_delete;
DROP TABLE agent_memories_fts;

CREATE VIRTUAL TABLE agent_memories_fts USING fts5 (
    content, tags, category,
    content = 'agent_memories', content_rowid = 'seq', tokenize = 'unicode61 remove_diacritics 2'
);

CREATE TRIGGER agent_memories_fts_insert AFTER INSERT ON agent_memories BEGIN
    INSERT INTO agent_memories_fts (rowid, content, tags, category) VALUES (new.seq, new.content, new.tags, new.category);
END;

CREATE TRIGGER agent_memories_fts_update AFTER UPDATE OF content, tags, category ON agent_memories BEGIN
    INSERT INTO agent_memories_fts (agent_memories_fts, rowid, content, tags, category) VALUES ('delete', old.seq, old.content, old.tags, old.category);
    INSERT INTO agent_memories_fts (rowid, content, tags, category) VALUES (new.seq, new.content, new.tags, new.category);
END;

CREATE TRIGGER agent_memories_fts_delete AFTER DELETE ON agent_memories BEGIN
    INSERT INTO agent_memories_fts (agent_memories_fts, rowid, content, tags, category) VALUES ('delete', old.seq, old.content, old.tags, old.category);
    DELETE FROM vectors WHERE kind = 'agent_memory' AND item_id = old.id;
END;

INSERT INTO agent_memories_fts (agent_memories_fts) VALUES ('rebuild');

------------------------------------------------------------------------------------------------------
-- Stale embeddings
--
-- An embedding stands for the text it was made from. Until now only the code that changed a memory
-- dropped its vector, and a change made anywhere else left a vector that answered for the old text.
-- The triggers watch the columns the full-text index of the kind reads. An update that writes the same
-- text again keeps the vector: making it again costs a call to the embedding provider.
------------------------------------------------------------------------------------------------------

CREATE TRIGGER strategy_knowledge_text_changed AFTER UPDATE OF name, description ON strategy_knowledge
WHEN old.name IS NOT new.name OR old.description IS NOT new.description
BEGIN
    DELETE FROM vectors WHERE kind = 'strategy_knowledge' AND item_id = old.id;
    DELETE FROM search_chunks WHERE kind = 'strategy_knowledge' AND item_id = old.id;
END;

CREATE TRIGGER trade_lessons_text_changed AFTER UPDATE OF lesson_summary ON trade_lessons
WHEN old.lesson_summary IS NOT new.lesson_summary
BEGIN
    DELETE FROM vectors WHERE kind = 'trade_lesson' AND item_id = old.id;
    DELETE FROM search_chunks WHERE kind = 'trade_lesson' AND item_id = old.id;
END;

CREATE TRIGGER trading_patterns_text_changed AFTER UPDATE OF pattern_name, description ON trading_patterns
WHEN old.pattern_name IS NOT new.pattern_name OR old.description IS NOT new.description
BEGIN
    DELETE FROM vectors WHERE kind = 'trading_pattern' AND item_id = old.id;
    DELETE FROM search_chunks WHERE kind = 'trading_pattern' AND item_id = old.id;
END;

CREATE TRIGGER news_articles_text_changed AFTER UPDATE OF title, summary ON news_articles
WHEN old.title IS NOT new.title OR old.summary IS NOT new.summary
BEGIN
    DELETE FROM vectors WHERE kind = 'news_article' AND item_id = old.id;
    DELETE FROM search_chunks WHERE kind = 'news_article' AND item_id = old.id;
END;

CREATE TRIGGER agent_memories_text_changed AFTER UPDATE OF content, tags, category ON agent_memories
WHEN old.content IS NOT new.content OR old.tags IS NOT new.tags OR old.category IS NOT new.category
BEGIN
    DELETE FROM vectors WHERE kind = 'agent_memory' AND item_id = old.id;
    DELETE FROM search_chunks WHERE kind = 'agent_memory' AND item_id = old.id;
END;
