using Spawn.Contracts;

namespace Spawn.Modules.Launcher;

/// <summary>
/// Recognises the same game imported again from a new folder after the player moved it (#96), so the library can
/// offer to fold the new record back into the original one instead of keeping two entries.
/// </summary>
public static class RelocatedGameMatcher
{
    /// <summary>
    /// Returns the single other game in <paramref name="candidates"/> that is the same game as
    /// <paramref name="missing"/>, or <see langword="null"/> when there is none or more than one.
    /// </summary>
    public static GameRecord? FindRelocatedCopy(GameRecord missing, IEnumerable<GameRecord> candidates)
    {
        ArgumentNullException.ThrowIfNull(missing);
        ArgumentNullException.ThrowIfNull(candidates);

        GameRecord? match = null;
        foreach (GameRecord candidate in candidates)
        {
            if (string.Equals(candidate.GameId, missing.GameId, StringComparison.Ordinal)
                || !IsSameGame(missing, candidate))
            {
                continue;
            }

            if (match is not null)
            {
                return null;
            }

            match = candidate;
        }

        return match;
    }

    /// <summary>
    /// Steam emulators fall back to Spacewar's AppID for games without a real one, so it identifies nothing.
    /// </summary>
    private const int PlaceholderSteamAppId = 480;

    /// <summary>
    /// When both records carry a real store id (Steam AppID first, then GOG id) the ids must agree, and the title or
    /// the main executable's path inside the game folder must agree too, so a wrong or shared id alone never pairs two
    /// different games. Without shared store ids the title and the executable path must both match.
    /// </summary>
    public static bool IsSameGame(GameRecord a, GameRecord b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        bool sameTitle = string.Equals(a.Title.Trim(), b.Title.Trim(), StringComparison.OrdinalIgnoreCase);
        bool sameExe = string.Equals(
            NormalizeRelativePath(a.ExecutableRelPath),
            NormalizeRelativePath(b.ExecutableRelPath),
            StringComparison.OrdinalIgnoreCase);

        if (RealSteamAppId(a) is int steamA && RealSteamAppId(b) is int steamB)
        {
            return steamA == steamB && (sameTitle || sameExe);
        }

        if (!string.IsNullOrWhiteSpace(a.GogGameId) && !string.IsNullOrWhiteSpace(b.GogGameId))
        {
            return string.Equals(a.GogGameId.Trim(), b.GogGameId.Trim(), StringComparison.OrdinalIgnoreCase)
                && (sameTitle || sameExe);
        }

        return sameTitle && sameExe;
    }

    private static int? RealSteamAppId(GameRecord record) =>
        record.SteamAppId is int id && id > 0 && id != PlaceholderSteamAppId ? id : null;

    private static string NormalizeRelativePath(string? path) =>
        (path ?? string.Empty).Trim().Replace('/', '\\').TrimStart('.', '\\');
}
