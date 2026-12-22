using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using GitHubStore.App.Services.Download;
using GitHubStore.App.Services.Inventory;
using GitHubStore.App.Services.Preferences;
using GitHubStore.Core.Abstractions;
using GitHubStore.Core.Catalog;
using CatalogApp = GitHubStore.Core.Abstractions.App;

namespace GitHubStore.App.Services.Installation;

public sealed record InstallerProcessRequest(string FileName, IReadOnlyList<string> Arguments,
    string WorkingDirectory, bool UseShellExecute, string? RawArguments = null);
public sealed record InstallerProcessResult(int ExitCode);

/// <summary>External installers are interactive, prefer the configured target, and retain a verified actual directory.</summary>
public sealed class AppInstallService : IAppInstallService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private const int MaximumEntries = 10000;
    private const long MaximumExpandedBytes = 2L * 1024 * 1024 * 1024;
    private readonly IDownloadService _downloads;
    private readonly IManagedAppLauncher _launcher;
    private readonly PreferencesService _preferences;
    private readonly string _dataDirectory;
    private readonly Func<InstallerProcessRequest, CancellationToken, Task<InstallerProcessResult>> _runner;
    private readonly Func<string> _root;
    private readonly PackageCacheService _packageCache;
    private readonly Func<IReadOnlyList<RegisteredUninstaller>> _installedProgramsReader;
    private readonly OperationLog? _operationLog;

    public AppInstallService(IDownloadService downloads, IManagedAppLauncher launcher, PreferencesService preferences,
        string dataDirectory, Func<InstallerProcessRequest, CancellationToken, Task<InstallerProcessResult>>? processRunner = null,
        Func<string>? installRootProvider = null, PackageCacheService? packageCache = null,
        Func<string?>? bsdtarProvider = null,
        Func<IReadOnlyList<RegisteredUninstaller>>? installedProgramsReader = null,
        OperationLog? operationLog = null)
    {
        _downloads = downloads;
        _launcher = launcher;
        _preferences = preferences;
        _dataDirectory = dataDirectory;
        _runner = processRunner ?? RunProcessAsync;
        _installedProgramsReader = installedProgramsReader ?? RegisteredUninstallService.ReadWindowsRegistrations;
        _operationLog = operationLog;
        // Retained for constructor compatibility. A tar executable alone cannot provide a safe
        // pre-extraction contract for 7z entry types, links and expanded byte counts.
        _ = bsdtarProvider;
        _root = installRootProvider ?? (() => StorageLocations.ResolveInstallRoot(preferences.Current));
        // 缓存根与“仅下载”按钮共用同一目录，因此“先下载、后安装”能真正复用同一份文件。
        _packageCache = packageCache ?? new PackageCacheService(
            () => StorageLocations.ResolveCacheDirectory(preferences.Current, dataDirectory));
    }

    public string GetTargetDirectory(CatalogApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var root = SafePath(_root());
        var name = Regex.Replace(app.DisplayName ?? "", "[<>:\"/\\\\|?*\\x00-\\x1f]", "_").Trim().TrimEnd('.', ' ');
        if (name.Length > 80) name = name[..80].TrimEnd('.', ' ');
        if (!SafeSegment(name)) name = "App_" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(app.Id.ToString())))[..16];
        return SafePath(Path.Combine(root, name));
    }

    public async Task<AppInstallResult> InstallAsync(AppInstallRequest request, IProgress<AppInstallProgress>? progress = null,
        Func<IReadOnlyList<string>, CancellationToken, Task<string?>>? chooseExecutable = null, CancellationToken ct = default,
        string? upgradeInstallId = null)
    {
        if (ct.IsCancellationRequested) return new(false, "install_cancelled");
        if (!await Gate.WaitAsync(0).ConfigureAwait(false)) return new(false, "install_busy");
        // packageDirectory 是安装包所在的持久缓存槽，仅用作安装器的工作目录；安装流程不会删除它。
        string? target = null, packageDirectory = null, stage = null;
        bool committed = false, externalStarted = false, externalFinished = false;
        // 从安装包本身读到的权威事实：产品码用于卸载，安装根属性用于预填向导。
        string? productCode = null;
        string? registeredUninstallKey = null;
        string? recordedUninstallString = null;
        bool prefilledInstallRoot = false;
        var installerKind = InstallerKind.Unknown;
        var operationId = Guid.NewGuid().ToString("N");
        var startedAt = DateTimeOffset.UtcNow;
        var lastPhase = AppInstallPhase.Preparing;
        string? downloadErrorCode = null;
        DownloadEngine? downloadEngine = null;
        int? installerExitCode = null;
        string? exceptionType = null;
        AppInstallResult BuildFailure(string code) => new(false, code, target, FilesMayRemain: externalStarted || committed,
            Diagnostic: new InstallDiagnostic
            {
                OperationId = operationId, AppName = request?.App?.DisplayName ?? string.Empty,
                Version = request?.Release?.TagName ?? string.Empty, AssetName = request?.Asset?.Name ?? string.Empty,
                Phase = lastPhase, ErrorCode = code, DownloadErrorCode = downloadErrorCode,
                DownloadEngine = downloadEngine, InstallerExitCode = installerExitCode,
                ExternalInstallerStarted = externalStarted, ExternalInstallerFinished = externalFinished,
                FilesMayRemain = externalStarted || committed, StartedAt = startedAt, FailedAt = DateTimeOffset.UtcNow,
            });
        async Task<AppInstallResult> FailAsync(string code)
        {
            var failure = BuildFailure(code);
            await LogInstallAsync(request, target, upgradeInstallId is not null, failure, exceptionType).ConfigureAwait(false);
            return failure;
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            Report(AppInstallPhase.Preparing);
            ValidateRequest(request);
            var app = request.App;
            var asset = request.Asset;
            installerKind = asset.Installer;
            var snapshot = _preferences.Current;
            var extension = Path.GetExtension(asset.Name).ToLowerInvariant();
            var portable = request.PackagePolicy?.InstallFormat switch
            {
                PackageInstallFormat.PortableArchive or PackageInstallFormat.PortableExecutable => true,
                PackageInstallFormat.Installer => false,
                _ => extension == ".zip" || asset.Kind == AssetKind.PortableExe
                    || DefaultAssetSelectionPolicy.IsRecognizedPortable(asset, $"{app.Owner}/{app.Repo}"),
            };
            target = GetTargetDirectory(app);
            // 安装器应用内升级：允许覆盖已有安装，并沿用原安装 ID，让登记原地更新而不是被判为重复。
            var upgrade = !string.IsNullOrWhiteSpace(upgradeInstallId);
            InstallRecord? existingReceipt = null;
            if (upgrade)
            {
                try { existingReceipt = await _launcher.GetAsync(upgradeInstallId!, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { existingReceipt = null; }
                if (existingReceipt is not null && !string.IsNullOrWhiteSpace(existingReceipt.TargetDir))
                {
                    try { target = Path.TrimEndingDirectorySeparator(SafePath(existingReceipt.TargetDir)); }
                    catch (InstallException) { /* 回退到默认目标目录 */ }
                }
            }
            if (portable && Exists(target) && !upgrade) return await FailAsync("install_target_exists").ConfigureAwait(false);
            if (!upgrade && (await _launcher.ListAsync(ct).ConfigureAwait(false)).Any(x => x.AppId == app.Id
                || string.Equals(x.InstallDirectory, target, StringComparison.OrdinalIgnoreCase))) return await FailAsync("install_already_installed").ConfigureAwait(false);
            // System tar cannot prove entry types, link targets and expanded sizes before
            // writing files. Fail closed before touching the cache or starting a download.
            if (extension == ".7z") return await FailAsync("install_7z_unsupported").ConfigureAwait(false);
            // 缓存目录与安装目录必须互不包含，避免把安装产物当缓存清掉，反之亦然。
            await using var cacheLease = await _packageCache.AcquireAsync(ct).ConfigureAwait(false);
            var packageCache = cacheLease.Cache;
            var cacheRoot = SafePath(packageCache.Root);
            EnsureCacheIsolation(target, cacheRoot);
            Directory.CreateDirectory(cacheRoot);
            SafePath(cacheRoot);
            var package = packageCache.TryResolvePath(new Uri(asset.DownloadUrl), asset.Name);
            if (package is null) return await FailAsync("install_unsafe_path").ConfigureAwait(false);
            Directory.CreateDirectory(Path.GetDirectoryName(package)!);
            SafePath(package);
            packageDirectory = Path.GetDirectoryName(package)!;
            var cached = await packageCache.FindVerifiedAsync(new Uri(asset.DownloadUrl), asset.Name,
                asset.Size > 0 ? asset.Size : null, asset.Digest, ct).ConfigureAwait(false);
            if (cached is not null)
            {
                // 已下载且校验通过：不再联网，直接复用缓存的安装包。
                downloadEngine = snapshot.DownloadEngine;
                Report(AppInstallPhase.UsingCache, 100);
            }
            else
            {
                await packageCache.PrepareDownloadAsync(new Uri(asset.DownloadUrl), asset.Name, ct).ConfigureAwait(false);
                var downloadRequest = new DownloadRequest
                {
                    Source = new Uri(asset.DownloadUrl), TargetPath = package, FileName = asset.Name,
                    ExpectedSize = asset.Size > 0 ? asset.Size : null, ExpectedSha256 = asset.Digest,
                    Engine = snapshot.DownloadEngine, UseAccelerator = snapshot.UseAccelerator,
                };
                Report(AppInstallPhase.Downloading);
                var downloadProgress = new InlineProgress<DownloadProgress>(p => Report(AppInstallPhase.Downloading, p.Total > 0 ? p.Fraction * 100 : null));
                var downloaded = _downloads is ConfiguredDownloadService configured
                    ? await configured.DownloadWithSnapshotAsync(downloadRequest, snapshot, downloadProgress, ct).ConfigureAwait(false)
                    : await _downloads.DownloadAsync(downloadRequest, downloadProgress, ct).ConfigureAwait(false);
                downloadErrorCode = SafeDownloadErrorCode(downloaded.ErrorCode);
                downloadEngine = downloaded.Engine;
                ct.ThrowIfCancellationRequested();
                if (!downloaded.Succeeded) return await FailAsync(DownloadCode(downloaded.ErrorCode)).ConfigureAwait(false);
                SafePath(package);
                if (!File.Exists(package) || !string.Equals(downloaded.OutputPath, package, StringComparison.OrdinalIgnoreCase))
                    return await FailAsync("install_download_failed").ConfigureAwait(false);
            }
            var hash = await VerifyDownloadAsync(package, asset, ct).ConfigureAwait(false);
            if (cached is null)
            {
                try
                {
                    await packageCache.RecordCompletedAsync(new Uri(asset.DownloadUrl), asset.Name,
                        asset.Size > 0 ? asset.Size : null, asset.Digest, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { System.Diagnostics.Trace.WriteLine("Package retained; its cache verification record could not be saved."); }
            }
            string relative;
            bool restart = false;
            if (portable)
            {
                var root = SafePath(Path.GetDirectoryName(target)!);
                Directory.CreateDirectory(root);
                SafePath(root);
                stage = Path.Combine(root, ".githubstore-stage-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stage);
                if (extension == ".zip")
                {
                    Report(AppInstallPhase.Extracting);
                    await ExtractAsync(package, stage, ct).ConfigureAwait(false);
                }
                else File.Copy(package, Path.Combine(stage, asset.Name), overwrite: false);
                Report(AppInstallPhase.Verifying);
                relative = await SelectExecutableAsync(stage, app, chooseExecutable, ct, request.PackagePolicy?.ExecutableRelativePath,
                    DeriveRelativeExecutable(existingReceipt)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                SafePath(target);
                if (Exists(target)) return await FailAsync("install_target_exists").ConfigureAwait(false);
                Directory.Move(stage, target);
                stage = null;
                committed = true;
            }
            else
            {
                if (extension == ".exe" && !IsExecutable(package)) return await FailAsync("install_executable_invalid").ConfigureAwait(false);
                // The installer owns its destination; pre-creating our suggested root can
                // fail on C:\ even when the wizard installs successfully under the user's profile.
                ct.ThrowIfCancellationRequested();
                InstallerProcessRequest processRequest;
                var silentUpgrade = upgrade && snapshot.PreferSilentInstallerUpgrades;
                if (extension == ".msi")
                {
                    // 只读检查安装包本身，找出“公开”的安装根目录属性，让向导预填应用的目标目录。
                    // 检查是防御性的：读不到就退回原来的行为（不预填、由用户在向导里选择），
                    // 绝不臆造属性名——私有属性从命令行设置无效，猜错只会静默忽略。
                    var inspection = InspectMsi(package, ct);
                    productCode = inspection.ProductCode;
                    var arguments = new List<string> { "/i", package, "/norestart" };
                    if (silentUpgrade) arguments.Add("/qn");
                    if (inspection.InstallRootProperty is { } rootProperty)
                    {
                        // 形如 INSTALL_ROOT=C:\githubapps\<app>；路径已由 SafePath 规范化。
                        arguments.Add(rootProperty + "=" + target);
                        prefilledInstallRoot = true;
                    }
                    processRequest = new InstallerProcessRequest(TrustedMsiExec(), arguments, packageDirectory, true);
                    // 读不到公开目录属性时不预填，也不谎称已预填：本地留痕，UI 文案同时说明
                    // “能预填则预填，否则请在向导中选择”。
                    if (!prefilledInstallRoot)
                        Trace.WriteLine("MSI exposes no public install-root property; the wizard is not pre-filled.");
                }
                else
                {
                    // 目录契约来自安装包本身；只有未知类型才探测签名，不猜测其它安装器的参数。
                    if (installerKind == InstallerKind.Unknown)
                        installerKind = DetectExeInstallerKind(package);
                    processRequest = installerKind switch
                    {
                        InstallerKind.Inno => silentUpgrade
                            ? new InstallerProcessRequest(package,
                                new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/DIR=" + target }, packageDirectory, true)
                            : new InstallerProcessRequest(package,
                                new[] { "/DIR=" + target }, packageDirectory, true),
                        // NSIS 要求 /D= 是最后一项且路径不能带引号（即使含空格）。
                        // ArgumentList 会为含空格参数加引号，因此这里提供原始命令行。
                        InstallerKind.Nsis => silentUpgrade
                            ? new InstallerProcessRequest(package,
                                new[] { "/S", "/D=" + target }, packageDirectory, true, "/S /D=" + target)
                            : new InstallerProcessRequest(package,
                                new[] { "/D=" + target }, packageDirectory, true, "/D=" + target),
                        _ when SupportsDashDashDir(app) => new InstallerProcessRequest(package,
                            new[] { "--dir=" + target }, packageDirectory, true),
                        _ => new InstallerProcessRequest(package, Array.Empty<string>(), packageDirectory, true),
                    };
                }
                // Copy the reader's result so a mutable injected list cannot change our snapshot.
                var installedBefore = ReadInstalledPrograms();
                ct.ThrowIfCancellationRequested();
                Report(AppInstallPhase.RunningInstaller);
                // A runner may have started a child even if it throws: retain cache conservatively.
                externalStarted = true;
                var result = await _runner(processRequest, ct).ConfigureAwait(false);
                installerExitCode = result.ExitCode;
                externalFinished = true;
                ct.ThrowIfCancellationRequested();
                if (result.ExitCode is 1602 or 1223) return await FailAsync("install_installer_cancelled").ConfigureAwait(false);
                if (result.ExitCode is not (0 or 3010)) return await FailAsync("install_installer_failed").ConfigureAwait(false);
                restart = result.ExitCode == 3010;
                Report(AppInstallPhase.Verifying);
                var registered = FindInstalledRegistration(app, target, installedBefore, ReadInstalledPrograms());
                if (registered is not null)
                {
                    var registeredDirectory = RegisteredUninstallService.NormalizeInstallLocation(registered.InstallLocation);
                    if (string.IsNullOrWhiteSpace(registeredDirectory))
                        throw new InstallException("install_target_not_honored");
                    target = Path.TrimEndingDirectorySeparator(SafePath(registeredDirectory));
                    registeredUninstallKey = registered.Key;
                    recordedUninstallString = registered.CommandLine;
                }
                // Registrations are evidence of location, never permission to traverse unsafe
                // paths or adopt downloaded cache files as an installed application.
                SafePath(target);
                EnsureCacheIsolation(target, cacheRoot);
                if (!Directory.Exists(target)) return await FailAsync("install_target_not_honored").ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(recordedUninstallString))
                {
                    var bundled = BundledUninstallerService.FindExecutableInDirectory(target);
                    if (bundled is not null)
                        recordedUninstallString = new UninstallCommand(bundled, string.Empty).CommandLine;
                }
                relative = await SelectExecutableAsync(target, app, chooseExecutable, ct, request.PackagePolicy?.ExecutableRelativePath,
                    DeriveRelativeExecutable(existingReceipt)).ConfigureAwait(false);
            }
            var executable = SafePath(Path.Combine(target, relative));
            if (!IsExecutable(executable)) return await FailAsync("install_executable_invalid").ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Report(AppInstallPhase.Registering);
            var now = DateTimeOffset.UtcNow;
            var receipt = new InstallRecord
            {
                InstallId = upgrade ? upgradeInstallId! : Guid.NewGuid().ToString("N"), AppId = app.Id,
                Source = new SourceBinding
                {
                    SourceId = app.Id.SourceId, PackageId = app.Id.PackageId, SourceRevision = app.SourceRevision,
                    SourceEntryUrl = new Uri($"https://github.com/{app.Owner}/{app.Repo}"),
                    InstallerId = asset.InstallerId, ArtifactUrl = new Uri(asset.DownloadUrl), ArtifactSha256 = hash,
                },
                ReleaseKey = request.Release.Key, Origin = Origin.Store, Channel = Channel.Http,
                Strategy = portable ? Strategy.Green : Strategy.Custom,
                Installer = portable ? InstallerKind.Portable : extension == ".msi" ? InstallerKind.Msi : installerKind,
                Version = new GitHubStore.Core.Abstractions.Version { Raw = request.Release.TagName, Scheme = VersionScheme.Opaque },
                DisplayVersion = request.Release.TagName, TargetDir = target, ExePath = executable,
                RegistryKey = registeredUninstallKey,
                UninstallString = recordedUninstallString,
                // 产品码来自我们本次下载并校验过的那个 MSI：它是卸载的唯一权威依据，
                // 不是从别处“发现”或猜出来的卸载命令。第三方安装程序不会写入此字段。
                ProductCode = productCode,
                Fingerprint = new Fingerprint { AppId = app.Id, AssetSha256 = hash }, TrustLevel = TrustLevel.Unverified,
                InstalledAt = existingReceipt?.InstalledAt ?? now, UpdatedAt = now, State = InstallState.Done,
            };
            try { await _launcher.RegisterCompletedInstallAsync(receipt, app.DisplayName, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { exceptionType = ex.GetType().Name; return await FailAsync("install_registration_failed").ConfigureAwait(false); }
            Report(AppInstallPhase.Completed, 100);
            var success = new AppInstallResult(true, TargetDirectory: target, ExecutablePath: executable, RequiresRestart: restart);
            await LogInstallAsync(request, target, upgrade, success, null).ConfigureAwait(false);
            return success;
        }
        catch (OperationCanceledException ex) { exceptionType = ex.GetType().Name; return await FailAsync(externalStarted && !externalFinished ? "install_installer_cancelled" : "install_cancelled").ConfigureAwait(false); }
        catch (InstallException ex) { exceptionType = ex.GetType().Name; return await FailAsync(ex.Code).ConfigureAwait(false); }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { exceptionType = ex.GetType().Name; return await FailAsync("install_installer_cancelled").ConfigureAwait(false); }
        catch (InvalidDataException ex) { exceptionType = ex.GetType().Name; return await FailAsync("install_invalid_archive").ConfigureAwait(false); }
        catch (UnauthorizedAccessException ex) { exceptionType = ex.GetType().Name; return await FailAsync("install_access_denied").ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { exceptionType = ex.GetType().Name; return await FailAsync("install_io_failed").ConfigureAwait(false); }
        catch (Exception ex) { exceptionType = ex.GetType().Name; return await FailAsync(externalStarted ? "install_installer_failed" : "install_failed").ConfigureAwait(false); }
        finally
        {
            // Retain committed portable targets on registration failure/cancel and report FilesMayRemain.
            // Never delete a target: an installer or another process may have changed its ownership.
            if (stage is not null) CleanupOwned(stage);
            // 下载的安装包一律保留：这样再次安装同一版本可以直接复用，不再重复下载。
            // 删除缓存的唯一入口是设置页的“清空下载缓存”，只能由用户显式触发。
            Gate.Release();
        }
        void Report(AppInstallPhase phase, double? percent = null)
        {
            lastPhase = phase;
            try { progress?.Report(new(phase, percent)); }
            catch (Exception) { /* Observers cannot change installation ownership or outcome. */ }
        }
    }

    private RegisteredUninstaller[] ReadInstalledPrograms()
    {
        try { return _installedProgramsReader().ToArray(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Optional discovery must not prevent the existing suggested-directory
            // verification flow when Windows registrations are unavailable.
            Trace.WriteLine("Installed-program registrations are unavailable for directory discovery.");
            return [];
        }
    }

    private static bool SupportsDashDashDir(CatalogApp app) =>
        string.Equals(app.Owner, "deepfry666", StringComparison.OrdinalIgnoreCase)
        && string.Equals(app.Repo, "jvideo", StringComparison.OrdinalIgnoreCase);

    private static InstallerKind DetectExeInstallerKind(string package)
    {
        // Official setup-data markers, searched only in the bounded header region.
        // Keep overlap between blocks so a marker crossing a read boundary is recognized.
        ReadOnlySpan<byte> innoMarker = "Inno Setup Setup Data ("u8;
        ReadOnlySpan<byte> nsisMarker = "Nullsoft.NSIS.exehead"u8;
        var overlap = Math.Max(innoMarker.Length, nsisMarker.Length) - 1;
        using var stream = File.OpenRead(package);
        var buffer = new byte[8192 + overlap];
        var retained = 0;
        var remaining = 4 * 1024 * 1024;
        var inno = false;
        var nsis = false;
        while (remaining > 0)
        {
            var read = stream.Read(buffer, retained, Math.Min(8192, remaining));
            if (read == 0) break;
            remaining -= read;
            var length = retained + read;
            var window = buffer.AsSpan(0, length);
            inno |= window.IndexOf(innoMarker) >= 0;
            nsis |= window.IndexOf(nsisMarker) >= 0;
            if (inno) break;
            retained = Math.Min(overlap, length);
            buffer.AsSpan(length - retained, retained).CopyTo(buffer);
        }
        return inno ? InstallerKind.Inno : nsis ? InstallerKind.Nsis : InstallerKind.Unknown;
    }

    private static RegisteredUninstaller? FindInstalledRegistration(CatalogApp app, string suggestedTarget,
        IReadOnlyList<RegisteredUninstaller> before, IReadOnlyList<RegisteredUninstaller> after)
    {
        var displayName = RegisteredUninstallService.NormalizeName(app.DisplayName);
        var repo = RegisteredUninstallService.NormalizeName(app.Repo);
        var exactMatches = after.Where(item =>
        {
            var name = RegisteredUninstallService.NormalizeName(item.DisplayName);
            return name.Length > 0 && (name == displayName || name == repo);
        }).ToArray();
        // 精确名称优先；若无精确匹配，再允许剥离末尾纯版本后缀（如 Inno 中文“nekodrop 版本 2.7.6”）。
        var matches = exactMatches.Length > 0
            ? exactMatches
            : after.Where(item => RegisteredUninstallService.MatchesDisplayName(item.DisplayName, app.DisplayName)
                || RegisteredUninstallService.MatchesDisplayName(item.DisplayName, app.Repo)).ToArray();
        // Record equality includes key, location, command and product code. A changed
        // registration under the same key is evidence just like a newly added key.
        var previous = before.ToHashSet();
        var changed = matches.Where(item => !previous.Contains(item)).ToArray();
        var candidates = changed.Length > 0 ? changed : matches;
        if (candidates.Length == 0)
        {
            // 若应用名与仓库名不一致，兜底匹配本次安装新增且 InstallLocation 指向建议目录的唯一注册表项。
            var dirMatchedNew = after.Where(item => !previous.Contains(item)
                && RegisteredUninstallService.SameDirectory(item.InstallLocation, suggestedTarget)).ToArray();
            if (dirMatchedNew.Length == 1) candidates = dirMatchedNew;
        }
        if (candidates.Length > 1) throw new InstallException("install_target_not_honored");
        if (candidates.Length == 0) return null;
        var location = RegisteredUninstallService.NormalizeInstallLocation(candidates[0].InstallLocation);
        // A matching registration without a location must not silently adopt an
        // unrelated pre-existing suggested directory.
        if (string.IsNullOrWhiteSpace(location)) throw new InstallException("install_target_not_honored");
        return candidates[0];
    }

    private Task LogInstallAsync(AppInstallRequest? request, string? target, bool isUpgrade,
        AppInstallResult result, string? exceptionType)
    {
        if (_operationLog is null) return Task.CompletedTask;
        var action = isUpgrade
            ? (result.Succeeded ? OperationLog.ActionUpgrade : OperationLog.ActionUpgradeFailed)
            : (result.Succeeded ? OperationLog.ActionInstall : OperationLog.ActionInstallFailed);
        var parts = new List<string>(6);
        if (request?.Asset?.Name is { Length: > 0 } assetName) parts.Add("asset=" + assetName);
        if (result.Diagnostic is { } diag)
        {
            parts.Add("phase=" + diag.Phase);
            if (diag.DownloadEngine is { } engine) parts.Add("engine=" + engine);
            if (diag.DownloadErrorCode is { Length: > 0 } dlErr) parts.Add("downloadError=" + dlErr);
            if (diag.InstallerExitCode is { } exitCode) parts.Add("exitCode=" + exitCode);
            if (diag.FilesMayRemain) parts.Add("filesMayRemain=true");
        }
        if (exceptionType is { Length: > 0 }) parts.Add("exception=" + exceptionType);
        return _operationLog.AppendAsync(new OperationLogEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            Action = action,
            DisplayName = request?.App?.DisplayName ?? string.Empty,
            Publisher = request?.App?.Owner,
            Version = request?.Release?.TagName,
            Path = result.TargetDirectory ?? target,
            Outcome = result.Succeeded ? "succeeded" : (result.ErrorCode ?? "install_failed"),
            Detail = parts.Count > 0 ? string.Join("; ", parts) : null,
        });
    }

    /// <summary>升级已有安装时派生旧登记里的入口相对路径，供多可执行文件目录自动沿用。</summary>
    private static string? DeriveRelativeExecutable(InstallRecord? receipt)
    {
        if (receipt is null || string.IsNullOrWhiteSpace(receipt.ExePath) || string.IsNullOrWhiteSpace(receipt.TargetDir))
            return null;
        string relative;
        try { relative = Path.GetRelativePath(receipt.TargetDir, receipt.ExePath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return null; }
        var parts = relative.Replace('\\', '/').Split('/');
        if (parts.Length == 0 || parts.Any(part => !SafeSegment(part))) return null;
        if (!Path.GetExtension(relative).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        return Path.Combine(parts);
    }

    private static void EnsureCacheIsolation(string target, string cacheRoot)
    {
        target = Path.TrimEndingDirectorySeparator(target);
        cacheRoot = Path.TrimEndingDirectorySeparator(cacheRoot);
        var targetPrefix = Path.EndsInDirectorySeparator(target) ? target : target + Path.DirectorySeparatorChar;
        var cachePrefix = Path.EndsInDirectorySeparator(cacheRoot) ? cacheRoot : cacheRoot + Path.DirectorySeparatorChar;
        if (string.Equals(cacheRoot, target, StringComparison.OrdinalIgnoreCase)
            || cacheRoot.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(cachePrefix, StringComparison.OrdinalIgnoreCase))
            throw new InstallException("install_unsafe_path");
    }

    private static void ValidateRequest(AppInstallRequest request)
    {
        if (request?.App is not { } app || request.Release is not { } release || request.Asset is not { } asset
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
            throw new InstallException("install_invalid_request");
        var extension = Path.GetExtension(asset.Name).ToLowerInvariant();
        if (extension is not (".zip" or ".7z" or ".exe" or ".msi")) throw new InstallException("install_unsupported_asset");
        if (request.PackagePolicy is { } policy)
        {
            try { PackagePolicyValidator.Validate(policy); }
            catch (RepositoryCatalogException) { throw new InstallException("install_invalid_request"); }
            if (!Enum.IsDefined(policy.InstallFormat)
                || policy.InstallFormat == PackageInstallFormat.PortableArchive && extension is not (".zip" or ".7z")
                || policy.InstallFormat == PackageInstallFormat.PortableExecutable && extension != ".exe"
                || policy.InstallFormat == PackageInstallFormat.Installer && extension is not (".exe" or ".msi"))
                throw new InstallException("install_invalid_request");
            if (policy.ExecutableRelativePath is { } entry
                && (entry.Replace('\\', '/').Split('/').Any(part => !SafeSegment(part))
                    || !Path.GetExtension(entry).Equals(".exe", StringComparison.OrdinalIgnoreCase)))
                throw new InstallException("install_invalid_request");
        }
        var architecture = RuntimeInformation.OSArchitecture switch
        { Architecture.Arm64 => Arch.Arm64, Architecture.X86 => Arch.X86, _ => Arch.Amd64 };
        // Policy rejects auxiliary, incompatible OS and conflicting architecture names.
        // Manual generic archives are eligible after portable metadata is added for this validation only.
        var probe = extension is ".zip" or ".7z"
            ? asset with { Name = Path.GetFileNameWithoutExtension(asset.Name) + "-windows-portable" + extension, Installer = InstallerKind.Portable }
            : asset;
        if (DefaultAssetSelectionPolicy.Select(new[] { probe }, architecture, $"{app.Owner}/{app.Repo}") is null)
            throw new InstallException("install_incompatible_asset");
        if (!string.IsNullOrWhiteSpace(asset.Digest)) _ = NormalizeDigest(asset.Digest);
    }

    private static async Task<string> VerifyDownloadAsync(string package, Asset asset, CancellationToken ct)
    {
        await using var stream = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (stream.Length == 0 || asset.Size > 0 && stream.Length != asset.Size) throw new InstallException("install_length_mismatch");
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(asset.Digest) && !string.Equals(hash, NormalizeDigest(asset.Digest), StringComparison.OrdinalIgnoreCase))
            throw new InstallException("install_checksum_mismatch");
        return hash;
    }

    private static string NormalizeDigest(string value)
    {
        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) value = value[7..];
        if (!Regex.IsMatch(value, "^[a-fA-F0-9]{64}$")) throw new InstallException("install_invalid_digest");
        return value;
    }

    private static async Task ExtractAsync(string package, string stage, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(package);
        if (zip.Entries.Count > MaximumEntries) throw new InstallException("install_archive_limit");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            var directory = name.EndsWith('/');
            var parts = (directory ? name[..^1] : name).Split('/');
            var mode = (entry.ExternalAttributes >> 16) & 0xf000;
            if (parts.Any(p => !SafeSegment(p)) || mode is 0xa000 or 0x6000 or 0x2000 or 0x1000 or 0xc000
                || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0
                || !paths.Add(string.Join('/', parts))) throw new InstallException("install_unsafe_archive");
            if (entry.Length < 0 || entry.Length > MaximumExpandedBytes - total) throw new InstallException("install_archive_limit");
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
                if (written > entry.Length) throw new InstallException("install_archive_limit");
                await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            }
            if (written != entry.Length) throw new InstallException("install_invalid_archive");
        }
    }

    private static async Task<string> SelectExecutableAsync(string directory, CatalogApp app,
        Func<IReadOnlyList<string>, CancellationToken, Task<string?>>? choose, CancellationToken ct,
        string? configuredRelativePath = null, string? preferredRelativePath = null)
    {
        if (configuredRelativePath is not null)
        {
            ct.ThrowIfCancellationRequested();
            var parts = configuredRelativePath.Replace('\\', '/').Split('/');
            if (parts.Any(part => !SafeSegment(part))
                || !Path.GetExtension(configuredRelativePath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new InstallException("install_invalid_request");
            var configured = SafePath(Path.Combine(directory, Path.Combine(parts)));
            if (!File.Exists(configured)) throw new InstallException("install_executable_missing");
            if (!IsExecutable(configured)) throw new InstallException("install_executable_invalid");
            return Path.Combine(parts);
        }
        if (preferredRelativePath is not null)
        {
            ct.ThrowIfCancellationRequested();
            var preferred = SafePath(Path.Combine(directory, preferredRelativePath));
            if (File.Exists(preferred) && IsExecutable(preferred)) return preferredRelativePath;
        }
        var candidates = new List<string>();
        var pending = new Stack<string>();
        pending.Push(SafePath(directory));
        var visited = 0;
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var item in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                if (++visited > MaximumEntries) throw new InstallException("install_archive_limit");
                SafePath(item);
                if (Directory.Exists(item)) { pending.Push(item); continue; }
                var relative = Path.GetRelativePath(directory, item);
                if (Path.GetExtension(item).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                    && !Regex.IsMatch(relative, @"(?i)(^|[\\/_.\- ])(unins\w*|setup|install(?:er)?|update(?:r)?|crash\w*|helper|uninstall\w*)(?=$|[\\/_.\- ])")
                    && IsExecutable(item)) candidates.Add(relative);
            }
        }
        candidates.Sort(StringComparer.OrdinalIgnoreCase);
        if (candidates.Count == 0) throw new InstallException("install_executable_missing");
        if (candidates.Count == 1) return candidates[0];
        static string Key(string value) => Regex.Replace(value, "[^a-z0-9]", "", RegexOptions.IgnoreCase).ToLowerInvariant();
        var strong = candidates.Where(x => Key(Path.GetFileNameWithoutExtension(x)) == Key(app.DisplayName)
            || Key(Path.GetFileNameWithoutExtension(x)) == Key(app.Repo)).ToArray();
        if (strong.Length == 1) return strong[0];
        if (choose is null) throw new InstallException("install_executable_choice_required");
        var selected = await choose(candidates.AsReadOnly(), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (selected is null) throw new InstallException("install_cancelled");
        if (!candidates.Contains(selected, StringComparer.Ordinal)) throw new InstallException("install_invalid_executable_choice");
        return selected;
    }

    private static bool IsExecutable(string path)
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

    private static string SafePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal)) throw new InstallException("install_unsafe_path");
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var rawRoot = Path.GetPathRoot(path)!;
        if (path[rawRoot.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p.Length > 0 && !SafeSegment(p)))
            throw new InstallException("install_unsafe_path");
        if (full[root.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p.Length > 0 && !SafeSegment(p)))
            throw new InstallException("install_unsafe_path");
        for (string? current = full; current is not null; current = Path.GetDirectoryName(current))
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InstallException("install_unsafe_path"); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return full;
    }

    private static bool SafeSegment(string value) => !string.IsNullOrWhiteSpace(value) && value is not ("." or "..")
        && !value.EndsWith('.') && !value.EndsWith(' ') && value.Length <= 255
        && !Regex.IsMatch(value, "[<>:\"/\\\\|?*\\x00-\\x1f]")
        && !Regex.IsMatch(value.Split('.')[0].TrimEnd(' '), "^(CON|PRN|AUX|NUL|CLOCK\\$|COM[0-9¹²³]|LPT[0-9¹²³])$", RegexOptions.IgnoreCase);
    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
    private static void CleanupOwned(string path)
    {
        try
        {
            SafePath(path);
            if (!Directory.Exists(path)) return;
            foreach (var item in Directory.EnumerateFileSystemEntries(path))
            {
                SafePath(item);
                if (Directory.Exists(item)) CleanupOwned(item); else File.Delete(item);
            }
            Directory.Delete(path, false);
        }
        catch (Exception) { /* Never traverse reparse points or mask installation outcome. */ }
    }
    private static string TrustedMsiExec()
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (string.IsNullOrEmpty(system)) throw new InstallException("install_platform_unsupported");
        return SafePath(Path.Combine(system, "msiexec.exe"));
    }

    /// <summary>
    /// 只读检查下载好的 MSI，绝不因为它读不出来就让安装失败：文件被占用、损坏、COM 不可用，
    /// 都退化成“什么都没读到”，安装继续按原来的向导流程走。取消是唯一会向上传播的信号。
    /// </summary>
    private static MsiPackageInspection InspectMsi(string package, CancellationToken ct)
    {
        try { return MsiPackageInspector.Inspect(package, ct: ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            // 发现的失败一律降级为“没有可预填的目录属性、没有产品码”，不影响安装本身。
            return MsiPackageInspection.Failed("msi_inspection_failed");
        }
    }
    private static async Task<InstallerProcessResult> RunProcessAsync(InstallerProcessRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo { FileName = request.FileName, WorkingDirectory = request.WorkingDirectory, UseShellExecute = request.UseShellExecute };
        // RawArguments 用于必须按原文传递的参数（如 NSIS /D= 不能带引号）；
        // 它与 Arguments 互斥，不能混用 ProcessStartInfo.Arguments 与 ArgumentList。
        if (request.RawArguments is not null) start.Arguments = request.RawArguments;
        else foreach (var argument in request.Arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InstallException("install_installer_failed");
        // Disposing releases the handle. Cancellation deliberately does not terminate installers.
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return new(process.ExitCode);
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
    private static string DownloadCode(string? code) => code switch
    {
        DownloadErrorCodes.Cancelled => "install_cancelled",
        DownloadErrorCodes.ChecksumMismatch => "install_checksum_mismatch",
        DownloadErrorCodes.LengthMismatch => "install_length_mismatch",
        DownloadErrorCodes.InvalidVerification => "install_invalid_digest",
        _ => "install_download_failed",
    };
    private sealed class InstallException(string code) : Exception(code) { public string Code { get; } = code; }
    private sealed class InlineProgress<T>(Action<T> action) : IProgress<T> { public void Report(T value) => action(value); }
}
