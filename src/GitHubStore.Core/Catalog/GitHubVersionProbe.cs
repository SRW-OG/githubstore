using System.Xml.Linq;
using GitHubStore.Core.Abstractions;

namespace GitHubStore.Core.Catalog;

/// <summary>
/// 免 GitHub REST API 配额的最新版本探测：
/// 1) 请求网页 <c>github.com/{owner}/{repo}/releases/latest</c>，读取重定向后的 <c>/releases/tag/{tag}</c>；
/// 2) 失败时读取 <c>releases.atom</c> 的第一条标题。
/// 两者都不访问 api.github.com，因此不消耗 REST 额度（仍受正常网页访问频率限制）。
/// 结果写入目录数据库并带 TTL，重复检查优先命中本地缓存。
/// </summary>
public sealed class GitHubVersionProbe : IAppVersionProbe
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private readonly HttpClient _http;
    private readonly ICatalogDatabase? _database;

    public GitHubVersionProbe(HttpClient httpClient, ICatalogDatabase? database = null)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _database = database;
    }

    public Task<LatestVersionInfo?> ProbeAsync(string owner, string repository, CancellationToken ct = default)
        => ProbeAsync(owner, repository, forceRefresh: false, ct);

    public async Task<LatestVersionInfo?> ProbeAsync(string owner, string repository, bool forceRefresh, CancellationToken ct = default)
    {
        if (!ValidSegment(owner) || !ValidSegment(repository)) return null;
        var key = $"{owner}/{repository}".ToLowerInvariant();

        if (!forceRefresh && _database is not null)
        {
            try
            {
                var cached = await _database.GetLatestVersionAsync(key, ct).ConfigureAwait(false);
                if (cached is not null && DateTimeOffset.UtcNow - cached.CheckedAt < DefaultTtl) return cached;
            }
            catch (Exception ex) when (ex is AppStoreException or IOException or InvalidOperationException)
            { /* 缓存是可选优化，读取失败时继续走网络探测。 */ }
        }

        var result = await ProbeRedirectAsync(owner, repository, key, ct).ConfigureAwait(false)
            ?? await ProbeAtomAsync(owner, repository, key, ct).ConfigureAwait(false);
        if (result is not null && _database is not null)
        {
            try { await _database.SaveLatestVersionAsync(result, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is AppStoreException or IOException or InvalidOperationException)
            { /* 写入失败不影响本次探测结果。 */ }
        }
        return result;
    }

    private async Task<LatestVersionInfo?> ProbeRedirectAsync(string owner, string repository, string key, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repository)}/releases/latest");
            request.Headers.UserAgent.ParseAdd("GitHubStore/0.1");
            // 只读响应头，跟随重定向后从最终 URL 取 tag，不下载页面正文。
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var final = response.RequestMessage?.RequestUri;
            if (final is not { IsAbsoluteUri: true } || final.Scheme != Uri.UriSchemeHttps
                || !string.Equals(final.Host, "github.com", StringComparison.OrdinalIgnoreCase)) return null;
            var segments = final.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var releases = Array.FindIndex(segments, segment => segment.Equals("releases", StringComparison.OrdinalIgnoreCase));
            if (releases < 0 || releases + 2 >= segments.Length
                || !segments[releases + 1].Equals("tag", StringComparison.OrdinalIgnoreCase)) return null;
            var tag = Uri.UnescapeDataString(segments[releases + 2]);
            if (!ValidTag(tag)) return null;
            return new LatestVersionInfo(key, tag, NormalizeVersion(tag), DateTimeOffset.UtcNow, "redirect");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        { return null; }
    }

    private async Task<LatestVersionInfo?> ProbeAtomAsync(string owner, string repository, string key, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repository)}/releases.atom");
            request.Headers.UserAgent.ParseAdd("GitHubStore/0.1");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (body.Length > 512 * 1024) return null;
            var document = XDocument.Parse(body);
            XNamespace atom = "http://www.w3.org/2005/Atom";
            var title = document.Root?.Elements(atom + "entry").FirstOrDefault()?.Element(atom + "title")?.Value?.Trim();
            if (!ValidTag(title)) return null;
            return new LatestVersionInfo(key, title, NormalizeVersion(title!), DateTimeOffset.UtcNow, "atom");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Xml.XmlException or InvalidOperationException)
        { return null; }
    }

    private static bool ValidSegment(string? value) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= 100 && value == value.Trim() && !value.Any(char.IsControl) && !value.Contains('/');

    private static bool ValidTag(string? tag) => !string.IsNullOrWhiteSpace(tag)
        && tag.Length <= 200 && tag == tag.Trim() && !tag.Any(char.IsControl);

    private static string NormalizeVersion(string tag)
    {
        var trimmed = tag.Trim();
        return trimmed.Length > 1 && (trimmed[0] is 'v' or 'V') && char.IsDigit(trimmed[1]) ? trimmed[1..] : trimmed;
    }
}
