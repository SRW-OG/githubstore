using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GitHubStore.App.Services.Download;
using GitHubStore.App.Services.Inventory;
using GitHubStore.App.Services.Preferences;
using GitHubStore.Core.Abstractions;
using GitHubStore.Core.Catalog;
using CatalogApp = GitHubStore.Core.Abstractions.App;
using Version = GitHubStore.Core.Abstractions.Version;

namespace GitHubStore.App.Services.Installation;

/// <summary>
/// 便携更新/回滚的阶段。仅供进度展示：阶段名不代表结果，
/// 只有返回结果的 <c>Succeeded</c>/<c>ErrorCode</c> 才是结论。
/// </summary>
public enum PortableUpgradePhase
{
    Preparing, Downloading, Extracting, Verifying, Journaling, BackingUp, Swapping, Registering, Completed,
}

public sealed record PortableUpgradeProgress(PortableUpgradePhase Phase, double? Percent = null);

/// <summary>
/// 一次便携更新的输入。候选版本由调用方（软件源/已确认的目录条目）给出，
/// 但更新目标永远是<em>按安装 ID 重新读取</em>的登记：界面快照不能作为写入依据。
/// </summary>
public sealed record PortableUpgradeRequest
{
    public required string InstallId { get; init; }
    public required CatalogApp App { get; init; }
    public required Release Release { get; init; }
    public required Asset Asset { get; init; }

    /// <summary>可选：库策略里配置好的入口相对路径，优先级高于“沿用旧入口”。</summary>
    public string? ExecutableRelativePath { get; init; }

    /// <summary>
    /// 库策略里声明的“必须保留”的相对路径（<see cref="PackagePolicy.PreservePaths"/>）。
    /// <para>
    /// 本服务目前<em>不支持</em>保留式更新：整目录替换会把用户自己改过的文件一起换掉。
    /// 因此只要这里非空，更新就会被明确拒绝（<see cref="PortableUpgradeErrorCodes.PreservePathsUnsupported"/>），
    /// 而不是默默丢掉用户配置。把策略里的路径如实传进来，是让“拒绝”这件事能够发生的前提。
    /// </para>
    /// </summary>
    public IReadOnlyList<string> PreservePaths { get; init; } = [];
}

/// <summary>
/// 一条安装的候选更新：完全来自已绑定的软件源目录（真实发行版 + 真实资产），
/// 由 <see cref="DefaultAssetSelectionPolicy"/> 按当前架构与库策略筛选，本服务不臆造版本。
/// </summary>
public sealed record PortableUpgradeCandidate
{
    public required CatalogApp App { get; init; }
    public required Release Release { get; init; }
    public required Asset Asset { get; init; }

    /// <summary>当前已安装版本的原文，仅用于展示与比较说明。</summary>
    public required string InstalledVersion { get; init; }

    /// <summary>候选版本原文，仅用于展示。</summary>
    public required string CandidateVersion { get; init; }

    /// <summary>
    /// 版本比较结论。<see cref="VersionRelation.Different"/> 表示“无法判定”，
    /// 界面必须如实说明这一点，不能把它说成“确认有新版”。
    /// </summary>
    public required VersionRelation Relation { get; init; }

    public string? ExecutableRelativePath { get; init; }
    public IReadOnlyList<string> PreservePaths { get; init; } = [];

    /// <summary>
    /// true 表示这是“安装器升级”候选（EXE/MSI）：由安装流程运行新的安装包完成更新，
    /// 而不是像绿色/便携包那样整目录替换。用于区分更新执行路径。
    /// </summary>
    public bool IsInstaller { get; init; }

    /// <summary>库条目策略；安装器升级时传给安装流程，用于按 <c>executableRelativePath</c> 记录正确的主程序。</summary>
    public PackagePolicy? PackagePolicy { get; init; }
}

/// <summary>
/// 候选查询结果。<see cref="Candidate"/> 为 null 时 <see cref="ErrorCode"/> 说明原因，
/// 且“目录读不出来”与“确实没有可用候选”必须是两个不同的码——后者才代表打听过了、没有新版。
/// </summary>
public sealed record PortableUpgradeCandidateResult(PortableUpgradeCandidate? Candidate, string? ErrorCode = null);

public sealed record PortableUpgradeResult(bool Succeeded, string? ErrorCode = null, string? InstallId = null,
    string? TargetDirectory = null, string? ExecutablePath = null, string? DisplayVersion = null,
    bool FilesRestored = false, bool FilesMayRemain = false);

public sealed record PortableRollbackResult(bool Succeeded, string? ErrorCode = null, string? InstallId = null,
    string? TargetDirectory = null, string? ExecutablePath = null, string? DisplayVersion = null,
    bool FilesMayRemain = false);

/// <summary>
/// 启动恢复的统计。<see cref="Restored"/> 表示确实用备份换回了旧版本；
/// <see cref="CleanedUp"/> 表示没有需要换回的备份（改动尚未开始，或已由上次调用还原），只清掉了遗留产物。
/// 失败单列在 <see cref="Failed"/> 与 <see cref="ErrorCodes"/> 中，绝不混进成功计数。
/// </summary>
public sealed record PortableRecoveryResult(int Examined, int Restored, int CleanedUp, int Failed,
    IReadOnlyList<string> ErrorCodes)
{
    public static PortableRecoveryResult Nothing { get; } = new(0, 0, 0, 0, []);
}

/// <summary>
/// 更新进行中的持久化日志（journal）。它只在“文件可能已被改动”的时间窗内存在：
/// 写入时机在备份动作<em>之前</em>，删除时机在登记成功或还原成功<em>之后</em>。
/// 因此“存在 journal”就等于“上次更新可能被打断，必须还原”。
/// </summary>
public sealed record PortableUpgradeJournal
{
    public required int SchemaVersion { get; init; }
    public required string InstallId { get; init; }
    public required string TargetDir { get; init; }
    public required string BackupDir { get; init; }
    public required string StageDir { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required InstallRecord PreviousReceipt { get; init; }
    public required string PreviousDisplayName { get; init; }

    /// <summary>
    /// 还原时被“挪到一边”的那个目录（当时的当前版本）。
    /// <para>
    /// 它必须在移动之前就写进 journal：登记写回失败时这一份既不能删、也不能丢，
    /// 否则下一次恢复就不知道该清理什么，只会永久残留一份新版本。
    /// </para>
    /// </summary>
    public string? ReplacedDir { get; init; }

    /// <summary>
    /// 提交标记：新版本文件已就位<em>且</em>新登记已写入后置为 true（并立即落盘）。
    /// <para>
    /// 它是“journal 存在就必须还原”这条不变式的例外开关。否则会出现一种坏局面：
    /// 更新已经成功、登记也已写入，但删除 journal 这一步失败——下次启动就会把用户刚装好的
    /// 新版本又还原回旧版本。置位成功之前一律视为“未提交”，此时任何失败都必须还原。
    /// </para>
    /// </summary>
    public bool Completed { get; init; }
}

/// <summary>
/// 仅供故障注入测试使用：抛出它表示“进程在此处被强杀”。
/// 服务<em>不会</em>对它做任何还原（正常的 catch/finally 都不处理它），把现场原样留给
/// <see cref="PortableUpgradeService.RecoverAsync"/> 的启动恢复流程。
/// 生产代码永不抛出此异常；它存在的唯一目的是让“崩溃后磁盘上是什么状态”可被真实断言，
/// 而不是靠模拟一个假的 journal 文件。
/// </summary>
public sealed class PortableUpgradeSimulatedCrashException : Exception
{
    public PortableUpgradeSimulatedCrashException(PortableUpgradePhase phase) : base(phase.ToString()) => Phase = phase;

    public PortableUpgradePhase Phase { get; }
}

/// <summary>稳定错误码。调用方按码映射文案，绝不解析异常文本。</summary>
public static class PortableUpgradeErrorCodes
{
    public const string Cancelled = "update_cancelled";
    public const string Busy = "update_busy";
    public const string InvalidRequest = "update_invalid_request";

    /// <summary>按安装 ID 读不到登记原文（未知 ID、已移除，或索引本身读不出来）。一个字节都没动。</summary>
    public const string InstallationNotFound = "update_installation_not_found";

    /// <summary>索引本身无法读取，因此无法证明任何一条安装的所有权。未改动任何文件。</summary>
    public const string ScanFailed = "update_scan_failed";

    /// <summary>登记存在，但不是本程序解包出来的便携/绿色安装（例如 EXE/MSI 安装器装的）。未改动任何文件。</summary>
    public const string NotPortable = "update_not_portable";

    /// <summary>登记的目标目录或入口文件已不存在：没有可替换的“当前版本”。</summary>
    public const string TargetMissing = "update_target_missing";

    /// <summary>候选资产既不是便携归档、也不是被识别为便携可执行文件，不能走整目录替换。</summary>
    public const string UnsupportedAsset = "update_unsupported_asset";

    /// <summary>
    /// 库策略声明了必须保留的相对路径，而本服务不做保留式更新（整目录替换会覆盖用户改过的文件）。
    /// 明确拒绝，绝不默默丢掉用户配置。
    /// </summary>
    public const string PreservePathsUnsupported = "update_preserve_paths_unsupported";

    /// <summary>
    /// 该安装存在未完成的 journal：上一次更新/回退还没有收尾。此时开始新更新会覆盖恢复依据，
    /// 因此必须先恢复（<see cref="PortableUpgradeService.RecoverAsync"/>）才能再次更新。
    /// </summary>
    public const string PendingJournal = "update_pending_journal";

    /// <summary>绑定来源的目录里没有可用的便携候选（版本相同或更旧，或没有符合架构的资产）。</summary>
    public const string CandidateNotFound = "update_candidate_not_found";

    /// <summary>目录暂时读不出来：这不代表“没有新版”，界面不能据此说已经是最新。</summary>
    public const string CatalogUnavailable = "update_catalog_unavailable";

    /// <summary>目标/暂存/备份路径未通过校验（非安装根目录直接子目录、重解析点、UNC、保留目录名等）。未改动任何文件。</summary>
    public const string UnsafePath = "update_unsafe_path";

    /// <summary>登记与请求描述的不是同一个应用。</summary>
    public const string IdentityMismatch = "update_identity_mismatch";

    /// <summary>版本比较结论为“候选更旧”：拒绝以降级冒充更新。</summary>
    public const string NotAnUpgrade = "update_not_an_upgrade";

    /// <summary>版本比较结论为“相同”。版本<em>无法比较</em>（Different）时不会返回此码，而是继续更新。</summary>
    public const string AlreadyCurrent = "update_already_current";

    public const string DownloadFailed = "update_download_failed";
    public const string ChecksumMismatch = "update_checksum_mismatch";
    public const string LengthMismatch = "update_length_mismatch";
    public const string InvalidDigest = "update_invalid_digest";
    public const string InvalidArchive = "update_invalid_archive";
    public const string ArchiveLimit = "update_archive_limit";
    public const string UnsafeArchive = "update_unsafe_archive";
    public const string ExecutableMissing = "update_executable_missing";
    public const string ExecutableInvalid = "update_executable_invalid";
    public const string ExecutableChoiceRequired = "update_executable_choice_required";
    public const string InvalidExecutableChoice = "update_invalid_executable_choice";

    /// <summary>journal 未能落盘：此时一个字节都还没动，直接放弃本次更新。</summary>
    public const string JournalFailed = "update_journal_failed";

    /// <summary>旧登记未能写回。文件已换回旧版本，但登记与文件不一致，journal 保留待恢复流程重试。</summary>
    public const string ReceiptRestoreFailed = "update_receipt_restore_failed";

    /// <summary>失败后未能还原：备份与 journal 都保留原处，下次启动的恢复流程会再试。绝不删除它们。</summary>
    public const string RollbackFailed = "update_rollback_failed";

    public const string RegistrationFailed = "update_registration_failed";
    public const string AccessDenied = "update_access_denied";
    public const string IoFailed = "update_io_failed";
    public const string Failed = "update_failed";

    /// <summary>journal 存在但内容不可信（损坏、schema 不符、路径不合规）。未删除该文件，也未改动任何目标目录。</summary>
    public const string RecoveryJournalInvalid = "update_recovery_journal_invalid";
    public const string RecoveryFailed = "update_recovery_failed";

    /// <summary>
    /// 遗留的是旧版（schema 1）journal。它没有把暂存/备份目录与安装绑定，因此无法证明归属：
    /// 本服务<em>不</em>自动处理，保留 journal 与备份原样，如实报告需要人工介入。
    /// </summary>
    public const string RecoveryLegacyJournal = "update_recovery_legacy_journal";

    public const string RollbackNotAvailable = "rollback_not_available";
    public const string RollbackNotPortable = "rollback_not_portable";
    public const string RollbackInstallationNotFound = "rollback_installation_not_found";
    public const string RollbackUnsafePath = "rollback_unsafe_path";
    public const string RollbackRegistrationFailed = "rollback_registration_failed";
    public const string RollbackIncomplete = "rollback_incomplete";
}

/// <summary>
/// 便携（绿色/解包）安装的更新与回滚。
/// <para>
/// <b>只处理本程序自己解包出来的文件。</b>判据是登记原文：<see cref="StoreOwnedInstallation.OwnsExtractedFiles"/>。
/// EXE/MSI 等安装器安装的应用一律返回 <see cref="PortableUpgradeErrorCodes.NotPortable"/>：
/// 本服务不启动任何安装器、不读注册表、也不接管它们的卸载。
/// </para>
/// <para>
/// <b>更新序列</b>（任何一步失败都不会留下“半新半旧”的目录）：
/// 按安装 ID 重读登记 → 校验目标与根目录路径 → 版本比较 → 复用 PackageCacheService 下载、独立校验大小与 SHA-256
/// → 解包到安装根的<em>同级</em>暂存目录 → 校验入口可执行文件 → 写 journal 并落盘
/// → 现有目标目录整体改名为同级备份 → 新目录改名就位 → 用<em>同一个 InstallId</em>重新登记。
/// 备份开始之后的任何失败都会把备份换回原位并写回<em>旧登记</em>；journal 只在成功之后才删除。
/// </para>
/// <para>
/// <b>成功之后</b>：不保留整份旧目录，直接把被替换下来的旧版本删除，只留新版本。
/// 回退不依赖本地备份，而是按“软件源中比当前版本更旧的最近一版”重新下载并安装（见 <see cref="RollbackAsync"/>）。
/// </para>
/// <para>
/// <b>本服务刻意不做的事</b>：不删除安装根目录之外的任何路径；不执行候选包里的任何程序；
/// 不做增量/差分更新；不迁移或合并用户数据；
/// 不在没有用户显式请求时自动回滚；不处理 EXE/MSI 安装器的更新与卸载。
/// </para>
/// </summary>
public sealed class PortableUpgradeService
{
    /// <summary>
    /// 按生效的数据目录串行化便携更新；拿不到立即返回 busy，不排队（避免用户以为卡住）。
    /// <para>
    /// 按目录而非整个进程共享：同一个数据目录上的并发更新必须互斥，但指向不同目录的服务
    /// 之间没有任何共享状态，不该互相判忙。这与 ManagedAppLauncher 按清单路径取锁的做法一致。
    /// </para>
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate;

    private const int MaximumEntries = 10000;
    private const long MaximumExpandedBytes = 2L * 1024 * 1024 * 1024;
    private const int MaximumMetadataBytes = 262144;
    private const int MaximumPathLength = 2048;
    /// <summary>
    /// 当前 journal/保留记录的 schema。2 起，暂存/备份/中间目录名里并入产生它的安装代际标记，
    /// 使这些目录能被证明“属于这条安装”。schema 1 的旧记录<em>不</em>自动处理（见 RecoverAsync）：
    /// 它们无法证明路径归属，据此移动/删除文件就有动到别的安装的风险。
    /// </summary>
    private const int JournalSchemaVersion = 2;

    /// <summary>代际标记长度（十六进制字符）。够短不撑爆路径，也够长避免碰撞。</summary>
    private const int GenerationTokenLength = 16;

    /// <summary>操作后缀长度（operationId 是 Guid 的 "N" 形式，恒为 32 位十六进制）。</summary>
    private const int OperationSuffixLength = 32;

    private const string StagePrefix = ".githubstore-stage-";
    private const string BackupPrefix = ".githubstore-backup-";
    private const string ReplacedPrefix = ".githubstore-replaced-";
    private const string JournalDirectoryName = "upgrade-journal";
    private const string RollbackDirectoryName = "upgrade-rollback";

    private static readonly JsonSerializerOptions MetadataJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32,
    };

    private readonly IDownloadService _downloads;
    private readonly IManagedAppLauncher _launcher;
    private readonly PreferencesService _preferences;
    private readonly string _dataDirectory;
    private readonly Func<string> _root;
    private readonly PackageCacheService _packageCache;
    private readonly ICatalogService? _catalog;
    private readonly IAppVersionProbe? _versionProbe;
    private readonly ICatalogAppRefresher? _catalogRefresher;
    private readonly OperationLog? _operationLog;
    private readonly Func<PortableUpgradePhase, CancellationToken, Task>? _checkpoint;

    /// <param name="installRootProvider">
    /// 生效的安装根目录。默认取 <see cref="IManagedAppLauncher.InstallRoot"/>；
    /// 根目录为空字符串（该实现不管理安装根目录）时本服务拒绝执行任何更新。
    /// </param>
    /// <param name="checkpoint">
    /// 故障注入点，仅供测试在指定阶段制造失败或模拟崩溃。
    /// 它无法改变任何所有权判断（目标路径、备份路径、删除范围都不来自它），只能中断流程以验证还原路径。
    /// </param>
    /// <param name="catalog">
    /// 已绑定来源的目录服务，仅用于“查找候选更新”（<see cref="FindCandidateAsync"/>）。
    /// 为 null 时更新入口不可用，但更新/回滚/恢复本身照常工作——这三者只依赖登记与磁盘状态。
    /// </param>
    public PortableUpgradeService(IDownloadService downloads, IManagedAppLauncher launcher, PreferencesService preferences,
        string dataDirectory, Func<string>? installRootProvider = null, PackageCacheService? packageCache = null,
        Func<PortableUpgradePhase, CancellationToken, Task>? checkpoint = null, ICatalogService? catalog = null,
        IAppVersionProbe? versionProbe = null, ICatalogAppRefresher? catalogRefresher = null,
        OperationLog? operationLog = null)
    {
        ArgumentNullException.ThrowIfNull(downloads);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _downloads = downloads;
        _launcher = launcher;
        _preferences = preferences;
        _catalog = catalog;
        _versionProbe = versionProbe;
        _catalogRefresher = catalogRefresher ?? catalog as ICatalogAppRefresher;
        _operationLog = operationLog;
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _gate = Gates.GetOrAdd(_dataDirectory, _ => new SemaphoreSlim(1, 1));
        _root = installRootProvider ?? (() => launcher.InstallRoot);
        // 与安装流程共用同一个包缓存：同一资产已下载并校验过时不再联网。
        _packageCache = packageCache ?? new PackageCacheService(
            () => StorageLocations.ResolveCacheDirectory(preferences.Current, dataDirectory));
        _checkpoint = checkpoint;
    }

    /// <summary>
    /// 该安装的 journal 路径：<c>&lt;dataDirectory&gt;/upgrade-journal/&lt;sha256(installId)&gt;.json</c>。
    /// 安装 ID 本身不参与路径拼接，因此无法借它越界。该文件由本服务独占写入，调用方不得手写。
    /// </summary>
    public string GetJournalPath(string installId)
    {
        if (!ValidText(installId, 256))
            throw new ArgumentException("An install id of at most 256 characters is required.", nameof(installId));
        return Path.Combine(_dataDirectory, JournalDirectoryName, MetadataKey(installId) + ".json");
    }

    /// <summary>该安装是否有未完成的更新，需要在启动时执行 <see cref="RecoverAsync"/>。</summary>
    public bool HasPendingRecovery(string installId) => File.Exists(GetJournalPath(installId));

    /// <summary>
    /// 为一条已登记的便携安装查找“可回退的上一版本”：在绑定软件源的真实发行版里，
    /// 选取比当前安装版本<em>严格更旧</em>、且能选到便携资产的最近一个发行版。
    /// 与 <see cref="FindCandidateAsync"/> 一样，只读目录，不联网、不猜版本、不改动任何文件。
    /// 没有可回退的更旧版本时返回 <see cref="PortableUpgradeErrorCodes.CandidateNotFound"/>，
    /// 目录读不出来时返回 <see cref="PortableUpgradeErrorCodes.CatalogUnavailable"/>——两者含义不同。
    /// </summary>
    public async Task<PortableUpgradeCandidateResult> FindRollbackCandidateAsync(string installId,
        CancellationToken ct = default)
    {
        if (!ValidText(installId, 256)) return new(null, PortableUpgradeErrorCodes.InstallationNotFound);
        if (_catalog is null) return new(null, PortableUpgradeErrorCodes.CatalogUnavailable);
        InstallRecord? receipt;
        try { receipt = await _launcher.GetAsync(installId, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new(null, PortableUpgradeErrorCodes.ScanFailed); }
        if (receipt is null) return new(null, PortableUpgradeErrorCodes.InstallationNotFound);
        if (!StoreOwnedInstallation.OwnsExtractedFiles(receipt))
            return new(null, PortableUpgradeErrorCodes.NotPortable);
        if (HasPendingRecovery(installId)) return new(null, PortableUpgradeErrorCodes.PendingJournal);

        AppDetail detail;
        try { detail = await _catalog.GetAppAsync(receipt.AppId, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new(null, PortableUpgradeErrorCodes.CatalogUnavailable); }
        if (detail?.App is not { } app || app.Id != receipt.AppId)
            return new(null, PortableUpgradeErrorCodes.CatalogUnavailable);

        var policy = detail.PackagePolicy;
        PackagePolicyValidator.Validate(policy);
        var releases = detail.Releases.Where(release => !release.Draft);
        releases = policy?.ReleaseChannel switch
        {
            PackageReleaseChannel.Pinned => releases.Where(release => release.TagName == policy.PinnedTag),
            PackageReleaseChannel.LatestPrerelease => releases.Where(release => release.Prerelease),
            _ => releases.Where(release => !release.Prerelease),
        };
        // 按发布时间倒序：第一个“严格更旧且有可用资产”的发行版，就是最近一版可回退的旧版本。
        releases = releases.OrderByDescending(release => release.PublishedAt)
            .ThenBy(release => release.TagName, StringComparer.Ordinal);
        var architecture = RuntimeInformation.OSArchitecture switch
        { Architecture.Arm64 => Arch.Arm64, Architecture.X86 => Arch.X86, _ => Arch.Amd64 };
        var preserve = detail.PackagePolicy?.PreservePaths ?? [];
        foreach (var release in releases)
        {
            ct.ThrowIfCancellationRequested();
            var relation = VersionComparer.Relate(receipt.Version, release.TagName);
            if (relation != VersionRelation.Older) continue;
            var asset = SelectPortableAsset(release, app, architecture, detail.PackagePolicy);
            if (asset is null) continue;
            return new(new PortableUpgradeCandidate
            {
                App = app, Release = release, Asset = asset,
                InstalledVersion = receipt.Version.Raw, CandidateVersion = release.TagName, Relation = relation,
                ExecutableRelativePath = detail.PackagePolicy?.ExecutableRelativePath,
                PreservePaths = preserve,
                PackagePolicy = detail.PackagePolicy,
            });
        }
        return new(null, PortableUpgradeErrorCodes.CandidateNotFound);
    }

    /// <summary>
    /// 为一条已登记的便携安装查找候选更新。候选<em>只</em>来自绑定软件源目录里的真实发行版与真实资产：
    /// 按该安装的 <see cref="AppId"/> 取详情，再用安装流程同一套 <see cref="DefaultAssetSelectionPolicy"/>
    /// 依当前架构与库策略筛选。本方法不联外网、不猜版本号、不在没有候选时编造一个。
    /// <para>
    /// 返回 <see cref="PortableUpgradeErrorCodes.CatalogUnavailable"/> 与
    /// <see cref="PortableUpgradeErrorCodes.CandidateNotFound"/> 是两件不同的事：
    /// 前者代表“没打听到”，界面绝不能据此说已经是最新；后者才是“打听过了，确实没有可用候选”。
    /// </para>
    /// </summary>
    public async Task<PortableUpgradeCandidateResult> FindCandidateAsync(string installId, CancellationToken ct = default)
    {
        if (!ValidText(installId, 256)) return new(null, PortableUpgradeErrorCodes.InstallationNotFound);
        if (_catalog is null) return new(null, PortableUpgradeErrorCodes.CatalogUnavailable);
        InstallRecord? receipt;
        try { receipt = await _launcher.GetAsync(installId, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new(null, PortableUpgradeErrorCodes.ScanFailed); }
        if (receipt is null) return new(null, PortableUpgradeErrorCodes.InstallationNotFound);
        if (!StoreOwnedInstallation.OwnsExtractedFiles(receipt))
            return new(null, PortableUpgradeErrorCodes.NotPortable);
        if (HasPendingRecovery(installId)) return new(null, PortableUpgradeErrorCodes.PendingJournal);

        AppDetail detail;
        try { detail = await _catalog.GetAppAsync(receipt.AppId, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new(null, PortableUpgradeErrorCodes.CatalogUnavailable); }
        if (detail?.App is not { } app || app.Id != receipt.AppId)
            return new(null, PortableUpgradeErrorCodes.CatalogUnavailable);

        // 候选发行版的选择必须尊重库策略的发布通道，而不是硬编码“只要正式版”：
        // LatestPrerelease 的用户明确要预发布，Pinned 的用户明确只认某一个标签。
        var policy = detail.PackagePolicy;
        PackagePolicyValidator.Validate(policy);
        var releases = detail.Releases.Where(release => !release.Draft);
        releases = policy?.ReleaseChannel switch
        {
            PackageReleaseChannel.Pinned => releases.Where(release => release.TagName == policy.PinnedTag),
            PackageReleaseChannel.LatestPrerelease => releases.Where(release => release.Prerelease),
            _ => releases.Where(release => !release.Prerelease),
        };
        releases = releases.OrderByDescending(release => release.PublishedAt)
            .ThenBy(release => release.TagName, StringComparer.Ordinal);
        var architecture = RuntimeInformation.OSArchitecture switch
        { Architecture.Arm64 => Arch.Arm64, Architecture.X86 => Arch.X86, _ => Arch.Amd64 };
        var preserve = detail.PackagePolicy?.PreservePaths ?? [];
        foreach (var release in releases)
        {
            ct.ThrowIfCancellationRequested();
            var relation = VersionComparer.Relate(receipt.Version, release.TagName);
            // 只把“更新/无法判定”的发行版当候选；更旧或完全相同的都不算“有新版”。
            if (relation is VersionRelation.Older or VersionRelation.Same) continue;
            var asset = SelectPortableAsset(release, app, architecture, detail.PackagePolicy);
            if (asset is null) continue;
            return new(new PortableUpgradeCandidate
            {
                App = app, Release = release, Asset = asset,
                InstalledVersion = receipt.Version.Raw, CandidateVersion = release.TagName, Relation = relation,
                ExecutableRelativePath = detail.PackagePolicy?.ExecutableRelativePath,
                PreservePaths = preserve,
                PackagePolicy = detail.PackagePolicy,
            });
        }
        return new(null, PortableUpgradeErrorCodes.CandidateNotFound);
    }

    /// <summary>
    /// 为“安装器类”（EXE/MSI）的商店安装查找最新可安装版本。与 <see cref="FindCandidateAsync"/>
    /// 的区别：这里允许非便携安装，只挑选与当前架构匹配的安装器资产（.exe/.msi），
    /// 由安装流程运行新安装包完成升级；不替换解包目录，也不核验文件所有权。
    /// 只读目录，不联网、不猜版本。
    /// </summary>
    public async Task<PortableUpgradeCandidateResult> FindInstallerCandidateAsync(string installId, CancellationToken ct = default)
    {
        if (!ValidText(installId, 256)) return new(null, PortableUpgradeErrorCodes.InstallationNotFound);
        if (_catalog is null) return new(null, PortableUpgradeErrorCodes.CatalogUnavailable);
        InstallRecord? receipt;
        try { receipt = await _launcher.GetAsync(installId, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new(null, PortableUpgradeErrorCodes.ScanFailed); }
        if (receipt is null) return new(null, PortableUpgradeErrorCodes.InstallationNotFound);
        // 绿色/便携安装由便携更新路径处理；这里只负责安装器安装。
        if (StoreOwnedInstallation.OwnsExtractedFiles(receipt)) return new(null, PortableUpgradeErrorCodes.NotPortable);
        if (HasPendingRecovery(installId)) return new(null, PortableUpgradeErrorCodes.PendingJournal);

        AppDetail detail;
        try { detail = await _catalog.GetAppAsync(receipt.AppId, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new(null, PortableUpgradeErrorCodes.CatalogUnavailable); }
        if (detail?.App is not { } app || app.Id != receipt.AppId)
            return new(null, PortableUpgradeErrorCodes.CatalogUnavailable);

        var policy = detail.PackagePolicy;
        PackagePolicyValidator.Validate(policy);
        var releases = detail.Releases.Where(release => !release.Draft);
        releases = policy?.ReleaseChannel switch
        {
            PackageReleaseChannel.Pinned => releases.Where(release => release.TagName == policy.PinnedTag),
            PackageReleaseChannel.LatestPrerelease => releases.Where(release => release.Prerelease),
            _ => releases.Where(release => !release.Prerelease),
        };
        releases = releases.OrderByDescending(release => release.PublishedAt)
            .ThenBy(release => release.TagName, StringComparer.Ordinal);
        var architecture = RuntimeInformation.OSArchitecture switch
        { Architecture.Arm64 => Arch.Arm64, Architecture.X86 => Arch.X86, _ => Arch.Amd64 };
        foreach (var release in releases)
        {
            ct.ThrowIfCancellationRequested();
            var relation = VersionComparer.Relate(receipt.Version, release.TagName);
            if (relation is VersionRelation.Older or VersionRelation.Same) continue;
            var asset = SelectInstallerAsset(release, app, architecture, policy);
            if (asset is null) continue;
            return new(new PortableUpgradeCandidate
            {
                App = app, Release = release, Asset = asset,
                InstalledVersion = receipt.Version.Raw, CandidateVersion = release.TagName,
                Relation = relation, IsInstaller = true, PackagePolicy = policy,
            });
        }
        return new(null, PortableUpgradeErrorCodes.CandidateNotFound);
    }

    /// <summary>
    /// 使用免配额版本探测（<see cref="IAppVersionProbe"/>）检查指定安装对应的 GitHub 仓库是否有新发行版；
    /// 仅当探测到的最新标签不同于本地目录快照时，才按单应用刷新完整发行版与资产列表（避免整库刷新耗尽 API 配额）。
    /// 任何网络/限流失败均安全吞掉并返回已探测到的标签（若有），绝不破坏离线扫描或本地目录数据。
    /// </summary>
    public async Task<LatestVersionInfo?> RefreshCatalogIfOutdatedAsync(string installId, bool forceProbe = false,
        CancellationToken ct = default)
    {
        if (!ValidText(installId, 256) || _catalog is null || (_versionProbe is null && _catalogRefresher is null))
            return null;
        if (HasPendingRecovery(installId)) return null;

        InstallRecord? receipt;
        try { receipt = await _launcher.GetAsync(installId, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
        if (receipt is null) return null;

        AppDetail detail;
        try { detail = await _catalog.GetAppAsync(receipt.AppId, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
        if (detail?.App is not { } app || app.Id != receipt.AppId) return null;

        var policy = detail.PackagePolicy;
        if (policy?.ReleaseChannel == PackageReleaseChannel.Pinned)
        {
            if (detail.Releases.Count == 0 && _catalogRefresher is not null)
                await TryRefreshSingleAppAsync(receipt.AppId, forceRefresh: false, ct).ConfigureAwait(false);
            return null;
        }
        if (policy?.ReleaseChannel == PackageReleaseChannel.LatestPrerelease)
        {
            // releases/latest 重定向仅返回正式版；预发布通道改为按需走条件缓存刷新单应用。
            if (_catalogRefresher is not null && (forceProbe || app.Stale))
                await TryRefreshSingleAppAsync(receipt.AppId, forceRefresh: forceProbe, ct).ConfigureAwait(false);
            return null;
        }

        var cachedTag = DefaultAssetSelectionPolicy.SelectRelease(detail)?.TagName;
        LatestVersionInfo? probed = null;
        if (_versionProbe is not null)
        {
            try { probed = await _versionProbe.ProbeAsync(app.Owner, app.Repo, forceProbe, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { Trace.WriteLine(ex); }

            if (probed?.LatestTag is { Length: > 0 } latestTag)
            {
                if (!string.Equals(latestTag, cachedTag, StringComparison.OrdinalIgnoreCase) && _catalogRefresher is not null)
                    await TryRefreshSingleAppAsync(receipt.AppId, forceRefresh: true, ct).ConfigureAwait(false);
                return probed;
            }
        }

        // 探测未返回标签且用户显式要求强制刷新时，退回单应用条件请求（ETag/304 不消耗额度）。
        if (forceProbe && _catalogRefresher is not null)
            await TryRefreshSingleAppAsync(receipt.AppId, forceRefresh: false, ct).ConfigureAwait(false);
        return probed;
    }

    private async Task TryRefreshSingleAppAsync(AppId appId, bool forceRefresh, CancellationToken ct)
    {
        if (_catalogRefresher is null) return;
        try { await _catalogRefresher.RefreshAppAsync(appId, forceRefresh, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Trace.WriteLine(ex); }
    }

    /// <summary>挑选与当前架构匹配的安装器资产（.exe/.msi/.msix）；不选便携压缩包。</summary>
    private static Asset? SelectInstallerAsset(Release release, CatalogApp app, Arch architecture, PackagePolicy? policy)
    {
        var repository = $"{app.Owner}/{app.Repo}";
        if (policy is { AssetRules.Count: > 0 })
        {
            var configured = policy with { InstallFormat = PackageInstallFormat.Installer };
            var matched = DefaultAssetSelectionPolicy.GetEligibleAssets(release.Assets, architecture, repository, configured)
                .FirstOrDefault();
            if (matched is not null) return matched;
        }
        var installerPolicy = new PackagePolicy
        {
            ReleaseChannel = policy?.ReleaseChannel ?? PackageReleaseChannel.Stable,
            PinnedTag = policy?.PinnedTag,
            InstallFormat = PackageInstallFormat.Installer,
            AssetRules = [],
        };
        var eligible = DefaultAssetSelectionPolicy.GetEligibleAssets(release.Assets, architecture, repository, installerPolicy);
        return eligible.FirstOrDefault();
    }

    /// <summary>
    /// 在一个发行版里挑选可用于整目录替换的便携资产：策略存在时走策略，否则用默认选择策略，
    /// 再按与 <see cref="AppInstallService"/> 一致的口径确认它确实是便携产物。普通的 .exe 安装器永远不会被选中。
    /// </summary>
    private static Asset? SelectPortableAsset(Release release, CatalogApp app, Arch architecture, PackagePolicy? policy)
    {
        // 安装器格式的库策略明确要求走安装器路径，绝不是“整目录替换”。
        if (policy?.InstallFormat == PackageInstallFormat.Installer) return null;
        var repository = $"{app.Owner}/{app.Repo}";
        var selected = policy is null
            ? DefaultAssetSelectionPolicy.Select(release.Assets, architecture, repository)
            : DefaultAssetSelectionPolicy.Select(release.Assets, architecture, repository, policy);
        if (selected is null) return null;
        // 只有本服务真正支持的两种形态才算候选：ZIP 归档与便携单文件。
        // 7z 目前不支持（UpdateAsync 也会拒绝），绝不能把它当成可更新的候选展示给用户。
        var extension = Path.GetExtension(selected.Name).ToLowerInvariant();
        if (extension is not (".zip" or ".exe")) return null;
        // 经 DefaultAssetSelectionPolicy 选中的 .zip（含配对绿色压缩包、以及 Auto 格式下命中 AssetRules 的 .zip）
        // 在首次安装时一律按便携绿色包解包；升级候选必须保持同一口径，否则已安装页会漏报新版。
        if (extension == ".zip") return selected;
        if (policy is not null && policy.InstallFormat == PackageInstallFormat.PortableExecutable) return selected;
        return selected.Kind == AssetKind.PortableExe
            || DefaultAssetSelectionPolicy.IsRecognizedPortable(selected, repository) ? selected : null;
    }

    /// <summary>
    /// 用候选发布替换一条便携安装。只有候选版本更高、或<em>版本无法比较</em>（Different，
    /// 由用户显式发起的更新）时才继续；候选更旧或完全相同时直接拒绝，不会以“更新”为名降级。
    /// </summary>
    public async Task<PortableUpgradeResult> UpdateAsync(PortableUpgradeRequest request,
        IProgress<PortableUpgradeProgress>? progress = null,
        Func<IReadOnlyList<string>, CancellationToken, Task<string?>>? chooseExecutable = null,
        CancellationToken ct = default, bool allowDowngrade = false)
    {
        if (ct.IsCancellationRequested)
        {
            var cancelled = new PortableUpgradeResult(false, PortableUpgradeErrorCodes.Cancelled, request?.InstallId);
            await LogUpgradeAsync(request, null, allowDowngrade, cancelled, PortableUpgradePhase.Preparing, null, null, null).ConfigureAwait(false);
            return cancelled;
        }
        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
        {
            var busy = new PortableUpgradeResult(false, PortableUpgradeErrorCodes.Busy, request?.InstallId);
            await LogUpgradeAsync(request, null, allowDowngrade, busy, PortableUpgradePhase.Preparing, null, null, null).ConfigureAwait(false);
            return busy;
        }
        string? stage = null, target = null, root = null;
        var operationId = NewOperationSuffix();
        var backupStarted = false;
        PortableUpgradeJournal? journal = null;
        var lastPhase = PortableUpgradePhase.Preparing;
        string? downloadErrorCode = null;
        DownloadEngine? downloadEngine = null;
        void ReportPhase(PortableUpgradePhase phase, double? percent = null)
        {
            lastPhase = phase;
            Report(progress, phase, percent);
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            ReportPhase(PortableUpgradePhase.Preparing);
            ValidateRequest(request);
            root = ResolveRoot();
            InstallRecord? receipt;
            try { receipt = await _launcher.GetAsync(request.InstallId, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return await FailAsync(PortableUpgradeErrorCodes.ScanFailed, ex).ConfigureAwait(false); }
            // 读不到登记原文就无法证明文件所有权：既不更新，也不删除任何东西。
            if (receipt is null) return await FailAsync(PortableUpgradeErrorCodes.InstallationNotFound).ConfigureAwait(false);
            if (receipt.AppId != request.App.Id) return await FailAsync(PortableUpgradeErrorCodes.IdentityMismatch).ConfigureAwait(false);
            // 只有本程序自己解包的便携/绿色安装才允许整目录替换。
            if (!StoreOwnedInstallation.OwnsExtractedFiles(receipt))
                return await FailAsync(PortableUpgradeErrorCodes.NotPortable).ConfigureAwait(false);
            target = ValidateTarget(receipt, root);
            if (ResolveExistingExecutable(receipt, target) is null || !Directory.Exists(target))
                return await FailAsync(PortableUpgradeErrorCodes.TargetMissing).ConfigureAwait(false);
            // 存在未完成的 journal 时绝不开新更新：写 journal 会覆盖上一次的恢复依据，
            // 把一次本可自愈的更新变成不可恢复的现场。必须先恢复收尾。
            // 例外：已提交（Completed）的残留只是没删掉的元数据，文件与登记都已是新版本，
            // 直接清掉即可，不必也不该阻止用户继续更新。
            if (HasPendingRecovery(request.InstallId))
            {
                PortableUpgradeJournal? leftover = null;
                try
                {
                    leftover = await ReadMetadataAsync<PortableUpgradeJournal>(
                        GetJournalPath(request.InstallId), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { leftover = null; }
                if (leftover is null || !leftover.Completed)
                    return await FailAsync(PortableUpgradeErrorCodes.PendingJournal).ConfigureAwait(false);
                await DeleteMetadataAsync(GetJournalPath(request.InstallId), CancellationToken.None).ConfigureAwait(false);
            }
            // 库策略要求保留的文件，本服务没法在用新目录整体替换的同时保住它们。
            // 明确拒绝并说清原因，绝不默默丢掉用户配置。
            if (request.PreservePaths.Count > 0)
                return await FailAsync(PortableUpgradeErrorCodes.PreservePathsUnsupported).ConfigureAwait(false);

            var relation = VersionComparer.Relate(receipt.Version, request.Release.TagName);
            if (relation == VersionRelation.Older && !allowDowngrade)
                return await FailAsync(PortableUpgradeErrorCodes.NotAnUpgrade).ConfigureAwait(false);
            if (relation == VersionRelation.Same) return await FailAsync(PortableUpgradeErrorCodes.AlreadyCurrent).ConfigureAwait(false);
            // relation == Different：没有任何证据说明候选不是新版。按用户显式发起的更新继续，
            // 但结论只记事实——界面不得把它说成“确认有新版”。
            await CheckpointAsync(PortableUpgradePhase.Preparing, ct).ConfigureAwait(false);

            var extension = Path.GetExtension(request.Asset.Name).ToLowerInvariant();
            var snapshot = _preferences.Current;
            // 缓存目录与受管目录必须互不包含：否则“清空下载缓存”可能删掉安装，反之亦然。
            await using var cacheLease = await _packageCache.AcquireAsync(ct).ConfigureAwait(false);
            var packageCache = cacheLease.Cache;
            var cacheRoot = SafePath(packageCache.Root);
            if (PathsOverlap(cacheRoot, target) || PathsOverlap(cacheRoot, root))
                return await FailAsync(PortableUpgradeErrorCodes.UnsafePath).ConfigureAwait(false);
            Directory.CreateDirectory(cacheRoot);
            SafePath(cacheRoot);
            var package = packageCache.TryResolvePath(new Uri(request.Asset.DownloadUrl), request.Asset.Name);
            if (package is null) return await FailAsync(PortableUpgradeErrorCodes.UnsafePath).ConfigureAwait(false);
            Directory.CreateDirectory(Path.GetDirectoryName(package)!);
            SafePath(package);
            var cached = await packageCache.FindVerifiedAsync(new Uri(request.Asset.DownloadUrl), request.Asset.Name,
                request.Asset.Size > 0 ? request.Asset.Size : null, request.Asset.Digest, ct).ConfigureAwait(false);
            if (cached is not null)
            {
                downloadEngine = snapshot.DownloadEngine;
                ReportPhase(PortableUpgradePhase.Downloading, 100);
            }
            else
            {
                await packageCache.PrepareDownloadAsync(new Uri(request.Asset.DownloadUrl), request.Asset.Name, ct).ConfigureAwait(false);
                var downloadRequest = new DownloadRequest
                {
                    Source = new Uri(request.Asset.DownloadUrl), TargetPath = package, FileName = request.Asset.Name,
                    ExpectedSize = request.Asset.Size > 0 ? request.Asset.Size : null, ExpectedSha256 = request.Asset.Digest,
                    Engine = snapshot.DownloadEngine, UseAccelerator = snapshot.UseAccelerator,
                };
                ReportPhase(PortableUpgradePhase.Downloading);
                var downloadProgress = new InlineProgress<DownloadProgress>(
                    p => ReportPhase(PortableUpgradePhase.Downloading, p.Total > 0 ? p.Fraction * 100 : null));
                var downloaded = _downloads is ConfiguredDownloadService configured
                    ? await configured.DownloadWithSnapshotAsync(downloadRequest, snapshot, downloadProgress, ct).ConfigureAwait(false)
                    : await _downloads.DownloadAsync(downloadRequest, downloadProgress, ct).ConfigureAwait(false);
                downloadErrorCode = SafeDownloadErrorCode(downloaded.ErrorCode);
                downloadEngine = downloaded.Engine;
                ct.ThrowIfCancellationRequested();
                if (!downloaded.Succeeded) return await FailAsync(DownloadCode(downloaded.ErrorCode)).ConfigureAwait(false);
                SafePath(package);
                if (!File.Exists(package) || !string.Equals(downloaded.OutputPath, package, StringComparison.OrdinalIgnoreCase))
                    return await FailAsync(PortableUpgradeErrorCodes.DownloadFailed).ConfigureAwait(false);
            }
            var hash = await VerifyDownloadAsync(package, request.Asset, ct).ConfigureAwait(false);
            if (cached is null)
            {
                try
                {
                    await packageCache.RecordCompletedAsync(new Uri(request.Asset.DownloadUrl), request.Asset.Name,
                        request.Asset.Size > 0 ? request.Asset.Size : null, request.Asset.Digest, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Trace.WriteLine("Package retained; its cache verification record could not be saved."); }
            }
            await CheckpointAsync(PortableUpgradePhase.Downloading, ct).ConfigureAwait(false);

            stage = Path.Combine(root, OwnedName(StagePrefix, request.InstallId, operationId));
            Directory.CreateDirectory(stage);
            SafePath(stage);
            if (extension == ".zip")
            {
                ReportPhase(PortableUpgradePhase.Extracting);
                await ExtractAsync(package, stage, ct).ConfigureAwait(false);
            }
            else
            {
                // 便携单文件：只把这个已校验的文件复制进暂存目录，绝不执行它。
                await using var source = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                await using var destination = new FileStream(Path.Combine(stage, request.Asset.Name),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
                await source.CopyToAsync(destination, ct).ConfigureAwait(false);
            }
            await CheckpointAsync(PortableUpgradePhase.Extracting, ct).ConfigureAwait(false);

            ReportPhase(PortableUpgradePhase.Verifying);
            var relative = await SelectExecutableAsync(stage, request, receipt, chooseExecutable, ct).ConfigureAwait(false);
            var stagedExecutable = SafePath(Path.Combine(stage, relative));
            if (!File.Exists(stagedExecutable) || !IsExecutable(stagedExecutable))
                return await FailAsync(PortableUpgradeErrorCodes.ExecutableInvalid).ConfigureAwait(false);
            await CheckpointAsync(PortableUpgradePhase.Verifying, ct).ConfigureAwait(false);

            // journal 必须在改动任何文件之前落盘：等到发现“正在更新”时，文件可能已经被换掉了。
            var displayName = await ResolveDisplayNameAsync(receipt, request, ct).ConfigureAwait(false);
            journal = new PortableUpgradeJournal
            {
                SchemaVersion = JournalSchemaVersion, InstallId = request.InstallId, TargetDir = target,
                // 暂存与备份共用同一个操作后缀：两条路径因此可以互相印证是同一次操作的产物。
                BackupDir = Path.Combine(root, OwnedName(BackupPrefix, request.InstallId, operationId)),
                StageDir = stage, StartedAt = DateTimeOffset.UtcNow, PreviousReceipt = receipt,
                PreviousDisplayName = displayName,
            };
            lastPhase = PortableUpgradePhase.Journaling;
            await WriteMetadataAsync(GetJournalPath(request.InstallId), journal, ct).ConfigureAwait(false);
            await CheckpointAsync(PortableUpgradePhase.Journaling, ct).ConfigureAwait(false);

            ReportPhase(PortableUpgradePhase.BackingUp);
            backupStarted = true;
            Directory.Move(target, journal.BackupDir);
            await CheckpointAsync(PortableUpgradePhase.BackingUp, ct).ConfigureAwait(false);
            ReportPhase(PortableUpgradePhase.Swapping);
            Directory.Move(stage, target);
            stage = null;
            await CheckpointAsync(PortableUpgradePhase.Swapping, ct).ConfigureAwait(false);

            var executable = SafePath(Path.Combine(target, relative));
            // 就位后复验一次：换目录这一步本身可能失败在文件系统层面。
            if (!Directory.Exists(target) || !File.Exists(executable) || !IsExecutable(executable))
                return await FailAsync(PortableUpgradeErrorCodes.ExecutableInvalid).ConfigureAwait(false);

            ReportPhase(PortableUpgradePhase.Registering);
            // 检查点刻意在写登记<em>之前</em>：此处被打断时磁盘上是“新文件 + 旧登记 + 未提交 journal”，
            // 三者互相自洽，恢复流程可以把它们一起换回旧版本。
            await CheckpointAsync(PortableUpgradePhase.Registering, ct).ConfigureAwait(false);
            try
            {
                await _launcher.RegisterCompletedInstallAsync(BuildUpdatedReceipt(receipt, request, hash, executable),
                    displayName, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return await FailAsync(PortableUpgradeErrorCodes.RegistrationFailed, ex).ConfigureAwait(false); }

            // 登记写入成功之后才算“已提交”：先把提交标记落盘，成功后才不再还原。
            // 顺序不能颠倒——若在写登记前就提交，崩溃会留下“新文件 + 已提交”这种无法自愈的状态；
            // 而登记写完之后、提交标记落盘之前崩溃，仍会还原成“旧文件 + 旧登记”，同样自洽。
            // 提交标记写失败只是让崩溃后被还原成旧版本，也是保守结果，因此不改判本次更新失败。
            var committed = false;
            try
            {
                await WriteMetadataAsync(GetJournalPath(request.InstallId), journal with { Completed = true },
                    CancellationToken.None).ConfigureAwait(false);
                committed = true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Trace.WriteLine(ex); }

            // 撤销已不可能：新版本已就位并登记完成。按新机制不保留整份旧目录，
            // 直接删除被替换下来的旧版本；同时清理旧机制可能遗留的保留记录。
            var filesMayRemain = false;
            try
            {
                await DeleteMetadataAsync(GetRollbackRecordPath(request.InstallId), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Trace.WriteLine(ex); }
            // 删除前必须证明那份目录确实属于这条安装：只看前缀会把别的安装的目录删掉。
            if (!TryDeleteOwnedName(journal.BackupDir, BackupPrefix, request.InstallId, root))
                filesMayRemain = true;
            await DeleteMetadataAsync(GetJournalPath(request.InstallId), CancellationToken.None).ConfigureAwait(false);
            ReportPhase(PortableUpgradePhase.Completed, 100);
            var succeeded = new PortableUpgradeResult(true, InstallId: request.InstallId, TargetDirectory: target, ExecutablePath: executable,
                DisplayVersion: request.Release.TagName,
                // journal 没能删掉（提交标记已落盘）时不算残留文件，只是留了一份可忽略的元数据；
                // 真正可能残留的是删不掉的旧版本目录。
                FilesMayRemain: filesMayRemain || !committed);
            await LogUpgradeAsync(request, target, allowDowngrade, succeeded, lastPhase, downloadEngine, null, null).ConfigureAwait(false);
            return succeeded;
        }
        catch (PortableUpgradeSimulatedCrashException)
        {
            // 故障注入：模拟进程被强杀。此处<em>刻意不做任何还原</em>，
            // 把“备份还在、目标目录已不在、journal 还在”的现场留给启动恢复流程验证。
            throw;
        }
        catch (OperationCanceledException ex) { return await FailAsync(PortableUpgradeErrorCodes.Cancelled, ex).ConfigureAwait(false); }
        catch (UpgradeRequestException ex) { return await FailAsync(ex.Code, ex).ConfigureAwait(false); }
        catch (UpgradePathException ex) { return await FailAsync(PortableUpgradeErrorCodes.UnsafePath, ex).ConfigureAwait(false); }
        catch (InvalidDataException ex) { return await FailAsync(PortableUpgradeErrorCodes.InvalidArchive, ex).ConfigureAwait(false); }
        catch (UnauthorizedAccessException ex) { return await FailAsync(PortableUpgradeErrorCodes.AccessDenied, ex).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        { return await FailAsync(PortableUpgradeErrorCodes.IoFailed, ex).ConfigureAwait(false); }
        catch (Exception ex) { return await FailAsync(PortableUpgradeErrorCodes.Failed, ex).ConfigureAwait(false); }
        finally
        {
            // 只清理本进程自己创建、且位于安装根目录之下的暂存目录。
            // 备份与 journal 一律交给还原逻辑处置：在这里删掉它们就等于毁掉用户的上一个可用版本。
            if (stage is not null && root is not null) TryDeleteOwned(stage, StagePrefix, root);
            _gate.Release();
        }

        /// <summary>
        /// 失败收尾。返回码描述<em>最严重</em>的既成事实：还原成功就报原始失败原因并标记
        /// <c>FilesRestored</c>；还原也失败则报 <see cref="PortableUpgradeErrorCodes.RollbackFailed"/>——
        /// 此时用户的安装可能已被破坏，绝不能只报一句“io 失败”掩盖这一点。
        /// 还原失败时备份与 journal 都留在原处，交由启动恢复流程重试；这里绝不删除它们。
        /// </summary>
        async Task<PortableUpgradeResult> FailAsync(string code, Exception? exception = null)
        {
            var restored = false;
            if (backupStarted && journal is not null && root is not null)
            {
                var outcome = await RestorePreviousAsync(journal, root, reRegister: true, CancellationToken.None)
                    .ConfigureAwait(false);
                restored = outcome.Restored && outcome.ErrorCode is null;
            }
            else if (journal is not null)
            {
                // 目标目录还没被改动过，没有任何东西需要换回：直接撤掉 journal。
                await DeleteMetadataAsync(GetJournalPath(request.InstallId), CancellationToken.None).ConfigureAwait(false);
            }
            var filesMayRemain = backupStarted && !restored;
            var failed = new PortableUpgradeResult(false, backupStarted && !restored ? PortableUpgradeErrorCodes.RollbackFailed : code,
                request?.InstallId, target, FilesRestored: restored, FilesMayRemain: filesMayRemain);
            await LogUpgradeAsync(request, target, allowDowngrade, failed, lastPhase, downloadEngine, downloadErrorCode, exception).ConfigureAwait(false);
            return failed;
        }
    }

    private Task LogUpgradeAsync(PortableUpgradeRequest? request, string? target, bool isRollback,
        PortableUpgradeResult result, PortableUpgradePhase phase, DownloadEngine? downloadEngine,
        string? downloadErrorCode, Exception? exception)
    {
        if (_operationLog is null) return Task.CompletedTask;
        var action = isRollback
            ? (result.Succeeded ? OperationLog.ActionRollback : OperationLog.ActionRollbackFailed)
            : (result.Succeeded ? OperationLog.ActionUpgrade : OperationLog.ActionUpgradeFailed);
        var parts = new List<string>(7);
        if (request?.Asset?.Name is { Length: > 0 } assetName) parts.Add("asset=" + assetName);
        parts.Add("phase=" + phase);
        if (downloadEngine is { } engine) parts.Add("engine=" + engine);
        if (downloadErrorCode is { Length: > 0 }) parts.Add("downloadError=" + downloadErrorCode);
        if (result.FilesRestored) parts.Add("filesRestored=true");
        if (result.FilesMayRemain) parts.Add("filesMayRemain=true");
        if (exception is not null) parts.Add("exception=" + exception.GetType().Name);
        return _operationLog.AppendAsync(new OperationLogEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            Action = action,
            DisplayName = request?.App?.DisplayName ?? string.Empty,
            Publisher = request?.App?.Owner,
            Version = request?.Release?.TagName,
            Path = target,
            Outcome = result.Succeeded ? "succeeded" : (result.ErrorCode ?? PortableUpgradeErrorCodes.Failed),
            Detail = parts.Count > 0 ? string.Join("; ", parts) : null,
        });
    }

    private static string? SafeDownloadErrorCode(string? code) => code switch
    {
        null => null,
        DownloadErrorCodes.NoTargetDirectory or DownloadErrorCodes.TargetNotWritable
            or DownloadErrorCodes.UnsupportedSource or DownloadErrorCodes.NetworkError
            or DownloadErrorCodes.HttpStatusError or DownloadErrorCodes.Cancelled
            or DownloadErrorCodes.Aria2NotConfigured or DownloadErrorCodes.Aria2NotFound
            or DownloadErrorCodes.Aria2Failed or DownloadErrorCodes.Aria2TimedOut
            or DownloadErrorCodes.InvalidPeerSource or DownloadErrorCodes.PeerNotSupported
            or DownloadErrorCodes.InvalidResponse or DownloadErrorCodes.LengthMismatch
            or DownloadErrorCodes.ChecksumMismatch or DownloadErrorCodes.InvalidVerification => code,
        _ => "download_failed",
    };

    /// <summary>
    /// 启动恢复：把每一条遗留 journal 对应的备份换回原位，并写回旧登记。可在应用启动时直接调用。
    /// 没有遗留时返回全零计数；任何单条失败都不影响其它条目，也不会删除无法确认的路径。
    /// 与更新/回滚共用同一把进程内互斥锁。
    /// </summary>
    public async Task<PortableRecoveryResult> RecoverAsync(CancellationToken ct = default)
    {
        var directory = Path.Combine(_dataDirectory, JournalDirectoryName);
        if (!Directory.Exists(directory)) return PortableRecoveryResult.Nothing;
        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
            return new(0, 0, 0, 0, [PortableUpgradeErrorCodes.Busy]);
        try
        {
            string[] entries;
            try { entries = Directory.GetFiles(directory, "*.json"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { return new(1, 0, 0, 1, [PortableUpgradeErrorCodes.RecoveryFailed]); }
            var examined = 0;
            var restored = 0;
            var cleaned = 0;
            var failed = 0;
            var codes = new List<string>();
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                examined++;
                PortableUpgradeJournal? journal;
                try { journal = await ReadMetadataAsync<PortableUpgradeJournal>(entry, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { failed++; codes.Add(PortableUpgradeErrorCodes.RecoveryJournalInvalid); continue; }
                // journal 内容必须自证：安装 ID 合法，且它确实就是按该 ID 推导出来的那一个文件。
                if (journal is null || !ValidText(journal.InstallId, 256)
                    || !string.Equals(GetJournalPath(journal.InstallId), entry, StringComparison.OrdinalIgnoreCase))
                {
                    failed++;
                    codes.Add(PortableUpgradeErrorCodes.RecoveryJournalInvalid);
                    continue;
                }
                // 旧版 journal 没有把暂存/备份/中间目录与安装绑定，无法证明这些路径的归属。
                // 本服务不猜：原样保留 journal 与备份，如实报告需要人工核对，绝不自动处理旧数据。
                if (journal.SchemaVersion < JournalSchemaVersion)
                {
                    failed++;
                    codes.Add(PortableUpgradeErrorCodes.RecoveryLegacyJournal);
                    continue;
                }
                if (journal.SchemaVersion != JournalSchemaVersion)
                {
                    failed++;
                    codes.Add(PortableUpgradeErrorCodes.RecoveryJournalInvalid);
                    continue;
                }
                string root;
                try { root = ResolveRoot(); }
                catch (Exception) { failed++; codes.Add(PortableUpgradeErrorCodes.UnsafePath); continue; }
                // 单条失败绝不能中断其余条目：一条 journal 的属性读取失败，不应该让别的应用
                // 永远停在未恢复状态。
                RestoreOutcome outcome;
                try
                {
                    outcome = await RestorePreviousAsync(journal, root, reRegister: true, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Trace.WriteLine(ex);
                    failed++;
                    codes.Add(PortableUpgradeErrorCodes.RecoveryFailed);
                    continue;
                }
                if (outcome.ErrorCode is not null) { failed++; codes.Add(outcome.ErrorCode); continue; }
                if (outcome.Restored) restored++; else cleaned++;
            }
            return new PortableRecoveryResult(examined, restored, cleaned, failed, codes);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// 用户显式触发的回退：<b>重新安装上一个版本</b>——在软件源里找到比当前版本更旧的最近一版，
    /// 优先用下载缓存、否则在线下载，然后按更新同一套流程整体替换。不保留任何本地旧目录备份。
    /// 若软件源里已没有更旧版本、或目录读不出来，明确返回不可回退，绝不猜测一个版本出来。
    /// </summary>
    public async Task<PortableRollbackResult> RollbackAsync(string installId, CancellationToken ct = default)
    {
        if (!ValidText(installId, 256)) return new(false, PortableUpgradeErrorCodes.RollbackInstallationNotFound);
        if (ct.IsCancellationRequested) return new(false, PortableUpgradeErrorCodes.Cancelled);
        try
        {
            // 上次更新/回退若被打断，先让启动恢复把现场收尾；收尾失败就如实报告，不覆盖恢复依据。
            if (HasPendingRecovery(installId))
            {
                var recovery = await RecoverAsync(ct).ConfigureAwait(false);
                if (recovery.Failed > 0) return new(false, PortableUpgradeErrorCodes.RollbackIncomplete, installId);
            }

            InstallRecord? receipt;
            try { receipt = await _launcher.GetAsync(installId, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return new(false, PortableUpgradeErrorCodes.ScanFailed, installId); }
            if (receipt is null) return new(false, PortableUpgradeErrorCodes.RollbackInstallationNotFound, installId);
            if (!StoreOwnedInstallation.OwnsExtractedFiles(receipt))
                return new(false, PortableUpgradeErrorCodes.RollbackNotPortable, installId);

            // 上一个版本来自软件源的真实发行版；没有更旧版本就明确不可回退。
            var candidate = await FindRollbackCandidateAsync(installId, ct).ConfigureAwait(false);
            if (candidate.Candidate is not { } previous)
                return new(false, MapRollbackSourceError(candidate.ErrorCode), installId);

            // 回退 = 重新安装旧版本：复用更新流程，仅允许降级；成功后同样删除被替换下来的新版本目录。
            var update = await UpdateAsync(new PortableUpgradeRequest
            {
                InstallId = installId, App = previous.App, Release = previous.Release, Asset = previous.Asset,
                ExecutableRelativePath = previous.ExecutableRelativePath, PreservePaths = previous.PreservePaths,
            }, progress: null, chooseExecutable: null, ct: ct, allowDowngrade: true).ConfigureAwait(false);
            if (update.Succeeded)
                return new(true, InstallId: installId, TargetDirectory: update.TargetDirectory,
                    ExecutablePath: update.ExecutablePath, DisplayVersion: update.DisplayVersion,
                    FilesMayRemain: update.FilesMayRemain);
            return new(false, update.ErrorCode switch
            {
                PortableUpgradeErrorCodes.AlreadyCurrent or PortableUpgradeErrorCodes.NotAnUpgrade
                    or PortableUpgradeErrorCodes.CandidateNotFound => PortableUpgradeErrorCodes.RollbackNotAvailable,
                _ => update.ErrorCode,
            }, installId, FilesMayRemain: update.FilesMayRemain);
        }
        // 与 UpdateAsync 同样处理故障注入：它代表“进程在此处被强杀”，不能被下面的通用 catch 吞掉。
        catch (PortableUpgradeSimulatedCrashException) { throw; }
        catch (OperationCanceledException) { return new(false, PortableUpgradeErrorCodes.Cancelled, installId); }
        catch (UpgradePathException) { return new(false, PortableUpgradeErrorCodes.RollbackUnsafePath, installId); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return new(false, PortableUpgradeErrorCodes.RollbackIncomplete, installId); }
        catch (Exception) { return new(false, PortableUpgradeErrorCodes.RollbackIncomplete, installId); }
    }

    /// <summary>回退候选查询的失败码映射为回退结果码，保持“目录读不出”与“确实没有更旧版本”可区分。</summary>
    private static string MapRollbackSourceError(string? code) => code switch
    {
        PortableUpgradeErrorCodes.CatalogUnavailable => PortableUpgradeErrorCodes.CatalogUnavailable,
        PortableUpgradeErrorCodes.ScanFailed => PortableUpgradeErrorCodes.ScanFailed,
        PortableUpgradeErrorCodes.NotPortable => PortableUpgradeErrorCodes.RollbackNotPortable,
        PortableUpgradeErrorCodes.PendingJournal => PortableUpgradeErrorCodes.RollbackIncomplete,
        _ => PortableUpgradeErrorCodes.RollbackNotAvailable,
    };

    /// <summary>
    /// 把一条 journal 描述的备份换回原位，并按需写回旧登记。
    /// 它<em>只</em>改动 journal 里记录的受管路径，且每条路径都必须先证明是安装根目录的直接子目录。
    /// <paramref name="ct"/> 只在进入时检查一次：一旦开始替换就必须走完，
    /// 否则会留下半新半旧的目录——那比“多花几百毫秒”糟糕得多。
    /// </summary>
    private async Task<RestoreOutcome> RestorePreviousAsync(PortableUpgradeJournal journal, string root,
        bool reRegister, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // 已提交的 journal 只是没删掉的元数据：文件与登记都已是新版本，绝不能把它“还原”回旧版本。
        // 新机制不保留备份，因此这里顺带删掉可能残留的旧版本目录（只删属于这条安装的受管目录）。
        if (journal.Completed)
        {
            TryDeleteOwnedName(journal.BackupDir, BackupPrefix, journal.InstallId, root);
            await DeleteMetadataAsync(GetJournalPath(journal.InstallId), CancellationToken.None).ConfigureAwait(false);
            return new(false, false, null);
        }

        // ── 变更前必须完成全部身份校验 ──────────────────────────────────────────
        // 只做“是根目录的直接子目录”检查是不够的：一个被改成邻居名字的 journal 依然满足它，
        // 却会让本服务移动/删除邻居的目录。因此这里先证明：这条 journal 描述的就是它自称的那条安装。
        var validated = await ValidateJournalAuthorityAsync(journal, root).ConfigureAwait(false);
        if (validated is null) return new(false, false, PortableUpgradeErrorCodes.RollbackUnsafePath);
        var (target, backup) = validated.Value;
        // 暂存目录同样必须证明属于这条安装，且必须与备份是同一次操作的产物（同一个操作后缀）。
        // 否则一份把 stageDir 改成“别的安装的暂存目录”的 journal，就能借清理之名删掉别人的目录。
        var stage = ValidateOwnedName(journal.StageDir, root, StagePrefix, journal.InstallId);
        if (stage is not null && SameOperationSuffix(stage, backup, StagePrefix, BackupPrefix))
            TryDeleteOwnedName(stage, StagePrefix, journal.InstallId, root);

        var filesMayRemain = false;
        var restored = false;
        // 还原过程中被挪开的那个目录。它必须在 Move 之前就落到 journal 上：
        // 否则“已经挪走、还没记下来”的那一瞬间崩溃，这一份就成了无人认领的残留——
        // 恢复流程既不知道它存在，也无从判断它属于谁。先记后动，因此可重入。
        var replaced = journal.ReplacedDir;
        if (Directory.Exists(backup))
        {
            // 把当前（可能是新版本）目录挪到一边而不是直接删除：换回失败时还要把它放回去。
            if (Directory.Exists(target))
            {
                // 已记录过目标位置（上次到这里崩溃过）就复用它，不新建：保持幂等。
                var destination = replaced is not null
                    && ValidateOwnedName(replaced, root, ReplacedPrefix, journal.InstallId) is { } ownedReplaced
                        ? ownedReplaced
                        : Path.Combine(root, OwnedName(ReplacedPrefix, journal.InstallId, NewOperationSuffix()));
                if (!SamePath(destination, replaced ?? string.Empty))
                {
                    try
                    {
                        await WriteMetadataAsync(GetJournalPath(journal.InstallId), journal with { ReplacedDir = destination },
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // 记录不下来就绝不移动：一个文件都还没动，状态与开始前一致。
                        Trace.WriteLine(ex);
                        return new(false, false, PortableUpgradeErrorCodes.RollbackFailed);
                    }
                    replaced = destination;
                }
                // 只有“记录里的位置还没有目录”时才真正移动。若它已经存在，说明上一次到这里之后
                // 就崩溃了（记录已落盘、移动已完成），直接沿用即可，绝不重复移动。
                if (!Directory.Exists(replaced))
                {
                    try { Directory.Move(target, replaced!); }
                    catch (Exception ex) { Trace.WriteLine(ex); return new(false, false, PortableUpgradeErrorCodes.RollbackFailed); }
                }
            }
            // 故障注入点：在“当前版本已挪开、登记还没写回”之间模拟崩溃。
            // 生产传 null，因此这一行不影响任何真实流程。
            await CheckpointAsync(PortableUpgradePhase.Registering, ct).ConfigureAwait(false);
            try { Directory.Move(backup, target); }
            catch (Exception ex)
            {
                Trace.WriteLine(ex);
                if (replaced is not null && !Directory.Exists(target) && Directory.Exists(replaced))
                {
                    try { Directory.Move(replaced, target); }
                    catch (Exception inner) { Trace.WriteLine(inner); }
                }
                return new(false, false, PortableUpgradeErrorCodes.RollbackFailed);
            }
            restored = true;
        }

        if (reRegister)
        {
            var displayName = ValidText(journal.PreviousDisplayName, 200) ? journal.PreviousDisplayName : "Application";
            try
            {
                await _launcher.RegisterCompletedInstallAsync(journal.PreviousReceipt, displayName, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 文件已是旧版本，但登记没写回。journal 必须留在原处：它记录了 ReplacedDir，
                // 下一次恢复据此清理，绝不谎报已还原，也绝不假装没有残留。
                Trace.WriteLine(ex);
                return new(restored, filesMayRemain, PortableUpgradeErrorCodes.ReceiptRestoreFailed);
            }
        }

        // 只有登记确实写回成功（或本次不需要写回）之后，才允许清掉被替换下来的目录。
        // 顺序颠倒会造成最坏的结果：登记失败 + 新版本文件已被删除 = 两个版本都没了。
        if (replaced is not null && !TryDeleteOwnedName(replaced, ReplacedPrefix, journal.InstallId, root))
            filesMayRemain = true;
        await DeleteMetadataAsync(GetJournalPath(journal.InstallId), CancellationToken.None).ConfigureAwait(false);
        return new(restored, filesMayRemain, null);
    }

    /// <summary>
    /// 证明一条 journal 的权威性：它自称的安装确实存在、确实是本程序解包的便携安装，
    /// 且 journal 里记录的目标目录<em>正是</em>那条登记的目标目录。三条都通过才返回规范化路径。
    /// <para>
    /// 这是所有移动/删除动作的前置条件。缺少它，一份被篡改的 journal 只要把自己的目录名改成
    /// 邻居的名字，就能让本服务去搬动邻居的目录。
    /// </para>
    /// </summary>
    private async Task<(string Target, string Backup)?> ValidateJournalAuthorityAsync(PortableUpgradeJournal journal,
        string root)
    {
        if (!ValidText(journal.InstallId, 256)) return null;
        // journal 里记录的旧登记必须自证清白：同一条安装 ID，且确实是本程序解包的便携/绿色安装。
        if (journal.PreviousReceipt is null || !SameText(journal.PreviousReceipt.InstallId, journal.InstallId)
            || !StoreOwnedInstallation.OwnsExtractedFiles(journal.PreviousReceipt)) return null;
        var target = ValidateOwnedChild(journal.TargetDir, root, null);
        // 备份目录必须能证明属于这条安装（前缀 + 代际标记 + 操作后缀），而不只是“带备份前缀”。
        var backup = ValidateOwnedName(journal.BackupDir, root, BackupPrefix, journal.InstallId);
        if (target is null || backup is null) return null;
        if (!SamePath(target, journal.TargetDir) || !SamePath(backup, journal.BackupDir)) return null;
        // 已被挪开的那个目录同样必须属于这条安装；否则一律视为记录不可信。
        if (journal.ReplacedDir is { } replaced
            && ValidateOwnedName(replaced, root, ReplacedPrefix, journal.InstallId) is null) return null;
        // 旧登记自己声明的目标必须与 journal 的目标一致：两者不一致说明记录被拼凑过。
        if (!SamePath(target, journal.PreviousReceipt.TargetDir ?? string.Empty)) return null;
        // 若这一条安装当前仍有登记，它必须仍然是同一条安装、同一个目标目录。
        InstallRecord? current;
        try { current = await _launcher.GetAsync(journal.InstallId, CancellationToken.None).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        catch (Exception) { return null; }
        if (current is not null && (current.AppId != journal.PreviousReceipt.AppId
            || !SamePath(current.TargetDir ?? string.Empty, target))) return null;
        return (target, backup);
    }

    private sealed record RestoreOutcome(bool Restored, bool FilesMayRemain, string? ErrorCode);

    private static void ValidateRequest(PortableUpgradeRequest request)
    {
        if (request is null) throw new UpgradeRequestException(PortableUpgradeErrorCodes.InvalidRequest);
        if (request.App is not { } app || request.Release is not { } release || request.Asset is not { } asset
            || !ValidText(request.InstallId, 256)
            || app.Id.SourceId.Value == Guid.Empty || string.IsNullOrWhiteSpace(app.Id.PackageId.Value)
            || app.SourceRevision <= 0 || string.IsNullOrWhiteSpace(app.DisplayName) || app.DisplayName.Length > 200
            || !Regex.IsMatch(app.Owner ?? "", "^[A-Za-z0-9-]+$") || !Regex.IsMatch(app.Repo ?? "", "^[A-Za-z0-9_.-]+$")
            || app.Repo is "." or ".." || release.AppId != app.Id || release.Draft
            || string.IsNullOrWhiteSpace(release.Key) || release.Key.Length > 256
            || string.IsNullOrWhiteSpace(release.TagName) || release.TagName.Length > 256
            || asset.ReleaseKey != release.Key || string.IsNullOrWhiteSpace(asset.InstallerId) || asset.InstallerId.Length > 256
            || release.Assets.Count(a => a == asset) != 1 || release.Assets.Count(a => a.InstallerId == asset.InstallerId) != 1
            || !SafeSegment(asset.Name) || asset.Size < 0
            || !Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            throw new UpgradeRequestException(PortableUpgradeErrorCodes.InvalidRequest);
        if (!string.IsNullOrWhiteSpace(asset.Digest)) _ = NormalizeDigest(asset.Digest);
        var extension = Path.GetExtension(asset.Name).ToLowerInvariant();
        var architecture = RuntimeInformation.OSArchitecture switch
        { Architecture.Arm64 => Arch.Arm64, Architecture.X86 => Arch.X86, _ => Arch.Amd64 };
        if (extension == ".zip")
        {
            // 与安装流程完全同一套资产选择策略：linux/macos/符号包等一律不进入便携更新。
            var probe = asset with
            { Name = Path.GetFileNameWithoutExtension(asset.Name) + "-windows-portable" + extension, Installer = InstallerKind.Portable };
            if (DefaultAssetSelectionPolicy.Select(new[] { probe }, architecture, $"{app.Owner}/{app.Repo}") is null)
                throw new UpgradeRequestException(PortableUpgradeErrorCodes.UnsupportedAsset);
        }
        else if (extension == ".exe")
        {
            // 只要不是明确的便携单文件产物，就不把 .exe 当成可解包的更新包：
            // 那更可能是安装器，而本服务绝不执行候选包里的任何程序。
            if (asset.Kind != AssetKind.PortableExe
                && !DefaultAssetSelectionPolicy.IsRecognizedPortable(asset, $"{app.Owner}/{app.Repo}"))
                throw new UpgradeRequestException(PortableUpgradeErrorCodes.UnsupportedAsset);
        }
        else throw new UpgradeRequestException(PortableUpgradeErrorCodes.UnsupportedAsset);
        if (request.ExecutableRelativePath is { } entry)
        {
            if (entry.Replace('\\', '/').Split('/').Any(part => !SafeSegment(part))
                || !Path.GetExtension(entry).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new UpgradeRequestException(PortableUpgradeErrorCodes.InvalidRequest);
        }
    }

    private static async Task<string> VerifyDownloadAsync(string package, Asset asset, CancellationToken ct)
    {
        await using var stream = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        // 不信任下载器的结论：长度与 SHA-256 在这里独立重算一遍。
        if (stream.Length == 0 || asset.Size > 0 && stream.Length != asset.Size)
            throw new UpgradeRequestException(PortableUpgradeErrorCodes.LengthMismatch);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(asset.Digest) && !string.Equals(hash, NormalizeDigest(asset.Digest), StringComparison.OrdinalIgnoreCase))
            throw new UpgradeRequestException(PortableUpgradeErrorCodes.ChecksumMismatch);
        return hash;
    }

    private static string NormalizeDigest(string value)
    {
        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) value = value[7..];
        if (!Regex.IsMatch(value, "^[a-fA-F0-9]{64}$")) throw new UpgradeRequestException(PortableUpgradeErrorCodes.InvalidDigest);
        return value;
    }

    private static async Task ExtractAsync(string package, string stage, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(package);
        if (zip.Entries.Count > MaximumEntries) throw new UpgradeRequestException(PortableUpgradeErrorCodes.ArchiveLimit);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            var directory = name.EndsWith('/');
            var parts = (directory ? name[..^1] : name).Split('/');
            var mode = (entry.ExternalAttributes >> 16) & 0xf000;
            // 只接受普通文件/目录：链接、设备、FIFO、重复路径一律拒绝，避免解包写出暂存目录之外。
            if (parts.Any(p => !SafeSegment(p)) || mode is 0xa000 or 0x6000 or 0x2000 or 0x1000 or 0xc000
                || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0
                || !paths.Add(string.Join('/', parts))) throw new UpgradeRequestException(PortableUpgradeErrorCodes.UnsafeArchive);
            if (entry.Length < 0 || entry.Length > MaximumExpandedBytes - total)
                throw new UpgradeRequestException(PortableUpgradeErrorCodes.ArchiveLimit);
            total += entry.Length;
            var destination = SafePath(Path.Combine(stage, Path.Combine(parts)));
            if (directory) { Directory.CreateDirectory(destination); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            SafePath(destination);
            await using var source = entry.Open();
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            var buffer = new byte[81920];
            long written = 0;
            int count;
            while ((count = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
            {
                written += count;
                if (written > entry.Length) throw new UpgradeRequestException(PortableUpgradeErrorCodes.ArchiveLimit);
                await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            }
            if (written != entry.Length) throw new UpgradeRequestException(PortableUpgradeErrorCodes.InvalidArchive);
        }
    }

    /// <summary>
    /// 选择新版本的主程序。优先级：显式配置的入口 → 沿用旧版本的入口（同相对路径同名）→ 目录内候选启发式。
    /// 沿用旧入口优先于启发式，因为“更新”的默认期望是替换同一个程序，而不是换一个入口。
    /// </summary>
    private static async Task<string> SelectExecutableAsync(string stage, PortableUpgradeRequest request,
        InstallRecord receipt, Func<IReadOnlyList<string>, CancellationToken, Task<string?>>? choose, CancellationToken ct)
    {
        if (request.ExecutableRelativePath is { } configured) return ValidateConfiguredExecutable(stage, configured, ct);
        if (DeriveRelativeExecutable(receipt) is { } derived)
        {
            ct.ThrowIfCancellationRequested();
            var candidate = SafePath(Path.Combine(stage, derived));
            if (File.Exists(candidate) && IsExecutable(candidate)) return derived;
        }
        var candidates = new List<string>();
        var pending = new Stack<string>();
        pending.Push(SafePath(stage));
        var visited = 0;
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var item in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                if (++visited > MaximumEntries) throw new UpgradeRequestException(PortableUpgradeErrorCodes.ArchiveLimit);
                SafePath(item);
                if (Directory.Exists(item)) { pending.Push(item); continue; }
                var relative = Path.GetRelativePath(stage, item);
                if (Path.GetExtension(item).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                    && !Regex.IsMatch(relative, @"(?i)(^|[\\/_.\- ])(unins\w*|setup|install(?:er)?|update(?:r)?|crash\w*|helper|uninstall\w*)(?=$|[\\/_.\- ])")
                    && IsExecutable(item)) candidates.Add(relative);
            }
        }
        candidates.Sort(StringComparer.OrdinalIgnoreCase);
        if (candidates.Count == 0) throw new UpgradeRequestException(PortableUpgradeErrorCodes.ExecutableMissing);
        if (candidates.Count == 1) return candidates[0];
        static string Key(string value) => Regex.Replace(value, "[^a-z0-9]", "", RegexOptions.IgnoreCase).ToLowerInvariant();
        var strong = candidates.Where(x => Key(Path.GetFileNameWithoutExtension(x)) == Key(request.App.DisplayName)
            || Key(Path.GetFileNameWithoutExtension(x)) == Key(request.App.Repo)).ToArray();
        if (strong.Length == 1) return strong[0];
        if (choose is null) throw new UpgradeRequestException(PortableUpgradeErrorCodes.ExecutableChoiceRequired);
        var selected = await choose(candidates.AsReadOnly(), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (selected is null) throw new UpgradeRequestException(PortableUpgradeErrorCodes.Cancelled);
        if (!candidates.Contains(selected, StringComparer.Ordinal))
            throw new UpgradeRequestException(PortableUpgradeErrorCodes.InvalidExecutableChoice);
        return selected;
    }

    private static string ValidateConfiguredExecutable(string stage, string configured, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var parts = configured.Replace('\\', '/').Split('/');
        if (parts.Any(part => !SafeSegment(part))
            || !Path.GetExtension(configured).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new UpgradeRequestException(PortableUpgradeErrorCodes.InvalidRequest);
        var path = SafePath(Path.Combine(stage, Path.Combine(parts)));
        if (!File.Exists(path)) throw new UpgradeRequestException(PortableUpgradeErrorCodes.ExecutableMissing);
        if (!IsExecutable(path)) throw new UpgradeRequestException(PortableUpgradeErrorCodes.ExecutableInvalid);
        return Path.Combine(parts);
    }

    /// <summary>旧登记里入口相对安装目录的路径；越界、非 .exe 或字段缺失时返回 null（退回启发式）。</summary>
    private static string? DeriveRelativeExecutable(InstallRecord receipt)
    {
        if (string.IsNullOrWhiteSpace(receipt.ExePath) || string.IsNullOrWhiteSpace(receipt.TargetDir)) return null;
        string relative;
        try { relative = Path.GetRelativePath(receipt.TargetDir, receipt.ExePath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return null; }
        var parts = relative.Replace('\\', '/').Split('/');
        if (parts.Length == 0 || parts.Any(part => !SafeSegment(part))) return null;
        if (!Path.GetExtension(relative).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        return Path.Combine(parts);
    }

    /// <summary>
    /// 登记的入口文件必须确实是“目标目录之内的 .exe”。返回 null 表示这条安装已不可更新，
    /// 调用方按“目标缺失”处理，而不是去猜一个别处的程序。
    /// </summary>
    private static string? ResolveExistingExecutable(InstallRecord receipt, string? target)
    {
        if (target is null || string.IsNullOrWhiteSpace(receipt.ExePath) || !Path.IsPathFullyQualified(receipt.ExePath)) return null;
        string executable;
        try { executable = SafePath(receipt.ExePath); }
        catch (UpgradePathException) { return null; }
        if (!executable.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        if (!Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        if (!File.Exists(executable) || !IsExecutable(executable)) return null;
        return executable;
    }

    /// <summary>目标目录必须是安装根目录的直接子目录，且不得带本服务的保留目录名前缀。</summary>
    private static string ValidateTarget(InstallRecord receipt, string root) =>
        ValidateOwnedChild(receipt.TargetDir, root, null) ?? throw new UpgradePathException();

    /// <summary>
    /// 某个安装的代际标记：安装 ID 哈希的前若干字符。它把本服务创建的暂存/备份/中间目录
    /// 与<em>产生它的那条安装</em>绑在一起——仅凭“名字带保留前缀”无法区分是谁的目录，
    /// 一份被改成别的安装暂存名的 journal 就能借它删掉别人的目录。
    /// </summary>
    private static string GenerationToken(string installId) =>
        MetadataKey(installId)[..GenerationTokenLength];

    /// <summary>本服务自建目录的规范名：前缀 + 代际标记 + "-" + 操作后缀。</summary>
    private static string OwnedName(string prefix, string installId, string operationId) =>
        prefix + GenerationToken(installId) + "-" + operationId;

    /// <summary>
    /// 校验一个受管目录确实<em>属于这条安装</em>：是根目录的直接子目录，名字形如
    /// <c>前缀 + 该安装代际标记 + "-" + 32 位十六进制操作后缀</c>。
    /// 只校验前缀是不够的——那只能证明“是本服务建的”，不能证明“是这条安装的”。
    /// </summary>
    private static string? ValidateOwnedName(string? path, string root, string prefix, string installId)
    {
        var full = ValidateOwnedChild(path, root, prefix);
        if (full is null) return null;
        var name = Path.GetFileName(full);
        var expected = prefix + GenerationToken(installId) + "-";
        if (!name.StartsWith(expected, StringComparison.Ordinal)) return null;
        var suffix = name[expected.Length..];
        // 操作后缀必须是纯十六进制且长度固定：既排除拼接，也排除“把别的安装的目录名挪过来”。
        if (suffix.Length != OperationSuffixLength || !suffix.All(Uri.IsHexDigit)) return null;
        return full;
    }

    /// <summary>为一次操作生成新的操作后缀（Guid 的 "N" 形式，恒为 32 位十六进制）。</summary>
    private static string NewOperationSuffix() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// 两个本服务自建目录是否出自同一次操作（同一个操作后缀）。
    /// 暂存与备份由同一次更新创建，因此必须互相印证；不一致说明记录被拼凑过。
    /// </summary>
    private static bool SameOperationSuffix(string left, string right, string leftPrefix, string rightPrefix)
    {
        // 按<em>目录名</em>取后缀：left/right 是完整路径，直接按前缀长度切片会把分隔符也切进来，
        // 于是任何两条路径都可能“相等”。
        var leftName = Path.GetFileName(Path.TrimEndingDirectorySeparator(left));
        var rightName = Path.GetFileName(Path.TrimEndingDirectorySeparator(right));
        if (!leftName.StartsWith(leftPrefix, StringComparison.Ordinal)
            || !rightName.StartsWith(rightPrefix, StringComparison.Ordinal)) return false;
        return string.Equals(leftName[leftPrefix.Length..], rightName[rightPrefix.Length..], StringComparison.Ordinal);
    }

    /// <summary>
    /// 校验一条受管路径：绝对、非 UNC、无重解析点、段名合法，且是安装根目录的直接子目录。
    /// <paramref name="requiredPrefix"/> 非空时还要求目录名带该保留前缀（用于暂存/备份/中间目录）；
    /// 为空时反过来拒绝带任何保留前缀的名字——保留目录永远不会被当成用户的安装目标。
    /// 返回 null 表示不通过，调用方必须放弃，而不是“尽力而为”。
    /// </summary>
    private static string? ValidateOwnedChild(string? path, string root, string? requiredPrefix)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaximumPathLength || path.Any(char.IsControl)) return null;
        string full;
        try { full = SafePath(path); }
        catch (UpgradePathException) { return null; }
        var trimmedRoot = Path.TrimEndingDirectorySeparator(root);
        var parent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(full) ?? string.Empty);
        if (!string.Equals(parent, trimmedRoot, StringComparison.OrdinalIgnoreCase)) return null;
        if (SamePath(full, root)) return null;
        var name = Path.GetFileName(full);
        if (!SafeSegment(name)) return null;
        if (requiredPrefix is not null)
        {
            if (!name.StartsWith(requiredPrefix, StringComparison.Ordinal)) return null;
        }
        else if (name.StartsWith(StagePrefix, StringComparison.Ordinal)
            || name.StartsWith(BackupPrefix, StringComparison.Ordinal)
            || name.StartsWith(ReplacedPrefix, StringComparison.Ordinal)) return null;
        return full;
    }

    /// <summary>
    /// 由旧登记派生新登记。InstallId、AppId、SourceId、PackageId、InstalledAt 一律保持原值：
    /// 更新不是一次新的安装，历史与去重都依赖这些字段不变。
    /// </summary>
    private static InstallRecord BuildUpdatedReceipt(InstallRecord receipt, PortableUpgradeRequest request,
        string hash, string executable) => receipt with
    {
        Source = receipt.Source with
        {
            SourceRevision = request.App.SourceRevision, InstallerId = request.Asset.InstallerId,
            ArtifactUrl = new Uri(request.Asset.DownloadUrl), ArtifactSha256 = hash,
        },
        ReleaseKey = request.Release.Key,
        Version = new Version { Raw = request.Release.TagName, Scheme = VersionScheme.Opaque },
        DisplayVersion = request.Release.TagName,
        ExePath = executable,
        Fingerprint = (receipt.Fingerprint ?? new Fingerprint()) with { AppId = receipt.AppId, AssetSha256 = hash },
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private async Task<string> ResolveDisplayNameAsync(InstallRecord receipt, PortableUpgradeRequest request, CancellationToken ct)
    {
        try
        {
            var items = await _launcher.ListAsync(ct).ConfigureAwait(false);
            var existing = items.FirstOrDefault(item => string.Equals(item.InstallId, receipt.InstallId, StringComparison.Ordinal));
            if (existing is not null && ValidText(existing.DisplayName, 200)) return existing.DisplayName;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // 名字读不出来不能阻断更新：退回候选发布所属应用的显示名。
            Trace.WriteLine(ex);
        }
        return request.App.DisplayName;
    }

    private string GetRollbackRecordPath(string installId) =>
        Path.Combine(_dataDirectory, RollbackDirectoryName, MetadataKey(installId) + ".json");

    /// <summary>journal/保留记录的成员名只用安装 ID 的 SHA-256：安装 ID 本身不参与路径拼接。</summary>
    private static string MetadataKey(string installId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(installId))).ToLowerInvariant();

    private static async Task WriteMetadataAsync<T>(string path, T value, CancellationToken ct)
    {
        byte[] bytes;
        try { bytes = JsonSerializer.SerializeToUtf8Bytes(value, MetadataJson); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        { throw new UpgradeRequestException(PortableUpgradeErrorCodes.JournalFailed); }
        if (bytes.Length > MaximumMetadataBytes) throw new UpgradeRequestException(PortableUpgradeErrorCodes.JournalFailed);
        ct.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(path)!;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            // WriteThrough：journal 必须在返回前真正落盘，否则“崩溃可恢复”就只是承诺。
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new UpgradeRequestException(PortableUpgradeErrorCodes.JournalFailed); }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<T?> ReadMetadataAsync<T>(string path, CancellationToken ct) where T : class
    {
        if (!File.Exists(path)) return null;
        ct.ThrowIfCancellationRequested();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length is <= 0 or > MaximumMetadataBytes)
            throw new UpgradeRequestException(PortableUpgradeErrorCodes.RecoveryJournalInvalid);
        T? value;
        try { value = await JsonSerializer.DeserializeAsync<T>(stream, MetadataJson, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        { throw new UpgradeRequestException(PortableUpgradeErrorCodes.RecoveryJournalInvalid); }
        return Restore(value);
    }

    /// <summary>
    /// 把 JSON 往返读回的记录还原成与写入前一致的值语义。
    /// <para>
    /// 必要性：<see cref="InstallRecord.Shortcuts"/> 与 <see cref="Version.Parts"/> 声明为
    /// <c>IReadOnlyList&lt;T&gt;</c>，反序列化默认给的是 <c>List&lt;T&gt;</c>；而 record 的相等性按成员比较，
    /// <c>List&lt;T&gt;</c> 与 <c>T[]</c> 并不相等。若不归一化，写回登记的“旧登记”会在结构上与原登记不同——
    /// 功能上未必立刻出错，但这种静默的保真度损失会让“原样还原”这句话站不住脚。
    /// </para>
    /// </summary>
    private static T? Restore<T>(T? value) where T : class => value switch
    {
        PortableUpgradeJournal journal => (T)(object)(journal with { PreviousReceipt = Normalize(journal.PreviousReceipt) }),
        _ => value,
    };

    private static InstallRecord Normalize(InstallRecord receipt) => receipt with
    {
        Shortcuts = receipt.Shortcuts?.ToArray() ?? [],
        Version = receipt.Version with { Parts = receipt.Version.Parts?.ToArray() ?? [] },
    };

    /// <summary>删除 journal/保留记录本身。它位于应用数据目录，不属于安装根目录，失败只记 Trace。</summary>
    private static async Task DeleteMetadataAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await Task.Run(() =>
            {
                if (File.Exists(path)) File.Delete(path);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        { Trace.WriteLine(ex); }
    }

    /// <summary>
    /// 本服务唯一的删除入口：只删除“位于安装根目录之下、且目录名带指定保留前缀”的目录。
    /// 任何一项不满足都返回 false 且一个文件都不删。
    /// </summary>
    private static bool TryDeleteOwned(string path, string prefix, string root)
    {
        try
        {
            var owned = ValidateOwnedChild(path, root, prefix);
            if (owned is null) return false;
            if (!Directory.Exists(owned)) return true;
            DeleteTree(owned);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 删除失败（含 TOCTOU 发现的链接）只记 Trace 并如实返回 false，由调用方报告可能残留。
            Trace.WriteLine(ex);
            return false;
        }
    }

    /// <summary>
    /// 只删除“确实属于这条安装”的自建目录。与 <see cref="TryDeleteOwned"/> 的区别是：
    /// 后者只认前缀（“是本服务建的”），这里还要求名字里带该安装的代际标记
    /// （“是这条安装的”）。删除不可逆，因此两个条件都必须满足。
    /// </summary>
    private static bool TryDeleteOwnedName(string path, string prefix, string installId, string root)
    {
        try
        {
            var owned = ValidateOwnedName(path, root, prefix, installId);
            if (owned is null) return false;
            if (!Directory.Exists(owned)) return true;
            DeleteTree(owned);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.WriteLine(ex);
            return false;
        }
    }

    private static void DeleteTree(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            // 预检之后才出现的重解析点（TOCTOU）立即失败，绝不穿透链接删除目录之外的文件。
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) throw new UpgradePathException();
            if (Directory.Exists(entry)) DeleteTree(entry); else File.Delete(entry);
        }
        Directory.Delete(directory, false);
    }

    private string ResolveRoot()
    {
        var raw = _root();
        // 空的安装根目录意味着该实现不管理安装根目录，因此无法证明任何路径归本程序所有。
        if (string.IsNullOrWhiteSpace(raw)) throw new UpgradePathException();
        return SafePath(raw);
    }

    private static bool PathsOverlap(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
        || left.StartsWith(right + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        || right.StartsWith(left + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string SafePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal)) throw new UpgradePathException();
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var rawRoot = Path.GetPathRoot(path)!;
        if (path[rawRoot.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p.Length > 0 && !SafeSegment(p)))
            throw new UpgradePathException();
        if (full[root.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p.Length > 0 && !SafeSegment(p)))
            throw new UpgradePathException();
        for (string? current = full; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new UpgradePathException();
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return full;
    }

    private static bool SafeSegment(string value) => !string.IsNullOrWhiteSpace(value) && value is not ("." or "..")
        && !value.EndsWith('.') && !value.EndsWith(' ') && value.Length <= 255
        && !Regex.IsMatch(value, "[<>:\"/\\\\|?*\\x00-\\x1f]")
        && !Regex.IsMatch(value.Split('.')[0].TrimEnd(' '), "^(CON|PRN|AUX|NUL|CLOCK\\$|COM[0-9¹²³]|LPT[0-9¹²³])$", RegexOptions.IgnoreCase);

    /// <summary>
    /// 只读文件头判定 Windows 可执行文件，与安装流程口径一致：
    /// 不执行任何内容，不足以判定时一律返回 false。
    /// </summary>
    private static bool IsExecutable(string path)
    {
        try
        {
            SafePath(path);
            using var stream = File.OpenRead(path);
            if (stream.Length < 64 || stream.ReadByte() != 'M' || stream.ReadByte() != 'Z') return false;
            stream.Position = 60;
            Span<byte> offsetBytes = stackalloc byte[4];
            if (stream.Read(offsetBytes) != 4) return false;
            var offset = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(offsetBytes);
            if (offset < 64 || offset > stream.Length - 24) return false;
            stream.Position = offset;
            Span<byte> header = stackalloc byte[24];
            if (stream.Read(header) != 24 || header[0] != 'P' || header[1] != 'E' || header[2] != 0 || header[3] != 0) return false;
            var flags = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(header[22..]);
            return (flags & 2) != 0 && (flags & 0x2000) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or UpgradePathException)
        { return false; }
    }

    private static bool ValidText(string? text, int maximum) => !string.IsNullOrWhiteSpace(text)
        && text.Length <= maximum && text == text.Trim() && !text.Any(char.IsControl);

    private static bool SamePath(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static bool SameText(string left, string right) => string.Equals(left, right, StringComparison.Ordinal);

    private static string DownloadCode(string? code) => code switch
    {
        DownloadErrorCodes.Cancelled => PortableUpgradeErrorCodes.Cancelled,
        DownloadErrorCodes.ChecksumMismatch => PortableUpgradeErrorCodes.ChecksumMismatch,
        DownloadErrorCodes.LengthMismatch => PortableUpgradeErrorCodes.LengthMismatch,
        DownloadErrorCodes.InvalidVerification => PortableUpgradeErrorCodes.InvalidDigest,
        _ => PortableUpgradeErrorCodes.DownloadFailed,
    };

    private static void Report(IProgress<PortableUpgradeProgress>? progress, PortableUpgradePhase phase, double? percent = null)
    {
        if (progress is null) return;
        try { progress.Report(new(phase, percent)); }
        catch (Exception) { /* 观察者不能改变更新的所有权与结果。 */ }
    }

    private Task CheckpointAsync(PortableUpgradePhase phase, CancellationToken token) =>
        _checkpoint is null ? Task.CompletedTask : _checkpoint(phase, token);

    private sealed class UpgradeRequestException(string code) : Exception(code) { public string Code { get; } = code; }

    private sealed class UpgradePathException : Exception { }

    private sealed class InlineProgress<T>(Action<T> action) : IProgress<T> { public void Report(T value) => action(value); }
}
