using GitHubStore.Core.Abstractions;
using Microsoft.Data.Sqlite;

namespace GitHubStore.Persistence;

/// <summary>手动启动入口的 SQLite 实现（表 manual_apps）。整体替换写入，按 sort_order 还原顺序。</summary>
public sealed class SqliteManualEntryStore : IManualEntryStore
{
    private readonly AppDatabase _db;

    public SqliteManualEntryStore(string dataDirectory) : this(new AppDatabase(dataDirectory)) { }

    public SqliteManualEntryStore(AppDatabase database)
    {
        _db = database ?? throw new ArgumentNullException(nameof(database));
        _db.EnsureCreated();
    }

    public string StorageKey => _db.DatabasePath + ":manual";

    public async Task<bool> HasDataAsync(CancellationToken ct = default)
    {
        try
        {
            await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM manual_apps);";
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return Convert.ToInt64(value) != 0;
        }
        catch (SqliteException ex) { throw SqliteStoreSupport.MapRead(ex); }
    }

    public async Task<IReadOnlyList<ManualEntryRecord>> LoadAllAsync(CancellationToken ct = default)
    {
        try
        {
            await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
            var entries = new List<ManualEntryRecord>();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT id, display_name, path, category, added_at, arguments
                FROM manual_apps ORDER BY sort_order;
                """;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var category = SqliteStoreSupport.NullableString(reader, "category");
                entries.Add(new ManualEntryRecord(
                    SqliteStoreSupport.RequiredString(reader, "id"),
                    SqliteStoreSupport.RequiredString(reader, "display_name"),
                    SqliteStoreSupport.RequiredString(reader, "path"),
                    category is null ? null : new CategoryId(category),
                    SqliteStoreSupport.ReadTimestamp(reader, "added_at"),
                    SqliteStoreSupport.NullableString(reader, "arguments")));
            }
            return entries;
        }
        catch (SqliteException ex) { throw SqliteStoreSupport.MapRead(ex); }
    }

    public async Task SaveAllAsync(IReadOnlyList<ManualEntryRecord> entries, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        try
        {
            SqliteStoreSupport.Execute(connection, transaction, "DELETE FROM manual_apps;");
            var order = 0;
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry is null) throw new AppStoreException(AppStoreErrorCodes.InvalidRecord);
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO manual_apps (id, display_name, path, category, added_at, arguments, sort_order)
                    VALUES ($id, $display_name, $path, $category, $added_at, $arguments, $sort_order);
                    """;
                SqliteStoreSupport.AddParameter(command, "$id", entry.Id);
                SqliteStoreSupport.AddParameter(command, "$display_name", entry.DisplayName);
                SqliteStoreSupport.AddParameter(command, "$path", entry.Path);
                SqliteStoreSupport.AddParameter(command, "$category", entry.Category?.Value);
                SqliteStoreSupport.AddParameter(command, "$added_at", SqliteStoreSupport.FormatTimestamp(entry.AddedAt));
                SqliteStoreSupport.AddParameter(command, "$arguments", entry.Arguments);
                SqliteStoreSupport.AddParameter(command, "$sort_order", order);
                command.ExecuteNonQuery();
                order++;
            }
            transaction.Commit();
        }
        catch (SqliteException ex)
        {
            SqliteStoreSupport.TryRollback(transaction);
            throw SqliteStoreSupport.MapWrite(ex);
        }
        catch
        {
            SqliteStoreSupport.TryRollback(transaction);
            throw;
        }
    }
}
