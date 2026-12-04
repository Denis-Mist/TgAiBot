using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;
using TgAiBot.Core.Text;

namespace TgAiBot.Core.KnowledgeBase;

/// <summary>
/// SQLite storage: documents, chunks and an FTS5 index over stemmed text.
/// The database is built into a temporary file and atomically moved over the working file,
/// so the bot never reads a half-built knowledge base.
/// </summary>
public sealed class SqliteKnowledgeStore(IOptions<KnowledgeBaseOptions> options, ILogger<SqliteKnowledgeStore> logger)
    : IKnowledgeStore
{
    private const string Schema = """
        CREATE TABLE documents(
            id INTEGER PRIMARY KEY,
            file_name TEXT NOT NULL,
            doc_type TEXT NOT NULL,
            page_count INTEGER NULL,
            page_detection TEXT NOT NULL,
            indexed_at TEXT NOT NULL);
        CREATE TABLE chunks(
            id INTEGER PRIMARY KEY,
            document_id INTEGER NOT NULL REFERENCES documents(id),
            ordinal INTEGER NOT NULL,
            slide_number INTEGER NULL,
            page_number INTEGER NULL,
            section_title TEXT NULL,
            text TEXT NOT NULL,
            search_text TEXT NOT NULL,
            kind TEXT NOT NULL,
            entity TEXT NOT NULL,
            entity_name TEXT NULL);
        CREATE VIRTUAL TABLE chunks_fts USING fts5(
            search_text, content='chunks', content_rowid='id', tokenize='unicode61 remove_diacritics 0');
        CREATE TABLE kb_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """;

    private string DatabasePath => PathResolver.Resolve(options.Value.DatabasePath);

    public async Task<string?> GetVersionAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(DatabasePath))
        {
            return null;
        }

        try
        {
            await using var connection = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM kb_meta WHERE key = 'version'";
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }
        catch (SqliteException ex)
        {
            // A corrupted or foreign file is treated as "no knowledge base": it will be rebuilt.
            logger.LogWarning(ex, "Cannot read knowledge base version from {Path}; it will be rebuilt", DatabasePath);
            return null;
        }
    }

    public async Task RebuildAsync(
        IReadOnlyList<ExtractedDocument> documents,
        IReadOnlyList<KnowledgeChunk> chunks,
        string version,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(chunks);
        var target = DatabasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".building";
        File.Delete(temp);

        await using (var connection = new SqliteConnection(ConnectionString(temp, SqliteOpenMode.ReadWriteCreate)))
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            await ExecuteAsync(connection, transaction, Schema, cancellationToken).ConfigureAwait(false);

            var documentIds = new Dictionary<string, long>(StringComparer.Ordinal);
            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            foreach (var document in documents)
            {
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO documents(file_name, doc_type, page_count, page_detection, indexed_at)
                    VALUES ($name, $type, $pages, $detection, $now) RETURNING id
                    """;
                insert.Parameters.AddWithValue("$name", document.FileName);
                insert.Parameters.AddWithValue("$type", document.DocumentType.ToString());
                insert.Parameters.AddWithValue("$pages", (object?)document.PageCount ?? DBNull.Value);
                insert.Parameters.AddWithValue("$detection", document.PageDetection);
                insert.Parameters.AddWithValue("$now", now);
                documentIds[document.FileName] =
                    (long)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
            }

            foreach (var chunk in chunks)
            {
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO chunks(id, document_id, ordinal, slide_number, page_number, section_title, text,
                                       search_text, kind, entity, entity_name)
                    VALUES ($id, $doc, $ordinal, $slide, $page, $title, $text, $search, $kind, $entity, $entityName)
                    """;
                insert.Parameters.AddWithValue("$id", chunk.Id);
                insert.Parameters.AddWithValue("$doc", documentIds[chunk.Location.DocumentName]);
                insert.Parameters.AddWithValue("$ordinal", chunk.Ordinal);
                insert.Parameters.AddWithValue("$slide", (object?)chunk.Location.SlideNumber ?? DBNull.Value);
                insert.Parameters.AddWithValue("$page", (object?)chunk.Location.PageNumber ?? DBNull.Value);
                insert.Parameters.AddWithValue("$title", (object?)chunk.Location.SectionTitle ?? DBNull.Value);
                insert.Parameters.AddWithValue("$text", chunk.Text);
                insert.Parameters.AddWithValue("$search", TextAnalyzer.ToSearchText(chunk.Text));
                insert.Parameters.AddWithValue("$kind", chunk.Kind.ToString());
                insert.Parameters.AddWithValue("$entity", chunk.Entity.ToString());
                insert.Parameters.AddWithValue("$entityName", (object?)chunk.EntityName ?? DBNull.Value);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await ExecuteAsync(connection, transaction,
                "INSERT INTO chunks_fts(rowid, search_text) SELECT id, search_text FROM chunks;",
                cancellationToken).ConfigureAwait(false);

            await using (var meta = connection.CreateCommand())
            {
                meta.Transaction = transaction;
                meta.CommandText = "INSERT INTO kb_meta(key, value) VALUES ('version', $v), ('built_at', $now)";
                meta.Parameters.AddWithValue("$v", version);
                meta.Parameters.AddWithValue("$now", now);
                await meta.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        File.Move(temp, target, overwrite: true);
    }

    public async Task<IReadOnlyList<KnowledgeChunk>> LoadChunksAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.id, d.file_name, d.doc_type, c.slide_number, c.page_number, c.section_title, c.text,
                   c.kind, c.entity, c.entity_name, c.ordinal
            FROM chunks c JOIN documents d ON d.id = c.document_id
            ORDER BY c.id
            """;
        var result = new List<KnowledgeChunk>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var location = new SourceLocation(
                reader.GetString(1),
                Enum.Parse<DocumentType>(reader.GetString(2)),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetString(5));
            result.Add(new KnowledgeChunk(
                reader.GetInt32(0), location, reader.GetString(6), Enum.Parse<ContentKind>(reader.GetString(7)),
                Enum.Parse<ContentEntity>(reader.GetString(8)), reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.GetInt32(10)));
        }

        return result;
    }

    public async Task<IReadOnlyList<FullTextHit>> SearchAsync(
        string matchExpression, int limit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(matchExpression))
        {
            return [];
        }

        await using var connection = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT rowid, bm25(chunks_fts) FROM chunks_fts
            WHERE chunks_fts MATCH $query
            ORDER BY bm25(chunks_fts)
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$query", matchExpression);
        command.Parameters.AddWithValue("$limit", limit);
        var hits = new List<FullTextHit>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            hits.Add(new FullTextHit(reader.GetInt32(0), reader.GetDouble(1)));
        }

        return hits;
    }

    private async Task<SqliteConnection> OpenReadOnlyAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(ConnectionString(DatabasePath, SqliteOpenMode.ReadOnly));
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static string ConnectionString(string path, SqliteOpenMode mode) =>
        new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString();

    private static async Task ExecuteAsync(
        SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
