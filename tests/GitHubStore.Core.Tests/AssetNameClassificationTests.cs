using GitHubStore.Core.Abstractions;
using GitHubStore.Core.Catalog;
using Xunit;

namespace GitHubStore.Core.Tests;

public sealed class AssetNameClassificationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
    private const string SourceWeftUrl = "https://github.com/SourceWeft/SourceWeft";

    [Fact]
    public void Parse_KeepsInstallerAssetsForProductWhoseNameStartsWithSource()
    {
        var detail = GitHubResponseParser.Parse(
            ApiFixture.RepositoryJson("SourceWeft", "SourceWeft"),
            ApiFixture.ReleaseJson(SourceWeftUrl, "v0.3.0-rc.13",
                ("SourceWeft_0.3.0-rc.13_windows-x86_64.exe", 5338301), ("SourceWeft_x64-setup.exe", 5338301)),
            Now);

        var assets = Assert.Single(detail.Releases).Assets;
        Assert.Equal(2, assets.Count);
        Assert.All(assets, asset => Assert.Equal(AssetKind.InstallerExe, asset.Kind));
        Assert.True(detail.App.WindowsReady);
    }

    [Fact]
    public void Parse_StillDropsStandaloneSourceArchives()
    {
        var detail = GitHubResponseParser.Parse(
            ApiFixture.RepositoryJson("fixture", "Tool"),
            ApiFixture.ReleaseJson("https://github.com/fixture/Tool", "v1",
                ("source.zip", 1), ("sources.tar.gz", 1), ("Tool-source.zip", 1), ("Tool-win-x64.exe", 1)),
            Now);

        var asset = Assert.Single(Assert.Single(detail.Releases).Assets);
        Assert.Equal("Tool-win-x64.exe", asset.Name);
    }

    [Fact]
    public void GetEligibleAssets_FindsSourceWeftWindowsInstaller()
    {
        var detail = GitHubResponseParser.Parse(
            ApiFixture.RepositoryJson("SourceWeft", "SourceWeft"),
            ApiFixture.ReleaseJson(SourceWeftUrl, "v0.3.0-rc.13",
                ("SourceWeft_0.3.0-rc.13_windows-x86_64.exe", 5338301), ("SourceWeft_x64-setup.exe", 5338301)),
            Now);
        var policy = new PackagePolicy
        {
            AssetRules = [new PackageAssetRule { Architecture = Arch.Unknown, Include = ["*"] }],
        };

        var eligible = DefaultAssetSelectionPolicy.GetEligibleAssets(
            detail.Releases.SelectMany(r => r.Assets), Arch.Amd64, "SourceWeft/SourceWeft", policy);

        Assert.Contains(eligible, asset => asset.Name == "SourceWeft_0.3.0-rc.13_windows-x86_64.exe");
        Assert.Contains(eligible, asset => asset.Name == "SourceWeft_x64-setup.exe");
    }
}
