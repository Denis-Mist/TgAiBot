using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;

namespace TgAiBot.Host.Telegram;

public enum FeedbackSessionKind
{
    /// <summary>The user is writing a message to the administrators.</summary>
    Feedback,

    /// <summary>An administrator is writing a reply to a ticket.</summary>
    Reply,
}

public sealed record FeedbackSession(long UserId, FeedbackSessionKind Kind, long? FeedbackId, DateTimeOffset Started);

public sealed record FeedbackMessage(
    long Id,
    long UserId,
    long ChatId,
    string? DisplayName,
    string? Username,
    string Text,
    bool HasMedia,
    DateTimeOffset Created,
    DateTimeOffset? Answered,
    string? AnswerText);

/// <summary>Persists feedback tickets, sessions and admin-forward mappings in the bot state database (survives a restart).</summary>
public interface IFeedbackStore
{
    Task SetSessionAsync(FeedbackSession session, CancellationToken cancellationToken);

    Task ClearSessionAsync(long userId, CancellationToken cancellationToken);

    Task<FeedbackSession?> GetSessionAsync(long userId, CancellationToken cancellationToken);

    Task<FeedbackMessage> AddAsync(
        long userId, long chatId, string? displayName, string? username, string text, bool hasMedia, CancellationToken cancellationToken);

    Task RememberForwardAsync(long feedbackId, long adminChatId, int adminMessageId, CancellationToken cancellationToken);

    Task<FeedbackMessage?> FindByForwardAsync(long adminChatId, int adminMessageId, CancellationToken cancellationToken);

    Task<FeedbackMessage?> GetAsync(long id, CancellationToken cancellationToken);

    Task MarkAnsweredAsync(long id, string answerText, CancellationToken cancellationToken);

    Task<int> CountRecentAsync(long userId, TimeSpan window, CancellationToken cancellationToken);

    Task<int> CountUnansweredAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<FeedbackMessage>> ListRecentAsync(int limit, CancellationToken cancellationToken);
}

/// <summary>SQLite implementation in the same file as settings and statistics (<c>bot.db</c>).</summary>
public sealed class FeedbackStore(IOptions<KnowledgeBaseOptions> options, TimeProvider timeProvider) : IFeedbackStore, IDisposable
{
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public async Task SetSessionAsync(FeedbackSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO feedback_sessions(user_id, kind, feedback_id, started_utc)
            VALUES($user, $kind, $fid, $started)
            ON CONFLICT(user_id) DO UPDATE SET kind = excluded.kind, feedback_id = excluded.feedback_id, started_utc = excluded.started_utc
            """;
        command.Parameters.AddWithValue("$user", session.UserId);
        command.Parameters.AddWithValue("$kind", session.Kind.ToString());
        command.Parameters.AddWithValue("$fid", session.FeedbackId is { } id ? id : DBNull.Value);
        command.Parameters.AddWithValue("$started", Iso(session.Started));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearSessionAsync(long userId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM feedback_sessions WHERE user_id = $user";
        command.Parameters.AddWithValue("$user", userId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<FeedbackSession?> GetSessionAsync(long userId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind, feedback_id, started_utc FROM feedback_sessions WHERE user_id = $user";
        command.Parameters.AddWithValue("$user", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var kind = Enum.Parse<FeedbackSessionKind>(reader.GetString(0));
        long? feedbackId = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        return new FeedbackSession(userId, kind, feedbackId, Parse(reader.GetString(2)));
    }

    public async Task<FeedbackMessage> AddAsync(
        long userId, long chatId, string? displayName, string? username, string text, bool hasMedia, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        var created = timeProvider.GetUtcNow();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO feedback(user_id, chat_id, display_name, username, text, has_media, created_utc)
            VALUES($user, $chat, $name, $nick, $text, $media, $created);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$chat", chatId);
        command.Parameters.AddWithValue("$name", (object?)displayName ?? DBNull.Value);
        command.Parameters.AddWithValue("$nick", (object?)username ?? DBNull.Value);
        command.Parameters.AddWithValue("$text", text);
        command.Parameters.AddWithValue("$media", hasMedia ? 1 : 0);
        command.Parameters.AddWithValue("$created", Iso(created));
        var id = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        return new FeedbackMessage(id, userId, chatId, displayName, username, text, hasMedia, created, null, null);
    }

    public async Task RememberForwardAsync(long feedbackId, long adminChatId, int adminMessageId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO feedback_forwards(admin_chat_id, admin_message_id, feedback_id)
            VALUES($chat, $msg, $fid)
            ON CONFLICT(admin_chat_id, admin_message_id) DO UPDATE SET feedback_id = excluded.feedback_id
            """;
        command.Parameters.AddWithValue("$chat", adminChatId);
        command.Parameters.AddWithValue("$msg", adminMessageId);
        command.Parameters.AddWithValue("$fid", feedbackId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<FeedbackMessage?> FindByForwardAsync(long adminChatId, int adminMessageId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.id FROM feedback_forwards m
            JOIN feedback f ON f.id = m.feedback_id
            WHERE m.admin_chat_id = $chat AND m.admin_message_id = $msg
            """;
        command.Parameters.AddWithValue("$chat", adminChatId);
        command.Parameters.AddWithValue("$msg", adminMessageId);
        var id = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return id is long or int ? await GetAsync(Convert.ToInt64(id, CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false) : null;
    }

    public async Task<FeedbackMessage?> GetAsync(long id, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, user_id, chat_id, display_name, username, text, has_media, created_utc, answered_utc, answer_text
            FROM feedback WHERE id = $id
            """;
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task MarkAnsweredAsync(long id, string answerText, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(answerText);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE feedback SET answered_utc = $at, answer_text = $text WHERE id = $id";
        command.Parameters.AddWithValue("$at", Iso(timeProvider.GetUtcNow()));
        command.Parameters.AddWithValue("$text", answerText);
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> CountRecentAsync(long userId, TimeSpan window, CancellationToken cancellationToken)
    {
        var since = Iso(timeProvider.GetUtcNow() - window);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM feedback WHERE user_id = $user AND created_utc >= $since";
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$since", since);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    public async Task<int> CountUnansweredAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM feedback WHERE answered_utc IS NULL";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<FeedbackMessage>> ListRecentAsync(int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, user_id, chat_id, display_name, username, text, has_media, created_utc, answered_utc, answer_text
            FROM feedback ORDER BY id DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$limit", limit);
        var list = new List<FeedbackMessage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(Read(reader));
        }

        return list;
    }

    private static FeedbackMessage Read(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetInt64(1),
        reader.GetInt64(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.GetString(5),
        reader.GetInt32(6) != 0,
        Parse(reader.GetString(7)),
        reader.IsDBNull(8) ? null : Parse(reader.GetString(8)),
        reader.IsDBNull(9) ? null : reader.GetString(9));

    private static string Iso(DateTimeOffset value) => value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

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
                        PRAGMA busy_timeout = 5000;
                        CREATE TABLE IF NOT EXISTS feedback(
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            user_id INTEGER NOT NULL,
                            chat_id INTEGER NOT NULL,
                            display_name TEXT,
                            username TEXT,
                            text TEXT NOT NULL,
                            has_media INTEGER NOT NULL DEFAULT 0,
                            created_utc TEXT NOT NULL,
                            answered_utc TEXT,
                            answer_text TEXT
                        );
                        CREATE INDEX IF NOT EXISTS feedback_user_created ON feedback(user_id, created_utc);
                        CREATE INDEX IF NOT EXISTS feedback_unanswered ON feedback(answered_utc);
                        CREATE TABLE IF NOT EXISTS feedback_sessions(
                            user_id INTEGER PRIMARY KEY,
                            kind TEXT NOT NULL,
                            feedback_id INTEGER,
                            started_utc TEXT NOT NULL
                        );
                        CREATE TABLE IF NOT EXISTS feedback_forwards(
                            admin_chat_id INTEGER NOT NULL,
                            admin_message_id INTEGER NOT NULL,
                            feedback_id INTEGER NOT NULL,
                            PRIMARY KEY (admin_chat_id, admin_message_id)
                        );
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
