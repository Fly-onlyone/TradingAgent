using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TradingAgent.Agent.Knowledge;
using TradingAgent.Core.Settings;
using TradingAgent.Data.Knowledge;

namespace TradingAgent.App.ViewModels;

/// <summary>
/// The Knowledge page: one search over strategies, trade lessons, patterns, news and memories, and
/// the choice of the embedding provider that lets the search find by meaning.
/// </summary>
internal sealed partial class KnowledgeViewModel : PageViewModel
{
    private readonly KnowledgeSearch _search;
    private readonly KnowledgeIndex _index;
    private readonly EmbedderResolver _embedders;
    private readonly EmbeddingIndexer _indexer;
    private readonly EmbeddingModelProbe _probe;
    private readonly ISettingsStore _settings;
    private readonly Action<Action> _post;
    private readonly bool _loading;
    private int _typing;
    private int _version;

    public KnowledgeViewModel(
        KnowledgeSearch search,
        KnowledgeIndex index,
        EmbedderResolver embedders,
        EmbeddingIndexer indexer,
        EmbeddingModelProbe probe,
        ISettingsStore settings,
        Action<Action>? post = null)
    {
        _search = search;
        _index = index;
        _embedders = embedders;
        _indexer = indexer;
        _probe = probe;
        _settings = settings;
        _post = post ?? (action => Dispatcher.UIThread.Post(action));

        _loading = true;
        Provider = EmbedderResolver.Providers.Contains(settings.GetValue(SettingKeys.EmbeddingProvider))
            ? settings.GetValue(SettingKeys.EmbeddingProvider)
            : EmbedderResolver.None;
        BaseUrl = settings.GetValue(SettingKeys.EmbeddingBaseUrl);
        Model = settings.GetValue(SettingKeys.EmbeddingModel);
        _loading = false;
        ShowStatus();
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
        Asking = FindModelsAsync();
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
        var address = EmbeddingModelProbe.AddressFor(provider, typed);
        ModelsLine = result.Outcome switch
        {
            ProbeOutcome.Found when result.Models.Count == 0 => $"The server at {address} offers no models.",
            ProbeOutcome.Found => $"The server at {address} offers {(result.Models.Count == 1 ? "1 model" : $"{result.Models.Count} models")}.",
            ProbeOutcome.NotExpected => $"The server at {address} did not answer with a list of models. Is this the address of an OpenAI-compatible server?",
            ProbeOutcome.NoAddress when EmbeddingModelProbe.Supports(provider) => "Type the server's address to see its models.",
            ProbeOutcome.NoAddress => string.Empty,
            _ => $"No server answered at {address}. {WhatToCheck(provider)}",
        };

        // A server with one model and a provider with no usual model: that model is the only choice.
        if (result.Models.Count == 1
            && string.IsNullOrWhiteSpace(Model)
            && EmbedderResolver.DefaultsFor(provider).Model.Length == 0)
        {
            Model = result.Models[0];
        }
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
