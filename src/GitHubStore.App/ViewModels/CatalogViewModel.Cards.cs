using System.Collections.ObjectModel;
using GitHubStore.App.Services.Ai;
using GitHubStore.Core.Abstractions;
using CatalogApp = GitHubStore.Core.Abstractions.App;

namespace GitHubStore.App.ViewModels;

public sealed partial class CatalogViewModel
{
    private readonly SemaphoreSlim _cardScreenshotGate = new(3, 3);
    private CancellationTokenSource? _cardsCancellation;
    private int _cardsVersion;
    public ObservableCollection<CatalogCardViewModel> Cards { get; } = [];

    /// <summary>Project the current list from local detail snapshots. Never fetches README or calls a model.</summary>
    internal async Task RefreshCardsAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        CancelCards();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        _cardsCancellation = cancellation;
        var token = cancellation.Token;
        var version = _cardsVersion;
        var loadVersion = _loadVersion;
        var language = Text.LanguageCode;
        var snapshot = Apps.ToArray();
        var cards = new List<CatalogCardViewModel>(snapshot.Length);
        Dictionary<AppId, LauncherApp>? installedMap = null;
        if (_launcher is not null)
        {
            try
            {
                var entries = await _launcher.ListAsync(token);
                installedMap = entries.GroupBy(e => e.AppId).ToDictionary(g => g.Key, g => g.First());
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception) { installedMap = null; }
        }
        try
        {
            foreach (var app in snapshot)
            {
                if (!IsCurrent()) return;
                AppDetail detail;
                try
                {
                    // The actual GitHub catalog implements GetAppAsync as a local immutable snapshot lookup.
                    detail = await _catalog.GetAppAsync(app.Id, token).WaitAsync(token);
                    if (detail.App.Id != app.Id) detail = new AppDetail { App = app };
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception) { detail = new AppDetail { App = app }; }
                if (!IsCurrent()) return;
                LauncherApp? installedEntry = null;
                installedMap?.TryGetValue(detail.App.Id, out installedEntry);
                var card = new CatalogCardViewModel(detail, Text.IsEnglish,
                    _readmeSummary is null ? null : screenshotToken => LoadCardScreenshotAsync(detail.App, screenshotToken), token,
                    installedEntry?.InstallId, installedEntry?.DisplayVersion);
                ApplyInstallActivityToCard(card);
                cards.Add(card);
            }
            if (!IsCurrent()) return;
            Cards.Clear();
            foreach (var card in cards) Cards.Add(card);
            cards.Clear(); // Ownership transfers to Cards until the next navigation or projection.
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { /* Optional card enrichment must not fail a list or language change. */ }
        finally
        {
            foreach (var card in cards) card.Dispose();
        }
        bool IsCurrent() => !_disposed && !token.IsCancellationRequested
            && version == _cardsVersion && loadVersion == _loadVersion
            && ReferenceEquals(_cardsCancellation, cancellation) && language == Text.LanguageCode
            && snapshot.SequenceEqual(Apps);
    }

    private async Task<Uri?> LoadCardScreenshotAsync(CatalogApp app, CancellationToken ct)
    {
        if (_readmeSummary is null || _disposed) return null;
        await _cardScreenshotGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed) return null;
            var readme = await _readmeSummary.LoadReadmeAsync(app, ct).WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            var remote = ReadmeScreenshotExtractor.Extract(app, readme.Markdown, 3, readme.SourceUrl)
                .Select(CatalogCardViewModel.SafeImageUri).FirstOrDefault(uri => uri is not null);
            if (remote is null) return null;
            return _screenshotCache is not null
                ? await _screenshotCache.GetOrDownloadAsync(remote, ct)
                : remote;
        }
        finally { _cardScreenshotGate.Release(); }
    }

    internal async Task RefreshInstalledCardStatesAsync(CancellationToken ct = default)
    {
        if (_disposed || _launcher is null || Cards.Count == 0) return;
        var entries = await _launcher.ListAsync(ct);
        if (_disposed) return;
        var map = entries.GroupBy(e => e.AppId).ToDictionary(g => g.Key, g => g.First());
        foreach (var card in Cards)
        {
            if (map.TryGetValue(card.App.Id, out var entry))
                card.UpdateInstalledState(entry.InstallId, entry.DisplayVersion);
            else
                card.UpdateInstalledState(null, null);
        }
    }

    private void SyncCardInstallActivity(AppId appId)
    {
        foreach (var card in Cards)
        {
            if (card.App.Id == appId) ApplyInstallActivityToCard(card);
        }
    }

    private void ApplyInstallActivityToCard(CatalogCardViewModel card)
    {
        if (Installation is null) return;
        var active = Installation.IsAppActive(card.App.Id);
        var queued = Installation.IsAppQueued(card.App.Id);
        var progressText = active ? Installation.StatusMessage
            : queued ? Text["InstallQueuedStatus"]
            : string.Empty;
        card.UpdateInstallActivity(active, queued,
            active ? Installation.Percent : 0,
            active ? Installation.IsIndeterminate : true,
            progressText);
    }

    /// <summary>Invalidate pending projection/images at navigation start, unload, and disposal.</summary>
    internal void CancelCards()
    {
        ++_cardsVersion;
        var cancellation = _cardsCancellation;
        _cardsCancellation = null;
        foreach (var card in Cards) card.Dispose();
        if (cancellation is not null) _ = CancelCardScopeAsync(cancellation);
    }

    private static async Task CancelCardScopeAsync(CancellationTokenSource cancellation)
    {
        try { await cancellation.CancelAsync(); }
        catch (Exception) { /* Image discovery must not block navigation. */ }
        finally { cancellation.Dispose(); }
    }
}
