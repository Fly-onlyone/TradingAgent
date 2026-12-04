---
tags: [desktop, data]
---

# SQLite Schema Conventions

> One SQLite file replaces 25 MongoDB collections. The schema is created by the numbered scripts in
> `src/TradingAgent.Data/Migrations/`: `0001_initial.sql` (everything), `0002_agent_core.sql`
> (run state of replies and tool calls, the provider transcript),
> `0003_memory_origin_and_search.sql` (who wrote what, and the search changes below),
> `0004_chat_search.sql` (the search index of past conversations), `0005_memory_autosave.sql`
> (two columns for automatic memory saving) and `0006_memory_provider.sql` (the ledger of the local
> memory service).

## Conventions

| Thing | Rule |
|---|---|
| Ids | `TEXT`, 24 lowercase hex characters (4-byte time + 8 random bytes), from `Ids` in Core |
| Times | `INTEGER`, Unix milliseconds, UTC |
| Booleans | `INTEGER` 0 or 1 |
| Enums | `TEXT` with a `CHECK` listing every value |
| JSON | `TEXT` with `CHECK (json_valid(...))`, for free-form objects and small lists |
| Tables | `STRICT`; foreign keys declared (`ON DELETE CASCADE` for owned rows, `SET NULL` for references) |
| Owner | None. There is one local user: no table has a `user_id` |

The id width is part of a contract: OKX client order ids are `s<24hex-session>-<4hex-nonce>`.

## Tables

- **Infrastructure**: `settings`, `secrets`, `meta`, `logs`, `vectors`, `search_chunks`.
- **Agent**: `agent_sessions`, `agent_session_messages`, `agent_tool_calls`, `agent_transcript`,
  `chat_search`, `agent_tasks`, `agent_decisions`, `agent_memories`, `notifications`.
- **Trading**: `orders`, `strategies`, `strategy_knowledge`, `strategy_discovery_cycles`,
  `trade_lessons`, `trading_patterns`.
- **News**: `news_sources`, `news_articles`, `news_article_assets`, `credibility_events`.

`agent_tool_calls` is a child table of a message, so the order mirror can update one tool-call
bubble by `tool_use_id` instead of rewriting a JSON array.

**Two kinds of history.** `agent_session_messages` and `agent_tool_calls` are what a chat screen
shows: one assistant message per run, with a `status` (`running`, `complete`, `cancelled`,
`failed`), and its tool calls with their own (`running`, `succeeded`, `failed`, `denied`).
`agent_transcript` is what is sent back to the model: the provider's own JSON items, append-only and
never rebuilt from the display tables, because providers require earlier items to come back
unchanged. Work that was `running` when the app stopped is marked `failed` at the next start
(`AgentStartupReconciler`).

## Who wrote what

Text that came from a web page must stay distinguishable from text the user typed, also after the
session it was written in is deleted. Three columns say it:

| Column | Values | Says |
|---|---|---|
| `agent_sessions.purpose` | `chat`, `task`, `discovery`, `import`, `memory`, `consolidation` | what the session does. `session_kind` only says what started it: an import is a `chat`, a discovery is a `task_run` |
| `agent_memories.origin` | `user`, `agent_chat`, `trade`, `auto`, `provider`, `task`, `consolidation` | who wrote the memory |
| `strategy_knowledge.origin` | `user`, `agent_chat`, `import`, `discovery` | who wrote the strategy |

- The purpose is set when the session is created and never changed. `save_memory` decides by it:
  a discovery or an import cannot write a memory.
- A memory also has `pinned` (the user said it must stay) and `replaced_at` / `replaced_by`: a
  replaced memory is out of every list and search, can be restored, and is deleted 30 days later.
- `agent_memories.source` is the older, coarser column. It stays in the table and is not read.
- Rows from before script 3 were filled in from what was known: the discovery cycles, the session
  kind, the title "Import a strategy", `strategies.auto_discovered`. A memory without a session
  counts as the user's, which is also what a memory becomes when its session is deleted.

## Automatic memory saving

Two columns, added by script 5 ([[Knowledge and Search]]):

| Column | Says |
|---|---|
| `agent_memories.seen_at` | when the user first saw the memory on the Memory page; empty until then. A memory of origin `user` is seen from the start (`MemoryRepository.Add`); `MarkSeen` sets the rest |
| `agent_sessions.memory_saved_through` | up to which message the chat was read for memories: the `timestamp` of the last message read, 0 for none |

- **The cursor is a message timestamp** because a message has no other column that orders it.
  Its key is a text id, the implicit rowid does not survive `VACUUM`, and two ids of the same
  millisecond say nothing about order. `SessionMessageRepository.Append` gives every message of a
  session a timestamp larger than the last one's, so "after the cursor" is `timestamp > cursor`,
  exactly.
- A reply keeps the timestamp it was started with. That is why a chat is not read while a reply is
  being written in it: the cursor could pass a reply that has no text yet.
- The cursor never moves back (`MemoryCursorRepository.Advance`).
- Script 5 marked every stored memory as seen and set every cursor to the session's last message:
  no chat from before the upgrade is read.

## Search

- **Keyword search**: five external-content FTS5 tables (`strategy_knowledge_fts`,
  `trade_lessons_fts`, `trading_patterns_fts`, `news_articles_fts`, `agent_memories_fts`) kept in
  step by insert, update and delete triggers. Their source tables have an `INTEGER PRIMARY KEY seq`
  next to `id`, because FTS5 needs a stable integer row id. The memory index reads `content`, `tags`
  and `category`, so a memory is found by a tag its text never says.
- **Vector search**: `vectors` holds one embedding per item as a BLOB (little-endian float32,
  L2-normalized), keyed by `(kind, item_id)`, with the embedder name and a hash so a model change is
  detected. Search is a brute-force scan.
- **Stale vectors**: a `<table>_text_changed` trigger on each of the five tables deletes the item's
  vector when a column its full-text index reads gets a different value; a delete trigger does the
  same when the item goes. No repository has to remember it. Writing the same text again keeps the
  vector.
- **Pieces of a long text**: `search_chunks` (`kind`, `item_id`, `position`, `text`, `source_hash`,
  and `embedder` / `dim` / `data` once embedded) with its own index `search_chunks_fts`. Only
  `strategy_knowledge` is a kind so far. The pieces of a strategy go when its name or description
  changes or it is deleted. `EmbeddingIndexer` writes them and `KnowledgeSearch` reads them; see
  [[Knowledge and Search]].

- **Past conversations**: `chat_search` has one row for each message of role `user` or `assistant`
  whose reply is not `running` and whose text is not blank, with its own `seq` key, the `message_id`
  (unique, `ON DELETE CASCADE`), a copy of `session_id`, `role`, `text` and `timestamp`, and an index
  on `(session_id, timestamp)`. `chat_search_fts` indexes `text`. The table exists because a message
  has no integer key that stays: `agent_session_messages` is keyed by a text id, and the Admin page's
  `VACUUM` renumbers the implicit rowid of such a table, which would leave the FTS5 index pointing at
  other messages. Three triggers on `agent_session_messages` keep it in step: one adds a message
  that qualifies, one updates it when `content`, `role` or `status` change (a reply enters when it
  ends), one removes it when it stops qualifying (the text became blank). A deleted session takes its
  messages, their `chat_search` rows and their index entries with it, one cascade after the other.
  Script 4 filled the table from the messages that were there. The agent reads it through
  `ChatSearchRepository`; see [[Knowledge and Search]].

## The ledger of the memory service

One table, added by script 6 ([[Memory Service Sidecar]]): `memory_provider_items`, keyed by
`(provider, kind, item_id)`. For each item of the app that was copied into the local memory service it
holds the service's ids (`provider_ids`, a JSON list), a `hash` of what was sent (text, origin, trust;
empty while the stored ids are not confirmed as the item's present text, so the item counts as changed)
and `synced_at`. `kind` is one of the names of the `vectors` table. There is deliberately no foreign key
to the item: the row must outlive a deleted item, or the service could never be told to remove its copy.
Deleting a kind of data on the Admin page leaves its ledger rows; the feeder reads them as removals.

## Migrations

- Scripts are embedded resources named `NNNN_name.sql`. `MigrationRunner` applies them in order,
  each in its own transaction together with its version, stored in `PRAGMA user_version`.
- A failing script leaves the version unchanged.
- `Database` opens connections with WAL, foreign keys on, `synchronous = NORMAL`, and refuses to
  start if SQLite was built without FTS5.

## Gotchas

- **Never edit a migration that has shipped.** Add the next numbered script.
- SQLite has no TTL indexes. Expiry is done by `RetentionService`: old log rows, sessions past the
  user's retention period, memories past `expires_at`, memories replaced more than 30 days ago.
- An FTS5 table cannot gain a column. To index one more, drop the table and its triggers, create
  them again and run `INSERT INTO <fts> (<fts>) VALUES ('rebuild')`, as script 3 does for memories.
- `ExecuteNonQuery` on a command with two statements returns the sum of both counts. Use two
  commands when the count of one matters.
- Repositories exist only for what the skeleton uses (`settings`, `secrets`, `logs`). Each feature
  slice adds the repositories for its tables. Data access is hand-written ADO.NET
  (`Microsoft.Data.Sqlite`): no EF Core, no Dapper, because of Native AOT.

## See also

- [[_index]]
- [[Desktop Data Folder]]
- [[Native Rewrite Decisions]]
