using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using GitHubStore.Core.Abstractions;
using Microsoft.Win32;

namespace GitHubStore.App.Services.Inventory;

public sealed record RegisteredUninstaller(string Key, string DisplayName, string InstallLocation,
    string CommandLine, bool PerMachine, string? ProductCode = null);

/// <summary>Uses Windows' registered uninstaller for a Store receipt, including older MSI receipts without a product code.</summary>
public sealed class RegisteredUninstallService
{
    private readonly IManagedAppLauncher _launcher;
    private readonly Func<IReadOnlyList<RegisteredUninstaller>> _read;
    private readonly Func<UninstallCommand, bool, CancellationToken, Task<int>> _run;
    private readonly UninstallCommandValidator _validator;

    public RegisteredUninstallService(IManagedAppLauncher launcher,
        Func<IReadOnlyList<RegisteredUninstaller>>? reader = null,
        Func<UninstallCommand, bool, CancellationToken, Task<int>>? runner = null,
        UninstallCommandValidator? validator = null)
    {
        _launcher = launcher;
        _read = reader ?? ReadWindowsRegistrations;
        _run = runner ?? RunAsync;
        _validator = validator ?? new UninstallCommandValidator();
    }

    public RegisteredUninstaller? Find(InstallRecord receipt, string displayName)
    {
        if (receipt.Origin != Origin.Store || receipt.State != InstallState.Done
            || StoreOwnedInstallation.OwnsExtractedFiles(receipt)) return null;
        var all = _read();
        // 优先使用安装阶段精准记录的注册表键，避免应用名与仓库名不一致导致漏匹配。
        if (!string.IsNullOrWhiteSpace(receipt.RegistryKey))
        {
            var keyMatches = all.Where(item => MatchesByKey(item, receipt)).ToArray();
            if (keyMatches.Length == 1) return keyMatches[0];
        }
        var matches = all.Where(item => Matches(item, receipt, displayName)).ToArray();
        // Ambiguous registrations do not authorize choosing one by display name alone.
        return matches.Length == 1 ? matches[0] : null;
    }

    public async Task<UninstallLaunchResult> UninstallAsync(string installId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var receipt = await _launcher.GetAsync(installId, ct).ConfigureAwait(false);
        if (receipt is null) return UninstallLaunchResult.Failure(UninstallErrorCodes.InstallationNotFound);
        var entry = (await _launcher.ListAsync(ct).ConfigureAwait(false)).SingleOrDefault(item => item.InstallId == installId);
        if (entry is null) return UninstallLaunchResult.Failure(UninstallErrorCodes.InstallationNotFound);
        RegisteredUninstaller? registration;
        try { registration = Find(receipt, entry.DisplayName); }
        catch (Exception) { return UninstallLaunchResult.Failure(UninstallErrorCodes.ScanFailed); }
        if (registration is null) return UninstallLaunchResult.Failure(UninstallErrorCodes.NoUninstallString);
        if (!_validator.TryValidate(registration.CommandLine, out var command, out var error))
            return UninstallLaunchResult.Failure(error ?? UninstallErrorCodes.InvalidUninstallCommand);
        try
        {
            // The command is read again from Windows after confirmation; UI-provided commands are never used.
            var current = _read().SingleOrDefault(item => item.Key == registration.Key);
            if (current is null || current != registration
                || (!MatchesByKey(current, receipt) && !Matches(current, receipt, entry.DisplayName)))
                return UninstallLaunchResult.Failure(UninstallErrorCodes.InvalidUninstallCommand);
            var exit = await _run(command!, registration.PerMachine, ct).ConfigureAwait(false);
            if (exit is 1223 or 1602) return UninstallLaunchResult.Failure("uninstall_cancelled");
            if (exit is not (0 or 3010 or 1605))
                return UninstallLaunchResult.Failure(UninstallErrorCodes.RemovalFailed);
            // An uninstaller may spawn another process and return early. Keep the receipt until Windows confirms absence.
            if (_read().Any(item => item.Key == registration.Key))
                return UninstallLaunchResult.Success(command!.CommandLine);
            await _launcher.UnregisterAsync(installId, ct).ConfigureAwait(false);
            return UninstallLaunchResult.RemovedByProductCode(command!.CommandLine);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { return UninstallLaunchResult.Failure("uninstall_cancelled"); }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 5 or 740)
        { return UninstallLaunchResult.Failure(UninstallErrorCodes.AccessDenied); }
        catch (UnauthorizedAccessException)
        { return UninstallLaunchResult.Failure(UninstallErrorCodes.AccessDenied); }
        catch (Exception)
        { return UninstallLaunchResult.Failure(UninstallErrorCodes.RemovalFailed); }
    }

    private bool MatchesByKey(RegisteredUninstaller item, InstallRecord receipt)
    {
        if (string.IsNullOrWhiteSpace(receipt.RegistryKey)
            || !string.Equals(item.Key, receipt.RegistryKey, StringComparison.OrdinalIgnoreCase)) return false;
        if (!SameDirectory(item.InstallLocation, receipt.TargetDir)) return false;
        if (receipt.Installer == InstallerKind.Msi)
        {
            if (!Guid.TryParseExact(item.ProductCode, "B", out var registered)) return false;
            if (receipt.ProductCode is { Length: > 0 } code &&
                (!Guid.TryParseExact(code, "B", out var recorded) || registered != recorded)) return false;
        }
        return _validator.TryValidate(item.CommandLine, out _, out _);
    }

    private bool Matches(RegisteredUninstaller item, InstallRecord receipt, string displayName)
    {
        if (!SameDirectory(item.InstallLocation, receipt.TargetDir)
            || !MatchesDisplayName(item.DisplayName, displayName)) return false;
        if (receipt.Installer == InstallerKind.Msi)
        {
            if (!Guid.TryParseExact(item.ProductCode, "B", out var registered)) return false;
            if (receipt.ProductCode is { Length: > 0 } code &&
                (!Guid.TryParseExact(code, "B", out var recorded) || registered != recorded)) return false;
        }
        return _validator.TryValidate(item.CommandLine, out _, out _);
    }

    // Inno Setup（尤其是中文安装向导）常在 DisplayName 末尾追加“版本 2.7.6”或“1.2.3”；
    // 仅剥离末尾纯版本子句，绝不把“Tool Helper”误判为“Tool”。
    private static readonly Regex TrailingVersionSuffix = new(
        @"(?:\s+(?:v|ver|version|版本))?\s+v?\d+(?:\.\d+)+(?:[-+._a-z0-9]*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string NormalizeName(string value)
        => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    internal static bool MatchesDisplayName(string registeredDisplayName, string targetName)
    {
        var expected = NormalizeName(targetName);
        if (expected.Length == 0) return false;
        var actual = NormalizeName(registeredDisplayName);
        if (actual == expected) return true;
        var stripped = TrailingVersionSuffix.Replace(registeredDisplayName.Trim(), string.Empty);
        return !string.Equals(stripped, registeredDisplayName.Trim(), StringComparison.Ordinal)
            && NormalizeName(stripped) == expected;
    }

    /// <summary>
    /// 剥离 Windows 注册表 InstallLocation 外层的成对双引号（常见于 NSIS/Tauri 安装器，
    /// 如 <c>"C:\githubapps\yunyu-drive"</c>）。仅去除最外层一对引号，不放宽内部非法字符校验。
    /// </summary>
    internal static string? NormalizeInstallLocation(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            trimmed = trimmed[1..^1].Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    internal static bool SameDirectory(string? left, string? right)
    {
        var normalizedLeft = NormalizeInstallLocation(left);
        var normalizedRight = NormalizeInstallLocation(right);
        if (normalizedLeft is null || normalizedRight is null) return false;
        try
        {
            return Path.IsPathFullyQualified(normalizedLeft) && Path.IsPathFullyQualified(normalizedRight)
                && Path.TrimEndingDirectorySeparator(Path.GetFullPath(normalizedLeft))
                    .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(normalizedRight)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    public static IReadOnlyList<RegisteredUninstaller> ReadWindowsRegistrations()
    {
        if (!OperatingSystem.IsWindows()) return [];
        return ReadRegistry();
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<RegisteredUninstaller> ReadRegistry()
    {
        const string keyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        var result = new List<RegisteredUninstaller>();
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var root = baseKey.OpenSubKey(keyPath);
            if (root is null) continue;
            foreach (var keyName in root.GetSubKeyNames().Take(10000))
            {
                using var key = root.OpenSubKey(keyName);
                if (key is null) continue;
                var name = key.GetValue("DisplayName") as string;
                var location = NormalizeInstallLocation(key.GetValue("InstallLocation") as string);
                var command = key.GetValue("UninstallString") as string;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(location)
                    || string.IsNullOrWhiteSpace(command)) continue;
                string? productCode = null;
                if (key.GetValue("WindowsInstaller") is int msi && msi == 1 && Guid.TryParseExact(keyName, "B", out var guid))
                {
                    productCode = guid.ToString("B").ToUpperInvariant();
                    // Windows MSI registrations often contain /I (maintenance). Explicit uninstall uses /x with the registered product code.
                    var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");
                    command = "\"" + exe + "\" /x " + productCode + " /norestart";
                }
                var id = hive + ":" + view + ":" + keyName;
                result.Add(new(id, name, location, command, hive == RegistryHive.LocalMachine, productCode));
            }
        }
        // HKCU can be shared between registry views; an identical registration is one entry.
        return result.GroupBy(item => new { item.PerMachine, item.ProductCode, item.DisplayName, item.InstallLocation, item.CommandLine })
            .Select(group => group.First()).ToArray();
    }

    private static async Task<int> RunAsync(UninstallCommand command, bool elevate, CancellationToken ct)
    {
        var start = new ProcessStartInfo
        {
            FileName = command.FileName, Arguments = command.Arguments,
            WorkingDirectory = Path.GetDirectoryName(command.FileName)!, UseShellExecute = true,
        };
        if (elevate) start.Verb = "runas";
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        // Cancellation stops waiting; it does not kill Windows Installer or claim it rolled back.
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return process.ExitCode;
    }
}
