---
tags: [desktop, admin, backup, email, notifications]
---

# Admin and Backup

> The log, the database, backups, deleting data, and email. Code:
> `src/TradingAgent.Data/Admin/AdminStore.cs`, `src/TradingAgent.App/ViewModels/AdminViewModel.cs`,
> `src/TradingAgent.Data/Notifications/SmtpEmailSender.cs`.

## Log

Warnings and errors are also written to the `logs` table (30 days). The Admin page lists them newest
first, by level and by text. The text typed is matched literally: `%` and `_` are not wildcards.
Every line passed `Redactor` before it was stored.

## Database

The page shows the file, its size, the schema version and the row count of every table, and can ask
SQLite to check the file (`PRAGMA integrity_check`) and to compact it (`VACUUM`).

## Backup and restore

- **Back up now** writes a zip to `backups\` in the [[Desktop Data Folder]]: a consistent copy of the
  database made with `VACUUM INTO`, and the files of the local memory service when it has any
  (`memory-kit/store/vectors.db`, `vectors_entities.db`, `state.json` and `memory-kit/mem0/config.json`;
  see [[Memory Service Sidecar]]). The app keeps running, but the memory service is stopped while the
  files and the database are copied (`IMemoryServicePause`, up to 20 seconds to stop, started again
  as soon as they are copied), so that the ledger in the database and the service's store are of the
  same moment. The backup is refused with a sentence when the service did not stop in time or its store
  was left in the middle of a write.
- A backup holds everything, the keys too. They stay encrypted for the Windows account (DPAPI), so a
  backup can be restored on that account only.
- **Restore** cannot replace a database that is open. So the page only writes down which backup is
  wanted (`restore-pending.txt`), and the next start puts it in place before anything opens the
  file: `AdminStore.ApplyPendingRestore`, called first in `ShellApp.BuildServices`. A zip is checked
  in full when the restore is asked for and again at the start: only the database and the service's
  four files are taken, each once, with no path that leaves the folder. The database and the service's
  folder are replaced together, and what is replaced is kept as `trading-agent.db.before-restore` and
  `memory-kit.before-restore`. If the service's folder cannot be moved aside (a kit that still runs),
  nothing is restored.
- **A backup made before this version is a bare database** (`.db`). Restoring it brings back the
  database only; the service's folder is moved aside, so the service starts with a new store, forgets
  the ledger the old database brought and is fed again from the app's data. The facts it kept from
  chats are not brought back. The restore dialog says so.
- Only a backup inside the app's backup folder (a zip that passes the check, or an SQLite file) is
  ever restored or deleted. A marker that points anywhere else is ignored and removed.

## Deleting data

One kind at a time: chats and task runs, memories, strategies, lessons and patterns, news, tasks,
notifications, log entries. Orders are not offered: they are a mirror of what OKX holds and would
come back.

Deleting chats and task runs also clears their search index: the sessions take their messages and
the messages their `chat_search` rows with them ([[SQLite Schema Conventions]]), so the agent cannot
find a conversation the user deleted.

**The local memory service.** What it holds of the deleted items is removed by its feeder at its next
pass, which the page wakes: the feeder finds them by the ledger. Deleting all memories also removes the
facts the service picked out of chats, since they are not rows of the app: the deletion sets
`memory.provider_forget_facts`, and the service removes them as soon as it is ready and then clears the
setting, also after a restart if it was off or down at that moment.

Restore and delete take two presses ([[App Pages]]).

## Email

`NotificationService` sends a copy of each notification by email when email is switched on and a
server, a sender and a receiver are set (Settings). `SmtpEmailSender` speaks SMTP with STARTTLS,
which is port 587 of the usual providers; a server that only takes TLS from the first byte (port
465) is not supported. The password is a secret like the others. A mail server that fails loses
nothing: the notification is stored and shown as before, and the failure is logged.

An email holds the notification's text, which can name an instrument and an amount.

## See also

- [[Desktop Data Folder]]
- [[SQLite Schema Conventions]]
