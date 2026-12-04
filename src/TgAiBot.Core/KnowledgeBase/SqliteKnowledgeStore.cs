using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TgAiBot.Core.Configuration;
using TgAiBot.Core.Documents;
using TgAiBot.Core.Text;

namespace TgAiBot.Core.KnowledgeBase;

/// <summary>
/// SQLite storage: documents (with content hashes), chunks and an FTS5 index over stemmed text.
/// A full rebuild is written to a temporary file and atomically moved over the working file;
/// incremental updates replace the records of changed files in one transaction.
/// </summary>
public sealed class SqliteKnowledgeStore(IOptions<KnowledgeBaseOptions> options, ILogger<SqliteKnowledgeStore> logger)
    : IKnowledgeStore
{
    private const string Schema = """
        CREATE TABLE documents(
            id INTEGER PRIMARY KEY,
            file_name TEXT NOT NULL UNIQUE,
            doc_type TEXT NOT NULL,
            content_hash TEXT NOT NULL,
            page_count INTEGER NULL,
            page_detection TEXT NOT NULL,
            indexed_at TEXT NOT NULL);
        CREATE TABLE chunks(
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            document_id INTEGER NOT NULL REFERENCES documents(id),
            ordinal INTEGER NOT NULL,
            source_name TEXT NULL,
            source_type TEXT NULL,
            slide_number INTEGER NULL,
            page_number INTEGER NULL,
            section_title TEXT NULL,
            text TEXT NOT NULL,
            search_text TEXT NOT NULL,
            kind TEXT NOT NULL,
            entity TEXT NOT NULL,
            entity_name TEXT NULL);
        CREATE INDEX ix_chunks_document ON chunks(document_id);
        CREATE VIRTUAL TABLE chunks_fts USING fts5(
            search_text, content='chunks', content_rowid='id', tokenize='unicode61 remove_diacritics 0');
        CREATE TABLE kb_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """;

    private string DatabasePath => PathResolver.Resolve(options.Value.DatabasePath);

    public Task<string?> GetVersionAsync(CancellationToken cancellationToken) => GetMetaAsync("version", cancellationToken);

    public async Task<string?> GetMetaAsync(string key, CancellationToken cancellationToken)
    {
        if (!File.Exists(DatabasePath))
        {
            return null;
        }

        try
        {
            await using var connection = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM kb_meta WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }
        catch (SqliteException ex)
        {
            // A corrupted or foreign file is treated as "no knowledge base": it will be rebuilt.
            logger.LogWarning("Cannot read knowledge base metadata from {Path} ({Error}); it will be rebuilt", DatabasePath, ex.Message);
            return null;
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> GetDocumentHashesAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(DatabasePath))
        {
            return result;
        }

        await using var connection = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT file_name, content_hash FROM documents";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result[reader.GetString(0)] = reader.GetString(1);
        }

        return result;
    }

    public async Task ApplyAsync(
        bool reset,
        IReadOnlyCollection<string> removed,
        IReadOnlyList<DocumentUpdate> updates,
        IReadOnlyDictionary<string, string> meta,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(removed);
        ArgumentNullException.ThrowIfNull(updates);
        ArgumentNullException.ThrowIfNull(meta);
        var target = DatabasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var path = target;
        if (reset)
        {
            path = target + ".building";
            File.Delete(path);
        }

        await using (var connection = new SqliteConnection(ConnectionString(path, SqliteOpenMode.ReadWriteCreate)))
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);
            if (reset)
            {
                await ExecuteAsync(connection, transaction, Schema, cancellationToken).ConfigureAwait(false);
            }

            foreach (var fileName in removed.Concat(updates.Select(u => u.Document.FileName)).Distinct(StringComparer.Ordinal))
            {
                await DeleteDocumentAsync(connection, transaction, fileName, cancellationToken).ConfigureAwait(false);
            }

            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            foreach (var update in updates)
            {
                await InsertDocumentAsync(connection, transaction, update, now, cancellationToken).ConfigureAwait(false);
            }

            foreach (var (key, value) in meta.Append(new KeyValuePair<string, string>("updated_at", now)))
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO kb_meta(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
                command.Parameters.AddWithValue("$k", key);
                command.Parameters.AddWithValue("$v", value);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (reset)
        {
            File.Move(path, target, overwrite: true);
        }
    }

    private static async Task DeleteDocumentAsync(
        SqliteConnection connection, SqliteTransaction transaction, string fileName, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO chunks_fts(chunks_fts, rowid, search_text)
                SELECT 'delete', c.id, c.search_text FROM chunks c JOIN documents d ON d.id = c.document_id WHERE d.file_name = $name;
            DELETE FROM chunks WHERE document_id IN (SELECT id FROM documents WHERE file_name = $name);
            DELETE FROM documents WHERE file_name = $name;
            """;
        command.Parameters.AddWithValue("$name", fileName);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertDocumentAsync(
        SqliteConnection connection, SqliteTransaction transaction, DocumentUpdate update, string now, CancellationToken cancellationToken)
    {
        var document = update.Document;
        long documentId;
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO documents(file_name, doc_type, content_hash, page_count, page_detection, indexed_at)
                VALUES ($name, $type, $hash, $pages, $detection, $now) RETURNING id
                """;
            insert.Parameters.AddWithValue("$name", document.FileName);
            insert.Parameters.AddWithValue("$type", document.DocumentType.ToString());
            insert.Parameters.AddWithValue("$hash", update.ContentHash);
            insert.Parameters.AddWithValue("$pages", (object?)document.PageCount ?? DBNull.Value);
            insert.Parameters.AddWithValue("$detection", document.PageDetection);
            insert.Parameters.AddWithValue("$now", now);
            documentId = (long)(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        foreach (var chunk in update.Chunks)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO chunks(document_id, ordinal, source_name, source_type, slide_number, page_number, section_title,
                                   text, search_text, kind, entity, entity_name)
                VALUES ($doc, $ordinal, $sourceName, $sourceType, $slide, $page, $title, $text, $search, $kind, $entity, $entityName)
                """;
            var citesOther = !string.Equals(chunk.Location.DocumentName, document.FileName, StringComparison.Ordinal);
            insert.Parameters.AddWithValue("$doc", documentId);
            insert.Parameters.AddWithValue("$ordinal", chunk.Ordinal);
            insert.Parameters.AddWithValue("$sourceName", citesOther ? chunk.Location.DocumentName : DBNull.Value);
            insert.Parameters.AddWithValue("$sourceType", citesOther ? chunk.Location.DocumentType.ToString() : DBNull.Value);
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

        await using var fts = connection.CreateCommand();
        fts.Transaction = transaction;
        fts.CommandText = "INSERT INTO chunks_fts(rowid, search_text) SELECT id, search_text FROM chunks WHERE document_id = $doc";
        fts.Parameters.AddWithValue("$doc", documentId);
        await fts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>All fragments; Markdown files first (they have priority), then by file name and position.</summary>
    public async Task<IReadOnlyList<KnowledgeChunk>> LoadChunksAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(DatabasePath))
        {
            return [];
        }

        await using var connection = await OpenReadOnlyAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.id, d.file_name, d.doc_type, c.source_name, c.source_type, c.slide_number, c.page_number,
                   c.section_title, c.text, c.kind, c.entity, c.entity_name, c.ordinal
            FROM chunks c JOIN documents d ON d.id = c.document_id
            ORDER BY d.doc_type <> 'Markdown', d.file_name, c.ordinal
            """;
        var result = new List<KnowledgeChunk>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var fileName = reader.GetString(1);
            var fileType = Enum.Parse<DocumentType>(reader.GetString(2));
            var location = new SourceLocation(
                reader.IsDBNull(3) ? fileName : reader.GetString(3),
                reader.IsDBNull(4) ? fileType : Enum.Parse<DocumentType>(reader.GetString(4)),
                reader.IsDBNull(5) ? null : reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetString(7));
            result.Add(new KnowledgeChunk(
                reader.GetInt32(0), location, reader.GetString(8), Enum.Parse<ContentKind>(reader.GetString(9)),
                Enum.Parse<ContentEntity>(reader.GetString(10)), reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.GetInt32(12), fileName, fileType));
        }

        return result;
    }

    public async Task<IReadOnlyList<FullTextHit>> SearchAsync(
        string matchExpression, int limit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(matchExpression) || !File.Exists(DatabasePath))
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
