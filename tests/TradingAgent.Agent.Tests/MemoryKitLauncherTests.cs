using System.Diagnostics;
using Microsoft.Extensions.Logging;
using TradingAgent.Agent.Mcp;
using TradingAgent.Agent.Memory.Mem0;
using TradingAgent.Core.Settings;
using Xunit;

namespace TradingAgent.Agent.Tests;

public sealed class MemoryKitLauncherTests
{
    private static readonly string _app = Path.Combine(Path.GetTempPath(), "repo", "src", "TradingAgent.App", "bin", "Debug");
    private static readonly string _repo = Path.Combine(Path.GetTempPath(), "repo");
    private static readonly string _node = OperatingSystem.IsWindows() ? "node.exe" : "node";

    [Theory]
    [InlineData("http://localhost:11434/v1")]
    [InlineData("http://LOCALHOST:11434/v1")]
    [InlineData("https://localhost/v1")]
    [InlineData("http://127.0.0.1:9931/v1")]
    [InlineData("http://127.5.6.7:1234")]
    [InlineData("http://[::1]:1234/v1")]
    [InlineData(" http://127.0.0.1:8080/v1 ")]
    public void An_address_on_this_computer_is_accepted(string address)
    {
        Assert.True(LoopbackAddress.IsLocal(address));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("localhost:11434")]
    [InlineData("ftp://127.0.0.1/")]
    [InlineData("file:///C:/models")]
    [InlineData("http://localhost.evil.com/v1")]
    [InlineData("http://127.0.0.1.evil.com/v1")]
    [InlineData("http://evil.com/127.0.0.1")]
    [InlineData("http://0.0.0.0:11434/v1")]
    [InlineData("http://192.168.1.20:11434/v1")]
    [InlineData("http://10.0.0.5/v1")]
    [InlineData("http://[::]:11434/v1")]
    [InlineData("http://[::ffff:192.168.1.20]/v1")]
    [InlineData("http://127.0.0.1@evil.com/v1")]
    [InlineData("http://localhost:11434@evil.com/v1")]
    [InlineData("http://evil.com@127.0.0.1/v1")]
    [InlineData("http://user:pass@localhost/v1")]
    [InlineData("http://localhost./v1")]
    [InlineData("http://api.openai.com/v1")]
    public void Any_other_address_is_refused_without_looking_it_up(string? address)
    {
        Assert.False(LoopbackAddress.IsLocal(address));
    }

    [Fact]
    public void A_published_app_runs_its_bundled_kit_with_the_trade_kits_node()
    {
        var script = Path.Combine(_app, "memory-kit", "server.mjs");
        var node = Path.Combine(_app, "atk", "node", _node);
        var command = MemoryKitCommandResolver.Resolve(
            _app,
            isDevelopmentBuild: false,
            file => file == script || file == node,
            folder => folder == Path.Combine(_app, "memory-kit", "node_modules"),
            _ => "/usr/bin/node",
            _ => "v22.11.0",
            out var reason);

        Assert.Equal(new MemoryKitCommand(node, script, "bundled"), command);
        Assert.Null(reason);
    }

    [Fact]
    public void A_release_build_never_looks_outside_its_own_folder()
    {
        var script = Path.Combine(_repo, "build", "memory-kit", "server.mjs");
        var command = MemoryKitCommandResolver.Resolve(
            _app,
            isDevelopmentBuild: false,
            file => file == script,
            _ => true,
            _ => "/usr/bin/node",
            _ => "v22.11.0",
            out var reason);

        Assert.Null(command);
        Assert.Equal(Mem0Service.KitMissing, reason);
    }

    [Fact]
    public void A_development_build_finds_the_kit_of_the_source_tree_with_node_from_the_path()
    {
        var kit = Path.Combine(_repo, "build", "memory-kit");
        var command = MemoryKitCommandResolver.Resolve(
            _app,
            isDevelopmentBuild: true,
            file => file == Path.Combine(kit, "server.mjs"),
            folder => folder == Path.Combine(kit, "node_modules"),
            name => name == _node ? "/tools/" + name : null,
            _ => "v22.11.0",
            out var reason);

        Assert.Equal(new MemoryKitCommand("/tools/" + _node, Path.Combine(kit, "server.mjs"), "development"), command);
        Assert.Null(reason);
    }

    [Fact]
    public void A_source_tree_kit_whose_packages_are_not_installed_is_not_used()
    {
        var kit = Path.Combine(_repo, "build", "memory-kit");
        var command = MemoryKitCommandResolver.Resolve(
            _app,
            isDevelopmentBuild: true,
            file => file == Path.Combine(kit, "server.mjs"),
            _ => false,
            name => "/tools/" + name,
            _ => "v22.11.0",
            out var reason);

        Assert.Null(command);
        Assert.Equal(MemoryKitCommandResolver.DevelopmentKitMissing, reason);
    }

    [Fact]
    public void Without_node_on_the_path_a_development_build_has_no_kit_and_never_downloads_one()
    {
        var kit = Path.Combine(_repo, "build", "memory-kit");
        var asked = new List<string>();
        var command = MemoryKitCommandResolver.Resolve(
            _app,
            isDevelopmentBuild: true,
            file => file == Path.Combine(kit, "server.mjs"),
            _ => true,
            name =>
            {
                asked.Add(name);
                return name.StartsWith("npx", StringComparison.Ordinal) ? "/tools/" + name : null;
            },
            _ => "v22.11.0",
            out var reason);

        Assert.Null(command);
        Assert.Equal(MemoryKitCommandResolver.DevelopmentKitMissing, reason);
        Assert.Equal([_node], asked);
    }

    [Fact]
    public void A_development_build_prefers_the_pinned_node_of_the_source_tree_and_asks_nothing_of_the_path()
    {
        var kit = Path.Combine(_repo, "build", "memory-kit");
        var local = OperatingSystem.IsWindows() ? Path.Combine(kit, ".node", "node.exe") : Path.Combine(kit, ".node", "bin", "node");
        var asked = new List<string>();
        var command = MemoryKitCommandResolver.Resolve(
            _app,
            isDevelopmentBuild: true,
            file => file == Path.Combine(kit, "server.mjs") || file == local,
            folder => folder == Path.Combine(kit, "node_modules"),
            name =>
            {
                asked.Add(name);
                return "/tools/" + name;
            },
            node =>
            {
                asked.Add(node);
                return "v25.3.0";
            },
            out var reason);

        Assert.Equal(new MemoryKitCommand(local, Path.Combine(kit, "server.mjs"), "development"), command);
        Assert.Null(reason);
        Assert.Empty(asked);
    }

    [Theory]
    [InlineData("v22.11.0", true)]
    [InlineData("v22.0.0", true)]
    [InlineData("v25.3.0", false)]
    [InlineData("v2.2.0", false)]
    [InlineData("v220.1.0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("22.11.0", false)]
    public void Without_a_node_of_its_own_a_development_build_uses_the_path_node_only_when_it_is_node_22(string? version, bool used)
    {
        var kit = Path.Combine(_repo, "build", "memory-kit");
        var command = MemoryKitCommandResolver.Resolve(
            _app,
            isDevelopmentBuild: true,
            file => file == Path.Combine(kit, "server.mjs"),
            folder => folder == Path.Combine(kit, "node_modules"),
            name => "/tools/" + name,
            node => node == "/tools/" + _node ? version : throw new InvalidOperationException(node),
            out var reason);

        if (used)
        {
            Assert.Equal(new MemoryKitCommand("/tools/" + _node, Path.Combine(kit, "server.mjs"), "development"), command);
            Assert.Null(reason);
        }
        else
        {
            Assert.Null(command);
            Assert.Equal(MemoryKitCommandResolver.DevelopmentNodeMismatch, reason);
            Assert.Contains("setup-dev.ps1", reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_environment_is_exactly_the_kits_own_and_nothing_that_carries_a_key()
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = @"C:\Windows",
            ["SYSTEMROOT"] = @"C:\Windows",
            ["USERPROFILE"] = @"C:\Users\someone",
            ["OPENAI_API_KEY"] = "sk-from-the-shell",
            ["OPENAI_BASE_URL"] = "https://elsewhere.example",
            ["OPENAI_ORG_ID"] = "org",
            ["ANTHROPIC_AUTH_TOKEN"] = "token",
            ["ANTHROPIC_MODEL"] = "model",
            ["GROQ_API_KEY"] = "key",
            ["HF_AUTH_TOKEN"] = "token",
            ["OLLAMA_BASE_URL"] = "http://192.168.1.20:11434",
            ["MEM0_TELEMETRY"] = "true",
            ["MEMORY_KIT_CHAT_URL"] = "http://192.168.1.20/v1",
        };
        var data = Path.Combine("D:", "data", "memory-kit");

        MemoryKitLauncher.ApplyEnvironment(environment, data, new MemoryKitLaunchOptions("http://127.0.0.1:11434/v1", "nomic-embed-text", null, null));

        Assert.Equal(
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = @"C:\Windows",
                ["SYSTEMROOT"] = @"C:\Windows",
                ["USERPROFILE"] = Path.Combine(data, "home"),
                ["HOME"] = Path.Combine(data, "home"),
                ["MEM0_DIR"] = Path.Combine(data, "mem0"),
                ["MEM0_TELEMETRY"] = "false",
                ["MEMORY_KIT_DATA_DIR"] = data,
                ["MEMORY_KIT_EMBED_URL"] = "http://127.0.0.1:11434/v1",
                ["MEMORY_KIT_EMBED_MODEL"] = "nomic-embed-text",
            },
            environment);
    }

    [Fact]
    public void A_chat_model_is_passed_only_with_its_address()
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        MemoryKitLauncher.ApplyEnvironment(environment, "/data/memory-kit", new MemoryKitLaunchOptions("http://localhost:1234/v1", "embed", "http://localhost:1234/v1", "qwen3"));

        Assert.Equal("http://localhost:1234/v1", environment["MEMORY_KIT_CHAT_URL"]);
        Assert.Equal("qwen3", environment["MEMORY_KIT_CHAT_MODEL"]);
        Assert.DoesNotContain("MEMORY_KIT_CHAT_TIMEOUT_MS", environment.Keys);
        Assert.DoesNotContain("MEMORY_KIT_EMBED_DIMENSION", environment.Keys);
    }

    [Fact]
    public void The_kit_starts_from_the_short_list_of_inherited_variables_with_its_own_added()
    {
        const string Secret = "TRADINGAGENT_TEST_API_KEY";
        Environment.SetEnvironmentVariable(Secret, "must-not-be-inherited");
        try
        {
            var start = ProcessTransport.CreateStartInfo("node.exe", ["server.mjs"]);
            MemoryKitLauncher.ApplyEnvironment(start.Environment, "/data/memory-kit", new MemoryKitLaunchOptions("http://localhost:1/v1", "m", null, null));

            Assert.DoesNotContain(Secret, start.Environment.Keys);
            Assert.All(start.Environment.Keys, name => Assert.True(
                ProcessTransport.InheritedVariables.Contains(name, StringComparer.OrdinalIgnoreCase)
                || name.StartsWith("MEMORY_KIT_", StringComparison.Ordinal)
                || name.StartsWith("MEM0_", StringComparison.Ordinal),
                name));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Secret, null);
        }
    }

    [Fact]
    public void Only_the_kits_own_lines_reach_the_log_and_they_are_cut()
    {
        var log = new RecordingLogger<MemoryKitLauncher>();
        var tooLong = MemoryKitLauncher.KitLinePrefix + " info " + new string('x', 1000);

        MemoryKitLauncher.LogKitLine(log, "memory-kit: info started");
        MemoryKitLauncher.LogKitLine(log, "The user never trades more than 2x leverage.");
        MemoryKitLauncher.LogKitLine(log, "  memory-kit: indented, so not the kit's");
        MemoryKitLauncher.LogKitLine(log, "Error: connect ECONNREFUSED while embedding 'my secret plan'");
        MemoryKitLauncher.LogKitLine(log, tooLong);

        Assert.Equal(2, log.Lines.Count);
        Assert.Equal("[memory-kit] memory-kit: info started", log.Lines[0].Message);
        Assert.Equal(LogLevel.Information, log.Lines[0].Level);
        Assert.Equal(MemoryKitLauncher.MaxLoggedLine, ((string)log.Lines[1].Values[0]!).Length);
        Assert.DoesNotContain(log.Lines, line => line.Message.Contains("leverage", StringComparison.Ordinal) || line.Message.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_launcher_refuses_an_address_elsewhere_before_it_looks_for_the_kit()
    {
        var launcher = new MemoryKitLauncher(_app, isDevelopmentBuild: true, Path.Combine(Path.GetTempPath(), "never-made"), new NoJob(), new RecordingLogger<MemoryKitLauncher>());

        var refused = await Assert.ThrowsAsync<MemoryKitUnavailableException>(
            () => launcher.LaunchAsync(new MemoryKitLaunchOptions("http://localhost:1/v1", "m", "http://192.168.1.20/v1", "chat"), TestContext.Current.CancellationToken));

        Assert.Equal(Mem0Service.NotLocal, refused.Message);
    }

    [Theory]
    [InlineData("none", "", "", Mem0Service.NoLocalEmbedder)]
    [InlineData("openai", "", "", Mem0Service.NoLocalEmbedder)]
    [InlineData("llama", "", "", Mem0Service.NoEmbeddingModel)]
    [InlineData("custom", "", "embed", Mem0Service.NoEmbeddingModel)]
    [InlineData("custom", "http://192.168.1.20:8080/v1", "embed", Mem0Service.NotLocal)]
    [InlineData("ollama", "http://my-server:11434/v1", "", Mem0Service.NotLocal)]
    public void A_configuration_that_cannot_be_used_says_why(string provider, string url, string model, string reason)
    {
        var settings = new FakeSettings();
        settings.SetValue(SettingKeys.EmbeddingProvider, provider);
        settings.SetValue(SettingKeys.EmbeddingBaseUrl, url);
        settings.SetValue(SettingKeys.EmbeddingModel, model);

        Assert.Null(MemoryKitConfiguration.Read(settings, out var said));
        Assert.Equal(reason, said);
    }

    [Fact]
    public void A_chat_address_elsewhere_stops_the_kit_even_without_a_model()
    {
        var settings = new FakeSettings();
        settings.SetValue(SettingKeys.EmbeddingProvider, "ollama");
        settings.SetValue(SettingKeys.MemoryProviderChatUrl, "http://10.0.0.5:11434/v1");

        Assert.Null(MemoryKitConfiguration.Read(settings, out var reason));
        Assert.Equal(Mem0Service.NotLocal, reason);
    }

    [Fact]
    public void The_apps_local_embedding_provider_is_used_and_a_chat_model_needs_both_settings()
    {
        var settings = new FakeSettings();
        settings.SetValue(SettingKeys.EmbeddingProvider, "ollama");
        settings.SetValue(SettingKeys.MemoryProviderChatUrl, "http://localhost:11434/v1");

        Assert.Equal(new MemoryKitLaunchOptions("http://localhost:11434/v1", "nomic-embed-text", null, null), MemoryKitConfiguration.Read(settings, out _));

        settings.SetValue(SettingKeys.MemoryProviderChatModel, " qwen3:8b ");
        var options = MemoryKitConfiguration.Read(settings, out var reason);

        Assert.Null(reason);
        Assert.Equal(new MemoryKitLaunchOptions("http://localhost:11434/v1", "nomic-embed-text", "http://localhost:11434/v1", "qwen3:8b"), options);
        Assert.True(options!.HasChat);
    }

    [Fact]
    public void A_model_name_the_kit_would_refuse_is_said_and_never_started_with()
    {
        var settings = new FakeSettings();
        settings.SetValue(SettingKeys.EmbeddingProvider, "ollama");
        settings.SetValue(SettingKeys.EmbeddingModel, new string('m', MemoryKitConfiguration.MaxModelName));
        Assert.NotNull(MemoryKitConfiguration.Read(settings, out _));

        settings.SetValue(SettingKeys.EmbeddingModel, new string('m', MemoryKitConfiguration.MaxModelName + 1));
        Assert.Null(MemoryKitConfiguration.Read(settings, out var embedReason));

        settings.SetValue(SettingKeys.EmbeddingModel, "nomic-embed-text");
        settings.SetValue(SettingKeys.MemoryProviderChatUrl, "http://localhost:11434/v1");
        settings.SetValue(SettingKeys.MemoryProviderChatModel, new string('q', MemoryKitConfiguration.MaxModelName + 1));
        Assert.Null(MemoryKitConfiguration.Read(settings, out var chatReason));

        Assert.Equal((Mem0Service.ModelNameTooLong, Mem0Service.ModelNameTooLong), (embedReason, chatReason));
    }

    /// <summary>The kit closes its databases when its input closes; ended by force it loses the write under way.</summary>
    [Fact]
    public async Task A_graceful_transport_lets_the_server_end_by_itself_when_its_input_closes()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Uses sort.exe, a program that reads its input to the end and exits.");

        var graceful = await ExitCodeAfterDisposeAsync(TimeSpan.FromSeconds(5));
        var forced = await ExitCodeAfterDisposeAsync(default);

        Assert.Equal(0, graceful);
        Assert.NotEqual(0, forced);
    }

    private static async Task<int> ExitCodeAfterDisposeAsync(TimeSpan gracefulExit)
    {
        var process = Process.Start(ProcessTransport.CreateStartInfo("sort.exe", []))!;
        using var watcher = Process.GetProcessById(process.Id);
        // Opens a handle of its own, so that the exit code can be read after the transport let go of the process.
        _ = watcher.Handle;
        var transport = new ProcessTransport(process, _ => { }, gracefulExit);
        Assert.Equal(process.Id, transport.ProcessId);

        await transport.DisposeAsync();
        await watcher.WaitForExitAsync(TestContext.Current.CancellationToken);
        return watcher.ExitCode;
    }

    private sealed class NoJob : TradingAgent.Core.Shell.IChildProcessJob
    {
        public void Add(System.Diagnostics.Process process)
        {
        }
    }
}
