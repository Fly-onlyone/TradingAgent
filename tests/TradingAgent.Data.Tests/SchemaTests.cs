using Microsoft.Data.Sqlite;
using TradingAgent.Core;
using Xunit;

namespace TradingAgent.Data.Tests;

/// <summary>Checks the rules the schema itself must enforce, independent of any repository code.</summary>
public sealed class SchemaTests
{
    private const long Now = 1_790_000_000_000;

    [Fact]
    public void Every_table_of_the_data_model_exists()
    {
        using var temp = new TempDatabase();
        string[] expected =
        [
            "agent_decisions", "agent_memories", "agent_session_messages", "agent_sessions", "agent_tasks",
            "agent_tool_calls", "agent_transcript", "chat_search", "credibility_events", "logs", "memory_provider_items", "meta", "news_article_assets", "news_articles",
            "news_sources", "notifications", "orders", "search_chunks", "secrets", "settings", "strategies",
            "strategy_discovery_cycles", "strategy_knowledge", "trade_lessons", "trading_patterns", "vectors",
        ];

        using var connection = temp.Database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE '%_fts%' ORDER BY name;";
        var actual = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                actual.Add(reader.GetString(0));
            }
        }

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void The_chat_search_triggers_and_index_exist()
    {
        using var temp = new TempDatabase();

        var triggers = new List<string>();
        using (var connection = temp.Database.Open())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'trigger' AND name LIKE '%chat_search%' ORDER BY name;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                triggers.Add(reader.GetString(0));
            }
        }

        Assert.Equal(
            [
                "agent_session_messages_chat_search_insert", "agent_session_messages_chat_search_remove",
                "agent_session_messages_chat_search_update", "chat_search_fts_delete", "chat_search_fts_insert", "chat_search_fts_update",
            ],
            triggers);
        Assert.Equal(1, temp.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'ix_chat_search_session';"));
        Assert.Equal(1, temp.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE name = 'chat_search_fts' AND sql LIKE '%remove_diacritics 2%';"));
    }

    [Fact]
    public void Dead_tables_of_the_old_model_are_not_created()
    {
        using var temp = new TempDatabase();

        var count = temp.Scalar<long>(
            "SELECT count(*) FROM sqlite_master WHERE name IN ('grid_bots', 'trades', 'market_data', 'users', 'knowledge_chunks', 'knowledge_edges');");

        Assert.Equal(0, count);
    }

    [Fact]
    public void Full_text_index_follows_inserts_updates_and_deletes()
    {
        using var temp = new TempDatabase();
        var id = Ids.NewId();
        temp.Execute(
            """
            INSERT INTO strategy_knowledge (id, name, description, entry_rules, exit_rules, risk_params, created_at, updated_at)
            VALUES ($id, 'Range breakout', 'Buy the breakout above resistance', '{}', '{}', '{}', $now, $now);
            """,
            ("$id", id),
            ("$now", Now));
        temp.Execute(
            "INSERT INTO vectors (kind, item_id, embedder, hash, dim, data, updated_at) VALUES ('strategy_knowledge', $id, 'test', 'h', 1, x'00000000', $now);",
            ("$id", id),
            ("$now", Now));

        Assert.Equal(id, Search(temp, "breakout"));
        Assert.Equal(id, Search(temp, "resistance"));

        temp.Execute("UPDATE strategy_knowledge SET description = 'Fade the move back into the range' WHERE id = $id;", ("$id", id));

        Assert.Null(Search(temp, "resistance"));
        Assert.Equal(id, Search(temp, "fade"));

        temp.Execute("DELETE FROM strategy_knowledge WHERE id = $id;", ("$id", id));

        Assert.Null(Search(temp, "breakout"));
        Assert.Equal(0, temp.Scalar<long>("SELECT count(*) FROM vectors;"));
    }

    [Fact]
    public void A_changed_text_drops_the_embedding_and_an_unchanged_one_keeps_it()
    {
        using var temp = new TempDatabase();
        var lesson = Ids.NewId();
        var memory = Ids.NewId();
        temp.Execute(
            """
            INSERT INTO trade_lessons (id, outcome, profit_pct, lesson_summary, market_context, symbol, side, entry_price, exit_price, created_at)
            VALUES ($lesson, 'loss', -2.5, 'Entered before the retest.', '{}', 'BTC-USDT', 'buy', 100, 97.5, $now);
            INSERT INTO agent_memories (id, category, content, tags, created_at, updated_at)
            VALUES ($memory, 'general', 'The user trades spot only.', '["spot"]', $now, $now);
            INSERT INTO vectors (kind, item_id, embedder, hash, dim, data, updated_at) VALUES
                ('trade_lesson', $lesson, 'test', 'h', 1, x'00000000', $now),
                ('agent_memory', $memory, 'test', 'h', 1, x'00000000', $now);
            """,
            ("$lesson", lesson),
            ("$memory", memory),
            ("$now", Now));

        // Columns the search does not read, and the same text written again: the vectors still stand.
        temp.Execute("UPDATE trade_lessons SET profit_amount = -25, lesson_summary = lesson_summary WHERE id = $id;", ("$id", lesson));
        temp.Execute("UPDATE agent_memories SET pinned = 1, content = content, updated_at = $now + 1 WHERE id = $id;", ("$id", memory), ("$now", Now));
        Assert.Equal(2, temp.Scalar<long>("SELECT count(*) FROM vectors;"));

        temp.Execute("UPDATE trade_lessons SET lesson_summary = 'Wait for the retest.' WHERE id = $id;", ("$id", lesson));
        Assert.Equal("agent_memory", temp.Scalar<string>("SELECT group_concat(kind) FROM vectors;"));

        // For a memory the tags and the category are searched too.
        temp.Execute("UPDATE agent_memories SET tags = '[\"spot\",\"rules\"]' WHERE id = $id;", ("$id", memory));
        Assert.Equal(0, temp.Scalar<long>("SELECT count(*) FROM vectors;"));
    }

    [Fact]
    public void The_pieces_of_a_strategy_are_searched_and_go_when_its_text_changes_or_it_is_deleted()
    {
        using var temp = new TempDatabase();
        var id = Ids.NewId();
        temp.Execute(
            """
            INSERT INTO strategy_knowledge (id, name, description, entry_rules, exit_rules, risk_params, created_at, updated_at)
            VALUES ($id, 'Range breakout', 'Buy the breakout above resistance', '{}', '{}', '{}', $now, $now);
            """,
            ("$id", id),
            ("$now", Now));
        InsertChunk(temp, id, 0, "Enter when the candle closes above the range high.");
        InsertChunk(temp, id, 1, "Leave when price falls back under the range midpoint.");

        Assert.Equal(1, SearchChunks(temp, "midpoint"));
        temp.Execute("UPDATE search_chunks SET text = 'Leave at twice the risk.' WHERE item_id = $id AND position = 1;", ("$id", id));
        Assert.Equal(0, SearchChunks(temp, "midpoint"));
        Assert.Equal(1, SearchChunks(temp, "twice"));

        // One piece per position, and only of a kind the table knows.
        Assert.Contains("UNIQUE", Assert.Throws<SqliteException>(() => InsertChunk(temp, id, 1, "Again.")).Message, StringComparison.Ordinal);
        Assert.Contains("CHECK", Assert.Throws<SqliteException>(() => InsertChunk(temp, id, 0, "A memory.", "agent_memory")).Message, StringComparison.Ordinal);

        // The pieces were cut from the old text: a new text leaves none behind.
        temp.Execute("UPDATE strategy_knowledge SET description = 'Fade the move back into the range' WHERE id = $id;", ("$id", id));
        Assert.Equal(0, temp.Scalar<long>("SELECT count(*) FROM search_chunks;"));
        Assert.Equal(0, SearchChunks(temp, "twice"));

        InsertChunk(temp, id, 0, "Sell the upper band.");
        temp.Execute("DELETE FROM strategy_knowledge WHERE id = $id;", ("$id", id));
        Assert.Equal(0, temp.Scalar<long>("SELECT count(*) FROM search_chunks;"));
        Assert.Equal(0, SearchChunks(temp, "band"));
    }

    [Fact]
    public void A_memory_starts_unseen_and_a_session_starts_with_nothing_read()
    {
        using var temp = new TempDatabase();
        temp.Execute(
            """
            INSERT INTO agent_sessions (id, started_at) VALUES ('aaaaaaaaaaaaaaaaaaaaaaaa', $now);
            INSERT INTO agent_memories (id, category, content, created_at, updated_at) VALUES ('bbbbbbbbbbbbbbbbbbbbbbbb', 'general', 'A fact.', $now, $now);
            """,
            ("$now", Now));

        Assert.Equal(1, temp.Scalar<long>("SELECT count(*) FROM agent_memories WHERE seen_at IS NULL;"));
        Assert.Equal(0, temp.Scalar<long>("SELECT memory_saved_through FROM agent_sessions;"));
        Assert.Equal(1, temp.Scalar<long>("SELECT \"notnull\" FROM pragma_table_info('agent_sessions') WHERE name = 'memory_saved_through';"));
        Assert.Equal("INTEGER", temp.Scalar<string>("SELECT type FROM pragma_table_info('agent_memories') WHERE name = 'seen_at';"));
    }

    [Theory]
    [InlineData("agent_sessions", "purpose", "'haunted'")]
    [InlineData("agent_memories", "origin", "'stranger'")]
    [InlineData("agent_memories", "pinned", "2")]
    [InlineData("strategy_knowledge", "origin", "'task'")]
    public void A_value_the_new_columns_do_not_know_is_refused(string table, string column, string value)
    {
        using var temp = new TempDatabase();
        temp.Execute(
            """
            INSERT INTO agent_sessions (id, started_at) VALUES ('aaaaaaaaaaaaaaaaaaaaaaaa', $now);
            INSERT INTO agent_memories (id, category, content, created_at, updated_at) VALUES ('bbbbbbbbbbbbbbbbbbbbbbbb', 'general', 'A fact.', $now, $now);
            INSERT INTO strategy_knowledge (id, name, description, entry_rules, exit_rules, risk_params, created_at, updated_at)
            VALUES ('cccccccccccccccccccccccc', 'Breakout', 'Buy it.', '{}', '{}', '{}', $now, $now);
            """,
            ("$now", Now));

        // The names come from the test's own data, never from input.
        var error = Assert.Throws<SqliteException>(() => temp.Execute($"UPDATE {table} SET {column} = {value};"));

        Assert.Contains("CHECK", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("'mem0'", "'provider_fact'", "'[]'")]
    [InlineData("''", "'agent_memory'", "'[]'")]
    [InlineData("'mem0'", "'agent_memory'", "'not json'")]
    [InlineData("'mem0'", "'agent_memory'", "'{\"id\":1}'")]
    public void The_provider_ledger_takes_the_apps_kinds_and_a_list_of_ids_only(string provider, string kind, string ids)
    {
        using var temp = new TempDatabase();

        // The values come from the test's own data, never from input.
        var error = Assert.Throws<SqliteException>(() => temp.Execute(
            $"INSERT INTO memory_provider_items (provider, kind, item_id, provider_ids, synced_at) VALUES ({provider}, {kind}, 'i1', {ids}, 1);"));

        Assert.Contains("CHECK", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_ledger_row_has_one_place_per_provider_kind_and_item_and_starts_unconfirmed()
    {
        using var temp = new TempDatabase();
        temp.Execute("INSERT INTO memory_provider_items (provider, kind, item_id, synced_at) VALUES ('mem0', 'agent_memory', 'i1', 1);");
        temp.Execute("INSERT INTO memory_provider_items (provider, kind, item_id, synced_at) VALUES ('other', 'agent_memory', 'i1', 1);");

        var error = Assert.Throws<SqliteException>(() =>
            temp.Execute("INSERT INTO memory_provider_items (provider, kind, item_id, synced_at) VALUES ('mem0', 'agent_memory', 'i1', 2);"));

        Assert.Contains("UNIQUE", error.Message, StringComparison.Ordinal);
        Assert.Equal("[]|", temp.Scalar<string>("SELECT provider_ids || '|' || hash FROM memory_provider_items WHERE provider = 'mem0';"));
    }

    [Fact]
    public void Message_must_belong_to_an_existing_session()
    {
        using var temp = new TempDatabase();

        var error = Assert.Throws<SqliteException>(() => InsertMessage(temp, Ids.NewId(), sessionId: Ids.NewId()));

        Assert.Contains("FOREIGN KEY", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deleting_a_session_removes_its_messages_and_tool_calls()
    {
        using var temp = new TempDatabase();
        var sessionId = Ids.NewId();
        var messageId = Ids.NewId();
        temp.Execute("INSERT INTO agent_sessions (id, started_at) VALUES ($id, $now);", ("$id", sessionId), ("$now", Now));
        InsertMessage(temp, messageId, sessionId);
        temp.Execute(
            """
            INSERT INTO agent_tool_calls (id, message_id, position, tool_use_id, name, created_at, updated_at)
            VALUES ($id, $message, 0, 'toolu_1', 'mcp__okx__place_order', $now, $now);
            """,
            ("$id", Ids.NewId()),
            ("$message", messageId),
            ("$now", Now));

        temp.Execute("DELETE FROM agent_sessions WHERE id = $id;", ("$id", sessionId));

        Assert.Equal(0, temp.Scalar<long>("SELECT count(*) FROM agent_session_messages;"));
        Assert.Equal(0, temp.Scalar<long>("SELECT count(*) FROM agent_tool_calls;"));
    }

    [Fact]
    public void Deleting_a_session_keeps_its_orders_but_clears_the_link()
    {
        using var temp = new TempDatabase();
        var sessionId = Ids.NewId();
        var orderId = Ids.NewId();
        temp.Execute("INSERT INTO agent_sessions (id, started_at) VALUES ($id, $now);", ("$id", sessionId), ("$now", Now));
        InsertOrder(temp, orderId, idempotencyKey: null, sessionId: sessionId);

        temp.Execute("DELETE FROM agent_sessions WHERE id = $id;", ("$id", sessionId));

        Assert.Equal(1, temp.Scalar<long>("SELECT count(*) FROM orders WHERE id = $id AND agent_session_id IS NULL;", ("$id", orderId)));
    }

    [Fact]
    public void A_second_order_with_the_same_idempotency_key_is_refused()
    {
        using var temp = new TempDatabase();
        var key = $"s{Ids.NewId()}-0a1b";
        InsertOrder(temp, Ids.NewId(), key);

        var error = Assert.Throws<SqliteException>(() => InsertOrder(temp, Ids.NewId(), key));

        Assert.Contains("UNIQUE", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Orders_without_an_idempotency_key_do_not_collide(string? key)
    {
        using var temp = new TempDatabase();

        InsertOrder(temp, Ids.NewId(), key);
        InsertOrder(temp, Ids.NewId(), key);

        Assert.Equal(2, temp.Scalar<long>("SELECT count(*) FROM orders;"));
    }

    [Fact]
    public void Unknown_enum_value_is_refused()
    {
        using var temp = new TempDatabase();

        var error = Assert.Throws<SqliteException>(
            () => temp.Execute(
                """
                INSERT INTO orders (id, symbol, side, order_type, status, quantity, source, created_at, updated_at)
                VALUES ($id, 'BTC-USDT', 'buy', 'market', 'teleported', 1, 'atk_mirror', $now, $now);
                """,
                ("$id", Ids.NewId()),
                ("$now", Now)));

        Assert.Contains("CHECK", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_json_is_refused()
    {
        using var temp = new TempDatabase();

        Assert.Throws<SqliteException>(
            () => temp.Execute("INSERT INTO settings (key, value, updated_at) VALUES ('k', '{not json', $now);", ("$now", Now)));
    }

    [Fact]
    public void Text_in_a_number_column_is_refused()
    {
        using var temp = new TempDatabase();

        // STRICT tables: SQLite would otherwise store the text silently.
        Assert.Throws<SqliteException>(
            () => temp.Execute("INSERT INTO settings (key, value, updated_at) VALUES ('k', '1', 'yesterday');"));
    }

    private static string? Search(TempDatabase temp, string term) =>
        temp.Scalar<string>(
            """
            SELECT k.id FROM strategy_knowledge_fts AS f
            JOIN strategy_knowledge AS k ON k.seq = f.rowid
            WHERE strategy_knowledge_fts MATCH $term;
            """,
            ("$term", term));

    private static long SearchChunks(TempDatabase temp, string term) =>
        temp.Scalar<long>("SELECT count(*) FROM search_chunks_fts WHERE search_chunks_fts MATCH $term;", ("$term", term));

    private static void InsertChunk(TempDatabase temp, string itemId, int position, string text, string kind = "strategy_knowledge") =>
        temp.Execute(
            "INSERT INTO search_chunks (kind, item_id, position, text, source_hash) VALUES ($kind, $item, $position, $text, 'h');",
            ("$kind", kind),
            ("$item", itemId),
            ("$position", position),
            ("$text", text));

    private static void InsertMessage(TempDatabase temp, string id, string sessionId) =>
        temp.Execute(
            """
            INSERT INTO agent_session_messages (id, session_id, role, content, timestamp, created_at, updated_at)
            VALUES ($id, $session, 'user', 'hello', $now, $now, $now);
            """,
            ("$id", id),
            ("$session", sessionId),
            ("$now", Now));

    private static void InsertOrder(TempDatabase temp, string id, string? idempotencyKey, string? sessionId = null) =>
        temp.Execute(
            """
            INSERT INTO orders (id, execution_idempotency_key, symbol, side, order_type, quantity, source, agent_session_id, created_at, updated_at)
            VALUES ($id, $key, 'BTC-USDT', 'buy', 'market', 0, 'atk_mirror', $session, $now, $now);
            """,
            ("$id", id),
            ("$key", idempotencyKey),
            ("$session", sessionId),
            ("$now", Now));
}
