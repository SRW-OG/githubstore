using System.Buffers.Binary;
using System.IO.Compression;
using GitHubStore.App.Services.Installation;
using GitHubStore.App.Services.Inventory;
using GitHubStore.App.Services.Localization;
using GitHubStore.App.Services.Preferences;
using GitHubStore.App.ViewModels;
using GitHubStore.Core.Abstractions;
using GitHubStore.Core.Catalog;
using Xunit;
using CatalogApp = GitHubStore.Core.Abstractions.App;
using Version = GitHubStore.Core.Abstractions.Version;

namespace GitHubStore.Core.Tests;

[Collection("AppInstallService")]
public sealed class InstallAndUpdateFixesTests
{
    [Fact]
    public async Task FindCandidateAsync_AcceptsPairedGreenZipWithoutPortableKeyword()
    {
        using var f = new UpgradeFixture("drawio-desktop", "jgraph", "drawio-desktop");
        f.Seed("v32.5.5");
        f.Catalog.Detail = new AppDetail
        {
            App = f.App,
            Releases =
            [
                new Release
                {
                    AppId = f.App.Id, Key = "stable:v32.8.0", TagName = "v32.8.0",
                    PublishedAt = DateTimeOffset.UtcNow,
                    Assets =
                    [
                        new Asset
                        {
                            InstallerId = "a1", ReleaseKey = "stable:v32.8.0",
                            Name = "draw.io-32.8.0-windows-installer.exe",
                            DownloadUrl = "https://example.com/draw.io-32.8.0-windows-installer.exe",
                            Kind = AssetKind.InstallerExe, Arch = Arch.Amd64,
                        },
                        new Asset
                        {
                            InstallerId = "a2", ReleaseKey = "stable:v32.8.0",
                            Name = "draw.io-32.8.0-windows.zip",
                            DownloadUrl = "https://example.com/draw.io-32.8.0-windows.zip",
                            Kind = AssetKind.ArchiveZip, Installer = InstallerKind.Zip, Arch = Arch.Amd64,
                        },
                    ],
                },
            ],
        };

        var result = await f.Service().FindCandidateAsync(f.InstallId);

        Assert.NotNull(result.Candidate);
        Assert.Equal("v32.8.0", result.Candidate!.CandidateVersion);
        Assert.Equal("draw.io-32.8.0-windows.zip", result.Candidate.Asset.Name);
    }

    [Fact]
    public async Task FindCandidateAsync_AcceptsAutoFormatPolicyZipAsset()
    {
        using var f = new UpgradeFixture("FluentCleaner", "builtbybel", "fluentcleaner");
        f.Seed("26.11.123");
        f.Catalog.Detail = new AppDetail
        {
            App = f.App,
            PackagePolicy = new PackagePolicy
            {
                InstallFormat = PackageInstallFormat.Auto,
                AssetRules = [new PackageAssetRule { Architecture = Arch.Amd64, Include = ["FluentCleaner-win-x64.zip"] }],
            },
            Releases =
            [
                new Release
                {
                    AppId = f.App.Id, Key = "stable:26.12.06", TagName = "26.12.06",
                    PublishedAt = DateTimeOffset.UtcNow,
                    Assets =
                    [
                        new Asset
                        {
                            InstallerId = "a1", ReleaseKey = "stable:26.12.06",
                            Name = "FluentCleaner-win-x64.zip",
                            DownloadUrl = "https://example.com/FluentCleaner-win-x64.zip",
                            Kind = AssetKind.ArchiveZip, Installer = InstallerKind.Zip, Arch = Arch.Amd64,
                        },
                    ],
                },
            ],
        };

        var result = await f.Service().FindCandidateAsync(f.InstallId);

        Assert.NotNull(result.Candidate);
        Assert.Equal("26.12.06", result.Candidate!.CandidateVersion);
        Assert.Equal("FluentCleaner-win-x64.zip", result.Candidate.Asset.Name);
    }

    [Fact]
    public async Task RefreshCatalogIfOutdatedAsync_RefreshesOnlyWhenProbedTagDiffersFromCatalog()
    {
        using var f = new UpgradeFixture("Tool", "owner", "tool");
        f.Seed("v1.0.0");
        f.Catalog.Detail = MakeDetail(f.App, "v1.0.0", "Tool-1.0.0-windows-portable.zip");
        var probe = new FakeProbe { Tag = "v1.0.0" };
        var refresher = new FakeRefresher(() =>
        {
            f.Catalog.Detail = MakeDetail(f.App, "v2.0.0", "Tool-2.0.0-windows-portable.zip");
            return f.Catalog.Detail;
        });

        var service = f.Service(probe: probe, refresher: refresher);

        // 版本一致时只探测、不调用单应用 API 刷新，不消耗 REST 额度。
        await service.RefreshCatalogIfOutdatedAsync(f.InstallId, forceProbe: false);
        Assert.Equal(1, probe.Calls);
        Assert.Equal(0, refresher.Calls);

        // 探测发现远端发布 v2.0.0 时，按需刷新该单应用并查到候选更新。
        probe.Tag = "v2.0.0";
        await service.RefreshCatalogIfOutdatedAsync(f.InstallId, forceProbe: true);
        Assert.Equal(2, probe.Calls);
        Assert.True(probe.LastForceRefresh);
        Assert.Equal(1, refresher.Calls);

        var candidate = await service.FindCandidateAsync(f.InstallId);
        Assert.NotNull(candidate.Candidate);
        Assert.Equal("v2.0.0", candidate.Candidate!.CandidateVersion);
    }

    [Fact]
    public async Task InstalledViewModel_CheckForUpdate_FindsInstallerCandidateAndProbesFreshVersion()
    {
        using var f = new UpgradeFixture("nekodrop", "zheznanohana", "nekodrop");
        f.Seed("v2.7.6", Strategy.Custom, InstallerKind.Inno);
        f.Catalog.Detail = MakeDetail(f.App, "v2.7.6", "nekodrop-2.7.6-setup.exe", AssetKind.InstallerExe, InstallerKind.Inno);
        var probe = new FakeProbe { Tag = "v2.9.0" };
        var refresher = new FakeRefresher(() =>
        {
            f.Catalog.Detail = MakeDetail(f.App, "v2.9.0", "nekodrop-2.9.0-setup.exe", AssetKind.InstallerExe, InstallerKind.Inno);
            return f.Catalog.Detail;
        });
        var upgrades = f.Service(probe: probe, refresher: refresher);
        var appInstall = new FakeAppInstallService();
        using var vm = new InstalledViewModel(f.ProgramService(), new LocalizationService("zh-CN"), null, upgrades, appInstall);

        await vm.InitializeAsync();

        var item = Assert.Single(vm.InstalledItems);
        Assert.Equal("v2.9.0", item.LatestVersion);
        Assert.True(item.CanUpdate);

        // 单条“检查更新”对安装器类程序同样生效。
        vm.SelectedProgram = item.Program;
        await vm.CheckForUpdateCommand.ExecuteAsync(null);
        Assert.True(vm.CanUpgrade);
        Assert.Contains("v2.9.0", vm.UpdateStatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InstalledViewModel_RateLimitedRefresh_StillShowsProbedLatestVersionWithoutEnablingUpdate()
    {
        using var f = new UpgradeFixture("Tool", "owner", "tool");
        f.Seed("v1.0.0");
        f.Catalog.Detail = MakeDetail(f.App, "v1.0.0", "Tool-1.0.0-windows-portable.zip");
        var probe = new FakeProbe { Tag = "v1.5.0" };
        var refresher = new FakeRefresher(() => throw new RepositoryCatalogException("rate_limited"));
        using var vm = new InstalledViewModel(f.ProgramService(), new LocalizationService("zh-CN"), null,
            f.Service(probe: probe, refresher: refresher));

        await vm.InitializeAsync();

        var item = Assert.Single(vm.InstalledItems);
        Assert.Equal("v1.5.0", item.LatestVersion);
        Assert.False(item.CanUpdate);
    }

    [Fact]
    public async Task InstalledViewModel_InstallerUpgradeFailure_PreservesSpecificErrorMessageAfterRescan()
    {
        using var f = new UpgradeFixture("nekodrop", "zheznanohana", "nekodrop");
        f.Seed("v2.7.6", Strategy.Custom, InstallerKind.Inno);
        f.Catalog.Detail = MakeDetail(f.App, "v2.9.0", "nekodrop-2.9.0-setup.exe", AssetKind.InstallerExe, InstallerKind.Inno);
        var appInstall = new FakeAppInstallService { NextResult = new(false, "install_download_failed") };
        using var vm = new InstalledViewModel(f.ProgramService(), new LocalizationService("zh-CN"), null,
            f.Service(), appInstall);

        await vm.InitializeAsync();
        var item = Assert.Single(vm.InstalledItems);
        vm.SelectedProgram = item.Program;

        var ok = await vm.UpgradeConfirmedAsync(item.Program);

        Assert.False(ok);
        Assert.Equal(vm.Text["InstallDownloadFailed"], vm.ErrorMessage);
    }

    [Fact]
    public async Task AppInstallService_QuotedRegistryInstallLocation_SucceedsAndMatchesUninstall()
    {
        using var f = new InstallFixture("yunyu-drive", "4ystudio", "yunyu-drive");
        f.Download.Bytes = Pe();
        var actual = Path.Combine(f.Root, "yunyu-drive");
        var service = f.Service((_, _) =>
        {
            Directory.CreateDirectory(actual);
            File.WriteAllBytes(Path.Combine(actual, "yunyu-drive.exe"), Pe());
            File.WriteAllBytes(Path.Combine(actual, "uninstall.exe"), Pe());
            // 还原真实 NSIS 安装器写入带双引号的 InstallLocation。
            f.InstalledPrograms.Add(new("hkcu:Yunyu Drive", "Yunyu Drive", "\"" + actual + "\"",
                "\"" + Path.Combine(actual, "uninstall.exe") + "\"", false));
            return Task.FromResult(new InstallerProcessResult(0));
        });

        var result = await service.InstallAsync(f.Request("Yunyu-Drive_0.4.28_x64-setup.exe"));

        Assert.True(result.Succeeded, result.ErrorCode);
        Assert.Equal(actual, result.TargetDirectory);
        var receipt = Assert.Single(f.Launcher.Receipts);
        Assert.Equal(actual, receipt.TargetDir);

        // RegisteredUninstallService 也能匹配同一条带双引号的登记。
        var uninstallService = new RegisteredUninstallService(f.Launcher, () => f.InstalledPrograms);
        Assert.NotNull(uninstallService.Find(receipt, "yunyu-drive"));
    }

    [Fact]
    public async Task AppInstallService_VersionSuffixedRegistryDisplayName_MatchesActualDirectory()
    {
        using var f = new InstallFixture("nekodrop", "zheznanohana", "nekodrop");
        f.Download.Bytes = Pe();
        var actual = Path.Combine(f.Data, "external", "nekodrop");
        var service = f.Service((_, _) =>
        {
            Directory.CreateDirectory(actual);
            File.WriteAllBytes(Path.Combine(actual, "nekodrop.exe"), Pe());
            File.WriteAllBytes(Path.Combine(actual, "unins000.exe"), Pe());
            f.InstalledPrograms.Add(new("hkcu:nekodrop_is1", "nekodrop 版本 2.7.6", actual + "\\",
                "\"" + Path.Combine(actual, "unins000.exe") + "\"", false));
            return Task.FromResult(new InstallerProcessResult(0));
        });

        var result = await service.InstallAsync(f.Request("nekodrop-2.7.6-setup.exe"));

        Assert.True(result.Succeeded, result.ErrorCode);
        Assert.Equal(actual, result.TargetDirectory);
        var receipt = Assert.Single(f.Launcher.Receipts);
        var uninstallService = new RegisteredUninstallService(f.Launcher, () => f.InstalledPrograms);
        Assert.NotNull(uninstallService.Find(receipt, "nekodrop"));
    }

    [Fact]
    public async Task AppInstallService_InstallerUpgrade_ReusesExistingExecutableInMultiExeDirectory()
    {
        using var f = new InstallFixture("desktop", "nimbra-mail", "desktop");
        f.Download.Bytes = Pe();
        var actual = Path.Combine(f.Root, "desktop");
        Directory.CreateDirectory(actual);
        var mainExe = Path.Combine(actual, "nimbra.exe");
        var helperExe = Path.Combine(actual, "nimbra-mcp.exe");
        File.WriteAllBytes(mainExe, Pe());
        File.WriteAllBytes(helperExe, Pe());
        var existingReceipt = new InstallRecord
        {
            InstallId = "existing-nimbra-id", AppId = f.App.Id,
            Source = new SourceBinding
            {
                SourceId = f.App.Id.SourceId, PackageId = f.App.Id.PackageId, SourceRevision = 1,
                SourceEntryUrl = new Uri("https://github.com/nimbra-mail/desktop"), InstallerId = "old",
            },
            ReleaseKey = "stable:v0.1.60", Origin = Origin.Store, Channel = Channel.Http,
            Strategy = Strategy.Custom, Installer = InstallerKind.Inno,
            Version = new Version { Raw = "v0.1.60", Scheme = VersionScheme.Opaque },
            DisplayVersion = "v0.1.60", TargetDir = actual, ExePath = mainExe,
            InstalledAt = DateTimeOffset.UtcNow.AddDays(-3), UpdatedAt = DateTimeOffset.UtcNow.AddDays(-3),
            State = InstallState.Done,
        };
        f.Launcher.Receipts.Add(existingReceipt);

        var service = f.Service((_, _) => Task.FromResult(new InstallerProcessResult(0)));
        var result = await service.InstallAsync(f.Request("Nimbra-Setup.exe"), chooseExecutable: null,
            upgradeInstallId: existingReceipt.InstallId);

        Assert.True(result.Succeeded, result.ErrorCode);
        Assert.Equal(mainExe, result.ExecutablePath);
    }

    [Fact]
    public async Task AppInstallService_WritesStructuredOperationLogWithoutLeakingSecrets()
    {
        using var f = new InstallFixture("Tool", "owner", "tool");
        var log = new OperationLog(f.Data);
        f.Download.Error = "https://private.example/?token=super-secret-value";
        var service = f.Service(operationLog: log);

        var result = await service.InstallAsync(f.Request("Tool.zip"));

        Assert.False(result.Succeeded);
        var entries = await log.ReadAsync(10);
        var entry = Assert.Single(entries);
        Assert.Equal(OperationLog.ActionInstallFailed, entry.Action);
        Assert.Equal("install_download_failed", entry.Outcome);
        Assert.Contains("phase=Downloading", entry.Detail, StringComparison.Ordinal);
        Assert.Contains("downloadError=download_failed", entry.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-value", entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PortableUpgradeService_DownloadFailure_LogsPhaseEngineAndSanitizedDownloadError()
    {
        using var f = new UpgradeFixture("snow-shot", "mg-chao", "snow-shot");
        f.Seed("v1.8.5_snow-shot");
        f.Download.Error = DownloadErrorCodes.NetworkError;
        var log = new OperationLog(f.Data);
        var asset = new Asset
        {
            InstallerId = "asset-1", ReleaseKey = "stable:v1.9.1_snow-shot",
            Name = "snow-shot-1.9.1-windows-x64-portable.zip",
            DownloadUrl = "https://example.com/snow-shot-1.9.1-windows-x64-portable.zip",
        };
        var release = new Release { AppId = f.App.Id, Key = "stable:v1.9.1_snow-shot", TagName = "v1.9.1_snow-shot", Assets = [asset] };

        var result = await f.Service(log: log).UpdateAsync(new PortableUpgradeRequest
        {
            InstallId = f.InstallId, App = f.App, Release = release, Asset = asset,
        });

        Assert.False(result.Succeeded);
        Assert.Equal(PortableUpgradeErrorCodes.DownloadFailed, result.ErrorCode);
        var entry = Assert.Single(await log.ReadAsync(10));
        Assert.Equal(OperationLog.ActionUpgradeFailed, entry.Action);
        Assert.Equal(PortableUpgradeErrorCodes.DownloadFailed, entry.Outcome);
        Assert.Contains("phase=Downloading", entry.Detail, StringComparison.Ordinal);
        Assert.Contains("engine=Http", entry.Detail, StringComparison.Ordinal);
        Assert.Contains($"downloadError={DownloadErrorCodes.NetworkError}", entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InstalledViewModel_PortableUpgradeDownloadFailure_ShowsDownloadSpecificMessage()
    {
        using var f = new UpgradeFixture("snow-shot", "mg-chao", "snow-shot");
        f.Seed("v1.8.5_snow-shot");
        f.Catalog.Detail = MakeDetail(f.App, "v1.9.1_snow-shot", "snow-shot-1.9.1-windows-x64-portable.zip");
        f.Download.Error = DownloadErrorCodes.NetworkError;
        using var vm = new InstalledViewModel(f.ProgramService(), new LocalizationService("zh-CN"), null, f.Service());

        await vm.InitializeAsync();
        var item = Assert.Single(vm.InstalledItems);
        vm.SelectedProgram = item.Program;

        var ok = await vm.UpgradeConfirmedAsync(item.Program);

        Assert.False(ok);
        Assert.Equal(vm.Text["InstalledUpdateDownloadFailed"], vm.ErrorMessage);
    }

    [Fact]
    public async Task AppInstallService_JvideoCustomInstaller_PrefillsTargetViaDashDashDir()
    {
        using var f = new InstallFixture("jvideo", "deepfry666", "jvideo");
        f.Download.Bytes = Pe();
        var target = Path.Combine(f.Root, "jvideo");
        InstallerProcessRequest? observed = null;
        var service = f.Service((process, _) =>
        {
            observed = process;
            Directory.CreateDirectory(target);
            File.WriteAllBytes(Path.Combine(target, "jvideo.exe"), Pe());
            return Task.FromResult(new InstallerProcessResult(0));
        });

        var result = await service.InstallAsync(f.Request("jvideo-setup-0.13.0-amd64.exe"));

        Assert.True(result.Succeeded, result.ErrorCode);
        Assert.NotNull(observed);
        Assert.Equal(new[] { "--dir=" + target }, observed!.Arguments);
    }

    [Fact]
    public async Task AppInstallService_RecordsRegistryKeyAndUninstallString_AndRegisteredUninstallMatchesByKey()
    {
        using var f = new InstallFixture("MyTool", "demo", "my-tool");
        f.Download.Bytes = Pe();
        var target = Path.Combine(f.Root, "MyTool");
        var uninstallerPath = Path.Combine(target, "unins000.exe");
        var service = f.Service((process, _) =>
        {
            Directory.CreateDirectory(target);
            File.WriteAllBytes(Path.Combine(target, "mytool.exe"), Pe());
            File.WriteAllBytes(uninstallerPath, Pe());
            // 注册表 DisplayName 与应用名/仓库名完全不同，仅通过目录和安装前后快照识别
            f.InstalledPrograms.Add(new RegisteredUninstaller(
                "CurrentUser:Registry64:CompletelyDifferentAppKey",
                "Completely Different Brand Name",
                target,
                "\"" + uninstallerPath + "\" /SILENT",
                PerMachine: false));
            return Task.FromResult(new InstallerProcessResult(0));
        });

        var result = await service.InstallAsync(f.Request("mytool-setup.exe"));

        Assert.True(result.Succeeded, result.ErrorCode);
        var entry = Assert.Single(await f.Launcher.ListAsync());
        var receipt = await f.Launcher.GetAsync(entry.InstallId);
        Assert.NotNull(receipt);
        Assert.Equal("CurrentUser:Registry64:CompletelyDifferentAppKey", receipt!.RegistryKey);
        Assert.Equal("\"" + uninstallerPath + "\" /SILENT", receipt.UninstallString);

        var registeredService = new RegisteredUninstallService(f.Launcher, () => f.InstalledPrograms);
        var found = registeredService.Find(receipt, entry.DisplayName);
        Assert.NotNull(found);
        Assert.Equal("CurrentUser:Registry64:CompletelyDifferentAppKey", found!.Key);
    }

    [Fact]
    public async Task AppInstallService_RecordsBundledUninstallerPath_WhenNoRegistryEntry()
    {
        using var f = new InstallFixture("LocalApp", "demo", "local-app");
        f.Download.Bytes = Pe();
        var target = Path.Combine(f.Root, "LocalApp");
        var uninstallerPath = Path.Combine(target, "unins000.exe");
        var service = f.Service((process, _) =>
        {
            Directory.CreateDirectory(target);
            File.WriteAllBytes(Path.Combine(target, "localapp.exe"), Pe());
            File.WriteAllBytes(uninstallerPath, Pe());
            return Task.FromResult(new InstallerProcessResult(0));
        });

        var result = await service.InstallAsync(f.Request("localapp-setup.exe"));

        Assert.True(result.Succeeded, result.ErrorCode);
        var entry = Assert.Single(await f.Launcher.ListAsync());
        var receipt = await f.Launcher.GetAsync(entry.InstallId);
        Assert.NotNull(receipt);
        Assert.Null(receipt!.RegistryKey);
        Assert.Equal("\"" + uninstallerPath + "\"", receipt.UninstallString);

        var bundledService = new BundledUninstallerService(f.Launcher);
        var found = bundledService.Find(receipt);
        Assert.NotNull(found);
        Assert.Equal(uninstallerPath, found!.FileName, ignoreCase: true);
    }

    [Fact]
    public void GitHubResponseParser_ParsesX86_64AssetAsAmd64()
    {
        var repoJson = """
            {
              "name": "vykar",
              "owner": { "login": "borgbase" },
              "private": false,
              "default_branch": "main"
            }
            """;
        var releaseJson = """
            {
              "tag_name": "v0.31.0",
              "prerelease": false,
              "draft": false,
              "published_at": "2026-12-18T00:00:00Z",
              "assets": [
                {
                  "id": 1,
                  "name": "vykar-v0.31.0-x86_64-pc-windows-msvc.zip",
                  "size": 1000,
                  "browser_download_url": "https://github.com/borgbase/vykar/releases/download/v0.31.0/vykar-v0.31.0-x86_64-pc-windows-msvc.zip"
                }
              ]
            }
            """;

        var detail = GitHubResponseParser.Parse(repoJson, releaseJson, DateTimeOffset.UtcNow);
        var asset = Assert.Single(Assert.Single(detail.Releases).Assets);
        Assert.Equal(Arch.Amd64, asset.Arch);
    }

    private static AppDetail MakeDetail(CatalogApp app, string tag, string assetName,
        AssetKind kind = AssetKind.ArchiveZip, InstallerKind installer = InstallerKind.Zip) => new()
    {
        App = app,
        Releases =
        [
            new Release
            {
                AppId = app.Id, Key = "stable:" + tag, TagName = tag, PublishedAt = DateTimeOffset.UtcNow,
                Assets =
                [
                    new Asset
                    {
                        InstallerId = "asset-" + tag, ReleaseKey = "stable:" + tag, Name = assetName,
                        DownloadUrl = "https://example.com/" + assetName, Kind = kind, Installer = installer, Arch = Arch.Amd64,
                    },
                ],
            },
        ],
    };

    private static byte[] Pe()
    {
        var bytes = new byte[128];
        bytes[0] = (byte)'M'; bytes[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(60), 64);
        bytes[64] = (byte)'P'; bytes[65] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(68), 0x8664);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(86), 2);
        return bytes;
    }

    private sealed class FakeProbe : IAppVersionProbe
    {
        public string? Tag { get; set; }
        public int Calls { get; private set; }
        public bool LastForceRefresh { get; private set; }
        public Task<LatestVersionInfo?> ProbeAsync(string owner, string repository, CancellationToken ct = default)
            => ProbeAsync(owner, repository, false, ct);
        public Task<LatestVersionInfo?> ProbeAsync(string owner, string repository, bool forceRefresh, CancellationToken ct = default)
        {
            Calls++;
            LastForceRefresh = forceRefresh;
            return Task.FromResult(Tag is null ? null
                : new LatestVersionInfo($"{owner}/{repository}".ToLowerInvariant(), Tag, Tag.TrimStart('v'), DateTimeOffset.UtcNow, "redirect"));
        }
    }

    private sealed class FakeRefresher(Func<AppDetail?> onRefresh) : ICatalogAppRefresher
    {
        public int Calls { get; private set; }
        public Task<AppDetail?> RefreshAppAsync(AppId id, bool forceRefresh = false, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(onRefresh());
        }
    }

    private sealed class FakeAppInstallService : IAppInstallService
    {
        public AppInstallResult NextResult { get; set; } = new(true);
        public string GetTargetDirectory(CatalogApp app) => @"C:\Apps\" + app.DisplayName;
        public Task<AppInstallResult> InstallAsync(AppInstallRequest request, IProgress<AppInstallProgress>? progress = null,
            Func<IReadOnlyList<string>, CancellationToken, Task<string?>>? chooseExecutable = null,
            CancellationToken ct = default, string? upgradeInstallId = null) => Task.FromResult(NextResult);
    }

    private sealed class UpgradeFixture : IDisposable
    {
        private readonly string _base = Path.Combine(Path.GetTempPath(), "GitHubStore-fix-upg-" + Guid.NewGuid().ToString("N"));
        public string Root => Path.Combine(_base, "apps");
        public string Data => Path.Combine(_base, "data");
        public string InstallId { get; private set; } = string.Empty;
        public CatalogApp App { get; }
        public SimpleLauncher Launcher { get; } = new();
        public SimpleDownload Download { get; } = new();
        public SimpleCatalog Catalog { get; } = new();
        public PreferencesService Preferences { get; }

        public UpgradeFixture(string displayName, string owner, string repo)
        {
            Directory.CreateDirectory(_base);
            Preferences = new PreferencesService(Path.Combine(Data, "preferences.json"));
            App = new CatalogApp
            {
                Id = new AppId(new SourceInstanceId(Guid.NewGuid()), new PackageId($"{owner}/{repo}".ToLowerInvariant())),
                SourceRevision = 1, DisplayName = displayName, Owner = owner, Repo = repo,
            };
        }

        public void Seed(string version, Strategy strategy = Strategy.Green, InstallerKind installer = InstallerKind.Portable)
        {
            InstallId = Guid.NewGuid().ToString("N");
            var target = Directory.CreateDirectory(Path.Combine(Root, App.DisplayName)).FullName;
            var exe = Path.Combine(target, App.DisplayName + ".exe");
            File.WriteAllBytes(exe, Pe());
            Launcher.Receipts.Add(new InstallRecord
            {
                InstallId = InstallId, AppId = App.Id,
                Source = new SourceBinding
                {
                    SourceId = App.Id.SourceId, PackageId = App.Id.PackageId, SourceRevision = 1,
                    SourceEntryUrl = new Uri($"https://github.com/{App.Owner}/{App.Repo}"), InstallerId = "old",
                },
                ReleaseKey = "stable:" + version, Origin = Origin.Store, Channel = Channel.Http,
                Strategy = strategy, Installer = installer,
                Version = new Version { Raw = version, Scheme = VersionScheme.Opaque },
                DisplayVersion = version, TargetDir = target, ExePath = exe, State = InstallState.Done,
                InstalledAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            });
        }

        public PortableUpgradeService Service(IAppVersionProbe? probe = null, ICatalogAppRefresher? refresher = null, OperationLog? log = null) =>
            new(Download, Launcher, Preferences, Data, installRootProvider: () => Root, catalog: Catalog,
                versionProbe: probe, catalogRefresher: refresher, operationLog: log);

        public IInstalledProgramService ProgramService() => new SingleProgramService(
            new InstalledProgram
            {
                DisplayName = App.DisplayName,
                DisplayVersion = Launcher.Receipts[0].DisplayVersion,
                InstallLocation = Launcher.Receipts[0].TargetDir,
                Origin = RegistryOrigin.StoreInstall,
                SourceKeyPath = InstallId,
                Status = InstalledStatus.Installed,
                StoreManagedRemoval = Launcher.Receipts[0].Strategy == Strategy.Green,
            });

        public void Dispose() { if (Directory.Exists(_base)) Directory.Delete(_base, true); }
    }

    private sealed class InstallFixture : IDisposable
    {
        private readonly string _base = Path.Combine(Path.GetTempPath(), "GitHubStore-fix-inst-" + Guid.NewGuid().ToString("N"));
        public string Root => Path.Combine(_base, "apps");
        public string Data => Path.Combine(_base, "data");
        public CatalogApp App { get; }
        public SimpleDownload Download { get; } = new();
        public SimpleLauncher Launcher { get; } = new();
        public List<RegisteredUninstaller> InstalledPrograms { get; } = [];
        public PreferencesService Preferences { get; }

        public InstallFixture(string displayName, string owner, string repo)
        {
            Directory.CreateDirectory(_base);
            Preferences = new PreferencesService(Path.Combine(Data, "preferences.json"));
            App = new CatalogApp
            {
                Id = new AppId(new SourceInstanceId(Guid.NewGuid()), new PackageId($"{owner}/{repo}".ToLowerInvariant())),
                SourceRevision = 1, DisplayName = displayName, Owner = owner, Repo = repo,
            };
        }

        public AppInstallService Service(Func<InstallerProcessRequest, CancellationToken, Task<InstallerProcessResult>>? runner = null,
            OperationLog? operationLog = null) =>
            new(Download, Launcher, Preferences, Data, runner ?? ((_, _) => Task.FromResult(new InstallerProcessResult(0))),
                () => Root, installedProgramsReader: () => InstalledPrograms, operationLog: operationLog);

        public AppInstallRequest Request(string assetName)
        {
            var asset = new Asset
            {
                InstallerId = "asset-1", ReleaseKey = "stable:v1.0.0", Name = assetName,
                DownloadUrl = "https://example.com/" + assetName,
            };
            return new AppInstallRequest
            {
                App = App, Asset = asset,
                Release = new Release { AppId = App.Id, Key = "stable:v1.0.0", TagName = "v1.0.0", Assets = [asset] },
            };
        }

        public void Dispose() { if (Directory.Exists(_base)) Directory.Delete(_base, true); }
    }

    private sealed class SingleProgramService(InstalledProgram program) : IInstalledProgramService
    {
        public Task<IReadOnlyList<InstalledProgram>> ScanAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<InstalledProgram>>([program]);
        public Task<UninstallLaunchResult> LaunchUninstallAsync(InstalledProgram target, CancellationToken ct = default)
            => Task.FromResult(UninstallLaunchResult.Failure(UninstallErrorCodes.LaunchFailed));
    }

    private sealed class SimpleLauncher : IManagedAppLauncher
    {
        public event EventHandler? Changed { add { } remove { } }
        public List<InstallRecord> Receipts { get; } = [];
        public Task<IReadOnlyList<LauncherApp>> ListAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LauncherApp>>(Array.Empty<LauncherApp>());
        public Task<InstallRecord?> GetAsync(string installId, CancellationToken ct = default)
            => Task.FromResult(Receipts.FirstOrDefault(r => r.InstallId == installId));
        public Task RegisterCompletedInstallAsync(InstallRecord installation, string displayName, CancellationToken ct = default)
        {
            var idx = Receipts.FindIndex(r => r.InstallId == installation.InstallId);
            if (idx >= 0) Receipts[idx] = installation; else Receipts.Add(installation);
            return Task.CompletedTask;
        }
        public Task UnregisterAsync(string installId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<LauncherLaunchResult> LaunchAsync(string installId, CancellationToken ct = default) => Task.FromResult(new LauncherLaunchResult(true));
    }

    private sealed class SimpleDownload : IDownloadService
    {
        public byte[] Bytes { get; set; } = [];
        public string? Error { get; set; }
        public IReadOnlyList<DownloadEngine> AvailableEngines => [DownloadEngine.Http];
        public Task<bool> ProbeAria2Async(CancellationToken ct = default) => Task.FromResult(false);
        public async Task<DownloadResult> DownloadAsync(DownloadRequest request, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
        {
            if (Error is not null) return DownloadResult.Failure(Error);
            await File.WriteAllBytesAsync(request.TargetPath, Bytes, ct);
            return DownloadResult.Success(request.Source, request.TargetPath, Bytes.Length, request.Engine);
        }
    }

    private sealed class SimpleCatalog : ICatalogService
    {
        public AppDetail? Detail { get; set; }
        public event EventHandler<CatalogUpdatedEventArgs>? CatalogUpdated { add { } remove { } }
        public Task<IReadOnlyList<Category>> ListCategoriesAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Category>>(Array.Empty<Category>());
        public Task<CatalogPage> BrowseAsync(CatalogQuery query, CancellationToken ct = default) => Task.FromResult(new CatalogPage());
        public Task<IReadOnlyList<CatalogApp>> RankAsync(BoardKind board, int limit, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CatalogApp>>(Array.Empty<CatalogApp>());
        public Task<AppDetail> GetAppAsync(AppId id, CancellationToken ct = default)
            => Detail is null ? Task.FromException<AppDetail>(new KeyNotFoundException()) : Task.FromResult(Detail);
        public Task RefreshAsync(RefreshScope scope, IProgress<RefreshProgress>? progress = null, CancellationToken ct = default)
            => Task.CompletedTask;
    }
}
