namespace GitHubStore.Core.Abstractions;

/// <summary>
/// 软件目录快照（等价于旧 `github-catalog.json` 的 envelope）。
/// 由目录存储实现持久化；生产环境落在 SQLite，测试可继续用 JSON 回退。
/// </summary>
public sealed record CatalogCacheSnapshot
{
    public required IReadOnlyList<AppDetail> Entries { get; init; }
    public required IReadOnlyList<string> SuppressedRepositoryKeys { get; init; }
    public IReadOnlyList<string>? LibraryRepositoryKeys { get; init; }
    public required IReadOnlyList<string> ManualRepositoryKeys { get; init; }
    /// <summary>远端软件库文件的 ETag（用于 If-None-Match，未变化时返回 304）。</summary>
    public string? LibraryETag { get; init; }
    public DateTimeOffset? LibraryLastModified { get; init; }
}

/// <summary>GitHub API 元数据缓存的一条记录（releases/tags 等），带 ETag 用于条件请求。</summary>
public sealed record CatalogApiCacheEntry(string Path, string? ETag, string Body, DateTimeOffset FetchedAt);

/// <summary>一次“最新版本”探测结果，来源标注为 redirect/atom，便于区分可信度。</summary>
public sealed record LatestVersionInfo(
    string RepositoryKey, string? LatestTag, string? LatestVersion, DateTimeOffset CheckedAt, string Source);

/// <summary>
/// 软件目录相关的 SQLite 存储。目录快照按“一条应用一行”的规范化行存 JSON 负载，
/// 并保留 library ETag/Last-Modified、每应用 fetched_at，以及 API 缓存与版本探测结果。
/// </summary>
public interface ICatalogDatabase
{
    /// <summary>读取目录快照；没有持久化数据时返回 null（调用方决定是否读取旧 JSON 文件）。</summary>
    Task<CatalogCacheSnapshot?> LoadSnapshotAsync(CancellationToken ct = default);

    Task SaveSnapshotAsync(CatalogCacheSnapshot snapshot, CancellationToken ct = default);

    Task<IReadOnlyList<CatalogApiCacheEntry>> LoadApiCacheAsync(CancellationToken ct = default);

    /// <summary>整体替换 API 缓存（规模很小，通常 &lt; 200 条）。</summary>
    Task ReplaceApiCacheAsync(IReadOnlyList<CatalogApiCacheEntry> entries, CancellationToken ct = default);

    Task<LatestVersionInfo?> GetLatestVersionAsync(string repositoryKey, CancellationToken ct = default);

    Task SaveLatestVersionAsync(LatestVersionInfo info, CancellationToken ct = default);
}

/// <summary>免 GitHub REST API 配额的最新版本探测（网页 releases/latest 重定向 / releases.atom）。</summary>
public interface IAppVersionProbe
{
    /// <summary>
    /// 查询仓库的最新发行版本。不访问 api.github.com；结果带 TTL 缓存，可离线命中。
    /// 返回 null 表示无法确定（无发行、网络失败或响应不符合预期），调用方不得据此猜测版本。
    /// </summary>
    Task<LatestVersionInfo?> ProbeAsync(string owner, string repository, CancellationToken ct = default);
}
