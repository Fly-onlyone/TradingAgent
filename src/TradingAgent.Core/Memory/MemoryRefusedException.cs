namespace TradingAgent.Core.Memory;

/// <summary>A text was not stored as a memory. The message says why, in words for a person and for a model.</summary>
public sealed class MemoryRefusedException : Exception
{
    public MemoryRefusedException()
    {
    }

    public MemoryRefusedException(string message)
        : base(message)
    {
    }

    public MemoryRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
