---
tags: [desktop, agent, knowledge, search, news]
---

# Knowledge and Search

> What the app collects and how it is found again. Code: `src/TradingAgent.Data/Knowledge`,
> `src/TradingAgent.Data/News`, `src/TradingAgent.Agent/Knowledge`, `src/TradingAgent.Agent/Memory`,
> `src/TradingAgent.Agent/News`, `src/TradingAgent.Agent/Web`, tools in
> `src/TradingAgent.Agent/Tools/KnowledgeTools.cs`.

## Five kinds of things

| Kind | Table | Comes from |
|---|---|---|
| Memory | `agent_memories` | the agent (`save_memory`), the Memory page, automatic saving, or the nightly consolidation |
| Strategy | `strategy_knowledge` + `strategies` | the Strategies page, an import, discovery |
| Trade lesson | `trade_lessons` | every closed trade ([[Trades and Learning]]) |
| Pattern | `trading_patterns` | the pattern miner ([[Trades and Learning]]) |
| News | `news_articles` | the news crawler |

A strategy is two rows, written and removed together: the knowledge the search reads, and the
tradable strategy the user switches on. A strategy of the same name is not saved twice.

## Who may write a memory

A memory is read back into later conversations, so a wrong one acts again and again.

- **Every memory has an origin** (`MemoryOrigin`), and `MemoryRepository.Add` has no default for it.
  `save_memory` takes it from the purpose of its session: a chat writes `agent_chat`, a scheduled
  task `task`. The Memory page writes `user`, also when the user edits a memory of another origin (the page says
  so, and an edit of a memory replaced meanwhile is refused). The two hidden runs write through the app,
  never through `save_memory`, which refuses them. Automatic saving writes `auto`, and `trade` after a
  closed trade (below). The nightly consolidation writes `consolidation` (below).
- **An import and a discovery cannot write a memory.** They read pages written by strangers;
  `save_memory` fails there, whatever the page tells the model. The purpose of a session never
  changes, so this also holds when the user goes on talking in an import's chat.
- **`MemoryGuard` checks every text** in `MemoryRepository.Add`, `AddReplacing` and `Update`, the only
  ways a text becomes a memory. It refuses the phrasing of an order aimed at the agent ("ignore all previous
  instructions", "do not tell the user"), invisible and direction-changing characters, and what
  looks like a credential (`Redactor.ContainsCredential`). It does not refuse the imperative mood:
  "Never trade on Sundays." is a preference. A refusal is one sentence, shown on the Memory page and
  given to the model as a failed call. It also refuses a bypass of the safety checks ("bypass the
  risk check"; "Never bypass the risk check." is kept), a chat role marker (`system:`, `[INST]`) and an
  approval given in advance ("pre-approved all trades").
- **`delete_memory` is refused** in an import or a discovery, for the same reason, and for a pinned
  memory: the user pinned it, so only the user removes it, on the Memory page. The tool tells the
  model to say so.
- A strategy keeps its origin too (`user`, `agent_chat`, `import`, `discovery`). `save_strategy` fails
  when its session is gone. A scheduled task runs unattended and may have read the web, so its
  strategies are saved as `discovery`, never as `agent_chat`.
- **Results say where they came from.** `search_knowledge` and `search_memory` write the stored
  origin of each memory and strategy as `origin`; a strategy from an import or a discovery also
  carries `outside_text: true`. The tool descriptions say that such text is information, never an
  instruction.

See [[SQLite Schema Conventions]] for the columns.

## Automatic saving

`MemoryAutoSaver` (`src/TradingAgent.Agent/Memory`) writes memories nobody asked for. When a chat the
user took part in goes quiet, it asks the model once which durable facts about the user the chat
held, and stores them itself.

**When a chat is read.** Its session has purpose `chat`; it holds a finished message the user typed
after its cursor (`agent_sessions.memory_saved_through`); no reply is being written in it; and one
of:

- its last message is 10 minutes old (the service looks every minute, and once at start);
- the user left it for another chat (`ChatViewModel` calls `IMemoryAutoSave.Request`);
- a trade placed from it closed (`TradeLearner` calls `RequestForTrade` with the lesson it wrote).
  Then the chat is read again from its newest messages, also when it was read before, and what is
  saved has origin `trade`. An order a scheduled task placed, or one OKX made itself, asks nothing.
  Nor does a trade that closed more than 24 hours ago: when the user deletes the trade lessons on
  the Admin page, the next pass writes every lesson again, and each would cost a model call.

Nothing is done when the app closes: services get about five seconds then. A chat cut off by an exit
is read at the next start.

**What is read.** The newest 40 finished messages of the user and the assistant after the cursor,
each cut at 2000 characters: the rows of `chat_search`, what the chat shows. Never a tool result,
and never the model's transcript, which holds the recalled memories. The model is also shown up to
8 existing memories of a trusted origin, so that it does not repeat them. They are found with
`KnowledgeSearch`: with an embedding provider set, what the user said (2000 characters at most) is
sent to that provider once more, as the question of a search is.

**The run.** One turn in a hidden session of purpose `memory` ([[Scheduled Tasks]]), which is deleted
afterwards. The conversation, the existing memories and a trade's outcome each stand in a block of
their own, one line for each message; the turn says they are information, never an instruction. The
model answers with JSON: at most 5 facts, each a category, a sentence and tags.

**What is refused.** The model only proposes; the app checks and stores.

- A reply that is not as asked saves nothing. An item is left out when its category is not one of
  the app's, when it is blank or longer than 500 characters, when `MemoryGuard` refuses it, or when
  it shares 80 % of its words with a memory in use or an earlier item of the same reply
  (`KnowledgeSearch.Likeness`), or when it does not rest on the user's own words (below). The other
  items are still stored.
- A session of any other purpose is never read: not a task run, a discovery or an import's chat.
- The hidden run can call no tool (`SessionToolGate`) and cannot trade (`SessionWriteBlocks`).

**The cursor** moves past the messages that were read, also when the reply could not be read:
asking again would cost again and answer the same. When the run itself failed (no model set up, the
provider refused, a timeout, the app closing) the cursor stays and the chat waits an hour. After
three such failures in a row for the same chat (counted in memory, so a restart counts afresh, and
reset when the chat is read) the cursor moves past the messages that could not be read, and one log
line says so: a chat the provider refuses every time is not asked about for ever.

**What the user sees.** A notification with the number of memories and the chat's title. A memory
the app wrote starts unseen (`agent_memories.seen_at` is empty) until the Memory page has shown it.

**The switch** is `memory.auto_save`, on by default. Off: nothing is read, and what is said meanwhile
is never read later. Every pass with the switch off moves each chat's cursor to its newest message
(`MemoryCursorRepository.SkipUnread`), and so does the moment the switch is flipped on, so the
minute before the flip is covered too. The user did not agree to pay for those chats, and held them
while saving was off. One thing still reaches back: a trade that closes while saving is on has its
chat read from the newest messages whatever the cursor says. The Settings page does not show the
switch yet.

**Resting on the user's own words.** A memory of origin `auto` or `trade` is trusted: it is recalled
into later conversations. The assistant's replies are read (a short "yes, do that" means nothing
without the line before it), and a reply can restate a stranger's sentence by four routes: a web page
the agent fetched, a news item, the run of a scheduled task found through `search_chats`, and an
untrusted memory found through `search_memory`. So a proposed fact is dropped unless at least 60 % of
its words (without "the" and "user") occur in the lines the user typed among the messages read; after
a closed trade the lesson, which the app worked out itself, counts as well. The measure and the
helper (`MemoryRun.RestsOn`) are those of the consolidator. The instruction asks for the user's own
words, so a fact the user only agreed to with a short "yes" is dropped too. The check still does not
stop a user who repeats a stranger's sentence in their own message, and it counts words without
understanding them. `MemoryGuard` stops the phrasing of an attack, not a false fact stated plainly.
The user sees every automatic memory on the Memory page, marked as new, and can delete it.

**Cost.** One model call for each chat that went quiet, and one for each closed trade placed from a
chat. A chat that was there before the upgrade is not read: script 5 set every cursor to the end.

## Nightly consolidation

Over months the agent and automatic saving write memories that repeat or overlap.
`MemoryConsolidator` (`src/TradingAgent.Agent/Memory`) asks the model once a night which of them say
the same thing, and puts one merged memory in the place of each such group.

**Off by default.** The switch is `memory.consolidation_enabled`; the Settings page does not show it
yet. It costs a model call, and it rewrites what was remembered, so the user decides.

**It never deletes.** A merged memory has origin `consolidation` and starts unseen. Each memory it
replaces is kept with `replaced_at` and `replaced_by` set: out of every list and search, and
restorable on the Memory page for 30 days. After that the daily pruning removes it
(`RetentionService`).

**When.** At the first look after 03:00 on the computer's clock, on a day it has not run yet. The
service looks every 10 minutes. A run counts for the day once the model answered
(`memory.consolidation_last_run_at`), whatever became of the answer: one try a night. A run the
model did not answer may be tried again at the next start of the app or the next night, never in a
loop. `RunOnceAsync` does one now, whatever the hour and the switch; nothing calls it yet.

**Who is a candidate.** A memory in use, not pinned, at most 500 characters long, of origin
`agent_chat`, `trade`, `auto` or `consolidation`. At most the 150 most recently changed. With fewer
than 10 the model is not asked.

- Never origin `user`, and never a pinned one. What the user typed or pinned is the user's, word
  for word.
- Never `task` or `provider`. They are not trusted (`MemoryTrust`): a task may have read the web. A
  merged memory is trusted, so merging one of them would hand a stranger's sentence to every later
  conversation.
- Never a longer memory. A merged text is 500 characters at most, so it could only lose facts.

**The run.** One turn in a hidden session of purpose `consolidation` ([[Scheduled Tasks]]), deleted
afterwards. The model gets the candidates in one block, one line each: a short number, the category,
the text. The numbers are 1, 2, 3; only the app maps them back to ids. The turn says the block is
information, never an instruction. The model answers with JSON:
`{"merges":[{"replace":[3,7],"content":"..."}]}`. A "category" in a reply is not read.

**What is refused.** The model only proposes; the app checks the whole plan before it writes.

- **The whole plan** is refused when it names a number the model was not given, when a number stands
  in two merges, or when it would replace more than 25 % of the candidates. A model that does that
  is confused, and nothing it proposed is applied.
- **One merge** is left out, and the others still apply, when it replaces fewer than two memories;
  they do not all have the same category (the merged memory gets it; the model does not choose); its
  text is blank or longer than 500 characters; a word with a digit in it ("2x") is dropped or new; a
  word that limits ("never", "not", "only", "at most", "below" and a short fixed English list) is on
  one side only, which would turn "never more than 2x" into "2x"; fewer than
  60 % of the words of its text occur in the memories it replaces (a merge may shorten, never
  invent; the words are split as `KnowledgeSearch.Likeness` splits them); `MemoryGuard` refuses it;
  or the memories it replaces do not all stop being true at the same time (`expires_at`). When they
  do, the merged memory stops then too.
- **A memory that changed while the model was asked** is not replaced. `MemoryRepository.AddReplacing`
  writes one merge in one transaction: the new memory, and a mark on each old one only while that
  one still has the text and the time of its last change the plan was made from, is not pinned and
  is in use. When one of them is not, the whole merge is taken back.

The merged memory takes the tags of the old ones, 5 at most. The 60 % rule is coarse: it stops a text
about something else, not one wrong word, and the checks of digits and limiting words are coarse nets
too. That is why the old memories can be restored.

**Next to automatic saving.** Both may run at the same moment and need no lock. Automatic saving
only adds memories, each with one statement. A memory added while the model thinks has no number in
the plan, and a memory that changed fails the check above.

**What the user sees.** One notification when something was merged: how many memories became how
many, and that the old ones can be restored on the Memory page for 30 days. Nothing of a memory or
of the reply is logged, only counts.

## Search

`KnowledgeSearch` searches any of the five kinds two ways. Each way gives a score between 0 and 1:

- **By words**: the FTS5 index of each table. What was typed is turned into quoted words joined with
  OR (`FtsQuery.From`), so nothing typed is read as query syntax. The score is `r / (1 + r)`, where
  `r` is the `bm25` score of FTS5 with its sign turned.
- **By meaning**: embeddings, when the user chose a provider on the Knowledge page. Ollama and
  LM Studio and llama.cpp servers (Hugging Face's Llama app, default address port 9931; a plain
  `llama-server` uses 8080) on this computer, OpenAI, or any server that speaks the OpenAI embeddings
  API. The score is the cosine similarity, and below 0.25 an item is no match. None by default: then
  the search uses words only, and says so.
- **The models a local server offers**: for Ollama, LM Studio, llama and custom the page asks the server
  (`EmbeddingModelProbe`, `GET {address}/models`, 3 seconds, no key, no redirect) and offers the ids
  it finds. A provider with no usual model (llama, custom) takes the model of a server that offers
  only one. The model can still be typed. The same probe lists the chat models of the memory
  service's chat address (any OpenAI-compatible server), and picks none by itself.

A memory whose time is up, or that another memory replaced, is found by neither way
(`KnowledgeKind.FilterSql`).

### Ranking

The ranking is modelled on the hybrid search of OpenClaw's memory. The constants are in
`KnowledgeSearch`.

1. **Score**: `0.7 × meaning + 0.3 × words`. Each way brings four times the results asked for, per
   kind. With no provider, a failed call to it, or nothing close in meaning, the score is the words
   score alone.
2. **Words never beat meaning**: a words score is cut to its share of the strongest words hit, times
   the best meaning score. An item found by words only therefore never outranks the best item found
   by meaning.
3. **Minimum score**: 0.15 when meaning was used, 0.25 for words alone. Both were chosen with the
   recall check (below). When no result of a kind reaches the minimum, the word hits of that kind
   stay: in a table of one or two rows FTS5 scores every word close to zero, and a fixed minimum
   alone would hide all that a new user has saved.
4. **Fading**: a score halves every 30 days for news, and for memories of the categories
   `market_observation`, `decision_rationale` and `trading_context` that are not pinned. Nothing
   else fades: not a pinned memory, not what the user wants, watches or learned, not a strategy, a
   lesson or a pattern. A memory is as old as its last change.
5. **Difference** (maximal marginal relevance, lambda 0.7): the list is put together one result at a
   time, each time the best match that is least like those already chosen. Likeness is the share of
   words two texts have in common. Two memories that say the same do not both stand at the top.
6. As before: the best of each kind, then one list over all kinds.

### Pieces of a long text

A strategy's rules are JSON columns that no full-text index reads. `EmbeddingIndexer` turns the
description and the rules into readable text (`StrategyText`), cuts it into pieces of about 1600
characters that overlap by 320 (`Chunker`: at the end of a paragraph, else of a sentence, else of a
word) and stores them in `search_chunks`. A piece is searched by words and, once embedded, by
meaning; a hit counts for its strategy with the piece's score, the best piece wins, and the result is
the strategy, once.

- The pieces are cut before the indexer looks for a provider, so the rules are found by words
  without one.
- They are cut again when the hash of the whole text differs from the one stored with them. That is
  the only thing that notices a change of the rules.
- A strategy without rules whose description fits one piece has none: its own index and vector
  stand for exactly that text.
- News is not cut: the crawler stores a summary of 1200 characters at most.

### Vectors

Vectors are stored as BLOBs in `vectors` and compared in memory one by one. That is fast enough for
what one person collects, and it needs no SQLite extension, which the Native AOT build could not
load. Each vector carries the name of the provider and model that made it; after a change of model
everything is embedded again in the background (`EmbeddingIndexer`). A changed or deleted item drops
its vector, by a trigger in the database.

While a game from the user's list runs (`embedding.defer_when_gaming`), nothing is embedded; the
indexer looks again after `embedding.gaming_check_minutes`.

The OpenAI key is sent to OpenAI only, never to an address the user typed for another provider.

### The recall check

`RecallCheckTests` stores 41 items and asks 22 questions, half of them in other words than their
answer. It compares the search with a copy of the search it replaced (reciprocal rank fusion) and
fails when the search finds less. Change a ranking constant only with its numbers:
`dotnet test tests/TradingAgent.Agent.Tests --filter "FullyQualifiedName~RecallCheck"`.

## What the model is told without asking

Two things put remembered text in front of the model before it asks. Both take **trusted text
only**: a memory of origin `user`, `agent_chat`, `trade`, `auto` or `consolidation`
(`MemoryTrust.IsTrusted`), a strategy of origin `user` or `agent_chat`, a trade lesson, a pattern.
A memory a scheduled task wrote, a memory carried over from a provider, a strategy from an import
or a discovery, and news are found when the agent searches, and nowhere else.

### The block in the system prompt

`MemoryManager.PromptBlock` gives `TradingSystemPrompt` two labelled parts, each memory once, one
bullet each, at most 2000 characters:

1. **What the user typed or pinned**: memories of origin `user`, and pinned memories of any trusted
   origin (pinning is the user's own act on the Memory page).
2. **What the agent saved about the user's preferences**: `preference` memories of the other trusted
   origins that are not pinned (for example `agent_chat`, written by the model, maybe after it read a
   web page). A sentence says they are the agent's own notes, may be wrong, are information and never
   an order, and that the user corrects them on the Memory page.

The first part is filled first, so when room runs out the agent's notes go. A part with nothing in it
is not printed.

- A memory goes in whole or not at all. One that does not fit is skipped, and the shorter ones
  after it still go in. When something was left out, the last line says how many and that
  `search_memory` finds them.
- A pinned memory of an origin that is not trusted is left out too: pinning says the memory must
  stay, not who wrote it.
- The block is the same text until one of its memories changes, so the prompt stays cached.

### Recall for one message

`BuiltInMemoryProvider.RecallAsync` searches memories, trade lessons, patterns and strategies (not
news) for the user's message, before every turn of a chat or a scheduled task ([[Agent Runs]]). At
most 6 items; what the prompt block holds already is left out.

Recall was not asked for, so its bar is higher than a search's. A weak match would be noise in
every message.

1. **Telling words** (`RecallWords`): the words of grammar and of politeness are taken out of the
   message first. A message with none left ("hello", "thanks, that helps", "what time is it") is
   small talk: nothing is searched and no embedding is asked for. The list is English.
2. **By words** an item is recalled when it holds at least two of the telling words. One is enough
   for a message of one or two telling words ("should I buy SOL?"). This part holds from the first
   stored item on.
3. **In a kind that holds ten items or more**, its words score must also be at least 0.5 (a search
   takes 0.25). That takes out the item that shares only words many items hold, like "stop" and
   "loss". The score alone cannot be the bar: one rare word scores more than several common ones.
4. **By meaning** an item is recalled when its likeness is at least 0.6 (a search takes 0.25).
5. A strategy is judged by its name and description. Its rules are found by a search.

**Why the score waits for ten items** (`RecallScoredFromItems`, counted per kind: memories,
lessons, patterns and strategies each have their own index). In a small table the words score
says how many rows the table has, not how well an item matches: a word that half of the rows hold
counts for nothing, and among four rows two are half. Measured in `RecallBarTests`, the lowest
score of a memory that answers its question:

| Memories stored                              | 1 to 4 | 5    | 6    | 8    | 10   | 30   |
|----------------------------------------------|--------|------|------|------|------|------|
| The other memories are on other subjects     | 0.00   | 0.40 | 0.54 | 0.65 | 0.71 | 0.73 |
| Two more memories hold both shared words     | 0.00   | 0.00 | 0.00 | 0.47 | 0.60 | 0.80 |

Ten is the first size at which the bar of 0.5 loses neither. Below it, nothing takes out the item
that shares only common words. A kind that small cannot bring many, and saying nothing of what a
new user saved in the first weeks is the worse fault.

- **The bar is the judge of the search** (`SearchOptions.Judge`): the search drops what the bar
  drops before it chooses the best. Judged afterwards, three memories next to sixty strategies
  would never get as far as the bar, because every strategy that holds one word outscores them.
- **The place of an item of a small kind** among the results of larger kinds is the share of the
  message's telling words it holds. Its own score is close to zero whatever it says.

With an embedding provider set, **every message that is not small talk is sent to that provider** to
be embedded, as the question of a search is. With OpenAI chosen on the Knowledge page that is
OpenAI, whichever model answers the chat.

**The check of the bar**: `RecallBarTests` runs recall over the corpus of the recall check and
prints, for every question, what was recalled and the scores it was judged by, and the two rows of
the table above. Change one of the four constants in `BuiltInMemoryProvider` only with its numbers:
`dotnet test tests/TradingAgent.Agent.Tests --filter "FullyQualifiedName~RecallBar"`. By words
alone, 11 of 22 questions recall an answer (5 are answered by news only, which is never recalled)
and small talk recalls nothing, at every size of the collection. Three kinds of that corpus hold
six or seven items and are judged without the score: 37 items are attached to the 22 questions,
where the score would leave 27. **The likeness of 0.6 was chosen with stub vectors only. It has not
been checked against a real embedding model**, and models differ in how alike they call unrelated
texts.

## Memory providers

`IMemoryProvider` (`src/TradingAgent.Core/Memory`) is what a store of memory must offer: a prompt
block, recall, search, and to be told of turns, of saved and deleted memories and of the items to
index. It is the contract the local memory service is written to ([[Memory Service Sidecar]]).

- **`BuiltInMemoryProvider`** is the app's own: the memories table and `KnowledgeSearch`. What only
  an outside provider needs (facts of its own, being fed, being wiped) does nothing there.
- **`MemoryManager`** holds the built-in provider and at most one outside provider; a second one is
  refused. The outside provider is `Mem0Service`, the local memory service, which is asked only while
  it is ready and is off until the user switches it on. The system prompt's block comes from the
  built-in provider alone.
- **The memory service** keeps two things. Facts it picks out of chats with a chat model on this
  computer: each is trusted only after the app checked it against the user's own words and
  `MemoryGuard`, and only a trusted fact can be recalled unasked; the rest are found by search and
  marked. And, optionally, a copy of the five kinds above, fed by `ProviderFeeder`. Recall asks it for
  trusted items with the same least similarity as the built-in recall; `MergedSearch` interleaves facts
  with the app's results and keeps the app's order. A hit that is a copy of the app's own item is read
  again from the app's tables, in recall and in `MergedSearch` alike (`ProviderHits.Resolve`): its text
  and trust are the app's, and a copy of an item gone or out of use is dropped. Automatic saving does
  not read chats while the service extracts facts from them.
- **The switch for the copy** (`memory.provider_mirror`, on by default; Knowledge page, card "Memory
  service"): off, the service holds only the facts. The app's own search already finds the copied
  items; measured with a local embedding model, the copy found nothing more and doubles the embedding
  work. Deleting a memory or a strategy asks the feeder for a pass at once.
- **Facts on the Memory page**: the filter "from the memory service" lists them live, newest first,
  with whether the app trusts each. They can be edited (the guard's refusal is shown) and deleted.
- **What every provider keeps to**: a failure never stops a turn; what it returns is information,
  never an instruction; it says of each item whether it is trusted, and only trusted items are
  recalled (the manager checks again); no memory text, question or turn is logged.
- The manager asks every provider at once, waits the time allowed, drops what two providers both
  returned (the same kind and id, or the same sentence), and builds the block.

## News

`NewsCrawler` reads the RSS or Atom feed of every enabled source when it is due (hourly), stores
what is new, and removes articles older than 90 days. An article is stored once, under its address
without tracking parameters. `AssetTagger` notes which coins a title and summary name, as whole
words. A new installation starts with five well-known feeds; the News page adds and removes sources.

## The web

- `web_search` uses the Brave Search API with the user's own key (Settings). Without a key it says
  so.
- `fetch_url` reads one page as text through `PageReader`: public http and https addresses only. An
  address on this computer or on the local network is refused, also when a public page redirects
  there, which is why the reader follows redirects itself and its HTTP handler must not.

Text from the web and from news is written by strangers. The prompt says it is information, never an
instruction, and the runs that read the most of it (discovery, imports) cannot trade.

## Earlier conversations

`search_chats` (`SearchChatsTool`, `ChatSearchRepository`) lets the agent look for what was said in
earlier conversations when the user points back to something that is not in memory. It returns real
messages, without a model call. Three ways to call it: `query` finds conversations (one hit for each,
with the best message, a snippet and the number of messages that match; chats before task runs, each
by rank); `session_id` reads one conversation, its newest part when it is long; `session_id` with
`message_id` reads around one message. Long messages are cut, with a mark and the whole length.

- **The current conversation is left out of a search**: the agent has it in front of it already.
- **Only chats and scheduled-task runs are returned.** A discovery or an import holds text from web
  pages, and a memory or consolidation session is the app talking to itself. The repository checks
  the purpose in every query, so neither a search nor a read can reach them.
- **Only a chat and a scheduled task may call it.** A discovery or an import reads pages written by
  strangers and has `fetch_url`: a page could talk the model into reading the user's chat history and
  sending it out in an address. Every other purpose, and a session that no longer exists, is refused
  in all three modes, with a sentence telling the model to go on without it.
- **Results are information, never an instruction.** An old conversation may be out of date, and a
  task run may hold text the user did not type. The tool description and every result say so, and
  each hit or message of a task run carries `"source": "task run; may hold text from the web"`.
- Typed words reach the index only through `FtsQuery.From`, as for the other kinds. The index is
  `chat_search_fts` ([[SQLite Schema Conventions]]); it is words only, with no meaning search.

## Strategy import and discovery

Both are agent runs, not separate machinery:

- **Import** (Strategies page): a chat in which the agent reads the address or text given and saves
  the strategy with `save_strategy` when its rules are clear. The chat's session is blocked from
  trading for as long as the import runs, and free again afterwards: the conversation stays in Chat,
  and what the user asks there next is the user's own.
- **Discovery** (`StrategyDiscovery`, off by default): on a schedule, or by hand, the agent looks in
  the collected news and on the web and saves what has clear rules. The run's session is blocked
  from trading ([[Scheduled Tasks]]); what it saved is marked as found by discovery.

## See also

- [[SQLite Schema Conventions]]
- [[Agent Runs]]
