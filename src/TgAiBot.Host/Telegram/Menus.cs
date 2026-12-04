using Telegram.Bot.Types.ReplyMarkups;

namespace TgAiBot.Host.Telegram;

/// <summary>Keyboards and button captions.</summary>
public static class Menus
{
    public const string AskButton = "❓ Задать вопрос";
    public const string FaqButton = "📋 Частые вопросы";
    public const string AboutButton = "🎓 О программе";
    public const string HelpButton = "ℹ️ Помощь";
    public const string AdminButton = "⚙️ Админка";

    public const string AboutQuestion =
        "Расскажи кратко о программе «Менеджмент организации»: направление, формы и сроки обучения, чему учат, где работают выпускники";

    public static ReplyKeyboardMarkup MainKeyboard(bool isAdmin)
    {
        var rows = new List<KeyboardButton[]>
        {
            new KeyboardButton[] { AskButton, FaqButton },
            new KeyboardButton[] { AboutButton, HelpButton },
        };
        if (isAdmin)
        {
            rows.Add([AdminButton]);
        }

        return new ReplyKeyboardMarkup(rows) { ResizeKeyboard = true, IsPersistent = true, InputFieldPlaceholder = "Напишите вопрос о программе" };
    }

    public static InlineKeyboardMarkup Faq(IReadOnlyList<string> questions) =>
        new(questions.Select((q, i) => new[] { InlineKeyboardButton.WithCallbackData(Shorten(q, 60), $"faq:{i}") }));

    internal static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
