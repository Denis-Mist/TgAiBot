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
    public async Task Sends_responses_api_request_with_yandex_headers_by_default()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Response("  Ответ [1]  "));
        var result = await Create(handler, Configured()).CompleteAsync(Messages, TestContext.Current.CancellationToken);

        Assert.Equal("Ответ [1]", result.Text);
        Assert.Equal(5131, result.PromptTokens);
        Assert.Equal(4288, result.CachedTokens);
        Assert.Equal(23, result.CompletionTokens);
        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://llm.example.test/v1/responses", request.RequestUri!.ToString());
        Assert.Equal("Api-Key", request.Headers.Authorization!.Scheme);
        Assert.Equal("test-key", request.Headers.Authorization.Parameter);
        Assert.Equal("b1gfolder", Assert.Single(request.Headers.GetValues("OpenAI-Project")));
        Assert.Equal("false", Assert.Single(request.Headers.GetValues("x-data-logging-enabled")));
        Assert.Contains("\"model\":\"gpt://b1gfolder/aliceai-llm/latest\"", body, StringComparison.Ordinal);
        Assert.Contains("\"instructions\":\"rules\"", body, StringComparison.Ordinal);
        Assert.Contains("\"input\":[{\"role\":\"user\"", body, StringComparison.Ordinal);
        Assert.Contains("\"max_output_tokens\":800", body, StringComparison.Ordinal);
        Assert.Contains("\"store\":false", body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"role\":\"system\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain("reasoning", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Default_endpoint_is_ai_api_with_alice_ai_llm()
    {
        var options = new YandexAiOptions { ApiKey = "k", FolderId = "f" };
        Assert.Equal("https://ai.api.cloud.yandex.net/v1", options.BaseUrl);
        Assert.Equal(YandexApiKind.Responses, options.Api);
        Assert.Equal("gpt://f/aliceai-llm/latest", options.ResolveModelUri());
        options.ModelName = "glm-5.4";
        Assert.Equal("gpt://f/glm-5.4/latest", options.ResolveModelUri());
        options.ModelVersion = "";
        Assert.Equal("gpt://f/glm-5.4", options.ResolveModelUri());
        options.ModelName = "aliceai-llm/rc";
        options.ModelVersion = "latest";
        Assert.Equal("gpt://f/aliceai-llm/rc", options.ResolveModelUri());
    }

    [Fact]
    public async Task Reasoning_items_are_skipped_and_reasoning_effort_is_sent()
    {
        var options = Configured();
        options.ModelName = "glm-5.4";
        options.ReasoningEffort = "low";
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Response("Москва [1]", withReasoning: true));
        var result = await Create(handler, options).CompleteAsync(Messages, TestContext.Current.CancellationToken);

        Assert.Equal("Москва [1]", result.Text);
        Assert.Equal(7, result.ReasoningTokens);
        Assert.Contains("\"reasoning\":{\"effort\":\"low\"}", handler.Requests[0].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Incomplete_reasoning_without_answer_is_a_bad_response()
    {
        const string json = """
            {"status":"incomplete","incomplete_details":{"reason":"max_output_tokens"},
             "output":[{"type":"reasoning","summary":[{"type":"summary_text","text":"..."}]}],
             "usage":{"input_tokens":26,"output_tokens":50,"output_tokens_details":{"reasoning_tokens":50}}}
            """;
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Json(HttpStatusCode.OK, json));
        var ex = await Assert.ThrowsAsync<AiServiceException>(() =>
            Create(handler, Configured()).CompleteAsync(Messages, TestContext.Current.CancellationToken));
        Assert.Equal(AiErrorKind.BadResponse, ex.Kind);
        Assert.Contains("max_output_tokens", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chat_completions_remain_available_as_fallback()
    {
        var options = Configured();
        options.Api = YandexApiKind.ChatCompletions;
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Completion("  Ответ [1]  "));
        var result = await Create(handler, options).CompleteAsync(Messages, TestContext.Current.CancellationToken);

        Assert.Equal("Ответ [1]", result.Text);
        Assert.Equal(100, result.PromptTokens);
        Assert.Equal(40, result.CachedTokens);
        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal("https://llm.example.test/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Contains("\"max_tokens\":800", body, StringComparison.Ordinal);
        Assert.Contains("\"role\":\"system\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Cost_estimate_prices_cached_input_separately()
    {
        var options = new YandexAiOptions { InputPricePer1KTokensRub = 0.5, CachedInputPricePer1KTokensRub = 0.1, OutputPricePer1KTokensRub = 1.2 };
        Assert.Equal((1000 * 0.5 + 4000 * 0.1 + 100 * 1.2) / 1000, options.EstimateCostRub(5000, 100, 4000), 6);
        Assert.Equal((5000 * 0.5 + 100 * 1.2) / 1000, options.EstimateCostRub(5000, 100), 6);
    }

    [Fact]
    public async Task Explicit_model_uri_is_used()
    {
        var options = Configured();
        options.ModelUri = "gpt://other/aliceai-llm/latest";
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Response("ok"));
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
    [InlineData("""{"output":[]}""")]
    [InlineData("""{"output":[{"type":"message","content":[{"type":"output_text","text":"  "}]}]}""")]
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
            _ => FakeHttpHandler.Response("после повтора [1]"));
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
