---
tags: [desktop, agent, tasks, safety]
---

# Scheduled Tasks

> Work the agent does on a schedule, with nobody watching. Code:
> `src/TradingAgent.Agent/Tasks/AgentTaskScheduler.cs`, `src/TradingAgent.Data/Tasks`,
> `src/TradingAgent.Core/Tasks/TaskSchedule.cs`.

## A task

A name, instructions, a schedule, optional instruments, and two switches: may it trade, and must it
ask first. A schedule is one of: every N minutes; every day at a time; on some weekdays at a time.
Times of day are read in the computer's time zone. A task with no schedule runs once.

A task is made on the Tasks page or by the agent (`create_task`). **A task the agent makes cannot
trade.** Only the switch on the Tasks page allows it, and no tool can set that switch.

## A run

`AgentTaskScheduler` looks every 30 seconds for active tasks whose time has come and runs them one
after another. A run is an ordinary agent run in a session of its own (kind `task_run`, title
"Task: name"), so the chat screen shows it live and afterwards.

- Success and failure are counted. After three failures in a row the task stops as `failed`; saving
  it on the Tasks page starts it again.
- The end of a run raises a notification, by email too when email is on.
- While the emergency stop is on, a task that may trade is skipped and waits; a task that only reads
  runs.

## Why a prompt is not the guard

A run that may not trade is told so in its prompt, but that is courtesy. The guard is
`SessionWriteBlocks`: before the run, the scheduler blocks the run's session; the [[Risk Gate]] asks
there before every other rule and refuses every write of a blocked session, whatever the model sent.
The block is released when the run ends.

The same guard covers every strategy discovery run (see [[Knowledge and Search]]). A new kind of
unattended run must use it too.

## Runs that cannot trade

| Run | Session | Blocked from trading | Tools |
|---|---|---|---|
| Scheduled task the user did not allow to trade | `task_run`, purpose `task` | for the run | all |
| Strategy discovery | `task_run`, purpose `discovery` | for the run | all |
| Strategy import | `chat`, purpose `import` | while the import runs | all |
| Automatic memory saving | `subagent`, purpose `memory`, deleted after the run | for the run | none |
| Nightly memory consolidation | `subagent`, purpose `consolidation`, deleted after the run | for the run | none |

The run of automatic memory saving reads a conversation and answers in text; the run of the nightly
consolidation reads memories and answers with a plan. `SessionToolGate` refuses every tool call of
a session of purpose `memory` or `consolidation`, in the tool host, so for both runtimes. It decides
by the purpose, which never changes: there is nothing to release and nothing to forget. Such a
session is a helper's (`subagent`), which the chat list leaves out, and `search_chats` never returns
one.

Both runs share their plumbing (`MemoryRun`): the hidden session is blocked before the turn, and
released and deleted after it, also when the turn throws. A session left behind because the app
stopped in the middle is deleted at the next start, by the service whose run it was.

The consolidation is off until the user switches it on (`memory.consolidation_enabled`), and then
runs once a night after 03:00. See [[Knowledge and Search]].

## See also

- [[Agent Runs]]
- [[Risk Gate]]
- [[App Pages]]
