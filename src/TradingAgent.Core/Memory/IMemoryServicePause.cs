namespace TradingAgent.Core.Memory;

/// <summary>Holds the outside memory service still, so that a backup can copy its files whole.</summary>
/// <remarks>
/// The memory kit keeps plain SQLite files and has no call that closes them. A copy made while it writes
/// can be torn, so it is stopped for the copy and started again after it. This is all a backup asks of
/// the service, so the data layer needs nothing of the agent's.
/// </remarks>
public interface IMemoryServicePause
{
    /// <summary>
    /// Stops the service and returns once nothing of it runs or can start. Disposing the handle lets it
    /// start again. Pauses may overlap; the service starts again after the last one ends.
    /// </summary>
    /// <param name="limit">The longest wait for the service to stop.</param>
    /// <param name="cancellationToken">Cancels the wait; then nothing is held.</param>
    /// <exception cref="TimeoutException">The service did not stop within <paramref name="limit"/>; nothing is held.</exception>
    Task<IAsyncDisposable> PauseAsync(TimeSpan limit, CancellationToken cancellationToken);
}
