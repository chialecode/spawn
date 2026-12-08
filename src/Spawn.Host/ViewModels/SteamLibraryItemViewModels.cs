using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using Spawn.Contracts;
using Spawn.Host.Helpers;

namespace Spawn.Host.ViewModels;

/// <summary>
/// Display model for an auto-detected local Steam library folder in Settings.
/// </summary>
public sealed class DiscoveredSteamLibraryViewModel
{
    public SteamLibraryFolderInfo Info { get; }

    public string LibraryRootPath => Info.LibraryRootPath;
    public string DisplayPath => Info.CommonPath;
    public string? Label => Info.Label;
    public bool IsAccessible => Info.IsAccessible;
    public string StatusKind => Info.IsAccessible ? (Info.NewGameCount > 0 ? "HasNew" : "Synced") : "Offline";

    public string StatusBadgeText
    {
        get
        {
            if (!Info.IsAccessible)
            {
                return "硬盘未连接";
            }

            if (Info.TotalDiscoveredGames == 0)
            {
                return "暂无游戏";
            }

            return Info.NewGameCount > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{Info.NewGameCount} 款未导入")
                : string.Create(CultureInfo.InvariantCulture, $"已同步 {Info.TotalDiscoveredGames} 款");
        }
    }

    public string SummaryText
    {
        get
        {
            if (!Info.IsAccessible)
            {
                return "找不到这个 Steam 库文件夹，可能所在硬盘未连接";
            }

            if (Info.TotalDiscoveredGames == 0)
            {
                return "此 Steam 库当前没有已安装的游戏";
            }

            string labelPrefix = !string.IsNullOrWhiteSpace(Info.Label) ? $"{Info.Label} · " : string.Empty;
            if (Info.NewGameCount > 0)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{labelPrefix}共检测到 {Info.TotalDiscoveredGames} 款已安装游戏，其中 {Info.NewGameCount} 款未导入");
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"{labelPrefix}共 {Info.TotalDiscoveredGames} 款游戏，均已在游戏库中");
        }
    }

    public string TechnicalDetailText => Info.SkippedNonGameCount > 0
        ? string.Create(
            CultureInfo.InvariantCulture,
            $"清单目录：{Info.SteamAppsPath} · 已跳过 {Info.SkippedNonGameCount} 项运行库/工具")
        : $"清单目录：{Info.SteamAppsPath}";

    public DiscoveredSteamLibraryViewModel(SteamLibraryFolderInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        Info = info;
    }
}

/// <summary>
/// Selectable display model for an auto-detected installed Steam game in Settings.
/// </summary>
public sealed partial class DiscoveredSteamGameViewModel : ObservableObject
{
    private readonly Action? _onSelectionChanged;

    public SteamDiscoveredGame Game { get; }

    [ObservableProperty]
    private bool _isSelected;

    public int AppId => Game.AppId;
    public string Title => Game.Title;
    public SteamDiscoveredGameStatus Status => Game.Status;
    public bool CanSelect => Game.IsImportable;

    public string StatusKind => Game.Status switch
    {
        SteamDiscoveredGameStatus.NewGame => "New",
        SteamDiscoveredGameStatus.PreviouslyRemoved => "Removed",
        _ => "Imported",
    };

    public string StatusLabel => Game.Status switch
    {
        SteamDiscoveredGameStatus.NewGame => "未导入",
        SteamDiscoveredGameStatus.PreviouslyRemoved => "曾移除",
        SteamDiscoveredGameStatus.AlreadyImported => "已在库中",
        SteamDiscoveredGameStatus.AlreadyImportedByAppId => "已有同款",
        _ => "已在库中",
    };

    public string SubtitleText
    {
        get
        {
            if (Game.Status == SteamDiscoveredGameStatus.AlreadyImportedByAppId
                && !string.IsNullOrWhiteSpace(Game.ExistingGameTitle))
            {
                return $"游戏库已有《{Game.ExistingGameTitle}》";
            }

            if (Game.Status == SteamDiscoveredGameStatus.PreviouslyRemoved)
            {
                return "之前从游戏库移除过，勾选后可重新导入";
            }

            string? driveRoot = TryGetShortDriveTag(Game.LibraryRootPath);
            string? sizeText = Game.SizeOnDiskBytes is > 0
                ? UiFormatters.FormatByteSize(Game.SizeOnDiskBytes.Value)
                : null;

            if (!string.IsNullOrWhiteSpace(driveRoot) && !string.IsNullOrWhiteSpace(sizeText))
            {
                return $"{driveRoot} · {sizeText}";
            }

            return !string.IsNullOrWhiteSpace(driveRoot)
                ? driveRoot!
                : (!string.IsNullOrWhiteSpace(sizeText) ? sizeText! : Game.LibraryRootPath);
        }
    }

    public string TechnicalDetailText => string.Create(
        CultureInfo.InvariantCulture,
        $"AppID {Game.AppId} · {Game.ExecutableRelPath}");

    public DiscoveredSteamGameViewModel(
        SteamDiscoveredGame game,
        bool initiallySelected,
        Action? onSelectionChanged = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        Game = game;
        _isSelected = game.IsImportable && initiallySelected;
        _onSelectionChanged = onSelectionChanged;
    }

    partial void OnIsSelectedChanged(bool value)
    {
        if (value && !CanSelect)
        {
            IsSelected = false;
            return;
        }

        _onSelectionChanged?.Invoke();
    }

    private static string? TryGetShortDriveTag(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            string? root = Path.GetPathRoot(path);
            return string.IsNullOrWhiteSpace(root) ? null : root.TrimEnd('\\', '/');
        }
        catch
        {
            return null;
        }
    }
}
