using System.Globalization;
using System.Text;

namespace TgAiBot.Host.Telegram;

/// <summary>User-visible and admin-visible texts for the feedback feature, plus small formatting helpers.</summary>
public static class FeedbackFormatter
{
    public const string Prompt = """
        ✉️ <b>Обратная связь</b>

        Напишите сообщение администраторам — вопрос, которого нет в документах, замечание или предложение. Можно приложить фото или файл с подписью.

        Чтобы передумать, нажмите «Отмена». Написать сообщение нужно в течение {0} мин. — ИИ его не получит.
        """;

    public const string Cancelled = "Обращение отменено. Можете задать вопрос о программе или снова нажать «Обратная связь».";

    public const string Confirmation = "✅ Сообщение отправлено администраторам. Они ответят вам в этом чате.";

    public const string SavedNoAdmins =
        "✅ Сообщение сохранено, но администраторы ещё не назначены (ADMIN_TELEGRAM_IDS). Когда их добавят, они увидят его в разделе «Обращения».";

    public const string RateLimited =
        "Вы уже отправили слишком много сообщений администраторам за последний час. Пожалуйста, подождите и попробуйте снова.";

    public const string Empty = "Напишите текст сообщения или приложите фото/файл с подписью. Чтобы передумать, нажмите «Отмена».";

    public const string MediaOnly = "Пользователь отправил вложение без текста.";

    public const string ReplyPrompt = "✍️ Напишите ответ пользователю текстом. Чтобы передумать, нажмите «Отмена».";

    public const string ReplyCancelled = "Ответ отменён.";

    public const string ReplySent = "✅ Ответ отправлен пользователю.";

    public const string ReplyNotDelivered =
        "⚠️ Не удалось доставить ответ: пользователь, возможно, заблокировал бота. Обращение осталось без ответа — его можно отправить снова из «Обращения».";

    public const string ReplyEmpty = "Напишите ответ текстом. Чтобы передумать, нажмите «Отмена».";

    public const string ReplyMissing = "Это обращение уже нельзя ответить: оно не найдено.";

    public const string AdminHeader = "📬 <b>Ответ от администратора:</b>";

    public static string TooLong(int max) =>
        $"Сообщение слишком длинное. Сократите его до {max.ToString(CultureInfo.InvariantCulture)} символов и отправьте снова.";

    public static string PromptHtml(int timeoutMinutes) =>
        string.Format(CultureInfo.InvariantCulture, Prompt, timeoutMinutes);

    public static string DisplayName(string? firstName, string? lastName)
    {
        var name = string.Join(" ", new[] { firstName, lastName }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return name.Length == 0 ? "без имени" : name;
    }

    public static string ShortName(FeedbackMessage message)
    {
        var name = string.IsNullOrWhiteSpace(message.DisplayName) ? "без имени" : message.DisplayName;
        return string.IsNullOrWhiteSpace(message.Username) ? name : name + " (@" + message.Username + ")";
    }

    public static string Preview(string text, int max)
    {
        var oneLine = text.Replace('\n', ' ').Trim();
        return oneLine.Length <= max ? oneLine : oneLine[..(max - 1)] + "…";
    }

    public static string AdminNotice(FeedbackMessage message)
    {
        var when = message.Created.ToOffset(TimeSpan.FromHours(3)).ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);
        var nick = string.IsNullOrWhiteSpace(message.Username) ? "нет username" : "@" + message.Username;
        var body = new StringBuilder()
            .Append("✉️ <b>Обращение #").Append(message.Id).AppendLine("</b>")
            .Append("От: ").Append(AdminPanel.H(message.DisplayName)).Append(" (").Append(AdminPanel.H(nick)).AppendLine(")")
            .Append("ID: <code>").Append(message.UserId).AppendLine("</code>")
            .Append("Время: ").Append(when).AppendLine(" (МСК)")
            .AppendLine()
            .Append(AdminPanel.H(message.Text));
        if (message.HasMedia)
        {
            body.AppendLine().AppendLine().Append("📎 К сообщению приложено фото или файл.");
        }

        return body.ToString();
    }

    public static string UserReply(string text) => AdminHeader + "\n\n" + AdminPanel.H(text);
}
