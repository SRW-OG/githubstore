namespace GitHubStore.Core.Abstractions;

/// <summary>
/// 一条受管安装登记：显示名 + 安装回执。等价于旧 <c>managed-apps.json</c> 里的一条 <c>Entry</c>。
/// 显示名属于启动器展示数据，不属于回执本身，因此与回执分开保存、一起读出。
/// </summary>
public sealed record ManagedAppEntry(string DisplayName, InstallRecord Installation);

/// <summary>
/// 一条手动启动入口的持久化记录。等价于旧 <c>manual-launcher.json</c> 里的一条记录。
/// <see cref="Arguments"/> 为 <c>null</c> 表示沿用旧版自定义参数，空字符串表示显式清空。
/// </summary>
public sealed record ManualEntryRecord(
    string Id, string DisplayName, string Path, CategoryId? Category,
    DateTimeOffset AddedAt, string? Arguments);

/// <summary>
/// 应用数据存储层的错误码（不含前缀）。各 Launcher 负责把它映射成各自对外的
/// <see cref="LauncherException"/> 错误码，保持既有界面提示不变。
/// </summary>
public static class AppStoreErrorCodes
{
    public const string DuplicateInstallId = "duplicate_install_id";
    public const string DuplicateApp = "duplicate_app";
    public const string DuplicateTarget = "duplicate_target";
    public const string DuplicatePath = "duplicate_path";
    public const string TooManyEntries = "too_many_entries";
    public const string InvalidRecord = "invalid_record";
    public const string Corrupt = "corrupt";
    public const string AccessDenied = "access_denied";
    public const string ReadFailed = "read_failed";
    public const string WriteFailed = "write_failed";
    public const string Busy = "busy";
}

/// <summary>存储层抛出的领域无关错误，携带 <see cref="AppStoreErrorCodes"/> 中的代码。</summary>
public sealed class AppStoreException(string code, Exception? inner = null) : Exception(code, inner)
{
    public string Code { get; } = code;
}

/// <summary>
/// 安装回执存储。读取整份登记集合、整体原子替换写入。
/// 集合规模有上限（几百条），整体替换让上层保留“读改写全部在内存里完成、写入不可分割”的语义；
/// 具体表结构（规范化）由实现决定。实现负责并发与事务，异常用 <see cref="AppStoreException"/>。
/// </summary>
public interface IInstallReceiptStore
{
    /// <summary>用于在同一进程内对同一存储串行化的稳定键（通常是数据库文件路径）。</summary>
    string StorageKey { get; }

    /// <summary>是否已经存在至少一条登记（用于判断是否需要从旧 JSON 迁移）。</summary>
    Task<bool> HasDataAsync(CancellationToken ct = default);

    Task<IReadOnlyList<ManagedAppEntry>> LoadAllAsync(CancellationToken ct = default);

    /// <summary>以单个事务整体替换全部登记；<paramref name="entries"/> 为空即清空。</summary>
    Task SaveAllAsync(IReadOnlyList<ManagedAppEntry> entries, CancellationToken ct = default);
}

/// <summary>手动入口存储，语义同 <see cref="IInstallReceiptStore"/>。</summary>
public interface IManualEntryStore
{
    string StorageKey { get; }
    Task<bool> HasDataAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ManualEntryRecord>> LoadAllAsync(CancellationToken ct = default);
    Task SaveAllAsync(IReadOnlyList<ManualEntryRecord> entries, CancellationToken ct = default);
}

/// <summary>启动器自定义（计数/显示覆盖/启动选项）存储，语义同 <see cref="IInstallReceiptStore"/>。</summary>
public interface ILauncherCustomizationRepository
{
    string StorageKey { get; }
    Task<bool> HasDataAsync(CancellationToken ct = default);
    Task<IReadOnlyList<LauncherCustomization>> LoadAllAsync(CancellationToken ct = default);
    Task SaveAllAsync(IReadOnlyList<LauncherCustomization> entries, CancellationToken ct = default);
}
