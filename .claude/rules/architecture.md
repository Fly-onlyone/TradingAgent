# Architecture

How the app is put together is written in the vault, under `obsidian/07-Desktop/`.

- [Desktop Solution Layout](../../obsidian/07-Desktop/Desktop%20Solution%20Layout.md): the projects and what may depend on what
- [App Pages](../../obsidian/07-Desktop/App%20Pages.md): the navigation rail, pages, how a page reaches another
- [Agent Runs](../../obsidian/07-Desktop/Agent%20Runs.md): a run from the user's message to the stored reply; events
- [Claude Code Runtime](../../obsidian/07-Desktop/Claude%20Code%20Runtime.md): the model through a Claude subscription
- [Trade Kit Sidecar](../../obsidian/07-Desktop/Trade%20Kit%20Sidecar.md) and [Risk Gate](../../obsidian/07-Desktop/Risk%20Gate.md): the only way to the exchange
- [Order Mirror](../../obsidian/07-Desktop/Order%20Mirror.md): how the app learns what became of an order
- [Scheduled Tasks](../../obsidian/07-Desktop/Scheduled%20Tasks.md): runs with nobody watching
- [Knowledge and Search](../../obsidian/07-Desktop/Knowledge%20and%20Search.md): memory, recall, strategies, news, embeddings
- [Memory Service Sidecar](../../obsidian/07-Desktop/Memory%20Service%20Sidecar.md): the optional local memory service and its kit
- [Trades and Learning](../../obsidian/07-Desktop/Trades%20and%20Learning.md): profit and loss, lessons, patterns
- [Admin and Backup](../../obsidian/07-Desktop/Admin%20and%20Backup.md): log, backup, restore, email

Zone index: [`obsidian/07-Desktop/_index.md`](../../obsidian/07-Desktop/_index.md). The vault's zones
`00` to `06` describe the previous app and are history.
