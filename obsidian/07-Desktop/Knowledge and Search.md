---
tags: [desktop, agent, knowledge, search, news]
---

# Knowledge and Search

> What the app collects and how it is found again. Code: `src/TradingAgent.Data/Knowledge`,
> `src/TradingAgent.Data/News`, `src/TradingAgent.Agent/Knowledge`, `src/TradingAgent.Agent/News`,
> `src/TradingAgent.Agent/Web`, tools in `src/TradingAgent.Agent/Tools/KnowledgeTools.cs`.

## Five kinds of things

| Kind | Table | Comes from |
|---|---|---|
| Memory | `agent_memories` | the agent (`save_memory`) or the Memory page |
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
  task `task`. The Memory page writes `user`.
- **An import and a discovery cannot write a memory.** They read pages written by strangers;
  `save_memory` fails there, whatever the page tells the model. The purpose of a session never
  changes, so this also holds when the user goes on talking in an import's chat.
- **`MemoryGuard` checks every text** in `MemoryRepository.Add` and `Update`, the only two ways a text
  becomes a memory. It refuses the phrasing of an order aimed at the agent ("ignore all previous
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

## Search

`KnowledgeSearch` searches any of the five kinds two ways. Each way gives a score between 0 and 1:

- **By words**: the FTS5 index of each table. What was typed is turned into quoted words joined with
  OR (`FtsQuery.From`), so nothing typed is read as query syntax. The score is `r / (1 + r)`, where
  `r` is the `bm25` score of FTS5 with its sign turned.
- **By meaning**: embeddings, when the user chose a provider on the Knowledge page. Ollama and
  LM Studio on this computer, OpenAI, or any server that speaks the OpenAI embeddings API. The score
  is the cosine similarity, and below 0.25 an item is no match. None by default: then the search
  uses words only, and says so.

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

## Pinned and newest memories go into the prompt

`TradingSystemPrompt` adds twelve memories, so the model knows them without asking: those the user
pinned first, then the newest. `search_memory` finds the rest.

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
