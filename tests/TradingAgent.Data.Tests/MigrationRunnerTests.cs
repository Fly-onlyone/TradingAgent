using TradingAgent.Data.Agent;
using TradingAgent.Data.Knowledge;
using Xunit;

namespace TradingAgent.Data.Tests;

public sealed class MigrationRunnerTests
{
    [Fact]
    public void Embedded_migrations_are_numbered_from_one_without_gaps()
    {
        var migrations = MigrationRunner.LoadEmbedded();

        Assert.NotEmpty(migrations);
        Assert.Equal(Enumerable.Range(1, migrations.Count), migrations.Select(m => m.Version));
        Assert.Equal("initial", migrations[0].Name);
    }

    [Fact]
    public void Initialize_brings_a_new_file_to_the_newest_version_and_is_idempotent()
    {
        using var temp = new TempDatabase();
        var expected = MigrationRunner.LoadEmbedded().Count;

        Assert.Equal(expected, temp.Database.SchemaVersion);

        temp.Database.Initialize();
        using var connection = temp.Database.Open();

        Assert.Equal(0, MigrationRunner.Apply(connection, MigrationRunner.LoadEmbedded()));
        Assert.Equal(expected, temp.Database.SchemaVersion);
        Assert.Equal("wal", temp.Scalar<string>("PRAGMA journal_mode;"));
    }

    [Fact]
    public void A_database_of_version_two_gets_purposes_origins_and_a_wider_memory_index()
    {
        using var temp = new TempDatabase(initialize: false);
        using (var connection = temp.Database.Open())
        {
            Assert.Equal(2, MigrationRunner.Apply(connection, [.. MigrationRunner.LoadEmbedded().Take(2)]));
        }

        // Written the way version 2 of the app wrote them. Ids: s = session, m = memory, k = strategy.
        temp.Execute(
            """
            INSERT INTO agent_sessions (id, session_kind, title, started_at) VALUES
                ('s00000000000000000000001', 'chat', 'About leverage', 1),
                ('s00000000000000000000002', 'task_run', 'Task: Morning review', 1),
                ('s00000000000000000000003', 'task_run', 'Strategy discovery', 1),
                ('s00000000000000000000004', 'chat', 'Import a strategy', 1);
            INSERT INTO strategy_discovery_cycles (id, explorer_session_id, started_at) VALUES
                ('c00000000000000000000001', 's00000000000000000000003', 1),
                ('c00000000000000000000002', NULL, 1);

            INSERT INTO agent_memories (id, category, content, tags, session_id, created_at, updated_at) VALUES
                ('m00000000000000000000001', 'preference', 'Typed on the Memory page.', '["solana"]', NULL, 1, 1),
                ('m00000000000000000000002', 'general', 'Saved in a chat.', '[]', 's00000000000000000000001', 1, 1),
                ('m00000000000000000000003', 'general', 'Saved by a task.', '[]', 's00000000000000000000002', 1, 1),
                ('m00000000000000000000004', 'general', 'Saved by a discovery.', '[]', 's00000000000000000000003', 1, 1),
                ('m00000000000000000000005', 'watchlist', 'Saved by an import.', '[]', 's00000000000000000000004', 1, 1);
            -- A task memory whose session was deleted since.
            INSERT INTO agent_memories (id, category, content, tags, session_id, source, created_at, updated_at) VALUES
                ('m00000000000000000000006', 'general', 'Saved by a task, session gone.', '[]', NULL, 'task', 1, 1);
            INSERT INTO vectors (kind, item_id, embedder, hash, dim, data, updated_at)
            VALUES ('agent_memory', 'm00000000000000000000001', 'test', 'h', 1, x'00000000', 1);

            INSERT INTO strategy_knowledge (id, name, description, entry_rules, exit_rules, risk_params, source_session_id, created_at, updated_at) VALUES
                ('k00000000000000000000001', 'Typed', 'By the user.', '{}', '{}', '{}', NULL, 1, 1),
                ('k00000000000000000000002', 'Chat', 'By the agent.', '{}', '{}', '{}', 's00000000000000000000001', 1, 1),
                ('k00000000000000000000003', 'Imported', 'From a page.', '{}', '{}', '{}', 's00000000000000000000004', 1, 1),
                ('k00000000000000000000004', 'Found', 'By discovery.', '{}', '{}', '{}', 's00000000000000000000003', 1, 1),
                ('k00000000000000000000005', 'Found long ago', 'Its session is deleted.', '{}', '{}', '{}', NULL, 1, 1);
            INSERT INTO strategies (id, name, knowledge_id, auto_discovered, created_at, updated_at) VALUES
                ('t00000000000000000000001', 'Typed', 'k00000000000000000000001', 0, 1, 1),
                ('t00000000000000000000002', 'Chat', 'k00000000000000000000002', 0, 1, 1),
                ('t00000000000000000000003', 'Imported', 'k00000000000000000000003', 0, 1, 1),
                ('t00000000000000000000004', 'Found', 'k00000000000000000000004', 1, 1, 1),
                ('t00000000000000000000005', 'Found long ago', 'k00000000000000000000005', 1, 1, 1);
            """);

        temp.Database.Initialize();

        Assert.Equal(MigrationRunner.LoadEmbedded().Count, temp.Database.SchemaVersion);
        Assert.Equal(
            "chat,task,discovery,import",
            temp.Scalar<string>("SELECT group_concat(purpose) FROM (SELECT purpose FROM agent_sessions ORDER BY id);"));
        Assert.Equal(
            "user,agent_chat,task,task,task,task",
            temp.Scalar<string>("SELECT group_concat(origin) FROM (SELECT origin FROM agent_memories ORDER BY id);"));
        Assert.Equal(
            "user,agent_chat,import,discovery,discovery",
            temp.Scalar<string>("SELECT group_concat(origin) FROM (SELECT origin FROM strategy_knowledge ORDER BY id);"));
        Assert.Equal(0, temp.Scalar<long>("SELECT count(*) FROM agent_memories WHERE pinned <> 0 OR replaced_at IS NOT NULL OR replaced_by IS NOT NULL;"));

        // What was there before is searched by tag and by category, without being written again.
        Assert.Equal("m00000000000000000000001", MemoryMatch(temp, "solana"));
        Assert.Equal("m00000000000000000000005", MemoryMatch(temp, "watchlist"));
        // The backfill changed no text, so no embedding was thrown away.
        Assert.Equal(1, temp.Scalar<long>("SELECT count(*) FROM vectors;"));
    }

    [Fact]
    public void A_database_of_version_three_has_its_messages_indexed_by_the_backfill()
    {
        using var temp = new TempDatabase(initialize: false);
        using (var connection = temp.Database.Open())
        {
            Assert.Equal(3, MigrationRunner.Apply(connection, [.. MigrationRunner.LoadEmbedded().Take(3)]));
        }

        temp.Execute(
            """
            INSERT INTO agent_sessions (id, session_kind, title, started_at, purpose) VALUES
                ('s00000000000000000000001', 'chat', 'About leverage', 1, 'chat');
            INSERT INTO agent_session_messages (id, session_id, role, content, timestamp, status, created_at, updated_at) VALUES
                ('m00000000000000000000001', 's00000000000000000000001', 'user', 'How much leverage on solana?', 10, 'complete', 10, 10),
                ('m00000000000000000000002', 's00000000000000000000001', 'assistant', 'Two times at most.', 11, 'complete', 11, 11),
                ('m00000000000000000000003', 's00000000000000000000001', 'assistant', 'Half written about solana', 12, 'running', 12, 12),
                ('m00000000000000000000004', 's00000000000000000000001', 'assistant', '  ', 13, 'failed', 13, 13),
                ('m00000000000000000000005', 's00000000000000000000001', 'system', 'A system note about solana', 14, 'complete', 14, 14);
            """);

        temp.Database.Initialize();

        Assert.Equal(MigrationRunner.LoadEmbedded().Count, temp.Database.SchemaVersion);
        Assert.Equal(
            "m00000000000000000000001,m00000000000000000000002",
            temp.Scalar<string>("SELECT group_concat(message_id) FROM (SELECT message_id FROM chat_search ORDER BY timestamp);"));
        Assert.Equal(
            "m00000000000000000000001",
            temp.Scalar<string>(
                "SELECT cs.message_id FROM chat_search_fts JOIN chat_search cs ON cs.seq = chat_search_fts.rowid WHERE chat_search_fts MATCH 'solana';"));
        // The unfinished reply enters the index when it finishes.
        temp.Execute("UPDATE agent_session_messages SET status = 'complete' WHERE id = 'm00000000000000000000003';");
        Assert.Equal(2, temp.Scalar<long>("SELECT count(*) FROM chat_search_fts WHERE chat_search_fts MATCH 'solana';"));
    }

    [Fact]
    public void A_database_of_version_four_keeps_its_rows_and_none_of_its_chats_is_read_for_memories()
    {
        using var temp = new TempDatabase(initialize: false);
        using (var connection = temp.Database.Open())
        {
            Assert.Equal(4, MigrationRunner.Apply(connection, [.. MigrationRunner.LoadEmbedded().Take(4)]));
        }

        temp.Execute(
            """
            INSERT INTO agent_sessions (id, session_kind, title, started_at, purpose) VALUES
                ('s00000000000000000000001', 'chat', 'About leverage', 1, 'chat'),
                ('s00000000000000000000002', 'chat', 'Never written in', 1, 'chat');
            INSERT INTO agent_session_messages (id, session_id, role, content, timestamp, status, created_at, updated_at) VALUES
                ('m00000000000000000000001', 's00000000000000000000001', 'user', 'I never use more than 2x leverage.', 10, 'complete', 10, 10),
                ('m00000000000000000000002', 's00000000000000000000001', 'assistant', 'Noted.', 11, 'complete', 11, 11);
            INSERT INTO agent_memories (id, category, content, origin, pinned, created_at, updated_at) VALUES
                ('a00000000000000000000001', 'preference', 'The user never uses more than 2x leverage.', 'agent_chat', 1, 5, 6);
            """);

        temp.Database.Initialize();

        Assert.Equal(MigrationRunner.LoadEmbedded().Count, temp.Database.SchemaVersion);
        // The rows are as they were.
        Assert.Equal(2, temp.Scalar<long>("SELECT count(*) FROM agent_session_messages;"));
        Assert.Equal(
            "preference|The user never uses more than 2x leverage.|agent_chat|1|5|6",
            temp.Scalar<string>("SELECT category || '|' || content || '|' || origin || '|' || pinned || '|' || created_at || '|' || updated_at FROM agent_memories;"));
        // What was there counts as seen, and as read: the cursor stands on the last message.
        Assert.Equal(1, temp.Scalar<long>("SELECT count(*) FROM agent_memories WHERE seen_at IS NOT NULL;"));
        Assert.Equal(11, temp.Scalar<long>("SELECT memory_saved_through FROM agent_sessions WHERE id = 's00000000000000000000001';"));
        Assert.Equal(0, temp.Scalar<long>("SELECT memory_saved_through FROM agent_sessions WHERE id = 's00000000000000000000002';"));
        var chats = new MemoryCursorRepository(temp.Database);
        Assert.Empty(chats.Unread());

        // What is said after the upgrade is after the cursor.
        temp.Execute(
            """
            INSERT INTO agent_session_messages (id, session_id, role, content, timestamp, status, created_at, updated_at) VALUES
                ('m00000000000000000000003', 's00000000000000000000001', 'user', 'And I only trade spot.', 12, 'complete', 12, 12);
            """);
        Assert.Equal("s00000000000000000000001", Assert.Single(chats.Unread()).SessionId);
        Assert.Equal("m00000000000000000000003", Assert.Single(chats.After("s00000000000000000000001", 11, 40)).MessageId);
    }

    [Fact]
    public void A_database_of_version_five_keeps_its_rows_and_gets_an_empty_provider_ledger()
    {
        using var temp = new TempDatabase(initialize: false);
        using (var connection = temp.Database.Open())
        {
            Assert.Equal(5, MigrationRunner.Apply(connection, [.. MigrationRunner.LoadEmbedded().Take(5)]));
        }

        temp.Execute(
            """
            INSERT INTO agent_memories (id, category, content, origin, pinned, created_at, updated_at, seen_at) VALUES
                ('a00000000000000000000001', 'preference', 'The user never uses more than 2x leverage.', 'user', 1, 5, 6, 7);
            INSERT INTO strategy_knowledge (id, name, description, entry_rules, exit_rules, risk_params, origin, created_at, updated_at) VALUES
                ('k00000000000000000000001', 'Breakout', 'Buy it.', '{}', '{}', '{}', 'import', 1, 1);
            """);

        temp.Database.Initialize();

        Assert.Equal(MigrationRunner.LoadEmbedded().Count, temp.Database.SchemaVersion);
        Assert.Equal(
            "preference|The user never uses more than 2x leverage.|user|1|5|6|7",
            temp.Scalar<string>("SELECT category || '|' || content || '|' || origin || '|' || pinned || '|' || created_at || '|' || updated_at || '|' || seen_at FROM agent_memories;"));
        Assert.Equal("import", temp.Scalar<string>("SELECT origin FROM strategy_knowledge;"));
        // Nothing was fed to a provider before: the first pass sends everything.
        Assert.Equal(0, temp.Scalar<long>("SELECT count(*) FROM memory_provider_items;"));

        var ledger = new SqliteMemoryProviderLedger(temp.Database, TimeProvider.System);
        ledger.Record("mem0", "agent_memory", "a00000000000000000000001", ["kit-1"]);
        Assert.Equal(["kit-1"], ledger.Find("mem0", "agent_memory", "a00000000000000000000001"));
    }

    [Fact]
    public void Only_migrations_newer_than_the_database_run()
    {
        using var temp = new TempDatabase(initialize: false);
        using var connection = temp.Database.Open();
        Migration[] migrations =
        [
            new(1, "a", "CREATE TABLE a (x INTEGER);"),
            new(2, "b", "CREATE TABLE b (x INTEGER);"),
        ];

        Assert.Equal(1, MigrationRunner.Apply(connection, migrations[..1]));
        Assert.Equal(1, MigrationRunner.Apply(connection, migrations));

        Assert.Equal(2, temp.Scalar<long>("PRAGMA user_version;"));
        Assert.Equal(2, temp.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name IN ('a', 'b');"));
    }

    [Fact]
    public void A_failing_script_leaves_schema_and_version_unchanged()
    {
        using var temp = new TempDatabase(initialize: false);
        using var connection = temp.Database.Open();
        Migration[] migrations =
        [
            new(1, "good", "CREATE TABLE good (x INTEGER);"),
            new(2, "bad", "CREATE TABLE half_done (x INTEGER); INSERT INTO missing_table VALUES (1);"),
        ];

        var error = Assert.Throws<MigrationException>(() => MigrationRunner.Apply(connection, migrations));

        Assert.Contains("0002_bad", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, temp.Scalar<long>("PRAGMA user_version;"));
        Assert.Equal(0, temp.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE name = 'half_done';"));
        Assert.Equal(1, temp.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE name = 'good';"));
    }

    [Fact]
    public void A_gap_in_the_version_sequence_is_refused()
    {
        using var temp = new TempDatabase(initialize: false);
        using var connection = temp.Database.Open();
        Migration[] migrations = [new(1, "a", "SELECT 1;"), new(3, "c", "SELECT 1;")];

        Assert.Throws<MigrationException>(() => MigrationRunner.Apply(connection, migrations));
        Assert.Equal(0, temp.Scalar<long>("PRAGMA user_version;"));
    }

    [Fact]
    public void A_database_from_a_newer_app_is_refused()
    {
        using var temp = new TempDatabase(initialize: false);
        temp.Execute("PRAGMA user_version = 99;");
        using var connection = temp.Database.Open();

        var error = Assert.Throws<MigrationException>(
            () => MigrationRunner.Apply(connection, [new Migration(1, "a", "SELECT 1;")]));

        Assert.Contains("newer version", error.Message, StringComparison.Ordinal);
    }

    private static string? MemoryMatch(TempDatabase temp, string term) =>
        temp.Scalar<string>(
            """
            SELECT group_concat(m.id) FROM agent_memories_fts AS f
            JOIN agent_memories AS m ON m.seq = f.rowid
            WHERE agent_memories_fts MATCH $term;
            """,
            ("$term", term));
}
