using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using TradingAgent.Agent.Mcp;
using TradingAgent.Agent.Memory;
using TradingAgent.Agent.Memory.Mem0;

namespace TradingAgent.Agent.Tests;

/// <summary>
/// The memory kit in memory: a tool server that answers each tool of the contract as a test sets it,
/// and keeps every call it was sent.
/// </summary>
internal sealed class FakeMemoryKit
{
    public const string ReadyStatus =
        """{"ready":true,"version":"0.1.0","mem0":"3.3.1","embedder":{"model":"nomic-embed-text","dimension":768},"chat":null,"store":{"model":"nomic-embed-text","dimension":768,"matches":true},"count":3}""";

    private readonly Dictionary<string, Func<JsonElement, string?>> _tools = new(StringComparer.Ordinal);
    private readonly List<(string Tool, JsonElement Arguments)> _calls = [];

    public FakeMemoryKit()
    {
        Server.On("tools/call", parameters =>
        {
            var name = parameters.GetProperty("name").GetString()!;
            var arguments = parameters.GetProperty("arguments").Clone();
            lock (_calls)
            {
                _calls.Add((name, arguments));
            }

            Func<JsonElement, string?>? answer;
            lock (_tools)
            {
                _tools.TryGetValue(name, out answer);
            }

            var result = answer is null ? Error("internal") : answer(arguments);
            return result;
        });
        Tool("status", _ => Ok(ReadyStatus));
        Tool("wipe", _ => Ok("""{"deleted":0}"""));
        Tool("search", _ => Ok("""{"results":[]}"""));
        Tool("delete", arguments => Ok($$"""{"deleted":{{arguments.GetProperty("ids").GetArrayLength()}}}"""));
        Tool("trust", arguments => Ok($$"""{"trusted":{{arguments.GetProperty("ids").GetArrayLength()}}}"""));
        Tool("add_item", _ => Ok("""{"ids":["kit-1"]}"""));
        Tool("ids", _ => Ok("""{"items":[]}"""));
        Tool("rebuild", _ => Ok("""{"kept":0}"""));
    }

    public FakeMcpServer Server { get; } = new();

    /// <summary>Every call of one tool, in the order they came: their arguments.</summary>
    public IReadOnlyList<JsonElement> CallsOf(string tool)
    {
        lock (_calls)
        {
            return [.. _calls.Where(call => call.Tool == tool).Select(call => call.Arguments)];
        }
    }

    /// <summary>
    /// The names of every tool called, in order, without <c>ids</c>: the service's sweep of unchecked facts
    /// asks it on its own, at any moment after the kit is ready (<see cref="CallsOf"/> has those calls).
    /// </summary>
    public IReadOnlyList<string> Tools
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls.Select(call => call.Tool).Where(tool => tool != "ids")];
            }
        }
    }

    /// <summary>Sets how a tool answers: the result of <see cref="Ok"/> or <see cref="Error"/>, or null for no answer.</summary>
    public FakeMemoryKit Tool(string name, Func<JsonElement, string?> answer)
    {
        lock (_tools)
        {
            _tools[name] = answer;
        }

        return this;
    }

    /// <summary>A tool result whose text is <paramref name="json"/>.</summary>
    public static string Ok(string json) => Result(json, isError: false);

    /// <summary>A failed tool result with the contract's error code.</summary>
    public static string Error(string code) => Result($$"""{"error":"{{code}}","message":"It failed."}""", isError: true);

    private static string Result(string text, bool isError)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("content");
            writer.WriteStartObject();
            writer.WriteString("type", "text");
            writer.WriteString("text", text);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteBoolean("isError", isError);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}

/// <summary>Hands out prepared kits in place of starting a process, and keeps what it was asked to start with.</summary>
internal sealed class FakeMemoryKitLauncher : IMemoryKitLauncher
{
    private readonly Queue<Func<IMcpTransport>> _next = new();

    public List<MemoryKitLaunchOptions> Launches { get; } = [];

    /// <summary>The kit's store folder, as the real launcher names it; null for none.</summary>
    public string? StoreDirectory { get; set; }

    public List<FakeMemoryKit> Kits { get; } = [];

    /// <summary>Gets a value each time a launch was asked for.</summary>
    public Channel<int> Launched { get; } = Channel.CreateUnbounded<int>();

    public FakeMemoryKitLauncher Returns(FakeMemoryKit kit)
    {
        lock (_next)
        {
            _next.Enqueue(() =>
            {
                lock (Kits)
                {
                    Kits.Add(kit);
                }

                return kit.Server;
            });
        }

        return this;
    }

    public FakeMemoryKitLauncher IsNotInstalled()
    {
        lock (_next)
        {
            _next.Enqueue(() => throw new MemoryKitUnavailableException(Mem0Service.KitMissing));
        }

        return this;
    }

    public Task<IMcpTransport> LaunchAsync(MemoryKitLaunchOptions options, CancellationToken cancellationToken)
    {
        int count;
        lock (Launches)
        {
            Launches.Add(options);
            count = Launches.Count;
        }

        Launched.Writer.TryWrite(count);
        Func<IMcpTransport>? next;
        lock (_next)
        {
            _next.TryDequeue(out next);
        }

        if (next is null)
        {
            // A launch the test did not prepare gets a kit that answers as the contract says.
            Returns(new FakeMemoryKit());
            lock (_next)
            {
                next = _next.Dequeue();
            }
        }

        return Task.FromResult(next());
    }
}

/// <summary>Says whether an outside provider extracts from chats, as a test sets it.</summary>
internal sealed class FakeExtraction : IChatFactExtraction
{
    public bool ExtractsFromChats { get; set; }
}
