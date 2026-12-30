# Code Guide

How to carry out common changes in this codebase. The Critical Rules in `CLAUDE.md` apply and are
not repeated here. Their reasons are there and in the vault.

### Exchange writes

**When**: anything that places, cancels or changes an order, sets leverage or moves funds.
**Do**: follow Trading safety in `CLAUDE.md`. A new writing tool also needs a test that the gate
refuses what it must.
→ [Risk Gate](../../obsidian/07-Desktop/Risk%20Gate.md)

### Runs that may not trade

**When**: a new kind of unattended agent run (a scheduler, a background job).
**Do**: block its session in `SessionWriteBlocks` before the run and release it in `finally`. Start
a hidden run that needs no tool (purpose `memory` or `consolidation`) through `MemoryRun.AskAsync`,
which blocks, runs and deletes the session.
→ [Scheduled Tasks](../../obsidian/07-Desktop/Scheduled%20Tasks.md)

### Memory providers and the memory kit

**When**: touching `Mem0Service`, `ProviderFeeder`, `build/memory-kit`, or adding a provider.
**Do**: implement `IMemoryProvider`. A new kit tool goes into `server.mjs` (`toolList`),
`Mem0Service` (its only caller), the kit's tests and the tool count in `test/smoke.mjs`.
→ [Memory Service Sidecar](../../obsidian/07-Desktop/Memory%20Service%20Sidecar.md)

### Tools

**When**: adding something the model can call.
**Do**: implement `ITool`, register it as `ITool` in `ShellApp.BuildServices`, name it in
`TradingSystemPrompt`. The input comes from a model: every member may be missing or of the wrong
kind; answer a bad input with `ToolOutcome.Failed` and a sentence the model can act on. For a tool
that reads the web or news, the prompt already carries the warning about other people's text.

### Repositories

**When**: reading or writing a table.
**Do**: use the `DatabaseQueries` extensions (`Execute`, `Query`, `First`, `Number`) with named
parameters.

### Secrets and outside services

**When**: a new key, or a new service the app calls.
**Do**: add the key's name to `SecretNames`; `ISecretStore` keeps it under that name.

### Tests

**When**: any change.
**Do**: put the test in the test project of the source project. Use a temporary database
(`TempDatabase`, `KnowledgeHarness`, `AgentHarness`) and a scripted runtime instead of a model. No
test reaches the network unless it is a live test behind an environment variable
(`TRADINGAGENT_LIVE_TESTS=1`).
