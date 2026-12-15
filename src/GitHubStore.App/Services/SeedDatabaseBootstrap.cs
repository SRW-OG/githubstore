namespace GitHubStore.App.Services;

/// <summary>
/// 首次启动采用安装包内置的种子数据库（含软件目录），避免新装用户必须联网同步一次。
/// 只在用户数据目录尚无 githubstore.db、且没有任何旧版用户数据时复制：
/// 这样全新安装可直接用种子库；从旧版本升级时让迁移流程完整读取旧 JSON（含
/// github-catalog.json 里的手动仓库/删除记录），绝不因种子库抢先而丢配置。
/// </summary>
public static class SeedDatabaseBootstrap
{
    public const string DatabaseFileName = "githubstore.db";

    /// <summary>旧版本用户数据的标志文件/目录；存在任意一项就说明需要走迁移而不是种子库。</summary>
    private static readonly string[] LegacyDataFiles =
    [
        "settings.json", "managed-apps.json", "manual-launcher.json", "launcher-customizations.json",
        "github-catalog.json", "github-api-cache.json", "download-queue.json",
    ];

    /// <summary>返回是否复制了种子数据库。</summary>
    public static bool AdoptIfNeeded(string dataDirectory, string? applicationDirectory = null)
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
            var fullDataDirectory = Path.GetFullPath(dataDirectory);
            var target = Path.Combine(fullDataDirectory, DatabaseFileName);
            if (File.Exists(target)) return false;
            // 旧版本升级：先让迁移读取全部旧 JSON（目录、启动器、设置、队列、AI 缓存）。
            if (HasLegacyUserData(fullDataDirectory)) return false;
            var seed = Path.Combine(applicationDirectory ?? AppContext.BaseDirectory, "seed", DatabaseFileName);
            if (!File.Exists(seed)) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(seed, target, overwrite: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 采用种子失败不阻止启动；应用会按正常流程在数据目录创建数据库。
            return false;
        }
    }

    private static bool HasLegacyUserData(string dataDirectory) =>
        LegacyDataFiles.Any(name => File.Exists(Path.Combine(dataDirectory, name)))
        || Directory.Exists(Path.Combine(dataDirectory, "ai-cache"));
}
