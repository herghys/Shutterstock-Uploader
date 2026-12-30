using System.IO;
using Microsoft.Data.Sqlite;

namespace ShutterstockUploader.Services;

public sealed record UploadedRecord(
    string FileName,
    string Category,
    long FileSizeBytes,
    string RemotePath,
    string Source,
    DateTime UploadedAtUtc,
    string Notes);

public sealed class DatabaseService
{
    private readonly string _connectionString;
    public string DatabaseFilePath { get; }

    public DatabaseService(string appDataFolder)
    {
        Directory.CreateDirectory(appDataFolder);
        DatabaseFilePath = Path.Combine(appDataFolder, "uploader.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabaseFilePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
    }

    public async Task InitializeAsync()
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS uploaded_files (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                file_name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                category TEXT NOT NULL DEFAULT '',
                file_size_bytes INTEGER NOT NULL DEFAULT 0,
                remote_path TEXT NOT NULL DEFAULT '',
                source TEXT NOT NULL DEFAULT 'App',
                uploaded_at_utc TEXT NOT NULL,
                notes TEXT NOT NULL DEFAULT ''
            );

            CREATE INDEX IF NOT EXISTS idx_uploaded_files_name
                ON uploaded_files(file_name COLLATE NOCASE);

            CREATE TABLE IF NOT EXISTS upload_logs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                file_name TEXT NOT NULL,
                category TEXT NOT NULL,
                status TEXT NOT NULL,
                message TEXT NOT NULL DEFAULT '',
                created_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS portfolio_items (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                item_key TEXT NOT NULL UNIQUE COLLATE NOCASE,
                shutterstock_id TEXT NOT NULL DEFAULT '',
                file_name TEXT NOT NULL DEFAULT '',
                tab_state TEXT NOT NULL DEFAULT '',
                status_text TEXT NOT NULL DEFAULT '',
                rejection_reason TEXT NOT NULL DEFAULT '',
                media_type TEXT NOT NULL DEFAULT 'photo',
                page_url TEXT NOT NULL DEFAULT '',
                last_seen_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_portfolio_items_name
                ON portfolio_items(file_name COLLATE NOCASE);

            CREATE TABLE IF NOT EXISTS sync_snapshots (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                tab TEXT NOT NULL DEFAULT '',
                page_url TEXT NOT NULL DEFAULT '',
                counts_json TEXT NOT NULL DEFAULT '{}',
                item_count INTEGER NOT NULL DEFAULT 0,
                synced_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS media_metadata (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                file_name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                description TEXT NOT NULL DEFAULT '',
                categories TEXT NOT NULL DEFAULT '',
                tags TEXT NOT NULL DEFAULT '',
                updated_at_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_media_metadata_name
                ON media_metadata(file_name COLLATE NOCASE);
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<Dictionary<string, UploadedRecord>> GetAllUploadedMapAsync()
    {
        var result = new Dictionary<string, UploadedRecord>(StringComparer.OrdinalIgnoreCase);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT file_name, category, file_size_bytes, remote_path, source, uploaded_at_utc, notes
            FROM uploaded_files
            ORDER BY uploaded_at_utc DESC
            """;

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var fileName = reader.GetString(0);
            var category = reader.GetString(1);
            var fileSize = reader.GetInt64(2);
            var remotePath = reader.GetString(3);
            var source = reader.GetString(4);
            var uploadedAtText = reader.GetString(5);
            var notes = reader.GetString(6);

            var uploadedAt = DateTime.TryParse(uploadedAtText, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : DateTime.UtcNow;

            result[fileName] = new UploadedRecord(fileName, category, fileSize, remotePath, source, uploadedAt, notes);
        }

        return result;
    }

    public async Task UpsertUploadedAsync(UploadedRecord record)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO uploaded_files (file_name, category, file_size_bytes, remote_path, source, uploaded_at_utc, notes)
            VALUES ($fileName, $category, $fileSize, $remotePath, $source, $uploadedAt, $notes)
            ON CONFLICT(file_name) DO UPDATE SET
                category = excluded.category,
                file_size_bytes = CASE WHEN excluded.file_size_bytes > 0 THEN excluded.file_size_bytes ELSE uploaded_files.file_size_bytes END,
                remote_path = CASE WHEN excluded.remote_path <> '' THEN excluded.remote_path ELSE uploaded_files.remote_path END,
                source = excluded.source,
                uploaded_at_utc = excluded.uploaded_at_utc,
                notes = excluded.notes;
            """;
        cmd.Parameters.AddWithValue("$fileName", record.FileName);
        cmd.Parameters.AddWithValue("$category", record.Category);
        cmd.Parameters.AddWithValue("$fileSize", record.FileSizeBytes);
        cmd.Parameters.AddWithValue("$remotePath", record.RemotePath);
        cmd.Parameters.AddWithValue("$source", record.Source);
        cmd.Parameters.AddWithValue("$uploadedAt", record.UploadedAtUtc.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$notes", record.Notes);

        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<int> BulkInsertIfMissingAsync(IEnumerable<UploadedRecord> records)
    {
        var inserted = 0;
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

        foreach (var record in records)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO uploaded_files (file_name, category, file_size_bytes, remote_path, source, uploaded_at_utc, notes)
                VALUES ($fileName, $category, $fileSize, $remotePath, $source, $uploadedAt, $notes);
                """;
            cmd.Parameters.AddWithValue("$fileName", record.FileName);
            cmd.Parameters.AddWithValue("$category", record.Category);
            cmd.Parameters.AddWithValue("$fileSize", record.FileSizeBytes);
            cmd.Parameters.AddWithValue("$remotePath", record.RemotePath);
            cmd.Parameters.AddWithValue("$source", record.Source);
            cmd.Parameters.AddWithValue("$uploadedAt", record.UploadedAtUtc.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$notes", record.Notes);

            inserted += await cmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
        return inserted;
    }

    public async Task RemoveUploadedAsync(string fileName)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM uploaded_files WHERE file_name = $fileName COLLATE NOCASE";
        cmd.Parameters.AddWithValue("$fileName", fileName);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DeletePortfolioItemAsync(string shutterstockId, string fileName)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        if (!string.IsNullOrWhiteSpace(shutterstockId))
        {
            cmd.CommandText = "DELETE FROM portfolio_items WHERE shutterstock_id = $sid";
            cmd.Parameters.AddWithValue("$sid", shutterstockId.Trim());
        }
        else
        {
            cmd.CommandText = "DELETE FROM portfolio_items WHERE file_name = $fn COLLATE NOCASE";
            cmd.Parameters.AddWithValue("$fn", fileName.Trim());
        }
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task RenameFileAsync(string oldFileName, string newFileName)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

        var cmd1 = conn.CreateCommand();
        cmd1.Transaction = tx;
        cmd1.CommandText = """
            UPDATE uploaded_files
            SET file_name = $newName
            WHERE file_name = $oldName COLLATE NOCASE;
            """;
        cmd1.Parameters.AddWithValue("$newName", newFileName);
        cmd1.Parameters.AddWithValue("$oldName", oldFileName);
        await cmd1.ExecuteNonQueryAsync();

        var cmd2 = conn.CreateCommand();
        cmd2.Transaction = tx;
        cmd2.CommandText = """
            UPDATE portfolio_items
            SET file_name = $newName,
                item_key = CASE WHEN item_key LIKE 'fn:%' THEN 'fn:' || lower($newName) ELSE item_key END
            WHERE file_name = $oldName COLLATE NOCASE;
            """;
        cmd2.Parameters.AddWithValue("$newName", newFileName);
        cmd2.Parameters.AddWithValue("$oldName", oldFileName);
        await cmd2.ExecuteNonQueryAsync();

        var cmd3 = conn.CreateCommand();
        cmd3.Transaction = tx;
        cmd3.CommandText = """
            UPDATE media_metadata
            SET file_name = $newName
            WHERE file_name = $oldName COLLATE NOCASE;
            """;
        cmd3.Parameters.AddWithValue("$newName", newFileName);
        cmd3.Parameters.AddWithValue("$oldName", oldFileName);
        await cmd3.ExecuteNonQueryAsync();

        await tx.CommitAsync();
    }

    public async Task LogEventAsync(string fileName, string category, string status, string message = "")
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO upload_logs (file_name, category, status, message, created_at_utc)
            VALUES ($fileName, $category, $status, $message, $createdAt);
            """;
        cmd.Parameters.AddWithValue("$fileName", fileName);
        cmd.Parameters.AddWithValue("$category", category);
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$message", message);
        cmd.Parameters.AddWithValue("$createdAt", DateTime.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpsertPortfolioStateAsync(string fileName, string tabState, string statusText, string rejectionReason = "")
    {
        var nowIso = DateTime.UtcNow.ToString("O");
        var key = $"fn:{fileName.Trim().ToLowerInvariant()}";

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO portfolio_items (item_key, shutterstock_id, file_name, tab_state, status_text, rejection_reason, media_type, page_url, last_seen_utc)
            VALUES ($key, '', $fn, $tabState, $statusText, $reason, 'photo', 'manual', $seenAt)
            ON CONFLICT(item_key) DO UPDATE SET
                tab_state = excluded.tab_state,
                status_text = excluded.status_text,
                rejection_reason = CASE WHEN excluded.rejection_reason <> '' THEN excluded.rejection_reason ELSE portfolio_items.rejection_reason END,
                last_seen_utc = excluded.last_seen_utc;
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$fn", fileName.Trim());
        cmd.Parameters.AddWithValue("$tabState", tabState);
        cmd.Parameters.AddWithValue("$statusText", statusText);
        cmd.Parameters.AddWithValue("$reason", rejectionReason);
        cmd.Parameters.AddWithValue("$seenAt", nowIso);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<(int Upserted, DateTime SyncedAtUtc)> SavePortfolioSyncAsync(ShutterstockUploader.Models.PortfolioSyncPayload payload)
    {
        var nowUtc = DateTime.UtcNow;
        var nowIso = nowUtc.ToString("O");
        var upserted = 0;

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

        foreach (var item in payload.Items)
        {
            var fileName = (item.FileName ?? string.Empty).Trim();
            var shutterId = (item.ShutterstockId ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(fileName) && string.IsNullOrEmpty(shutterId))
                continue;

            var key = !string.IsNullOrEmpty(shutterId) ? $"id:{shutterId}" : $"fn:{fileName.ToLowerInvariant()}";

            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO portfolio_items (item_key, shutterstock_id, file_name, tab_state, status_text, rejection_reason, media_type, page_url, last_seen_utc)
                VALUES ($key, $sid, $fn, $tabState, $statusText, $reason, $mediaType, $pageUrl, $seenAt)
                ON CONFLICT(item_key) DO UPDATE SET
                    shutterstock_id = CASE WHEN excluded.shutterstock_id <> '' THEN excluded.shutterstock_id ELSE portfolio_items.shutterstock_id END,
                    file_name = CASE WHEN excluded.file_name <> '' THEN excluded.file_name ELSE portfolio_items.file_name END,
                    tab_state = CASE WHEN excluded.tab_state <> '' THEN excluded.tab_state ELSE portfolio_items.tab_state END,
                    status_text = CASE WHEN excluded.status_text <> '' THEN excluded.status_text ELSE portfolio_items.status_text END,
                    rejection_reason = CASE WHEN excluded.rejection_reason <> '' THEN excluded.rejection_reason ELSE portfolio_items.rejection_reason END,
                    media_type = CASE WHEN excluded.media_type <> '' THEN excluded.media_type ELSE portfolio_items.media_type END,
                    page_url = excluded.page_url,
                    last_seen_utc = excluded.last_seen_utc;
                """;
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$sid", shutterId);
            cmd.Parameters.AddWithValue("$fn", fileName);
            cmd.Parameters.AddWithValue("$tabState", item.TabState ?? string.Empty);
            cmd.Parameters.AddWithValue("$statusText", item.StatusText ?? string.Empty);
            cmd.Parameters.AddWithValue("$reason", item.RejectionReason ?? string.Empty);
            cmd.Parameters.AddWithValue("$mediaType", string.IsNullOrWhiteSpace(item.MediaType) ? "photo" : item.MediaType);
            cmd.Parameters.AddWithValue("$pageUrl", payload.PageUrl ?? string.Empty);
            cmd.Parameters.AddWithValue("$seenAt", nowIso);
            await cmd.ExecuteNonQueryAsync();
            upserted++;
        }

        var snapCmd = conn.CreateCommand();
        snapCmd.Transaction = tx;
        snapCmd.CommandText = """
            INSERT INTO sync_snapshots (tab, page_url, counts_json, item_count, synced_at_utc)
            VALUES ($tab, $pageUrl, $countsJson, $itemCount, $syncedAt);
            """;
        snapCmd.Parameters.AddWithValue("$tab", payload.Tab ?? string.Empty);
        snapCmd.Parameters.AddWithValue("$pageUrl", payload.PageUrl ?? string.Empty);
        snapCmd.Parameters.AddWithValue("$countsJson", System.Text.Json.JsonSerializer.Serialize(payload.Counts));
        snapCmd.Parameters.AddWithValue("$itemCount", payload.Items.Count);
        snapCmd.Parameters.AddWithValue("$syncedAt", nowIso);
        await snapCmd.ExecuteNonQueryAsync();

        // If Shutterstock explicitly reports Not submitted (0), remove stale ghost not_submitted rows
        if (payload.Counts.TryGetValue("not_submitted", out var nsCount) && nsCount == 0)
        {
            var cleanupCmd = conn.CreateCommand();
            cleanupCmd.Transaction = tx;
            cleanupCmd.CommandText = "DELETE FROM portfolio_items WHERE tab_state = 'not_submitted';";
            await cleanupCmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
        return (upserted, nowUtc);
    }

    public async Task<List<ShutterstockUploader.Models.PortfolioItemRow>> GetPortfolioItemsAsync()
    {
        var list = new List<ShutterstockUploader.Models.PortfolioItemRow>();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT shutterstock_id, file_name, tab_state, status_text, rejection_reason, media_type, last_seen_utc
            FROM portfolio_items
            ORDER BY last_seen_utc DESC, file_name COLLATE NOCASE ASC;
            """;

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var seenText = reader.GetString(6);
            var seen = DateTime.TryParse(seenText, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : DateTime.MinValue;

            list.Add(new ShutterstockUploader.Models.PortfolioItemRow
            {
                ShutterstockId = reader.GetString(0),
                FileName = reader.GetString(1),
                TabState = reader.GetString(2),
                StatusText = reader.GetString(3),
                RejectionReason = reader.GetString(4),
                MediaType = reader.GetString(5),
                LastSeenUtc = seen
            });
        }

        return list;
    }

    public async Task<Dictionary<string, int>> GetLatestTabCountsAsync()
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT counts_json FROM sync_snapshots
            WHERE counts_json <> '{}'
            ORDER BY id DESC LIMIT 1;
            """;

        var raw = await cmd.ExecuteScalarAsync() as string;
        if (string.IsNullOrWhiteSpace(raw))
            return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(raw);
            return dict is null
                ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(dict, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public async Task<Dictionary<string, (string Description, List<string> Categories, List<string> Tags)>> GetAllMetadataOverridesAsync()
    {
        var result = new Dictionary<string, (string, List<string>, List<string>)>(StringComparer.OrdinalIgnoreCase);
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT file_name, description, categories, tags FROM media_metadata;";

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var fn = reader.GetString(0);
            var desc = reader.GetString(1);
            var cats = reader.GetString(2)
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var tags = reader.GetString(3)
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            result[fn] = (desc, cats, tags);
        }

        return result;
    }

    public async Task UpsertMetadataOverrideAsync(string fileName, string description, IEnumerable<string> categories, IEnumerable<string> tags)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO media_metadata (file_name, description, categories, tags, updated_at_utc)
            VALUES ($fn, $desc, $cats, $tags, $updated)
            ON CONFLICT(file_name) DO UPDATE SET
                description = excluded.description,
                categories = excluded.categories,
                tags = excluded.tags,
                updated_at_utc = excluded.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("$fn", fileName.Trim());
        cmd.Parameters.AddWithValue("$desc", description.Trim());
        cmd.Parameters.AddWithValue("$cats", string.Join(",", categories));
        cmd.Parameters.AddWithValue("$tags", string.Join(", ", tags));
        cmd.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpdateUploadedCategoryAsync(string fileName, string newCategory)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE uploaded_files SET category = $cat WHERE file_name = $fn COLLATE NOCASE;";
        cmd.Parameters.AddWithValue("$cat", newCategory);
        cmd.Parameters.AddWithValue("$fn", fileName.Trim());
        await cmd.ExecuteNonQueryAsync();
    }
}
