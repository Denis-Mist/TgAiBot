using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Telegram.Bot.Types.ReplyMarkups;
using TgAiBot.Core.Ai;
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
    IKnowledgeBaseProvider knowledgeBase,
    DocumentLibrary library,
    IBotState state,
    IAiService ai,
    IBillingClient billing,
    ILogger<AdminPanel> logger)
{
    public const string AccessDenied = "Эта функция доступна только администраторам.";

    public bool IsAdmin(long userId) => telegramOptions.Value.AdminIdSet.Contains(userId);

    public static string ModeTitle(AnswerMode mode) => mode == AnswerMode.Full
        ? "🧠 ИИ сразу — вся база документов передаётся модели"
        : "💰 Экономия ИИ — сначала поиск, модели только найденные фрагменты";

    public static InlineKeyboardMarkup MainMenu() => new(
    [
        [InlineKeyboardButton.WithCallbackData("📊 Статус", "adm:status"), InlineKeyboardButton.WithCallbackData("📈 Статистика", "adm:stats")],
        [InlineKeyboardButton.WithCallbackData("🔀 Режим ответов", "adm:mode")],
        [InlineKeyboardButton.WithCallbackData("📚 Документы", "adm:docs"), InlineKeyboardButton.WithCallbackData("📤 Загрузить", "adm:upload")],
        [InlineKeyboardButton.WithCallbackData("🔄 Переиндексировать", "adm:reindex")],
    ]);

    private static InlineKeyboardMarkup Back() => new([[InlineKeyboardButton.WithCallbackData("⬅️ Меню", "adm:menu")]]);

    public PanelReply Menu() => new("⚙️ Админ-панель. Выберите действие:", MainMenu());

    public async Task<PanelReply> HandleAsync(string data, CancellationToken cancellationToken)
    {
        var parts = data.Split(':');
        var action = parts.Length > 1 ? parts[1] : "menu";
        switch (action)
        {
            case "menu":
                return Menu();
            case "status":
                return new PanelReply(await StatusAsync(cancellationToken).ConfigureAwait(false), Back());
            case "stats":
                return new PanelReply(await StatisticsAsync(cancellationToken).ConfigureAwait(false), Back());
            case "mode" when parts.Length > 2 && Enum.TryParse<AnswerMode>(parts[2], out var newMode):
                await state.SetModeAsync(newMode, cancellationToken).ConfigureAwait(false);
                LogModeChanged(logger, newMode);
                return new PanelReply($"✅ Режим ответов изменён:\n{ModeTitle(newMode)}", Back());
            case "mode":
                var mode = await state.GetModeAsync(cancellationToken).ConfigureAwait(false);
                return new PanelReply(
                    $"Текущий режим:\n{ModeTitle(mode)}\n\n" +
                    "🧠 ИИ сразу — надёжнее: модель видит все документы целиком (≈3–5 ₽ за вопрос у Alice AI LLM).\n" +
                    "💰 Экономия ИИ — дешевле: модели уходят только найденные фрагменты, а если в документах ничего не найдено — модель не вызывается.",
                    new InlineKeyboardMarkup(
                    [
                        [InlineKeyboardButton.WithCallbackData((mode == AnswerMode.Full ? "✅ " : string.Empty) + "🧠 ИИ сразу", "adm:mode:Full")],
                        [InlineKeyboardButton.WithCallbackData((mode == AnswerMode.Economy ? "✅ " : string.Empty) + "💰 Экономия ИИ", "adm:mode:Economy")],
                        [InlineKeyboardButton.WithCallbackData("⬅️ Меню", "adm:menu")],
                    ]));
            case "docs":
                return Documents();
            case "del" when parts.Length > 2:
                return ConfirmDelete(parts[2]);
            case "delok" when parts.Length > 2:
                return await DeleteAsync(parts[2], cancellationToken).ConfigureAwait(false);
            case "upload":
                return new PanelReply(
                    "📤 Чтобы добавить документ, просто отправьте мне файл .docx, .pptx или .pdf (до " +
                    $"{MaxUploadMb} МБ) как документ. Я проверю его, добавлю в базу знаний и переиндексирую.\n" +
                    "Файл с тем же именем заменит существующий.", Back());
            case "reindex":
                var build = await library.ReindexAsync(cancellationToken).ConfigureAwait(false);
                return new PanelReply($"🔄 Переиндексация завершена: документов {build.DocumentCount}, фрагментов {build.ChunkCount}.", Back());
            default:
                return Menu();
        }
    }

    private const int MaxUploadMb = 20;

    public async Task<string> StatusAsync(CancellationToken cancellationToken)
    {
        var builder = new StringBuilder("📊 Статус\n\n");
        var documents = library.List();
        builder.Append("Документы: ").Append(documents.Count).AppendLine();
        if (knowledgeBase.IsReady)
        {
            builder.Append("Фрагментов в базе: ").Append(knowledgeBase.Current.Chunks.Count)
                .Append(" (версия ").Append(knowledgeBase.Current.Version).AppendLine(")");
        }
        else
        {
            builder.AppendLine("База знаний ещё загружается");
        }

        var mode = await state.GetModeAsync(cancellationToken).ConfigureAwait(false);
        builder.Append("Режим: ").AppendLine(ModeTitle(mode));
        builder.Append("Модель: ").AppendLine(ai.IsConfigured
            ? $"подключена ({ai.ModelId})"
            : "не подключена — задайте YANDEX_API_KEY и YANDEX_FOLDER_ID; пока бот отвечает фрагментами документов");

        builder.AppendLine();
        if (billing.IsConfigured)
        {
            var balance = await state.GetAsync(BalanceMonitorService.LastBalanceKey, cancellationToken).ConfigureAwait(false);
            var checkedAt = await state.GetAsync(BalanceMonitorService.LastCheckedKey, cancellationToken).ConfigureAwait(false);
            var error = await state.GetAsync(BalanceMonitorService.LastErrorKey, cancellationToken).ConfigureAwait(false);
            builder.Append("Баланс Yandex Cloud: ").AppendLine(balance ?? "ещё не проверялся");
            if (checkedAt is not null && DateTimeOffset.TryParse(checkedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            {
                builder.Append("Проверен: ").Append(at.ToOffset(TimeSpan.FromHours(3)).ToString("dd.MM HH:mm", CultureInfo.InvariantCulture)).AppendLine(" (МСК)");
            }

            if (error is not null)
            {
                builder.Append("Ошибка последней проверки: ").AppendLine(error);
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
        return "📈 Статистика (с момента установки)\n\n" +
               $"Вопросов: {s.Questions}\n" +
               $"Обращений к ИИ: {s.AiCalls} (ошибок: {s.AiErrors})\n" +
               $"Токенов: вход {s.PromptTokens:N0}, выход {s.CompletionTokens:N0}\n" +
               $"Оценка расходов: всего {s.CostRub:F2} ₽, в этом месяце {s.MonthCostRub:F2} ₽\n" +
               $"(по ценам из настроек: {prices.InputPricePer1KTokensRub} ₽ / 1000 входных и {prices.OutputPricePer1KTokensRub} ₽ / 1000 выходных токенов; точная сумма — в биллинге Yandex Cloud)";
    }

    private PanelReply Documents()
    {
        var documents = library.List();
        var builder = new StringBuilder("📚 Документы базы знаний:\n\n");
        var buttons = new List<InlineKeyboardButton[]>();
        for (var i = 0; i < documents.Count; i++)
        {
            var d = documents[i];
            builder.Append(i + 1).Append(". ").Append(d.FileName).Append(" — ").Append((d.SizeBytes / 1024.0).ToString("F0", CultureInfo.InvariantCulture)).AppendLine(" КБ");
            buttons.Add([InlineKeyboardButton.WithCallbackData("🗑 " + Menus.Shorten(d.FileName, 40), "adm:del:" + FileToken(d.FileName))]);
        }

        builder.AppendLine().Append("Чтобы добавить документ, отправьте файл .docx, .pptx или .pdf.");
        buttons.Add([InlineKeyboardButton.WithCallbackData("⬅️ Меню", "adm:menu")]);
        return new PanelReply(builder.ToString(), new InlineKeyboardMarkup(buttons));
    }

    private PanelReply ConfirmDelete(string token)
    {
        var document = library.List().FirstOrDefault(d => FileToken(d.FileName) == token);
        if (document is null)
        {
            return new PanelReply("Документ не найден — список мог измениться.", Back());
        }

        return new PanelReply($"Удалить «{document.FileName}» из базы знаний? Бот перестанет отвечать по этому документу.",
            new InlineKeyboardMarkup(
            [
                [InlineKeyboardButton.WithCallbackData("✅ Да, удалить", "adm:delok:" + token), InlineKeyboardButton.WithCallbackData("Отмена", "adm:docs")],
            ]));
    }

    private async Task<PanelReply> DeleteAsync(string token, CancellationToken cancellationToken)
    {
        var document = library.List().FirstOrDefault(d => FileToken(d.FileName) == token);
        if (document is null)
        {
            return new PanelReply("Документ не найден — список мог измениться.", Back());
        }

        try
        {
            var build = await library.DeleteAsync(document.FileName, cancellationToken).ConfigureAwait(false);
            return new PanelReply($"🗑 «{document.FileName}» удалён. Документов: {build.DocumentCount}, фрагментов: {build.ChunkCount}.", Back());
        }
        catch (DocumentRejectedException ex)
        {
            return new PanelReply("⛔ " + ex.Message, Back());
        }
    }

    /// <summary>Upload from an administrator: checks, downloads, validates, stores and reindexes.</summary>
    public async Task<string> UploadAsync(string? fileName, long? size, Func<Stream, Task> download, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(download);
        if (library.Precheck(fileName, size) is { } error)
        {
            return "⛔ " + error;
        }

        using var buffer = new MemoryStream();
        await download(buffer).ConfigureAwait(false);
        buffer.Position = 0;
        try
        {
            var result = await library.AddAsync(fileName!, buffer, cancellationToken).ConfigureAwait(false);
            var warnings = result.Warnings.Count > 0 ? $"\nПредупреждения: {string.Join("; ", result.Warnings.Take(3))}" : string.Empty;
            return $"✅ «{result.FileName}» {(result.Replaced ? "заменён" : "добавлен")}. Найдено текстовых блоков: {result.TextBlocks}.\n" +
                   $"База переиндексирована: документов {result.Build.DocumentCount}, фрагментов {result.Build.ChunkCount}.{warnings}";
        }
        catch (DocumentRejectedException ex)
        {
            return "⛔ " + ex.Message;
        }
    }

    /// <summary>Short stable token of a file name for callback data (Telegram limits it to 64 bytes).</summary>
    internal static string FileToken(string fileName) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fileName)))[..12];

    [LoggerMessage(Level = LogLevel.Information, Message = "Answer mode changed to {Mode}")]
    private static partial void LogModeChanged(ILogger logger, AnswerMode mode);
}
