using GitHubStore.App.Services;
using Xunit;

namespace GitHubStore.Core.Tests;

/// <summary>安装包内置种子数据库的首次启动采用规则。</summary>
[Trait("Category", "Unit")]
public sealed class SeedDatabaseBootstrapTests
{
    [Fact]
    public void AdoptsSeedOnlyWhenUserDatabaseIsMissing()
    {
        using var directory = new TempDirectory();
        var appDirectory = Path.Combine(directory.DirectoryPath, "app");
        var dataDirectory = Path.Combine(directory.DirectoryPath, "data");
        Directory.CreateDirectory(Path.Combine(appDirectory, "seed"));
        var seed = Path.Combine(appDirectory, "seed", SeedDatabaseBootstrap.DatabaseFileName);
        File.WriteAllBytes(seed, [1, 2, 3, 4]);

        Assert.True(SeedDatabaseBootstrap.AdoptIfNeeded(dataDirectory, appDirectory));
        var target = Path.Combine(dataDirectory, SeedDatabaseBootstrap.DatabaseFileName);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(target));

        // 已有用户数据库：不再覆盖。
        File.WriteAllBytes(target, [9, 9]);
        Assert.False(SeedDatabaseBootstrap.AdoptIfNeeded(dataDirectory, appDirectory));
        Assert.Equal(new byte[] { 9, 9 }, File.ReadAllBytes(target));
    }

    [Fact]
    public void MissingSeedIsIgnored()
    {
        using var directory = new TempDirectory();
        Assert.False(SeedDatabaseBootstrap.AdoptIfNeeded(
            Path.Combine(directory.DirectoryPath, "data"), Path.Combine(directory.DirectoryPath, "no-app")));
    }

    [Fact]
    public void DoesNotAdoptSeedWhenLegacyUserDataExists()
    {
        using var directory = new TempDirectory();
        var appDirectory = Path.Combine(directory.DirectoryPath, "app");
        var dataDirectory = Path.Combine(directory.DirectoryPath, "data");
        Directory.CreateDirectory(Path.Combine(appDirectory, "seed"));
        File.WriteAllBytes(Path.Combine(appDirectory, "seed", SeedDatabaseBootstrap.DatabaseFileName), [1, 2, 3]);
        Directory.CreateDirectory(dataDirectory);
        // 旧版本的 settings.json 存在：升级必须走迁移，而不是被种子库抢先。
        File.WriteAllText(Path.Combine(dataDirectory, "settings.json"), "{}");

        Assert.False(SeedDatabaseBootstrap.AdoptIfNeeded(dataDirectory, appDirectory));
        Assert.False(File.Exists(Path.Combine(dataDirectory, SeedDatabaseBootstrap.DatabaseFileName)));
    }
}
