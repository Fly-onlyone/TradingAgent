using System.Text.Json;
using TradingAgent.Core.Agent;
using TradingAgent.Data.Agent;

namespace TradingAgent.Agent.Tools;

/// <summary>
/// Refuses every tool call of a run that writes or merges memories (a session of purpose
/// <see cref="SessionPurpose.Memory"/> or <see cref="SessionPurpose.Consolidation"/>).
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
/// A session that cannot be found is let through. This gate knows only about the two purposes; whether
/// a call without a session may run is for the tool and the other gates to say.
/// </para>
/// </remarks>
public sealed class SessionToolGate(AgentSessionRepository sessions) : IToolGate
{
    /// <summary>What the model is told when a call is refused.</summary>
    public const string Refusal =
        "This run cannot call tools. It reads what it was given and answers in text. Answer without a tool.";

    public ValueTask<GateDecision> CheckAsync(string toolName, JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ValueTask.FromResult(
            sessions.Get(context.SessionId) is { Purpose: SessionPurpose.Memory or SessionPurpose.Consolidation }
                ? GateDecision.Deny(Refusal)
                : GateDecision.Allow);
    }
}
