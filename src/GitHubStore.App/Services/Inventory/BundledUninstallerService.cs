using System.ComponentModel;
using GitHubStore.Core.Abstractions;

namespace GitHubStore.App.Services.Inventory;

/// <summary>
/// Finds and launches the uninstaller an installer wrote inside its own application directory
/// (for example Inno Setup's unins000.exe or NSIS's uninstall.exe).
/// Only a Store receipt's own target directory is searched; arbitrary commands supplied by the UI
/// are never accepted. The candidate still has to pass <see cref="UninstallCommandValidator"/>.
/// </summary>
public sealed class BundledUninstallerService
{
    private readonly IManagedAppLauncher _launcher;
    private readonly Func<UninstallCommand, CancellationToken, Task<int>> _run;
    private readonly UninstallCommandValidator _validator;

    public BundledUninstallerService(IManagedAppLauncher launcher,
        Func<UninstallCommand, CancellationToken, Task<int>>? runner = null,
        UninstallCommandValidator? validator = null)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        _launcher = launcher;
        _run = runner ?? RunAsync;
        _validator = validator ?? new UninstallCommandValidator();
    }

    /// <summary>
    /// Returns the single uninstaller candidate at the top level of the receipt's target directory.
    /// Zero or ambiguous candidates are reported as null instead of guessing.
    /// Portable (store-extracted) installations do not use this path: they are deleted directly.
    /// </summary>
    public UninstallCommand? Find(InstallRecord receipt, string? displayName = null)
    {
        if (receipt.Origin != Origin.Store || receipt.State != InstallState.Done
            || StoreOwnedInstallation.OwnsExtractedFiles(receipt)) return null;
        if (string.IsNullOrWhiteSpace(receipt.TargetDir) || !Path.IsPathFullyQualified(receipt.TargetDir)) return null;
        try
        {
            var directory = Path.GetFullPath(receipt.TargetDir);
            if (!Directory.Exists(directory)) return null;
            var candidates = Directory.EnumerateFiles(directory, "*.exe", SearchOption.TopDirectoryOnly)
                .Where(IsBundledUninstallerName)
                .Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4).ToArray();
            if (candidates.Length != 1) return null;
            var commandLine = new UninstallCommand(candidates[0], string.Empty).CommandLine;
            return _validator.TryValidate(commandLine, out var command, out _) ? command : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
            or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public async Task<UninstallLaunchResult> UninstallAsync(string installId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var receipt = await _launcher.GetAsync(installId, ct).ConfigureAwait(false);
        if (receipt is null) return UninstallLaunchResult.Failure(UninstallErrorCodes.InstallationNotFound);
        var entry = (await _launcher.ListAsync(ct).ConfigureAwait(false)).SingleOrDefault(item => item.InstallId == installId);
        if (entry is null) return UninstallLaunchResult.Failure(UninstallErrorCodes.InstallationNotFound);
        UninstallCommand? command;
        try { command = Find(receipt, entry.DisplayName); }
        catch (Exception) { return UninstallLaunchResult.Failure(UninstallErrorCodes.ScanFailed); }
        if (command is null) return UninstallLaunchResult.Failure(UninstallErrorCodes.NoUninstallString);
        if (!_validator.TryValidate(command.CommandLine, out var validated, out var error))
            return UninstallLaunchResult.Failure(error ?? UninstallErrorCodes.InvalidUninstallCommand);
        try
        {
            // Re-find after confirmation: the validated path comes from the receipt directory, never the UI.
            var current = Find(receipt, entry.DisplayName);
            if (current is null || !string.Equals(current.CommandLine, command.CommandLine, StringComparison.Ordinal))
                return UninstallLaunchResult.Failure(UninstallErrorCodes.InvalidUninstallCommand);
            var exit = await _run(validated!, ct).ConfigureAwait(false);
            if (exit is 1223 or 1602) return UninstallLaunchResult.Failure("uninstall_cancelled");
            if (exit is not (0 or 3010 or 1605))
                return UninstallLaunchResult.Failure(UninstallErrorCodes.RemovalFailed);
            return UninstallLaunchResult.Success(command.CommandLine);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { return UninstallLaunchResult.Failure("uninstall_cancelled"); }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 5 or 740)
        { return UninstallLaunchResult.Failure(UninstallErrorCodes.AccessDenied); }
        catch (UnauthorizedAccessException) { return UninstallLaunchResult.Failure(UninstallErrorCodes.AccessDenied); }
        catch (Exception) { return UninstallLaunchResult.Failure(UninstallErrorCodes.RemovalFailed); }
    }

    private static bool IsBundledUninstallerName(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("uninstall.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("uninstaller.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("uninst.exe", StringComparison.OrdinalIgnoreCase)
            || (name.StartsWith("unins", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<int> RunAsync(UninstallCommand command, CancellationToken ct)
    {
        var start = new System.Diagnostics.ProcessStartInfo
        {
            FileName = command.FileName, Arguments = command.Arguments,
            WorkingDirectory = Path.GetDirectoryName(command.FileName)!, UseShellExecute = true,
        };
        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException();
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return process.ExitCode;
    }
}
