using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Spawn.Contracts;

namespace Spawn.Host.ViewModels;

public sealed partial class MainWindowViewModel
{
    private HashSet<int> _dismissedSteamNewAppIds = [];

    public Task SteamLibraryAutoDetectTask { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUnimportedSteamGamesBanner))]
    [NotifyPropertyChangedFor(nameof(ShowLibraryEmptySteamGamesHint))]
    private int _unimportedSteamGamesCount;

    [ObservableProperty]
    private string _unimportedSteamGamesHintText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUnimportedSteamGamesBanner))]
    private bool _isSteamGamesBannerDismissed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUnimportedSteamGamesBanner))]
    [NotifyPropertyChangedFor(nameof(ShowLibraryEmptySteamGamesHint))]
    [NotifyPropertyChangedFor(nameof(IsAnyBusyWorking))]
    private bool _isSteamLibraryImportBusy;

    public bool ShowUnimportedSteamGamesBanner =>
        ActiveSection == PrimaryNavSection.Library
        && AllGames.Count > 0
        && UnimportedSteamGamesCount > 0
        && !IsSteamGamesBannerDismissed
        && !IsSteamLibraryImportBusy;

    public bool ShowLibraryEmptySteamGamesHint =>
        UnimportedSteamGamesCount > 0
        && !IsSteamLibraryImportBusy;

    internal Task TriggerSteamLibraryAutoDetectionAsync(
        bool allowAutoImportOnStartup,
        CancellationToken cancellationToken = default)
    {
        Task task = RunSteamLibraryAutoDetectionCoreAsync(allowAutoImportOnStartup, cancellationToken);
        SteamLibraryAutoDetectTask = task;
        return task;
    }

    private async Task RunSteamLibraryAutoDetectionCoreAsync(
        bool allowAutoImportOnStartup,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        try
        {
            SteamLibraryDiscoveryResult? result = await Settings
                .RefreshSteamLibraryDiscoveryCoreAsync(emitFeedback: false, cancellationToken)
                .ConfigureAwait(true);

            if (result is null || Volatile.Read(ref _isDisposed) != 0)
            {
                return;
            }

            if (allowAutoImportOnStartup && Settings.SteamAutoImportOnStartup && result.NewGameCount > 0)
            {
                _ = await ImportSteamGamesCoreAsync(
                        selectedAppIds: null,
                        isAutoStartupImport: true,
                        cancellationToken)
                    .ConfigureAwait(true);
            }

            await RepairIncompleteLibraryArtworkCoreAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Cancelled during shutdown or superseded by a newer scan.
        }
        catch
        {
            // Best-effort background Steam library detection must never disrupt startup.
        }
    }

    private async Task RepairIncompleteLibraryArtworkCoreAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        try
        {
            IReadOnlyList<GameRecord> repaired = await Task.Run(
                    () => _libraryService.RepairIncompleteArtworkAsync(cancellationToken),
                    cancellationToken)
                .ConfigureAwait(true);

            if (repaired.Count == 0 || Volatile.Read(ref _isDisposed) != 0)
            {
                return;
            }

            var byId = new Dictionary<string, GameRecord>(repaired.Count, StringComparer.OrdinalIgnoreCase);
            foreach (GameRecord record in repaired)
            {
                byId[record.GameId] = record;
            }

            foreach (GameListItemViewModel item in AllGames)
            {
                if (byId.TryGetValue(item.GameId, out GameRecord? updated))
                {
                    item.UpdateRecord(updated);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled during shutdown.
        }
        catch
        {
            // Best-effort background artwork repair must never disrupt startup or refresh.
        }
    }

    private void ApplySteamLibraryDiscoverySummary(SteamLibraryDiscoveryResult result)
    {
        var newGames = result.Games
            .Where(static g => g.Status == SteamDiscoveredGameStatus.NewGame)
            .ToList();

        if (newGames.Count == 0)
        {
            UnimportedSteamGamesCount = 0;
            UnimportedSteamGamesHintText = string.Empty;
            IsSteamGamesBannerDismissed = false;
            _dismissedSteamNewAppIds.Clear();
            return;
        }

        // If brand-new Steam AppIds appeared since user dismissed the banner, surface the prompt again.
        if (IsSteamGamesBannerDismissed && newGames.Any(g => !_dismissedSteamNewAppIds.Contains(g.AppId)))
        {
            IsSteamGamesBannerDismissed = false;
        }

        string sample = string.Join("、", newGames.Take(3).Select(static g => g.Title));
        string suffix = newGames.Count > 3 ? " 等" : string.Empty;

        UnimportedSteamGamesCount = newGames.Count;
        UnimportedSteamGamesHintText = string.Create(
            CultureInfo.InvariantCulture,
            $"检测到 Steam 游戏库有 {newGames.Count} 款未导入游戏（{sample}{suffix}）");
    }

    [RelayCommand]
    public async Task ImportAllDetectedSteamGamesAsync()
    {
        if (IsBusyWorking || IsSteamLibraryImportBusy)
        {
            return;
        }

        _ = await ImportSteamGamesCoreAsync(selectedAppIds: null, isAutoStartupImport: false).ConfigureAwait(true);
    }

    [RelayCommand]
    private void DismissSteamGamesBanner()
    {
        SteamLibraryDiscoveryResult? latest = Settings.LastSteamLibraryDiscovery;
        if (latest is not null)
        {
            _dismissedSteamNewAppIds = latest.Games
                .Where(static g => g.Status == SteamDiscoveredGameStatus.NewGame)
                .Select(static g => g.AppId)
                .ToHashSet();
        }

        IsSteamGamesBannerDismissed = true;
    }

    [RelayCommand]
    private void OpenSteamLibrarySettings()
    {
        ActiveSection = PrimaryNavSection.Settings;
        Settings.SelectedCategory = SettingsCategory.GeneralAndLibrary;
        _ = Settings.RefreshSteamLibraryDiscoveryCoreAsync(emitFeedback: false);
    }

    private Task<SteamLibraryImportResult?> HandleSettingsImportSteamGamesAsync(IReadOnlyList<int> selectedAppIds) =>
        ImportSteamGamesCoreAsync(selectedAppIds, isAutoStartupImport: false);

    private async Task<SteamLibraryImportResult?> ImportSteamGamesCoreAsync(
        IReadOnlyCollection<int>? selectedAppIds,
        bool isAutoStartupImport,
        CancellationToken cancellationToken = default)
    {
        if (IsSteamLibraryImportBusy || Volatile.Read(ref _isDisposed) != 0)
        {
            return null;
        }

        int selectionVersionAtStart = Volatile.Read(ref _userSelectionVersion);
        IsSteamLibraryImportBusy = true;
        Interlocked.Increment(ref _activeLibraryScanCount);
        try
        {
            SteamLibraryImportResult importResult = await Task.Run(
                    () => _libraryService.ImportSteamGamesAsync(selectedAppIds, cancellationToken),
                    cancellationToken)
                .ConfigureAwait(true);

            string? firstId = importResult.ImportedGames.Count > 0 ? importResult.ImportedGames[0].GameId : null;
            await EnqueueLibraryReloadAsync(
                LibraryReloadRequest.PreserveOrFallback(firstId, selectionVersionAtStart),
                cancellationToken).ConfigureAwait(true);

            // Re-run discovery so imported items flip to AlreadyImported and banners update immediately.
            _ = await Settings.RefreshSteamLibraryDiscoveryCoreAsync(emitFeedback: false, cancellationToken)
                .ConfigureAwait(true);

            if (importResult.AddedCount > 0)
            {
                string prefix = isAutoStartupImport ? "已自动导入" : "已导入";
                string failedSuffix = importResult.FailedCount > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"（{importResult.FailedCount} 款未能识别主程序）")
                    : string.Empty;
                ShowStatusBanner(
                    string.Create(CultureInfo.InvariantCulture, $"{prefix} {importResult.AddedCount} 款 Steam 游戏{failedSuffix}"),
                    isError: false);
            }
            else if (!isAutoStartupImport)
            {
                ShowStatusBanner(
                    importResult.FailedCount > 0
                        ? "未成功导入所选 Steam 游戏，请确认游戏文件完整"
                        : "所选 Steam 游戏已在游戏库中，无需重复导入",
                    isError: importResult.FailedCount > 0);
            }

            return importResult;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            if (!isAutoStartupImport)
            {
                ShowStatusBanner($"导入 Steam 游戏失败：{ex.Message}", isError: true);
            }

            return null;
        }
        finally
        {
            Interlocked.Decrement(ref _activeLibraryScanCount);
            IsSteamLibraryImportBusy = false;
        }
    }

    private void NotifySteamLibraryBannerFlags()
    {
        OnPropertyChanged(nameof(ShowUnimportedSteamGamesBanner));
        OnPropertyChanged(nameof(ShowLibraryEmptySteamGamesHint));
    }
}
