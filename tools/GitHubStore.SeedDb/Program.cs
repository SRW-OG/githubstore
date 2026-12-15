using GitHubStore.Core.Abstractions;
using GitHubStore.Core.Catalog;
using GitHubStore.Persistence;
using Microsoft.Data.Sqlite;

// 构建期工具：从 catalog/catalog.json 生成一份带软件目录的 githubstore.db，供安装包内置。
// 用法：GitHubStore.SeedDb <catalog.json> <outputDirectory>
if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: GitHubStore.SeedDb <catalog.json> <outputDirectory>");
    return 2;
}

var catalogPath = Path.GetFullPath(args[0]);
var outputDirectory = Path.GetFullPath(args[1]);
if (!File.Exists(catalogPath))
{
    Console.Error.WriteLine($"Catalog file not found: {catalogPath}");
    return 1;
}

Directory.CreateDirectory(outputDirectory);
foreach (var name in new[] { "githubstore.db", "githubstore.db-wal", "githubstore.db-shm" })
{
    var stale = Path.Combine(outputDirectory, name);
    if (File.Exists(stale)) File.Delete(stale);
}

IReadOnlyList<AppDetail> entries;
await using (var stream = File.OpenRead(catalogPath))
{
    entries = await CuratedCatalogLoader.LoadAsync(stream, CancellationToken.None);
}

var libraryKeys = entries
    .Select(entry => $"{entry.App.Owner}/{entry.App.Repo}".ToLowerInvariant())
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();

var database = new SqliteCatalogDatabase(outputDirectory);
await database.SaveSnapshotAsync(new CatalogCacheSnapshot
{
    Entries = entries,
    SuppressedRepositoryKeys = [],
    LibraryRepositoryKeys = libraryKeys,
    ManualRepositoryKeys = [],
    LibraryETag = null,
    LibraryLastModified = null,
});

var dbPath = Path.Combine(outputDirectory, "githubstore.db");
// 把 WAL 内容合并回主文件并切回 DELETE 模式，确保安装包里只有单个、可直接复制的数据库文件。
using (var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadWrite;Pooling=False;"))
{
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE;";
    command.ExecuteNonQuery();
}
foreach (var name in new[] { "githubstore.db-wal", "githubstore.db-shm" })
{
    var sidecar = Path.Combine(outputDirectory, name);
    if (File.Exists(sidecar)) File.Delete(sidecar);
}
Console.WriteLine($"Seed database written: {dbPath} (entries={entries.Count}, bytes={new FileInfo(dbPath).Length})");
return 0;
