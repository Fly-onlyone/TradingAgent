namespace TradingAgent.Agent.Memory;

/// <summary>Tells whether an outside memory provider extracts facts from chats right now.</summary>
/// <remarks>
/// When it does, <see cref="MemoryAutoSaver"/> stands down for chats: two readers of the same chat would
/// save the same fact twice, in different words, and pay for it twice.
/// </remarks>
public interface IChatFactExtraction
{
    /// <summary>True while the provider is ready and has a chat model to extract with.</summary>
    bool ExtractsFromChats { get; }
}

/// <summary>No outside provider: the auto-saver reads every chat itself.</summary>
public sealed class NoChatFactExtraction : IChatFactExtraction
{
    public static NoChatFactExtraction Instance { get; } = new();

    public bool ExtractsFromChats => false;
}
