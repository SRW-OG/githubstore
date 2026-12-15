using GitHubStore.Core.Abstractions;
using Microsoft.Data.Sqlite;

namespace GitHubStore.Persistence;

/// <summary>
/// AI 缓存的 SQLite 实现（表 ai_cache）。构造时若表为空且存在旧 <c>ai-cache/</c> 目录，
/// 会把其中所有小 JSON 文件一次性导入并把目录改名为 <c>ai-cache.migrated-*.bak</c>。
/// </summary>
public sealed class SqliteAiCacheStore : IAiCacheStore
{
    private readonly AppDatabase _db;

    public SqliteAiCacheStore(string dataDirectory) : this(new AppDatabase(dataDirectory), dataDirectory) { }

    public SqliteAiCacheStore(AppDatabase database, string? legacyDataDirectory = null)
    {
        _db = database ?? throw new ArgumentNullException(nameof(database));
        _db.EnsureCreated();
        if (legacyDataDirectory is not null) ImportLegacyDirectory(Path.GetFullPath(legacyDataDirectory));
    }

    public async Task<string?> ReadAsync(string key, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        try
        {
            await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT payload_json FROM ai_cache WHERE cache_key = $key;";
            SqliteStoreSupport.AddParameter(command, "$key", key);
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return value is null or DBNull ? null : Convert.ToString(value);
        }
        catch (SqliteException ex) { throw SqliteStoreSupport.MapRead(ex); }
    }

    public async Task WriteAsync(string key, string payloadJson, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        ArgumentNullException.ThrowIfNull(payloadJson);
        try
        {
            await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO ai_cache (cache_key, payload_json, updated_at)
                VALUES ($key, $payload, $updated)
                ON CONFLICT(cache_key) DO UPDATE SET payload_json = excluded.payload_json, updated_at = excluded.updated_at;
                """;
            SqliteStoreSupport.AddParameter(command, "$key", key);
            SqliteStoreSupport.AddParameter(command, "$payload", payloadJson);
            SqliteStoreSupport.AddParameter(command, "$updated", SqliteStoreSupport.FormatTimestamp(DateTimeOffset.UtcNow));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (SqliteException ex) { throw SqliteStoreSupport.MapWrite(ex); }
    }

    /// <summary>把旧 ai-cache 目录下的小 JSON 文件导入数据库，成功后改名备份；失败保留原文件。</summary>
    private void ImportLegacyDirectory(string dataDirectory)
    {
        var legacyDirectory = Path.Combine(dataDirectory, "ai-cache");
        if (!Directory.Exists(legacyDirectory)) return;
        try
        {
            using var connection = _db.Open();
            using (var count = connection.CreateCommand())
            {
                count.CommandText = "SELECT COUNT(*) FROM ai_cache;";
                if (Convert.ToInt64(count.ExecuteScalar()) > 0) return;
            }
            using var transaction = connection.BeginTransaction();
            try
            {
                using (var delete = connection.CreateCommand())
                {
                    delete.Transaction = transaction;
                    delete.CommandText = "DELETE FROM ai_cache;";
                    delete.ExecuteNonQuery();
                }
                foreach (var file in Directory.EnumerateFiles(legacyDirectory, "*.json", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(dataDirectory, file);
                    var key = relative[..^".json".Length].Replace('\\', '/');
                    var info = new FileInfo(file);
                    if (info.Length > 4 * 1024 * 1024) continue;
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "INSERT OR REPLACE INTO ai_cache (cache_key, payload_json, updated_at) VALUES ($key, $payload, $updated);";
                    SqliteStoreSupport.AddParameter(command, "$key", key);
                    SqliteStoreSupport.AddParameter(command, "$payload", File.ReadAllText(file));
                    SqliteStoreSupport.AddParameter(command, "$updated", SqliteStoreSupport.FormatTimestamp(info.LastWriteTimeUtc));
                    command.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            catch (SqliteException)
            {
                SqliteStoreSupport.TryRollback(transaction);
                throw;
            }
            catch
            {
                SqliteStoreSupport.TryRollback(transaction);
                throw;
            }

            try { Directory.Move(legacyDirectory, legacyDirectory + ".migrated-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss") + ".bak"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // 迁移是可选优化：失败时保留旧目录，后续读取仍会走文件回退或重新生成。
        }
    }
}
