using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TradingAgent.Agent.Knowledge;
using TradingAgent.Agent.Memory.Mem0;
using TradingAgent.Core.Memory;
using TradingAgent.Data.Knowledge;

namespace TradingAgent.App.ViewModels;

/// <summary>One memory in the list.</summary>
internal sealed class MemoryItemViewModel(Memory memory, bool isNew = false, string? replacedByText = null)
{
    /// <summary>How much of the replacing memory the details quote.</summary>
    private const int ReplacementQuote = 80;

    public Memory Source { get; } = memory;

    /// <summary>True while the user has not seen the memory on this page. It stays true for the whole visit.</summary>
    public bool IsNew { get; } = isNew;

    /// <summary>The start of the memory that took this one's place, or null when it is unknown or was deleted.</summary>
    public string? ReplacedByText { get; } = replacedByText is null ? null : Quote(replacedByText);

    /// <summary>The first words of a text, cut at <see cref="ReplacementQuote"/> characters.</summary>
    public static string Quote(string text)
    {
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= ReplacementQuote ? flat : flat[..ReplacementQuote].TrimEnd() + "…";
    }

    public string Category => Source.Category;

    public string Content => Source.Content;

    public bool Pinned => Source.Pinned;

    public string When => Display.Time(Source.UpdatedAt);

    /// <summary>Who wrote it, in words.</summary>
    public string Origin => OriginWords(Source.Origin);

    /// <summary>The time on the list line: when it was last changed, or, for a replaced memory, when it was replaced.</summary>
    public string Line => Source.ReplacedAt is { } replaced ? $"Replaced {Display.Time(replaced)}" : $"Changed {When}";

    /// <summary>Everything the list line leaves out, for the details.</summary>
    public string Detail =>
        Source.ReplacedAt is { } replaced
            ? $"Source: {Origin}. Last changed {When}. Replaced {Display.Time(replaced)}{ReplacedBySentence}"
            : $"Source: {Origin}. Last changed {When}.";

    private string ReplacedBySentence => ReplacedByText is null ? "." : $" by: “{ReplacedByText}”";

    /// <summary>The one place that says who wrote a memory; the list line and the details use it.</summary>
    public static string OriginWords(MemoryOrigin origin) => origin switch
    {
        MemoryOrigin.User => "written by you",
        MemoryOrigin.AgentChat => "written by the agent in a chat",
        MemoryOrigin.Trade => "saved after a closed trade",
        MemoryOrigin.Auto => "saved automatically from a chat",
        MemoryOrigin.Provider => "the memory provider",
        MemoryOrigin.Task => "a scheduled task",
        MemoryOrigin.Consolidation => "merged from older memories",
        _ => "unknown",
    };
}

/// <summary>One fact the memory service picked out of a chat.</summary>
internal sealed class FactItemViewModel(ProviderFact fact)
{
    public ProviderFact Source { get; } = fact;

    public string Id => Source.Id;

    public string Text => Source.Text;

    public bool Trusted => Source.Trusted;

    public string Line => Source.UpdatedAt > 0 ? $"Written {Display.Time(Source.UpdatedAt)}" : "Written at an unknown time";

    /// <summary>Whether the app lets the fact into a chat by itself, in words.</summary>
    public string TrustWords => Trusted
        ? "trusted: can be recalled into a chat automatically"
        : "not trusted: found by search only";

    public string Detail => $"{Line}. This fact is {TrustWords}.";
}

/// <summary>The Memory page: what the agent keeps between conversations, to read, correct, add and remove.</summary>
internal sealed partial class MemoryViewModel : PageViewModel
{
    public const string AllCategories = "all";

    /// <summary>The filter that shows the memories another one replaced, instead of a category.</summary>
    public const string ReplacedFilter = "replaced";

    /// <summary>The filter that shows the facts the memory service keeps, instead of the app's own memories.</summary>
    public const string FactsFilter = "from the memory service";

    /// <summary>What the page says when an edit found its fact gone.</summary>
    public const string FactNotSaved = "Not saved: the memory service no longer has this fact. Your text is still in the form.";

    /// <summary>What the page says when an edit found its memory replaced or gone.</summary>
    public const string NotSaved =
        "Not saved: this memory was replaced or removed while you were editing it. Your text is still in the form; add it as a new memory if you want to keep it.";

    private const int ListLimit = 300;

    private readonly MemoryRepository _memories;
    private readonly KnowledgeSearch _search;
    private readonly EmbeddingIndexer _indexer;
    private readonly IMemoryService _service;
    private readonly Action<Action> _post;
    private int _version;
    private bool _active;
    private HashSet<string> _newThisVisit = [];

    public MemoryViewModel(MemoryRepository memories, KnowledgeSearch search, EmbeddingIndexer indexer, IMemoryService service, Action<Action>? post = null)
    {
        _memories = memories;
        _search = search;
        _indexer = indexer;
        _service = service;
        _post = post ?? (action => Dispatcher.UIThread.Post(action));
        // The service may become ready while its facts are on show.
        service.StatusChanged += (_, _) => _post(() =>
        {
            if (ShowingFacts)
            {
                Reload();
            }
        });
        Reload();
    }

    public override string Title => "Memory";

    public ObservableCollection<MemoryItemViewModel> Items { get; } = [];

    /// <summary>The facts the memory service keeps, while <see cref="FactsFilter"/> is chosen. Otherwise empty.</summary>
    public ObservableCollection<FactItemViewModel> Facts { get; } = [];

    public IReadOnlyList<string> Filters { get; } = [AllCategories, .. MemoryRepository.Categories, ReplacedFilter, FactsFilter];

    public IReadOnlyList<string> Categories { get; } = MemoryRepository.Categories;

    /// <summary>The latest refresh of the list. A search runs off the UI thread; a test waits for this.</summary>
    public Task Settled { get; private set; } = Task.CompletedTask;

    /// <summary>Completes when the memories shown as new were written down as seen. A test waits for this.</summary>
    public Task SeenSettled { get; private set; } = Task.CompletedTask;

    /// <summary>How many memories the user had not seen when the page was opened, for example "3 new since you last looked". Empty when none.</summary>
    [ObservableProperty]
    public partial string NewSummary { get; set; } = string.Empty;

    /// <summary>Words to look for. Empty lists the newest.</summary>
    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowingReplaced), nameof(ShowingFacts), nameof(ShowingMemories), nameof(EmptyTitle), nameof(EmptyText))]
    public partial string Filter { get; set; } = AllCategories;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinLabel))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(DeleteCommand), nameof(TogglePinCommand), nameof(RestoreCommand))]
    public partial MemoryItemViewModel? Selected { get; set; }

    /// <summary>The text in the form: of the chosen memory, or of a new one.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(AddCommand))]
    public partial string Content { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Category { get; set; } = MemoryRepository.DefaultCategory;

    [ObservableProperty]
    public partial string Count { get; set; } = string.Empty;

    /// <summary>Why the last text was not stored. Empty when it was.</summary>
    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    /// <summary>True while the list shows the replaced memories. Nothing can be added, changed or pinned then.</summary>
    public bool ShowingReplaced => Filter == ReplacedFilter;

    /// <summary>True while the list shows the facts of the memory service instead of the app's memories.</summary>
    public bool ShowingFacts => Filter == FactsFilter;

    /// <summary>True while the list shows the app's own memories, which can be added, changed and pinned.</summary>
    public bool ShowingMemories => !ShowingReplaced && !ShowingFacts;

    /// <summary>True when there is nothing in the list that is shown.</summary>
    [ObservableProperty]
    public partial bool IsEmpty { get; set; } = true;

    /// <summary>The fact chosen in the list.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveFactCommand), nameof(DeleteFactCommand))]
    public partial FactItemViewModel? SelectedFact { get; set; }

    /// <summary>The text in the form of a fact.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveFactCommand))]
    public partial string FactText { get; set; } = string.Empty;

    /// <summary>Why the last text of a fact was not stored, or what went wrong. Empty when nothing did.</summary>
    [ObservableProperty]
    public partial string FactMessage { get; set; } = string.Empty;

    /// <summary>Why no facts are listed: the service's own sentence. Empty when the list was read.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyTitle), nameof(EmptyText))]
    public partial string FactsNotice { get; set; } = string.Empty;

    /// <summary>What pressing the pin button does to the chosen memory.</summary>
    public string PinLabel => Selected?.Pinned == true ? "Unpin" : "Pin";

    public string EmptyTitle =>
        ShowingFacts ? (FactsNotice.Length > 0 ? "No facts to show" : "No facts kept")
        : ShowingReplaced ? "Nothing replaced"
        : "Nothing remembered";

    public string EmptyText =>
        ShowingFacts ? (FactsNotice.Length > 0 ? FactsNotice : "The memory service keeps the facts it picks out of your chats. It has kept none yet.")
        : ShowingReplaced ? "A memory that another one replaced waits here until you restore it."
        : "The agent saves memories by itself while you talk. You can also write one on the right.";

    /// <summary>
    /// A visit starts: the memories not seen yet are remembered as the new ones of this visit. They keep
    /// their mark until the next visit, although showing them marks them as seen at once.
    /// </summary>
    public override void Activate()
    {
        _active = true;
        _newThisVisit = [.. _memories.List(null, ListLimit).Where(memory => memory.SeenAt is null).Select(memory => memory.Id)];
        NewSummary = _newThisVisit.Count == 0 ? string.Empty : $"{_newThisVisit.Count} new since you last looked";
        Reload();
    }

    public override void Deactivate() => _active = false;

    /// <summary>Saves the form as a new memory.</summary>
    [RelayCommand(CanExecute = nameof(CanAdd))]
    public void Add()
    {
        try
        {
            _memories.Add(Category, Content, MemoryOrigin.User);
        }
        catch (MemoryRefusedException ex)
        {
            // The form keeps the text, so that it can be corrected.
            Message = ex.Message;
            return;
        }

        Message = string.Empty;
        _indexer.Request();
        Content = string.Empty;
        Selected = null;
        Reload();
    }

    /// <summary>Saves the form over the chosen memory. The memory is the user's own from then on.</summary>
    /// <remarks>
    /// The nightly tidy-up or the agent may have replaced or deleted the memory while the user typed.
    /// Then nothing is saved and the page says so: the text stays in the form, so that it can be added
    /// as a new memory, and the list is read again, so that it shows what is there now.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanSave))]
    public void Save()
    {
        if (Selected is { } item)
        {
            bool saved;
            try
            {
                saved = _memories.Update(item.Source.Id, Category, Content, MemoryEditor.User);
            }
            catch (MemoryRefusedException ex)
            {
                Message = ex.Message;
                return;
            }

            Message = saved ? string.Empty : NotSaved;
            if (saved)
            {
                _indexer.Request();
            }

            Reload();
        }
    }

    [RelayCommand(CanExecute = nameof(CanChange))]
    public void Delete()
    {
        if (Selected is { } item)
        {
            _memories.Delete(item.Source.Id);
            // Also wakes the feeder: the copy in the memory service goes at once, not after ten minutes.
            _indexer.Request();
            Selected = null;
            Content = string.Empty;
            Message = string.Empty;
            Reload();
        }
    }

    /// <summary>Pins the chosen memory, or takes the pin away.</summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    public void TogglePin()
    {
        if (Selected is { } item)
        {
            _memories.SetPinned(item.Source.Id, !item.Source.Pinned);
            Reload();
        }
    }

    /// <summary>Puts the chosen replaced memory back in use.</summary>
    [RelayCommand(CanExecute = nameof(CanRestore))]
    public void Restore()
    {
        if (Selected is { } item)
        {
            _memories.Restore(item.Source.Id);
            Selected = null;
            Reload();
        }
    }

    /// <summary>
    /// Changes one fact of the memory service. The guard's refusal, or the service's sentence for why it
    /// could not, is shown in <see cref="FactMessage"/>, and the text stays in the form.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSaveFact))]
    public async Task SaveFactAsync()
    {
        if (SelectedFact is not { } fact)
        {
            return;
        }

        var text = FactText;
        string message;
        var saved = false;
        try
        {
            saved = await Task.Run(() => _service.UpdateFactAsync(fact.Id, text, CancellationToken.None)).ConfigureAwait(false);
            message = saved ? string.Empty : FactNotSaved;
        }
        catch (Exception ex) when (ex is MemoryRefusedException or MemoryKitException)
        {
            message = ex.Message;
        }

        _post(() =>
        {
            FactMessage = message;
            // Read again when the fact is gone, so that the list shows what the service holds now.
            if (saved || message == FactNotSaved)
            {
                Reload();
            }
        });
    }

    /// <summary>Removes the chosen fact from the memory service for good, in one step like a memory.</summary>
    [RelayCommand(CanExecute = nameof(CanDeleteFact))]
    public async Task DeleteFactAsync()
    {
        if (SelectedFact is not { } fact)
        {
            return;
        }

        var message = string.Empty;
        try
        {
            await Task.Run(() => _service.DeleteFactAsync(fact.Id, CancellationToken.None)).ConfigureAwait(false);
        }
        catch (MemoryKitException ex)
        {
            message = ex.Message;
        }

        _post(() =>
        {
            FactMessage = message;
            if (message.Length == 0)
            {
                SelectedFact = null;
                FactText = string.Empty;
            }

            Reload();
        });
    }

    private bool CanSaveFact() => ShowingFacts && SelectedFact is not null && !string.IsNullOrWhiteSpace(FactText);

    private bool CanDeleteFact() => ShowingFacts && SelectedFact is not null;

    private bool CanAdd() => ShowingMemories && !string.IsNullOrWhiteSpace(Content);

    private bool CanChange() => ShowingMemories && Selected is not null;

    private bool CanSave() => CanChange() && !string.IsNullOrWhiteSpace(Content);

    private bool CanRestore() => ShowingReplaced && Selected is not null;

    partial void OnQueryChanged(string value) => Reload();

    partial void OnFilterChanged(string value)
    {
        // A memory of the other view is not chosen any more, and the form belongs to this view only.
        Selected = null;
        Content = string.Empty;
        Message = string.Empty;
        SelectedFact = null;
        FactText = string.Empty;
        FactMessage = string.Empty;
        FactsNotice = string.Empty;
        Facts.Clear();
        SaveFactCommand.NotifyCanExecuteChanged();
        DeleteFactCommand.NotifyCanExecuteChanged();
        AddCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        TogglePinCommand.NotifyCanExecuteChanged();
        RestoreCommand.NotifyCanExecuteChanged();
        Reload();
    }

    partial void OnSelectedChanged(MemoryItemViewModel? value)
    {
        if (value is not null)
        {
            Content = value.Content;
            Category = value.Category;
        }
    }

    partial void OnSelectedFactChanged(FactItemViewModel? value)
    {
        if (value is not null)
        {
            FactText = value.Text;
        }
    }

    private void Reload() => Settled = ReloadAsync();

    /// <summary>
    /// Fills the list. The plain lists are read at once; a search runs off the UI thread, and the answer
    /// of an older search is dropped when a newer one was asked for meanwhile.
    /// </summary>
    private Task ReloadAsync()
    {
        var version = ++_version;
        var category = Filter is AllCategories or ReplacedFilter or FactsFilter ? null : Filter;
        if (ShowingFacts)
        {
            return LoadFactsAsync(version, Query);
        }

        if (ShowingReplaced)
        {
            var replaced = _memories.ListReplaced(ListLimit)
                .Where(memory => string.IsNullOrWhiteSpace(Query) || memory.Content.Contains(Query.Trim(), StringComparison.OrdinalIgnoreCase));
            Show([.. replaced], withReplacement: true);
            return Task.CompletedTask;
        }

        if (string.IsNullOrWhiteSpace(Query))
        {
            Show(_memories.List(category, ListLimit));
            return Task.CompletedTask;
        }

        return SearchAsync(Query, category, version);
    }

    /// <summary>
    /// Lists the service's facts live, off the UI thread. When the service is not ready, the page shows
    /// its status sentence in place of the list.
    /// </summary>
    private async Task LoadFactsAsync(int version, string query)
    {
        IReadOnlyList<ProviderFact> facts = [];
        var notice = string.Empty;
        if (_service.Status != ProviderStatus.Ready)
        {
            notice = _service.StatusText;
        }
        else
        {
            try
            {
                facts = await Task.Run(() => _service.ListFactsAsync(ListLimit, CancellationToken.None)).ConfigureAwait(false);
            }
            catch (MemoryKitException ex)
            {
                notice = ex.Message;
            }
        }

        _post(() =>
        {
            if (version == _version)
            {
                ShowFacts(facts, notice, query);
            }
        });
    }

    private void ShowFacts(IReadOnlyList<ProviderFact> facts, string notice, string query)
    {
        var keep = SelectedFact?.Id;
        var typed = FactText;
        var wanted = query.Trim();
        Items.Clear();
        Facts.Clear();
        // Newest first; a fact the service dates alike keeps the service's order.
        foreach (var fact in facts.OrderByDescending(fact => fact.UpdatedAt).Where(fact => wanted.Length == 0 || fact.Text.Contains(wanted, StringComparison.OrdinalIgnoreCase)))
        {
            Facts.Add(new FactItemViewModel(fact));
        }

        FactsNotice = notice;
        IsEmpty = Facts.Count == 0;
        Count = Facts.Count == 1 ? "1 fact" : $"{Facts.Count} facts";
        SelectedFact = keep is null ? null : Facts.FirstOrDefault(item => item.Id == keep);
        if (SelectedFact is not null)
        {
            // The same fact is chosen again: what the user typed in the form is not taken away.
            FactText = typed;
        }
    }

    private async Task SearchAsync(string query, string? category, int version)
    {
        var found = await Task.Run(() => FindAsync(query, category)).ConfigureAwait(false);
        _post(() =>
        {
            if (version == _version)
            {
                Show(found);
            }
        });
    }

    /// <summary>The ranked search of the agent, over memories only: by words, meaning, tags and category.</summary>
    private async Task<IReadOnlyList<Memory>> FindAsync(string query, string? category)
    {
        var kinds = KnowledgeIndex.Kinds.Where(kind => kind.Name == "agent_memory").ToList();
        var hits = await _search.SearchAsync(kinds, query, ListLimit, CancellationToken.None).ConfigureAwait(false);
        var found = new List<Memory>();
        foreach (var hit in hits)
        {
            if (_memories.Get(hit.Id) is { } memory && (category is null || memory.Category == category))
            {
                found.Add(memory);
            }
        }

        return found;
    }

    /// <summary>
    /// Writes down that the new memories on the list were seen. Only while the page is open: building the
    /// page at start-up shows nothing to the user. The write runs off the UI thread.
    /// </summary>
    private void MarkShownAsSeen()
    {
        if (!_active)
        {
            return;
        }

        var ids = Items.Where(item => item.Source.SeenAt is null).Select(item => item.Source.Id).ToList();
        if (ids.Count > 0)
        {
            SeenSettled = Task.Run(() => _memories.MarkSeen(ids));
        }
    }

    private void Show(IReadOnlyList<Memory> found, bool withReplacement = false)
    {
        var keep = Selected?.Source.Id;
        Items.Clear();
        foreach (var memory in found)
        {
            var replacement = withReplacement && memory.ReplacedBy is { } by ? _memories.Get(by)?.Content : null;
            Items.Add(new MemoryItemViewModel(memory, memory.SeenAt is null || _newThisVisit.Contains(memory.Id), replacement));
        }

        MarkShownAsSeen();
        IsEmpty = Items.Count == 0;

        var noun = ShowingReplaced ? "replaced memor" : "memor";
        Count = Items.Count == 1 ? $"1 {noun}y" : $"{Items.Count} {noun}ies";
        if (keep is not null)
        {
            Selected = Items.FirstOrDefault(item => item.Source.Id == keep);
        }
    }
}
