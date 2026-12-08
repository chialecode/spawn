using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Spawn.Contracts;

namespace Spawn.Host.ViewModels;

public sealed partial class SettingsViewModel
{
    private IGameLibraryService? _libraryService;
    private int _steamLibraryRefreshVersion;

    public event Func<IReadOnlyList<int>, Task<SteamLibraryImportResult?>>? ImportSteamGamesRequested;
    public event Action<SteamLibraryDiscoveryResult>? SteamLibraryDiscoveryUpdated;

    public ObservableCollection<DiscoveredSteamLibraryViewModel> DiscoveredSteamLibraries { get; } = [];
    public ObservableCollection<DiscoveredSteamGameViewModel> DiscoveredSteamGames { get; } = [];

    public SteamLibraryDiscoveryResult? LastSteamLibraryDiscovery { get; private set; }

    [ObservableProperty]
    private bool _steamAutoImportOnStartup;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRefreshSteamLibrary))]
    [NotifyPropertyChangedFor(nameof(CanImportSelectedSteamGames))]
    [NotifyPropertyChangedFor(nameof(CanSelectAllSteamGames))]
    private bool _isDiscoveringSteamLibrary;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRefreshSteamLibrary))]
    [NotifyPropertyChangedFor(nameof(CanImportSelectedSteamGames))]
    [NotifyPropertyChangedFor(nameof(CanSelectAllSteamGames))]
    private bool _isImportingSteamGames;

    [ObservableProperty]
    private bool _isSteamLibraryDetected;

    [ObservableProperty]
    private string _steamLibraryStatusBadgeText = "未检测到";

    [ObservableProperty]
    private string _steamLibraryStatusKind = "NotFound";

    [ObservableProperty]
    private string _steamLibrarySummaryText = "自动读取本机 Steam 游戏库，不会修改任何 Steam 文件";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSteamLibraryTechnicalSummary))]
    private string _steamLibraryTechnicalSummaryText = string.Empty;

    public bool HasDiscoveredSteamLibraries => DiscoveredSteamLibraries.Count > 0;
    public bool HasDiscoveredSteamGames => DiscoveredSteamGames.Count > 0;
    public bool HasSteamLibraryTechnicalSummary => !string.IsNullOrWhiteSpace(SteamLibraryTechnicalSummaryText);
    public bool CanRefreshSteamLibrary => !IsDiscoveringSteamLibrary && !IsImportingSteamGames;
    public int ImportableSteamGameCount => DiscoveredSteamGames.Count(static g => g.CanSelect);
    public int SelectedSteamGameCount => DiscoveredSteamGames.Count(static g => g.CanSelect && g.IsSelected);
    public bool HasImportableSteamGames => ImportableSteamGameCount > 0;
    public bool CanImportSelectedSteamGames => !IsImportingSteamGames && SelectedSteamGameCount > 0;
    public bool CanSelectAllSteamGames => !IsImportingSteamGames && ImportableSteamGameCount > 0;
    public bool CanClearSelectedSteamGames => !IsImportingSteamGames && SelectedSteamGameCount > 0;

    public string ImportSelectedSteamGamesButtonText => SelectedSteamGameCount > 0
        ? string.Create(CultureInfo.InvariantCulture, $"导入所选 ({SelectedSteamGameCount})")
        : "导入所选";

    public void AttachLibraryServiceIfMissing(IGameLibraryService libraryService)
    {
        ArgumentNullException.ThrowIfNull(libraryService);
        _libraryService ??= libraryService;
    }

    internal async Task InitializeSteamLibrarySettingsAsync(CancellationToken cancellationToken)
    {
        SteamAutoImportOnStartup = await _db.GetSteamAutoImportOnStartupAsync(cancellationToken).ConfigureAwait(true);
    }

    partial void OnSteamAutoImportOnStartupChanged(bool value)
    {
        if (_suppressAutoSave)
        {
            return;
        }

        _ = _db.SetSteamAutoImportOnStartupAsync(value);
        EmitStatusFeedback(
            value
                ? "已开启：启动 SPAWN 时自动导入新安装的 Steam 游戏"
                : "已关闭启动时自动导入，仍会在发现新游戏时提示",
            isError: false);
    }

    public void ApplySteamLibraryDiscovery(SteamLibraryDiscoveryResult result, bool emitFeedback = false)
    {
        ArgumentNullException.ThrowIfNull(result);

        LastSteamLibraryDiscovery = result;
        IsSteamLibraryDetected = result.IsSteamDetected && result.LibraryFolders.Count > 0;

        DiscoveredSteamLibraries.Clear();
        foreach (SteamLibraryFolderInfo folder in result.LibraryFolders)
        {
            DiscoveredSteamLibraries.Add(new DiscoveredSteamLibraryViewModel(folder));
        }

        var previousSelections = new Dictionary<int, (SteamDiscoveredGameStatus Status, bool IsSelected)>(DiscoveredSteamGames.Count);
        foreach (DiscoveredSteamGameViewModel existingItem in DiscoveredSteamGames)
        {
            previousSelections[existingItem.AppId] = (existingItem.Status, existingItem.IsSelected);
        }

        DiscoveredSteamGames.Clear();
        foreach (SteamDiscoveredGame game in result.Games)
        {
            bool preselect = previousSelections.TryGetValue(game.AppId, out var prev) && prev.Status == game.Status && game.IsImportable
                ? prev.IsSelected
                : game.Status == SteamDiscoveredGameStatus.NewGame;
            DiscoveredSteamGames.Add(new DiscoveredSteamGameViewModel(
                game,
                initiallySelected: preselect,
                onSelectionChanged: NotifySteamGameSelectionChanged));
        }

        if (!result.IsSteamDetected || result.LibraryFolders.Count == 0)
        {
            SteamLibraryStatusKind = "NotFound";
            SteamLibraryStatusBadgeText = "未检测到";
            SteamLibrarySummaryText = result.WarningMessage
                ?? "未检测到本机 Steam 游戏库，如果 Steam 装在其他位置可在下方手动指定";
            SteamLibraryTechnicalSummaryText = string.Empty;
        }
        else if (result.Games.Count == 0)
        {
            SteamLibraryStatusKind = "Empty";
            SteamLibraryStatusBadgeText = string.Create(CultureInfo.InvariantCulture, $"已发现 {result.AccessibleLibraryCount} 个库");
            SteamLibrarySummaryText = result.OfflineLibraryCount > 0
                ? string.Create(CultureInfo.InvariantCulture, $"检测到 {result.LibraryFolders.Count} 个 Steam 库（{result.OfflineLibraryCount} 个硬盘未连接），暂未发现已安装的游戏")
                : "已检测到 Steam 游戏库，当前没有已安装的游戏";
            SteamLibraryTechnicalSummaryText = BuildSteamLibraryTechnicalSummary(result);
        }
        else
        {
            SteamLibraryStatusKind = "Found";
            SteamLibraryStatusBadgeText = result.NewGameCount > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{result.NewGameCount} 款未导入")
                : string.Create(CultureInfo.InvariantCulture, $"已同步 {result.Games.Count} 款");

            if (result.NewGameCount > 0)
            {
                SteamLibrarySummaryText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"在 {result.AccessibleLibraryCount} 个 Steam 库中发现 {result.Games.Count} 款游戏，其中 {result.NewGameCount} 款尚未导入");
            }
            else if (result.PreviouslyRemovedCount > 0)
            {
                SteamLibrarySummaryText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"已检测到 {result.Games.Count} 款 Steam 游戏，其余均已在游戏库中（{result.PreviouslyRemovedCount} 款曾移除，可手动勾选重新导入）");
            }
            else
            {
                SteamLibrarySummaryText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"已检测到 {result.Games.Count} 款 Steam 游戏，已全部同步到游戏库");
            }

            SteamLibraryTechnicalSummaryText = BuildSteamLibraryTechnicalSummary(result);
        }

        OnPropertyChanged(nameof(HasDiscoveredSteamLibraries));
        OnPropertyChanged(nameof(HasDiscoveredSteamGames));
        NotifySteamGameSelectionChanged();

        SteamLibraryDiscoveryUpdated?.Invoke(result);

        if (emitFeedback)
        {
            EmitStatusFeedback(SteamLibrarySummaryText, isError: !result.IsSteamDetected);
        }
    }

    [RelayCommand]
    public Task RefreshSteamLibraryDiscoveryAsync() => RefreshSteamLibraryDiscoveryCoreAsync(emitFeedback: true);

    internal async Task<SteamLibraryDiscoveryResult?> RefreshSteamLibraryDiscoveryCoreAsync(
        bool emitFeedback,
        CancellationToken cancellationToken = default)
    {
        if (_libraryService is null || Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        int version = Interlocked.Increment(ref _steamLibraryRefreshVersion);
        IsDiscoveringSteamLibrary = true;
        try
        {
            SteamLibraryDiscoveryResult result = await Task.Run(
                    () => _libraryService.DiscoverSteamLibraryAsync(cancellationToken),
                    cancellationToken)
                .ConfigureAwait(true);

            if (version != Volatile.Read(ref _steamLibraryRefreshVersion) || Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            ApplySteamLibraryDiscovery(result, emitFeedback);
            return result;
        }
        catch (OperationCanceledException)
        {
            // Cancelled during refresh or shutdown.
            return null;
        }
        catch (Exception ex)
        {
            if (emitFeedback)
            {
                EmitStatusFeedback($"检测 Steam 游戏库失败：{ex.Message}", isError: true);
            }

            return null;
        }
        finally
        {
            if (version == Volatile.Read(ref _steamLibraryRefreshVersion))
            {
                IsDiscoveringSteamLibrary = false;
            }
        }
    }

    [RelayCommand]
    private void SelectAllImportableSteamGames()
    {
        foreach (DiscoveredSteamGameViewModel item in DiscoveredSteamGames)
        {
            if (item.CanSelect)
            {
                item.IsSelected = true;
            }
        }

        NotifySteamGameSelectionChanged();
    }

    [RelayCommand]
    private void ClearSelectedSteamGames()
    {
        foreach (DiscoveredSteamGameViewModel item in DiscoveredSteamGames)
        {
            if (item.IsSelected)
            {
                item.IsSelected = false;
            }
        }

        NotifySteamGameSelectionChanged();
    }

    [RelayCommand]
    public async Task ImportSelectedSteamGamesAsync()
    {
        if (IsImportingSteamGames)
        {
            return;
        }

        List<int> selectedIds = DiscoveredSteamGames
            .Where(static g => g.CanSelect && g.IsSelected)
            .Select(static g => g.AppId)
            .Distinct()
            .ToList();

        if (selectedIds.Count == 0)
        {
            EmitStatusFeedback("请先勾选要导入的 Steam 游戏", isError: false);
            return;
        }

        IsImportingSteamGames = true;
        try
        {
            if (ImportSteamGamesRequested is not null)
            {
                _ = await ImportSteamGamesRequested(selectedIds).ConfigureAwait(true);
            }
            else if (_libraryService is not null)
            {
                SteamLibraryImportResult importResult = await _libraryService.ImportSteamGamesAsync(selectedIds).ConfigureAwait(true);
                if (importResult.AddedCount > 0)
                {
                    EmitStatusFeedback(
                        string.Create(CultureInfo.InvariantCulture, $"已导入 {importResult.AddedCount} 款 Steam 游戏"),
                        isError: false);
                }
                else
                {
                    EmitStatusFeedback("所选游戏已在游戏库中，无需重复导入", isError: false);
                }

                await RefreshSteamLibraryDiscoveryCoreAsync(emitFeedback: false).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            EmitStatusFeedback($"导入 Steam 游戏失败：{ex.Message}", isError: true);
        }
        finally
        {
            IsImportingSteamGames = false;
        }
    }

    private void NotifySteamGameSelectionChanged()
    {
        OnPropertyChanged(nameof(ImportableSteamGameCount));
        OnPropertyChanged(nameof(SelectedSteamGameCount));
        OnPropertyChanged(nameof(HasImportableSteamGames));
        OnPropertyChanged(nameof(CanImportSelectedSteamGames));
        OnPropertyChanged(nameof(CanSelectAllSteamGames));
        OnPropertyChanged(nameof(CanClearSelectedSteamGames));
        OnPropertyChanged(nameof(ImportSelectedSteamGamesButtonText));
    }

    private static string BuildSteamLibraryTechnicalSummary(SteamLibraryDiscoveryResult result)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(result.SteamInstallDirectory))
        {
            parts.Add($"Steam 根目录：{result.SteamInstallDirectory}");
        }

        if (result.SkippedNonGameCount > 0)
        {
            parts.Add($"已过滤 {result.SkippedNonGameCount} 项运行库/工具");
        }

        if (result.SkippedNotInstalledCount > 0)
        {
            parts.Add($"已跳过 {result.SkippedNotInstalledCount} 项未安装完成条目");
        }

        if (result.SkippedNoExecutableCount > 0)
        {
            parts.Add($"已跳过 {result.SkippedNoExecutableCount} 项无可执行文件条目");
        }

        return string.Join(" · ", parts);
    }
}
