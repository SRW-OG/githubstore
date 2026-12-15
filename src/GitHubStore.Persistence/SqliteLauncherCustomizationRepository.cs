using GitHubStore.Core.Abstractions;
using Microsoft.Data.Sqlite;

namespace GitHubStore.Persistence;

/// <summary>启动器自定义（计数/显示覆盖/启动选项）的 SQLite 实现（表 launcher_customizations）。</summary>
public sealed class SqliteLauncherCustomizationRepository : ILauncherCustomizationRepository
{
    private readonly AppDatabase _db;

    public SqliteLauncherCustomizationRepository(string dataDirectory) : this(new AppDatabase(dataDirectory)) { }

    public SqliteLauncherCustomizationRepository(AppDatabase database)
    {
        _db = database ?? throw new ArgumentNullException(nameof(database));
        _db.EnsureCreated();
    }

    public string StorageKey => _db.DatabasePath + ":customizations";

    public async Task<bool> HasDataAsync(CancellationToken ct = default)
    {
        try
        {
            await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM launcher_customizations);";
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return Convert.ToInt64(value) != 0;
        }
        catch (SqliteException ex) { throw SqliteStoreSupport.MapRead(ex); }
    }

    public async Task<IReadOnlyList<LauncherCustomization>> LoadAllAsync(CancellationToken ct = default)
    {
        try
        {
            await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
            var entries = new List<LauncherCustomization>();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT is_manual, entry_id, launch_count, display_name, has_category_override, category,
                       icon_path, arguments, working_directory, run_as_administrator, color, hotkey, notes,
                       launch_mode, keep_console_window_open
                FROM launcher_customizations ORDER BY sort_order;
                """;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var category = SqliteStoreSupport.NullableString(reader, "category");
                entries.Add(new LauncherCustomization
                {
                    EntryId = SqliteStoreSupport.RequiredString(reader, "entry_id"),
                    IsManual = SqliteStoreSupport.RequiredBool(reader, "is_manual"),
                    DisplayName = SqliteStoreSupport.NullableString(reader, "display_name"),
                    HasCategoryOverride = SqliteStoreSupport.RequiredBool(reader, "has_category_override"),
                    Category = category is null ? null : new CategoryId(category),
                    LaunchCount = SqliteStoreSupport.RequiredInt64(reader, "launch_count"),
                    Options = new LauncherEntryOptions
                    {
                        IconPath = SqliteStoreSupport.NullableString(reader, "icon_path"),
                        Arguments = SqliteStoreSupport.NullableString(reader, "arguments") ?? string.Empty,
                        WorkingDirectory = SqliteStoreSupport.NullableString(reader, "working_directory"),
                        RunAsAdministrator = SqliteStoreSupport.RequiredBool(reader, "run_as_administrator"),
                        Color = SqliteStoreSupport.NullableString(reader, "color"),
                        Hotkey = SqliteStoreSupport.NullableString(reader, "hotkey"),
                        Notes = SqliteStoreSupport.NullableString(reader, "notes") ?? string.Empty,
                        LaunchMode = SqliteStoreSupport.ReadEnum<LaunchMode>(reader, "launch_mode"),
                        KeepConsoleWindowOpen = SqliteStoreSupport.RequiredBool(reader, "keep_console_window_open"),
                    },
                });
            }
            return entries;
        }
        catch (SqliteException ex) { throw SqliteStoreSupport.MapRead(ex); }
    }

    public async Task SaveAllAsync(IReadOnlyList<LauncherCustomization> entries, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        try
        {
            SqliteStoreSupport.Execute(connection, transaction, "DELETE FROM launcher_customizations;");
            var order = 0;
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry is null) throw new AppStoreException(AppStoreErrorCodes.InvalidRecord);
                var options = entry.Options ?? new LauncherEntryOptions();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO launcher_customizations
                        (is_manual, entry_id, launch_count, display_name, has_category_override, category,
                         icon_path, arguments, working_directory, run_as_administrator, color, hotkey, notes,
                         launch_mode, keep_console_window_open, sort_order)
                    VALUES
                        ($is_manual, $entry_id, $launch_count, $display_name, $has_category_override, $category,
                         $icon_path, $arguments, $working_directory, $run_as_administrator, $color, $hotkey, $notes,
                         $launch_mode, $keep_console_window_open, $sort_order);
                    """;
                SqliteStoreSupport.AddParameter(command, "$is_manual", entry.IsManual ? 1 : 0);
                SqliteStoreSupport.AddParameter(command, "$entry_id", entry.EntryId);
                SqliteStoreSupport.AddParameter(command, "$launch_count", entry.LaunchCount);
                SqliteStoreSupport.AddParameter(command, "$display_name", entry.DisplayName);
                SqliteStoreSupport.AddParameter(command, "$has_category_override", entry.HasCategoryOverride ? 1 : 0);
                SqliteStoreSupport.AddParameter(command, "$category", entry.Category?.Value);
                SqliteStoreSupport.AddParameter(command, "$icon_path", options.IconPath);
                SqliteStoreSupport.AddParameter(command, "$arguments", options.Arguments ?? string.Empty);
                SqliteStoreSupport.AddParameter(command, "$working_directory", options.WorkingDirectory);
                SqliteStoreSupport.AddParameter(command, "$run_as_administrator", options.RunAsAdministrator ? 1 : 0);
                SqliteStoreSupport.AddParameter(command, "$color", options.Color);
                SqliteStoreSupport.AddParameter(command, "$hotkey", options.Hotkey);
                SqliteStoreSupport.AddParameter(command, "$notes", options.Notes ?? string.Empty);
                SqliteStoreSupport.AddParameter(command, "$launch_mode", SqliteStoreSupport.EnumToInt(options.LaunchMode));
                SqliteStoreSupport.AddParameter(command, "$keep_console_window_open", options.KeepConsoleWindowOpen ? 1 : 0);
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
