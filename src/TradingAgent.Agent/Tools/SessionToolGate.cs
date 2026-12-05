using System.Text.Json;
using TradingAgent.Core.Agent;
using TradingAgent.Data.Agent;

namespace TradingAgent.Agent.Tools;

/// <summary>
/// Refuses every tool call of a run that writes or merges memories (a session of purpose
/// <see cref="SessionPurpose.Memory"/> or <see cref="SessionPurpose.Consolidation"/>), and every call
/// whose session cannot be found.
/// </summary>
/// <remarks>
/// <para>
/// Such a run reads a conversation and answers in text; the app saves what it answers. It needs no
/// tool. With tools it could be talked into fetching a page, searching the chat history or saving a
/// memory under its own hand, by a sentence in the very text it was given to read. A prompt that says
/// "do not call tools" is courtesy; this gate is the guard.
/// </para>
/// <para>
/// The purpose is looked up for every call and nothing is remembered here: a purpose never changes,
/// so there is nothing to release, and a run cannot outlive a block somebody forgot to set.
/// </para>
/// <para>
/// A session that cannot be found is refused too. A hidden session is deleted when its run ends. A
/// call that arrives after that has no purpose to look up any more, and it must not be judged as an
/// ordinary chat's would be. Every run is started for a stored session
/// (<see cref="Runs.AgentRunner"/>), so a call without one is a late call of a run that is over, or
/// of a chat the user deleted meanwhile.
/// </para>
/// </remarks>
public sealed class SessionToolGate(AgentSessionRepository sessions) : IToolGate
{
    /// <summary>What the model is told when a call of a hidden run is refused.</summary>
    public const string Refusal =
        "This run cannot call tools. It reads what it was given and answers in text. Answer without a tool.";

    /// <summary>What the model is told when the session of a call is gone.</summary>
    public const string NoSession =
        "This call was not run: the conversation it belongs to does not exist any more. Call no more tools and end your answer.";

    public ValueTask<GateDecision> CheckAsync(string toolName, JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ValueTask.FromResult(sessions.Get(context.SessionId) switch
        {
            null => GateDecision.Deny(NoSession),
            { Purpose: SessionPurpose.Memory or SessionPurpose.Consolidation } => GateDecision.Deny(Refusal),
            _ => GateDecision.Allow,
        });
    }
}
