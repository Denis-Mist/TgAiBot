using TgAiBot.Core.Documents;
using TgAiBot.Core.State;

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

public sealed record AnswerResult(string Text, AnswerKind Kind, bool FromCache = false)
{
    /// <summary>How the answer was produced (service information for administrators); null for trivial replies.</summary>
    public AnswerTrace? Trace { get; init; }
}

/// <summary>
/// Service information about one answer: mode, model, tokens, estimated cost, latency, fragments and verification.
/// Shown only to administrators who switched «Служебная информация» on.
/// </summary>
public sealed class AnswerTrace
{
    public AnswerMode Mode { get; set; }

    /// <summary>What happened: e.g. «модель, вся база», «модель, найденные фрагменты», «без модели: нет информации».</summary>
    public string Route { get; set; } = string.Empty;

    public string? Model { get; set; }

    public bool ModelCalled { get; set; }

    public int? InputTokens { get; set; }

    public int? CachedTokens { get; set; }

    public int? OutputTokens { get; set; }

    public int? ReasoningTokens { get; set; }

    public double CostRub { get; set; }

    public TimeSpan Elapsed { get; set; }

    public TimeSpan? ModelElapsed { get; set; }

    /// <summary>Fragments sent to the model (all of them in the full-context mode).</summary>
    public int FragmentsSent { get; set; }

    /// <summary>Fragments in the knowledge base.</summary>
    public int FragmentsTotal { get; set; }

    /// <summary>Fragments the local search found for the question (all parts).</summary>
    public int FragmentsFound { get; set; }

    /// <summary>Sources of the found fragments, best first.</summary>
    public IReadOnlyList<string> FoundSources { get; set; } = [];

    /// <summary>Sources the answer cites.</summary>
    public IReadOnlyList<string> CitedSources { get; set; } = [];

    /// <summary>Best coverage of the local search (0..1) and the relevant / total question parts.</summary>
    public double? Relevance { get; set; }

    /// <summary>Key concepts of the question that no relevant fragment confirms (e.g. «общежитие»).</summary>
    public IReadOnlyList<string> MissingConcepts { get; set; } = [];

    public int Parts { get; set; }

    public int RelevantParts { get; set; }

    public bool FromCache { get; set; }

    /// <summary>Why the model was not called (shown in the tokens line), e.g. «в документах не найдено».</summary>
    public string? SkipReason { get; set; }


    /// <summary>«пройдена», «отклонён: …», «не выполнялась».</summary>
    public string Verification { get; set; } = "не выполнялась";

    public string? Error { get; set; }
}

/// <summary>A fragment passed to the model under the number <see cref="Number"/>.</summary>
public sealed record ContextFragment(int Number, KnowledgeChunk Chunk);

public static class AnswerTexts
{
    /// <summary>The canonical reply when the documents contain nothing on the question.</summary>
    public const string NoInformation = "В предоставленных документах нет информации по этому вопросу";

    /// <summary>Reply to «where does this information come from?»: users must not see references to documents.</summary>
    public const string SourcesNotShown =
        "Я отвечаю на основе официальных материалов образовательной программы «Менеджмент организации». Ссылки на конкретные документы, слайды и страницы я не привожу — задайте вопрос о программе, и я отвечу по её материалам.";

    /// <summary>Start of a short clarifying question for a vague message («а сколько?»); needs no citation.</summary>
    public const string ClarifyPrefix = "Уточните, пожалуйста";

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
    /// <param name="mode">When set, answers in this mode without writing it to the stored bot mode.</param>
    Task<AnswerResult> AnswerAsync(string question, CancellationToken cancellationToken, AnswerMode? mode = null);
}
