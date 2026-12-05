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
    /// Store ids decide when both records carry one (Steam AppID first, then GOG id); otherwise the title and the
    /// main executable's path inside the game folder must both match.
    /// </summary>
    public static bool IsSameGame(GameRecord a, GameRecord b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        if (a.SteamAppId is int steamA && b.SteamAppId is int steamB)
        {
            return steamA == steamB;
        }

        if (!string.IsNullOrWhiteSpace(a.GogGameId) && !string.IsNullOrWhiteSpace(b.GogGameId))
        {
            return string.Equals(a.GogGameId.Trim(), b.GogGameId.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(a.Title.Trim(), b.Title.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(NormalizeRelativePath(a.ExecutableRelPath), NormalizeRelativePath(b.ExecutableRelPath), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeRelativePath(string? path) =>
        (path ?? string.Empty).Trim().Replace('/', '\\').TrimStart('.', '\\');
}
