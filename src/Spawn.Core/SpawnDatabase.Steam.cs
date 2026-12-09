using System.Globalization;
using Spawn.Contracts;

namespace Spawn.Core;

public sealed partial class SpawnDatabase
{
    // -------------------------------------------------------------------------
    // Global & Per-Game Steam Launch Settings Persistence (app_settings)
    // -------------------------------------------------------------------------

    public async Task<string?> GetSteamInstallDirectoryOverrideAsync(CancellationToken cancellationToken = default)
    {
        string? raw = await GetSettingAsync(AppSettingKeys.SteamInstallDirectoryOverride, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    public Task SetSteamInstallDirectoryOverrideAsync(string? directoryPath, CancellationToken cancellationToken = default) =>
        SetSettingAsync(
            AppSettingKeys.SteamInstallDirectoryOverride,
            string.IsNullOrWhiteSpace(directoryPath) ? null : directoryPath.Trim(),
            cancellationToken);

    public async Task<uint?> GetSteamTargetAccountIdAsync(CancellationToken cancellationToken = default)
    {
        string? raw = await GetSettingAsync(AppSettingKeys.SteamTargetAccountId, cancellationToken).ConfigureAwait(false);
        return uint.TryParse(raw?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint parsed) && parsed > 0
            ? parsed
            : null;
    }

    public Task SetSteamTargetAccountIdAsync(uint? accountId, CancellationToken cancellationToken = default) =>
        SetSettingAsync(
            AppSettingKeys.SteamTargetAccountId,
            accountId is > 0 ? accountId.Value.ToString(CultureInfo.InvariantCulture) : null,
            cancellationToken);

    /// <summary>
    /// Defaults to <see langword="true"/> so official <c>SteamLocal</c> games launched through Steam do not double-pop
    /// both Steam's native achievement toast and SPAWN's OverlayHost toast simultaneously.
    /// </summary>
    public async Task<bool> GetSteamSuppressDuplicateAchievementToastAsync(CancellationToken cancellationToken = default)
    {
        string? raw = await GetSettingAsync(AppSettingKeys.SteamSuppressDuplicateAchievementToast, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(raw) || !bool.TryParse(raw, out bool parsed) || parsed;
    }

    public Task SetSteamSuppressDuplicateAchievementToastAsync(bool suppress, CancellationToken cancellationToken = default) =>
        SetSettingAsync(AppSettingKeys.SteamSuppressDuplicateAchievementToast, suppress ? "true" : "false", cancellationToken);

    public Task<GameSteamLaunchSettings> GetGameSteamLaunchSettingsAsync(
        GameRecord game,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        return GetGameSteamLaunchSettingsCoreAsync(
            game.GameId,
            GameSteamLaunchSettings.GetDefaultLaunchMode(game),
            cancellationToken);
    }

    public async Task<GameSteamLaunchSettings> GetGameSteamLaunchSettingsAsync(
        string gameId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);

        string? rawMode = await GetSettingAsync(AppSettingKeys.GetGameLaunchModeKey(gameId), cancellationToken).ConfigureAwait(false);
        string? rawUseAppId = await GetSettingAsync(AppSettingKeys.GetGameSteamUseAppIdNameKey(gameId), cancellationToken).ConfigureAwait(false);
        string? rawShortcutId = await GetSettingAsync(AppSettingKeys.GetGameSteamShortcutAppIdKey(gameId), cancellationToken).ConfigureAwait(false);

        GameLaunchMode mode = TryParseGameLaunchMode(rawMode, out GameLaunchMode explicitMode)
            ? explicitMode
            : await ResolveDefaultLaunchModeForGameIdAsync(gameId, cancellationToken).ConfigureAwait(false);

        return BuildGameSteamLaunchSettings(mode, rawUseAppId, rawShortcutId);
    }

    public Task SaveGameSteamLaunchSettingsAsync(
        GameRecord game,
        GameSteamLaunchSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(settings);
        return SaveGameSteamLaunchSettingsCoreAsync(
            game.GameId,
            settings,
            GameSteamLaunchSettings.GetDefaultLaunchMode(game),
            cancellationToken);
    }

    public async Task SaveGameSteamLaunchSettingsAsync(
        string gameId,
        GameSteamLaunchSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentNullException.ThrowIfNull(settings);

        GameLaunchMode defaultLaunchMode = await ResolveDefaultLaunchModeForGameIdAsync(gameId, cancellationToken)
            .ConfigureAwait(false);
        await SaveGameSteamLaunchSettingsCoreAsync(gameId, settings, defaultLaunchMode, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<GameSteamLaunchSettings> GetGameSteamLaunchSettingsCoreAsync(
        string gameId,
        GameLaunchMode defaultLaunchMode,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);

        string? rawMode = await GetSettingAsync(AppSettingKeys.GetGameLaunchModeKey(gameId), cancellationToken).ConfigureAwait(false);
        string? rawUseAppId = await GetSettingAsync(AppSettingKeys.GetGameSteamUseAppIdNameKey(gameId), cancellationToken).ConfigureAwait(false);
        string? rawShortcutId = await GetSettingAsync(AppSettingKeys.GetGameSteamShortcutAppIdKey(gameId), cancellationToken).ConfigureAwait(false);

        GameLaunchMode mode = TryParseGameLaunchMode(rawMode, out GameLaunchMode explicitMode)
            ? explicitMode
            : defaultLaunchMode;

        return BuildGameSteamLaunchSettings(mode, rawUseAppId, rawShortcutId);
    }

    private async Task SaveGameSteamLaunchSettingsCoreAsync(
        string gameId,
        GameSteamLaunchSettings settings,
        GameLaunchMode defaultLaunchMode,
        CancellationToken cancellationToken)
    {
        // Persist explicit override whenever LaunchMode differs from the game's default (e.g. "Direct" for SteamLocal,
        // "Steam" for non-Steam), and clear the setting row when reverting back to the game's default mode.
        await SetSettingAsync(
            AppSettingKeys.GetGameLaunchModeKey(gameId),
            settings.LaunchMode == defaultLaunchMode ? null : settings.LaunchMode.ToString(),
            cancellationToken).ConfigureAwait(false);

        await SetSettingAsync(
            AppSettingKeys.GetGameSteamUseAppIdNameKey(gameId),
            settings.UseSteamAppIdAsShortcutName ? "true" : null,
            cancellationToken).ConfigureAwait(false);

        await SetSettingAsync(
            AppSettingKeys.GetGameSteamShortcutAppIdKey(gameId),
            settings.RegisteredShortcutAppId is { } id && id != 0
                ? id.ToString(CultureInfo.InvariantCulture)
                : null,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<GameLaunchMode> ResolveDefaultLaunchModeForGameIdAsync(
        string gameId,
        CancellationToken cancellationToken)
    {
        GameRecord? game = await GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        return GameSteamLaunchSettings.GetDefaultLaunchMode(game);
    }

    private static bool TryParseGameLaunchMode(string? raw, out GameLaunchMode mode)
    {
        if (!string.IsNullOrWhiteSpace(raw)
            && Enum.TryParse(raw.Trim(), ignoreCase: true, out GameLaunchMode parsed)
            && Enum.IsDefined(parsed))
        {
            mode = parsed;
            return true;
        }

        mode = default;
        return false;
    }

    private static GameSteamLaunchSettings BuildGameSteamLaunchSettings(
        GameLaunchMode mode,
        string? rawUseAppId,
        string? rawShortcutId)
    {
        bool useAppIdName = bool.TryParse(rawUseAppId, out bool parsedBool) && parsedBool;
        int? shortcutAppId = int.TryParse(rawShortcutId?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedId) && parsedId != 0
            ? parsedId
            : null;

        return new GameSteamLaunchSettings
        {
            LaunchMode = mode,
            UseSteamAppIdAsShortcutName = useAppIdName,
            RegisteredShortcutAppId = shortcutAppId,
        };
    }

    public Task UpdateGameRegisteredShortcutAppIdAsync(
        string gameId,
        int? shortcutAppId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        return SetSettingAsync(
            AppSettingKeys.GetGameSteamShortcutAppIdKey(gameId),
            shortcutAppId is { } id && id != 0
                ? id.ToString(CultureInfo.InvariantCulture)
                : null,
            cancellationToken);
    }

    public async Task<bool> GetSteamAutoImportOnStartupAsync(CancellationToken cancellationToken = default)
    {
        string? raw = await GetSettingAsync(AppSettingKeys.SteamAutoImportOnStartup, cancellationToken).ConfigureAwait(false);
        return bool.TryParse(raw, out bool parsed) && parsed;
    }

    public Task SetSteamAutoImportOnStartupAsync(bool enabled, CancellationToken cancellationToken = default) =>
        SetSettingAsync(AppSettingKeys.SteamAutoImportOnStartup, enabled ? "true" : "false", cancellationToken);

    public async Task<IReadOnlyList<int>> GetSteamIgnoredAppIdsAsync(CancellationToken cancellationToken = default)
    {
        var list = await GetSettingJsonAsync<List<int>>(AppSettingKeys.SteamIgnoredAppIds, [], cancellationToken)
            .ConfigureAwait(false);
        return list
            .Where(static id => id > 0)
            .Distinct()
            .OrderBy(static id => id)
            .ToArray();
    }

    public async Task AddSteamIgnoredAppIdAsync(int appId, CancellationToken cancellationToken = default)
    {
        if (appId <= 0)
        {
            return;
        }

        var list = await GetSettingJsonAsync<List<int>>(AppSettingKeys.SteamIgnoredAppIds, [], cancellationToken)
            .ConfigureAwait(false);
        if (list.Contains(appId))
        {
            return;
        }

        list.Add(appId);
        list.Sort();
        await SetSettingJsonAsync(AppSettingKeys.SteamIgnoredAppIds, list, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveSteamIgnoredAppIdsAsync(
        IEnumerable<int> appIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appIds);
        var toRemove = new HashSet<int>(appIds.Where(static id => id > 0));
        if (toRemove.Count == 0)
        {
            return;
        }

        var list = await GetSettingJsonAsync<List<int>>(AppSettingKeys.SteamIgnoredAppIds, [], cancellationToken)
            .ConfigureAwait(false);
        int removed = list.RemoveAll(toRemove.Contains);
        if (removed > 0)
        {
            await SetSettingJsonAsync(AppSettingKeys.SteamIgnoredAppIds, list, cancellationToken).ConfigureAwait(false);
        }
    }
}
