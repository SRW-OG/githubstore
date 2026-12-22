using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GitHubStore.App.Services.Localization;
using GitHubStore.Core.Abstractions;
using CatalogApp = GitHubStore.Core.Abstractions.App;

namespace GitHubStore.App.ViewModels;

/// <summary>Installation state independent of catalog selection. Call from the UI context.</summary>
public sealed partial class InstallationViewModel : ObservableObject, IDisposable
{
    private readonly IAppInstallService _service;
    private readonly Queue<QueuedInstall> _queue = new();
    private CancellationTokenSource? _current;
    private int _installGate;
    private bool _disposed;
    private string? _statusKey;
    private string? _errorKey;
    private bool _filesMayRemain;
    private bool _requiresRestart;

    private sealed record QueuedInstall(AppInstallRequest Request,
        Func<IReadOnlyList<string>, CancellationToken, Task<string?>>? ChooseExecutable,
        string? UpgradeInstallId);

    public event EventHandler<AppId>? InstallStateChanged;
    public event EventHandler<(AppId AppId, AppInstallResult Result)>? InstallCompleted;

    public InstallationViewModel(IAppInstallService service, LocalizationService text)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(text);
        _service = service;
        Text = text;
        CancelCommand = new AsyncRelayCommand(CancelAsync, () => CanCancel);
        Text.LanguageChanged += OnLanguageChanged;
    }

    public LocalizationService Text { get; }
    public IAsyncRelayCommand CancelCommand { get; }
    [ObservableProperty] private bool _isInstalling;
    [ObservableProperty] private double _percent;
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private string _errorMessage = string.Empty;
    [ObservableProperty] private string _targetDirectory = string.Empty;
    [ObservableProperty] private string _executablePath = string.Empty;
    [ObservableProperty] private AppId? _activeAppId;
    [ObservableProperty] private string _activeAppName = string.Empty;
    [ObservableProperty] private int _queuedCount;
    public bool CanCancel => !_disposed && IsInstalling && _current is { IsCancellationRequested: false };

    public bool IsAppActive(AppId appId) => ActiveAppId == appId && IsInstalling;
    public bool IsAppQueued(AppId appId) => _queue.Any(item => item.Request.App.Id == appId);
    public bool IsAppQueuedOrInstalling(AppId appId) => IsAppActive(appId) || IsAppQueued(appId);

    /// <summary>
    /// 商店卡片与详情的排队安装入口：若当前空闲则立即安装，若已有任务在执行则自动排入顺序队列，
    /// 避免用户边逛边点时直接报错 install_busy。
    /// </summary>
    public async Task EnqueueOrInstallAsync(AppInstallRequest request,
        Func<IReadOnlyList<string>, CancellationToken, Task<string?>>? chooseExecutable = null,
        string? upgradeInstallId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        if (IsAppQueuedOrInstalling(request.App.Id)) return;

        if (Interlocked.CompareExchange(ref _installGate, 1, 0) != 0)
        {
            _queue.Enqueue(new QueuedInstall(request, chooseExecutable, upgradeInstallId));
            QueuedCount = _queue.Count;
            RefreshMessages();
            InstallStateChanged?.Invoke(this, request.App.Id);
            return;
        }

        await RunDrainLoopAsync(new QueuedInstall(request, chooseExecutable, upgradeInstallId));
    }

    private async Task RunDrainLoopAsync(QueuedInstall first)
    {
        var currentItem = first;
        try
        {
            while (!_disposed)
            {
                await ExecuteSingleWithGateHeldAsync(currentItem.Request, currentItem.ChooseExecutable, currentItem.UpgradeInstallId);
                if (_disposed || _queue.Count == 0) break;
                currentItem = _queue.Dequeue();
                QueuedCount = _queue.Count;
                InstallStateChanged?.Invoke(this, currentItem.Request.App.Id);
            }
        }
        finally
        {
            QueuedCount = _queue.Count;
            Interlocked.Exchange(ref _installGate, 0);
        }
    }

    public string GetTargetDirectory(CatalogApp app) => _service.GetTargetDirectory(app);

    /// <summary>Rejects overlapping calls without replacing the active installation's state.</summary>
    public async Task InstallAsync(AppInstallRequest request,
        Func<IReadOnlyList<string>, CancellationToken, Task<string?>>? chooseExecutable = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        if (Interlocked.CompareExchange(ref _installGate, 1, 0) != 0)
            throw new InvalidOperationException(Text["InstallBusy"]);

        try
        {
            await ExecuteSingleWithGateHeldAsync(request, chooseExecutable, upgradeInstallId: null);
        }
        finally
        {
            Interlocked.Exchange(ref _installGate, 0);
        }
    }

    private async Task ExecuteSingleWithGateHeldAsync(AppInstallRequest request,
        Func<IReadOnlyList<string>, CancellationToken, Task<string?>>? chooseExecutable,
        string? upgradeInstallId)
    {
        using var cancellation = new CancellationTokenSource();
        _current = cancellation;
        ActiveAppId = request.App.Id;
        ActiveAppName = request.App.DisplayName;
        AppInstallResult? completedResult = null;
        try
        {
            _statusKey = "InstallPreparing";
            _errorKey = null;
            _filesMayRemain = false;
            _requiresRestart = false;
            Percent = 0;
            IsIndeterminate = true;
            TargetDirectory = string.Empty;
            ExecutablePath = string.Empty;
            IsInstalling = true;
            RefreshMessages();
            NotifyCancellationChanged();
            InstallStateChanged?.Invoke(this, request.App.Id);
            TargetDirectory = GetTargetDirectory(request.App);

            // Progress captures the caller's SynchronizationContext, including the WinUI UI context.
            var progress = new Progress<AppInstallProgress>(update =>
            {
                if (!IsCurrent(cancellation) || cancellation.IsCancellationRequested) return;
                _statusKey = PhaseKey(update.Phase);
                IsIndeterminate = update.Percent is not { } value || !double.IsFinite(value);
                if (!IsIndeterminate) Percent = Math.Clamp(update.Percent!.Value, 0, 100);
                RefreshMessages();
                InstallStateChanged?.Invoke(this, request.App.Id);
            });
            var result = await _service.InstallAsync(request, progress, chooseExecutable, cancellation.Token, upgradeInstallId);
            completedResult = result;
            if (!IsCurrent(cancellation)) return;

            // A cancelled external installer may still have written files. Preserve the service's warning.
            _filesMayRemain = result.FilesMayRemain;
            _requiresRestart = result.RequiresRestart;
            TargetDirectory = result.TargetDirectory ?? TargetDirectory;
            ExecutablePath = result.ExecutablePath ?? string.Empty;
            IsIndeterminate = false;
            if (result.Succeeded)
            {
                Percent = 100;
                _statusKey = "InstallCompleted";
                _errorKey = null;
            }
            else
            {
                var key = ErrorKey(result.ErrorCode);
                var cancelled = key == "InstallCancelled" || cancellation.IsCancellationRequested;
                _statusKey = cancelled ? "InstallCancelled" : "InstallFailed";
                _errorKey = cancelled ? null : key;
            }
            RefreshMessages();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!IsCurrent(cancellation)) return;
            IsIndeterminate = false;
            _statusKey = "InstallCancelled";
            _errorKey = null;
            RefreshMessages();
        }
        catch (Exception ex)
        {
            if (!IsCurrent(cancellation)) return;
            IsIndeterminate = false;
            _statusKey = "InstallFailed";
            _errorKey = ex switch
            {
                UnauthorizedAccessException => "InstallAccessDenied",
                InvalidDataException => "InstallInvalidArchive",
                _ => ErrorKey(ex.Message),
            };
            RefreshMessages();
        }
        finally
        {
            if (ReferenceEquals(_current, cancellation)) _current = null;
            var finishedAppId = request.App.Id;
            if (!_disposed)
            {
                IsInstalling = false;
                ActiveAppId = null;
                ActiveAppName = string.Empty;
                NotifyCancellationChanged();
                InstallStateChanged?.Invoke(this, finishedAppId);
                if (completedResult is not null)
                    InstallCompleted?.Invoke(this, (finishedAppId, completedResult));
            }
        }
    }

    private bool IsCurrent(CancellationTokenSource cancellation)
        => !_disposed && ReferenceEquals(_current, cancellation) && IsInstalling;

    private async Task CancelAsync()
    {
        var cancellation = _current;
        if (!CanCancel || cancellation is null) return;
        try
        {
            var pending = cancellation.CancelAsync();
            NotifyCancellationChanged();
            await pending;
        }
        catch (ObjectDisposedException) { /* The operation completed while cancellation was requested. */ }
        catch (Exception)
        {
            // A service cancellation callback must not surface an exception through the UI command.
            if (!_disposed && ReferenceEquals(_current, cancellation))
            {
                _errorKey = "InstallFailed";
                RefreshMessages();
            }
        }
    }

    private void NotifyCancellationChanged()
    {
        OnPropertyChanged(nameof(CanCancel));
        CancelCommand.NotifyCanExecuteChanged();
    }

    private void RefreshMessages()
    {
        var baseStatus = _statusKey is null ? string.Empty : Text[_statusKey];
        if (IsInstalling && !string.IsNullOrWhiteSpace(ActiveAppName) && !string.IsNullOrEmpty(baseStatus))
            baseStatus = $"{ActiveAppName} · {baseStatus}";
        if (QueuedCount > 0)
            baseStatus = Join(baseStatus, Text.Format("InstallQueuePendingCount", QueuedCount));
        StatusMessage = baseStatus;
        if (_requiresRestart) StatusMessage = Join(StatusMessage, Text["InstallRestartRequired"]);
        if (_filesMayRemain) StatusMessage = Join(StatusMessage, Text["InstallFilesMayRemain"]);
        ErrorMessage = _errorKey is null ? string.Empty : Text[_errorKey];
    }

    private static string Join(string message, string warning)
        => message.Length == 0 ? warning : message + Environment.NewLine + warning;

    private static string PhaseKey(AppInstallPhase phase) => phase switch
    {
        AppInstallPhase.Downloading => "InstallDownloading",
        AppInstallPhase.UsingCache => "InstallUsingCache",
        AppInstallPhase.Extracting => "InstallExtracting",
        AppInstallPhase.RunningInstaller => "InstallRunningInstaller",
        AppInstallPhase.Verifying => "InstallVerifying",
        AppInstallPhase.Registering => "InstallRegistering",
        AppInstallPhase.Completed => "InstallCompleted",
        _ => "InstallPreparing",
    };

    /// <summary>Maps only recognized codes to resource keys; never displays service/exception text.</summary>
    public static string ErrorKey(string? errorCode)
    {
        var code = new string((errorCode ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        foreach (var prefix in new[] { "appinstallation", "appinstall", "installation", "install" })
        {
            if (!code.StartsWith(prefix, StringComparison.Ordinal)) continue;
            code = code[prefix.Length..];
            break;
        }
        return code switch
        {
            "incompatibleasset" or "unsupportedasset" => "InstallIncompatible",
            "unsafepath" or "invalidrequest" => "InstallUnsafePath",
            "registrationfailed" => "InstallRegistrationFailed",
            "installerfailed" => "InstallInstallerFailed",
            "installercancelled" or "installercanceled" => "InstallCancelled",
            "alreadyinstalled" => "InstallTargetExists",
            "targetnothonored" or "executableinvalid" or "executablechoicerequired" or "invalidexecutablechoice" => "InstallEntryNotFound",
            "archivelimit" => "InstallInvalidArchive",
            "checksummismatch" or "lengthmismatch" or "invaliddigest" => "InstallDownloadFailed",
            "cancelled" or "canceled" or "operationcancelled" or "operationcanceled" => "InstallCancelled",
            "unsupported7z" or "7zunsupported" or "unsupported7zip" or "unsupportedarchive" => "InstallUnsupported7z",
            "targetexists" or "targetdirectoryexists" or "targetalreadyexists" or "directoryexists" => "InstallTargetExists",
            "entrynotfound" or "entrypointnotfound" or "executablenotfound" or "noexecutable" or "executablemissing" => "InstallEntryNotFound",
            "invalidarchive" or "archiveinvalid" or "unsafearchive" or "archivepathtraversal" => "InstallInvalidArchive",
            "downloadfailed" or "downloadfailure" or "networkerror" or "downloaderror" => "InstallDownloadFailed",
            "accessdenied" or "unauthorized" or "unauthorizedaccess" or "permissiondenied" => "InstallAccessDenied",
            "busy" or "alreadyinstalling" or "installationinprogress" or "inprogress" => "InstallBusy",
            _ => "InstallFailed",
        };
    }

    private void OnLanguageChanged(object? sender, EventArgs args)
    {
        if (!_disposed) RefreshMessages();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Text.LanguageChanged -= OnLanguageChanged;
        // Async cancellation avoids executing arbitrary installer callbacks on the disposing UI thread.
        _ = CancelOnDisposeAsync(_current);
        IsInstalling = false;
        NotifyCancellationChanged();
    }

    private static async Task CancelOnDisposeAsync(CancellationTokenSource? cancellation)
    {
        if (cancellation is null) return;
        try { await cancellation.CancelAsync(); }
        catch (Exception) { /* Disposal is best effort; the operation owns and disposes the CTS. */ }
    }
}
