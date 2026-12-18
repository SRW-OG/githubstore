using GitHubStore.App.Services.Inventory;
using GitHubStore.Core.Abstractions;
using Xunit;

namespace GitHubStore.Core.Tests;

/// <summary>Setup 安装器写在自己目录里的卸载程序：只在唯一候选、且通过命令校验时才会被采用。</summary>
[Trait("Category", "Unit")]
public sealed class BundledUninstallerTests
{
    [Fact]
    public void Find_AcceptsSingleTopLevelUninstallerInReceiptDirectory()
    {
        using var fixture = new Fixture("unins000.exe", "tool.exe");
        var receipt = fixture.Receipt();
        var command = new BundledUninstallerService(new FakeLauncher(receipt)).Find(receipt);

        Assert.NotNull(command);
        Assert.Equal(Path.Combine(fixture.Target, "unins000.exe"), command!.FileName);
        Assert.Equal(string.Empty, command.Arguments);
    }

    [Fact]
    public void Find_RejectsAmbiguousOrNestedCandidates()
    {
        using (var ambiguous = new Fixture("unins000.exe", "uninstall.exe", "tool.exe"))
        {
            var receipt = ambiguous.Receipt();
            Assert.Null(new BundledUninstallerService(new FakeLauncher(receipt)).Find(receipt));
        }

        using var nested = new Fixture("tool.exe");
        Directory.CreateDirectory(Path.Combine(nested.Target, "sub"));
        File.WriteAllBytes(Path.Combine(nested.Target, "sub", "unins000.exe"), []);
        var nestedReceipt = nested.Receipt();
        Assert.Null(new BundledUninstallerService(new FakeLauncher(nestedReceipt)).Find(nestedReceipt));
    }

    [Fact]
    public async Task UninstallAsync_RunsTheValidatedBundledCommand()
    {
        using var fixture = new Fixture("unins000.exe");
        var receipt = fixture.Receipt();
        var launcher = new FakeLauncher(receipt);
        var calls = new List<UninstallCommand>();
        var service = new BundledUninstallerService(launcher, (command, _) =>
        {
            calls.Add(command);
            return Task.FromResult(0);
        });

        var result = await service.UninstallAsync(receipt.InstallId);

        Assert.True(result.Started);
        Assert.Equal(UninstallRemovalKind.UninstallerLaunched, result.Kind);
        var call = Assert.Single(calls);
        Assert.Equal(Path.Combine(fixture.Target, "unins000.exe"), call.FileName);
        Assert.Equal(string.Empty, call.Arguments);
    }

    [Fact]
    public async Task ScanAndLaunch_UseBundledUninstallerWhenNoWindowsRegistrationExists()
    {
        using var fixture = new Fixture("unins000.exe");
        var receipt = fixture.Receipt();
        var launcher = new FakeLauncher(receipt);
        var calls = 0;
        var service = new ManagedInstalledProgramService(launcher,
            registered: new RegisteredUninstallService(launcher, reader: () => []),
            bundled: new BundledUninstallerService(launcher, (_, _) =>
            {
                calls++;
                return Task.FromResult(0);
            }));

        var program = Assert.Single(await service.ScanAsync());

        Assert.True(program.BundledUninstallerAvailable);
        Assert.Equal(UninstallRegistrationStatus.BundledUninstaller, program.RegistrationStatus);
        Assert.True(program.CanUninstall);
        Assert.NotNull(program.UninstallString);
        var result = await service.LaunchUninstallAsync(program);
        Assert.True(result.Started);
        Assert.Equal(1, calls);
    }

    private static InstallRecord CreateReceipt(string target)
    {
        var sourceId = new SourceInstanceId(Guid.NewGuid());
        var appId = new AppId(sourceId, new PackageId("fixture/tool"));
        return new InstallRecord
        {
            InstallId = "install-bundled",
            AppId = appId,
            Source = new SourceBinding
            {
                SourceId = sourceId, PackageId = appId.PackageId, SourceRevision = 1,
                SourceEntryUrl = new Uri("https://example.invalid/source.json"), InstallerId = "inno-x64",
            },
            ReleaseKey = "stable:1.0", Origin = Origin.Store, State = InstallState.Done,
            Strategy = Strategy.Custom, Installer = InstallerKind.Inno, Channel = Channel.Http,
            Version = new GitHubStore.Core.Abstractions.Version { Raw = "1.0", Scheme = VersionScheme.Semver },
            TargetDir = target, ExePath = Path.Combine(target, "tool.exe"),
            InstalledAt = DateTimeOffset.UtcNow,
        };
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; }
        public string Target { get; }

        public Fixture(params string[] files)
        {
            Root = Path.Combine(Path.GetTempPath(), "GitHubStore-bundled-" + Guid.NewGuid().ToString("N"));
            Target = Path.Combine(Root, "app");
            Directory.CreateDirectory(Target);
            foreach (var file in files) File.WriteAllBytes(Path.Combine(Target, file), []);
        }

        public InstallRecord Receipt() => CreateReceipt(Target);

        public void Dispose()
        {
            try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed class FakeLauncher(InstallRecord receipt) : IManagedAppLauncher
    {
        public event EventHandler? Changed { add { } remove { } }
        public Task<InstallRecord?> GetAsync(string installId, CancellationToken ct = default) =>
            Task.FromResult<InstallRecord?>(string.Equals(installId, receipt.InstallId, StringComparison.Ordinal) ? receipt : null);
        public Task<IReadOnlyList<LauncherApp>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LauncherApp>>([new LauncherApp
            {
                InstallId = receipt.InstallId, AppId = receipt.AppId, DisplayName = "Tool",
                InstallDirectory = receipt.TargetDir!, ExecutablePath = receipt.ExePath!,
            }]);
        public Task RegisterCompletedInstallAsync(InstallRecord installation, string displayName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UnregisterAsync(string installId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LauncherLaunchResult> LaunchAsync(string installId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
