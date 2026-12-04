using Telegram.Bot.Types.ReplyMarkups;

namespace TgAiBot.Host.Telegram;

/// <summary>Keyboards and button captions.</summary>
public static class Menus
{
    public const string AskButton = "❓ Задать вопрос";
    public const string FaqButton = "📋 Частые вопросы";
    public const string AboutButton = "🎓 О программе";
    public const string HelpButton = "ℹ️ Помощь";
    public const string FeedbackButton = "✉️ Обратная связь";
    public const string AdminButton = "⚙️ Админка";
    public const string CancelButton = "❌ Отмена";

    public const string AboutQuestion =
        "Расскажи кратко о программе «Менеджмент организации»: направление, формы и сроки обучения, чему учат, где работают выпускники";

    /// <summary>Hint shown after «Задать вопрос»: type the question as a normal message.</summary>
    public const string AskText =
        "Напишите вопрос обычным сообщением — например: «Какие вступительные экзамены?» или «Сколько стоит обучение?». Отвечу по документам программы и укажу источник.";

    public static ReplyKeyboardMarkup MainKeyboard(bool isAdmin)
    {
        var rows = new List<KeyboardButton[]>
        {
            new KeyboardButton[] { AskButton, FaqButton },
            new KeyboardButton[] { AboutButton, HelpButton },
            new KeyboardButton[] { FeedbackButton },
        };
        if (isAdmin)
        {
            rows.Add([AdminButton]);
        }

        return new ReplyKeyboardMarkup(rows)
        {
            ResizeKeyboard = true,
            IsPersistent = true,
            OneTimeKeyboard = false,
            InputFieldPlaceholder = "Напишите вопрос о программе",
        };
    }

    public const string HomeText = "🏠 <b>Главное меню</b>\n\nВыберите действие или просто напишите вопрос о программе.";

    public static InlineKeyboardMarkup Faq(IReadOnlyList<string> questions) =>
        new(questions.Select((q, i) => new[] { InlineKeyboardButton.WithCallbackData(Shorten(q, 60), $"faq:{i}") })
            .Append([InlineKeyboardButton.WithCallbackData(AdminPanel.HomeButton, AdminPanel.HomeCallback)]));

    /// <summary>Inline main menu: the target of every «🏠 Главное меню» button.</summary>
    public static InlineKeyboardMarkup Home(bool isAdmin)
    {
        var rows = new List<InlineKeyboardButton[]>
        {
            new[] { InlineKeyboardButton.WithCallbackData(AskButton, "nav:ask") },
            new[] { InlineKeyboardButton.WithCallbackData(FaqButton, "nav:faq"), InlineKeyboardButton.WithCallbackData(AboutButton, "nav:about") },
            new[] { InlineKeyboardButton.WithCallbackData(HelpButton, "nav:help"), InlineKeyboardButton.WithCallbackData(FeedbackButton, "nav:feedback") },
        };
        if (isAdmin)
        {
            rows.Add([InlineKeyboardButton.WithCallbackData("⚙️ Админка", "adm:menu")]);
        }

        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup HomeOnly() =>
        new([[InlineKeyboardButton.WithCallbackData(AdminPanel.BackButton, AdminPanel.HomeCallback), InlineKeyboardButton.WithCallbackData(AdminPanel.HomeButton, AdminPanel.HomeCallback)]]);

    /// <summary>Cancel the current feedback or reply input and return to the main menu.</summary>
    public static InlineKeyboardMarkup FeedbackCancel() =>
        new([[InlineKeyboardButton.WithCallbackData(CancelButton, "fb:cancel"), InlineKeyboardButton.WithCallbackData(AdminPanel.HomeButton, AdminPanel.HomeCallback)]]);

    internal static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
