using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GitHubStore.Core.Abstractions;
using SortKey = GitHubStore.Core.Abstractions.SortKey;

namespace GitHubStore.Core.Catalog;

/// <summary>
/// Public GitHub repository metadata with an offline seed and an atomic per-user cache.
/// Repository membership is local user data, not a signed software source or install approval.
/// </summary>
public sealed partial class GitHubCatalogService : ICatalogService, ISearchService, IRepositoryCatalogService, IPackagePolicyCatalogService, ICatalogAppRefresher
{
    public static SourceInstanceId ManualSourceId { get; } = new(new Guid("bf1d349a-2696-40b5-98ac-b8f37e904d86"));
    private static readonly JsonSerializerOptions CacheJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private const int MaximumJsonBytes = 8 * 1024 * 1024;
    /// <summary>releases/tags 等变更不频繁的元数据在本地缓存的有效期（5～15 分钟区间取 10 分钟）。</summary>
    private static readonly TimeSpan MetadataCacheTtl = TimeSpan.FromMinutes(10);
    /// <summary>生产环境批量刷新时相邻两个仓库之间的默认最小间隔，避免连续请求触发次级限流。</summary>
    public static readonly TimeSpan DefaultRefreshThrottle = TimeSpan.FromSeconds(1);
    private readonly HttpClient _http;
    private readonly Func<string?>? _tokenProvider;
    private readonly TimeSpan _refreshThrottle;
    private readonly string _cachePath;
    private readonly string _apiCachePath;
    private readonly ICatalogDatabase? _database;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // 近期 releases/tags 响应：键为请求 path，值保留 ETag 与原始正文，用于条件请求与本地缓存。
    private readonly Dictionary<string, ApiCacheEntry> _apiCache = new(StringComparer.Ordinal);
    private AppDetail[] _entries = [];
    private AppDetail[] _seedEntries = [];
    private HashSet<string> _suppressedRepositoryKeys = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _manualRepositoryKeys = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _libraryRepositoryKeys;
    private readonly bool _includeCuratedSeed;
    private bool _initialized;

    public GitHubCatalogService(HttpClient httpClient, string dataDirectory, bool includeCuratedSeed = false,
        Func<string?>? tokenProvider = null, TimeSpan? refreshThrottle = null, ICatalogDatabase? database = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _http = httpClient;
        _includeCuratedSeed = includeCuratedSeed;
        _tokenProvider = tokenProvider;
        // 组合根显式传入生产间隔；直接构造（含测试）默认不额外等待，避免无谓的批量延时。
        _refreshThrottle = refreshThrottle ?? TimeSpan.Zero;
        _database = database;
        _cachePath = Path.Combine(Path.GetFullPath(dataDirectory), "github-catalog.json");
        _apiCachePath = Path.Combine(Path.GetFullPath(dataDirectory), "github-api-cache.json");
    }

    public event EventHandler<CatalogUpdatedEventArgs>? CatalogUpdated;
    public string? LastCacheError { get; private set; }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            await LoadApiCacheAsync(ct).ConfigureAwait(false);
            var seeds = await ReadSeedAsync(ct).ConfigureAwait(false);
            var entries = seeds;
            var suppressed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string>? libraryKeys = null;
            var manualKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var migratedFromLegacyFile = false;

            // 优先从 SQLite 快照恢复；没有快照时再读旧 JSON 文件并迁移入库。
            LoadedState? loaded = null;
            if (_database is not null)
            {
                var snapshot = await _database.LoadSnapshotAsync(ct).ConfigureAwait(false);
                if (snapshot is not null)
                {
                    loaded = new LoadedState(2, snapshot.Entries.ToArray(), snapshot.SuppressedRepositoryKeys.ToArray(),
                        snapshot.LibraryRepositoryKeys?.ToArray(), snapshot.ManualRepositoryKeys.ToArray());
                }
            }
            if (loaded is null && File.Exists(_cachePath))
            {
                try
                {
                    loaded = await ReadCacheFileAsync(ct).ConfigureAwait(false);
                    migratedFromLegacyFile = _database is not null;
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or RepositoryCatalogException)
                {
                    LastCacheError = "cache_read_failed";
                    loaded = null;
                }
            }

            if (loaded is not null)
            {
                try
                {
                    (entries, suppressed, libraryKeys, manualKeys) = ApplyLoadedState(loaded, seeds);
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or RepositoryCatalogException)
                {
                    // 损坏或不合法的快照不能被空清单覆盖；回退到内置 seed，并保留原数据。
                    LastCacheError = "cache_read_failed";
                    entries = seeds;
                    suppressed.Clear();
                    libraryKeys = null;
                    manualKeys.Clear();
                    loaded = null;
                    migratedFromLegacyFile = false;
                }
            }

            ct.ThrowIfCancellationRequested();
            _libraryRepositoryKeys = libraryKeys;
            _manualRepositoryKeys = manualKeys;
            _seedEntries = libraryKeys is null ? seeds : entries.Where(e => libraryKeys.Contains(RepositoryKey(e.App))).ToArray();
            _suppressedRepositoryKeys = suppressed;
            Volatile.Write(ref _entries, entries);
            _initialized = true;

            if (_database is not null && migratedFromLegacyFile && loaded is not null)
            {
                try
                {
                    await PersistAsync(entries, suppressed, ct, libraryKeys, manualKeys).ConfigureAwait(false);
                    ArchiveLegacyCacheFile();
                }
                catch (RepositoryCatalogException) { /* 迁移写入失败：保留旧文件，下次启动重试。 */ }
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>读取旧 `github-catalog.json`（仅在迁移时使用），完整沿用原有结构与校验口径。</summary>
    private async Task<LoadedState> ReadCacheFileAsync(CancellationToken ct)
    {
        var info = new FileInfo(_cachePath);
        if (info.Length > MaximumJsonBytes) throw new JsonException("Cache too large.");
        var json = await File.ReadAllTextAsync(_cachePath, ct).ConfigureAwait(false);
        var cache = JsonSerializer.Deserialize<CacheEnvelope>(json, CacheJson);
        if (cache is null || cache.Entries is null) throw new JsonException("Invalid cache schema.");
        return new LoadedState(cache.SchemaVersion, cache.Entries, cache.SuppressedRepositoryKeys,
            cache.LibraryRepositoryKeys, cache.ManualRepositoryKeys);
    }

    /// <summary>把快照/旧文件内容还原为当前成员集合并复用原有校验（损坏即抛，不覆盖原数据）。</summary>
    private (AppDetail[] Entries, HashSet<string> Suppressed, HashSet<string>? LibraryKeys, HashSet<string> ManualKeys)
        ApplyLoadedState(LoadedState state, AppDetail[] seeds)
    {
        if (state.SchemaVersion is not (1 or 2) || state.Entries is null
            || state.SchemaVersion == 2 && state.SuppressedRepositoryKeys is null)
            throw new JsonException("Invalid cache schema.");
        ValidateEntries(state.Entries);
        var restoredSuppressed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (state.SchemaVersion == 2)
        {
            foreach (var key in state.SuppressedRepositoryKeys!)
            {
                if (key is null || RepositoryAddress.Parse(key).Key != key.ToLowerInvariant()
                    || !restoredSuppressed.Add(key)) throw new JsonException("Invalid suppressed repository key.");
            }
            if (state.Entries.Any(e => restoredSuppressed.Contains(RepositoryKey(e.App))))
                throw new JsonException("A repository cannot be present and suppressed.");
        }
        else if (!state.Entries.Any(e => RepositoryKey(e.App) == "microsoft/powertoys"))
        {
            // Version 1 had exactly one built-in repository. Only its absence proves a previous deletion.
            restoredSuppressed.Add("microsoft/powertoys");
        }

        HashSet<string>? libraryKeys = null;
        if (state.LibraryRepositoryKeys is not null)
        {
            libraryKeys = ValidateMembershipKeys(state.LibraryRepositoryKeys);
            if (state.ManualRepositoryKeys is null) throw new JsonException("Missing manual membership.");
        }
        // Cached curated entries follow the current bundled selection; manual repositories remain user data.
        var restored = state.Entries
            .Where(entry => libraryKeys is not null || state.ManualRepositoryKeys?.Contains(RepositoryKey(entry.App), StringComparer.OrdinalIgnoreCase) == true
                || !_includeCuratedSeed || entry.Curation is null
                || seeds.Any(seed => string.Equals(RepositoryKey(seed.App), RepositoryKey(entry.App), StringComparison.OrdinalIgnoreCase)))
            .Select(entry => entry with
            {
                App = entry.App with { Stale = true, Description = entry.DescriptionOverride ?? entry.App.Description },
                Capability = null, Install = null, Summary = null,
            }).ToArray();
        var entries = _includeCuratedSeed && libraryKeys is null
            ? restored.Concat(seeds.Where(seed => !restoredSuppressed.Contains(RepositoryKey(seed.App))
                && !restored.Any(entry => string.Equals(RepositoryKey(entry.App), RepositoryKey(seed.App), StringComparison.OrdinalIgnoreCase)))).ToArray()
            : restored;
        if (_includeCuratedSeed && libraryKeys is null)
            entries = entries.Select(entry => AttachCuration(entry, seeds, false)).ToArray();
        var manualKeys = state.ManualRepositoryKeys is not null
            ? ValidateMembershipKeys(state.ManualRepositoryKeys)
            : restored.Where(e => !seeds.Any(seed => RepositoryKey(seed.App) == RepositoryKey(e.App)))
                .Select(e => RepositoryKey(e.App)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (manualKeys.Any(key => !entries.Any(e => RepositoryKey(e.App) == key))
            || libraryKeys is not null && entries.Any(e => !libraryKeys.Contains(RepositoryKey(e.App)) && !manualKeys.Contains(RepositoryKey(e.App))))
            throw new JsonException("Invalid membership.");
        return (entries, restoredSuppressed, libraryKeys, manualKeys);
    }

    private void ArchiveLegacyCacheFile()
    {
        try
        {
            var backup = _cachePath + ".migrated-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss") + ".bak";
            File.Move(_cachePath, backup, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 迁移已入库，改名失败不影响数据 */ }
    }

    private void ArchiveLegacyApiCacheFile()
    {
        try
        {
            if (!File.Exists(_apiCachePath)) return;
            var backup = _apiCachePath + ".migrated-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss") + ".bak";
            File.Move(_apiCachePath, backup, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 迁移已入库，改名失败不影响数据 */ }
    }

    public async Task<AppDetail> PreviewAsync(string repository, CancellationToken ct = default)
    {
        var address = RepositoryAddress.Parse(repository);
        await InitializeAsync(ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await FetchAsync(address, new CategoryId("system"), ct, forceRefresh: true).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public async Task<AppDetail> AddAsync(string repository, CategoryId? category = null, CancellationToken ct = default)
    {
        var address = RepositoryAddress.Parse(repository);
        var selectedCategory = category ?? new CategoryId("system");
        if (!Categories.Any(c => c.Id == selectedCategory)) throw new RepositoryCatalogException("invalid_category");
        await InitializeAsync(ct).ConfigureAwait(false);
        AppDetail detail;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_entries.Any(e => RepositoryKey(e.App) == address.Key)) throw new RepositoryCatalogException("duplicate_repository");
            detail = await FetchAsync(address, selectedCategory, ct, forceRefresh: true).ConfigureAwait(false);
            if (_entries.Any(e => RepositoryKey(e.App) == RepositoryKey(detail.App))) throw new RepositoryCatalogException("duplicate_repository");
            var next = _entries.Append(detail).ToArray();
            var suppressed = new HashSet<string>(_suppressedRepositoryKeys, StringComparer.OrdinalIgnoreCase);
            suppressed.Remove(address.Key);
            suppressed.Remove(RepositoryKey(detail.App));
            var manualKeys = new HashSet<string>(_manualRepositoryKeys, StringComparer.OrdinalIgnoreCase);
            manualKeys.Add(RepositoryKey(detail.App));
            await PersistAsync(next, suppressed, ct, manualKeys: manualKeys).ConfigureAwait(false);
            _manualRepositoryKeys = manualKeys;
            _suppressedRepositoryKeys = suppressed;
            Volatile.Write(ref _entries, next);
        }
        finally { _gate.Release(); }
        NotifyUpdated();
        return detail;
    }

    public async Task RemoveAsync(AppId id, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removed = _entries.FirstOrDefault(e => e.App.Id == id)
                ?? throw new RepositoryCatalogException("repository_not_found");
            var next = _entries.Where(e => e.App.Id != id).ToArray();
            var suppressed = new HashSet<string>(_suppressedRepositoryKeys, StringComparer.OrdinalIgnoreCase);
            suppressed.Add(RepositoryKey(removed.App));
            var manualKeys = new HashSet<string>(_manualRepositoryKeys, StringComparer.OrdinalIgnoreCase);
            manualKeys.Remove(RepositoryKey(removed.App));
            await PersistAsync(next, suppressed, ct, manualKeys: manualKeys).ConfigureAwait(false);
            _manualRepositoryKeys = manualKeys;
            _suppressedRepositoryKeys = suppressed;
            Volatile.Write(ref _entries, next);
        }
        finally { _gate.Release(); }
        NotifyUpdated();
    }

    public async Task<IReadOnlyList<Category>> ListCategoriesAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        return Categories;
    }

    public async Task<CatalogPage> BrowseAsync(CatalogQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(query.Offset);
        ArgumentOutOfRangeException.ThrowIfNegative(query.Limit);
        await InitializeAsync(ct).ConfigureAwait(false);
        var matches = Sort(SnapshotApps().Where(a => (query.IncludeArchived || !a.Archived)
            && (query.Category is null || a.Categories.Contains(query.Category.Value))), query.Sort, query.SortAscending).ToArray();
        ct.ThrowIfCancellationRequested();
        var items = matches.Skip(query.Offset).Take(query.Limit).ToArray();
        return new CatalogPage { Items = Array.AsReadOnly(items), Total = matches.Length, HasMore = (long)query.Offset + items.Length < matches.Length };
    }

    public async Task<IReadOnlyList<App>> RankAsync(BoardKind board, int limit, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        if (!Enum.IsDefined(board)) throw new ArgumentOutOfRangeException(nameof(board));
        await InitializeAsync(ct).ConfigureAwait(false);
        var apps = SnapshotApps().Where(a => !a.Archived);
        // No measured star history exists. Trending/New return empty rather than invent growth statistics.
        if (board != BoardKind.Stars) return Array.Empty<App>();
        return Array.AsReadOnly(Sort(apps, SortKey.Stars).Take(limit).ToArray());
    }

    public async Task<AppDetail> GetAppAsync(AppId id, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return Volatile.Read(ref _entries).FirstOrDefault(e => e.App.Id == id)
            ?? throw new RepositoryCatalogException("repository_not_found");
    }

    public async Task<SearchResult> SearchAsync(string query, SearchOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(options.Limit);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MinStars);
        await InitializeAsync(ct).ConfigureAwait(false);
        var timer = Stopwatch.StartNew();
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = Sort(SnapshotApps().Where(app => !app.Archived && app.Stars >= options.MinStars
            && (options.Category is null || app.Categories.Contains(options.Category.Value))
            && (string.IsNullOrWhiteSpace(options.Language) || string.Equals(app.Language, options.Language, StringComparison.OrdinalIgnoreCase))
            && terms.All(term => app.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || RepositoryKey(app).Contains(term, StringComparison.OrdinalIgnoreCase)
                || (app.Description?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || app.Topics.Any(topic => topic.Contains(term, StringComparison.OrdinalIgnoreCase)))), SortKey.Stars).ToArray();
        ct.ThrowIfCancellationRequested();
        return new SearchResult
        {
            Items = Array.AsReadOnly(matches.Take(options.Limit).ToArray()), Total = matches.Length,
            Source = "local", Took = timer.Elapsed,
            RemoteError = options.IncludeRemote ? "remote_search_unavailable" : null,
        };
    }

    public async Task RefreshAsync(RefreshScope scope, IProgress<RefreshProgress>? progress = null, CancellationToken ct = default)
    {
        if (scope != RefreshScope.All) throw new ArgumentOutOfRangeException(nameof(scope));
        await InitializeAsync(ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var previous = _entries;
            var next = new List<AppDetail>();
            progress?.Report(new RefreshProgress { Done = 0, Total = previous.Length, Message = "refreshing" });
            for (var index = 0; index < previous.Length; index++)
            {
                var entry = previous[index];
                // 串行 + 限速：除首个外，每个仓库前等待固定间隔，避免连续请求触发次级限流。
                if (index > 0) await DelayAsync(_refreshThrottle, ct).ConfigureAwait(false);
                var refreshed = await FetchWithBackoffAsync(entry, ct).ConfigureAwait(false);
                next.Add(ApplyDescriptionOverride(refreshed with { Curation = refreshed.Curation ?? entry.Curation, PackagePolicy = entry.PackagePolicy }, entry.DescriptionOverride));
                progress?.Report(new RefreshProgress { Done = next.Count, Total = previous.Length, Message = "refreshing" });
            }
            var updated = next.ToArray();
            ValidateEntries(updated);
            await PersistAsync(updated, _suppressedRepositoryKeys, ct).ConfigureAwait(false);
            Volatile.Write(ref _entries, updated);
        }
        finally { _gate.Release(); }
        NotifyUpdated();
    }

    public async Task<AppDetail?> RefreshAppAsync(AppId id, bool forceRefresh = false, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        AppDetail merged;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var index = Array.FindIndex(_entries, entry => entry.App.Id == id);
            if (index < 0) return null;
            var entry = _entries[index];
            var refreshed = await FetchWithBackoffAsync(entry, ct, forceRefresh).ConfigureAwait(false);
            merged = ApplyDescriptionOverride(
                refreshed with { Curation = refreshed.Curation ?? entry.Curation, PackagePolicy = entry.PackagePolicy },
                entry.DescriptionOverride);
            var updated = _entries.ToArray();
            updated[index] = merged;
            ValidateEntries(updated);
            await PersistAsync(updated, _suppressedRepositoryKeys, ct).ConfigureAwait(false);
            Volatile.Write(ref _entries, updated);
        }
        finally { _gate.Release(); }
        NotifyUpdated();
        return merged;
    }

    /// <summary>
    /// 批量刷新单个仓库：遇到次级限流（Retry-After）时按建议秒数退避重试，最多 3 次；
    /// 主额度耗尽（rate_limited）不重试，直接把 reset 时间交给界面提示。
    /// </summary>
    private async Task<AppDetail> FetchWithBackoffAsync(AppDetail entry, CancellationToken ct, bool forceRefresh = false)
    {
        var address = RepositoryAddress.Parse($"{entry.App.Owner}/{entry.App.Repo}");
        var attempts = 0;
        while (true)
        {
            try
            {
                return await FetchAsync(address, entry.App.PrimaryCategory, ct, entry.PackagePolicy, false, forceRefresh).ConfigureAwait(false);
            }
            catch (RepositoryCatalogException ex) when (ex.Code == "rate_limited_retry" && attempts < 3)
            {
                var waitSeconds = ex.RetryAfterSeconds is { } seconds
                    ? Math.Clamp(seconds, 1, 60)
                    : Math.Min(60, 1 << attempts);
                attempts++;
                await DelayAsync(TimeSpan.FromSeconds(waitSeconds), ct).ConfigureAwait(false);
            }
        }
    }

    private static Task DelayAsync(TimeSpan delay, CancellationToken ct) =>
        delay > TimeSpan.Zero ? Task.Delay(delay, ct) : Task.CompletedTask;

    private async Task<AppDetail> FetchAsync(RepositoryAddress address, CategoryId category, CancellationToken ct, PackagePolicy? policy = null, bool useSeedPolicy = true, bool forceRefresh = false)
    {
        if (useSeedPolicy) policy ??= _seedEntries.FirstOrDefault(e => RepositoryKey(e.App) == address.Key)?.PackagePolicy;
        PackagePolicyValidator.Validate(policy);
        var path = $"repos/{Uri.EscapeDataString(address.Owner)}/{Uri.EscapeDataString(address.Repo)}";
        var repository = await RequestAsync(path, false, ct).ConfigureAwait(false);
        string? release;
        if (policy?.ReleaseChannel == PackageReleaseChannel.LatestPrerelease)
        {
            // GitHub lists releases by creation time, so compare published times over a bounded window.
            var candidates = new List<(JsonElement Release, DateTimeOffset PublishedAt)>();
            for (var page = 1; page <= 3; page++)
            {
                var json = await RequestAsync($"{path}/releases?per_page=100&page={page}", false, ct, forceRefresh).ConfigureAwait(false);
                try
                {
                    using var document = JsonDocument.Parse(json!);
                    if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException();
                    foreach (var item in document.RootElement.EnumerateArray())
                        if (item.GetProperty("prerelease").GetBoolean() && !item.GetProperty("draft").GetBoolean())
                            candidates.Add((item.Clone(), item.GetProperty("published_at").GetDateTimeOffset()));
                    if (document.RootElement.GetArrayLength() < 100) break;
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
                { throw new RepositoryCatalogException("invalid_response", ex); }
            }
            release = candidates.OrderByDescending(e => e.PublishedAt).Select(e => e.Release.GetRawText()).FirstOrDefault();
        }
        else
        {
            var suffix = policy?.ReleaseChannel == PackageReleaseChannel.Pinned
                ? "tags/" + Uri.EscapeDataString(policy.PinnedTag!) : "latest";
            release = await RequestAsync($"{path}/releases/{suffix}", true, ct, forceRefresh).ConfigureAwait(false);
        }
        var detail = AttachCuration(GitHubResponseParser.Parse(repository!, release, DateTimeOffset.UtcNow, category), _seedEntries)
            with { PackagePolicy = policy };
        if (detail.Releases.Any(r => r.Draft || policy?.ReleaseChannel == PackageReleaseChannel.Pinned && r.TagName != policy.PinnedTag
            || policy?.ReleaseChannel == PackageReleaseChannel.LatestPrerelease && !r.Prerelease
            || (policy is null || policy.ReleaseChannel == PackageReleaseChannel.Stable) && r.Prerelease))
            throw new RepositoryCatalogException("invalid_response");
        return detail;
    }

    private async Task<string?> RequestAsync(string path, bool allowNotFound, CancellationToken ct, bool forceRefresh = false)
    {
        var cacheable = IsCacheablePath(path);
        ApiCacheEntry? cached = null;
        if (cacheable && !forceRefresh && _apiCache.TryGetValue(path, out cached))
        {
            // 缓存仍新鲜：直接命中本地，不消耗任何 API 额度。
            if (DateTimeOffset.UtcNow - cached.FetchedAt < MetadataCacheTtl) return cached.Body;
        }
        else if (forceRefresh) cached = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/{path}");
            request.Headers.UserAgent.ParseAdd("GitHubStore/0.1");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            // 有 Token 时以认证身份请求（5000 次/小时），否则匿名（60 次/小时）。
            var token = _tokenProvider?.Invoke();
            if (!string.IsNullOrWhiteSpace(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
            // 缓存过期但保留 ETag 时走条件请求；304 不消耗额度。
            if (cacheable && !string.IsNullOrEmpty(cached?.ETag))
                request.Headers.TryAddWithoutValidation("If-None-Match", cached!.ETag);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri is { } finalUri && (finalUri.Scheme != Uri.UriSchemeHttps
                || !string.Equals(finalUri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase)))
                throw new RepositoryCatalogException("invalid_response");
            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                var refreshed = cached with { FetchedAt = DateTimeOffset.UtcNow };
                _apiCache[path] = refreshed;
                await SaveApiCacheAsync(ct).ConfigureAwait(false);
                return refreshed.Body;
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
                return allowNotFound ? null : throw new RepositoryCatalogException("repository_not_found");
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
                or HttpStatusCode.TooManyRequests)
                ThrowRateLimitOrAccessDenied(response);
            if (!response.IsSuccessStatusCode) throw new RepositoryCatalogException("network_error");
            if (response.Content.Headers.ContentLength > MaximumJsonBytes) throw new RepositoryCatalogException("invalid_response");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) != 0)
            {
                if (buffer.Length + count > MaximumJsonBytes) throw new RepositoryCatalogException("invalid_response");
                buffer.Write(chunk, 0, count);
            }
            var body = Encoding.UTF8.GetString(buffer.ToArray());
            if (cacheable)
            {
                var etag = response.Headers.TryGetValues("ETag", out var tags) ? tags.FirstOrDefault() : null;
                StoreApiCacheEntry(path, etag, body);
                await SaveApiCacheAsync(ct).ConfigureAwait(false);
            }
            return body;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new RepositoryCatalogException("request_timeout"); }
        catch (HttpRequestException ex) { throw new RepositoryCatalogException("network_error", ex); }
        catch (IOException ex) { throw new RepositoryCatalogException("network_error", ex); }
    }

    /// <summary>
    /// 统一解析 403/429：优先识别次级限流（Retry-After），其次主额度耗尽（X-RateLimit-Remaining=0），
    /// 其余 401/403 视为权限问题。这样界面可以区分“额度剩余 0，HH:mm 重置”和“请求过快，请 N 秒后重试”。
    /// </summary>
    private static void ThrowRateLimitOrAccessDenied(HttpResponseMessage response)
    {
        var retryAfter = ParseRetryAfterSeconds(response.Headers);
        if (retryAfter is { } retrySeconds)
            throw new RepositoryCatalogException("rate_limited_retry", null, null, retrySeconds);
        var remainingZero = response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
            && remaining.Any(value => string.Equals(value?.Trim(), "0", StringComparison.Ordinal));
        if (remainingZero || response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new RepositoryCatalogException("rate_limited", null, ParseRateLimitReset(response.Headers));
        throw new RepositoryCatalogException("access_denied");
    }

    private static DateTimeOffset? ParseRateLimitReset(System.Net.Http.Headers.HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("X-RateLimit-Reset", out var values)) return null;
        foreach (var value in values)
            if (long.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
                try { return DateTimeOffset.FromUnixTimeSeconds(seconds); }
                catch (ArgumentOutOfRangeException) { return null; }
        return null;
    }

    private static int? ParseRetryAfterSeconds(System.Net.Http.Headers.HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("Retry-After", out var values)) return null;
        foreach (var raw in values)
        {
            var value = raw?.Trim();
            if (string.IsNullOrEmpty(value)) continue;
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
                return Math.Min(seconds, 3600);
            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
                return Math.Clamp((int)Math.Ceiling((when - DateTimeOffset.UtcNow).TotalSeconds), 0, 3600);
        }
        return null;
    }

    /// <summary>只有 repos/{owner}/{repo}/releases… 与 …/tags… 这类变更不频繁的元数据进入条件缓存。</summary>
    private static bool IsCacheablePath(string path)
    {
        var queryIndex = path.IndexOf('?');
        var pathPart = queryIndex >= 0 ? path[..queryIndex] : path;
        var segments = pathPart.Split('/');
        return segments.Length >= 4 && segments[3] is "releases" or "tags";
    }

    private void StoreApiCacheEntry(string path, string? etag, string body)
    {
        if (Encoding.UTF8.GetByteCount(body) > MaximumJsonBytes / 2) return;
        if (_apiCache.Count >= 200 && !_apiCache.ContainsKey(path))
        {
            var oldest = _apiCache.OrderBy(pair => pair.Value.FetchedAt).FirstOrDefault();
            if (!string.IsNullOrEmpty(oldest.Key)) _apiCache.Remove(oldest.Key);
        }
        _apiCache[path] = new ApiCacheEntry(etag, body, DateTimeOffset.UtcNow);
    }

    private async Task LoadApiCacheAsync(CancellationToken ct)
    {
        if (_database is not null)
        {
            try
            {
                foreach (var entry in await _database.LoadApiCacheAsync(ct).ConfigureAwait(false))
                    if (entry.Body.Length > 0) _apiCache[entry.Path] = new ApiCacheEntry(entry.ETag, entry.Body, entry.FetchedAt);
            }
            catch (Exception ex) when (ex is AppStoreException or IOException or InvalidOperationException)
            { /* 缓存是可选优化，损坏时忽略并从网络重新获取。 */ }

            // 数据库为空但存在旧 github-api-cache.json：一次性迁移进库并备份，避免重复请求。
            if (_apiCache.Count == 0)
            {
                try
                {
                    if (File.Exists(_apiCachePath) && new FileInfo(_apiCachePath).Length <= MaximumJsonBytes)
                    {
                        var envelope = JsonSerializer.Deserialize<ApiCacheEnvelope>(File.ReadAllText(_apiCachePath), CacheJson);
                        if (envelope is { SchemaVersion: 1, Entries: not null })
                        {
                            foreach (var pair in envelope.Entries)
                                if (pair.Value is { Body.Length: > 0 }) _apiCache[pair.Key] = pair.Value;
                            if (_apiCache.Count > 0) await SaveApiCacheAsync(ct).ConfigureAwait(false);
                        }
                        ArchiveLegacyApiCacheFile();
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException or ArgumentException)
                { /* 旧缓存损坏：保留原文件，忽略即可。 */ }
            }
            return;
        }
        try
        {
            if (!File.Exists(_apiCachePath) || new FileInfo(_apiCachePath).Length > MaximumJsonBytes) return;
            var envelope = JsonSerializer.Deserialize<ApiCacheEnvelope>(File.ReadAllText(_apiCachePath), CacheJson);
            if (envelope is null || envelope.SchemaVersion != 1 || envelope.Entries is null) return;
            foreach (var pair in envelope.Entries)
                if (pair.Value is { Body.Length: > 0 }) _apiCache[pair.Key] = pair.Value;
        }
        catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException or ArgumentException)
        { /* 缓存是可选优化，损坏时忽略并从网络重新获取。 */ }
    }

    private async Task SaveApiCacheAsync(CancellationToken ct)
    {        if (_database is not null)
        {
            try
            {
                await _database.ReplaceApiCacheAsync(_apiCache
                    .Select(pair => new CatalogApiCacheEntry(pair.Key, pair.Value.ETag, pair.Value.Body, pair.Value.FetchedAt))
                    .ToArray(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is AppStoreException or IOException or InvalidOperationException)
            { /* 缓存写入失败不影响本次请求结果。 */ }
            return;
        }
        var temporary = _apiCachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_apiCachePath)!);
            var json = JsonSerializer.Serialize(new ApiCacheEnvelope(1, _apiCache), CacheJson);
            if (Encoding.UTF8.GetByteCount(json) > MaximumJsonBytes) return;
            File.WriteAllText(temporary, json, Encoding.UTF8);
            File.Move(temporary, _apiCachePath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { /* 缓存写入失败不影响本次请求结果。 */ }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task PersistAsync(AppDetail[] entries, HashSet<string> suppressedRepositoryKeys, CancellationToken ct,
        HashSet<string>? libraryKeys = null, HashSet<string>? manualKeys = null)
    {
        var librarySnapshot = (libraryKeys ?? _libraryRepositoryKeys)
            ?.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToArray();
        var manualSnapshot = (manualKeys ?? _manualRepositoryKeys)
            .OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToArray();
        if (_database is not null)
        {
            try
            {
                await _database.SaveSnapshotAsync(new CatalogCacheSnapshot
                {
                    Entries = entries,
                    SuppressedRepositoryKeys = suppressedRepositoryKeys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToArray(),
                    LibraryRepositoryKeys = librarySnapshot,
                    ManualRepositoryKeys = manualSnapshot,
                }, ct).ConfigureAwait(false);
                LastCacheError = null;
            }
            catch (Exception ex) when (ex is AppStoreException or IOException or InvalidOperationException)
            {
                throw new RepositoryCatalogException("cache_write_failed", ex);
            }
            return;
        }

        var temporary = _cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            var json = JsonSerializer.Serialize(new CacheEnvelope(2, entries,
                suppressedRepositoryKeys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToArray(),
                librarySnapshot, manualSnapshot), CacheJson);
            if (Encoding.UTF8.GetByteCount(json) + Encoding.UTF8.GetPreamble().Length > MaximumJsonBytes)
                throw new RepositoryCatalogException("cache_write_failed");
            await File.WriteAllTextAsync(temporary, json, Encoding.UTF8, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, _cachePath, true);
            LastCacheError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RepositoryCatalogException("cache_write_failed", ex);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Leave recoverable orphan temp. */ }
        }
    }

    private async Task<AppDetail[]> ReadSeedAsync(CancellationToken ct)
    {
        await using var stream = typeof(GitHubCatalogService).Assembly.GetManifestResourceStream("GitHubStore.Core.PowerToys.seed.json");
        if (stream is null) throw new RepositoryCatalogException("seed_unavailable");
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        var root = document.RootElement;
        var release = root.GetProperty("release");
        var original = GitHubResponseParser.Parse(root.GetProperty("repository").GetRawText(),
            release.ValueKind == JsonValueKind.Null ? null : release.GetRawText(),
            root.GetProperty("fetchedAt").GetDateTimeOffset(), new CategoryId("system"), stale: true);
        if (!_includeCuratedSeed) return [original];
        await using var curatedStream = typeof(GitHubCatalogService).Assembly.GetManifestResourceStream(CuratedCatalogLoader.ResourceName);
        if (curatedStream is null) throw new RepositoryCatalogException("seed_unavailable");
        var curated = await CuratedCatalogLoader.LoadAsync(curatedStream, ct).ConfigureAwait(false);
        var merged = new Dictionary<string, AppDetail>(StringComparer.OrdinalIgnoreCase) { [RepositoryKey(original.App)] = original };
        foreach (var entry in curated)
        {
            var key = RepositoryKey(entry.App);
            if (!merged.TryGetValue(key, out var previous) || entry.App.FetchedAt >= previous.App.FetchedAt)
                merged[key] = entry;
            else
                merged[key] = previous with { Curation = entry.Curation, PackagePolicy = entry.PackagePolicy };
        }
        return merged.Values.ToArray();
    }

    private static AppDetail AttachCuration(AppDetail entry, AppDetail[] seeds, bool attachPolicy = true)
    {
        var current = seeds.FirstOrDefault(seed => string.Equals(RepositoryKey(seed.App), RepositoryKey(entry.App), StringComparison.OrdinalIgnoreCase));
        return current is null ? entry : entry with { Curation = current.Curation, PackagePolicy = attachPolicy ? entry.PackagePolicy ?? current.PackagePolicy : entry.PackagePolicy };
    }

    internal static bool IsKnownCategory(CategoryId category) => Categories.Any(c => c.Id == category);

    private static void ValidateEntries(AppDetail[] entries)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (entry?.App is null) throw new RepositoryCatalogException("invalid_response");
            var address = RepositoryAddress.Parse($"{entry.App.Owner}/{entry.App.Repo}");
            if (entry.App.Id.SourceId != ManualSourceId || entry.App.Id.PackageId.Value != address.Key
                || !keys.Add(address.Key) || !IsKnownCategory(entry.App.PrimaryCategory))
                throw new RepositoryCatalogException("invalid_response");
            PackagePolicyValidator.Validate(entry.PackagePolicy);
            ValidateDescriptionOverride(entry.DescriptionOverride);
            if (entry.Curation is { } curation) CuratedCatalogLoader.ValidateCuration(curation, entry.App);
        }
    }

    private void NotifyUpdated() => CatalogUpdated?.Invoke(this, new CatalogUpdatedEventArgs { Count = Volatile.Read(ref _entries).Length, At = DateTimeOffset.UtcNow });
    private IEnumerable<App> SnapshotApps() => Volatile.Read(ref _entries).Select(e => e.App);
    private static string RepositoryKey(App app) => $"{app.Owner}/{app.Repo}".ToLowerInvariant();
    private static IOrderedEnumerable<App> Sort(IEnumerable<App> apps, SortKey sort, bool ascending = false)
        => (sort switch
        {
            SortKey.Stars => ascending ? apps.OrderBy(a => a.Stars) : apps.OrderByDescending(a => a.Stars),
            SortKey.Updated => ascending ? apps.OrderBy(a => a.PushedAt) : apps.OrderByDescending(a => a.PushedAt),
            SortKey.Name => ascending
                ? apps.OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                : apps.OrderByDescending(a => a.DisplayName, StringComparer.OrdinalIgnoreCase),
            SortKey.Trending => ascending ? apps.OrderBy(a => a.Stars) : apps.OrderByDescending(a => a.Stars),
            _ => throw new ArgumentOutOfRangeException(nameof(sort)),
        }).ThenBy(a => a.Id.ToString(), StringComparer.Ordinal);

    private static HashSet<string> ValidateMembershipKeys(string[] keys)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in keys)
            if (key is null || RepositoryAddress.Parse(key).Key != key.ToLowerInvariant() || !result.Add(key))
                throw new JsonException("Invalid repository membership key.");
        return result;
    }

    private sealed record CacheEnvelope(int SchemaVersion, AppDetail[] Entries, string[]? SuppressedRepositoryKeys = null,
        string[]? LibraryRepositoryKeys = null, string[]? ManualRepositoryKeys = null);
    /// <summary>统一的加载结果，来自 SQLite 快照或旧 JSON 文件；由 <c>ApplyLoadedState</c> 复用同一套校验。</summary>
    private sealed record LoadedState(int SchemaVersion, AppDetail[] Entries, string[]? SuppressedRepositoryKeys,
        string[]? LibraryRepositoryKeys, string[]? ManualRepositoryKeys);
    /// <summary>为某个 API path 保留的 ETag 与响应正文，用于条件请求和本地缓存。</summary>
    private sealed record ApiCacheEntry(string? ETag, string Body, DateTimeOffset FetchedAt);
    private sealed record ApiCacheEnvelope(int SchemaVersion, Dictionary<string, ApiCacheEntry>? Entries);
    private static readonly IReadOnlyList<Category> Categories = CreateCategories();
    private static IReadOnlyList<Category> CreateCategories()
    {
        (string Id, string Name, string English)[] definitions =
        [
            ("dev-tools", "开发工具", "Developer Tools"), ("system", "系统工具", "System"),
            ("network", "网络", "Network"), ("media", "媒体影音", "Media"),
            ("graphics", "图形设计", "Graphics"), ("office", "办公效率", "Office"),
            ("security", "安全隐私", "Security"), ("games", "游戏", "Games"),
            ("ai", "AI / LLM 工具", "AI / LLM"), ("terminal", "终端与 Shell", "Terminal & Shell"),
            ("files", "文件管理", "Files"), ("science", "教育与科学", "Education & Science"),
        ];
        return Array.AsReadOnly(definitions.Select((d, index) => new Category
        { Id = new CategoryId(d.Id), Name = d.Name, NameEn = d.English, Order = index }).ToArray());
    }
}
