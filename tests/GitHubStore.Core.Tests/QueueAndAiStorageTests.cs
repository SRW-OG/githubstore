using System.Text.Json;
using GitHubStore.App.Services.Download;
using GitHubStore.Core.Abstractions;
using GitHubStore.Persistence;
using Xunit;

namespace GitHubStore.Core.Tests;

/// <summary>下载队列与 AI 缓存迁入 SQLite：键值往返、旧文件一次性迁移。</summary>
[Trait("Category", "Integration")]
public sealed class QueueAndAiStorageTests
{
    [Fact]
    public async Task DownloadQueueStoreRoundTrips()
    {
        using var directory = new TempDirectory();
        var store = new SqliteDownloadQueueStore(directory.DirectoryPath);
        Assert.Null(await store.ReadAsync());
        await store.WriteAsync("{\"version\":1,\"jobs\":[]}");
        Assert.Equal("{\"version\":1,\"jobs\":[]}", await store.ReadAsync());
    }

    [Fact]
    public async Task DownloadQueueServiceMigratesLegacyFileIntoStore()
    {
        using var directory = new TempDirectory();
        var queueFile = Path.Combine(directory.DirectoryPath, "download-queue.json");
        var document = JsonSerializer.Serialize(new
        {
            version = 1,
            jobs = new[]
            {
                new
                {
                    id = Guid.NewGuid(), source = "https://example.com/app.zip", fileName = "app.zip",
                    targetPath = Path.Combine(directory.DirectoryPath, "app.zip"), engine = "Http",
                    useAccelerator = false, expectedSize = (long?)100, expectedSha256 = (string?)null,
                    state = "Completed", attempts = 0, doneBytes = 100, totalBytes = 100,
                    errorCode = (string?)null, message = (string?)null,
                    createdAt = DateTimeOffset.UtcNow, updatedAt = DateTimeOffset.UtcNow,
                },
            },
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        await File.WriteAllTextAsync(queueFile, document);

        var store = new SqliteDownloadQueueStore(directory.DirectoryPath);
        var service = new DownloadQueueService(new NoopDownload(),
            new DownloadQueueOptions { QueueFilePath = queueFile }, packageCache: null, store: store);
        try
        {
            await service.InitializeAsync();
            Assert.Single(service.Jobs);
            Assert.False(File.Exists(queueFile));
            Assert.Single(Directory.GetFiles(directory.DirectoryPath, "download-queue.json.migrated-*.bak"));
            Assert.NotNull(await store.ReadAsync());
        }
        finally { await service.DisposeAsync(); }
    }

    [Fact]
    public async Task AiCacheStoreRoundTripsAndImportsLegacyDirectory()
    {
        using var directory = new TempDirectory();
        var legacy = Path.Combine(directory.DirectoryPath, "ai-cache");
        Directory.CreateDirectory(Path.Combine(legacy, "chinese-readme"));
        await File.WriteAllTextAsync(Path.Combine(legacy, "readme-abc.json"), "{\"v\":\"readme\"}");
        await File.WriteAllTextAsync(Path.Combine(legacy, "chinese-readme", "source-def.json"), "{\"v\":\"source\"}");

        var store = new SqliteAiCacheStore(directory.DirectoryPath);
        Assert.Equal("{\"v\":\"readme\"}", await store.ReadAsync("ai-cache/readme-abc"));
        Assert.Equal("{\"v\":\"source\"}", await store.ReadAsync("ai-cache/chinese-readme/source-def"));
        Assert.False(Directory.Exists(legacy));
        Assert.Single(Directory.GetDirectories(directory.DirectoryPath, "ai-cache.migrated-*.bak"));

        await store.WriteAsync("ai-cache/summary-new", "{\"v\":\"summary\"}");
        Assert.Equal("{\"v\":\"summary\"}", await store.ReadAsync("ai-cache/summary-new"));

        // 再次构造：表已有数据，不重复导入，也不影响新键。
        var reopened = new SqliteAiCacheStore(directory.DirectoryPath);
        Assert.Equal("{\"v\":\"readme\"}", await reopened.ReadAsync("ai-cache/readme-abc"));
        Assert.Equal("{\"v\":\"summary\"}", await reopened.ReadAsync("ai-cache/summary-new"));
    }

    private sealed class NoopDownload : IDownloadService
    {
        public IReadOnlyList<DownloadEngine> AvailableEngines => [DownloadEngine.Http];
        public Task<bool> ProbeAria2Async(CancellationToken ct = default) => Task.FromResult(false);
        public Task<DownloadResult> DownloadAsync(DownloadRequest request,
            IProgress<DownloadProgress>? progress = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("No downloads expected in this test.");
    }
}
