namespace TgAiBot.Core.Ai;

/// <summary>One chat message for the language model ("system", "user" or "assistant").</summary>
public sealed record ChatMessage(string Role, string Content)
{
    public static ChatMessage System(string content) => new("system", content);

    public static ChatMessage User(string content) => new("user", content);

    public static ChatMessage Assistant(string content) => new("assistant", content);
}

/// <summary>Model answer with token usage (when the API reports it). Cached tokens are part of the prompt tokens.</summary>
public sealed record AiCompletion(string Text, int? PromptTokens, int? CompletionTokens, int? CachedTokens = null, int? ReasoningTokens = null);

public enum AiErrorKind
{
    NotConfigured,
    Unauthorized,
    PaymentRequired,
    RateLimited,
    Timeout,
    ServerError,
    BadRequest,
    BadResponse,
    Network,
}

/// <summary>A language model call failed; <see cref="Kind"/> tells the caller what to say to the user.</summary>
public sealed class AiServiceException : Exception
{
    public AiServiceException()
    {
    }

    public AiServiceException(string message)
        : base(message)
    {
    }

    public AiServiceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public AiServiceException(AiErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    public AiErrorKind Kind { get; } = AiErrorKind.BadResponse;
}

/// <summary>Language model client.</summary>
public interface IAiService
{
    /// <summary>False when the API key or folder id is not set; the bot then answers with document fragments.</summary>
    bool IsConfigured { get; }

    /// <summary>Model identifier used in cache keys and logs.</summary>
    string ModelId { get; }

    Task<AiCompletion> CompleteAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken);
}
