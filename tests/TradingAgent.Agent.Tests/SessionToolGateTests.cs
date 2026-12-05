using Microsoft.Extensions.Logging.Abstractions;
using TradingAgent.Agent.Models;
using TradingAgent.Agent.Runs;
using TradingAgent.Agent.Tools;
using TradingAgent.Core.Agent;
using Xunit;

namespace TradingAgent.Agent.Tests;

public sealed class SessionToolGateTests : IDisposable
{
    private readonly AgentStore _store = new();
    private readonly FakeTool _tool = new("probe", "The tool ran.");
    private readonly ToolHost _host;

    public SessionToolGateTests()
    {
        _host = new ToolHost([_tool], [new SessionToolGate(_store.Sessions)], NullLogger<ToolHost>.Instance);
    }

    public void Dispose() => _store.Dispose();

    [Theory]
    [InlineData(SessionPurpose.Memory)]
    [InlineData(SessionPurpose.Consolidation)]
    public async Task A_run_that_writes_or_merges_memories_can_call_no_tool(SessionPurpose purpose)
    {
        var session = _store.Sessions.Create(SessionKind.Subagent, "Hidden", purpose: purpose);

        var outcome = await InvokeAsync(session.Id);

        Assert.Equal((ToolCallStatus.Denied, SessionToolGate.Refusal), (outcome.Status, outcome.Content));
        Assert.Empty(_tool.Inputs);
    }

    [Theory]
    [InlineData(SessionPurpose.Chat)]
    [InlineData(SessionPurpose.Task)]
    [InlineData(SessionPurpose.Discovery)]
    [InlineData(SessionPurpose.Import)]
    public async Task Every_other_session_calls_its_tools_as_before(SessionPurpose purpose)
    {
        var session = _store.Sessions.Create(purpose: purpose);

        var outcome = await InvokeAsync(session.Id);

        Assert.Equal((ToolCallStatus.Succeeded, "The tool ran."), (outcome.Status, outcome.Content));
        Assert.Single(_tool.Inputs);
    }

    [Fact]
    public async Task A_call_whose_session_cannot_be_found_is_refused_with_a_sentence_the_model_can_act_on()
    {
        var outcome = await InvokeAsync("no-such-session");

        Assert.Equal((ToolCallStatus.Denied, SessionToolGate.NoSession), (outcome.Status, outcome.Content));
        Assert.Empty(_tool.Inputs);
    }

    [Fact]
    public async Task A_call_that_arrives_after_its_hidden_session_was_deleted_is_not_judged_as_a_chats()
    {
        var session = _store.Sessions.Create(SessionKind.Subagent, "Hidden", purpose: SessionPurpose.Memory);
        Assert.True(_store.Sessions.Delete(session.Id));

        var outcome = await InvokeAsync(session.Id);

        Assert.Equal((ToolCallStatus.Denied, SessionToolGate.NoSession), (outcome.Status, outcome.Content));
        Assert.Empty(_tool.Inputs);
    }

    [Fact]
    public async Task The_model_loop_gets_the_refusal_as_the_result_of_its_call()
    {
        var model = new ScriptedModel()
            .Calls(string.Empty, new ToolRequest("toolu_1", "probe", "{}"))
            .Says("""{"memories":[]}""");
        var runtime = new ModelLoopRuntime(model, _host, _store.Transcript, new FixedPrompt(), "scripted-1", "high");
        var runner = new AgentRunner(
            _store.Sessions,
            _store.Messages,
            _store.Events,
            new FixedResolver(new ResolvedRuntime(runtime, AgentWire.Anthropic, AgentWire.ApiKey)),
            NullLogger<AgentRunner>.Instance);
        var session = _store.Sessions.Create(SessionKind.Subagent, "Hidden", purpose: SessionPurpose.Memory);

        var result = await runner.RunAsync(session.Id, "Read this conversation.", TestContext.Current.CancellationToken);

        var call = Assert.Single(result.Reply!.ToolCalls);
        Assert.Equal((MessageStatus.Complete, ToolCallStatus.Denied), (result.Reply.Status, call.Status));
        Assert.Empty(_tool.Inputs);
    }

    private Task<ToolOutcome> InvokeAsync(string sessionId) =>
        _host.InvokeAsync(new ToolRequest("toolu_1", "probe", "{}"), new ToolContext(sessionId, "message", "toolu_1"), TestContext.Current.CancellationToken);
}
