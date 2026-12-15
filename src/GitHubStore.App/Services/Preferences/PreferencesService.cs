using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using GitHubStore.Core.Abstractions;
using GitHubStore.Platform.Win32.Security;

namespace GitHubStore.App.Services.Preferences;

/// <summary>Protects a nonempty in-memory secret as an opaque, versioned storage string.</summary>
public interface ISecretProtector
{
    string Protect(string plaintext);
    string Unprotect(string protectedValue);
}

/// <summary>Application adapter for current-user DPAPI. Never falls back to plaintext.</summary>
public sealed class WindowsDpapiSecretProtector : ISecretProtector
{
    private const string Prefix = "dpapi:v1:";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public string Protect(string plaintext)
    {
        var bytes = Utf8.GetBytes(plaintext);
        try { return Prefix + Convert.ToBase64String(DpapiSecretProtection.Protect(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public string Unprotect(string protectedValue)
    {
        if (!protectedValue.StartsWith(Prefix, StringComparison.Ordinal))
            throw new CryptographicException("Unsupported protected credential format.");
        byte[] ciphertext;
        try { ciphertext = Convert.FromBase64String(protectedValue[Prefix.Length..]); }
        catch (FormatException) { throw new CryptographicException("Invalid protected credential encoding."); }
        var plaintext = DpapiSecretProtection.Unprotect(ciphertext);
        try { return Utf8.GetString(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
}

/// <summary>
/// Settings storage with protected credentials. Changed can be raised on a worker thread;
/// UI consumers must dispatch before touching visual state.
/// </summary>
public sealed class PreferencesService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<ThemeMode>(allowIntegerValues: false) }
    };

    private readonly string _filePath;
    private readonly ISecretProtector _secretProtector;
    private readonly ISettingsStore? _store;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AppPreferences _current = new();
    private bool _secretLoadFailed;
    private bool _hasInspectedStoredSecrets;

    public PreferencesService(string filePath, ISecretProtector? secretProtector = null, ISettingsStore? store = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
        _secretProtector = secretProtector ?? new WindowsDpapiSecretProtector();
        _store = store;
    }

    public string DataDirectory => Path.GetDirectoryName(_filePath)!;
    public AppPreferences Current => Volatile.Read(ref _current);
    public string? Error { get; private set; }
    public string? ErrorDetail { get; private set; }
    public event EventHandler? Changed;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            AppPreferences loaded;
            var fromLegacyFile = false;
            try
            {
                string? json;
                if (_store is not null)
                {
                    json = await _store.ReadAsync(ct).ConfigureAwait(false);
                    if (json is null && File.Exists(_filePath))
                    {
                        json = await File.ReadAllTextAsync(_filePath, ct).ConfigureAwait(false);
                        fromLegacyFile = true;
                    }
                }
                else
                {
                    json = File.Exists(_filePath)
                        ? await File.ReadAllTextAsync(_filePath, ct).ConfigureAwait(false) : null;
                }

                if (json is null)
                {
                    loaded = new AppPreferences();
                    Error = null;
                    ErrorDetail = null;
                }
                else
                {
                    loaded = ReadPreferences(json);
                    Error = null;
                    ErrorDetail = null;
                    if (fromLegacyFile && _store is not null)
                    {
                        // 旧 settings.json 一次性迁移：写入已受 DPAPI 保护的负载，并备份原文件。
                        try
                        {
                            var persisted = BuildPersisted(loaded);
                            await _store.WriteAsync(persisted.ToJsonString(JsonOptions), ct).ConfigureAwait(false);
                            ArchiveLegacySettingsFile();
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Error = "SettingsSaveFailed";
                            ErrorDetail = ex.Message;
                        }
                    }
                }
                _secretLoadFailed = false;
                _hasInspectedStoredSecrets = true;
            }
            catch (FileNotFoundException)
            {
                loaded = new AppPreferences();
                _secretLoadFailed = false;
                _hasInspectedStoredSecrets = true;
                Error = null;
                ErrorDetail = null;
            }
            catch (DirectoryNotFoundException)
            {
                loaded = new AppPreferences();
                _secretLoadFailed = false;
                _hasInspectedStoredSecrets = true;
                Error = null;
                ErrorDetail = null;
            }
            catch (CryptographicException)
            {
                // Preserve both the last known in-memory values and the original file.
                loaded = Current;
                _secretLoadFailed = true;
                Error = "SettingsSecretDecryptionFailed";
                ErrorDetail = "Saved credentials could not be decrypted. The settings file has been preserved; saving is blocked until it can be loaded successfully.";
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                loaded = new AppPreferences();
                Error = "SettingsInvalidFile";
                ErrorDetail = ex.Message;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AppStoreException or InvalidOperationException)
            {
                loaded = new AppPreferences();
                Error = "SettingsLoadFailed";
                ErrorDetail = ex.Message;
            }

            ct.ThrowIfCancellationRequested();
            changed = Current != loaded;
            Volatile.Write(ref _current, loaded);
        }
        finally
        {
            _gate.Release();
        }
        if (changed) NotifyChanged();
    }

    public async Task SaveAsync(AppPreferences preferences, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var normalized = Validate(preferences);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        string? temporaryFile = null;
        var changed = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!_hasInspectedStoredSecrets)
            {
                try
                {
                    var storedJson = _store is not null
                        ? await _store.ReadAsync(ct).ConfigureAwait(false)
                        : (File.Exists(_filePath) ? await File.ReadAllTextAsync(_filePath, ct).ConfigureAwait(false) : null);
                    if (storedJson is not null)
                    {
                        var existing = JsonNode.Parse(storedJson) as JsonObject;
                        if (existing?.ContainsKey("protectedProxyPassword") == true
                            || existing?.ContainsKey("protectedAiApiKey") == true || existing?.ContainsKey("aiApiKey") == true
                            || existing?.ContainsKey("protectedGitHubToken") == true)
                            _ = ReadPreferences(existing.ToJsonString());
                    }
                    _hasInspectedStoredSecrets = true;
                }
                catch (CryptographicException)
                {
                    _secretLoadFailed = true;
                    throw;
                }
            }
            if (_secretLoadFailed)
                throw new CryptographicException("The existing saved credentials must be successfully decrypted before settings can be saved.");

            // Complete protection before touching storage.
            var persisted = BuildPersisted(normalized);
            if (_store is not null)
            {
                await _store.WriteAsync(persisted.ToJsonString(JsonOptions), ct).ConfigureAwait(false);
                temporaryFile = null;
            }
            else
            {
                var directory = Path.GetDirectoryName(_filePath)!;
                Directory.CreateDirectory(directory);
                temporaryFile = Path.Combine(directory, $".{Path.GetFileName(_filePath)}.{Guid.NewGuid():N}.tmp");
                await using (var stream = new FileStream(temporaryFile, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await JsonSerializer.SerializeAsync(stream, persisted, JsonOptions, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                // Temp and destination share a directory/volume; publish only a complete file.
                File.Move(temporaryFile, _filePath, overwrite: true);
                temporaryFile = null;
            }
            changed = Current != normalized;
            Volatile.Write(ref _current, normalized);
            _hasInspectedStoredSecrets = true;
            Error = null;
            ErrorDetail = null;
        }
        catch (CryptographicException)
        {
            Error = _secretLoadFailed ? "SettingsSecretDecryptionFailed" : "SettingsSecretProtectionFailed";
            ErrorDetail = _secretLoadFailed
                ? "The original settings file is preserved. Reload it successfully before saving."
                : "Saved credentials could not be protected. The previous settings file is preserved.";
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AppStoreException or InvalidOperationException)
        {
            Error = "SettingsSaveFailed";
            ErrorDetail = ex.Message;
            throw;
        }
        finally
        {
            if (temporaryFile is not null)
            {
                try { File.Delete(temporaryFile); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.WriteLine(ex);
                }
            }
            _gate.Release();
        }
        if (changed) NotifyChanged();
    }

    /// <summary>构造持久化负载：明文密钥在此完成 DPAPI 保护，调用方只会看到受保护字段。</summary>
    private JsonObject BuildPersisted(AppPreferences preferences)
    {
        var persisted = JsonSerializer.SerializeToNode(preferences, JsonOptions)!.AsObject();
        if (!string.IsNullOrEmpty(preferences.ProxyPassword))
        {
            try
            {
                var protectedPassword = _secretProtector.Protect(preferences.ProxyPassword);
                if (string.IsNullOrEmpty(protectedPassword))
                    throw new CryptographicException("The protector returned an empty credential.");
                persisted["protectedProxyPassword"] = protectedPassword;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A protector error may contain sensitive input; never surface its message.
                throw new CryptographicException("Proxy credentials could not be protected.");
            }
        }
        if (!string.IsNullOrEmpty(preferences.AiApiKey))
        {
            try
            {
                var protectedKey = _secretProtector.Protect(preferences.AiApiKey);
                if (string.IsNullOrEmpty(protectedKey))
                    throw new CryptographicException("The protector returned an empty credential.");
                persisted["protectedAiApiKey"] = protectedKey;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new CryptographicException("AI credentials could not be protected.");
            }
        }
        if (!string.IsNullOrEmpty(preferences.GitHubToken))
        {
            try
            {
                var protectedToken = _secretProtector.Protect(preferences.GitHubToken);
                if (string.IsNullOrEmpty(protectedToken))
                    throw new CryptographicException("The protector returned an empty credential.");
                persisted["protectedGitHubToken"] = protectedToken;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new CryptographicException("GitHub credentials could not be protected.");
            }
        }
        return persisted;
    }

    private void ArchiveLegacySettingsFile()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var backup = _filePath + ".migrated-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss") + ".bak";
            File.Move(_filePath, backup, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 已入库，改名失败不影响使用 */ }
    }

    private AppPreferences ReadPreferences(string json)
    {
        var document = JsonNode.Parse(json) as JsonObject
            ?? throw new JsonException("Settings must be a JSON object.");
        var hasProtected = document.Remove("protectedProxyPassword", out var protectedNode);
        var hasLegacy = document.Remove("proxyPassword", out var legacyNode);
        string? password = null;
        if (hasProtected)
        {
            try
            {
                if (hasLegacy || protectedNode is not JsonValue value
                    || !value.TryGetValue<string>(out var protectedPassword)
                    || string.IsNullOrEmpty(protectedPassword))
                    throw new CryptographicException("Invalid protected credential.");
                password = _secretProtector.Unprotect(protectedPassword);
                if (password is null)
                    throw new CryptographicException("The protector returned an invalid credential.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new CryptographicException("Proxy credentials could not be decrypted.");
            }
        }
        else if (legacyNode is not null)
        {
            if (legacyNode is not JsonValue legacyValue || !legacyValue.TryGetValue<string>(out password))
                throw new JsonException("Legacy proxy password must be a string or null.");
        }
        var hasProtectedAi = document.Remove("protectedAiApiKey", out var aiNode);
        var hasPlaintextAi = document.Remove("aiApiKey", out _);
        string? apiKey = null;
        if (hasProtectedAi || hasPlaintextAi)
        {
            try
            {
                if (hasPlaintextAi || aiNode is not JsonValue value
                    || !value.TryGetValue<string>(out var protectedKey) || string.IsNullOrEmpty(protectedKey))
                    throw new CryptographicException("Invalid protected AI credential.");
                apiKey = _secretProtector.Unprotect(protectedKey);
                if (apiKey is null) throw new CryptographicException("Invalid decrypted AI credential.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new CryptographicException("AI credentials could not be decrypted.");
            }
        }
        var hasProtectedToken = document.Remove("protectedGitHubToken", out var tokenNode);
        string? gitHubToken = null;
        if (hasProtectedToken)
        {
            try
            {
                if (tokenNode is not JsonValue tokenValue || !tokenValue.TryGetValue<string>(out var protectedToken)
                    || string.IsNullOrEmpty(protectedToken))
                    throw new CryptographicException("Invalid protected GitHub credential.");
                gitHubToken = _secretProtector.Unprotect(protectedToken);
                if (gitHubToken is null) throw new CryptographicException("Invalid decrypted GitHub credential.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new CryptographicException("GitHub credentials could not be decrypted.");
            }
        }
        var loaded = document.Deserialize<AppPreferences>(JsonOptions)
            ?? throw new JsonException("Settings must be a JSON object.");
        return Validate(loaded with { ProxyPassword = password, AiApiKey = apiKey, GitHubToken = gitHubToken });
    }

    private static AppPreferences Validate(AppPreferences preferences)
    {
        if (!Enum.IsDefined(preferences.Theme))
            throw new ArgumentException("Unsupported theme.", nameof(preferences));
        var language = preferences.Language?.Trim();
        language = language?.ToLowerInvariant() switch
        {
            "system" => "system",
            "zh-cn" => "zh-CN",
            "en-us" => "en-US",
            _ => throw new ArgumentException("Unsupported language.", nameof(preferences))
        };
        if (!Enum.IsDefined(preferences.DownloadEngine))
            throw new ArgumentException("Unsupported download engine.", nameof(preferences));
        if (!Enum.IsDefined(preferences.ProxyKind))
            throw new ArgumentException("Unsupported proxy kind.", nameof(preferences));

        // None means system proxy: discard custom proxy fields, including its secret.
        var proxyKind = preferences.ProxyKind;
        var proxyHost = preferences.ProxyHost?.Trim();
        var proxyPort = preferences.ProxyPort;
        if (proxyKind != ProxyKind.None)
        {
            if (string.IsNullOrWhiteSpace(proxyHost))
                throw new ArgumentException("Proxy host is required when a custom proxy is enabled.", nameof(preferences));
            RejectControlCharacters(preferences.ProxyHost!, nameof(preferences.ProxyHost));
            proxyHost = NormalizeProxyHost(proxyHost);
            if (proxyPort is <= 0 or > 65535)
                throw new ArgumentException("Proxy port must be between 1 and 65535.", nameof(preferences));
        }
        else
        {
            proxyHost = null;
            proxyPort = 0;
        }

        // 只有用户显式停用（或在设置里清空地址）才不使用远端软件库；其余情况——包括旧版本留下的空值——
        // 一律回落到随程序发布的默认地址，这样升级用户和新用户都能跟随仓库的目录文件更新。
        var catalogLibraryUrl = NormalizeCatalogLibraryUrl(preferences.CatalogLibraryUrl);

        return preferences with
        {
            Language = language,
            CatalogLibraryUrl = catalogLibraryUrl ?? (preferences.CatalogLibraryOptedOut ? null : AppPreferences.DefaultCatalogLibraryUrl),
            AiEndpoint = NormalizeAiEndpoint(preferences.AiEndpoint),
            AiModel = NormalizeAiModel(preferences.AiModel),
            AiApiKey = string.IsNullOrEmpty(preferences.AiApiKey) ? null : preferences.AiApiKey,
            GitHubToken = NormalizeGitHubToken(preferences.GitHubToken),
            DownloadCacheDirectory = NormalizeOptionalPath(preferences.DownloadCacheDirectory, nameof(preferences.DownloadCacheDirectory)),
            InstallRootDirectory = NormalizeOptionalPath(preferences.InstallRootDirectory, nameof(preferences.InstallRootDirectory)),
            Aria2ExecutablePath = NormalizeExecutablePath(preferences.Aria2ExecutablePath),
            PowerShell7Path = NormalizePowerShellPath(preferences.PowerShell7Path),
            XgetInstance = NormalizeXgetInstance(preferences.XgetInstance),
            ProxyHost = proxyHost,
            ProxyPort = proxyPort,
            ProxyUserName = proxyKind == ProxyKind.None ? null : preferences.ProxyUserName?.Trim(),
            ProxyPassword = proxyKind == ProxyKind.None || string.IsNullOrEmpty(preferences.ProxyPassword)
                ? null : preferences.ProxyPassword,
        };
    }

    public static string? NormalizeCatalogLibraryUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var candidate = value.Trim();
        if (candidate.Length > 2048 || candidate.Any(char.IsControl) || candidate.Contains('\\')
            || !Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()
            || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)
            || uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath.Contains("/blob/", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The catalog requires an HTTPS JSON direct URL without credentials or fragment.", nameof(AppPreferences.CatalogLibraryUrl));
        return uri.AbsoluteUri;
    }

    public static string NormalizeAiEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > 2048
            || endpoint.Any(char.IsControl))
            throw new ArgumentException("An AI endpoint of at most 2048 characters is required.", nameof(AppPreferences.AiEndpoint));
        var candidate = endpoint.Trim();
        if (candidate.Contains('\\') || candidate.Contains('@') || candidate.Contains('?') || candidate.Contains('#')
            || !Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()
            || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
            || !(uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(uri)))
            throw new ArgumentException("AI endpoint must use HTTPS, or loopback HTTP, without credentials, query or fragment.", nameof(AppPreferences.AiEndpoint));
        return uri.AbsoluteUri.TrimEnd('/');
    }

    private static bool IsLoopbackHost(Uri uri) =>
        uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);

    public static string NormalizeAiModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model) || model.Length > 200 || model.Any(char.IsControl))
            throw new ArgumentException("An AI model of at most 200 characters is required.", nameof(AppPreferences.AiModel));
        return model.Trim();
    }

    /// <summary>
    /// GitHub PAT 允许留空（匿名模式）。非空时只允许可见 ASCII，最长 255 字符，
    /// 去除首尾空白；携带空白或控制字符的值一律拒绝，避免把非法字符塞进 Authorization 头。
    /// </summary>
    public static string? NormalizeGitHubToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var trimmed = token.Trim();
        if (trimmed.Length > 255 || trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new ArgumentException("A GitHub token must be at most 255 characters without whitespace or control characters.", nameof(AppPreferences.GitHubToken));
        return trimmed;
    }

    private static string NormalizeProxyHost(string host)
    {
        if (host.Any(char.IsWhiteSpace) || host.IndexOfAny(['/', '\\', '@', '?', '#']) >= 0)
            throw new ArgumentException("Proxy host must be a DNS name or IP address without credentials, scheme, port or path.", nameof(AppPreferences.ProxyHost));
        if (host.Contains('[') || host.Contains(']'))
        {
            if (!host.StartsWith('[') || !host.EndsWith(']')
                || host.Count(c => c == '[') != 1 || host.Count(c => c == ']') != 1)
                throw new ArgumentException("Proxy host must not include a port.", nameof(AppPreferences.ProxyHost));
            var unwrapped = host[1..^1];
            if (IPAddress.TryParse(unwrapped, out var ipv6) && ipv6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                return unwrapped;
        }
        else if (IPAddress.TryParse(host, out _) || Uri.CheckHostName(host) == UriHostNameType.Dns)
            return host;
        throw new ArgumentException("Proxy host must be a DNS name or IP address.", nameof(AppPreferences.ProxyHost));
    }

    /// <summary>Normalize absolute paths without removing drive or UNC root separators.</summary>
    private static string? NormalizeOptionalPath(string? path, string parameterName)
    {
        if (path is null) return null;
        RejectControlCharacters(path, parameterName);
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
            throw new ArgumentException("Path must be absolute.", parameterName);
        if (OperatingSystem.IsWindows() && (trimmed.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0
            || trimmed.IndexOf(':', 2) >= 0 || trimmed.StartsWith(@"\\.\", StringComparison.Ordinal)))
            throw new ArgumentException("Path contains invalid characters or a device prefix.", parameterName);
        var fullPath = Path.GetFullPath(trimmed);
        if (OperatingSystem.IsWindows() && fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var components = fullPath[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (components.Length < 2)
                throw new ArgumentException("UNC paths must include a server and share.", parameterName);
        }
        var root = Path.GetPathRoot(fullPath)!;
        var withoutEndingSeparators = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(withoutEndingSeparators,
            root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return withoutEndingSeparators;
    }

    private static string? NormalizeExecutablePath(string? path)
    {
        var normalized = NormalizeOptionalPath(path, nameof(AppPreferences.Aria2ExecutablePath));
        if (normalized is null) return null;
        if (!Path.GetExtension(normalized).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileNameWithoutExtension(normalized).Length == 0
            || Path.EndsInDirectorySeparator(path!.Trim()))
            throw new ArgumentException("aria2 must be an absolute .exe file path.", nameof(AppPreferences.Aria2ExecutablePath));
        return normalized;
    }

    private static string? NormalizePowerShellPath(string? path)
    {
        var normalized = NormalizeOptionalPath(path, nameof(AppPreferences.PowerShell7Path));
        if (normalized is null) return null;
        if (!Path.GetExtension(normalized).Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileNameWithoutExtension(normalized).Length == 0
            || Path.EndsInDirectorySeparator(path!.Trim()))
            throw new ArgumentException("PowerShell 7 must be an absolute .exe file path.", nameof(AppPreferences.PowerShell7Path));
        return normalized;
    }

    private static string? NormalizeXgetInstance(string? instance)
    {
        if (instance is null) return null;
        RejectControlCharacters(instance, nameof(AppPreferences.XgetInstance));
        if (string.IsNullOrWhiteSpace(instance)) return null;
        var candidate = instance.Trim();
        if (candidate.Contains('\\') || candidate.Contains('@') || !Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || !uri.IsWellFormedOriginalString() || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
            || candidate.Contains('?') || candidate.Contains('#') || uri.AbsolutePath != "/")
            throw new ArgumentException("Xget instance must be an HTTPS root address without user information, query or fragment.", nameof(AppPreferences.XgetInstance));
        return uri.GetLeftPart(UriPartial.Authority) + "/";
    }

    private static void RejectControlCharacters(string value, string parameterName)
    {
        if (value.Any(char.IsControl))
            throw new ArgumentException("Control characters are not allowed.", parameterName);
    }

    private void NotifyChanged()
    {
        // A listener failure must not turn a committed settings file into a failed save.
        if (Changed is not { } handlers) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try { handler(this, EventArgs.Empty); }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
        }
    }
}
