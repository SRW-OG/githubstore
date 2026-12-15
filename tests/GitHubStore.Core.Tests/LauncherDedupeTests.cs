using GitHubStore.App.Services.Localization;
using GitHubStore.App.ViewModels;
using GitHubStore.Core.Abstractions;
using Xunit;

namespace GitHubStore.Core.Tests;

/// <summary>启动器跨来源去重：同一 EXE 默认只保留商店条目，可关闭后两者并存。</summary>
[Trait("Category", "Unit")]
public sealed class LauncherDedupeTests
{
    [Fact]
    public async Task SameExecutableShowsOnlyStoreCardByDefaultAndBothWhenDisabled()
    {
        var managed = new ManagedStub
        {
            Entries =
            [
                new LauncherApp
                {
                    InstallId = "install-tool",
                    AppId = new AppId(new SourceInstanceId(Guid.NewGuid()), new PackageId("fixture/tool")),
                    DisplayName = "Tool",
                    InstallDirectory = @"C:\Apps\Tool",
                    ExecutablePath = @"C:\Apps\Tool\tool.exe",
                    IsAvailable = true,
                },
            ],
        };
        var manual = new ManualStub
        {
            Entries =
            [
                new ManualLauncherEntry
                {
                    Id = "manual-1", DisplayName = "Tool (manual)",
                    Path = @"c:\apps\tool\TOOL.EXE", AddedAt = DateTimeOffset.UtcNow,
                },
            ],
        };
        using var viewModel = new LauncherViewModel(managed, new LocalizationService("zh-CN"), manualLauncher: manual);

        await viewModel.RefreshEntriesAsync();
        var only = Assert.Single(viewModel.Apps);
        Assert.False(only.IsManual);
        Assert.Equal("Tool", only.DisplayName);

        // 关闭去重后，商店条目与手动条目并存。
        viewModel.DedupeManualLauncherEntries = false;
        Assert.Equal(2, viewModel.Apps.Count);
        Assert.Contains(viewModel.Apps, item => item.IsManual);
    }

    private sealed class ManagedStub : IManagedAppLauncher
    {
        public event EventHandler? Changed { add { } remove { } }
        public IReadOnlyList<LauncherApp> Entries { get; set; } = [];
        public Task<IReadOnlyList<LauncherApp>> ListAsync(CancellationToken ct = default) => Task.FromResult(Entries);
        public Task RegisterCompletedInstallAsync(InstallRecord installation, string displayName, CancellationToken ct = default) => Task.CompletedTask;
        public Task UnregisterAsync(string installId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<LauncherLaunchResult> LaunchAsync(string installId, CancellationToken ct = default) => Task.FromResult(new LauncherLaunchResult(true));
    }

    private sealed class ManualStub : IManualAppLauncher
    {
        public IReadOnlyList<ManualLauncherEntry> Entries { get; set; } = [];
        public Task<IReadOnlyList<ManualLauncherEntry>> ListAsync(CancellationToken ct = default) => Task.FromResult(Entries);
        public Task<ManualLauncherEntry> AddAsync(string path, string displayName, CategoryId? category = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task RemoveAsync(string id, CancellationToken ct = default) => Task.CompletedTask;
        public Task<LauncherLaunchResult> LaunchAsync(string id, CancellationToken ct = default) => Task.FromResult(new LauncherLaunchResult(true));
    }
}
