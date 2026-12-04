using System.Net;
using System.Text;
using TradingAgent.Agent.Knowledge;
using Xunit;

namespace TradingAgent.Agent.Tests;

public sealed class EmbeddingModelProbeTests
{
    private sealed class Server(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<(Uri Url, HttpMethod Method, string? Authorization, int Headers)> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add((request.RequestUri!, request.Method, request.Headers.Authorization?.ToString(), request.Headers.Count()));
            return answer(request, cancellationToken);
        }
    }

    private static Server Replying(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));

    [Fact]
    public async Task A_good_reply_gives_the_ids_and_asks_with_no_key_and_no_header()
    {
        var server = Replying("""{"data":[{"id":"x","object":"model"},{"id":"y"},{"id":"x"},{"id":7},{"nope":1},"text",{"id":""}]}""");
        var probe = new EmbeddingModelProbe(new HttpClient(server));

        var result = await probe.FindAsync(EmbedderResolver.Llama, string.Empty, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.Found, result.Outcome);
        Assert.Equal(["x", "y"], result.Models);
        Assert.Equal(("http://127.0.0.1:9931/v1/models", HttpMethod.Get, null, 0), (server.Seen[0].Url.ToString(), server.Seen[0].Method, server.Seen[0].Authorization, server.Seen[0].Headers));
    }

    [Fact]
    public async Task A_typed_address_is_asked_not_the_default()
    {
        var server = Replying("""{"data":[]}""");
        var probe = new EmbeddingModelProbe(new HttpClient(server));

        var result = await probe.FindAsync(EmbedderResolver.Custom, " http://192.168.1.5:8080/v1/ ", TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.Found, result.Outcome);
        Assert.Empty(result.Models);
        Assert.Equal("http://192.168.1.5:8080/v1/models", server.Seen[0].Url.ToString());
    }

    [Theory]
    [InlineData("""{"models":[]}""")]
    [InlineData("""{"data":"x"}""")]
    [InlineData("[1,2]")]
    [InlineData("not json")]
    [InlineData("")]
    public async Task A_reply_that_is_not_a_model_list_is_not_the_expected_reply(string body)
    {
        var probe = new EmbeddingModelProbe(new HttpClient(Replying(body)));

        var result = await probe.FindAsync(EmbedderResolver.Ollama, string.Empty, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.NotExpected, result.Outcome);
        Assert.Empty(result.Models);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task An_error_or_a_redirect_is_no_answer(HttpStatusCode status)
    {
        var probe = new EmbeddingModelProbe(new HttpClient(Replying("{}", status)));

        var result = await probe.FindAsync(EmbedderResolver.LmStudio, string.Empty, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.NoAnswer, result.Outcome);
    }

    [Fact]
    public async Task A_refused_connection_is_no_answer()
    {
        var probe = new EmbeddingModelProbe(new HttpClient(new Server((_, _) => throw new HttpRequestException("refused"))));

        var result = await probe.FindAsync(EmbedderResolver.Llama, string.Empty, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.NoAnswer, result.Outcome);
    }

    [Fact]
    public async Task A_server_that_never_answers_is_given_up_on()
    {
        var probe = new EmbeddingModelProbe(new HttpClient(new Server(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage();
        })));

        var started = DateTime.UtcNow;
        var result = await probe.FindAsync(EmbedderResolver.Llama, string.Empty, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.NoAnswer, result.Outcome);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(EmbedderResolver.OpenAi)]
    [InlineData(EmbedderResolver.None)]
    public async Task OpenAi_and_none_are_never_asked(string provider)
    {
        var server = Replying("""{"data":[{"id":"x"}]}""");
        var probe = new EmbeddingModelProbe(new HttpClient(server));

        var result = await probe.FindAsync(provider, "http://elsewhere.example/v1", TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.NoAddress, result.Outcome);
        Assert.Empty(server.Seen);
    }

    [Theory]
    [InlineData("file:///c:/models")]
    [InlineData("ftp://host/v1")]
    [InlineData("not an address")]
    public async Task Only_http_and_https_addresses_are_asked(string address)
    {
        var server = Replying("{}");
        var probe = new EmbeddingModelProbe(new HttpClient(server));

        var result = await probe.FindAsync(EmbedderResolver.Custom, address, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.NoAddress, result.Outcome);
        Assert.Empty(server.Seen);
    }
}
