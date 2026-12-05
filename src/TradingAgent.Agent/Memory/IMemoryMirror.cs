namespace TradingAgent.Agent.Memory;

/// <summary>
/// What a page asks of <see cref="ProviderFeeder"/>: how far the copy of the app's items is, and a pass now.
/// </summary>
/// <remarks>A separate interface so that a page, and its tests, need not build a feeder.</remarks>
public interface IMemoryMirror
{
    /// <summary>How far the copy is. Safe to read from any thread.</summary>
    FeedProgress Progress { get; }

    /// <summary>Raised after <see cref="Progress"/> changed, on the feeder's thread.</summary>
    event EventHandler? ProgressChanged;

    /// <summary>Asks for a pass soon. Cheap; a pass asked for while one runs follows it.</summary>
    void Wake();
}
