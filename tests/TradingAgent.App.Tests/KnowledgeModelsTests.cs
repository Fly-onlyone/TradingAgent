using System.Net;
using System.Text;
using TradingAgent.App.ViewModels;
using TradingAgent.Core.Settings;
using Xunit;

namespace TradingAgent.App.Tests;

/// <summary>A model server for tests: answers every question with the reply it is given, or refuses.</summary>
internal sealed class ModelServerStub : HttpMessageHandler
{
    public List<Uri> Requests { get; } = [];

    /// <summary>The body of the answer; null makes the server refuse the connection.</summary>
    public string? Reply { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request.RequestUri!);
        return Reply is null
            ? throw new HttpRequestException("Connection refused.")
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply, Encoding.UTF8, "application/json") });
    }
}

public sealed class KnowledgeModelsTests : IDisposable
{
    private const string OneModel = """{"data":[{"id":"Qwen/Qwen3-Embedding-0.6B-GGUF:Q8_0"}]}""";

    private readonly PagesHarness _pages = new();

    public void Dispose() => _pages.Dispose();

    private KnowledgeViewModel Page() =>
        new(_pages.Search, _pages.Index, _pages.Embedders, _pages.Indexer, _pages.Probe, _pages.Agent.Settings, _pages.Service, _pages.Mirror, action => action())
        {
            TypingDelay = TimeSpan.Zero,
        };

    [Fact]
    public async Task Choosing_llama_lists_the_models_and_fills_in_the_only_one()
    {
        _pages.ModelServer.Reply = OneModel;
        var page = Page();

        page.Provider = "llama";
        await page.Asking;

        Assert.Equal("http://127.0.0.1:9931/v1/models", _pages.ModelServer.Requests.Single().ToString());
        Assert.Equal(["Qwen/Qwen3-Embedding-0.6B-GGUF:Q8_0"], page.FoundModels);
        Assert.Equal("The server at http://127.0.0.1:9931/v1 offers 1 model.", page.ModelsLine);
        Assert.Equal("Qwen/Qwen3-Embedding-0.6B-GGUF:Q8_0", page.Model);
        Assert.Equal("Qwen/Qwen3-Embedding-0.6B-GGUF:Q8_0", _pages.Agent.Settings.GetValue(SettingKeys.EmbeddingModel));
        Assert.Contains("9931", page.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Several_models_are_offered_and_none_is_chosen_for_the_user()
    {
        _pages.ModelServer.Reply = """{"data":[{"id":"a"},{"id":"b"}]}""";
        var page = Page();

        page.Provider = "llama";
        await page.Asking;

        Assert.Equal(["a", "b"], page.FoundModels);
        Assert.Equal("The server at http://127.0.0.1:9931/v1 offers 2 models.", page.ModelsLine);
        Assert.Equal(string.Empty, page.Model);

        page.PickedModel = "b";
        Assert.Equal("b", page.Model);
        Assert.Equal("b", _pages.Agent.Settings.GetValue(SettingKeys.EmbeddingModel));
    }

    [Fact]
    public async Task A_model_the_user_typed_is_kept_and_a_provider_with_a_usual_model_is_not_overruled()
    {
        _pages.ModelServer.Reply = OneModel;
        var page = Page();
        page.Model = "my-own-model";

        page.Provider = "llama";
        await page.Asking;
        Assert.Equal("my-own-model", _pages.Agent.Settings.GetValue(SettingKeys.EmbeddingModel));

        page.Model = string.Empty;
        page.Provider = "ollama";
        await page.Asking;
        Assert.Equal(string.Empty, page.Model);
    }

    [Fact]
    public async Task A_new_address_asks_that_server()
    {
        _pages.ModelServer.Reply = OneModel;
        var page = Page();
        page.Provider = "custom";
        await page.Asking;
        Assert.Equal("Type the server's address to see its models.", page.ModelsLine);
        Assert.Empty(_pages.ModelServer.Requests);

        page.BaseUrl = "http://127.0.0.1:8080/v1";
        await page.Asking;

        Assert.Equal("http://127.0.0.1:8080/v1/models", _pages.ModelServer.Requests.Single().ToString());
        Assert.Equal("http://127.0.0.1:8080/v1", _pages.Agent.Settings.GetValue(SettingKeys.EmbeddingBaseUrl));
    }

    [Fact]
    public async Task A_server_that_does_not_answer_is_said_so_in_words_that_say_what_to_check()
    {
        _pages.ModelServer.Reply = null;
        var page = Page();

        page.Provider = "llama";
        await page.Asking;
        Assert.Equal("No server answered at http://127.0.0.1:9931/v1. Is the Llama app running?", page.ModelsLine);
        Assert.Empty(page.FoundModels);

        page.Provider = "ollama";
        await page.Asking;
        Assert.Equal("No server answered at http://localhost:11434/v1. Is Ollama running?", page.ModelsLine);

        _pages.ModelServer.Reply = "<html>nope</html>";
        await page.FindModelsAsync();
        Assert.Contains("did not answer with a list of models", page.ModelsLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAi_and_none_are_never_asked_for_models()
    {
        _pages.ModelServer.Reply = OneModel;
        var page = Page();

        page.Provider = "openai";
        await page.Asking;
        page.Provider = "none";
        await page.Asking;
        await page.FindModelsAsync();

        Assert.Empty(_pages.ModelServer.Requests);
        Assert.Equal(string.Empty, page.ModelsLine);
        Assert.False(page.CanFindModels);
    }
}
