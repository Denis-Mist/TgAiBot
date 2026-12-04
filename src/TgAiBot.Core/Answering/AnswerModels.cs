using TgAiBot.Core.Documents;

namespace TgAiBot.Core.Answering;

public enum AnswerKind
{
    /// <summary>Nothing relevant was found; the model was not called.</summary>
    NoInformation,

    /// <summary>The model answered and the answer passed verification.</summary>
    Generated,

    /// <summary>Found fragments are shown verbatim (model not configured, failed, or its answer was rejected).</summary>
    Fragments,

    /// <summary>The question is empty or too long.</summary>
    InvalidQuestion,

    /// <summary>The knowledge base is not loaded yet.</summary>
    NotReady,

    /// <summary>No documents have been uploaded yet; the model is not called.</summary>
    KnowledgeBaseEmpty,
}

public sealed record AnswerResult(string Text, AnswerKind Kind, bool FromCache = false);

/// <summary>A fragment passed to the model under the number <see cref="Number"/>.</summary>
public sealed record ContextFragment(int Number, KnowledgeChunk Chunk);

public static class AnswerTexts
{
    /// <summary>The canonical reply when the documents contain nothing on the question.</summary>
    public const string NoInformation = "В предоставленных документах нет информации по этому вопросу";

    public const string SourcesHeader = "Источники:";

    public const string NotConfigured =
        "Языковая модель пока не подключена, поэтому привожу найденные фрагменты документов без обработки:";

    public const string ModelUnavailable =
        "Сервис генерации ответов сейчас недоступен, поэтому привожу найденные фрагменты документов без обработки:";

    public const string AnswerRejected =
        "Не удалось сформулировать ответ, полностью подтверждённый документами, поэтому привожу найденные фрагменты:";

    public const string ModelPaymentProblem =
        "Сервис генерации ответов временно недоступен (администратор уже уведомлён), поэтому привожу найденные фрагменты документов без обработки:";

    public const string KnowledgeBaseEmpty =
        "📭 База знаний пока не загружена — документы ещё не добавлены. Попробуйте задать вопрос позже.";

    public const string NotReady = "База знаний ещё загружается. Повторите вопрос через минуту.";

    public const string EmptyQuestion = "Напишите вопрос текстом — например: «Сколько бюджетных мест?»";

    public static string TooLong(int max) => $"Вопрос слишком длинный. Сократите его до {max} символов.";
}

/// <summary>Answers a user question strictly from the knowledge base.</summary>
public interface IAnswerService
{
    Task<AnswerResult> AnswerAsync(string question, CancellationToken cancellationToken);
}
