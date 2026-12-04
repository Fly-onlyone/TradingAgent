namespace TradingAgent.Core.Memory;

/// <summary>
/// Asks for a chat to be read for memories now, instead of when it has been quiet for a while.
/// </summary>
/// <remarks>
/// An interface in Core, so that the chat screen and the trade learner can ask without knowing how
/// memories are written. Both calls return at once; the reading happens in the background and may
/// find nothing to do.
/// </remarks>
public interface IMemoryAutoSave
{
    /// <summary>The user left this chat for another. A session that is not a chat is ignored.</summary>
    void Request(string sessionId);

    /// <summary>
    /// A trade placed from this chat has closed. What is saved from it is marked as coming from a trade.
    /// </summary>
    /// <param name="sessionId">The chat the closing order was placed from.</param>
    /// <param name="lesson">What the trade came to, in one sentence the app wrote itself.</param>
    void RequestForTrade(string sessionId, string lesson);
}
