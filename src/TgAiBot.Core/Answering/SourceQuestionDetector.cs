using System.Text.RegularExpressions;

namespace TgAiBot.Core.Answering;

/// <summary>
/// Recognises questions about where the information comes from («откуда ты берёшь информацию», «на каком слайде…»).
/// Users must not see references to documents, so such questions get a fixed reply without a model call.
/// </summary>
public static partial class SourceQuestionDetector
{
    public static bool IsSourceQuestion(string question)
    {
        ArgumentNullException.ThrowIfNull(question);
        return SourceRegex().IsMatch(question.Replace('ё', 'е').Replace('Ё', 'Е'));
    }

    [GeneratedRegex(
        @"(откуда\s+(\S+\s+){0,2}(берешь|берете|взял|взяла|взяли|брал|брала)"
        + @"|откуда\s+(у\s+(тебя|вас|бота)|ты|вы|бот)\s+(\S+\s+)?(информаци|данные|сведени)"
        + @"|на\s+как(ом|ой)\s+(слайд|страниц|стр\b)"
        + @"|(назови|укажи|покажи|дай|приведи)\s+(мне\s+)?(\S+\s+)?(источник|документ|слайд|страниц|файл)"
        + @"|из\s+как(ого|их)\s+(документ|файл)"
        + @"|какой\s+(у\s+тебя\s+)?источник"
        + @"|источник\w*\s+(информации|данных|сведений))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceRegex();
}
