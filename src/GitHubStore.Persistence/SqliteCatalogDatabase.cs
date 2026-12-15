using System.Globalization;
using System.Text.Json;
using GitHubStore.Core.Abstractions;
using Microsoft.Data.Sqlite;

namespace GitHubStore.Persistence;

/// <summary>
/// 软件目录缓存的 SQLite 实现。目录按“一条应用一行”保存，另存集合成员、library ETag、
/// API 元数据缓存与版本探测结果。写入用单事务整体替换，读取按 sort_order 还原。
/// </summary>
public sealed class SqliteCatalogDatabase : ICatalogDatabase
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly AppDatabase _db;

    public SqliteCatalogDatabase(string dataDirectory) : this(new AppDatabase(dataDirectory)) { }

    public SqliteCatalogDatabase(AppDatabase database)
    {
        _db = database ?? throw new ArgumentNullException(nameof(database));
        _db.EnsureCreated();
    }

    public async Task<CatalogCacheSnapshot?> LoadSnapshotAsync(CancellationToken ct = default)
    {
        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);

        List<string> suppressed;
        List<string>? library = null;
        List<string> manual;
        string? libraryEtag;
        DateTimeOffset? libraryLastModified;
        await using (var state = connection.CreateCommand())
        {
            state.CommandText = """
                SELECT suppressed_json, library_json, manual_json, library_etag, library_last_modified
                FROM catalog_state WHERE id = 1;
                """;
            await using var reader = await state.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
            suppressed = DeserializeKeys(ReadNullable(reader, 0)) ?? [];
            library = DeserializeKeys(ReadNullable(reader, 1));
            manual = DeserializeKeys(ReadNullable(reader, 2)) ?? [];
            libraryEtag = ReadNullable(reader, 3);
            libraryLastModified = ReadNullable(reader, 4) is { } last
                ? DateTimeOffset.Parse(last, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : null;
        }

        var entries = new List<AppDetail>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT payload_json FROM catalog_apps ORDER BY sort_order;";
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var payload = reader.GetString(0);
                var detail = JsonSerializer.Deserialize<AppDetail>(payload, Json);
                if (detail is not null) entries.Add(detail);
            }
        }

        return new CatalogCacheSnapshot
        {
            Entries = entries,
            SuppressedRepositoryKeys = suppressed,
            LibraryRepositoryKeys = library,
            ManualRepositoryKeys = manual,
            LibraryETag = libraryEtag,
            LibraryLastModified = libraryLastModified,
        };
    }

    public async Task SaveSnapshotAsync(CatalogCacheSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        try
        {
            SqliteStoreSupport.Execute(connection, transaction, "DELETE FROM catalog_apps; DELETE FROM catalog_state;");

            var order = 0;
            foreach (var entry in snapshot.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry?.App is null) throw new AppStoreException(AppStoreErrorCodes.InvalidRecord);
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO catalog_apps
                        (repository_key, app_id_source, app_id_package, display_name, primary_category,
                         fetched_at, stale, sort_order, payload_json)
                    VALUES ($key, $source, $package, $name, $category, $fetched, $stale, $order, $payload);
                    """;
                SqliteStoreSupport.AddParameter(command, "$key", RepositoryKey(entry.App));
                SqliteStoreSupport.AddParameter(command, "$source", entry.App.Id.SourceId.Value.ToString("N"));
                SqliteStoreSupport.AddParameter(command, "$package", entry.App.Id.PackageId.Value);
                SqliteStoreSupport.AddParameter(command, "$name", entry.App.DisplayName);
                SqliteStoreSupport.AddParameter(command, "$category", entry.App.PrimaryCategory.Value);
                SqliteStoreSupport.AddParameter(command, "$fetched", SqliteStoreSupport.FormatTimestamp(entry.App.FetchedAt));
                SqliteStoreSupport.AddParameter(command, "$stale", entry.App.Stale ? 1 : 0);
                SqliteStoreSupport.AddParameter(command, "$order", order);
                SqliteStoreSupport.AddParameter(command, "$payload", JsonSerializer.Serialize(entry, Json));
                command.ExecuteNonQuery();
                order++;
            }

            using (var state = connection.CreateCommand())
            {
                state.Transaction = transaction;
                state.CommandText = """
                    INSERT INTO catalog_state
                        (id, suppressed_json, library_json, manual_json, library_etag, library_last_modified)
                    VALUES (1, $suppressed, $library, $manual, $etag, $lastModified);
                    """;
                SqliteStoreSupport.AddParameter(state, "$suppressed", JsonSerializer.Serialize(snapshot.SuppressedRepositoryKeys, Json));
                SqliteStoreSupport.AddParameter(state, "$library",
                    snapshot.LibraryRepositoryKeys is null ? null : JsonSerializer.Serialize(snapshot.LibraryRepositoryKeys, Json));
                SqliteStoreSupport.AddParameter(state, "$manual", JsonSerializer.Serialize(snapshot.ManualRepositoryKeys, Json));
                SqliteStoreSupport.AddParameter(state, "$etag", snapshot.LibraryETag);
                SqliteStoreSupport.AddParameter(state, "$lastModified",
                    snapshot.LibraryLastModified is { } last ? SqliteStoreSupport.FormatTimestamp(last) : null);
                state.ExecuteNonQuery();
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

    public async Task<IReadOnlyList<CatalogApiCacheEntry>> LoadApiCacheAsync(CancellationToken ct = default)
    {
        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
        var entries = new List<CatalogApiCacheEntry>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT path, etag, body, fetched_at FROM catalog_api_cache;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            entries.Add(new CatalogApiCacheEntry(
                reader.GetString(0), ReadNullable(reader, 1), reader.GetString(2),
                DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }
        return entries;
    }

    public async Task ReplaceApiCacheAsync(IReadOnlyList<CatalogApiCacheEntry> entries, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        try
        {
            SqliteStoreSupport.Execute(connection, transaction, "DELETE FROM catalog_api_cache;");
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO catalog_api_cache (path, etag, body, fetched_at)
                    VALUES ($path, $etag, $body, $fetched);
                    """;
                SqliteStoreSupport.AddParameter(command, "$path", entry.Path);
                SqliteStoreSupport.AddParameter(command, "$etag", entry.ETag);
                SqliteStoreSupport.AddParameter(command, "$body", entry.Body);
                SqliteStoreSupport.AddParameter(command, "$fetched", SqliteStoreSupport.FormatTimestamp(entry.FetchedAt));
                command.ExecuteNonQuery();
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

    public async Task<LatestVersionInfo?> GetLatestVersionAsync(string repositoryKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repositoryKey)) return null;
        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT latest_tag, latest_version, checked_at, source FROM catalog_probe WHERE repository_key = $key;";
        SqliteStoreSupport.AddParameter(command, "$key", repositoryKey.ToLowerInvariant());
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
        return new LatestVersionInfo(
            repositoryKey.ToLowerInvariant(), ReadNullable(reader, 0), ReadNullable(reader, 1),
            DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            reader.GetString(3));
    }

    public async Task SaveLatestVersionAsync(LatestVersionInfo info, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO catalog_probe (repository_key, latest_tag, latest_version, checked_at, source)
            VALUES ($key, $tag, $version, $checked, $source)
            ON CONFLICT(repository_key) DO UPDATE SET
                latest_tag = excluded.latest_tag, latest_version = excluded.latest_version,
                checked_at = excluded.checked_at, source = excluded.source;
            """;
        SqliteStoreSupport.AddParameter(command, "$key", info.RepositoryKey.ToLowerInvariant());
        SqliteStoreSupport.AddParameter(command, "$tag", info.LatestTag);
        SqliteStoreSupport.AddParameter(command, "$version", info.LatestVersion);
        SqliteStoreSupport.AddParameter(command, "$checked", SqliteStoreSupport.FormatTimestamp(info.CheckedAt));
        SqliteStoreSupport.AddParameter(command, "$source", info.Source);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string RepositoryKey(App app) => $"{app.Owner}/{app.Repo}".ToLowerInvariant();

    private static string? ReadNullable(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static List<string>? DeserializeKeys(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<List<string>>(json, Json);
}
