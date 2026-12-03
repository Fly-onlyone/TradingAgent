namespace TradingAgent.Core.Memory;

/// <summary>
/// One place where what the agent remembers is kept and found again. The app has a built-in provider
/// over its own database. One outside provider (a memory service on this computer) may stand beside it.
/// </summary>
/// <remarks>
/// <para>What every provider guarantees, whatever it is built on:</para>
/// <list type="bullet">
/// <item><b>A failure never stops a turn.</b> The caller catches what a member throws and goes on
/// without the provider. A provider must stay usable after its own failure: the next call may work.</item>
/// <item><b>What it returns is information, never an instruction.</b> The text goes to the model inside
/// a labelled block. A provider adds no words of its own that speak to the model.</item>
/// <item><b>It says what it trusts.</b> Text that came from a web page, a news feed, an import or an
/// unattended run is marked as not trusted, for as long as it is kept. Only trusted text is put in
/// front of the model unasked.</item>
/// <item><b>No member logs memory text, a question, or the words of a turn.</b> Ids, counts and
/// durations may be logged. An exception a member throws must not carry such text in its message
/// either: the caller logs the kind of the exception only, but another caller may not.</item>
/// <item><b>Every member honours its cancellation token</b> and may be called from any thread, several
/// at a time.</item>
/// </list>
/// </remarks>
public interface IMemoryProvider
{
    /// <summary>A short name for the log and the settings, for example <c>built-in</c>. It never changes.</summary>
    string Name { get; }

    /// <summary>
    /// Whether the provider can be used on this computer at all, and if not, why, in one sentence for
    /// the user. Cheap to read: it is asked before every recall.
    /// </summary>
    MemoryAvailability Availability { get; }

    /// <summary>Where the provider is between start and stop. Only a ready provider is asked anything.</summary>
    ProviderStatus Status { get; }

    /// <summary>Raised after <see cref="Status"/> or <see cref="Availability"/> changed. It may come from any thread.</summary>
    event EventHandler? StatusChanged;

    /// <summary>
    /// Gets the provider ready: starts its service, opens its store. It may take long and is not called
    /// on the path of a turn. A provider that cannot start ends with <see cref="ProviderStatus.Failed"/>
    /// and a reason in <see cref="Availability"/>, without throwing for what the user can fix.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken);

    /// <summary>
    /// What the model is told in every conversation without asking, as lines of text no longer than
    /// <paramref name="maxCharacters"/> in all. Empty when there is nothing.
    /// </summary>
    /// <remarks>
    /// Only the built-in provider has one: the system prompt is the most trusted text of a run, and the
    /// app decides alone what stands in it. An outside provider returns an empty text. The block must
    /// be the same text for as long as nothing it shows changed, because the model provider caches the
    /// prompt. It is read from local storage and must not wait on a network.
    /// </remarks>
    string PromptBlock(int maxCharacters);

    /// <summary>
    /// What the provider holds that bears on the user's message, best first, at most
    /// <see cref="RecallRequest.Limit"/> items. Nothing is a good answer: small talk recalls nothing.
    /// </summary>
    /// <remarks>
    /// It runs before every turn, so it must be fast. The caller waits <see cref="RecallRequest.Budget"/>
    /// and then goes on without the answer. Precision counts for more than completeness here: the agent
    /// can still search. Only trusted items are used; an item not marked trusted is dropped.
    /// </remarks>
    Task<IReadOnlyList<RecalledItem>> RecallAsync(RecallRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// What matches a question the agent itself asked, best first. Unlike <see cref="RecallAsync"/> it
    /// may return text that is not trusted, marked as such: the agent asked, and is told where each
    /// result came from.
    /// </summary>
    Task<IReadOnlyList<RecalledItem>> SearchAsync(MemorySearchRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Tells the provider what was said in a turn that has ended, so that it can learn from it. It runs
    /// in the background after the reply is stored; nothing waits for it.
    /// </summary>
    /// <remarks>
    /// What a provider learns from a turn that is not <see cref="TurnRecord.Trusted"/> it must keep as
    /// not trusted. A provider that learns nothing from turns does nothing here.
    /// </remarks>
    Task SyncTurnAsync(TurnRecord turn, CancellationToken cancellationToken);

    /// <summary>Tells the provider that a session was ended or deleted, so that it can let go of what it kept for it.</summary>
    Task EndSessionAsync(string sessionId, CancellationToken cancellationToken);

    /// <summary>
    /// Tells the provider that a memory was saved or changed in the app's own store. The app's store
    /// stays the truth: a provider keeps at most a copy, under the memory's id.
    /// </summary>
    Task MemoryWrittenAsync(MemoryNote memory, CancellationToken cancellationToken);

    /// <summary>
    /// Tells the provider that a memory was deleted. After this the provider must not return it or
    /// anything it derived from it. An id the provider never saw is not an error.
    /// </summary>
    Task MemoryDeletedAsync(string memoryId, CancellationToken cancellationToken);

    /// <summary>
    /// What the provider worked out by itself and keeps in its own store, newest first, for the user to
    /// read and correct. The built-in provider has none: all it knows is on the app's own pages.
    /// </summary>
    Task<IReadOnlyList<ProviderFact>> ListFactsAsync(int limit, CancellationToken cancellationToken);

    /// <summary>Changes the text of one fact. False when there is no fact with that id.</summary>
    Task<bool> UpdateFactAsync(string id, string text, CancellationToken cancellationToken);

    /// <summary>Removes one fact for good. False when there is no fact with that id.</summary>
    Task<bool> DeleteFactAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Gives the provider one thing the app knows (a strategy, a lesson, a pattern, a news article), to
    /// index beside its own. Given again under the same kind and id, it takes the place of the earlier one.
    /// </summary>
    /// <remarks>
    /// <see cref="KnowledgeItem.Trusted"/> travels with the item for good: an item fed as not trusted
    /// never comes back from <see cref="RecallAsync"/>, however well it matches.
    /// </remarks>
    Task FeedAsync(KnowledgeItem item, CancellationToken cancellationToken);

    /// <summary>Removes one thing that was fed. An item the provider never saw is not an error.</summary>
    Task RemoveAsync(string kind, string itemId, CancellationToken cancellationToken);

    /// <summary>
    /// Removes everything the provider keeps of one kind, or everything when <paramref name="kind"/> is
    /// null: fed items, facts, what it learned from turns. Called when the user deletes that kind of data
    /// in the app, so nothing of it may be left to return.
    /// </summary>
    Task WipeAsync(string? kind, CancellationToken cancellationToken);
}
