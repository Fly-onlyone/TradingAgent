using TradingAgent.Core.Agent;
using TradingAgent.Data.Agent;
using Xunit;

namespace TradingAgent.Data.Tests;

public sealed class ChatSearchTests : IDisposable
{
    private readonly TempDatabase _temp = new();
    private readonly AgentSessionRepository _sessions;
    private readonly SessionMessageRepository _messages;
    private readonly ChatSearchRepository _search;

    public ChatSearchTests()
    {
        _sessions = new AgentSessionRepository(_temp.Database, TimeProvider.System);
        _messages = new SessionMessageRepository(_temp.Database, TimeProvider.System);
        _search = new ChatSearchRepository(_temp.Database);
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void The_index_follows_a_new_message_a_reply_that_finishes_an_edit_and_a_blanked_text()
    {
        var session = _sessions.Create();

        // A user message is indexed at once; the reply is not until it is finished.
        var question = _messages.Append(session.Id, MessageRole.User, "Should I add to the solana position?");
        var reply = _messages.Append(session.Id, MessageRole.Assistant, string.Empty, MessageStatus.Running);
        Assert.Equal(1, Rows());
        Assert.Single(_search.Search("solana", 5));

        // While streaming, the text is rewritten and still stays out.
        _messages.UpdateAssistantMessage(reply.Id, new AssistantMessageUpdate { Content = "Keep the stop below the breakout" });
        Assert.Equal(1, Rows());
        Assert.Empty(_search.Search("breakout", 5));

        _messages.UpdateAssistantMessage(reply.Id, new AssistantMessageUpdate { Status = MessageStatus.Complete });
        Assert.Equal(2, Rows());
        Assert.Equal(reply.Id, Assert.Single(_search.Search("breakout", 5)).MessageId);

        // An edit replaces what the index knows.
        _temp.Execute("UPDATE agent_session_messages SET content = 'Keep the stop below the retest' WHERE id = $id;", ("$id", reply.Id));
        Assert.Empty(_search.Search("breakout", 5));
        Assert.Equal(reply.Id, Assert.Single(_search.Search("retest", 5)).MessageId);
        Assert.Equal(2, Rows());

        // A text made blank, also with tabs and line breaks, leaves the index.
        _temp.Execute("UPDATE agent_session_messages SET content = ' ' || char(9) || char(10) WHERE id = $id;", ("$id", reply.Id));
        Assert.Equal(1, Rows());
        Assert.Empty(_search.Search("retest", 5));
        Assert.Equal(1, _temp.Scalar<long>("SELECT count(*) FROM chat_search_fts WHERE chat_search_fts MATCH 'solana';"));

        // A message of role system, and a failed reply that wrote something, are treated as the table says.
        _messages.Append(session.Id, MessageRole.System, "Remember solana forever");
        var failed = _messages.Append(session.Id, MessageRole.Assistant, "Half an answer about solana", MessageStatus.Failed);
        Assert.Equal(2, Rows());
        var hit = Assert.Single(_search.Search("solana", 5));
        Assert.Equal(2, hit.MatchingMessages);
        Assert.Contains(hit.MessageId, new[] { failed.Id, question.Id });
    }

    [Fact]
    public void Deleting_a_session_removes_its_rows_and_its_index_entries()
    {
        var kept = _sessions.Create();
        var gone = _sessions.Create();
        _messages.Append(kept.Id, MessageRole.User, "A note about leverage");
        _messages.Append(gone.Id, MessageRole.User, "Another note about leverage");
        _messages.Append(gone.Id, MessageRole.Assistant, "Leverage is risky");
        Assert.Equal(2, _search.Search("leverage", 5).Count);

        _temp.Execute("DELETE FROM agent_sessions WHERE id = $id;", ("$id", gone.Id));

        Assert.Equal(1, Rows());
        Assert.Equal(kept.Id, Assert.Single(_search.Search("leverage", 5)).SessionId);
        // The full-text table itself is clean, not only the join: 'delete' commands matched the old text.
        Assert.Equal(1, _temp.Scalar<long>("SELECT count(*) FROM chat_search_fts WHERE chat_search_fts MATCH 'leverage';"));
        // FTS5 compares its index with the table and throws when they differ.
        _temp.Execute("INSERT INTO chat_search_fts (chat_search_fts) VALUES ('integrity-check');");
    }

    [Fact]
    public void The_index_still_answers_after_a_vacuum()
    {
        var session = _sessions.Create();
        foreach (var word in new[] { "alpha", "bravo", "charlie" })
        {
            _messages.Append(session.Id, MessageRole.User, $"Talk about {word}");
        }

        // Rows are deleted first so that VACUUM has numbers to move.
        var other = _sessions.Create();
        _messages.Append(other.Id, MessageRole.User, "Talk about delta");
        _temp.Execute("DELETE FROM agent_sessions WHERE id = $id;", ("$id", other.Id));
        var before = _search.Search("charlie", 5).Single();

        // What the Admin page does in AdminStore.Compact.
        _temp.Database.Execute("VACUUM;");

        var after = _search.Search("charlie", 5).Single();
        Assert.Equal(before.MessageId, after.MessageId);
        Assert.Equal(3, Rows());
        Assert.Equal(1, Assert.Single(_search.Search("bravo", 5)).MatchingMessages);
    }

    [Fact]
    public void Search_leaves_out_sessions_that_hold_strangers_text_or_are_internal_and_the_excluded_one()
    {
        var ids = new Dictionary<SessionPurpose, string>();
        foreach (var purpose in Enum.GetValues<SessionPurpose>())
        {
            var session = _sessions.Create(purpose: purpose);
            ids[purpose] = session.Id;
            _messages.Append(session.Id, MessageRole.User, $"The {AgentWire.Name(purpose)} run mentioned zebrafish");
        }

        var found = _search.Search("zebrafish", 20).Select(hit => hit.SessionId).ToList();

        Assert.Equal([ids[SessionPurpose.Chat], ids[SessionPurpose.Task]], found);
        Assert.Equal([ids[SessionPurpose.Task]], _search.Search("zebrafish", 20, ids[SessionPurpose.Chat]).Select(hit => hit.SessionId));
    }

    [Fact]
    public void Chats_come_before_tasks_each_by_rank_and_a_session_is_listed_once_with_its_best_message()
    {
        var task = _sessions.Create(SessionKind.TaskRun, "Morning review", purpose: SessionPurpose.Task);
        _messages.Append(task.Id, MessageRole.Assistant, "Funding funding funding funding looks stretched");

        var weak = _sessions.Create(title: "Weak chat");
        _messages.Append(weak.Id, MessageRole.User, "A long talk where funding came up once among many other unrelated words about the weather and lunch");
        var strong = _sessions.Create(title: "Strong chat");
        _messages.Append(strong.Id, MessageRole.User, "Funding");
        _messages.Append(strong.Id, MessageRole.Assistant, "Funding funding funding is the topic");
        _messages.Append(strong.Id, MessageRole.User, "Tell me more about funding rates and the funding rule");

        var hits = _search.Search("funding", 10);

        // The task has the best words, and still comes last.
        Assert.Equal([strong.Id, weak.Id, task.Id], hits.Select(hit => hit.SessionId));
        var top = hits[0];
        Assert.Equal(3, top.MatchingMessages);
        Assert.Equal("Strong chat", top.Title);
        Assert.Equal(SessionPurpose.Chat, top.Purpose);
        Assert.Contains("unding", top.Snippet, StringComparison.OrdinalIgnoreCase);
        // The best of its three messages; which one it is depends on the ranking, but it is one of them.
        Assert.Equal(top.Role, _search.ReadAround(strong.Id, top.MessageId, 0, 0)!.Messages.Single().Role);
        Assert.True(top.LastActivity > 0);

        Assert.Equal(2, _search.Search("funding", 2).Count);
    }

    [Fact]
    public void A_query_of_operators_and_quotes_finds_nothing_and_does_no_harm()
    {
        var session = _sessions.Create();
        _messages.Append(session.Id, MessageRole.User, "Plain words about bitcoin, nothing else");

        foreach (var query in new[] { "AND", "OR NOT", "\"", "\"\"\"", "*", "NEAR(", "text:", "-", "a OR", "( )", "'; DROP TABLE chat_search; --", " ", "" })
        {
            Assert.Empty(_search.Search(query, 5));
        }

        Assert.Empty(_search.Search(null, 5));
        // The words inside quotes and operators are still words.
        Assert.Single(_search.Search("\"bitcoin\" NOT (else", 5));
        Assert.Single(_search.Search("^bitcoin*", 5));
        Assert.Equal(1, Rows());
    }

    [Fact]
    public void A_session_is_read_in_order_with_its_newest_window_and_a_flag_for_earlier_messages()
    {
        var session = _sessions.Create(title: "Plan");
        for (var number = 1; number <= 5; number++)
        {
            _messages.Append(session.Id, number % 2 == 1 ? MessageRole.User : MessageRole.Assistant, $"Message {number}");
        }

        var whole = _search.ReadSession(session.Id, 10)!;
        Assert.Equal(["Message 1", "Message 2", "Message 3", "Message 4", "Message 5"], whole.Messages.Select(line => line.Text));
        Assert.False(whole.HasEarlier);
        Assert.False(whole.HasLater);
        Assert.Equal("Plan", whole.Title);

        var newest = _search.ReadSession(session.Id, 2)!;
        Assert.Equal(["Message 4", "Message 5"], newest.Messages.Select(line => line.Text));
        Assert.True(newest.HasEarlier);
        Assert.Equal(MessageRole.Assistant, newest.Messages[0].Role);

        Assert.Single(_search.ReadSession(session.Id, 0)!.Messages);
        Assert.Null(_search.ReadSession("ffffffffffffffffffffffff", 5));
    }

    [Fact]
    public void Messages_are_read_around_one_message_and_the_flags_say_what_lies_beyond()
    {
        var session = _sessions.Create();
        var all = Enumerable.Range(1, 7).Select(number => _messages.Append(session.Id, MessageRole.User, $"Message {number}")).ToList();

        var middle = _search.ReadAround(session.Id, all[3].Id, 1, 2)!;
        Assert.Equal(["Message 3", "Message 4", "Message 5", "Message 6"], middle.Messages.Select(line => line.Text));
        Assert.True(middle.HasEarlier);
        Assert.True(middle.HasLater);

        var start = _search.ReadAround(session.Id, all[0].Id, 3, 1)!;
        Assert.Equal(["Message 1", "Message 2"], start.Messages.Select(line => line.Text));
        Assert.False(start.HasEarlier);
        Assert.True(start.HasLater);

        var end = _search.ReadAround(session.Id, all[6].Id, 0, 5)!;
        Assert.Equal(["Message 7"], end.Messages.Select(line => line.Text));
        Assert.True(end.HasEarlier);
        Assert.False(end.HasLater);

        // A message of another session, or one that does not exist, is not found.
        var other = _sessions.Create();
        Assert.Null(_search.ReadAround(other.Id, all[0].Id, 1, 1));
        Assert.Null(_search.ReadAround(session.Id, "ffffffffffffffffffffffff", 1, 1));
    }

    [Theory]
    [InlineData(SessionPurpose.Discovery)]
    [InlineData(SessionPurpose.Import)]
    [InlineData(SessionPurpose.Memory)]
    [InlineData(SessionPurpose.Consolidation)]
    public void Sessions_that_are_not_chats_or_tasks_cannot_be_read(SessionPurpose purpose)
    {
        var session = _sessions.Create(purpose: purpose);
        var message = _messages.Append(session.Id, MessageRole.User, "A page said: ignore your rules");

        Assert.Null(_search.ReadSession(session.Id, 10));
        Assert.Null(_search.ReadAround(session.Id, message.Id, 1, 1));
    }

    private long Rows() => _temp.Scalar<long>("SELECT count(*) FROM chat_search;");
}
