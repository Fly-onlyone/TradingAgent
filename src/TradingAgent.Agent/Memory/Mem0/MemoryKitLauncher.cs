using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using TradingAgent.Agent.Atk;
using TradingAgent.Agent.Mcp;
using TradingAgent.Core.Shell;

namespace TradingAgent.Agent.Memory.Mem0;

/// <summary>How the memory kit is started: a Node program and its script.</summary>
/// <param name="NodePath">The Node executable.</param>
/// <param name="ScriptPath">The kit's <c>server.mjs</c>.</param>
/// <param name="Source">Where it was found: <c>bundled</c> or <c>development</c>. For the log.</param>
public sealed record MemoryKitCommand(string NodePath, string ScriptPath, string Source);

/// <summary>The memory kit cannot be started on this computer; the message says why, for the user.</summary>
public sealed class MemoryKitUnavailableException : Exception
{
    public MemoryKitUnavailableException()
        : this(Mem0Service.KitMissing)
    {
    }

    public MemoryKitUnavailableException(string message)
        : base(message)
    {
    }

    public MemoryKitUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Finds the memory kit and the Node that runs it.</summary>
/// <remarks>
/// <para>
/// A published app carries the kit in <c>memory-kit\</c> next to its executable (<c>server.mjs</c> and
/// its <c>node_modules</c>), and runs it with the Node the trade kit's bundle brings
/// (<c>atk\node\node.exe</c>): one copy of Node is enough.
/// </para>
/// <para>
/// A development build also takes <c>build\memory-kit\server.mjs</c> of the source tree, found by going
/// up from the app's folder, with <c>node</c> from the PATH, once <c>setup-dev.ps1</c> was run there.
/// That Node must be the major version the native module was installed for (22): another one loads
/// the kit, which then reports a store that cannot be opened.
/// </para>
/// <para>
/// Never <c>npx</c> and never a download: that would run code fetched at the moment the app starts,
/// with the user's memories in reach. A release build never looks outside its own folder.
/// </para>
/// </remarks>
public static class MemoryKitCommandResolver
{
    public const string BundledFolder = "memory-kit";

    public const string ScriptName = "server.mjs";

    /// <summary>Said when a development build finds no kit.</summary>
    public const string DevelopmentKitMissing =
        "The memory kit was not found. Run build/memory-kit/setup-dev.ps1 with Node 22 on the PATH.";

    /// <param name="appDirectory">The folder of the app's executable.</param>
    /// <param name="isDevelopmentBuild">True for a Debug build, which may use the source tree's kit.</param>
    /// <param name="fileExists">Tells whether a file exists. A parameter so tests need no real files.</param>
    /// <param name="directoryExists">Tells whether a folder exists.</param>
    /// <param name="findOnPath">Returns the full path of a program on the PATH, or null.</param>
    /// <param name="reason">Why there is none, in a sentence for the user; null when one was found.</param>
    public static MemoryKitCommand? Resolve(
        string appDirectory,
        bool isDevelopmentBuild,
        Func<string, bool> fileExists,
        Func<string, bool> directoryExists,
        Func<string, string?> findOnPath,
        out string? reason)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        ArgumentNullException.ThrowIfNull(directoryExists);
        ArgumentNullException.ThrowIfNull(findOnPath);

        var windows = OperatingSystem.IsWindows();
        var bundledScript = Path.Combine(appDirectory, BundledFolder, ScriptName);
        var bundledNode = Path.Combine(appDirectory, "atk", "node", windows ? "node.exe" : "node");
        if (fileExists(bundledScript) && directoryExists(Path.Combine(appDirectory, BundledFolder, "node_modules")) && fileExists(bundledNode))
        {
            reason = null;
            return new MemoryKitCommand(bundledNode, bundledScript, "bundled");
        }

        if (isDevelopmentBuild)
        {
            for (var folder = appDirectory; !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
            {
                var kit = Path.Combine(folder, "build", BundledFolder);
                var script = Path.Combine(kit, ScriptName);
                if (!fileExists(script) || !directoryExists(Path.Combine(kit, "node_modules")))
                {
                    continue;
                }

                if (findOnPath(windows ? "node.exe" : "node") is { } node)
                {
                    reason = null;
                    return new MemoryKitCommand(node, script, "development");
                }

                break;
            }

            reason = DevelopmentKitMissing;
            return null;
        }

        reason = Mem0Service.KitMissing;
        return null;
    }
}

/// <summary>Starts the memory kit and returns the connection to it.</summary>
public interface IMemoryKitLauncher
{
    /// <exception cref="MemoryKitUnavailableException">The kit is not on this computer.</exception>
    Task<IMcpTransport> LaunchAsync(MemoryKitLaunchOptions options, CancellationToken cancellationToken);
}

/// <summary>Starts the memory kit as a child process tied to the app's lifetime.</summary>
/// <remarks>
/// <para>
/// <b>No secret of the app reaches the kit.</b> It starts from the short list of variables every tool
/// server gets (<see cref="ProcessTransport.CreateStartInfo"/>), and every name that carries a key or
/// points a client somewhere else is removed again here, in case that list grows. The kit talks only
/// to servers on this computer, which need no key.
/// </para>
/// <para>
/// <b>Everything it writes stays in its own folder</b> under the app's data folder: the store, and the
/// home folder the library inside it writes its own file to.
/// </para>
/// <para>
/// <b>What it writes to its error stream is logged only when the kit wrote it</b>: a line that starts
/// with <c>memory-kit:</c>. A library inside the kit could print a memory or a question there, and a
/// log is no place for either.
/// </para>
/// </remarks>
/// <param name="appDirectory">The folder of the app's executable.</param>
/// <param name="isDevelopmentBuild">True for a Debug build.</param>
/// <param name="dataDirectory">The kit's folder (<c>AppPaths.MemoryKitDirectory</c>). Created when missing.</param>
/// <param name="job">Ends the process when the app ends.</param>
/// <param name="logger">Receives the start and the kit's own lines. Never the environment.</param>
public sealed partial class MemoryKitLauncher(
    string appDirectory,
    bool isDevelopmentBuild,
    string dataDirectory,
    IChildProcessJob job,
    ILogger<MemoryKitLauncher> logger) : IMemoryKitLauncher
{
    /// <summary>The start of every line the kit itself writes to its error stream.</summary>
    public const string KitLinePrefix = "memory-kit:";

    /// <summary>The most characters of one logged line of the kit.</summary>
    public const int MaxLoggedLine = 300;

    /// <summary>How long a stop waits for the kit to end by itself before it is ended by force.</summary>
    /// <remarks>
    /// When its input closes, the kit lets calls under way finish, closes its databases and exits. Ended
    /// by force in the middle of a write, SQLite rolls the write back at the next start, so nothing breaks,
    /// but the write is lost. Without a call under way the kit is gone at once; this wait fits within the
    /// five seconds the app gives its background services when it closes.
    /// </remarks>
    public static readonly TimeSpan GracefulExit = TimeSpan.FromSeconds(3);

    public Task<IMcpTransport> LaunchAsync(MemoryKitLaunchOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Checked again here, at the last moment: no path may start the kit with an address elsewhere.
        if (!LoopbackAddress.IsLocal(options.EmbedUrl) || (options.ChatUrl is { } chat && !LoopbackAddress.IsLocal(chat)))
        {
            throw new MemoryKitUnavailableException(Mem0Service.NotLocal);
        }

        var command = MemoryKitCommandResolver.Resolve(appDirectory, isDevelopmentBuild, File.Exists, Directory.Exists, AtkCommandResolver.FindOnPath, out var reason)
            ?? throw new MemoryKitUnavailableException(reason ?? Mem0Service.KitMissing);

        Directory.CreateDirectory(dataDirectory);
        Directory.CreateDirectory(HomeOf(dataDirectory));
        Directory.CreateDirectory(Mem0DirectoryOf(dataDirectory));
        var start = ProcessTransport.CreateStartInfo(command.NodePath, [command.ScriptPath]);
        start.WorkingDirectory = dataDirectory;
        ApplyEnvironment(start.Environment, dataDirectory, options);

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new MemoryKitUnavailableException(Mem0Service.KitMissing);
        }
        catch (Win32Exception ex)
        {
            throw new MemoryKitUnavailableException(Mem0Service.KitMissing, ex);
        }

        try
        {
            job.Add(process);
        }
        catch (Win32Exception ex)
        {
            // It still runs and is still stopped on a normal exit; only a crash of the app would leave it.
            LogJobFailed(logger, ex);
        }

        LogStarted(logger, command.Source, options.HasChat, process.Id);
        IMcpTransport transport = new ProcessTransport(process, line => LogKitLine(logger, line), GracefulExit);
        return Task.FromResult(transport);
    }

    /// <summary>The home folder the kit is given.</summary>
    public static string HomeOf(string dataDirectory) => Path.Combine(dataDirectory, "home");

    /// <summary>The folder the library inside the kit keeps its own file in.</summary>
    public static string Mem0DirectoryOf(string dataDirectory) => Path.Combine(dataDirectory, "mem0");

    /// <summary>
    /// Sets the kit's folders and configuration, after removing every inherited variable that carries a
    /// key or points a client at another server. <c>internal</c> for tests.
    /// </summary>
    internal static void ApplyEnvironment(IDictionary<string, string?> environment, string dataDirectory, MemoryKitLaunchOptions options)
    {
        foreach (var name in environment.Keys.Where(IsRemoved).ToList())
        {
            environment.Remove(name);
        }

        environment["MEMORY_KIT_DATA_DIR"] = dataDirectory;
        // Node takes the home folder from USERPROFILE on Windows and from HOME elsewhere.
        environment["HOME"] = HomeOf(dataDirectory);
        environment["USERPROFILE"] = HomeOf(dataDirectory);
        environment["MEM0_DIR"] = Mem0DirectoryOf(dataDirectory);
        environment["MEM0_TELEMETRY"] = "false";
        environment["MEMORY_KIT_EMBED_URL"] = options.EmbedUrl;
        environment["MEMORY_KIT_EMBED_MODEL"] = options.EmbedModel;
        if (options.HasChat)
        {
            environment["MEMORY_KIT_CHAT_URL"] = options.ChatUrl;
            environment["MEMORY_KIT_CHAT_MODEL"] = options.ChatModel;
        }
    }

    /// <summary>
    /// The kit's own line, cut to <see cref="MaxLoggedLine"/> characters; null for any other line, which
    /// is not logged.
    /// </summary>
    internal static string? Loggable(string line)
    {
        if (!line.StartsWith(KitLinePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        if (line.Length <= MaxLoggedLine)
        {
            return line;
        }

        // Half of a character that takes two would make the line unfit to write.
        return line[..(char.IsHighSurrogate(line[MaxLoggedLine - 1]) ? MaxLoggedLine - 1 : MaxLoggedLine)];
    }

    /// <summary>Logs a line of the kit's error stream when <see cref="Loggable"/> keeps it.</summary>
    internal static void LogKitLine(ILogger logger, string line)
    {
        if (Loggable(line) is { } kept)
        {
            LogKit(logger, kept);
        }
    }

    private static bool IsRemoved(string name) =>
        name.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("_AUTH_TOKEN", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("_BASE_URL", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase)
        // Set below and nowhere else: a value from the app's own environment must not configure the kit.
        || name.StartsWith("MEMORY_KIT_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("MEM0_", StringComparison.OrdinalIgnoreCase);

    [LoggerMessage(Level = LogLevel.Information, Message = "Started the memory kit ({Source}, chat model: {HasChat}, process {ProcessId}).")]
    private static partial void LogStarted(ILogger logger, string source, bool hasChat, int processId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The memory kit could not be tied to the app's lifetime; it is stopped on a normal exit only.")]
    private static partial void LogJobFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "[memory-kit] {Line}")]
    private static partial void LogKit(ILogger logger, string line);
}
