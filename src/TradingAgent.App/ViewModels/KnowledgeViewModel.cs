using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TradingAgent.Agent.Knowledge;
using TradingAgent.Agent.Memory;
using TradingAgent.Agent.Memory.Mem0;
using TradingAgent.Core.Settings;
using TradingAgent.Data.Knowledge;

namespace TradingAgent.App.ViewModels;

/// <summary>
/// The Knowledge page: one search over strategies, trade lessons, patterns, news and memories, and
/// the choice of the embedding provider that lets the search find by meaning, and the card of the local
/// memory service that runs on that provider.
/// </summary>
internal sealed partial class KnowledgeViewModel : PageViewModel
{
    private readonly KnowledgeSearch _search;
    private readonly KnowledgeIndex _index;
    private readonly EmbedderResolver _embedders;
    private readonly EmbeddingIndexer _indexer;
    private readonly EmbeddingModelProbe _probe;
    private readonly ISettingsStore _settings;
    private readonly IMemoryService _service;
    private readonly IMemoryMirror _mirror;
    private readonly Action<Action> _post;
    private readonly bool _loading;
    private int _typing;
    private int _version;
    private int _chatTyping;
    private int _chatVersion;
    private int _chatAskPending;

    public KnowledgeViewModel(
        KnowledgeSearch search,
        KnowledgeIndex index,
        EmbedderResolver embedders,
        EmbeddingIndexer indexer,
        EmbeddingModelProbe probe,
        ISettingsStore settings,
        IMemoryService service,
        IMemoryMirror mirror,
        Action<Action>? post = null)
    {
        _search = search;
        _index = index;
        _embedders = embedders;
        _indexer = indexer;
        _probe = probe;
        _settings = settings;
        _service = service;
        _mirror = mirror;
        _post = post ?? (action => Dispatcher.UIThread.Post(action));

        _loading = true;
        Provider = EmbedderResolver.Providers.Contains(settings.GetValue(SettingKeys.EmbeddingProvider))
            ? settings.GetValue(SettingKeys.EmbeddingProvider)
            : EmbedderResolver.None;
        BaseUrl = settings.GetValue(SettingKeys.EmbeddingBaseUrl);
        Model = settings.GetValue(SettingKeys.EmbeddingModel);
        UseMemoryService = string.Equals(settings.GetValue(SettingKeys.MemoryProvider).Trim(), MemoryKitConfiguration.Mem0, StringComparison.OrdinalIgnoreCase);
        ChatUrl = settings.GetValue(SettingKeys.MemoryProviderChatUrl);
        ChatModel = settings.GetValue(SettingKeys.MemoryProviderChatModel);
        CopyIntoService = settings.GetValue(SettingKeys.MemoryProviderMirror);
        _loading = false;
        ShowStatus();
        ShowService();
        ShowMirror();
        // Raised on the thread that changed the state: the page shows it on the UI thread.
        service.StatusChanged += (_, _) => _post(ShowService);
        mirror.ProgressChanged += (_, _) => _post(ShowMirror);
    }

    public override string Title => "Knowledge";

    public ObservableCollection<KnowledgeHit> Results { get; } = [];

    public IReadOnlyList<string> Providers { get; } = EmbedderResolver.Providers;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand))]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ResultLine { get; set; } = string.Empty;

    /// <summary>How long the page waits after the last key in the address before it asks the server.</summary>
    internal TimeSpan TypingDelay { get; set; } = TimeSpan.FromMilliseconds(700);

    /// <summary>The task of the last question to a model server; tests wait for it.</summary>
    internal Task Asking { get; private set; } = Task.CompletedTask;

    /// <summary>The models the server at the address offers.</summary>
    public ObservableCollection<string> FoundModels { get; } = [];

    /// <summary>One line: how many models the server offers, or that none answered.</summary>
    [ObservableProperty]
    public partial string ModelsLine { get; set; } = string.Empty;

    /// <summary>A model chosen from the list; it fills the model field.</summary>
    [ObservableProperty]
    public partial string? PickedModel { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hint))]
    [NotifyPropertyChangedFor(nameof(CanFindModels))]
    public partial string Provider { get; set; } = EmbedderResolver.None;

    /// <summary>The provider's address; empty uses the provider's usual one.</summary>
    [ObservableProperty]
    public partial string BaseUrl { get; set; } = string.Empty;

    /// <summary>The embedding model; empty uses the provider's usual one.</summary>
    [ObservableProperty]
    public partial string Model { get; set; } = string.Empty;

    /// <summary>How much of each kind has an embedding, and what the last pass did.</summary>
    [ObservableProperty]
    public partial string Status { get; set; } = string.Empty;

    public string Hint => Provider switch
    {
        EmbedderResolver.None => "No provider: the search finds by words only.",
        EmbedderResolver.OpenAi => "Uses the OpenAI key saved in Settings. Default model: text-embedding-3-small. The texts are sent to OpenAI.",
        EmbedderResolver.Custom => "Any server that speaks the OpenAI embeddings API. Give its address and a model name.",
        EmbedderResolver.Llama => "Runs on this computer: Hugging Face's Llama app or a llama.cpp server. Default address http://127.0.0.1:9931/v1, the port of the Llama app's server; a plain llama.cpp server uses 8080. Pick the model the server offers.",
        _ => $"Runs on this computer. Default address {EmbedderResolver.DefaultsFor(Provider).BaseUrl}, default model {EmbedderResolver.DefaultsFor(Provider).Model}.",
    };

    /// <summary>Whether a model list can be asked for from this provider's server.</summary>
    public bool CanFindModels => EmbeddingModelProbe.Supports(Provider);

    public bool HasFoundModels => FoundModels.Count > 0;

    public override void Activate()
    {
        ShowStatus();
        ShowService();
        ShowMirror();
        Asking = FindModelsAsync();
        if (!string.IsNullOrWhiteSpace(ChatUrl))
        {
            ChatAsking = FindChatModelsAsync();
        }
    }

    /// <summary>Asks the server at the address (or the provider's usual one) which models it offers.</summary>
    [RelayCommand]
    public async Task FindModelsAsync()
    {
        var provider = Provider;
        var typed = BaseUrl;
        var version = Interlocked.Increment(ref _version);
        if (!EmbeddingModelProbe.Supports(provider))
        {
            _post(() => ShowModels(version, provider, typed, ProbeResult.Of(ProbeOutcome.NoAddress)));
            return;
        }

        _post(() => ModelsLine = "Looking for models…");
        var result = await Task.Run(() => _probe.FindAsync(provider, typed, CancellationToken.None)).ConfigureAwait(false);
        _post(() => ShowModels(version, provider, typed, result));
    }

    private void ShowModels(int version, string provider, string typed, ProbeResult result)
    {
        // A newer question was asked while this one waited: its answer is the one to show.
        if (version != _version)
        {
            return;
        }

        FoundModels.Clear();
        foreach (var model in result.Models)
        {
            FoundModels.Add(model);
        }

        OnPropertyChanged(nameof(HasFoundModels));
        ModelsLine = ModelsSentence(provider, typed, result);

        // A server with one model and a provider with no usual model: that model is the only choice.
        if (result.Models.Count == 1
            && string.IsNullOrWhiteSpace(Model)
            && EmbedderResolver.DefaultsFor(provider).Model.Length == 0)
        {
            Model = result.Models[0];
        }
    }

    /// <summary>What the page says of the models a server offered, or why it did not.</summary>
    private static string ModelsSentence(string provider, string typed, ProbeResult result)
    {
        var address = EmbeddingModelProbe.AddressFor(provider, typed);
        return result.Outcome switch
        {
            ProbeOutcome.Found when result.Models.Count == 0 => $"The server at {address} offers no models.",
            ProbeOutcome.Found => $"The server at {address} offers {(result.Models.Count == 1 ? "1 model" : $"{result.Models.Count} models")}.",
            ProbeOutcome.NotExpected => $"The server at {address} did not answer with a list of models. Is this the address of an OpenAI-compatible server?",
            ProbeOutcome.NoAddress when EmbeddingModelProbe.Supports(provider) => "Type the server's address to see its models.",
            ProbeOutcome.NoAddress => string.Empty,
            _ => $"No server answered at {address}. {WhatToCheck(provider)}",
        };
    }

    private static string WhatToCheck(string provider) => provider switch
    {
        EmbedderResolver.Llama => "Is the Llama app running?",
        EmbedderResolver.Ollama => "Is Ollama running?",
        EmbedderResolver.LmStudio => "Is the LM Studio server running?",
        _ => "Check the address and that the server is running.",
    };

    /// <summary>Asks again a moment after the last key in the address.</summary>
    private void AskSoon()
    {
        Asking = AskAfterTypingAsync(Interlocked.Increment(ref _typing));
    }

    private async Task AskAfterTypingAsync(int stamp)
    {
        if (TypingDelay > TimeSpan.Zero)
        {
            await Task.Delay(TypingDelay).ConfigureAwait(false);
        }

        // Another key came while this one waited: that key asks.
        if (stamp == Volatile.Read(ref _typing))
        {
            await FindModelsAsync().ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSearch))]
    public async Task SearchAsync()
    {
        var query = Query;
        var hits = await Task.Run(() => _search.SearchAsync(KnowledgeIndex.Kinds, query, 30, CancellationToken.None)).ConfigureAwait(false);
        _post(() =>
        {
            Results.Clear();
            foreach (var hit in hits)
            {
                Results.Add(hit);
            }

            ResultLine = hits.Count == 0 ? "Nothing found." : hits.Count == 1 ? "1 result" : $"{hits.Count} results";
        });
    }

    /// <summary>Embeds what has no embedding yet, now.</summary>
    [RelayCommand]
    public async Task IndexNowAsync()
    {
        Status = "Embedding…";
        await Task.Run(() => _indexer.RunOnceAsync(CancellationToken.None)).ConfigureAwait(false);
        _post(ShowStatus);
    }

    private bool CanSearch() => !string.IsNullOrWhiteSpace(Query);

    // ---- The memory service ----

    /// <summary>The task of the last save of the chat fields, and of the question to the server after it; tests wait for it.</summary>
    internal Task ChatAsking { get; private set; } = Task.CompletedTask;

    /// <summary>The task of the last removal of everything from the service; tests wait for it.</summary>
    internal Task Wiping { get; private set; } = Task.CompletedTask;

    /// <summary>The chat models the server at the chat address offers.</summary>
    public ObservableCollection<string> FoundChatModels { get; } = [];

    public bool HasFoundChatModels => FoundChatModels.Count > 0;

    /// <summary>True while the local memory service is switched on (<c>memory.provider</c> is <c>mem0</c>).</summary>
    [ObservableProperty]
    public partial bool UseMemoryService { get; set; }

    /// <summary>Where the service is, in the service's own sentence.</summary>
    [ObservableProperty]
    public partial string ServiceStatus { get; set; } = string.Empty;

    /// <summary>The address of the server whose chat model keeps facts from chats; empty keeps none.</summary>
    [ObservableProperty]
    public partial string ChatUrl { get; set; } = string.Empty;

    /// <summary>The chat model of that server; empty keeps no facts.</summary>
    [ObservableProperty]
    public partial string ChatModel { get; set; } = string.Empty;

    /// <summary>A chat model chosen from the list; it fills the chat model field.</summary>
    [ObservableProperty]
    public partial string? PickedChatModel { get; set; }

    /// <summary>One line: how many models the chat server offers, or that none answered.</summary>
    [ObservableProperty]
    public partial string ChatModelsLine { get; set; } = string.Empty;

    /// <summary>True while the app's own items are copied into the service.</summary>
    [ObservableProperty]
    public partial bool CopyIntoService { get; set; }

    /// <summary>How far the copy is: per kind, what is in the service of how many, and when the last pass ended.</summary>
    [ObservableProperty]
    public partial string MirrorLine { get; set; } = string.Empty;

    /// <summary>True after the first press of "Remove everything from the service…": the second press does it.</summary>
    [ObservableProperty]
    public partial bool ConfirmingWipe { get; set; }

    /// <summary>What the last removal did: that it was done, or the service's sentence for why not.</summary>
    [ObservableProperty]
    public partial string WipeResult { get; set; } = string.Empty;

    /// <summary>Asks the server at the chat address which models it offers.</summary>
    /// <remarks>
    /// The same probe as for the embedding model, as for any server that speaks the OpenAI API. An address
    /// that is not on this computer is not refused here: the service says so itself in its status.
    /// </remarks>
    [RelayCommand]
    public async Task FindChatModelsAsync()
    {
        var typed = ChatUrl;
        var version = Interlocked.Increment(ref _chatVersion);
        _post(() => ChatModelsLine = "Looking for models…");
        var result = await Task.Run(() => _probe.FindAsync(EmbedderResolver.Custom, typed, CancellationToken.None)).ConfigureAwait(false);
        _post(() => ShowChatModels(version, typed, result));
    }

    private void ShowChatModels(int version, string typed, ProbeResult result)
    {
        // A newer question was asked while this one waited: its answer is the one to show.
        if (version != _chatVersion)
        {
            return;
        }

        FoundChatModels.Clear();
        foreach (var model in result.Models)
        {
            FoundChatModels.Add(model);
        }

        OnPropertyChanged(nameof(HasFoundChatModels));
        // The address is optional: with none typed there is nothing to say.
        ChatModelsLine = string.IsNullOrWhiteSpace(typed) ? string.Empty : ModelsSentence(EmbedderResolver.Custom, typed, result);
    }

    /// <summary>Asks the service to copy the app's items now, for example after an item failed.</summary>
    [RelayCommand]
    public void CopyAgain() => _mirror.Wake();

    /// <summary>The first press of the removal: it only asks.</summary>
    [RelayCommand]
    public void AskWipe()
    {
        WipeResult = string.Empty;
        ConfirmingWipe = true;
    }

    [RelayCommand]
    public void CancelWipe() => ConfirmingWipe = false;

    /// <summary>The second press: removes everything the service holds, facts and copies. The app's own data stays.</summary>
    /// <remarks>
    /// With the copy switched on the feeder is woken: the service holds nothing now, and the app's store
    /// is the truth, so the items are copied again.
    /// </remarks>
    [RelayCommand]
    public async Task ConfirmWipeAsync()
    {
        ConfirmingWipe = false;
        WipeResult = "Removing everything from the service…";
        Wiping = WipeAsync();
        await Wiping.ConfigureAwait(false);
    }

    private async Task WipeAsync()
    {
        string result;
        try
        {
            await Task.Run(() => _service.WipeAsync(null, CancellationToken.None)).ConfigureAwait(false);
            if (CopyIntoService)
            {
                _mirror.Wake();
                result = "Everything was removed from the memory service. Your memories, strategies, lessons, patterns and news are copied into it again.";
            }
            else
            {
                result = "Everything was removed from the memory service.";
            }
        }
        catch (MemoryKitException ex)
        {
            // A sentence fit to show: why the service is not ready, or what failed.
            result = ex.Message;
        }

        _post(() => WipeResult = result);
    }

    partial void OnUseMemoryServiceChanged(bool value)
    {
        if (!_loading)
        {
            _settings.SetValue(SettingKeys.MemoryProvider, value ? MemoryKitConfiguration.Mem0 : "none");
        }
    }

    partial void OnCopyIntoServiceChanged(bool value)
    {
        if (!_loading)
        {
            // The feeder hears of the change itself and starts a pass.
            _settings.SetValue(SettingKeys.MemoryProviderMirror, value);
        }
    }

    partial void OnChatUrlChanged(string value)
    {
        if (!_loading)
        {
            Interlocked.Exchange(ref _chatAskPending, 1);
            SettleChatSoon();
        }
    }

    partial void OnChatModelChanged(string value)
    {
        if (!_loading)
        {
            SettleChatSoon();
        }
    }

    partial void OnPickedChatModelChanged(string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            ChatModel = value;
            PickedChatModel = null;
        }
    }

    private void SettleChatSoon() => ChatAsking = SettleChatAsync(Interlocked.Increment(ref _chatTyping));

    /// <summary>A moment after the last key: saves the chat fields, and asks the server for its models when the address changed.</summary>
    /// <remarks>
    /// Every saved change of an address or a model starts the memory service anew, so a half-typed address
    /// must not be saved.
    /// </remarks>
    private async Task SettleChatAsync(int stamp)
    {
        if (TypingDelay > TimeSpan.Zero)
        {
            await Task.Delay(TypingDelay).ConfigureAwait(false);
        }

        // Another key came while this one waited: that key settles.
        if (stamp != Volatile.Read(ref _chatTyping))
        {
            return;
        }

        SaveIfChanged(SettingKeys.MemoryProviderChatUrl, ChatUrl.Trim());
        SaveIfChanged(SettingKeys.MemoryProviderChatModel, ChatModel.Trim());
        if (Interlocked.Exchange(ref _chatAskPending, 0) == 1)
        {
            await FindChatModelsAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Saves a value that differs from the saved one: saving the same value would only wake the service for nothing.</summary>
    private void SaveIfChanged(SettingKey<string> key, string value)
    {
        if (_settings.GetValue(key) != value)
        {
            _settings.SetValue(key, value);
        }
    }

    private void ShowService() => ServiceStatus = _service.StatusText;

    private void ShowMirror()
    {
        var progress = _mirror.Progress;
        if (progress.LastPass is not { } last)
        {
            MirrorLine = "Nothing has been copied yet.";
            return;
        }

        var parts = new List<string>();
        foreach (var kind in progress.Kinds)
        {
            var total = kind.Mirrored + kind.ToDo + kind.Failed;
            if (total == 0)
            {
                continue;
            }

            var label = KnowledgeIndex.Find(kind.Kind)?.Label ?? kind.Kind;
            parts.Add(kind.Failed > 0 ? $"{label} {kind.Mirrored} of {total} ({kind.Failed} failed)" : $"{label} {kind.Mirrored} of {total}");
        }

        var counts = parts.Count == 0 ? "Nothing to copy." : $"Copied: {string.Join(", ", parts)}.";
        MirrorLine = $"{counts} Last pass: {Display.Time(last.ToUnixTimeMilliseconds())}.";
    }

    partial void OnProviderChanged(string value)
    {
        Store(SettingKeys.EmbeddingProvider, value);
        ShowStatus();
        if (!_loading)
        {
            FoundModels.Clear();
            OnPropertyChanged(nameof(HasFoundModels));
            Asking = FindModelsAsync();
        }
    }

    partial void OnBaseUrlChanged(string value)
    {
        Store(SettingKeys.EmbeddingBaseUrl, value.Trim());
        if (!_loading && EmbeddingModelProbe.Supports(Provider))
        {
            AskSoon();
        }
    }

    partial void OnPickedModelChanged(string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            Model = value;
            PickedModel = null;
        }
    }

    partial void OnModelChanged(string value)
    {
        Store(SettingKeys.EmbeddingModel, value.Trim());
        ShowStatus();
    }

    private void Store(SettingKey<string> key, string value)
    {
        if (!_loading)
        {
            _settings.SetValue(key, value);
            _indexer.Request();
        }
    }

    private void ShowStatus()
    {
        var embedder = _embedders.Resolve();
        var text = new StringBuilder();
        foreach (var kind in KnowledgeIndex.Kinds)
        {
            var (total, embedded) = _index.Counts(kind, embedder?.Name ?? string.Empty);
            text.AppendLine(embedder is null ? $"{kind.Label}: {total}" : $"{kind.Label}: {embedded} of {total} embedded");
        }

        text.Append(embedder is null && Provider != EmbedderResolver.None
            ? "The provider is not complete: check the address, the model and, for OpenAI, the key in Settings."
            : _indexer.LastResult);
        Status = text.ToString();
    }
}
