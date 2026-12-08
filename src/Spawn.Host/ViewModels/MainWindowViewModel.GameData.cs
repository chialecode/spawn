using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.Input;
using Spawn.Contracts;
using Spawn.Host.Helpers;

namespace Spawn.Host.ViewModels;

public sealed partial class MainWindowViewModel
{
    public int ExistingCleanableEntryCount => AllGameDataItems.Count(i => i.Exists && i.IsSafeToClean);

    public bool HasExistingCleanableGameData => ExistingCleanableEntryCount > 0 || ResetSpawnStateOnClean;

    public string OneClickCleanAllButtonText => ExistingCleanableEntryCount > 0
        ? string.Create(CultureInfo.InvariantCulture, $"一键清理全部 ({ExistingCleanableEntryCount})")
        : "一键清理全部";

    /// <summary>
    /// True when the user manually adjusted checkboxes so the selected cleanable items differ from "all existing safe items"
    /// (exposing a secondary "清理选中" button alongside the single primary "一键清理全部" button).
    /// </summary>
    public bool HasCustomGameDataSelection
    {
        get
        {
            int selectedExisting = AllGameDataItems.Count(i => i.IsSelected && i.IsSafeToClean && i.Exists);
            int totalExisting = ExistingCleanableEntryCount;
            if (selectedExisting > 0 && selectedExisting < totalExisting)
            {
                return true;
            }

            return selectedExisting == 0 && SelectedCleanableEntryCount > 0;
        }
    }

    partial void OnResetSpawnStateOnCleanChanged(bool value)
    {
        NotifyGameDataSelectionChanged();
    }

    /// <summary>
    /// One-click clean all existing safe detected data for the currently selected game from the Game Data toolbar
    /// (honors the toolbar's <see cref="ResetSpawnStateOnClean"/> toggle).
    /// </summary>
    [RelayCommand]
    private Task OneClickCleanGameDataAsync() =>
        SelectedGame is null
            ? Task.CompletedTask
            : ExecuteOneClickCleanCoreAsync(SelectedGame, includeResetSpawnState: ResetSpawnStateOnClean);

    /// <summary>
    /// One-click clean all existing safe detected data for the currently selected game from the game header <c>⋯</c> menu
    /// (uses safe default <c>ResetSpawnAchievementsAndPlaytime = false</c> to avoid unintentionally wiping playtime).
    /// </summary>
    [RelayCommand]
    private Task OneClickCleanSelectedGameFromMenuAsync() =>
        SelectedGame is null
            ? Task.CompletedTask
            : ExecuteOneClickCleanCoreAsync(SelectedGame, includeResetSpawnState: false);

    /// <summary>
    /// One-click clean all existing safe detected data for a specific game from the library sidebar context menu
    /// (uses safe default <c>ResetSpawnAchievementsAndPlaytime = false</c>).
    /// </summary>
    [RelayCommand]
    private Task OneClickCleanSpecificGameDataAsync(GameListItemViewModel? game) =>
        game is null
            ? Task.CompletedTask
            : ExecuteOneClickCleanCoreAsync(game, includeResetSpawnState: false);

    private async Task ExecuteOneClickCleanCoreAsync(GameListItemViewModel game, bool includeResetSpawnState)
    {
        if (IsBusyWorking || IsInspectingGameData)
        {
            return;
        }

        if (game.IsRunning)
        {
            ShowStatusBanner($"《{game.Title}》正在运行中，请先退出游戏后再清理数据", isError: true);
            return;
        }

        IReadOnlyList<GameDataEntryDto> discovered;
        IsInspectingGameData = true;
        try
        {
            discovered = await _gameDataService.InspectGameDataAsync(game.GameId, refreshOnlineRules: false).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ShowStatusBanner($"检查《{game.Title}》游戏数据失败：{ex.Message}", isError: true);
            return;
        }
        finally
        {
            IsInspectingGameData = false;
            OnPropertyChanged(nameof(HasGameDataGroups));
            OnPropertyChanged(nameof(ShowGameDataEmptyState));
        }

        var existingCleanable = discovered
            .Where(e => e.Exists && e.IsSafeToClean)
            .ToList();
        int protectedExistingCount = discovered.Count(e => e.Exists && !e.IsSafeToClean);

        if (existingCleanable.Count == 0 && !includeResetSpawnState)
        {
            if (SelectedGame?.GameId == game.GameId && SelectedGameSubTab == GameDetailSubTab.GameData)
            {
                await LoadGameDataForSelectedAsync(refreshOnline: false).ConfigureAwait(true);
            }

            string emptyMsg = protectedExistingCount > 0
                ? $"《{game.Title}》的 {protectedExistingCount} 处受保护或共享路径已自动跳过，没有可清理的本地数据"
                : $"未发现《{game.Title}》已生成的本地游戏数据，无需清理";
            ShowStatusBanner(emptyMsg, isError: false);
            return;
        }

        ShellConfirmPrompt prompt = BuildGameDataCleanConfirmPrompt(
            game.Title,
            existingCleanable,
            includeResetSpawnState,
            protectedExistingCount,
            isOneClickAll: true);

        if (!ConfirmAction(prompt))
        {
            return;
        }

        IsBusyWorking = true;
        try
        {
            var req = new GameDataCleanRequest
            {
                GameId = game.GameId,
                EntryIds = existingCleanable.Select(e => e.EntryId).ToList(),
                ResetSpawnAchievementsAndPlaytime = includeResetSpawnState,
                CreateUndoBackup = true,
            };

            GameDataCleanResult result = await _gameDataService.CleanGameDataAsync(req).ConfigureAwait(true);
            if (result.Succeeded && includeResetSpawnState && !result.SpawnStateReset)
            {
                await _achievementService.ResetGameAchievementStateAsync(game.GameId).ConfigureAwait(true);
            }

            await EnqueueLibraryReloadAsync(
                LibraryReloadRequest.PreserveCurrent(dirtyAchievementGameId: game.GameId)).ConfigureAwait(true);

            if (SelectedGame?.GameId == game.GameId)
            {
                if (SelectedGameSubTab == GameDetailSubTab.GameData)
                {
                    await LoadGameDataForSelectedAsync(refreshOnline: false).ConfigureAwait(true);
                }
                else
                {
                    LatestUndoSnapshot = await _gameDataService.GetLatestUndoSnapshotAsync(game.GameId).ConfigureAwait(true);
                }
            }

            if (result.Succeeded && result.UndoSnapshot is not null)
            {
                string cleanedGameId = game.GameId;
                string cleanedGameTitle = game.Title;
                ShowStatusBanner(
                    message: result.Message,
                    isError: false,
                    autoDismiss: false,
                    actionLabel: "撤销上次清理",
                    actionCallback: () => RestoreLastCleanupForGameAsync(cleanedGameId, cleanedGameTitle),
                    actionToolTip: $"恢复刚才清理的《{cleanedGameTitle}》游戏数据");
            }
            else
            {
                ShowStatusBanner(result.Message, isError: !result.Succeeded);
            }
        }
        catch (Exception ex)
        {
            ShowStatusBanner($"一键清理游戏数据失败：{ex.Message}", isError: true);
        }
        finally
        {
            IsBusyWorking = false;
        }
    }

    private async Task RestoreLastCleanupForGameAsync(string gameId, string gameTitle)
    {
        if (IsBusyWorking)
        {
            return;
        }

        GameListItemViewModel? targetGame = AllGames.FirstOrDefault(
            g => string.Equals(g.GameId, gameId, StringComparison.OrdinalIgnoreCase));
        if (targetGame is { IsRunning: true })
        {
            ShowStatusBanner($"《{gameTitle}》正在运行中，请先停止游戏后再恢复备份", isError: true);
            return;
        }

        IsBusyWorking = true;
        try
        {
            GameDataCleanResult result = await _gameDataService.RestoreLastCleanupAsync(gameId).ConfigureAwait(true);
            await EnqueueLibraryReloadAsync(
                LibraryReloadRequest.PreserveCurrent(dirtyAchievementGameId: gameId)).ConfigureAwait(true);

            if (SelectedGame?.GameId == gameId)
            {
                if (SelectedGameSubTab == GameDetailSubTab.GameData)
                {
                    await LoadGameDataForSelectedAsync(refreshOnline: false).ConfigureAwait(true);
                }
                else
                {
                    LatestUndoSnapshot = await _gameDataService.GetLatestUndoSnapshotAsync(gameId).ConfigureAwait(true);
                }
            }

            ShowStatusBanner(result.Message, isError: !result.Succeeded);
        }
        catch (Exception ex)
        {
            ShowStatusBanner($"恢复上次清理失败：{ex.Message}", isError: true);
        }
        finally
        {
            IsBusyWorking = false;
        }
    }

    internal static ShellConfirmPrompt BuildGameDataCleanConfirmPrompt(
        string gameTitle,
        IReadOnlyList<GameDataEntryDto> targets,
        bool resetSpawnState,
        int protectedSkippedCount,
        bool isOneClickAll)
    {
        var existingFileTargets = targets.Where(e => !e.IsRegistryEntry && e.Exists).ToList();
        var existingRegistryTargets = targets.Where(e => e.IsRegistryEntry && e.Exists).ToList();

        int existingFileCount = existingFileTargets.Sum(e => e.FileCount);
        int emptyDirCount = existingFileTargets.Count(e => e.FileCount == 0);
        int existingFileLocationCount = existingFileTargets.Count;
        long totalBytes = existingFileTargets.Sum(e => e.TotalBytes);
        int existingRegistryCount = existingRegistryTargets.Count;

        var sb = new StringBuilder();
        if (isOneClickAll)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"即将一键清理《{gameTitle}》检测到的全部 {targets.Count} 项本地数据："));
        }
        else
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"即将清理《{gameTitle}》选中的 {targets.Count} 项数据路径："));
        }

        if (emptyDirCount > 0 && existingFileCount == 0)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"• 实际已存在文件：0 个（含 {emptyDirCount} 个空文件夹，共 0 B）"));
        }
        else if (emptyDirCount > 0)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"• 实际已存在文件：{existingFileCount} 个（分布在 {existingFileLocationCount} 处目录/文件，含 {emptyDirCount} 个空文件夹，共 {UiFormatters.FormatByteSize(totalBytes)}）"));
        }
        else
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"• 实际已存在文件：{existingFileCount} 个（分布在 {existingFileLocationCount} 处目录/文件，共 {UiFormatters.FormatByteSize(totalBytes)}）"));
        }
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"• 实际已存在注册表项：{existingRegistryCount} 项"));

        // Category breakdown when entries span multiple categories.
        var categorySummaries = new List<string>(4);
        foreach (GameDataCategory cat in new[]
        {
            GameDataCategory.SaveData,
            GameDataCategory.AchievementData,
            GameDataCategory.ConfigAndLogs,
            GameDataCategory.RegistryData,
        })
        {
            int count = targets.Count(e => e.Category == cat && e.Exists);
            if (count > 0)
            {
                categorySummaries.Add($"{UiFormatters.FormatGameDataCategoryTitle(cat)} {count} 处");
            }
        }

        if (categorySummaries.Count > 0)
        {
            sb.AppendLine($"• 包含类别：{string.Join(" · ", categorySummaries)}");
        }

        if (protectedSkippedCount > 0)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"• 为安全起见已跳过：{protectedSkippedCount} 处共享或受保护路径"));
        }

        sb.AppendLine(resetSpawnState
            ? "• 同时重置 SPAWN 记录：是（将清空该游戏在 SPAWN 中的成就解锁记录与游玩时长）"
            : "• 同时重置 SPAWN 记录：否（保留成就进度与游玩时长）");

        var existingPreviewTargets = targets.Where(e => e.Exists).ToList();
        if (existingPreviewTargets.Count > 0)
        {
            const int MaxPreviewItems = 6;
            sb.AppendLine();
            sb.AppendLine("将清理以下位置：");
            foreach (GameDataEntryDto entry in existingPreviewTargets.Take(MaxPreviewItems))
            {
                sb.AppendLine($"  - {entry.PathOrRegistryKey}");
            }

            if (existingPreviewTargets.Count > MaxPreviewItems)
            {
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  … 以及其余 {existingPreviewTargets.Count - MaxPreviewItems} 项"));
            }
        }

        sb.AppendLine();
        sb.Append("游戏安装文件与 SPAWN 存档备份不会被删除。清理前会自动创建可恢复备份，如误清可随时点击「撤销上次清理」。");

        string title = isOneClickAll
            ? $"一键清理《{gameTitle}》的游戏数据？"
            : $"确认清理《{gameTitle}》的游戏数据？";
        string confirmLabel = isOneClickAll ? "一键清理" : "确认清理";

        return new ShellConfirmPrompt(
            Title: title,
            Message: sb.ToString(),
            ConfirmLabel: confirmLabel,
            CancelLabel: "取消",
            IsDanger: true);
    }
}
