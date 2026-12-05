---
tags: [desktop, ui, pages]
---

# App Pages

> The window is a header, a sidebar and one page, over a moving background. Code:
> `src/TradingAgent.App/ViewModels`, `src/TradingAgent.App/Views`, registration in
> `ShellApp.BuildServices`. The look is in [[Design System]].

## The sidebar

The pages stand in groups, as in the previous UI:

| Group        | Pages                               |
|--------------|-------------------------------------|
| Core         | Chat, Dashboard                     |
| Monitor      | Trading, Orders, Trades             |
| Intelligence | Strategies, Knowledge, Memory, News |
| System       | Tasks, Diagnostics                  |
| Admin        | Admin (at the bottom)               |
|              | Settings (at the bottom)            |

The app opens on Chat. The groups and icons are a table in `MainViewModel.Arrange`. A page that has
no place in the table still gets a row, so it can always be reached.

The sidebar is 220 px wide. Unpinned (Ctrl+B, or the switch in Settings) it folds to 56 px of icons
and opens while the pointer is over it. Every row keeps its name for UI Automation when folded.

A page needs four things:

1. a view model that derives from `PageViewModel` (`Title`, and `Activate()` to read anew what
   changed while the page was not shown; `Deactivate()` to stop what only matters while it is seen);
2. a view, and its case in the switch of `ViewLocator` (no reflection: Native AOT);
3. two registrations: the view model itself, and the same instance as `PageViewModel`;
4. its group and icon in `MainViewModel.Arrange`.

A page is a singleton and lives as long as the app. Its view is built anew each time it is shown and
rises into place (`ViewLocator` sets the enter animation).

## The header

`HeaderViewModel`: the state of the trade kit and of the agent as two dots, the theme selector, and
the emergency stop. The stop button only opens a question (`Dialog`); the answer sets
`safety.emergency_stop_active`, the same latch as the switch on the Settings page. Resuming asks too.

### The bell

`NotificationsViewModel` (`HeaderViewModel.Notifications`) reads what `NotificationService` stored.

- The bell shows how many notifications were not looked at, "99+" above 99.
- Its list holds the newest 50, the ones looked at fainter. It is read anew each time it opens.
- "Mark all as read" sets `read_at`. It deletes nothing: deleting notifications is a kind of data
  on the Admin page and takes two steps.
- A notification that comes in while the app runs (`NotificationService.Raised`) also stands in the
  lower right corner of the window for five seconds, three at most, a newer one above an older.

This is apart from the Windows toast ([[Desktop Shell Behaviour]]), which shows when the window is
hidden too. A kind of notification that is switched off in Settings is neither stored nor shown.

## The background

`EffectsLayer` draws drifting colour blobs and a particle network under everything, on the render
thread. It starts after the first frame, stops while the window is hidden or minimized, and is off
with "Background effects" off or "Reduced motion" on. The choices are in `AppearanceState`
(settings `ui.theme`, `ui.effects_enabled`, `ui.reduced_motion`, `ui.sidebar_pinned`).

## Threads

A command that waits (OKX, a model, a file) runs with `await Task.Run(...).ConfigureAwait(false)`
and comes back to the UI thread through the `post` action given to the view model's constructor.
Tests pass `action => action()`. The analyzers make a missing `ConfigureAwait` an error, so there is
no implicit way back.

## One page opens another

`AppNavigator.OpenChat(sessionId)` asks the shell to show the chat screen with one session: the
Tasks page uses it for "Open last run", the Strategies page after "Have the agent read it".
`AppNavigator.OpenPage(title)` asks for a page by its title: "Ask Agent" and the steps of the
welcome card on the Dashboard use it.

## Chat

`ChatViewModel` starts a run and then follows [[Agent Runs|the agent's events]]; it does not hold
the run's state. After a restart it shows what the database holds. Streamed text is drawn a few
times a second, because drawing Markdown (`Controls/MarkdownView`) is the expensive part. The list
shows chats and the runs of [[Scheduled Tasks]].

The page is laid out as the agent page of the previous UI: a card with the chats under day
headings, and a card with the messages. A reply shows who wrote it and when, three hopping dots
until its first text, a caret while text comes in, and its tool calls as lines that open to
arguments and result. The cards of an empty chat and the pills under the box send their words as a
message. The effort level in the bar under the box is the setting `agent.effort`.

Not ported, because the app has no data for them: the Decisions tab, charts inside a reply, the
thinking-mode menu, renaming a chat.

## Dashboard, Trading, Orders, Trades

Laid out as the pages of the previous UI, with what this app has data for.

| Page      | Shows                                                                                   |
|-----------|-----------------------------------------------------------------------------------------|
| Dashboard | Four tiles (equity, unrealized P&L, win rate, realized P&L of 30 days), the running total of the closed trades as a chart, a status card, open positions, holdings, the newest orders. With nothing stored, a welcome card with three steps |
| Trading   | "Market Monitor": on the left the instrument, its price with the last closes, the timeframes, the day's range, volume, spread and the indicators; on the right the price chart |
| Orders    | A status filter and the orders as a table with chips for side and status                  |
| Trades    | Four tiles, a bar per closed trade, the closed trades, and what past signals were worth   |

Each view model keeps the lines of text the earlier page showed (`Price`, `Day`, `Indicators`,
`Summary`, `TaskLine`) and adds the same figures one by one for the tiles. Rows are typed records
(`HoldingRow`, `PositionRow`, `OrderItem`, `TradeRow`, `PatternItem`).

The tiles of the closed trades and the chart need no answer from OKX and show at once; the tiles of
the account shimmer until OKX has answered or failed (`IsLoading`).

Not ported, because the app has no data for them: "Decisions Today" and the list of decisions, the
watchlist, the market overview of gainers and losers, the symbol search, sorting and paging of
tables, export of trades. The old Trading page had tabs for holdings, positions and orders; here
they are on the Dashboard and the Orders page, and the Trading page has the price chart instead.
The charts cannot be scrolled and have no crosshair.

## Tasks, Strategies, Knowledge, Memory, News

| Page       | Shows                                                                                  |
|------------|----------------------------------------------------------------------------------------|
| Tasks      | The tasks in a card on the left. For the chosen one: a bar of actions, four tiles (runs, success rate, next run, last run) and the form in three tabs: General, Schedule, Trading |
| Strategies | The library on the left; the chosen strategy, "Read a strategy" and "Write one yourself" as cards |
| Knowledge  | Search and results in one card, "Search by meaning" and "Memory service" beside it, one above the other |
| Memory     | Search, a filter (a category, "replaced", or "from the memory service") and the memories in one card, "Add or correct" beside it |
| News       | The articles and the chosen one on the left, the sources with their switches on the right |

The Memory page searches with `KnowledgeSearch` (memories only), so it finds by words, meaning, tags
and category like the agent; the search runs off the UI thread and a newer search wins over an older
one that ends late (`MemoryViewModel.Settled` is what a test waits for). Each row says who wrote the
memory (`MemoryItemViewModel.OriginWords`) and carries a pin mark; "Pin" / "Unpin" pins the chosen
one, and pinned memories come first in the list. The filter value "replaced" lists the memories
another one replaced, with the time of the replacement and a "Restore" button; add, save, delete and
pin are off there; the details of a replaced memory quote the first 80 characters of the memory that
took its place, when that one still exists. The origin words are full phrases ("saved automatically
from a chat", "saved after a closed trade", "merged from older memories").

The filter value "from the memory service" replaces the view with the facts the local memory service
keeps ([[Memory Service Sidecar]]). They are read live from the service, off the UI thread
(`MemoryViewModel.Settled` again), newest first, and the search box filters them by words. Each row shows
when the fact was written and a chip: "trusted" (the app checked it against the user's own words and
`MemoryGuard`, so it can be recalled into a chat automatically) or "search only". A "search only" fact is
one the check has not trusted yet; the service deletes it once it is 10 minutes old. When the service is not
ready, the page shows the service's own status sentence in place of the list, and reads the list again when
the service becomes ready. "Fact text", "Save fact" and "Delete fact" take the place of the memory form:
saving shows the guard's refusal (or the service's sentence) in a warning and keeps the text in the form;
deleting is one step, like deleting a memory. Adding, pinning and restoring are off there. Deleting a
memory (here) or a strategy (on its page) calls `EmbeddingIndexer.Request()`, which wakes the feeder, so
that the copy in the service goes at once.

A memory the user has not seen (`SeenAt` empty: saved by the app, not typed) carries a "new" chip, and
the page says "3 new since you last looked" under the header. `Activate()` fixes the new ones of the
visit; showing them marks them seen off the UI thread (`MemoryViewModel.SeenSettled`), but they keep
the chip until the next visit. Building the page at start-up marks nothing, and a memory hidden by the
filter or the search stays new until it is shown.

The Knowledge page's second card, "Memory service" (`KnowledgeViewModel`), is the switch and the settings
of the local memory service ([[Memory Service Sidecar]]):

- "Use the local memory service" (`memory.provider`: `mem0` or `none`), and under it the service's own
  status sentence, kept current by `StatusChanged`.
- Plain sentences: it runs on this computer only, with the embedding model chosen above and, for facts, a
  chat model on this computer; it never uses an API key and never connects to another machine.
- "Chat model address" and "Chat model", both optional, with the same lookup as the embedding fields: the
  probe (`EmbeddingModelProbe`, run as for a custom server), "Find chat models", the list "Chat models
  found" and a line. No model is chosen for the user. An address that is not on this computer is refused
  by the service, in its own sentence, in the status; the page has no second check. Both fields are saved
  a moment after the last key. The embedding fields above are saved at every key; the service itself
  starts anew only once its settings were quiet for 2 seconds, so typing is one restart. A hint says that
  without a chat model no facts are kept from chats, and that a small local model may be too small for
  the extraction prompt (about 8,000 tokens).
- "Also copy memories, strategies, lessons, patterns and news into the service" (`memory.provider_mirror`),
  with the sentence that the app's own search already finds these and that, measured with a local
  embedding model, the copy found nothing more and doubles the embedding work. When on: one line of the
  feeder's progress (per kind: mirrored of total, failed if any, time of the last pass) and "Copy again
  now", which wakes a pass.
- "Remove everything from the service…" takes two steps: the first press only asks, "Yes, remove
  everything" does it (`WipeAsync(null)` off the UI thread). The app's own data is not touched; with the
  copy on, the items are copied again. The result, or the service's sentence for why it could not, is shown
  under it.

The old Tasks page had one task; this app has many, so the list is new. Its tile for the success
rate was a ring and the one for the next run counted down; here both are figures.

## Settings, Admin, Diagnostics

Settings has the emergency stop above everything, then four tabs: Agent & Exchange, Automation,
Notifications, Appearance. Automation has a "Memory" group with two switches, saved at once like
the rest of the page: "Save memories from chats automatically" (`memory.auto_save`, on by default)
and "Tidy up memories every night" (`memory.consolidation_enabled`, off by default); each says what
it costs, one model call. Appearance has the four themes and the three switches of the look. Admin
keeps its four tabs; restoring a backup and deleting a kind of data ask in a `Dialog` over the page.
Diagnostics, which the previous UI did not have, shows its facts as cards of label and value.

## How a page is laid out

Every page stands on the background, 24 px from the edges of its area, and is made of glass cards
(`c:Card`). It starts with a `c:SectionHeader`. A page that scrolls puts its scroll bar in the
margin: `ScrollViewer Margin="0,0,-16,0"` around content with `Margin="0,0,16,0"`. A list that can
be empty has a `c:EmptyState` beside it.

## Checking the real app

Every input has an `AutomationProperties.Name`, and so has every button that shows only an icon
(Send, Stop, New chat, Delete chat). A script can start the published app, choose a page of the
sidebar, type and press through UI Automation, and take a picture of the window.
`TradingAgent.exe --page-shots <folder>` takes a picture of every page without a script. A feature
is not called done on tests alone when it has a screen.

## What cannot be taken back

Switching to live trading (Settings), restoring a backup and deleting a kind of data (Admin) take
two presses: the first shows what it means and changes nothing, the second does it. A test of each
proves the first step changes nothing.

## See also

- [[Desktop Shell Behaviour]]
- [[Desktop Solution Layout]]
