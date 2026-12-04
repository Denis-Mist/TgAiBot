using System.Net;
using TgAiBot.Core.Ai;

namespace TgAiBot.Tests.Infrastructure;

/// <summary>HTTP handler that returns prepared responses and records requests (with their bodies).</summary>
internal sealed class FakeHttpHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));
        var factory = responses[Math.Min(Requests.Count - 1, responses.Length - 1)];
        return factory(request);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Completion(string text) =>
        Json(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, message = new { role = "assistant", content = text } } },
            usage = new { prompt_tokens = 100, completion_tokens = 20, total_tokens = 120, prompt_tokens_details = new { cached_tokens = 40 } },
        }));

    /// <summary>A Responses API answer as Yandex AI Studio returns it (optionally with a reasoning item first).</summary>
    public static HttpResponseMessage Response(string text, bool withReasoning = false) =>
        Json(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new
        {
            id = "r1",
            @object = "response",
            status = "completed",
            output = (withReasoning
                ? new object[] { new { type = "reasoning", summary = new[] { new { type = "summary_text", text = "думаю [9]" } } } }
                : []).Append(new
                {
                    type = "message",
                    role = "assistant",
                    status = "completed",
                    content = new[] { new { type = "output_text", text, annotations = Array.Empty<object>() } },
                }).ToArray(),
            usage = new
            {
                input_tokens = 5131,
                input_tokens_details = new { cached_tokens = 4288, tool_tokens = 0 },
                output_tokens = 23,
                output_tokens_details = new { reasoning_tokens = withReasoning ? 7 : 0 },
                total_tokens = 5154,
            },
        }));
}

/// <summary>Language model stub.</summary>
internal sealed class FakeAiService(Func<IReadOnlyList<ChatMessage>, string>? answer = null, bool configured = true) : IAiService
{
    public int Calls { get; private set; }

    public IReadOnlyList<ChatMessage>? LastMessages { get; private set; }

    public AiErrorKind? Failure { get; set; }

    public bool IsConfigured => configured;

    public string ModelId => "fake-model";

    public Task<AiCompletion> CompleteAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken)
    {
        Calls++;
        LastMessages = messages;
        if (Failure is { } kind)
        {
            throw new AiServiceException(kind, "fake failure");
        }

        return Task.FromResult(new AiCompletion((answer ?? (_ => "Ответ [1]."))(messages), 1000, 50, 800));
    }
}
