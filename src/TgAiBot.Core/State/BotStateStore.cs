using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;

namespace TgAiBot.Core.State;

/// <summary>How questions are answered.</summary>
public enum AnswerMode
{
    /// <summary>Default: the whole knowledge base goes to the model with every question.</summary>
    Full,

    /// <summary>
    /// «Экономия ИИ»: local search first; the model gets only relevant fragments.
    /// When nothing is relevant and <c>Search:EconomyFallbackToFull</c> is on, the whole knowledge base is sent instead.
    /// </summary>
    Economy,
}

/// <summary>Usage counters shown in the admin panel.</summary>
public sealed record BotStatistics(
    long Questions,
    long AiCalls,
    long AiErrors,
    long PromptTokens,
    long CompletionTokens,
    double CostRub,
    double MonthCostRub);

/// <summary>Persistent bot state: settings, statistics and alert flags.</summary>
public interface IBotState
{
    Task<AnswerMode> GetModeAsync(CancellationToken cancellationToken);

    Task SetModeAsync(AnswerMode mode, CancellationToken cancellationToken);

    Task<string?> GetAsync(string key, CancellationToken cancellationToken);

    Task SetAsync(string key, string? value, CancellationToken cancellationToken);

    Task RecordQuestionAsync(CancellationToken cancellationToken);

    Task RecordAiCallAsync(int? promptTokens, int? completionTokens, double costRub, bool failed, CancellationToken cancellationToken);

    Task<BotStatistics> GetStatisticsAsync(CancellationToken cancellationToken);
}

/// <summary>SQLite implementation (separate from the knowledge base file, which is rebuilt on reindex).</summary>
public sealed class BotStateStore(IOptions<KnowledgeBaseOptions> options, TimeProvider timeProvider) : IBotState, IDisposable
{
    private const string ModeKey = "answer_mode";
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;
    private AnswerMode? _mode;

    public async Task<AnswerMode> GetModeAsync(CancellationToken cancellationToken)
    {
        if (_mode is { } cached)
        {
            return cached;
        }

        var value = await GetAsync(ModeKey, cancellationToken).ConfigureAwait(false);
        var mode = Enum.TryParse<AnswerMode>(value, out var parsed) ? parsed : AnswerMode.Full;
        _mode = mode;
        return mode;
    }

    public async Task SetModeAsync(AnswerMode mode, CancellationToken cancellationToken)
    {
        await SetAsync(ModeKey, mode.ToString(), cancellationToken).ConfigureAwait(false);
        _mode = mode;
    }

    public async Task<string?> GetAsync(string key, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    public async Task SetAsync(string key, string? value, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = value is null
            ? "DELETE FROM settings WHERE key = $key"
            : "INSERT INTO settings(key, value) VALUES($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        command.Parameters.AddWithValue("$key", key);
        if (value is not null)
        {
            command.Parameters.AddWithValue("$value", value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task RecordQuestionAsync(CancellationToken cancellationToken) =>
        AddAsync([("questions", 1)], cancellationToken);

    public Task RecordAiCallAsync(int? promptTokens, int? completionTokens, double costRub, bool failed, CancellationToken cancellationToken) =>
        AddAsync(
            [
                ("ai_calls", 1),
                ("ai_errors", failed ? 1 : 0),
                ("prompt_tokens", promptTokens ?? 0),
                ("completion_tokens", completionTokens ?? 0),
                ("cost_rub", costRub),
                (MonthKey(), costRub),
            ],
            cancellationToken);

    public async Task<BotStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM stats";
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                values[reader.GetString(0)] = reader.GetDouble(1);
            }
        }

        long Long(string key) => (long)values.GetValueOrDefault(key);
        return new BotStatistics(Long("questions"), Long("ai_calls"), Long("ai_errors"), Long("prompt_tokens"),
            Long("completion_tokens"), values.GetValueOrDefault("cost_rub"), values.GetValueOrDefault(MonthKey()));
    }

    /// <summary>
    /// Key of the current month's spend counter, e.g. «cost_rub:2026-12».
    /// The month follows Moscow time (UTC+3, no DST), the same clock the admin panel shows, not the machine's time zone.
    /// </summary>
    public string MonthKey() =>
        "cost_rub:" + timeProvider.GetUtcNow().ToOffset(TimeSpan.FromHours(3)).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private async Task AddAsync(IReadOnlyList<(string Key, double Delta)> deltas, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (key, delta) in deltas.Where(d => d.Delta != 0))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO stats(key, value) VALUES($key, $delta) ON CONFLICT(key) DO UPDATE SET value = value + excluded.value";
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$delta", delta);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var path = PathResolver.Resolve(options.Value.StateDatabasePath);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        if (!_initialized)
        {
            await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_initialized)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    await using var create = connection.CreateCommand();
                    create.CommandText = """
                        PRAGMA journal_mode = WAL;
                        CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                        CREATE TABLE IF NOT EXISTS stats(key TEXT PRIMARY KEY, value REAL NOT NULL);
                        """;
                    await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    _initialized = true;
                    return connection;
                }
            }
            finally
            {
                _initLock.Release();
            }
        }

        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    public void Dispose() => _initLock.Dispose();
}
