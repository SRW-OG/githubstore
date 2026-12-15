using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using GitHubStore.Core.Abstractions;
using GitHubStore.Core.Catalog;
using GitHubStore.Persistence;
using Xunit;

namespace GitHubStore.Core.Tests;

/// <summary>软件目录与 API 缓存迁移到 SQLite 的存储行为，以及旧 github-catalog.json 的一次性迁移。</summary>
[Trait("Category", "Integration")]
public sealed class CatalogDatabaseTests
{
    private static AppDetail Detail(string repository = "ToolBox", string tag = "v2.0.0")
    {
        var url = "https://github.com/fixture/" + repository;
        return GitHubResponseParser.Parse(
            ApiFixture.RepositoryJson("fixture", repository),
            ApiFixture.ReleaseJson(url, tag, (repository + "-win-x64.exe", 1048576)),
            DateTimeOffset.UtcNow, new CategoryId("dev-tools"));
    }

    [Fact]
    public async Task SnapshotAndApiCacheRoundTripThroughSqlite()
    {
        using var directory = new TempDirectory();
        var database = new SqliteCatalogDatabase(directory.DirectoryPath);
        var detail = Detail();
        var key = "fixture/toolbox";
        await database.SaveSnapshotAsync(new CatalogCacheSnapshot
        {
            Entries = [detail],
            SuppressedRepositoryKeys = ["old/repo"],
            LibraryRepositoryKeys = [key],
            ManualRepositoryKeys = [],
            LibraryETag = "\"abc\"",
            LibraryLastModified = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
        });

        var loaded = await database.LoadSnapshotAsync();
        Assert.NotNull(loaded);
        Assert.Equal(key, "fixture/" + Assert.Single(loaded!.Entries).App.Repo.ToLowerInvariant());
        Assert.Equal(new[] { "old/repo" }, loaded.SuppressedRepositoryKeys);
        Assert.Equal(new[] { key }, loaded.LibraryRepositoryKeys);
        Assert.Equal("\"abc\"", loaded.LibraryETag);
        Assert.Equal(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero), loaded.LibraryLastModified);

        await database.ReplaceApiCacheAsync(
        [
            new CatalogApiCacheEntry("repos/fixture/ToolBox/releases/latest", "\"etag\"", "{\"tag_name\":\"v2.0.0\"}", DateTimeOffset.UtcNow),
        ]);
        var api = await database.LoadApiCacheAsync();
        var entry = Assert.Single(api);
        Assert.Equal("\"etag\"", entry.ETag);
        Assert.Contains("v2.0.0", entry.Body);
    }

    [Fact]
    public async Task LegacyCatalogJsonIsMigratedIntoDatabaseAndBackedUp()
    {
        using var directory = new TempDirectory();
        var detail = Detail();
        var payload = JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            entries = new[] { detail },
            suppressedRepositoryKeys = Array.Empty<string>(),
            libraryRepositoryKeys = new[] { "fixture/toolbox" },
            manualRepositoryKeys = Array.Empty<string>(),
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var legacyPath = Path.Combine(directory.DirectoryPath, "github-catalog.json");
        await File.WriteAllTextAsync(legacyPath, payload);

        var database = new SqliteCatalogDatabase(directory.DirectoryPath);
        var service = new GitHubCatalogService(
            new HttpClient(new StubHttpHandler(_ => throw new InvalidOperationException("migration must be offline."))),
            directory.DirectoryPath, includeCuratedSeed: false, database: database);

        await service.InitializeAsync();

        Assert.False(File.Exists(legacyPath));
        Assert.Single(Directory.GetFiles(directory.DirectoryPath, "github-catalog.json.migrated-*.bak"));
        var snapshot = await database.LoadSnapshotAsync();
        Assert.NotNull(snapshot);
        var restored = Assert.Single(snapshot!.Entries);
        Assert.Equal("ToolBox", restored.App.Repo);
        Assert.Equal("ToolBox", (await service.GetAppAsync(restored.App.Id)).App.Repo);
    }

    [Fact]
    public async Task LegacyApiCacheJsonIsMigratedIntoDatabaseAndBackedUp()
    {
        using var directory = new TempDirectory();
        var apiJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            entries = new Dictionary<string, object>
            {
                ["repos/fixture/ToolBox/releases/latest"] = new
                {
                    ETag = "\"etag\"", Body = "{\"tag_name\":\"v2.0.0\"}", FetchedAt = DateTimeOffset.UtcNow,
                },
            },
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var legacyPath = Path.Combine(directory.DirectoryPath, "github-api-cache.json");
        await File.WriteAllTextAsync(legacyPath, apiJson);

        var database = new SqliteCatalogDatabase(directory.DirectoryPath);
        var service = new GitHubCatalogService(
            new HttpClient(new StubHttpHandler(_ => throw new InvalidOperationException("migration must be offline."))),
            directory.DirectoryPath, database: database);
        await service.InitializeAsync();

        var entries = await database.LoadApiCacheAsync();
        Assert.Single(entries);
        Assert.False(File.Exists(legacyPath));
        Assert.Single(Directory.GetFiles(directory.DirectoryPath, "github-api-cache.json.migrated-*.bak"));
    }

    [Fact]
    public async Task ApiCacheIsWrittenToSqliteInsteadOfJsonFile()
    {
        using var directory = new TempDirectory();
        var handler = new StubHttpHandler(Respond);
        var database = new SqliteCatalogDatabase(directory.DirectoryPath);
        var service = new GitHubCatalogService(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            directory.DirectoryPath, database: database);

        await service.PreviewAsync("microsoft/PowerToys");

        Assert.NotEmpty(await database.LoadApiCacheAsync());
        Assert.False(File.Exists(Path.Combine(directory.DirectoryPath, "github-api-cache.json")));
        Assert.False(File.Exists(Path.Combine(directory.DirectoryPath, "github-catalog.json")));
    }

    private static HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        return path.EndsWith("/releases/latest", StringComparison.Ordinal)
            ? StubHttpHandler.Json(SeedFixture.ReleaseJson)
            : StubHttpHandler.Json(SeedFixture.RepositoryJson);
    }
}
