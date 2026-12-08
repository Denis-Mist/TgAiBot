using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Telegram.Bot.Types.ReplyMarkups;
using TgAiBot.Core.Ai;
using TgAiBot.Core.Answering;
using TgAiBot.Core.Billing;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.KnowledgeBase;
using TgAiBot.Core.State;
using TgAiBot.Host.Configuration;
using TgAiBot.Host.Infrastructure;

namespace TgAiBot.Host.Telegram;

/// <summary>A reply of the admin panel: text plus an optional inline keyboard.</summary>
public sealed record PanelReply(string Text, InlineKeyboardMarkup? Markup = null);

/// <summary>
/// Admin panel inside Telegram (inline keyboard): status, answer mode, documents (list / delete with confirmation /
/// upload by sending a file), reindex, statistics. Only users listed in ADMIN_TELEGRAM_IDS have access.
/// </summary>
public sealed partial class AdminPanel(
    IOptions<TelegramOptions> telegramOptions,
    IOptions<BillingOptions> billingOptions,
    IOptions<YandexAiOptions> aiOptions,
    IOptions<FeedbackOptions> feedbackOptions,
    IOptions<SearchOptions> searchOptions,
    IKnowledgeBaseProvider knowledgeBase,
    DocumentLibrary library,
    IBotState state,
    IFeedbackStore feedback,
    IAiService ai,
    IBillingClient billing,
    ILogger<AdminPanel> logger)
{
    public const string AccessDenied = "Эта функция доступна только администраторам.";

    public bool IsAdmin(long userId) => telegramOptions.Value.AdminIdSet.Contains(userId);

    /// <summary>Telegram user ids that receive feedback and may reply.</summary>
    public IReadOnlySet<long> AdminIds => telegramOptions.Value.AdminIdSet;

    public static string ModeTitle(AnswerMode mode) => mode == AnswerMode.Full
        ? "🧠 ИИ сразу — вся база документов передаётся модели"
        : "💰 Экономия ИИ — сначала поиск, модели только найденные фрагменты";

    public const string ServiceInfoButton = "🛠 Служебная информация";

    /// <summary>bot.db settings key of the per-admin «service information» switch ("1" — on).</summary>
    internal static string ServiceInfoKey(long userId) => "service_info:" + userId.ToString(CultureInfo.InvariantCulture);

    public static InlineKeyboardMarkup MainMenu(bool serviceInfo = false, int unanswered = 0) => new(
    [
        [InlineKeyboardButton.WithCallbackData(Menus.AskButton, "adm:ask")],
        [InlineKeyboardButton.WithCallbackData("📊 Статус", "adm:status"), InlineKeyboardButton.WithCallbackData("📈 Статистика", "adm:stats")],
        [InlineKeyboardButton.WithCallbackData("🔀 Режим ответов", "adm:mode")],
        [InlineKeyboardButton.WithCallbackData(ServiceInfoButton + (serviceInfo ? ": вкл ✅" : ": выкл"), "adm:svc")],
        [InlineKeyboardButton.WithCallbackData(unanswered > 0 ? $"📬 Обращения ({unanswered})" : "📬 Обращения", "adm:inbox")],
        [InlineKeyboardButton.WithCallbackData("📚 Документы", "adm:docs"), InlineKeyboardButton.WithCallbackData("📤 Загрузить", "adm:upload")],
        [InlineKeyboardButton.WithCallbackData("🔄 Переиндексировать", "adm:reindex")],
        [InlineKeyboardButton.WithCallbackData(HomeButton, HomeCallback)],
    ]);

    public const string BackButton = "⬅️ Назад";
    public const string HomeButton = "🏠 Главное меню";
    public const string HomeCallback = "nav:home";

    /// <summary>
    /// Escapes a dynamic value for Telegram HTML. Only &lt;, &gt;, &amp; and &quot; are encoded:
    /// <see cref="WebUtility.HtmlEncode"/> also turns «·» into &amp;#183; and emoji into numeric
    /// entities, which is unnecessary and made the tokens line harder to match and to read.
    /// </summary>
    internal static string H(string? text) =>
        (text ?? string.Empty)
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    /// <summary>«⬅️ Назад» (to <paramref name="target"/>) and «🏠 Главное меню» — present on every inline screen.</summary>
    private static InlineKeyboardMarkup Back(string target = "adm:menu") => new(
    [
        [InlineKeyboardButton.WithCallbackData(BackButton, target), InlineKeyboardButton.WithCallbackData(HomeButton, HomeCallback)],
    ]);

    public async Task<PanelReply> MenuAsync(long userId, CancellationToken cancellationToken, string notice = "")
    {
        var unanswered = await feedback.CountUnansweredAsync(cancellationToken).ConfigureAwait(false);
        return new(
            "⚙️ <b>Админ-панель</b>\n\n" + notice + "Выберите действие:",
            MainMenu(await IsServiceInfoEnabledAsync(userId, cancellationToken).ConfigureAwait(false), unanswered));
    }

    /// <summary>
    /// True when this user is an administrator and switched «Служебная информация» on (stored per admin in bot.db).
    /// Regular users never get service information, whatever is stored.
    /// </summary>
    public async Task<bool> IsServiceInfoEnabledAsync(long userId, CancellationToken cancellationToken) =>
        IsAdmin(userId) && await state.GetAsync(ServiceInfoKey(userId), cancellationToken).ConfigureAwait(false) == "1";

    public async Task<PanelReply> HandleAsync(string data, long userId, CancellationToken cancellationToken)
    {
        var parts = data.Split(':');
        var action = parts.Length > 1 ? parts[1] : "menu";
        switch (action)
        {
            case "menu":
                return await MenuAsync(userId, cancellationToken).ConfigureAwait(false);
            case "ask":
                return new PanelReply(Menus.AskText, Back());
            case "svc":
                var enable = !await IsServiceInfoEnabledAsync(userId, cancellationToken).ConfigureAwait(false);
                await state.SetAsync(ServiceInfoKey(userId), enable ? "1" : null, cancellationToken).ConfigureAwait(false);
                return await MenuAsync(userId, cancellationToken, enable
                    ? "🛠 Служебная информация <b>включена</b> — только для вас: под каждым ответом будет блок с режимом, моделью, токенами, стоимостью, временем, фрагментами и проверкой. Обычные пользователи её не видят.\n\n"
                    : "🛠 Служебная информация <b>выключена</b>.\n\n").ConfigureAwait(false);
            case "status":
                return new PanelReply(await StatusAsync(cancellationToken).ConfigureAwait(false), Back());
            case "stats":
                return new PanelReply(await StatisticsAsync(cancellationToken).ConfigureAwait(false), Back());
            case "mode" when parts.Length > 2 && Enum.TryParse<AnswerMode>(parts[2], out var newMode):
                await state.SetModeAsync(newMode, cancellationToken).ConfigureAwait(false);
                LogModeChanged(logger, newMode);
                return await ModeScreenAsync($"✅ Режим ответов изменён\n\n", cancellationToken).ConfigureAwait(false);
            case "mode":
                return await ModeScreenAsync(string.Empty, cancellationToken).ConfigureAwait(false);
            case "docs":
                return Documents(parts.Length > 2 && int.TryParse(parts[2], CultureInfo.InvariantCulture, out var page) ? page : 0, null);
            case "del" when parts.Length > 2:
                return ConfirmDelete(parts[2]);
            case "delok" when parts.Length > 2:
                return await DeleteAsync(parts[2], cancellationToken).ConfigureAwait(false);
            case "inbox":
                return await InboxAsync(cancellationToken).ConfigureAwait(false);
            case "upload":
                return UploadHelp();
            case "reindex":
                var build = await library.ReindexAsync(cancellationToken).ConfigureAwait(false);
                return new PanelReply($"🔄 <b>Переиндексация завершена</b>\n\nДокументов: {build.DocumentCount}, фрагментов: {build.ChunkCount}.", Back());
            default:
                return await MenuAsync(userId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<PanelReply> ModeScreenAsync(string notice, CancellationToken cancellationToken)
    {
        var mode = await state.GetModeAsync(cancellationToken).ConfigureAwait(false);
        var economy = searchOptions.Value.EconomyFallbackToFull
            ? "💰 Экономия ИИ — дешевле, когда поиск находит фрагменты (≈0,25–0,9 ₽): модели уходят только они. Если поиск ничего не нашёл, вопрос обрабатывается как в режиме «ИИ сразу» (вся база документов)."
            : "💰 Экономия ИИ — дешевле (≈0,25–0,9 ₽): модели уходят только найденные фрагменты. Если поиск ничего не нашёл, модель не вызывается и бот отвечает, что в документах нет информации.";
        return new PanelReply(
                    $"🔀 <b>Режим ответов</b>\n\n{notice}Текущий режим:\n{H(ModeTitle(mode))}\n\n" +
                    "🧠 ИИ сразу — надёжнее: модель видит все документы целиком (≈2,6 ₽ за вопрос у Alice AI LLM при текущей базе ≈5 100 входных токенов).\n" +
                    economy + "\n\n" +
                    "Точный расход по каждому ответу покажет 🛠 Служебная информация в админ-панели.",
                    new InlineKeyboardMarkup(
                    [
                        [InlineKeyboardButton.WithCallbackData((mode == AnswerMode.Full ? "✅ " : string.Empty) + "🧠 ИИ сразу", "adm:mode:Full")],
                        [InlineKeyboardButton.WithCallbackData((mode == AnswerMode.Economy ? "✅ " : string.Empty) + "💰 Экономия ИИ", "adm:mode:Economy")],
                        [InlineKeyboardButton.WithCallbackData(BackButton, "adm:menu"), InlineKeyboardButton.WithCallbackData(HomeButton, HomeCallback)],
                    ]));
    }

    private async Task<PanelReply> InboxAsync(CancellationToken cancellationToken)
    {
        var unanswered = await feedback.CountUnansweredAsync(cancellationToken).ConfigureAwait(false);
        var recent = await feedback.ListRecentAsync(feedbackOptions.Value.RecentListLimit, cancellationToken).ConfigureAwait(false);
        var builder = new StringBuilder("📬 <b>Обращения</b>\n\nНеотвеченных: ").Append(unanswered).AppendLine();
        if (recent.Count == 0)
        {
            builder.AppendLine("\nПока нет ни одного обращения.");
            return new PanelReply(builder.ToString(), Back());
        }

        var rows = new List<InlineKeyboardButton[]>();
        foreach (var item in recent)
        {
            var when = item.Created.ToOffset(TimeSpan.FromHours(3)).ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);
            var who = H(FeedbackFormatter.ShortName(item));
            var preview = H(FeedbackFormatter.Preview(item.Text, 80));
            var status = item.Answered is null ? "не отвечено" : "отвечено";
            builder.AppendLine().Append('#').Append(item.Id).Append(" · ").Append(when)
                .Append(" · ").Append(who).Append(" · ").Append(status).AppendLine()
                .Append('«').Append(preview).Append('»').AppendLine();
            if (item.Answered is null)
            {
                rows.Add([InlineKeyboardButton.WithCallbackData($"✉️ Ответить #{item.Id}", $"fb:reply:{item.Id}")]);
            }
        }

        rows.Add([InlineKeyboardButton.WithCallbackData(BackButton, "adm:menu"), InlineKeyboardButton.WithCallbackData(HomeButton, HomeCallback)]);
        return new PanelReply(builder.ToString(), new InlineKeyboardMarkup(rows));
    }

    private static PanelReply UploadHelp() => new(
        "📤 <b>Загрузка документов</b>\n\n" +
        $"Просто отправьте мне файлы как документы (до {MaxUploadMb} МБ каждый). Основной формат — Markdown (.md), также принимаются .txt, .docx, .pptx и .pdf.\n\n" +
        "Можно отправить сразу несколько файлов подряд — каждый я проверю, добавлю в базу знаний и подтвержу одним сообщением.\n" +
        "Файл с тем же именем заменит существующий. Формат Markdown описан в README (раздел «База знаний в Markdown»).", Back());

    private const int MaxUploadMb = 20;

    public async Task<string> StatusAsync(CancellationToken cancellationToken)
    {
        var builder = new StringBuilder("📊 <b>Статус</b>\n\n");
        var documents = library.List();
        builder.Append("Документы: ").Append(documents.Count).AppendLine();
        if (knowledgeBase.IsReady)
        {
            builder.Append("Фрагментов в базе: ").Append(knowledgeBase.Current.Chunks.Count)
                .Append(" (версия ").Append(H(knowledgeBase.Current.Version)).AppendLine(")");
            if (knowledgeBase.Current.Chunks.Count == 0)
            {
                builder.AppendLine(EmptyKnowledgeBaseHint);
            }
        }
        else
        {
            builder.AppendLine("База знаний ещё загружается");
        }

        var mode = await state.GetModeAsync(cancellationToken).ConfigureAwait(false);
        builder.Append("Режим: ").AppendLine(H(ModeTitle(mode)));
        builder.Append("Модель: ").AppendLine(ai.IsConfigured
            ? $"подключена ({H(AnswerTraceFormatter.ShortModel(ai.ModelId))}, {aiOptions.Value.Api} API)"
            : "не подключена — задайте YANDEX_API_KEY и YANDEX_FOLDER_ID; пока бот отвечает фрагментами документов");

        builder.AppendLine();
        if (billing.IsConfigured)
        {
            var balance = await state.GetAsync(BalanceMonitorService.LastBalanceKey, cancellationToken).ConfigureAwait(false);
            var checkedAt = await state.GetAsync(BalanceMonitorService.LastCheckedKey, cancellationToken).ConfigureAwait(false);
            var error = await state.GetAsync(BalanceMonitorService.LastErrorKey, cancellationToken).ConfigureAwait(false);
            builder.Append("Баланс Yandex Cloud: ").AppendLine(H(balance) is { Length: > 0 } b ? b : "ещё не проверялся");
            if (checkedAt is not null && DateTimeOffset.TryParse(checkedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            {
                builder.Append("Проверен: ").Append(at.ToOffset(TimeSpan.FromHours(3)).ToString("dd.MM HH:mm", CultureInfo.InvariantCulture)).AppendLine(" (МСК)");
            }

            if (error is not null)
            {
                builder.Append("Ошибка последней проверки: ").AppendLine(H(error));
            }

            builder.Append("Порог уведомления: ").Append(billingOptions.Value.LowBalanceThresholdRub.ToString("N0", CultureInfo.GetCultureInfo("ru-RU"))).AppendLine(" ₽");
        }
        else
        {
            builder.AppendLine("Баланс Yandex Cloud: проверка не настроена (нужны YANDEX_BILLING_ACCOUNT_ID и ключ сервисного аккаунта, см. README)");
        }

        var statistics = await state.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);
        builder.Append("Расход за месяц (оценка по токенам): ").Append(statistics.MonthCostRub.ToString("F2", CultureInfo.InvariantCulture)).Append(" ₽");
        if (billingOptions.Value.MonthlyBudgetRub > 0)
        {
            builder.Append(" из бюджета ").Append(billingOptions.Value.MonthlyBudgetRub.ToString("F0", CultureInfo.InvariantCulture)).Append(" ₽");
        }

        return builder.ToString();
    }

    private async Task<string> StatisticsAsync(CancellationToken cancellationToken)
    {
        var s = await state.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);
        var prices = aiOptions.Value;
        return "📈 <b>Статистика</b> (с момента установки)\n\n" +
               $"Вопросов: {s.Questions}\n" +
               $"Обращений к ИИ: {s.AiCalls} (ошибок: {s.AiErrors})\n" +
               $"Токенов: вход {s.PromptTokens:N0}, выход {s.CompletionTokens:N0}\n" +
               $"Оценка расходов: всего {s.CostRub:F2} ₽, в этом месяце {s.MonthCostRub:F2} ₽\n" +
               $"(по ценам из настроек: {prices.InputPricePer1KTokensRub} ₽ / 1000 входных ({prices.CachedInputPricePer1KTokensRub} ₽ из кэша) и {prices.OutputPricePer1KTokensRub} ₽ / 1000 выходных токенов; точная сумма — в биллинге Yandex Cloud)";
    }

    /// <summary>Documents per page of the admin document list.</summary>
    internal const int DocumentsPageSize = 10;

    internal const string EmptyKnowledgeBaseHint =
        "💡 База знаний пуста. Загрузите документы: отправьте мне файлы (.md — основной формат; также .txt, .docx, .pptx, .pdf) " +
        "прямо в этот чат или через ⚙️ Админка → 📤 Загрузить. Можно несколько файлов подряд.";

    private PanelReply Documents(int page, string? notice)
    {
        var documents = library.List();
        if (documents.Count == 0)
        {
            return new PanelReply(notice + "📚 <b>Документов пока нет</b>\n\n" + H(EmptyKnowledgeBaseHint), Back());
        }

        var pages = (documents.Count + DocumentsPageSize - 1) / DocumentsPageSize;
        page = Math.Clamp(page, 0, pages - 1);
        var builder = new StringBuilder(notice).Append($"📚 <b>Документы базы знаний</b> ({documents.Count})");
        if (pages > 1)
        {
            builder.Append(", страница ").Append(page + 1).Append(" из ").Append(pages);
        }

        builder.AppendLine(":").AppendLine();
        var buttons = new List<InlineKeyboardButton[]>();
        for (var i = page * DocumentsPageSize; i < Math.Min(documents.Count, (page + 1) * DocumentsPageSize); i++)
        {
            var d = documents[i];
            builder.Append(i + 1).Append(". ").Append(H(d.FileName)).Append(" — ")
                .Append(Math.Max(1, d.SizeBytes / 1024.0).ToString("F0", CultureInfo.InvariantCulture)).Append(" КБ");
            if (d.IsReplaced)
            {
                builder.Append(" (не индексируется: заменён Markdown-файлом)");
            }

            builder.AppendLine();
            buttons.Add([InlineKeyboardButton.WithCallbackData("🗑 " + Menus.Shorten(d.FileName, 40), "adm:del:" + FileToken(d.FileName))]);
        }

        if (pages > 1)
        {
            var navigation = new List<InlineKeyboardButton>();
            if (page > 0)
            {
                navigation.Add(InlineKeyboardButton.WithCallbackData("◀️ Пред.", $"adm:docs:{page - 1}"));
            }

            if (page < pages - 1)
            {
                navigation.Add(InlineKeyboardButton.WithCallbackData("След. ▶️", $"adm:docs:{page + 1}"));
            }

            buttons.Add([.. navigation]);
        }

        builder.AppendLine().Append("📤 Чтобы добавить документы, отправьте файлы (.md — основной формат; также .txt, .docx, .pptx, .pdf).");
        buttons.Add([InlineKeyboardButton.WithCallbackData(BackButton, "adm:menu"), InlineKeyboardButton.WithCallbackData(HomeButton, HomeCallback)]);
        return new PanelReply(builder.ToString(), new InlineKeyboardMarkup(buttons));
    }

    private PanelReply ConfirmDelete(string token)
    {
        var document = library.List().FirstOrDefault(d => FileToken(d.FileName) == token);
        if (document is null)
        {
            return new PanelReply("⚠️ Документ не найден — список мог измениться.", Back("adm:docs"));
        }

        return new PanelReply($"🗑 <b>Удалить документ?</b>\n\n«{H(document.FileName)}» будет удалён из базы знаний — бот перестанет отвечать по нему.",
            new InlineKeyboardMarkup(
            [
                [InlineKeyboardButton.WithCallbackData("✅ Да, удалить", "adm:delok:" + token)],
                [InlineKeyboardButton.WithCallbackData(BackButton, "adm:docs"), InlineKeyboardButton.WithCallbackData(HomeButton, HomeCallback)],
            ]));
    }

    private async Task<PanelReply> DeleteAsync(string token, CancellationToken cancellationToken)
    {
        var document = library.List().FirstOrDefault(d => FileToken(d.FileName) == token);
        if (document is null)
        {
            return Documents(0, "⚠️ Документ уже удалён или не найден.\n\n");
        }

        try
        {
            var build = await library.DeleteAsync(document.FileName, cancellationToken).ConfigureAwait(false);
            return Documents(0, $"🗑 «{H(document.FileName)}» удалён. Документов: {build.DocumentCount}, фрагментов: {build.ChunkCount}.\n\n");
        }
        catch (DocumentRejectedException ex)
        {
            return new PanelReply("⛔ " + H(ex.Message), Back("adm:docs"));
        }
    }

    /// <summary>Upload from an administrator: checks, downloads, validates, stores and reindexes.</summary>
    public async Task<string> UploadAsync(string? fileName, long? size, Func<Stream, Task> download, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(download);
        if (library.Precheck(fileName, size) is { } error)
        {
            return "⛔ " + H(error);
        }

        using var buffer = new MemoryStream();
        await download(buffer).ConfigureAwait(false);
        buffer.Position = 0;
        try
        {
            var result = await library.AddAsync(fileName!, buffer, cancellationToken).ConfigureAwait(false);
            var warnings = result.Warnings.Count > 0 ? $"\nПредупреждения: {H(string.Join("; ", result.Warnings.Take(3)))}" : string.Empty;
            var replacedNote = result.Build.Replaced.Count > 0
                ? $"\nНе индексируются (заменены Markdown-файлами): {H(string.Join(", ", result.Build.Replaced))}."
                : string.Empty;
            return $"✅ «{H(result.FileName)}» {(result.Replaced ? "заменён" : "добавлен")} · блоков: {result.TextBlocks}\n" +
                   $"📚 В базе: документов {result.Build.DocumentCount}, фрагментов {result.Build.ChunkCount}.{replacedNote}{warnings}";
        }
        catch (DocumentRejectedException ex)
        {
            return "⛔ " + H(ex.Message);
        }
    }

    /// <summary>Short stable token of a file name for callback data (Telegram limits it to 64 bytes).</summary>
    internal static string FileToken(string fileName) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fileName)))[..12];

    [LoggerMessage(Level = LogLevel.Information, Message = "Answer mode changed to {Mode}")]
    private static partial void LogModeChanged(ILogger logger, AnswerMode mode);
}
