using GitHubStore.App.Services.Download;
using GitHubStore.App.Services.Inventory;
using GitHubStore.App.Services.Localization;
using GitHubStore.App.Services.Preferences;
using GitHubStore.App.Services.Processes;
using GitHubStore.App.Services.Tools;
using GitHubStore.App.Services.Winget;
using GitHubStore.App.ViewModels;
using GitHubStore.Core.Abstractions;
using GitHubStore.Core.Catalog;
using GitHubStore.Persistence;
using GitHubStore.Platform.Win32.Runtime;
using GitHubStore.Platform.Win32.Shell;
using Microsoft.Extensions.DependencyInjection;

namespace GitHubStore.App.Services;

public static class ServiceRegistration
{
    public static string DataDirectory { get; } = ResolveDataDirectory();

    private static string ResolveDataDirectory()
    {
        var overridden = Environment.GetEnvironmentVariable("GITHUBSTORE_DATA_DIR");
        return string.IsNullOrWhiteSpace(overridden)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GitHubStore")
            : Path.GetFullPath(overridden.Trim());
    }

    public static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new PreferencesService(Path.Combine(DataDirectory, "settings.json"),
            store: new SqliteSettingsStore(DataDirectory)));
        services.AddSingleton(_ => new LocalizationService("system"));
        services.AddSingleton(sp => new PackageCacheService(
            () => StorageLocations.ResolveCacheDirectory(sp.GetRequiredService<PreferencesService>().Current, DataDirectory)));
        services.AddSingleton(sp => new ScreenshotDiskCache(sp.GetRequiredService<HttpClient>(), DataDirectory));
        services.AddSingleton(sp =>
        {
            var http = new HttpClient(new PreferencesHttpHandler(sp.GetRequiredService<PreferencesService>()))
            { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("GitHubStore/0.1");
            return http;
        });
        // The curated catalog ships with the app; user cache and deletions still take precedence.
        // 可选 GitHub Token 从当前设置读取：有值则以认证身份请求（5000/h），否则匿名（60/h）。
        // 软件目录与 API 缓存统一落到 SQLite（与启动器同一个 githubstore.db）；旧 github-catalog.json 首次启动自动迁移。
        services.AddSingleton<ICatalogDatabase>(_ => new SqliteCatalogDatabase(DataDirectory));
        // 下载队列、AI 缓存同样写入同一个 SQLite；旧 download-queue.json / ai-cache/ 首次启动自动迁移。
        services.AddSingleton<IDownloadQueueStore>(_ => new SqliteDownloadQueueStore(DataDirectory));
        services.AddSingleton<IAiCacheStore>(_ => new SqliteAiCacheStore(DataDirectory));
        services.AddSingleton(sp => new GitHubCatalogService(sp.GetRequiredService<HttpClient>(), DataDirectory,
            includeCuratedSeed: true,
            tokenProvider: () => sp.GetRequiredService<PreferencesService>().Current.GitHubToken,
            refreshThrottle: GitHubCatalogService.DefaultRefreshThrottle,
            database: sp.GetRequiredService<ICatalogDatabase>()));
        // 免 GitHub REST API 配额的最新版本探测（网页重定向 / atom，结果缓存入库）。
        services.AddSingleton<IAppVersionProbe>(sp => new GitHubVersionProbe(
            sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<ICatalogDatabase>()));
        services.AddSingleton<ICatalogService>(sp => sp.GetRequiredService<GitHubCatalogService>());
        services.AddSingleton<ICatalogAppRefresher>(sp => sp.GetRequiredService<GitHubCatalogService>());
        services.AddSingleton<ISearchService>(sp => sp.GetRequiredService<GitHubCatalogService>());
        services.AddSingleton<IRepositoryCatalogService>(sp => sp.GetRequiredService<GitHubCatalogService>());
        services.AddSingleton<WindowsRuntimeInfo>();
        // 命令行工具在 PowerShell 中启动：环境解析读取用户设置里的 pwsh 路径，未配置时回落到系统 Windows PowerShell。
        services.AddSingleton(sp => new GitHubStore.App.Services.Launcher.PowerShellEnvironmentResolver(
            () => sp.GetRequiredService<PreferencesService>().Current.PowerShell7Path));
        services.AddSingleton(sp => new GitHubStore.App.Services.Launcher.ConsoleLauncher(
            sp.GetRequiredService<GitHubStore.App.Services.Launcher.PowerShellEnvironmentResolver>()));
        services.AddSingleton<IManagedAppLauncher>(sp => new GitHubStore.App.Services.Launcher.ManagedAppLauncher(DataDirectory,
            installRootProvider: () => StorageLocations.ResolveInstallRoot(sp.GetRequiredService<PreferencesService>().Current),
            consoleStarter: (path, directory, arguments, keepOpen) => sp.GetRequiredService<GitHubStore.App.Services.Launcher.ConsoleLauncher>()
                .Launch(path, directory, arguments, keepOpen)));
        services.AddSingleton<IAppInstallService>(sp => new GitHubStore.App.Services.Installation.AppInstallService(
            sp.GetRequiredService<IDownloadService>(), sp.GetRequiredService<IManagedAppLauncher>(),
            sp.GetRequiredService<PreferencesService>(), DataDirectory,
            packageCache: sp.GetRequiredService<PackageCacheService>(),
            operationLog: sp.GetRequiredService<OperationLog>()));
        services.AddSingleton<InstallationViewModel>();
        services.AddSingleton<WindowController>();
        services.AddSingleton(new OperationLog(DataDirectory));
        // 移除服务由本服务在内部构造：它需要安装根目录校验删除目标，而启动器是同一个单例。
        services.AddSingleton<IInstalledProgramService>(sp =>
            new ManagedInstalledProgramService(sp.GetRequiredService<IManagedAppLauncher>(),
                operationLog: sp.GetRequiredService<OperationLog>()));
        // 绿色安装的升级/回滚服务：只处理本程序解包出来的安装，安装器类应用由各自的安装器负责。
        services.AddSingleton(sp => new GitHubStore.App.Services.Installation.PortableUpgradeService(
            sp.GetRequiredService<IDownloadService>(), sp.GetRequiredService<IManagedAppLauncher>(),
            sp.GetRequiredService<PreferencesService>(), DataDirectory,
            packageCache: sp.GetRequiredService<PackageCacheService>(),
            catalog: sp.GetRequiredService<ICatalogService>(),
            versionProbe: sp.GetRequiredService<IAppVersionProbe>(),
            catalogRefresher: sp.GetRequiredService<ICatalogAppRefresher>(),
            operationLog: sp.GetRequiredService<OperationLog>()));
        services.AddSingleton<IToolManager>(_ => new ManagedToolManager(DataDirectory,
            new BundledToolPackageSource(typeof(ServiceRegistration).Assembly, "GitHubStore.Tools.tools.manifest.json"),
            WindowsSystemToolLocator.ResolveWingetAsync));
        services.AddSingleton<ConfiguredDownloadService>();
        services.AddSingleton<IDownloadService>(sp => sp.GetRequiredService<ConfiguredDownloadService>());
        services.AddSingleton<IDownloadQueueService>(sp => new DownloadQueueService(
            sp.GetRequiredService<IDownloadService>(),
            new DownloadQueueOptions { QueueFilePath = Path.Combine(DataDirectory, "download-queue.json") },
            sp.GetRequiredService<PackageCacheService>(),
            store: sp.GetRequiredService<IDownloadQueueStore>()));
        // GitHubStore 自更新：只更新 GitHubStore 自身，来源固定为官方仓库，永不静默执行。
        services.AddSingleton(sp => new GitHubStore.App.Services.Updates.SelfUpdateService(
            sp.GetRequiredService<IDownloadService>(),
            DataDirectory,
            sp.GetRequiredService<HttpClient>(),
            installerLauncher: GitHubStore.App.Services.Updates.SelfUpdateService.CreateShellLauncher()));
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton<IWingetService>(sp => new WingetService(sp.GetRequiredService<IProcessRunner>(),
            tools: sp.GetRequiredService<IToolManager>()));
        services.AddSingleton<SourcesViewModel>();
        services.AddSingleton(sp => new DownloadsViewModel(
            sp.GetRequiredService<IDownloadService>(), sp.GetRequiredService<PreferencesService>(),
            sp.GetRequiredService<LocalizationService>(), sp.GetRequiredService<PackageCacheService>(),
            sp.GetRequiredService<IDownloadQueueService>()));
        services.AddSingleton<GitHubStore.App.Services.Ai.IAiClient>(sp =>
            new GitHubStore.App.Services.Ai.OpenAiClient(sp.GetRequiredService<PreferencesService>()));
        services.AddSingleton<GitHubStore.App.Services.Ai.IReadmeSummaryService>(sp =>
            new GitHubStore.App.Services.Ai.ReadmeSummaryService(sp.GetRequiredService<HttpClient>(),
                sp.GetRequiredService<PreferencesService>(), DataDirectory,
                client: sp.GetRequiredService<GitHubStore.App.Services.Ai.IAiClient>(),
                cacheStore: sp.GetRequiredService<IAiCacheStore>()));
        services.AddSingleton<GitHubStore.App.Services.Ai.IRepositorySuggestionService, GitHubStore.App.Services.Ai.RepositorySuggestionService>();
        services.AddSingleton<GitHubStore.App.Services.Ai.IAiAssistantService>(sp =>
            new GitHubStore.App.Services.Ai.AiAssistantService(
                sp.GetRequiredService<GitHubStore.App.Services.Ai.IAiClient>(),
                sp.GetRequiredService<ICatalogService>(), sp.GetRequiredService<IManagedAppLauncher>(),
                sp.GetRequiredService<GitHubStore.App.Services.Ai.IReadmeSummaryService>()));
        services.AddSingleton<GitHubStore.App.Services.Ai.IChineseReadmeService>(sp =>
            new GitHubStore.App.Services.Ai.ChineseReadmeService(
                sp.GetRequiredService<GitHubStore.App.Services.Ai.IReadmeSummaryService>(),
                sp.GetRequiredService<GitHubStore.App.Services.Ai.IAiClient>(),
                sp.GetRequiredService<PreferencesService>(), DataDirectory,
                cacheStore: sp.GetRequiredService<IAiCacheStore>()));
        services.AddSingleton<IDiscoveryFeedService>(sp =>
            new GitHubStore.App.Services.Discovery.DiscoveryFeedService(sp.GetRequiredService<HttpClient>(), DataDirectory));
        services.AddSingleton<IDiscoveryReviewService>(sp =>
            new GitHubStore.App.Services.Discovery.DiscoveryReviewService(sp.GetRequiredService<GitHubStore.App.Services.Ai.IAiClient>()));
        services.AddSingleton<DiscoveryHomeViewModel>();
        services.AddSingleton<CatalogViewModel>();
        services.AddSingleton<ILauncherProgramResolver, GitHubStore.App.Services.Launcher.LauncherProgramResolver>();
        services.AddSingleton<IManualAppLauncher>(sp => new GitHubStore.App.Services.Launcher.ManualAppLauncher(DataDirectory,
            consoleStarter: (path, directory, arguments, keepOpen) => sp.GetRequiredService<GitHubStore.App.Services.Launcher.ConsoleLauncher>()
                .Launch(path, directory, arguments, keepOpen)));
        services.AddSingleton<ILauncherCustomizationStore>(_ => new GitHubStore.App.Services.Launcher.LauncherCustomizationStore(DataDirectory));
        services.AddSingleton<ILauncherHotkeyRegistry>(_ => new GitHubStore.App.Services.Launcher.LauncherHotkeyRegistry());
        services.AddSingleton<LauncherViewModel>(sp => new LauncherViewModel(
            sp.GetRequiredService<IManagedAppLauncher>(), sp.GetRequiredService<LocalizationService>(),
            sp.GetRequiredService<ICatalogService>(), sp.GetRequiredService<IManualAppLauncher>(),
            sp.GetRequiredService<ILauncherCustomizationStore>(), sp.GetRequiredService<ILauncherHotkeyRegistry>(),
            sp.GetRequiredService<ILauncherProgramResolver>(),
            preferences: sp.GetRequiredService<PreferencesService>(),
            installedPrograms: sp.GetRequiredService<IInstalledProgramService>()));
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton(sp => new InstalledViewModel(
            sp.GetRequiredService<IInstalledProgramService>(), sp.GetRequiredService<LocalizationService>(),
            sp.GetRequiredService<GitHubStore.App.Services.Ai.IAiAssistantService>(),
            sp.GetRequiredService<GitHubStore.App.Services.Installation.PortableUpgradeService>(),
            sp.GetRequiredService<IAppInstallService>(),
            sp.GetRequiredService<PreferencesService>()));
        services.AddTransient<AddRepositoryViewModel>();
        services.AddTransient<ShellViewModel>();
        services.AddTransient<MainPage>();
        services.AddTransient<MainWindow>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }
}
