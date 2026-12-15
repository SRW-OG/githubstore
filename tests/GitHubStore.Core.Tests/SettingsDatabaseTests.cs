using System.Security.Cryptography;
using System.Text;
using GitHubStore.App.Services.Preferences;
using GitHubStore.Core.Abstractions;
using GitHubStore.Persistence;
using Xunit;

namespace GitHubStore.Core.Tests;

/// <summary>应用设置迁移到 SQLite：受保护负载往返、旧 settings.json 一次性迁移。</summary>
[Trait("Category", "Integration")]
public sealed class SettingsDatabaseTests
{
    private sealed class Base64Protector : ISecretProtector
    {
        public string Protect(string plaintext) => "enc:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));

        public string Unprotect(string protectedValue)
        {
            if (!protectedValue.StartsWith("enc:", StringComparison.Ordinal))
                throw new CryptographicException("Unsupported protected value.");
            return Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue[4..]));
        }
    }

    [Fact]
    public async Task RoundTripThroughSqliteProtectsSecretsAndSkipsJsonFile()
    {
        using var directory = new TempDirectory();
        var store = new SqliteSettingsStore(directory.DirectoryPath);
        var protector = new Base64Protector();
        var path = Path.Combine(directory.DirectoryPath, "settings.json");
        var service = new PreferencesService(path, protector, store);
        await service.LoadAsync();

        await service.SaveAsync(new AppPreferences
        {
            Theme = ThemeMode.Dark,
            ProxyKind = ProxyKind.Http, ProxyHost = "127.0.0.1", ProxyPort = 8080, ProxyPassword = "s3cret",
            GitHubToken = "ghp_token", AiApiKey = "sk-ai",
        });

        var raw = await store.ReadAsync();
        Assert.NotNull(raw);
        Assert.DoesNotContain("s3cret", raw);
        Assert.DoesNotContain("ghp_token", raw);
        Assert.DoesNotContain("sk-ai", raw);
        Assert.Contains("protectedProxyPassword", raw);
        Assert.False(File.Exists(path));

        var reopened = new PreferencesService(path, protector, store);
        await reopened.LoadAsync();
        Assert.Equal("s3cret", reopened.Current.ProxyPassword);
        Assert.Equal("ghp_token", reopened.Current.GitHubToken);
        Assert.Equal("sk-ai", reopened.Current.AiApiKey);
        Assert.Equal(ThemeMode.Dark, reopened.Current.Theme);
    }

    [Fact]
    public async Task LegacySettingsJsonMigratesIntoDatabaseAndIsBackedUp()
    {
        using var directory = new TempDirectory();
        var protector = new Base64Protector();
        var path = Path.Combine(directory.DirectoryPath, "settings.json");

        var fileService = new PreferencesService(path, protector);
        await fileService.LoadAsync();
        await fileService.SaveAsync(new AppPreferences
        {
            ProxyKind = ProxyKind.Http, ProxyHost = "127.0.0.1", ProxyPort = 1080, ProxyPassword = "legacy-pass",
        });
        Assert.True(File.Exists(path));

        var store = new SqliteSettingsStore(directory.DirectoryPath);
        var databaseService = new PreferencesService(path, protector, store);
        await databaseService.LoadAsync();

        Assert.Equal("legacy-pass", databaseService.Current.ProxyPassword);
        Assert.False(File.Exists(path));
        Assert.Single(Directory.GetFiles(directory.DirectoryPath, "settings.json.migrated-*.bak"));
        Assert.NotNull(await store.ReadAsync());
    }

    [Fact]
    public async Task LegacyRemoteCatalogSettingsKeysAreIgnoredOnLoadAndDroppedOnSave()
    {
        using var directory = new TempDirectory();
        var store = new SqliteSettingsStore(directory.DirectoryPath);
        await store.WriteAsync("""
            {
              "theme": "Dark",
              "language": "zh-CN",
              "catalogLibraryUrl": "https://raw.githubusercontent.com/SRW-OG/githubstore/main/catalog/catalog.json",
              "catalogLibraryOptedOut": false,
              "syncCatalogLibraryOnStartup": true
            }
            """);

        var service = new PreferencesService(Path.Combine(directory.DirectoryPath, "settings.json"), new Base64Protector(), store);
        await service.LoadAsync();

        Assert.Null(service.Error);
        Assert.Equal(ThemeMode.Dark, service.Current.Theme);
        Assert.Equal("zh-CN", service.Current.Language);

        await service.SaveAsync(service.Current with { Theme = ThemeMode.Light });
        var saved = await store.ReadAsync();
        Assert.NotNull(saved);
        Assert.DoesNotContain("catalogLibraryUrl", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("catalogLibraryOptedOut", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("syncCatalogLibraryOnStartup", saved, StringComparison.Ordinal);
    }
}
