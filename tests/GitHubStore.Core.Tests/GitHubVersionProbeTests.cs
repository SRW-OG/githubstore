using System.Net;
using System.Net.Http;
using System.Text;
using GitHubStore.Core.Catalog;
using GitHubStore.Persistence;
using Xunit;

namespace GitHubStore.Core.Tests;

/// <summary>免 GitHub REST API 配额的最新版本探测：网页重定向、atom 回退与本地 TTL 缓存。</summary>
[Trait("Category", "Unit")]
public sealed class GitHubVersionProbeTests
{
    [Fact]
    public async Task RedirectProvidesTagWithoutTouchingApiHostAndIsCached()
    {
        using var directory = new TempDirectory();
        var database = new SqliteCatalogDatabase(directory.DirectoryPath);
        var handler = new StubHttpHandler(request =>
        {
            if (request.RequestUri!.Host == "github.com"
                && request.RequestUri.AbsolutePath.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                var redirected = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://github.com/fixture/ToolBox/releases/tag/V2.0.0"),
                };
                return redirected;
            }
            throw new InvalidOperationException("Unexpected request: " + request.RequestUri);
        });

        var probe = new GitHubVersionProbe(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, database);
        var result = await probe.ProbeAsync("fixture", "ToolBox");

        Assert.NotNull(result);
        Assert.Equal("V2.0.0", result!.LatestTag);
        Assert.Equal("2.0.0", result.LatestVersion);
        Assert.Equal("redirect", result.Source);
        Assert.DoesNotContain(handler.Requests, uri => uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase));

        // 第二次探测：命中 SQLite 缓存，不再发起任何网络请求。
        var offline = new StubHttpHandler(_ => throw new InvalidOperationException("cache should serve this."));
        var cachedProbe = new GitHubVersionProbe(new HttpClient(offline) { Timeout = Timeout.InfiniteTimeSpan }, database);
        var cached = await cachedProbe.ProbeAsync("fixture", "ToolBox");
        Assert.Equal("V2.0.0", cached!.LatestTag);
        Assert.Empty(offline.Requests);
    }

    [Fact]
    public async Task FallsBackToAtomWhenNoTagRedirectHappens()
    {
        using var directory = new TempDirectory();
        var database = new SqliteCatalogDatabase(directory.DirectoryPath);
        var atom = """
            <?xml version="1.0" encoding="utf-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry><title>v3.1.4</title><updated>2026-01-01T00:00:00Z</updated></entry>
            </feed>
            """;
        var handler = new StubHttpHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                // 仓库没有 latest release：重定向后停留在 /releases，没有 tag 段。
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://github.com/fixture/ToolBox/releases"),
                };
            }
            if (uri.AbsolutePath.EndsWith("/releases.atom", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(atom, Encoding.UTF8, "application/atom+xml") };
            throw new InvalidOperationException("Unexpected request: " + uri);
        });

        var probe = new GitHubVersionProbe(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, database);
        var result = await probe.ProbeAsync("fixture", "ToolBox");

        Assert.NotNull(result);
        Assert.Equal("v3.1.4", result!.LatestTag);
        Assert.Equal("3.1.4", result.LatestVersion);
        Assert.Equal("atom", result.Source);
        Assert.DoesNotContain(handler.Requests, uri => uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task InvalidCoordinatesReturnNull()
    {
        using var directory = new TempDirectory();
        var probe = new GitHubVersionProbe(
            new HttpClient(new StubHttpHandler(_ => throw new InvalidOperationException("must not request."))),
            new SqliteCatalogDatabase(directory.DirectoryPath));

        Assert.Null(await probe.ProbeAsync("", "ToolBox"));
        Assert.Null(await probe.ProbeAsync("fixture", "bad/repo"));
    }
}
