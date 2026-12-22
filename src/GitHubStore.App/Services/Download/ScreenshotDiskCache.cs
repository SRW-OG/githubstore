using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace GitHubStore.App.Services.Download;

/// <summary>
/// 卡片预览图本地磁盘缓存（按 URL SHA-256 键控，单张上限 15 MiB，总容量上限 200 MiB LRU 淘汰）。
/// 缓存命中后返回本地 file:// URI，避免重复拉取远程大图，加快翻页与切换分类时的出图速度。
/// </summary>
public sealed class ScreenshotDiskCache
{
    private const long MaxSingleImageBytes = 15L * 1024 * 1024;
    private const long MaxTotalCacheBytes = 200L * 1024 * 1024;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _http;
    private readonly string _cacheDirectory;
    private readonly ConcurrentDictionary<string, Task<Uri?>> _inflight = new(StringComparer.Ordinal);
    private int _writesSincePrune;

    public ScreenshotDiskCache(HttpClient http, string dataDirectory)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        if (string.IsNullOrWhiteSpace(dataDirectory)) throw new ArgumentException("Data directory is required.", nameof(dataDirectory));
        _cacheDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "cache", "screenshots-v1");
    }

    public string CacheDirectory => _cacheDirectory;

    /// <summary>校验本地 URI 是否严格位于本缓存目录内。</summary>
    public bool IsCachedFileUri(Uri? uri)
    {
        if (uri is null || !uri.IsFile) return false;
        try
        {
            var full = Path.GetFullPath(uri.LocalPath);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_cacheDirectory)) + Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full);
        }
        catch (Exception) { return false; }
    }

    /// <summary>优先返回本地缓存文件 URI；未命中时下载落盘后返回本地 URI，失败则回退到原远程 URI。</summary>
    public async Task<Uri?> GetOrDownloadAsync(Uri remoteUri, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(remoteUri);
        if (remoteUri.Scheme != Uri.UriSchemeHttps) return null;

        var key = ComputeKey(remoteUri.AbsoluteUri);
        var existing = TryFindExisting(key);
        if (existing is not null)
        {
            TouchSafely(existing);
            return new Uri(existing);
        }

        var task = _inflight.GetOrAdd(key, _ => DownloadCoreAsync(remoteUri, key));
        try
        {
            var cached = await task.WaitAsync(ct).ConfigureAwait(false);
            return cached ?? remoteUri;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return remoteUri; }
        finally { _inflight.TryRemove(new KeyValuePair<string, Task<Uri?>>(key, task)); }
    }

    private async Task<Uri?> DownloadCoreAsync(Uri remoteUri, string key)
    {
        using var cts = new CancellationTokenSource(DownloadTimeout);
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            using var request = new HttpRequestMessage(HttpMethod.Get, remoteUri);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength is > MaxSingleImageBytes) return null;

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            var extension = ResolveExtension(mediaType, remoteUri.AbsolutePath);
            if (extension is null) return null;

            var finalPath = Path.Combine(_cacheDirectory, key + extension);
            var tempPath = Path.Combine(_cacheDirectory, key + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await using (var source = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
                await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    var buffer = new byte[65536];
                    long total = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > MaxSingleImageBytes) return null;
                        await output.WriteAsync(buffer.AsMemory(0, read), cts.Token).ConfigureAwait(false);
                    }
                    if (total == 0) return null;
                }

                File.Move(tempPath, finalPath, overwrite: true);
                if (Interlocked.Increment(ref _writesSincePrune) % 16 == 0)
                    _ = Task.Run(PruneExcessCache);
                return new Uri(finalPath);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (Exception) { }
            }
        }
        catch (Exception) { return null; }
    }

    private string? TryFindExisting(string key)
    {
        try
        {
            if (!Directory.Exists(_cacheDirectory)) return null;
            foreach (var ext in AllowedExtensions)
            {
                var candidate = Path.Combine(_cacheDirectory, key + ext);
                if (File.Exists(candidate) && new FileInfo(candidate).Length > 0)
                    return candidate;
            }
        }
        catch (Exception) { }
        return null;
    }

    private void PruneExcessCache()
    {
        try
        {
            if (!Directory.Exists(_cacheDirectory)) return;
            var files = new DirectoryInfo(_cacheDirectory)
                .EnumerateFiles()
                .Where(f => !f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .Select(f => new { File = f, f.Length, LastTouch = f.LastWriteTimeUtc })
                .ToList();
            long total = files.Sum(x => x.Length);
            if (total <= MaxTotalCacheBytes) return;

            foreach (var entry in files.OrderBy(x => x.LastTouch))
            {
                if (total <= MaxTotalCacheBytes * 8 / 10) break;
                try
                {
                    entry.File.Delete();
                    total -= entry.Length;
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
    }

    private static readonly string[] AllowedExtensions = [".png", ".jpg", ".webp", ".gif", ".bmp", ".ico"];

    private static string? ResolveExtension(string? mediaType, string path)
    {
        if (!string.IsNullOrWhiteSpace(mediaType))
        {
            var lower = mediaType.Trim().ToLowerInvariant();
            if (lower == "image/png") return ".png";
            if (lower is "image/jpeg" or "image/jpg") return ".jpg";
            if (lower == "image/webp") return ".webp";
            if (lower == "image/gif") return ".gif";
            if (lower == "image/bmp") return ".bmp";
            if (lower is "image/x-icon" or "image/vnd.microsoft.icon") return ".ico";
            if (!lower.StartsWith("image/", StringComparison.Ordinal) && lower != "application/octet-stream")
                return null;
        }
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".png" => ".png",
            ".jpg" or ".jpeg" => ".jpg",
            ".webp" => ".webp",
            ".gif" => ".gif",
            ".bmp" => ".bmp",
            ".ico" => ".ico",
            _ => ".png",
        };
    }

    private static string ComputeKey(string url)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();

    private static void TouchSafely(string path)
    {
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception) { }
    }
}
