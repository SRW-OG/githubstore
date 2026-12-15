using GitHubStore.Core.Abstractions;
using Microsoft.Data.Sqlite;

namespace GitHubStore.Persistence;

/// <summary>应用设置的 SQLite 实现（表 app_settings，单行保存已受保护的 JSON 负载）。</summary>
public sealed class SqliteSettingsStore : ISettingsStore
{
    private readonly AppDatabase _db;

    public SqliteSettingsStore(string dataDirectory) : this(new AppDatabase(dataDirectory)) { }

    public SqliteSettingsStore(AppDatabase database)
    {
        _db = database ?? throw new ArgumentNullException(nameof(database));
        _db.EnsureCreated();
    }

    public async Task<string?> ReadAsync(CancellationToken ct = default)
    {
        try
        {
            await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT payload_json FROM app_settings WHERE id = 1;";
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return value is null or DBNull ? null : Convert.ToString(value);
        }
        catch (SqliteException ex) { throw SqliteStoreSupport.MapRead(ex); }
    }

    public async Task WriteAsync(string payloadJson, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(payloadJson);
        try
        {
            await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO app_settings (id, payload_json, updated_at)
                VALUES (1, $payload, $updated)
                ON CONFLICT(id) DO UPDATE SET payload_json = excluded.payload_json, updated_at = excluded.updated_at;
                """;
            SqliteStoreSupport.AddParameter(command, "$payload", payloadJson);
            SqliteStoreSupport.AddParameter(command, "$updated", SqliteStoreSupport.FormatTimestamp(DateTimeOffset.UtcNow));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (SqliteException ex) { throw SqliteStoreSupport.MapWrite(ex); }
    }
}
