-- The local memory service (an outside memory provider).
--
-- The app mirrors its own memories, strategies, trade lessons, patterns and newest news into the
-- service, word for word. The service names what it stores by ids of its own. This table records, for
-- each of the app's items, those ids and what the item looked like when it was sent. A change or a
-- deletion is then found by comparing the app's tables with this one, and the feeding can stop at any
-- moment (the app closes, the service is down) and go on later.
--
-- A new table only.

------------------------------------------------------------------------------------------------------
-- What the app's items look like inside an outside provider
------------------------------------------------------------------------------------------------------

-- provider:     the provider's name, for example 'mem0'.
-- kind:         the app's kind of the item (the names of the vectors table).
-- item_id:      the item's id in the app.
-- provider_ids: a JSON list of the ids the provider gave it; one item may be stored under several.
-- hash:         of the text sent and of what was sent with it (origin, trusted). Empty while the
--               provider holds ids for the item that were not confirmed as its present text: such a row
--               counts as changed, so the item is removed and sent again.
-- synced_at:    when the row was written, in Unix milliseconds.
--
-- No foreign key to the item: the row must outlive the item, or a deleted item could never be removed
-- from the provider.
CREATE TABLE memory_provider_items (
    provider     TEXT NOT NULL CHECK (length(provider) > 0),
    kind         TEXT NOT NULL CHECK (kind IN ('strategy_knowledge', 'trade_lesson', 'trading_pattern', 'news_article', 'agent_memory')),
    item_id      TEXT NOT NULL,
    provider_ids TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(provider_ids) AND json_type(provider_ids) = 'array'),
    hash         TEXT NOT NULL DEFAULT '',
    synced_at    INTEGER NOT NULL,
    PRIMARY KEY (provider, kind, item_id)
) STRICT, WITHOUT ROWID;
