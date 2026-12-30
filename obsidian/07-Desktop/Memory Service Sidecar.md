---
tags: [desktop, agent, memory, mem0]
---

# Memory Service Sidecar

> The local memory service is a Node program, the memory kit (Mem0 open source), that the app runs
> as a child process. It keeps what the agent learns about the user from chats as facts, and may
> hold a copy of the app's own items. It runs on this computer only and is off until the user
> switches it on. Code: `src/TradingAgent.Agent/Memory/Mem0/`, `src/TradingAgent.Agent/Memory/ProviderFeeder.cs`
> and `build/memory-kit/`.

## What it is for

- **Facts from chats.** After a chat turn ends, the kit's chat model picks out what the user said
  about themselves and stores it as a fact. The app then checks each fact and trusts it or deletes
  it (below). Without a chat model there are no facts.
- **A copy of the app's items (optional).** Memories, strategies, trade lessons, patterns and the
  newest news can be copied into the service word for word. The app's own search already finds these.
  Measured with a local embedding model, the copy found nothing more and doubles the embedding work
  (see Measured). It is on by default (`memory.provider_mirror`) and has its own switch.

The app's own memory stays the truth and keeps working with the service off. `Mem0Service` is the
outside provider of `MemoryManager`; the built-in provider is always asked too. See
[[Knowledge and Search]] for how the two are merged.

## Switching it on

On the Knowledge page, the card "Memory service" under "Search by meaning" ([[App Pages]]).

| Setting | Default | Meaning |
|---|---|---|
| `memory.provider` | `none` | `mem0` switches the service on |
| `memory.provider_chat_url`, `memory.provider_chat_model` | empty | The chat model that extracts facts. Both are needed; without them the service runs without facts |
| `memory.provider_mirror` | `true` | Copy the app's items into the service |
| `memory.provider_forget_facts` | `false` | Set by the Admin page when all memories are deleted, before the rows go; the service removes its facts, then clears it |

The embedding server is not a setting of the service: it is the one chosen under "Search by meaning"
(provider, address, model). The service runs only when that is a server on this computer: `ollama`,
`lmstudio`, `llama`, or `custom` with a loopback address. `openai` and `none` give the status
"needs an embedding model on this computer". An Ollama cloud model (the name ends in `-cloud`, or its
tag after the last colon holds `cloud`, as in `gpt-oss:120b-cloud`) is refused for the embedding and
the chat model: Ollama serves it on localhost but runs it at another company.

A change of any of these settings restarts the kit once the watched settings were quiet for 2 seconds
(`Mem0Service.SettleDelay`), and only when the value read is not the one it runs with already. The
Knowledge page saves the embedding model and address at every key; the settling is the service's, so
typing a model name is one restart, not one per key.

## The kit

- **`build/memory-kit/server.mjs`** speaks the same MCP flavour as the trade kit (`McpClient`,
  JSON-RPC over standard input and output, one line per message). Mem0 is `mem0ai` 3.3.1, pinned in
  `package.json` and `package-lock.json`. Its vector store is SQLite through `better-sqlite3` 12.11.1.
  `zod` is overridden to 4 there, outside Mem0's declared `^3`; the `description` in `package.json`
  says why and when to drop the override.
- **No second Node.** A release runs the kit with the Node of the trade kit bundle (`atk\node\node.exe`,
  Node 22), found at `memory-kit\server.mjs` next to the exe (`MemoryKitCommandResolver`).
- **`better-sqlite3` is the one package with an install script**, which would download its native
  module without a check. The kit is installed with `--ignore-scripts`; `prebuilt.ps1` downloads the
  prebuilt module and refuses it unless its SHA-256 is the one in `better-sqlite3-win-x64.sha256` for
  this package version and this Node's module version.
- **`build/memory-kit/bundle.ps1`** (run by `desktop-package.yml` after the trade kit's bundle:
  `-OutputDirectory publish/memory-kit -NodeExe publish/atk/node/node.exe`) runs `npm ci --ignore-scripts --omit=dev`,
  `npm audit signatures`, puts the checked prebuilt module in, removes what the kit does not need at
  run time, and runs the smoke test (`test/smoke.mjs`) against the bundled Node.
- **`build/memory-kit/setup-dev.ps1`** is for a Debug run and for the tests: it puts the pinned Node
  (`build/trade-kit/node-version.txt`, checked against `node-win-x64.sha256`) in `build/memory-kit/.node`
  and keeps the checked zip there (`pinned-node.zip`). A later run keeps `.node` only when that zip
  still matches the pin and its `node.exe` is the one in `.node`; otherwise it downloads again. It then
  runs `npm ci --ignore-scripts` and `npm audit signatures`, installs the checked prebuilt module and
  runs the smoke test. A Debug
  build finds the kit by going up from its folder. Without `.node` it uses `node` from the PATH, and
  only when that is Node 22; any other version is refused with a sentence that names the script.
- **Where it writes.** Only under `<data folder>\memory-kit\`: `store\` (`vectors.db`,
  `vectors_entities.db`, `state.json` that says which embedding model built them), `mem0\config.json`
  and `home\`, the home folder the kit is given. Mem0's history store is off, because it would keep
  the raw text of every chat turn. See [[Desktop Data Folder]].

## What must never be loosened

Each of these holds in the app and again in the kit, so that one mistake does not open it.

- **Loopback addresses only.** The embedding and the chat address must be on this computer
  (`localhost`, `127.0.0.0/8`, `::1`). `LoopbackAddress.IsLocal` refuses anything else in
  `MemoryKitConfiguration` and again in `MemoryKitLauncher` at the last moment (the status is then "not
  on this computer"). The kit exits with code 2 for such an address, and replaces `net.Socket.connect`,
  `tls.connect` and `dns.lookup` so that any connection that leaves the computer throws, whatever asked
  for it. A pipe path passes only when it is a pipe of this computer (`\\.\pipe\…` or `\\?\pipe\…`)
  without a `..` segment (`\\.\pipe\..\UNC\host\share` names a share of another computer); any other
  pipe or UNC path is refused. Why: the kit sees what the user says and what the agent
  remembers. The guard is a net against a dependency that calls home, not a wall against hostile code
  inside the kit's process, which could put the original functions back.
- **No cloud model.** `MemoryKitConfiguration.IsCloudModel` refuses an Ollama cloud model for both
  models (status sentence below), and the kit exits with code 2 for one. The address check alone lets it
  through, as Ollama serves it on localhost.
- **No key in its environment.** The kit starts from the short list of variables every tool server
  gets, the names that carry a key or a proxy are removed again, and it deletes any `*_API_KEY`,
  `OPENAI_*`, `ANTHROPIC_*`, `*_AUTH_TOKEN` and `*_PROXY` itself before it loads Mem0. Its defaults
  would send an OpenAI key to whatever server is configured. Mem0's telemetry is off.
- **Only its own lines are logged.** What the kit writes to its error stream is logged only when it
  starts with `memory-kit:`, cut to 300 characters (`MemoryKitLauncher.Loggable`). The kit writes
  fixed sentences there; the console output of libraries is dropped.
- **Nothing of a memory in a log.** No member of `Mem0Service` or `ProviderFeeder` logs a question, a
  memory, a fact or a turn, and none logs an exception object, whose message may repeat them: kinds,
  counts, ids and the type of a failure only. `MemoryKitException` carries a fixed sentence; the kit's
  own message is never kept.
- **Mirrored items live in a scope the extraction never reads.** Facts are kept under the Mem0 scope
  `owner` and the app's items under `library`. While Mem0 extracts facts from a turn it shows the chat
  model the stored facts closest to the turn, from the turn's scope only. News and an imported strategy
  are other people's text, and a prompt whose output becomes a memory must not carry them.
- **A fact is trusted only after the app checked it.** The kit stores every fact as not trusted.
  `Mem0Service.SyncTurnAsync` then trusts a fact only when `MemoryGuard` lets it pass and at least
  `MemoryAutoSaver.MinUserWords` of its words are in what the user typed in this turn. Any other fact is
  deleted. The kit is sent the user's own words, never the text with the recalled block in it.
- **A fact left unchecked is swept.** When the app stops, or stops waiting, between `add_turn` and the
  check, a fact stays as the kit stored it: not trusted. When the kit becomes ready and then every 5
  minutes (`Mem0Service.FactSweepInterval`), the service deletes every fact that is not trusted and older
  than 10 minutes (the kit's `created_at`). Such a fact failed the check or was never checked; the
  agent's search would return it, and the kit's chat model would be shown it as a stored fact. While a
  turn's sync is under way the sweep does nothing: trusting costs one embedding call per fact, so a slow
  embedder can still be marking facts older than 10 minutes. The last sync to end wakes the sweep.
- **A deleted memory leaves no text in the files.** The kit turns SQLite's `secure_delete` on for every
  database handle Mem0 opens (and reads it back; a store without it is not opened), so the pages of a
  deleted item are overwritten with zeros and its text does not go into later backups.
- **Untrusted items never enter the recalled block.** Recall asks the kit for trusted items only, and
  `MemoryManager` drops any item not marked so. An item the app fed as not trusted (news, an imported
  or discovered strategy, a task's memory) stays so for good. A search the agent asked for may return
  untrusted items, each marked.
- **The kit's copy of an app item is never believed.** A recall hit of one of the app's kinds is read
  again from the app's tables (`ProviderHits.Resolve`, the one function recall and `MergedSearch` share):
  the text and the trust come from the app (`KnowledgeTrust`), and a hit whose item is gone, out of use or
  not trusted by the app's rule is dropped. A copy in the kit may be a stray (stored while the app stopped
  before the ledger noted it) or stale (of an item edited or deleted since). Only a fact is taken from the
  kit, with the kit's mark, which only the app's check sets.
- **The app's store is the truth.** A copy in the service is never the only copy of anything of the
  app's. A fact is the one thing only the service knows.

## The tools of the kit

The source is `build/memory-kit/server.mjs` (`toolList`). `Mem0Service` is the only caller.

| Tool | What it does |
|---|---|
| `status` | Whether the kit is ready, its versions, the embedding and chat models, what the store was built with (`store`, `matches`), the count |
| `add_item` | Stores one text word for word with its kind, item id, origin and trust (the copy of an app item), in place of every copy stored before under the same kind and item id (`replaced` says how many) |
| `add_turn` | Extracts facts from one chat turn with the chat model and stores them as not trusted. One at a time; at most 20 wait, and one more answers `busy` |
| `trust` | Marks facts as trusted |
| `search` | The items closest to a query, best first; can ask for trusted only, certain kinds and a least similarity |
| `list` | The items of one kind, newest first (the Memory page lists facts with it) |
| `ids` | Every item of one kind without its text: id, item id, trust, `created_at`. The feeder's stray sweep and the service's sweep of unchecked facts use it. Reads rows only, no embedding |
| `update` | Replaces the text of one item (the Memory page edits a fact with it) |
| `delete` | Deletes items by id |
| `wipe` | Deletes everything of a kind, or everything, then makes the store new for the configured embedding model |
| `rebuild` | Makes the store new for the configured embedding model and adds the facts back word for word with their metadata; copies of the app's items are not kept. Returns `kept` |

Errors answer with a code: `bad_input`, `no_chat_model`, `not_ready`, `model_server`, `store`, `busy`,
`internal`. `Mem0Service` adds `timeout` and `connection` for what it sees itself. The kit's message is
dropped; the page gets a sentence of the app's own. `busy` skips the turn and is not a failure of the
kit: a queue without end would hold turns the app stopped waiting for long ago.

## What the user is told

`Mem0Service.StatusText` is one sentence for the page, and `StatusChanged` tells the page to read it
again.

| Sentence | When |
|---|---|
| The memory service is switched off. | `memory.provider` is not `mem0` |
| The memory service needs an embedding model on this computer. On the Knowledge page, under Search by meaning, choose Ollama, LM Studio, Llama or a custom address on this computer. | The embedding provider is `openai` or `none` |
| The memory service needs the address and the model of an embedding server, and the settings for search by meaning do not name both. | An address or a model is missing |
| The memory service talks only to model servers on this computer, and an address in its settings is not on this computer. | An address is not loopback. The same sentence for the chat address, and the page adds no second check |
| The memory service takes model names of at most 300 characters, and a model name in its settings is longer. | A name is too long |
| The memory service does not use cloud models: a model whose name ends in -cloud, or whose tag holds cloud, runs at another company, and the text would leave this computer. | An Ollama cloud model is named |
| The memory service could not move its facts to the new embedding model. Switch back to the embedding model it had, or press "Remove everything from the service" on the Knowledge page. | `rebuild` failed after a change of embedding model |
| The memory kit is not part of this installation. / The memory kit was not found. Run build/memory-kit/setup-dev.ps1 to install it. | No kit, or a Debug run without the kit installed |
| The memory service is starting. | The kit was started and has not said it is ready |
| The model server does not answer. The memory service tries again in a moment. | The kit is up and its embedding server does not answer |
| The memory service is ready. | Ready, with a chat model |
| The memory service is ready without a chat model: facts are not extracted from chats. | Ready, without one |
| The memory service stopped unexpectedly. It is started again in a moment. | The kit died or did not answer in time |
| The memory service is paused while a backup is made. | A backup holds the kit still |

The kit restarts after 2, 5, 15 and then every 60 seconds while it keeps failing. The wait goes back to
2 seconds only after the kit stayed ready for a minute (`Mem0Service.StableAfter`): a kit that dies right
after each start does not restart every 2 seconds for ever. A missing kit or an address that is refused
is not retried until the user changes a setting.

## The ledger and the feeder

`ProviderFeeder` (a background service) keeps the copy true. It is idle while the service is off or
not ready.

- **The ledger** is the table `memory_provider_items` (migration `0006_memory_provider.sql`,
  `SqliteMemoryProviderLedger`): for each item of the app, the ids the service gave it and a hash of
  what was sent (text, origin, trust). It has no foreign key to the item: the row outlives the item, so
  that a deleted item can still be removed from the service. It is in the database, so a removal the
  service could not take while it was down is made after a restart too.
- **A pass** compares the app's tables with the ledger. Every removal of the pass, of every kind, is
  made before the first addition, and failures do not end the removals: what is gone must go even when
  the model server is down (a removal costs no embedding). Then what is new or changed is sent, newest
  first: a changed item's old copy goes before the new one comes. Kinds in order: memories, trade
  lessons, patterns, strategies, news.
- **Bounds.** At most 300 items sent per pass (each is one embedding call), only the newest 1,000 news
  articles, and the text of an item is cut to 6,000 characters, the length the app's own embedder sends
  (`OpenAiCompatibleEmbedder.MaxTextLength`). 3 failed sendings in a row end the additions of the pass,
  not its removals. An item that failed waits a pause of its own before it is tried again: 1, 5, 30
  minutes, then every hour (in memory; a restart of the app forgets them), and counts as failed in the
  progress meanwhile. A pass that stopped early is followed 15 seconds later; otherwise a pass runs every
  10 minutes as a net, or when the first pause ends.
- **Strays.** Once after each time the service became ready, the first pass asks the kit for the ids it
  holds of each kind (`ids`) and removes every copy no ledger row knows: one stored while the app stopped
  before the ledger noted it, or by a call the app gave up waiting for. `add_item` also replaces any copy
  of the same item, so a retry never adds a second one.
- **What wakes it**: the service becoming ready, anything the app saves (`EmbeddingIndexer.Request`),
  deleting a memory or a strategy on its page (they call `Request` too, so the copy goes at once and not
  after ten minutes), a change of `memory.provider_mirror`, "Copy again now" on the Knowledge page, and
  the Admin page's deletion of a kind of data.
- **The switch.** With `memory.provider_mirror` off, the pass wants nothing mirrored: it sends nothing
  and removes every item its ledger knows, so the service holds only the facts it extracted from chats.
  Switching it on again feeds everything at the next pass. Fact extraction, the recall of facts and the
  fact list do not depend on it.
- **Progress** (`IMemoryMirror`, `FeedProgress`): per kind, items mirrored, to do and failed, and the
  time of the last pass. The Knowledge page shows it.

### A new store, a change of embedding model

The kit's `status` says `store: null` for a new store and `matches: false` when the files were built
with another embedding model (the vectors would give wrong scores without a word). Until such a store is
made new the kit refuses every search and every addition. In the second case `Mem0Service` calls
`rebuild`: the kit reads the facts from the store on disk without embedding, builds a new store for the
configured model beside the old one (`store.rebuild`), adds the facts back word for word with their
metadata (trust, session), writes its `state.json` and a marker file (`rebuilt`), and only then swaps
whole folders: `store` → `store.old`, `store.rebuild` → `store`, then removes `store.old` and the marker.
A failure leaves the old store as it was: when the second rename fails, the first is undone. A kit ended
in the middle is settled at its next start, before the store opens: `store.old` with the marker in
`store` means the new store stands (the old one is removed); `store.old` without it means the old one
comes back. The service's removal of the store (below) removes `store.old` and `store.rebuild` too.
Then in both cases the service forgets the ledger and raises `FeedingNeeded`, and
the feeder forgets the ledger once more, sends everything again and calls `FeedingDone` when nothing is
left to do.

The service never wipes facts on its own. When `rebuild` fails, the kit stays up and not ready, and the
user is told the choice: switch back to the old model, or press "Remove everything from the service" on
the Knowledge page (a full `wipe`, which works on such a store). Nothing is tried again on its own,
whatever the failure, until a watched setting changes or the user wipes: each try embeds every fact again,
and a rebuild longer than its limit (10 minutes, `Mem0Service.RebuildTimeout`) would otherwise run round
after round. The client's own limit for a request (`Mem0Service.ClientRequestLimit`) is a minute longer
than the longest wait of any call, so a long rebuild ends as a timeout, not as a lost connection that
restarts the kit. Only a kit that went away is started again.

### Deleting data

Deleting all memories on the Admin page sets `memory.provider_forget_facts` before the deletion commits:
should the app stop between the two, the facts are forgotten while the memories stay, the safe side. A
ready service wipes its facts and clears the setting only after it did. A service that is switched off or
not running has its whole `store` folder removed from the disk at once, under a pause so that no kit holds
the files; the copies of the app's items go with it, the ledger is forgotten, and a new store is fed
everything when the service is next on. So deleted facts do not stay on the disk, or in a backup made
meanwhile. A setting still set when the service starts switched off is acted on then. Deleting another
kind removes its copies through the ledger. "Remove everything from
the service" on the Knowledge page wipes the service (facts and copies) and, with the copy switched on,
wakes the feeder, so the app's items are copied again. The app's own data is never touched by it.

## Beside the app's own chat reading

While the service extracts facts (`IChatFactExtraction.ExtractsFromChats`: ready, with a chat model),
`MemoryAutoSaver` does not read chats, so that a chat is never read by both; it still reads a closed
trade. With the service off or without a chat model it reads chats as before ([[Knowledge and Search]]).

## Backup and restore

A backup is a zip: the database and the kit's files (`store\vectors.db`, `store\vectors_entities.db`,
`store\state.json`, `mem0\config.json`). The kit is stopped for the copy (`IMemoryServicePause`, up to
20 seconds to stop) and starts again at once; the ledger in the database and the kit's store are of the
same moment. A store left in the middle of a write (a journal next to it) refuses the backup. A restore
puts the database and the kit's folder in place together at the next start, everything or nothing: the
kit's folder goes aside first, then the database with its `-wal` and `-shm`, then the backup's kit folder
and database go in, and when any step fails the steps before it are undone (`AdminStore.PutInPlace`).
The replaced folder is kept as `memory-kit.before-restore`. On the way back the kit folder the restore had
placed is renamed aside to `.restore-failed` (a delete could fail half way and leave it in the old one's
place), then the old one is moved back. When the way back cannot be completed, the exception says so in a
fixed sentence (`AdminStore.RestoreNotUndone`). The staging folders a backup or a restore leaves when the
app stops in its middle (`restore-staging`, `.restore-failed`, `backups\.*.staging`, `*.partial`) are
removed at the start and before a new backup. A backup made before this version is a bare database: restoring it
moves the kit's folder aside, the service starts with a new store, forgets the ledger and feeds everything
again. Its facts are not brought back. See [[Admin and Backup]].

## Gotchas

- **Waits.** A call that only reads waits 10 seconds. A call that writes, or that waits for the embedding
  server, waits up to 150 seconds: the kit gives one embedding request 60 seconds and tries once more, and
  a shorter wait would store an item the ledger does not know. The service gives a chat turn's extraction
  5 minutes. `MemoryManager` waits for a provider's turn sync as long as the provider says
  (`ITurnSyncLimit`; for the service the extraction, the delete and the trust call and 30 seconds,
  10.5 minutes), and 2 minutes for a provider that says nothing; when it gives up it cancels the
  provider's token at once (the token has no timer of its own, so nothing races the cancel). Recall for a turn waits 1.5 seconds and a search of the agent 2
  seconds (`MemoryManager`), then go on without the service.
- **Recall bars are the app's.** Recall and search ask the kit for the same least similarity as the
  built-in search (`BuiltInMemoryProvider.RecallMinimumSimilarity`, `KnowledgeSearch.MinimumSimilarity`).
  Mem0's own bar of 0.1 lets small talk recall the closest notes.
- **The app's order stands in a merged search** (`MergedSearch`): facts are interleaved with the app's
  results by rank, nothing is sorted by the kit's score.
- **The chat model.** The extraction prompt is about 8,000 tokens; a small local model may be too small
  for it. A chat model that does not answer is a failed extraction, never a failed turn.
- **Model names.** At most 300 characters, or the kit refuses to start.
- **A Debug build brings its own Node** (`setup-dev.ps1`); a Node of another major version loads the kit
  and then fails to open its store.

## Live tests

`LiveMem0Tests` and the live three-way check of `RecallCheckTests` run only with
`TRADINGAGENT_LIVE_TESTS=1`. They need the kit installed with `setup-dev.ps1`, and a real embedding server:
`TRADINGAGENT_EMBEDDING_URL` and `TRADINGAGENT_EMBEDDING_MODEL` (defaults: a llama.cpp server on port 9931
with `Qwen/Qwen3-Embedding-0.6B-GGUF:Q8_0`). A chat model is played by the kit's fake server
(`build/memory-kit/test/fake-openai.mjs`), which is a child process of the test. The server is someone's
own, so every call is counted and printed. Without the switch no test starts a process. The kit's own tests
(`npm test` in `build/memory-kit`) run against a fake server; their live test, `test/live.test.mjs`, runs
only when `MEMORY_KIT_LIVE_EMBED_URL` and `MEMORY_KIT_LIVE_EMBED_MODEL` are set.

## Measured

- The kit is ready in about 0.3 s.
- A search takes 0.09 s at 1,000 items and 2.8 s at 10,000: the kit compares the question with every item.
  This is why only the newest 1,000 news articles are mirrored.
- The recall check with Qwen3-Embedding-0.6B: the built-in search finds the answer in its first five
  results 95.5 % of the time (hit at 5), with a mean reciprocal rank of 0.824. With the service merged in
  the numbers are the same.

**Not measured:** fact extraction with a real chat model: how many facts it finds, how many of them pass
the check, and whether a small model can follow the extraction prompt. The tests play the chat model.

## See also

- [[Knowledge and Search]] — memory, recall, search, the providers
- [[Trade Kit Sidecar]] — the other sidecar, and the Node this one runs on
- [[Admin and Backup]] — backup, restore, deleting data
- [[App Pages]] — the Knowledge card and the Memory page
- [[Desktop Data Folder]] — where the kit's folder is
- [[SQLite Schema Conventions]] — the ledger table
