using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TgAiBot.Core;
using TgAiBot.Core.Ai;
using TgAiBot.Core.Configuration;
using TgAiBot.Tests.Infrastructure;

namespace TgAiBot.Tests.Ai;

public class YandexAiServiceTests
{
    private static readonly ChatMessage[] Messages = [ChatMessage.System("rules"), ChatMessage.User("вопрос")];

    private static YandexAiOptions Configured() => new()
    {
        BaseUrl = "https://llm.example.test/v1/",
        ApiKey = "test-key",
        FolderId = "b1gfolder",
    };

    private static YandexAiService Create(FakeHttpHandler handler, YandexAiOptions options) =>
        new(new HttpClient(handler), Options.Create(options), NullLogger<YandexAiService>.Instance);

    [Fact]
    public async Task Sends_openai_compatible_request_with_yandex_headers()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Completion("  Ответ [1]  "));
        var result = await Create(handler, Configured()).CompleteAsync(Messages, TestContext.Current.CancellationToken);

        Assert.Equal("Ответ [1]", result.Text);
        Assert.Equal(100, result.PromptTokens);
        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://llm.example.test/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Equal("Api-Key", request.Headers.Authorization!.Scheme);
        Assert.Equal("test-key", request.Headers.Authorization.Parameter);
        Assert.Equal("b1gfolder", Assert.Single(request.Headers.GetValues("OpenAI-Project")));
        Assert.Equal("false", Assert.Single(request.Headers.GetValues("x-data-logging-enabled")));
        Assert.Contains("\"model\":\"gpt://b1gfolder/aliceai-llm\"", body, StringComparison.Ordinal);
        Assert.Contains("\"max_tokens\":800", body, StringComparison.Ordinal);
        Assert.Contains("\"role\":\"system\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Explicit_model_uri_is_used()
    {
        var options = Configured();
        options.ModelUri = "gpt://other/aliceai-llm/latest";
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Completion("ok"));
        await Create(handler, options).CompleteAsync(Messages, TestContext.Current.CancellationToken);
        Assert.Contains("gpt://other/aliceai-llm/latest", handler.Requests[0].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Not_configured_service_throws_without_calling_the_api()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Completion("ok"));
        var service = Create(handler, new YandexAiOptions());

        Assert.False(service.IsConfigured);
        var ex = await Assert.ThrowsAsync<AiServiceException>(() => service.CompleteAsync(Messages, TestContext.Current.CancellationToken));
        Assert.Equal(AiErrorKind.NotConfigured, ex.Kind);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, AiErrorKind.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, AiErrorKind.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests, AiErrorKind.RateLimited)]
    [InlineData(HttpStatusCode.BadRequest, AiErrorKind.BadRequest)]
    [InlineData(HttpStatusCode.ServiceUnavailable, AiErrorKind.ServerError)]
    public async Task Http_errors_are_classified(HttpStatusCode status, AiErrorKind expected)
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Json(status, """{"error":{"message":"x"}}"""));
        var ex = await Assert.ThrowsAsync<AiServiceException>(() =>
            Create(handler, Configured()).CompleteAsync(Messages, TestContext.Current.CancellationToken));
        Assert.Equal(expected, ex.Kind);
        Assert.DoesNotContain("test-key", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"choices":[]}""")]
    [InlineData("""{"choices":[{"message":{"content":"  "}}]}""")]
    [InlineData("not json")]
    public async Task Empty_or_invalid_responses_are_rejected(string json)
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Json(HttpStatusCode.OK, json));
        var ex = await Assert.ThrowsAsync<AiServiceException>(() =>
            Create(handler, Configured()).CompleteAsync(Messages, TestContext.Current.CancellationToken));
        Assert.Equal(AiErrorKind.BadResponse, ex.Kind);
    }

    [Fact]
    public async Task Network_failure_is_reported()
    {
        var handler = new FakeHttpHandler(_ => throw new HttpRequestException("down"));
        var ex = await Assert.ThrowsAsync<AiServiceException>(() =>
            Create(handler, Configured()).CompleteAsync(Messages, TestContext.Current.CancellationToken));
        Assert.Equal(AiErrorKind.Network, ex.Kind);
    }

    [Fact]
    public async Task Registered_client_retries_server_errors_but_not_client_errors()
    {
        var retried = new FakeHttpHandler(
            _ => FakeHttpHandler.Json(HttpStatusCode.ServiceUnavailable, "{}"),
            _ => FakeHttpHandler.Completion("после повтора [1]"));
        var service = BuildRegistered(retried);
        var result = await service.CompleteAsync(Messages, TestContext.Current.CancellationToken);
        Assert.Equal("после повтора [1]", result.Text);
        Assert.Equal(2, retried.Requests.Count);

        var notRetried = new FakeHttpHandler(_ => FakeHttpHandler.Json(HttpStatusCode.BadRequest, "{}"));
        await Assert.ThrowsAsync<AiServiceException>(() =>
            BuildRegistered(notRetried).CompleteAsync(Messages, TestContext.Current.CancellationToken));
        Assert.Single(notRetried.Requests);
    }

    private static IAiService BuildRegistered(FakeHttpHandler handler)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["YandexAi:ApiKey"] = "test-key",
            ["YandexAi:FolderId"] = "b1gfolder",
            ["YandexAi:BaseUrl"] = "https://llm.example.test/v1",
            ["YandexAi:MaxRetries"] = "1",
        }).Build();
        var services = new ServiceCollection().AddLogging().AddTgAiBotCore(configuration);
        services.AddHttpClient(ServiceCollectionExtensions.AiHttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider().GetRequiredService<IAiService>();
    }
}
