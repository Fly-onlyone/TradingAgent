using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TradingAgent.Agent.Atk;
using TradingAgent.Agent.Knowledge;
using TradingAgent.Agent.Mcp;
using TradingAgent.Agent.Memory;
using TradingAgent.Agent.Memory.Mem0;
using TradingAgent.Core;
using TradingAgent.Core.Memory;
using TradingAgent.Core.Settings;
using TradingAgent.Data;
using TradingAgent.Data.Knowledge;
using TradingAgent.Data.News;
using TradingAgent.Data.Trading;
using Xunit;

namespace TradingAgent.Agent.Tests;

/// <summary>
/// What the live tests of the memory kit share: the switch that turns them on, the real embedding
/// server (behind a proxy that counts the calls), and the fake chat and embedding server of the kit's own
/// tests (<c>build/memory-kit/test/fake-openai.mjs</c>), run as a child process.
/// </summary>
/// <remarks>
/// <para>
/// Nothing starts before a test asks for it, so a run without <c>TRADINGAGENT_LIVE_TESTS=1</c> starts no
/// process at all. The kit is the one in <c>build/memory-kit</c>, found the way a Debug build of the app
/// finds it, and run with the <c>node</c> on the PATH, which must be Node 22 (the native module of the kit
/// is installed for it by <c>setup-dev.ps1</c>).
/// </para>
/// <para>
/// The embedding server is the one named by <c>TRADINGAGENT_EMBEDDING_URL</c> and
/// <c>TRADINGAGENT_EMBEDDING_MODEL</c> (defaults: a llama.cpp server on port 9931 with Qwen3 Embedding
/// 0.6B). It is someone's own server: every call is counted and printed, so a change that multiplies them
/// is seen.
/// </para>
/// </remarks>
public sealed class LiveKitEnvironment : IAsyncDisposable
{
    public const string DefaultEmbeddingUrl = "http://127.0.0.1:9931/v1";

    public const string DefaultEmbeddingModel = "Qwen/Qwen3-Embedding-0.6B-GGUF:Q8_0";

    private readonly SemaphoreSlim _starting = new(1, 1);
    private CountingEmbeddingProxy? _proxy;
    private FakeOpenAiProcess? _fake;

    public static bool IsOn => Environment.GetEnvironmentVariable("TRADINGAGENT_LIVE_TESTS") == "1";

    public static string EmbeddingUrl =>
        Environment.GetEnvironmentVariable("TRADINGAGENT_EMBEDDING_URL") is { Length: > 0 } url ? url : DefaultEmbeddingUrl;

    public static string EmbeddingModel =>
        Environment.GetEnvironmentVariable("TRADINGAGENT_EMBEDDING_MODEL") is { Length: > 0 } model ? model : DefaultEmbeddingModel;

    /// <summary>The kit's folder in the source tree: <c>build/memory-kit</c>, found by going up from the tests.</summary>
    public static string KitFolder
    {
        get
        {
            for (var folder = AppContext.BaseDirectory; !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
            {
                var kit = Path.Combine(folder, "build", MemoryKitCommandResolver.BundledFolder);
                if (File.Exists(Path.Combine(kit, MemoryKitCommandResolver.ScriptName)))
                {
                    return kit;
                }
            }

            throw new InvalidOperationException("build/memory-kit was not found above the test's folder.");
        }
    }

    public static void SkipUnlessLive() =>
        Assert.SkipUnless(IsOn, "Set TRADINGAGENT_LIVE_TESTS=1 to run the real memory kit (Node 22 on the PATH, build/memory-kit/setup-dev.ps1 run once).");

    /// <summary>The <c>node</c> on the PATH, after a check that it is Node 22 and that the kit is installed.</summary>
    public static string Node()
    {
        var node = AtkCommandResolver.FindOnPath(OperatingSystem.IsWindows() ? "node.exe" : "node")
            ?? throw new InvalidOperationException("No node on the PATH. Put Node 22 first on the PATH.");
        var start = ProcessTransport.CreateStartInfo(node, ["--version"]);
        using var process = Process.Start(start)!;
        var version = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.True(
            version.StartsWith("v22.", StringComparison.Ordinal),
            $"The memory kit's native module is installed for Node 22, and the node on the PATH is {version}. Put Node 22 first on the PATH.");
        Assert.True(
            Directory.Exists(Path.Combine(KitFolder, "node_modules")),
            "The memory kit is not installed: run build/memory-kit/setup-dev.ps1 with Node 22 on the PATH.");
        return node;
    }

    /// <summary>The real embedding server, behind the counting proxy.</summary>
    public async Task<CountingEmbeddingProxy> RealEmbeddingsAsync()
    {
        await _starting.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            return _proxy ??= new CountingEmbeddingProxy(EmbeddingUrl);
        }
        finally
        {
            _starting.Release();
        }
    }

    /// <summary>The fake OpenAI-compatible server: canned chat replies (model <c>fake-&lt;mode&gt;</c>) and hashed embeddings (<c>fake-embed-&lt;dimension&gt;</c>).</summary>
    public async Task<FakeOpenAiProcess> FakeServerAsync()
    {
        await _starting.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            return _fake ??= await FakeOpenAiProcess.StartAsync(Node(), KitFolder, TestContext.Current.CancellationToken);
        }
        finally
        {
            _starting.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_fake is not null)
        {
            await _fake.DisposeAsync();
        }

        if (_proxy is not null)
        {
            await _proxy.DisposeAsync();
        }

        _starting.Dispose();
    }
}

/// <summary>The kit's fake OpenAI-compatible server, run by Node as a child process without a window.</summary>
public sealed class FakeOpenAiProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Task _stderr;

    private FakeOpenAiProcess(Process process, string url)
    {
        _process = process;
        Url = url;
        ProcessId = process.Id;
        _stderr = process.StandardError.ReadToEndAsync();
    }

    /// <summary>Its base address, <c>http://127.0.0.1:&lt;port&gt;/v1</c>.</summary>
    public string Url { get; }

    public int ProcessId { get; }

    public static async Task<FakeOpenAiProcess> StartAsync(string node, string kitFolder, CancellationToken cancellationToken)
    {
        var start = ProcessTransport.CreateStartInfo(node, [Path.Combine(kitFolder, "test", "serve-fake-openai.mjs")]);
        var process = Process.Start(start)!;
        try
        {
            var line = await process.StandardOutput.ReadLineAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
                ?? throw new InvalidOperationException("The fake OpenAI server ended before it said its address.");
            using var said = JsonDocument.Parse(line);
            return new FakeOpenAiProcess(process, said.RootElement.GetProperty("url").GetString()!);
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _process.StandardInput.Close();
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }

        await _stderr.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _process.Dispose();
    }
}

/// <summary>
/// A loopback HTTP proxy in front of an OpenAI-compatible server that counts the embedding requests and
/// texts that reach it. HTTP/1.1 with a <c>Content-Length</c>, as the kit's client and the app's send it.
/// </summary>
public sealed class CountingEmbeddingProxy : IAsyncDisposable
{
    private static readonly byte[] _headerEnd = "\r\n\r\n"u8.ToArray();

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly HttpClient _upstream = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromMinutes(3) };
    private readonly Uri _target;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;
    private int _requests;
    private int _texts;

    public CountingEmbeddingProxy(string upstreamBaseUrl)
    {
        var upstream = new Uri(upstreamBaseUrl);
        _target = new Uri(upstream.GetLeftPart(UriPartial.Authority) + "/");
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Url = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}{upstream.AbsolutePath.TrimEnd('/')}");
        _accepting = Task.Run(AcceptAsync);
    }

    /// <summary>The proxy's base address, with the same path as the server's.</summary>
    public string Url { get; }

    /// <summary>Embedding requests that reached the server.</summary>
    public int Requests => Volatile.Read(ref _requests);

    /// <summary>Texts embedded by those requests.</summary>
    public int Texts => Volatile.Read(ref _texts);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _upstream.Dispose();
        _stop.Dispose();
    }

    private static int IndexOf(List<byte> bytes, byte[] pattern)
    {
        for (var start = 0; start + pattern.Length <= bytes.Count; start++)
        {
            var found = true;
            for (var offset = 0; offset < pattern.Length && found; offset++)
            {
                found = bytes[start + offset] == pattern[offset];
            }

            if (found)
            {
                return start;
            }
        }

        return -1;
    }

    private static async Task<bool> FillAsync(Stream stream, List<byte> pending, byte[] chunk, CancellationToken cancellationToken)
    {
        var read = await stream.ReadAsync(chunk, cancellationToken);
        if (read == 0)
        {
            return false;
        }

        pending.AddRange(chunk.AsSpan(0, read));
        return true;
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Stopped.
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var pending = new List<byte>();
                var chunk = new byte[16384];
                while (!_stop.IsCancellationRequested)
                {
                    int end;
                    while ((end = IndexOf(pending, _headerEnd)) < 0)
                    {
                        if (!await FillAsync(stream, pending, chunk, _stop.Token))
                        {
                            return;
                        }
                    }

                    var head = Encoding.ASCII.GetString([.. pending.GetRange(0, end)]).Split("\r\n");
                    pending.RemoveRange(0, end + _headerEnd.Length);
                    var requestLine = head[0].Split(' ');
                    var headers = head.Skip(1)
                        .Select(line => line.Split(':', 2))
                        .Where(parts => parts.Length == 2)
                        .GroupBy(parts => parts[0].Trim(), StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(group => group.Key, group => group.First()[1].Trim(), StringComparer.OrdinalIgnoreCase);
                    var length = headers.TryGetValue("Content-Length", out var given) ? int.Parse(given, CultureInfo.InvariantCulture) : 0;
                    while (pending.Count < length)
                    {
                        if (!await FillAsync(stream, pending, chunk, _stop.Token))
                        {
                            return;
                        }
                    }

                    var body = pending.GetRange(0, length).ToArray();
                    pending.RemoveRange(0, length);
                    var reply = await ForwardAsync(requestLine[0], requestLine[1], headers, body);
                    await stream.WriteAsync(reply, _stop.Token);
                    if (headers.TryGetValue("Connection", out var connection) && connection.Equals("close", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The client went away, or the proxy stops.
            }
        }
    }

    private async Task<byte[]> ForwardAsync(string method, string path, Dictionary<string, string> headers, byte[] body)
    {
        if (method == "POST" && path.EndsWith("/embeddings", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _requests);
            using var json = JsonDocument.Parse(body);
            var input = json.RootElement.GetProperty("input");
            Interlocked.Add(ref _texts, input.ValueKind == JsonValueKind.Array ? input.GetArrayLength() : 1);
        }

        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(_target, path.TrimStart('/')));
        if (body.Length > 0)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.TryAddWithoutValidation("Content-Type", headers.GetValueOrDefault("Content-Type", "application/json"));
        }

        using var response = await _upstream.SendAsync(request, _stop.Token);
        var content = await response.Content.ReadAsByteArrayAsync(_stop.Token);
        var type = response.Content.Headers.ContentType?.ToString() ?? "application/json";
        var head = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 {(int)response.StatusCode} {response.ReasonPhrase}\r\nContent-Type: {type}\r\nContent-Length: {content.Length}\r\nConnection: keep-alive\r\n\r\n");
        return [.. Encoding.ASCII.GetBytes(head), .. content];
    }
}

/// <summary>Starts the kit with the real launcher and keeps the id of every process it started.</summary>
internal sealed class RecordingKitLauncher(IMemoryKitLauncher inner) : IMemoryKitLauncher
{
    private readonly List<int> _ids = [];

    public IReadOnlyList<int> ProcessIds
    {
        get
        {
            lock (_ids)
            {
                return [.. _ids];
            }
        }
    }

    public async Task<IMcpTransport> LaunchAsync(MemoryKitLaunchOptions options, CancellationToken cancellationToken)
    {
        var transport = await inner.LaunchAsync(options, cancellationToken);
        if (transport is ProcessTransport process)
        {
            lock (_ids)
            {
                _ids.Add(process.ProcessId);
            }
        }

        return transport;
    }
}

/// <summary>One row of the kit's store, read from its database file.</summary>
internal sealed record StoredRow(string Id, string Text, string? Kind, string? ItemId, bool Trusted, string? Scope);

/// <summary>
/// The memory service as the app wires it, over a temporary database and a temporary data folder: the
/// real <see cref="Mem0Service"/>, the real launcher and kit, the feeder, the manager and the merged search.
/// </summary>
internal sealed class LiveKitHarness : IAsyncDisposable
{
    private readonly bool _ownsFolder;
    private readonly bool _ownsKnowledge;

    /// <param name="embedUrl">The embedding server's base address.</param>
    /// <param name="embedModel">Its model.</param>
    /// <param name="chatUrl">The chat model's server; null for none.</param>
    /// <param name="chatModel">The chat model; null for none.</param>
    /// <param name="dataDirectory">The kit's folder; null for a new temporary one, removed at the end.</param>
    /// <param name="knowledge">The database to mirror; null for a new one. Its settings are changed.</param>
    public LiveKitHarness(string embedUrl, string embedModel, string? chatUrl = null, string? chatModel = null, string? dataDirectory = null, KnowledgeHarness? knowledge = null)
    {
        _ownsFolder = dataDirectory is null;
        _ownsKnowledge = knowledge is null;
        Knowledge = knowledge ?? new KnowledgeHarness();
        DataDirectory = dataDirectory ?? Directory.CreateTempSubdirectory("ta-live-kit-").FullName;
        var settings = Knowledge.Settings;
        settings.SetValue(SettingKeys.MemoryProvider, MemoryKitConfiguration.Mem0);
        settings.SetValue(SettingKeys.EmbeddingProvider, EmbedderResolver.Custom);
        settings.SetValue(SettingKeys.EmbeddingBaseUrl, embedUrl);
        settings.SetValue(SettingKeys.EmbeddingModel, embedModel);
        settings.SetValue(SettingKeys.MemoryProviderChatUrl, chatUrl ?? string.Empty);
        settings.SetValue(SettingKeys.MemoryProviderChatModel, chatModel ?? string.Empty);
        Ledger = new SqliteMemoryProviderLedger(Knowledge.Database, TimeProvider.System);
        Launcher = new RecordingKitLauncher(new MemoryKitLauncher(AppContext.BaseDirectory, isDevelopmentBuild: true, DataDirectory, new NoJob(), LauncherLog));
        (Service, Feeder, Manager, Search) = Wire();
    }

    public KnowledgeHarness Knowledge { get; }

    public string DataDirectory { get; }

    public SqliteMemoryProviderLedger Ledger { get; }

    public RecordingKitLauncher Launcher { get; }

    public RecordingLogger<Mem0Service> ServiceLog { get; } = new();

    public RecordingLogger<MemoryKitLauncher> LauncherLog { get; } = new();

    public Mem0Service Service { get; private set; }

    public ProviderFeeder Feeder { get; private set; }

    public MemoryManager Manager { get; private set; }

    public MergedSearch Search { get; private set; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Starts the service and waits until it is ready.</summary>
    /// <returns>How long it took.</returns>
    public async Task<TimeSpan> StartAsync()
    {
        var watch = Stopwatch.StartNew();
        await Service.StartAsync(Ct);
        await WaitForAsync(() => Service.Status == ProviderStatus.Ready, TimeSpan.FromSeconds(90), "ready");
        return watch.Elapsed;
    }

    /// <summary>Stops the service, as the app does when it closes.</summary>
    /// <returns>How long it took.</returns>
    public async Task<TimeSpan> StopAsync()
    {
        var watch = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Service.StopAsync(deadline.Token);
        return watch.Elapsed;
    }

    /// <summary>A new service over the same folder, database and ledger: the app started again.</summary>
    public async Task RestartAsync()
    {
        await StopAsync();
        Feeder.Dispose();
        (Service, Feeder, Manager, Search) = Wire();
    }

    public async Task WaitForAsync(Func<bool> reached, TimeSpan patience, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!reached())
        {
            if (watch.Elapsed > patience)
            {
                Assert.Fail($"The memory service did not get {what} in {patience.TotalSeconds} s; it is {Service.Status}: {Service.StatusText}");
            }

            await Task.Delay(50, Ct);
        }
    }

    /// <summary>Every row of the kit's store, read from its database file (read only, beside the kit).</summary>
    public IReadOnlyList<StoredRow> StoredRows()
    {
        var path = Path.Combine(DataDirectory, "store", "vectors.db");
        if (!File.Exists(path))
        {
            return [];
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, payload FROM vectors;";
        using var reader = command.ExecuteReader();
        var rows = new List<StoredRow>();
        while (reader.Read())
        {
            using var payload = JsonDocument.Parse(reader.GetString(1));
            var root = payload.RootElement;
            rows.Add(new StoredRow(
                reader.GetString(0),
                Text(root, "data") ?? string.Empty,
                Text(root, "kind"),
                Text(root, "item_id"),
                root.TryGetProperty("trusted", out var trusted) && trusted.ValueKind == JsonValueKind.True,
                Text(root, "userId") ?? Text(root, "user_id")));
        }

        return rows;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        Feeder.Dispose();
        if (_ownsKnowledge)
        {
            Knowledge.Dispose();
        }

        if (_ownsFolder)
        {
            DeleteFolder(DataDirectory);
        }
    }

    public static void DeleteFolder(string folder)
    {
        for (var attempt = 0; attempt < 10 && Directory.Exists(folder); attempt++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file the kit had open is let go a moment after it ends.
                Thread.Sleep(200);
            }
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private (Mem0Service Service, ProviderFeeder Feeder, MemoryManager Manager, MergedSearch Search) Wire()
    {
        var service = new Mem0Service(Launcher, Knowledge.Settings, Ledger, new AppInfo("0.0.0-live", IsDevelopmentBuild: true), TimeProvider.System, ServiceLog);
        var feeder = new ProviderFeeder(service, service, Ledger, Knowledge.Index, null, TimeProvider.System, NullLogger<ProviderFeeder>.Instance);
        var manager = new MemoryManager(Knowledge.Provider, NullLogger<MemoryManager>.Instance, service) { SearchBudget = TimeSpan.FromSeconds(20) };
        return (service, feeder, manager, new MergedSearch(Knowledge.Search, Knowledge.Index, manager));
    }

    private sealed class NoJob : TradingAgent.Core.Shell.IChildProcessJob
    {
        public void Add(Process process)
        {
        }
    }
}

/// <summary>Puts items of the five kinds into a test database, the way the app's repositories do.</summary>
internal sealed class KnowledgeSeeder(KnowledgeHarness harness)
{
    private readonly TradeRepository _trades = new(harness.Database, harness.Clock);
    private readonly MirrorOrderRepository _orders = new(harness.Database, harness.Clock);
    private string? _source;
    private int _number;

    public string Memory(string text, MemoryOrigin origin) => harness.Memories.Add("preference", text, origin).Id;

    public string Strategy(string name, string text, StrategyOrigin origin) =>
        harness.Strategies.Save(new StrategyDraft(name, text, Origin: origin)).Strategy.Id;

    public string Lesson(string symbol, string text)
    {
        var published = harness.Clock.Now.ToUnixTimeMilliseconds();
        var order = _orders.Insert(
            new ExchangeOrder($"live-{++_number}", null, symbol, "sell", "market", "filled", 1m, 1m, null, 100m, published, published),
            null,
            ownOrder: false);
        var result = new TradeResult(order, symbol, "buy", 100, 95, -5, -5, published - 3_600_000, published);
        Assert.True(_trades.InsertLesson(result, text, "{}"));
        return harness.Database.First("SELECT id FROM trade_lessons WHERE order_id = $order;", reader => reader.GetString(0), ("$order", order))!;
    }

    public string Pattern(string name, string text)
    {
        var words = name.Split(' ');
        _trades.ReplacePattern(name, "indicator", text, "{}", 0.6, 20, 0.5, 12, words[0], words[1].TrimEnd(':'));
        return harness.Database.First("SELECT id FROM trading_patterns WHERE pattern_name = $name;", reader => reader.GetString(0), ("$name", name))!;
    }

    public string News(string title, string text)
    {
        if (_source is null)
        {
            harness.News.AddSource("Wire", "https://news.example.com/feed");
            _source = harness.News.ListSources()[0].Id;
        }

        harness.News.Insert(_source, new NewArticle($"https://news.example.com/{++_number}", title, text, harness.Clock.Now.ToUnixTimeMilliseconds(), []));
        return harness.News.Recent(100).First(article => article.Title == title).Id;
    }
}
