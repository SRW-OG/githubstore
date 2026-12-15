using System.Text.Json;
using GitHubStore.App.Services.Launcher;
using GitHubStore.Core.Abstractions;
using Xunit;
using Version = GitHubStore.Core.Abstractions.Version;

namespace GitHubStore.Core.Tests;

/// <summary>
/// 旧 JSON 数据一次性迁移到 SQLite 的行为，以及规范化表结构对嵌套字段的保真往返。
/// 这些用例覆盖“迁移一次、备份、幂等”以及 Shortcuts/Parts/Fingerprint/Source 的完整往返。
/// </summary>
public sealed class AppDataMigrationTests
{
    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static string Envelope(object[] entries) =>
        JsonSerializer.Serialize(new { schemaVersion = 1, entries }, CamelCase);

    [Fact]
    public async Task ManagedLegacyJsonMigratesOnceAndIsBackedUp()
    {
        using var fixture = new Fixture();
        var receipt = fixture.Installation("app1");
        var legacyPath = Path.Combine(fixture.DataDirectory, "managed-apps.json");
        Directory.CreateDirectory(fixture.DataDirectory);
        await File.WriteAllTextAsync(legacyPath, Envelope([new { displayName = "App One", installation = receipt }]));

        var first = await fixture.Launcher().ListAsync();
        Assert.Equal("App One", Assert.Single(first).DisplayName);
        Assert.False(File.Exists(legacyPath));
        Assert.Single(Directory.GetFiles(fixture.DataDirectory, "managed-apps.json.migrated-*.bak"));

        // 再次启动：从数据库读取，不能再导入一次，也不能产生重复。
        var second = await fixture.Launcher().ListAsync();
        Assert.Single(second);
        Assert.Single(await StoreProbe.ManagedAsync(fixture.DataDirectory));
    }

    [Fact]
    public async Task ManualLegacyJsonMigratesOnceAndIsBackedUp()
    {
        using var fixture = new Fixture();
        var target = fixture.TargetFile("tool.exe");
        var legacyPath = Path.Combine(fixture.DataDirectory, "manual-launcher.json");
        Directory.CreateDirectory(fixture.DataDirectory);
        var record = new ManualEntryRecord("manual-1", "Manual Tool", target, new CategoryId("tools"), DateTimeOffset.UtcNow, "--x");
        await File.WriteAllTextAsync(legacyPath, Envelope([record]));

        var first = Assert.Single(await fixture.Manual().ListAsync());
        Assert.Equal("Manual Tool", first.DisplayName);
        Assert.Equal("--x", first.Arguments);
        Assert.False(File.Exists(legacyPath));
        Assert.Single(Directory.GetFiles(fixture.DataDirectory, "manual-launcher.json.migrated-*.bak"));

        Assert.Single(await fixture.Manual().ListAsync());
        Assert.Single(await StoreProbe.ManualAsync(fixture.DataDirectory));
    }

    [Fact]
    public async Task CustomizationLegacyJsonMigratesOnceAndIsBackedUp()
    {
        using var fixture = new Fixture();
        var legacyPath = Path.Combine(fixture.DataDirectory, "launcher-customizations.json");
        Directory.CreateDirectory(fixture.DataDirectory);
        var record = new LauncherCustomization
        {
            EntryId = "install-app1", IsManual = false, DisplayName = "Pinned", HasCategoryOverride = true,
            Category = new CategoryId("system"), LaunchCount = 7,
            Options = new LauncherEntryOptions { Arguments = "--go", LaunchMode = LaunchMode.PowerShell, KeepConsoleWindowOpen = false },
        };
        await File.WriteAllTextAsync(legacyPath, Envelope([record]));

        var first = Assert.Single(await fixture.Customizations().ListAsync());
        Assert.Equal(7, first.LaunchCount);
        Assert.Equal("--go", first.Options.Arguments);
        Assert.Equal(LaunchMode.PowerShell, first.Options.LaunchMode);
        Assert.False(File.Exists(legacyPath));

        Assert.Single(await fixture.Customizations().ListAsync());
        Assert.Single(await StoreProbe.CustomizationsAsync(fixture.DataDirectory));
    }

    [Fact]
    public async Task ReceiptNestedFieldsRoundTripThroughSqlite()
    {
        using var fixture = new Fixture();
        var appId = fixture.AppId("app1");
        var receipt = fixture.Installation("app1") with
        {
            Version = new Version { Raw = "1.2.3", Scheme = VersionScheme.Semver, Parts = [1, 2, 3], Pre = "rc1" },
            Shortcuts = ["C:\\ProgramData\\Microsoft\\Windows\\Start Menu\\App.lnk"],
            Fingerprint = new Fingerprint
            {
                AssetSha256 = "abc123", Publisher = "Pub", ProductName = "Product", AppId = appId, Marker = "marker",
            },
            UninstallString = "\"C:\\Apps\\app1\\unins.exe\" /S",
            ProductCode = "{11111111-2222-3333-4444-555555555555}",
        };

        var launcher = fixture.Launcher();
        await launcher.RegisterCompletedInstallAsync(receipt, "App One");
        var stored = await launcher.GetAsync(receipt.InstallId);

        Assert.NotNull(stored);
        Assert.Equal(receipt.Version.Raw, stored!.Version.Raw);
        Assert.Equal(receipt.Version.Parts, stored.Version.Parts);
        Assert.Equal("rc1", stored.Version.Pre);
        Assert.Equal(receipt.Shortcuts, stored.Shortcuts);
        Assert.Equal("abc123", stored.Fingerprint.AssetSha256);
        Assert.Equal("Pub", stored.Fingerprint.Publisher);
        Assert.Equal(appId, stored.Fingerprint.AppId);
        Assert.Equal("marker", stored.Fingerprint.Marker);
        Assert.Equal(receipt.Source.SourceEntryUrl, stored.Source.SourceEntryUrl);
        Assert.Equal(receipt.UninstallString, stored.UninstallString);
        Assert.Equal(receipt.ProductCode, stored.ProductCode);
    }

    private sealed class Fixture : IDisposable
    {
        public string Base { get; } = Path.Combine(Path.GetTempPath(), "githubstore-migration-" + Guid.NewGuid().ToString("N"));
        public string DataDirectory => Path.Combine(Base, "data");
        public string InstallRoot => Path.Combine(Base, "apps");

        public Fixture()
        {
            Directory.CreateDirectory(InstallRoot);
            Directory.CreateDirectory(DataDirectory);
        }

        public ManagedAppLauncher Launcher() => new(DataDirectory, InstallRoot, (_, _) => true);
        public ManualAppLauncher Manual() => new(DataDirectory);
        public LauncherCustomizationStore Customizations() => new(DataDirectory);

        public string TargetFile(string name)
        {
            var path = Path.Combine(Base, name);
            File.WriteAllText(path, "fixture target");
            return path;
        }

        public AppId AppId(string name) =>
            new(new SourceInstanceId(new Guid("4e5bd1d2-b2d2-44de-af68-1b22b562fe71")), new PackageId("fixture/" + name));

        public InstallRecord Installation(string name)
        {
            var target = Path.Combine(InstallRoot, name);
            Directory.CreateDirectory(target);
            var executable = Path.Combine(target, "tool.exe");
            File.WriteAllText(executable, "fake test exe; never executed");
            var appId = AppId(name);
            return new InstallRecord
            {
                InstallId = "install-" + name,
                AppId = appId,
                Source = new SourceBinding
                {
                    SourceId = appId.SourceId, PackageId = appId.PackageId, SourceRevision = 1,
                    SourceEntryUrl = new Uri("https://example.invalid/source.json"), InstallerId = "portable-x64",
                },
                ReleaseKey = "stable:1.0", Origin = Origin.Store, State = InstallState.Done,
                Strategy = Strategy.Green, Installer = InstallerKind.Portable, Channel = Channel.Http,
                Version = new Version { Raw = "1.0", Scheme = VersionScheme.Semver },
                TargetDir = target, ExePath = executable, InstalledAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
        }

        public void Dispose()
        {
            try { if (Directory.Exists(Base)) Directory.Delete(Base, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
