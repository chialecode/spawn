using Spawn.Contracts;
using Spawn.Host.Helpers;
using Spawn.Host.ViewModels;
using Spawn.Host.ViewModels.Saves;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// #84 layout simplification: the saves overview answers "are my saves safe?", each saves row shows one
/// player status line, and the game detail header shows playtime once.
/// </summary>
public sealed class LayoutSimplificationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 20, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void SaveSafetySummary_NoGames_ShowsNothing()
    {
        (string headline, string detail, bool warning) = MainWindowViewModel.BuildSaveSafetySummary(0, 0, default, false, Now);

        Assert.Equal(string.Empty, headline);
        Assert.Equal(string.Empty, detail);
        Assert.False(warning);
    }

    [Theory]
    [InlineData(1, "这个游戏还没有备份")]
    [InlineData(3, "3 个游戏都还没有备份")]
    public void SaveSafetySummary_NothingBackedUp_IsWarningWithNextStep(int gameCount, string expectedHeadline)
    {
        (string headline, string detail, bool warning) = MainWindowViewModel.BuildSaveSafetySummary(gameCount, gameCount, default, false, Now);

        Assert.Equal(expectedHeadline, headline);
        Assert.Contains("立即备份", detail, StringComparison.Ordinal);
        Assert.True(warning);
    }

    [Fact]
    public void SaveSafetySummary_SomeGamesWithoutBackup_CountsThemAndSaysWhereBackupsLive()
    {
        (string headline, string detail, bool warning) = MainWindowViewModel.BuildSaveSafetySummary(
            4, 1, Now.AddHours(-3), false, Now);

        Assert.Equal("有 1 个游戏还没有备份", headline);
        Assert.Equal("最近一次备份：3 小时前 · 备份只保存在这台电脑上", detail);
        Assert.True(warning);
    }

    [Theory]
    [InlineData(1, "存档已备份")]
    [InlineData(5, "全部 5 个游戏的存档都已备份")]
    public void SaveSafetySummary_AllBackedUp_IsCalm(int gameCount, string expectedHeadline)
    {
        (string headline, string detail, bool warning) = MainWindowViewModel.BuildSaveSafetySummary(
            gameCount, 0, Now.AddMinutes(-5), true, Now);

        Assert.Equal(expectedHeadline, headline);
        Assert.Equal("最近一次备份：5 分钟前 · 已开启云同步", detail);
        Assert.False(warning);
    }

    [Fact]
    public void SavesOverviewRow_PlayerStatus_ShowsLastBackupAndCloudOnlyWhenConfigured()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        ManagedSaveGameOverviewItemViewModel never = Row(new SaveLibraryGameOverviewDto { GameId = "a", GameTitle = "A" });
        Assert.Equal("还没有备份", never.PlayerStatusText);
        Assert.True(never.HasNeverBackedUp);
        Assert.False(never.IsOnSideRoute);

        DateTimeOffset backedUp = now.AddDays(-2);
        string backedUpText = UiFormatters.FormatRelativeTime(backedUp);
        ManagedSaveGameOverviewItemViewModel localOnly = Row(new SaveLibraryGameOverviewDto
        {
            GameId = "b",
            GameTitle = "B",
            SnapshotCount = 3,
            LastSnapshotAtUtc = backedUp,
        });
        Assert.Equal($"上次备份 {backedUpText}", localOnly.PlayerStatusText);
        Assert.False(localOnly.HasNeverBackedUp);

        ManagedSaveGameOverviewItemViewModel waitingCloud = Row(new SaveLibraryGameOverviewDto
        {
            GameId = "c",
            GameTitle = "C",
            SnapshotCount = 3,
            LastSnapshotAtUtc = backedUp,
            HasCloudEndpoint = true,
            ActiveBranchName = "boss-rush",
        });
        Assert.Equal($"上次备份 {backedUpText} · 等待云同步", waitingCloud.PlayerStatusText);
        Assert.True(waitingCloud.IsOnSideRoute);

        ManagedSaveGameOverviewItemViewModel conflict = Row(new SaveLibraryGameOverviewDto
        {
            GameId = "d",
            GameTitle = "D",
            SnapshotCount = 1,
            LastSnapshotAtUtc = backedUp,
            HasCloudEndpoint = true,
            HasCloudConflict = true,
        });
        // The conflict already shows as the row pill and the amber 「同步」 button; the status line doesn't repeat it.
        Assert.Equal($"上次备份 {backedUpText}", conflict.PlayerStatusText);

        var unplayedGame = new GameListItemViewModel(Game("unplayed", totalActiveSec: 0, lastPlayedUtc: null));
        ManagedSaveGameOverviewItemViewModel unplayed = Row(new SaveLibraryGameOverviewDto { GameId = "unplayed", GameTitle = "U" }, unplayedGame);
        Assert.False(unplayed.HasBeenPlayed);
        Assert.False(unplayed.HasNeverBackedUp);
        Assert.Equal("还没有备份", unplayed.PlayerStatusText);
    }

    [Fact]
    public void GameDetailHeader_PlaytimeLine_StatesPlaytimeOnce()
    {
        var never = new GameListItemViewModel(Game("never", totalActiveSec: 0, lastPlayedUtc: null));
        Assert.Equal("还没玩过", never.PlaytimeLineText);

        DateTimeOffset lastPlayed = DateTimeOffset.Now.AddDays(-3);
        var played = new GameListItemViewModel(Game("played", totalActiveSec: 7_200, lastPlayedUtc: lastPlayed));
        Assert.Equal(
            $"已玩 {UiFormatters.FormatPlaytimeShort(7_200)} · 上次游玩 {UiFormatters.FormatRelativeTime(lastPlayed)}",
            played.PlaytimeLineText);
        Assert.Equal(1, CountOccurrences(played.PlaytimeLineText, "已玩"));
    }

    private static ManagedSaveGameOverviewItemViewModel Row(SaveLibraryGameOverviewDto overview, GameListItemViewModel? game = null) =>
        new(overview, game, onOpenTree: _ => { }, onQuickBackup: _ => Task.CompletedTask, onQuickSync: _ => Task.CompletedTask);

    private static GameRecord Game(string id, long totalActiveSec, DateTimeOffset? lastPlayedUtc) => new()
    {
        GameId = id,
        Title = id,
        InstallDir = @"C:\Games\Synthetic",
        ExecutableRelPath = "game.exe",
        TotalActiveSec = totalActiveSec,
        LastPlayedUtc = lastPlayedUtc,
    };

    private static int CountOccurrences(string text, string token)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }

        return count;
    }
}
