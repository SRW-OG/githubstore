using Microsoft.Data.Sqlite;

namespace GitHubStore.Persistence;

/// <summary>
/// 单个 SQLite 数据库文件的连接与建表入口。三个启动器数据集合（安装回执、手动入口、
/// 启动器自定义）共用同一个 <c>githubstore.db</c>，彼此通过独立表隔离。
/// </summary>
public sealed class AppDatabase
{
    /// <summary>当前 schema 版本；结构变更时递增，并在 <see cref="EnsureCreated"/> 里写回 user_version。</summary>
    public const int SchemaVersion = 1;

    private readonly string _connectionString;

    public AppDatabase(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var directory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(directory);
        DatabasePath = Path.Combine(directory, "githubstore.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // 不作为长期池化持有文件句柄：应用/测试关闭连接后立即释放，WAL 文件可被清理。
            Pooling = false,
            ForeignKeys = true,
        }.ToString();
    }

    public string DatabasePath { get; }

    /// <summary>打开一个已设置 PRAGMA 的连接。WAL 让读写并发更稳，外键约束由连接串开启。</summary>
    public async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText =
                "PRAGMA journal_mode=WAL;" +
                "PRAGMA foreign_keys=ON;" +
                "PRAGMA busy_timeout=5000;" +
                "PRAGMA synchronous=NORMAL;";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            // 打开/初始化失败（例如数据库文件损坏）时必须释放句柄，否则临时目录无法清理。
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>同步打开连接（仅用于构造期的少量迁移工作）；完成后调用方负责释放。</summary>
    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "PRAGMA journal_mode=WAL;" +
            "PRAGMA foreign_keys=ON;" +
            "PRAGMA busy_timeout=5000;" +
            "PRAGMA synchronous=NORMAL;";
        command.ExecuteNonQuery();
        return connection;
    }

    /// <summary>幂等建表：不存在则创建全部规范化表，并写入 schema 版本。可安全多次调用。</summary>
    public void EnsureCreated()
    {
        try
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA foreign_keys=ON;

            CREATE TABLE IF NOT EXISTS app_identities (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                source_id  TEXT NOT NULL,
                package_id TEXT NOT NULL,
                UNIQUE (source_id, package_id)
            );

            CREATE TABLE IF NOT EXISTS app_source_bindings (
                id                INTEGER PRIMARY KEY AUTOINCREMENT,
                source_id         TEXT NOT NULL,
                source_entry_url  TEXT NOT NULL,
                source_revision   INTEGER NOT NULL,
                package_id        TEXT NOT NULL,
                installer_id      TEXT NOT NULL,
                artifact_url      TEXT,
                artifact_sha256   TEXT,
                winget_package_id TEXT,
                winget_version    TEXT
            );

            CREATE TABLE IF NOT EXISTS app_versions (
                id     INTEGER PRIMARY KEY AUTOINCREMENT,
                raw    TEXT NOT NULL,
                scheme INTEGER NOT NULL,
                pre    TEXT
            );

            CREATE TABLE IF NOT EXISTS app_version_parts (
                version_id INTEGER NOT NULL REFERENCES app_versions(id) ON DELETE CASCADE,
                ordinal    INTEGER NOT NULL,
                value      INTEGER NOT NULL,
                PRIMARY KEY (version_id, ordinal)
            );

            CREATE TABLE IF NOT EXISTS app_fingerprints (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                asset_sha256    TEXT,
                publisher       TEXT,
                product_name    TEXT,
                app_identity_id INTEGER REFERENCES app_identities(id),
                marker          TEXT
            );

            CREATE TABLE IF NOT EXISTS install_receipts (
                install_id               TEXT PRIMARY KEY,
                app_identity_id          INTEGER NOT NULL REFERENCES app_identities(id),
                source_binding_id        INTEGER NOT NULL REFERENCES app_source_bindings(id),
                version_id               INTEGER NOT NULL REFERENCES app_versions(id),
                fingerprint_id           INTEGER REFERENCES app_fingerprints(id),
                display_name             TEXT NOT NULL,
                release_key              TEXT NOT NULL,
                origin                   INTEGER NOT NULL,
                channel                  INTEGER NOT NULL,
                strategy                 INTEGER NOT NULL,
                installer                INTEGER NOT NULL,
                display_version          TEXT,
                target_dir               TEXT NOT NULL,
                exe_path                 TEXT NOT NULL,
                uninstall_string         TEXT,
                quiet_uninstall_string   TEXT,
                registry_key             TEXT,
                product_code             TEXT,
                msix_package_family_name TEXT,
                winget_id                TEXT,
                trust_level              INTEGER NOT NULL,
                state                    INTEGER NOT NULL,
                installed_at             TEXT NOT NULL,
                updated_at               TEXT NOT NULL,
                sort_order               INTEGER NOT NULL,
                UNIQUE (app_identity_id),
                UNIQUE (target_dir COLLATE NOCASE)
            );
            CREATE INDEX IF NOT EXISTS ix_receipts_sort ON install_receipts(sort_order);

            CREATE TABLE IF NOT EXISTS install_receipt_shortcuts (
                install_id TEXT NOT NULL REFERENCES install_receipts(install_id) ON DELETE CASCADE,
                ordinal    INTEGER NOT NULL,
                path       TEXT NOT NULL,
                PRIMARY KEY (install_id, ordinal)
            );

            CREATE TABLE IF NOT EXISTS manual_apps (
                id           TEXT PRIMARY KEY,
                display_name TEXT NOT NULL,
                path         TEXT NOT NULL,
                category     TEXT,
                added_at     TEXT NOT NULL,
                arguments    TEXT,
                sort_order   INTEGER NOT NULL,
                UNIQUE (path COLLATE NOCASE)
            );

            CREATE TABLE IF NOT EXISTS launcher_customizations (
                is_manual                INTEGER NOT NULL,
                entry_id                 TEXT NOT NULL,
                launch_count             INTEGER NOT NULL DEFAULT 0,
                display_name             TEXT,
                has_category_override    INTEGER NOT NULL DEFAULT 0,
                category                 TEXT,
                icon_path                TEXT,
                arguments                TEXT NOT NULL DEFAULT '',
                working_directory        TEXT,
                run_as_administrator     INTEGER NOT NULL DEFAULT 0,
                color                    TEXT,
                hotkey                   TEXT,
                notes                    TEXT NOT NULL DEFAULT '',
                launch_mode              INTEGER NOT NULL DEFAULT 0,
                keep_console_window_open INTEGER NOT NULL DEFAULT 1,
                sort_order               INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (is_manual, entry_id)
            );

            -- 软件目录（原 github-catalog.json）：一条应用一行，payload_json 存完整 AppDetail。
            CREATE TABLE IF NOT EXISTS catalog_apps (
                repository_key   TEXT PRIMARY KEY,
                app_id_source    TEXT NOT NULL,
                app_id_package   TEXT NOT NULL,
                display_name     TEXT NOT NULL,
                primary_category TEXT NOT NULL,
                fetched_at       TEXT NOT NULL,
                stale            INTEGER NOT NULL DEFAULT 0,
                sort_order       INTEGER NOT NULL,
                payload_json     TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_catalog_apps_app ON catalog_apps(app_id_source, app_id_package);

            -- 目录集合状态：suppressed / library / manual 成员键（library_etag / library_last_modified 仅保留可空列以兼容既有库文件）。
            CREATE TABLE IF NOT EXISTS catalog_state (
                id                    INTEGER PRIMARY KEY CHECK (id = 1),
                suppressed_json       TEXT NOT NULL,
                library_json          TEXT,
                manual_json           TEXT NOT NULL,
                library_etag          TEXT,
                library_last_modified TEXT
            );

            -- GitHub API 元数据缓存（原 github-api-cache.json），带 ETag 与抓取时间。
            CREATE TABLE IF NOT EXISTS catalog_api_cache (
                path       TEXT PRIMARY KEY,
                etag       TEXT,
                body       TEXT NOT NULL,
                fetched_at TEXT NOT NULL
            );

            -- 免 API 配额的最新版本探测结果（releases/latest 重定向 / releases.atom）。
            CREATE TABLE IF NOT EXISTS catalog_probe (
                repository_key TEXT PRIMARY KEY,
                latest_tag     TEXT,
                latest_version TEXT,
                checked_at     TEXT NOT NULL,
                source         TEXT NOT NULL
            );

            -- 应用设置（原 settings.json）：保存已完成 DPAPI 保护的 JSON 负载。
            CREATE TABLE IF NOT EXISTS app_settings (
                id           INTEGER PRIMARY KEY CHECK (id = 1),
                payload_json TEXT NOT NULL,
                updated_at   TEXT NOT NULL
            );

            -- 下载队列（原 download-queue.json）：整份严格 JSON 文档单行保存。
            CREATE TABLE IF NOT EXISTS download_queue (
                id           INTEGER PRIMARY KEY CHECK (id = 1),
                payload_json TEXT NOT NULL,
                updated_at   TEXT NOT NULL
            );

            -- AI 缓存（原 ai-cache/ 下的小 JSON 文件）：按键值保存 JSON 负载。
            CREATE TABLE IF NOT EXISTS ai_cache (
                cache_key    TEXT PRIMARY KEY,
                payload_json TEXT NOT NULL,
                updated_at   TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();

        using var version = connection.CreateCommand();
        version.CommandText = $"PRAGMA user_version = {SchemaVersion};";
        version.ExecuteNonQuery();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
        {
            // 数据库文件已损坏：不在构造期抛出，让后续读写按既有“无法读取/无法核对”错误码如实上报。
        }
    }
}
