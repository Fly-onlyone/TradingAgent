using TradingAgent.Agent.Knowledge;
using TradingAgent.Core.Settings;

namespace TradingAgent.Agent.Memory.Mem0;

/// <summary>What the memory kit is started with. A change of any value means a new start.</summary>
/// <param name="EmbedUrl">The OpenAI-compatible base address of the embedding server, on this computer.</param>
/// <param name="EmbedModel">The embedding model.</param>
/// <param name="ChatUrl">The chat model's server, on this computer; null when no facts are extracted.</param>
/// <param name="ChatModel">The chat model; null exactly when <paramref name="ChatUrl"/> is.</param>
public sealed record MemoryKitLaunchOptions(string EmbedUrl, string EmbedModel, string? ChatUrl, string? ChatModel)
{
    /// <summary>True when facts are extracted from chats.</summary>
    public bool HasChat => ChatUrl is not null && ChatModel is not null;
}

/// <summary>Reads the settings into what the memory kit is started with, or the reason it cannot be.</summary>
/// <remarks>
/// The embedding server is the app's own (<see cref="EmbedderResolver"/>), so that the user sets it up
/// once. Only a provider that runs on this computer can be used: <c>openai</c> would send every memory
/// to a server elsewhere, and the kit never gets a key.
/// </remarks>
public static class MemoryKitConfiguration
{
    public const string Mem0 = "mem0";

    /// <summary>The longest model name the kit takes. It refuses a longer one and exits, so it is not started with one.</summary>
    public const int MaxModelName = 300;

    /// <summary>The options, or null with <paramref name="reason"/> set to a sentence for the user.</summary>
    /// <remarks>Does not look at <c>memory.provider</c>: the caller decides whether the kit is wanted at all.</remarks>
    public static MemoryKitLaunchOptions? Read(ISettingsStore settings, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var provider = settings.GetValue(SettingKeys.EmbeddingProvider).Trim();
        if (provider is not (EmbedderResolver.Ollama or EmbedderResolver.LmStudio or EmbedderResolver.Llama or EmbedderResolver.Custom))
        {
            reason = Mem0Service.NoLocalEmbedder;
            return null;
        }

        var (defaultUrl, defaultModel) = EmbedderResolver.DefaultsFor(provider);
        var embedUrl = settings.GetValue(SettingKeys.EmbeddingBaseUrl) is { Length: > 0 } url && url.Trim().Length > 0 ? url.Trim() : defaultUrl;
        var embedModel = settings.GetValue(SettingKeys.EmbeddingModel) is { Length: > 0 } model && model.Trim().Length > 0 ? model.Trim() : defaultModel;
        if (embedUrl.Length == 0 || embedModel.Length == 0)
        {
            reason = Mem0Service.NoEmbeddingModel;
            return null;
        }

        var chatUrl = settings.GetValue(SettingKeys.MemoryProviderChatUrl).Trim();
        var chatModel = settings.GetValue(SettingKeys.MemoryProviderChatModel).Trim();
        if (embedModel.Length > MaxModelName || chatModel.Length > MaxModelName)
        {
            reason = Mem0Service.ModelNameTooLong;
            return null;
        }

        // A chat address that is typed is checked even without a model: it is never passed on, but the
        // user should hear that it would not be used.
        if (!LoopbackAddress.IsLocal(embedUrl) || (chatUrl.Length > 0 && !LoopbackAddress.IsLocal(chatUrl)))
        {
            reason = Mem0Service.NotLocal;
            return null;
        }

        reason = null;
        var chat = chatUrl.Length > 0 && chatModel.Length > 0;
        return new MemoryKitLaunchOptions(embedUrl, embedModel, chat ? chatUrl : null, chat ? chatModel : null);
    }
}
