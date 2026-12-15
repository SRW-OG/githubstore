using System.Globalization;
using GitHubStore.Core.Abstractions;
using Microsoft.Data.Sqlite;
using Version = GitHubStore.Core.Abstractions.Version;

namespace GitHubStore.Persistence;

/// <summary>
/// 安装回执的 SQLite 实现。表结构完全规范化：应用身份、来源绑定、版本与版本段、指纹、
/// 回执本体、快捷方式分别落表。写入以单个事务整体替换，读取时按 sort_order 还原插入顺序。
/// </summary>
public sealed class SqliteInstallReceiptStore : IInstallReceiptStore
{
    private readonly AppDatabase _db;

    public SqliteInstallReceiptStore(string dataDirectory) : this(new AppDatabase(dataDirectory)) { }

    public SqliteInstallReceiptStore(AppDatabase database)
    {
        _db = database ?? throw new ArgumentNullException(nameof(database));
        _db.EnsureCreated();
    }

    public string StorageKey => _db.DatabasePath + ":receipts";

    public async Task<bool> HasDataAsync(CancellationToken ct = default)
    {
        try
        {
            await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM install_receipts);";
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0;
        }
        catch (SqliteException ex) { throw SqliteStoreSupport.MapRead(ex); }
    }

    public async Task<IReadOnlyList<ManagedAppEntry>> LoadAllAsync(CancellationToken ct = default)
    {
        try
        {
            await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
            var versionParts = await LoadVersionPartsAsync(connection, ct).ConfigureAwait(false);
            var shortcuts = await LoadShortcutsAsync(connection, ct).ConfigureAwait(false);

            var entries = new List<ManagedAppEntry>();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT r.install_id, r.display_name, r.release_key, r.origin, r.channel, r.strategy, r.installer,
                       r.display_version, r.target_dir, r.exe_path, r.uninstall_string, r.quiet_uninstall_string,
                       r.registry_key, r.product_code, r.msix_package_family_name, r.winget_id, r.trust_level,
                       r.installed_at, r.updated_at, r.state, r.version_id,
                       i.source_id AS id_source_id, i.package_id AS id_package_id,
                       b.source_id AS b_source_id, b.source_entry_url, b.source_revision, b.package_id AS b_package_id,
                       b.installer_id, b.artifact_url, b.artifact_sha256, b.winget_package_id, b.winget_version,
                       v.raw AS version_raw, v.scheme AS version_scheme, v.pre AS version_pre,
                       f.asset_sha256, f.publisher, f.product_name, f.marker,
                       fi.source_id AS fp_source_id, fi.package_id AS fp_package_id
                FROM install_receipts r
                JOIN app_identities i ON i.id = r.app_identity_id
                JOIN app_source_bindings b ON b.id = r.source_binding_id
                JOIN app_versions v ON v.id = r.version_id
                LEFT JOIN app_fingerprints f ON f.id = r.fingerprint_id
                LEFT JOIN app_identities fi ON fi.id = f.app_identity_id
                ORDER BY r.sort_order;
                """;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var installId = SqliteStoreSupport.RequiredString(reader, "install_id");
                var versionId = SqliteStoreSupport.RequiredInt64(reader, "version_id");
                var parts = versionParts.TryGetValue(versionId, out var rawParts) ? rawParts : Array.Empty<long>();

                var appId = new AppId(
                    new SourceInstanceId(Guid.Parse(SqliteStoreSupport.RequiredString(reader, "id_source_id"))),
                    new PackageId(SqliteStoreSupport.RequiredString(reader, "id_package_id")));

                var source = new SourceBinding
                {
                    SourceId = new SourceInstanceId(Guid.Parse(SqliteStoreSupport.RequiredString(reader, "b_source_id"))),
                    SourceEntryUrl = new Uri(SqliteStoreSupport.RequiredString(reader, "source_entry_url"), UriKind.Absolute),
                    SourceRevision = SqliteStoreSupport.RequiredInt64(reader, "source_revision"),
                    PackageId = new PackageId(SqliteStoreSupport.RequiredString(reader, "b_package_id")),
                    InstallerId = SqliteStoreSupport.RequiredString(reader, "installer_id"),
                    ArtifactUrl = SqliteStoreSupport.NullableString(reader, "artifact_url") is { } artifactUrl
                        ? new Uri(artifactUrl, UriKind.Absolute) : null,
                    ArtifactSha256 = SqliteStoreSupport.NullableString(reader, "artifact_sha256"),
                    WingetPackageId = SqliteStoreSupport.NullableString(reader, "winget_package_id"),
                    WingetVersion = SqliteStoreSupport.NullableString(reader, "winget_version"),
                };

                var version = new Version
                {
                    Raw = SqliteStoreSupport.RequiredString(reader, "version_raw"),
                    Scheme = SqliteStoreSupport.ReadEnum<VersionScheme>(reader, "version_scheme"),
                    Parts = parts,
                    Pre = SqliteStoreSupport.NullableString(reader, "version_pre"),
                };

                var fingerprintSource = SqliteStoreSupport.NullableString(reader, "fp_source_id");
                var fingerprintPackage = SqliteStoreSupport.NullableString(reader, "fp_package_id");
                var fingerprint = new Fingerprint
                {
                    AssetSha256 = SqliteStoreSupport.NullableString(reader, "asset_sha256"),
                    Publisher = SqliteStoreSupport.NullableString(reader, "publisher"),
                    ProductName = SqliteStoreSupport.NullableString(reader, "product_name"),
                    AppId = fingerprintSource is not null && fingerprintPackage is not null
                        ? new AppId(new SourceInstanceId(Guid.Parse(fingerprintSource)), new PackageId(fingerprintPackage))
                        : null,
                    Marker = SqliteStoreSupport.NullableString(reader, "marker"),
                };

                var record = new InstallRecord
                {
                    InstallId = installId,
                    AppId = appId,
                    Source = source,
                    ReleaseKey = SqliteStoreSupport.RequiredString(reader, "release_key"),
                    Origin = SqliteStoreSupport.ReadEnum<Origin>(reader, "origin"),
                    Channel = SqliteStoreSupport.ReadEnum<Channel>(reader, "channel"),
                    Strategy = SqliteStoreSupport.ReadEnum<Strategy>(reader, "strategy"),
                    Installer = SqliteStoreSupport.ReadEnum<InstallerKind>(reader, "installer"),
                    Version = version,
                    DisplayVersion = SqliteStoreSupport.NullableString(reader, "display_version"),
                    TargetDir = SqliteStoreSupport.RequiredString(reader, "target_dir"),
                    ExePath = SqliteStoreSupport.RequiredString(reader, "exe_path"),
                    UninstallString = SqliteStoreSupport.NullableString(reader, "uninstall_string"),
                    QuietUninstallString = SqliteStoreSupport.NullableString(reader, "quiet_uninstall_string"),
                    RegistryKey = SqliteStoreSupport.NullableString(reader, "registry_key"),
                    ProductCode = SqliteStoreSupport.NullableString(reader, "product_code"),
                    MsixPackageFamilyName = SqliteStoreSupport.NullableString(reader, "msix_package_family_name"),
                    WingetId = SqliteStoreSupport.NullableString(reader, "winget_id"),
                    Fingerprint = fingerprint,
                    TrustLevel = SqliteStoreSupport.ReadEnum<TrustLevel>(reader, "trust_level"),
                    Shortcuts = shortcuts.TryGetValue(installId, out var entryShortcuts) ? entryShortcuts : Array.Empty<string>(),
                    InstalledAt = SqliteStoreSupport.ReadTimestamp(reader, "installed_at"),
                    UpdatedAt = SqliteStoreSupport.ReadTimestamp(reader, "updated_at"),
                    State = SqliteStoreSupport.ReadEnum<InstallState>(reader, "state"),
                };

                entries.Add(new ManagedAppEntry(SqliteStoreSupport.RequiredString(reader, "display_name"), record));
            }

            return entries;
        }
        catch (SqliteException ex) { throw SqliteStoreSupport.MapRead(ex); }
    }

    public async Task SaveAllAsync(IReadOnlyList<ManagedAppEntry> entries, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        await using var connection = await _db.OpenAsync(ct).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        try
        {
            SqliteStoreSupport.Execute(connection, transaction,
                "DELETE FROM install_receipt_shortcuts;" +
                "DELETE FROM install_receipts;" +
                "DELETE FROM app_fingerprints;" +
                "DELETE FROM app_version_parts;" +
                "DELETE FROM app_versions;" +
                "DELETE FROM app_source_bindings;" +
                "DELETE FROM app_identities;");

            var identities = new Dictionary<string, long>(StringComparer.Ordinal);
            var order = 0;
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry?.Installation is null) throw new AppStoreException(AppStoreErrorCodes.InvalidRecord);
                var installation = entry.Installation;

                var identityId = GetOrCreateIdentity(connection, transaction, installation.AppId, identities);
                var bindingId = InsertBinding(connection, transaction, installation.Source);
                var versionId = InsertVersion(connection, transaction, installation.Version);
                var fingerprintId = InsertFingerprint(connection, transaction, installation.Fingerprint, identities);
                InsertReceipt(connection, transaction, entry.DisplayName, installation, identityId, bindingId, versionId, fingerprintId, order);
                InsertShortcuts(connection, transaction, installation.InstallId, installation.Shortcuts);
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

    private static async Task<Dictionary<long, long[]>> LoadVersionPartsAsync(SqliteConnection connection, CancellationToken ct)
    {
        var map = new Dictionary<long, List<long>>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT version_id, value FROM app_version_parts ORDER BY version_id, ordinal;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var versionId = reader.GetInt64(0);
            if (!map.TryGetValue(versionId, out var list)) { list = new List<long>(); map[versionId] = list; }
            list.Add(reader.GetInt64(1));
        }
        var result = new Dictionary<long, long[]>(map.Count);
        foreach (var pair in map) result[pair.Key] = pair.Value.ToArray();
        return result;
    }

    private static async Task<Dictionary<string, string[]>> LoadShortcutsAsync(SqliteConnection connection, CancellationToken ct)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT install_id, path FROM install_receipt_shortcuts ORDER BY install_id, ordinal;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var installId = reader.GetString(0);
            if (!map.TryGetValue(installId, out var list)) { list = new List<string>(); map[installId] = list; }
            list.Add(reader.GetString(1));
        }
        var result = new Dictionary<string, string[]>(map.Count, StringComparer.Ordinal);
        foreach (var pair in map) result[pair.Key] = pair.Value.ToArray();
        return result;
    }

    private static long GetOrCreateIdentity(SqliteConnection connection, SqliteTransaction transaction,
        AppId appId, Dictionary<string, long> cache)
    {
        var sourceId = appId.SourceId.Value.ToString("N");
        var packageId = appId.PackageId.Value;
        var key = sourceId + "\n" + packageId;
        if (cache.TryGetValue(key, out var existing)) return existing;

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO app_identities (source_id, package_id) VALUES ($source, $package);";
        SqliteStoreSupport.AddParameter(command, "$source", sourceId);
        SqliteStoreSupport.AddParameter(command, "$package", packageId);
        command.ExecuteNonQuery();
        var id = SqliteStoreSupport.LastInsertRowId(connection, transaction);
        cache[key] = id;
        return id;
    }

    private static long InsertBinding(SqliteConnection connection, SqliteTransaction transaction, SourceBinding source)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO app_source_bindings
                (source_id, source_entry_url, source_revision, package_id, installer_id,
                 artifact_url, artifact_sha256, winget_package_id, winget_version)
            VALUES ($source_id, $entry_url, $revision, $package_id, $installer_id,
                    $artifact_url, $artifact_sha256, $winget_package_id, $winget_version);
            """;
        SqliteStoreSupport.AddParameter(command, "$source_id", source.SourceId.Value.ToString("N"));
        SqliteStoreSupport.AddParameter(command, "$entry_url", source.SourceEntryUrl.AbsoluteUri);
        SqliteStoreSupport.AddParameter(command, "$revision", source.SourceRevision);
        SqliteStoreSupport.AddParameter(command, "$package_id", source.PackageId.Value);
        SqliteStoreSupport.AddParameter(command, "$installer_id", source.InstallerId);
        SqliteStoreSupport.AddParameter(command, "$artifact_url", source.ArtifactUrl?.AbsoluteUri);
        SqliteStoreSupport.AddParameter(command, "$artifact_sha256", source.ArtifactSha256);
        SqliteStoreSupport.AddParameter(command, "$winget_package_id", source.WingetPackageId);
        SqliteStoreSupport.AddParameter(command, "$winget_version", source.WingetVersion);
        command.ExecuteNonQuery();
        return SqliteStoreSupport.LastInsertRowId(connection, transaction);
    }

    private static long InsertVersion(SqliteConnection connection, SqliteTransaction transaction, Version version)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO app_versions (raw, scheme, pre) VALUES ($raw, $scheme, $pre);";
        SqliteStoreSupport.AddParameter(command, "$raw", version.Raw);
        SqliteStoreSupport.AddParameter(command, "$scheme", SqliteStoreSupport.EnumToInt(version.Scheme));
        SqliteStoreSupport.AddParameter(command, "$pre", version.Pre);
        command.ExecuteNonQuery();
        var versionId = SqliteStoreSupport.LastInsertRowId(connection, transaction);

        var parts = version.Parts ?? Array.Empty<long>();
        for (var i = 0; i < parts.Count; i++)
        {
            using var part = connection.CreateCommand();
            part.Transaction = transaction;
            part.CommandText = "INSERT INTO app_version_parts (version_id, ordinal, value) VALUES ($version, $ordinal, $value);";
            SqliteStoreSupport.AddParameter(part, "$version", versionId);
            SqliteStoreSupport.AddParameter(part, "$ordinal", i);
            SqliteStoreSupport.AddParameter(part, "$value", parts[i]);
            part.ExecuteNonQuery();
        }
        return versionId;
    }

    private static long InsertFingerprint(SqliteConnection connection, SqliteTransaction transaction,
        Fingerprint? fingerprint, Dictionary<string, long> identities)
    {
        var value = fingerprint ?? new Fingerprint();
        long? identityId = value.AppId is { } appId ? GetOrCreateIdentity(connection, transaction, appId, identities) : null;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO app_fingerprints (asset_sha256, publisher, product_name, app_identity_id, marker)
            VALUES ($asset, $publisher, $product, $identity, $marker);
            """;
        SqliteStoreSupport.AddParameter(command, "$asset", value.AssetSha256);
        SqliteStoreSupport.AddParameter(command, "$publisher", value.Publisher);
        SqliteStoreSupport.AddParameter(command, "$product", value.ProductName);
        SqliteStoreSupport.AddParameter(command, "$identity", identityId);
        SqliteStoreSupport.AddParameter(command, "$marker", value.Marker);
        command.ExecuteNonQuery();
        return SqliteStoreSupport.LastInsertRowId(connection, transaction);
    }

    private static void InsertReceipt(SqliteConnection connection, SqliteTransaction transaction, string displayName,
        InstallRecord installation, long identityId, long bindingId, long versionId, long fingerprintId, int sortOrder)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO install_receipts
                (install_id, app_identity_id, source_binding_id, version_id, fingerprint_id, display_name,
                 release_key, origin, channel, strategy, installer, display_version, target_dir, exe_path,
                 uninstall_string, quiet_uninstall_string, registry_key, product_code, msix_package_family_name,
                 winget_id, trust_level, state, installed_at, updated_at, sort_order)
            VALUES
                ($install_id, $identity, $binding, $version, $fingerprint, $display_name,
                 $release_key, $origin, $channel, $strategy, $installer, $display_version, $target_dir, $exe_path,
                 $uninstall, $quiet_uninstall, $registry_key, $product_code, $msix_package_family_name,
                 $winget_id, $trust_level, $state, $installed_at, $updated_at, $sort_order);
            """;
        SqliteStoreSupport.AddParameter(command, "$install_id", installation.InstallId);
        SqliteStoreSupport.AddParameter(command, "$identity", identityId);
        SqliteStoreSupport.AddParameter(command, "$binding", bindingId);
        SqliteStoreSupport.AddParameter(command, "$version", versionId);
        SqliteStoreSupport.AddParameter(command, "$fingerprint", fingerprintId);
        SqliteStoreSupport.AddParameter(command, "$display_name", displayName);
        SqliteStoreSupport.AddParameter(command, "$release_key", installation.ReleaseKey);
        SqliteStoreSupport.AddParameter(command, "$origin", SqliteStoreSupport.EnumToInt(installation.Origin));
        SqliteStoreSupport.AddParameter(command, "$channel", SqliteStoreSupport.EnumToInt(installation.Channel));
        SqliteStoreSupport.AddParameter(command, "$strategy", SqliteStoreSupport.EnumToInt(installation.Strategy));
        SqliteStoreSupport.AddParameter(command, "$installer", SqliteStoreSupport.EnumToInt(installation.Installer));
        SqliteStoreSupport.AddParameter(command, "$display_version", installation.DisplayVersion);
        SqliteStoreSupport.AddParameter(command, "$target_dir", installation.TargetDir);
        SqliteStoreSupport.AddParameter(command, "$exe_path", installation.ExePath);
        SqliteStoreSupport.AddParameter(command, "$uninstall", installation.UninstallString);
        SqliteStoreSupport.AddParameter(command, "$quiet_uninstall", installation.QuietUninstallString);
        SqliteStoreSupport.AddParameter(command, "$registry_key", installation.RegistryKey);
        SqliteStoreSupport.AddParameter(command, "$product_code", installation.ProductCode);
        SqliteStoreSupport.AddParameter(command, "$msix_package_family_name", installation.MsixPackageFamilyName);
        SqliteStoreSupport.AddParameter(command, "$winget_id", installation.WingetId);
        SqliteStoreSupport.AddParameter(command, "$trust_level", SqliteStoreSupport.EnumToInt(installation.TrustLevel));
        SqliteStoreSupport.AddParameter(command, "$state", SqliteStoreSupport.EnumToInt(installation.State));
        SqliteStoreSupport.AddParameter(command, "$installed_at", SqliteStoreSupport.FormatTimestamp(installation.InstalledAt));
        SqliteStoreSupport.AddParameter(command, "$updated_at", SqliteStoreSupport.FormatTimestamp(installation.UpdatedAt));
        SqliteStoreSupport.AddParameter(command, "$sort_order", sortOrder);
        command.ExecuteNonQuery();
    }

    private static void InsertShortcuts(SqliteConnection connection, SqliteTransaction transaction,
        string installId, IReadOnlyList<string>? shortcuts)
    {
        if (shortcuts is null) return;
        for (var i = 0; i < shortcuts.Count; i++)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO install_receipt_shortcuts (install_id, ordinal, path) VALUES ($install, $ordinal, $path);";
            SqliteStoreSupport.AddParameter(command, "$install", installId);
            SqliteStoreSupport.AddParameter(command, "$ordinal", i);
            SqliteStoreSupport.AddParameter(command, "$path", shortcuts[i]);
            command.ExecuteNonQuery();
        }
    }
}
