using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Spawn.Core;

namespace Spawn.Modules.Launcher;

/// <summary>
/// Resolved local artwork file paths cached inside <c>%LOCALAPPDATA%\spawn[-dev]\artwork\&lt;GameId&gt;\</c>.
/// </summary>
public sealed record ExtractedGameArtwork(
    string? CoverImagePath,
    string? IconPath,
    string? HeroImagePath,
    string? LogoImagePath = null,
    string? SidebarIconPath = null);

/// <summary>
/// Extracts zero-network offline GOG <c>webcache.zip</c> / <c>.ico</c> / PE <c>.exe</c> icons
/// and optionally enriches vertical boxart &amp; hero banners from official GOG / Steam CDNs.
/// </summary>
public sealed partial class GameArtworkExtractor
{
    private const uint ShgfiSysIconIndex = 0x00004000;
    private const int ShilExtraLarge = 0x2; // 48x48
    private const int ShilJumbo = 0x4;      // 256x256
    private const uint IldTransparent = 0x00000001;
    private const uint IldImage = 0x00000020;

    private static readonly Guid IidIImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");
    private static readonly HashSet<string> IconFallbackFileStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "icon",
        "icon_online",
        "steam_icon",
        "sidebaricon",
        "sidebaricon2x",
    };
    private static readonly string[] SteamCacheImageExtensions = [".jpg", ".jpeg", ".png", ".webp"];
    private static readonly byte[] PngHeaderSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly SpawnPaths _paths;
    private readonly HttpClient _httpClient;
    private readonly ILogger<GameArtworkExtractor> _logger;

    public GameArtworkExtractor(
        SpawnPaths paths,
        HttpClient? httpClient = null,
        ILogger<GameArtworkExtractor>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _httpClient = httpClient ?? CreateDefaultHttpClient();
        _logger = logger ?? NullLogger<GameArtworkExtractor>.Instance;
    }

    /// <summary>
    /// Extracts offline artwork directly from a GOG offline backup directory (<c>webcache.zip</c> -&gt; <c>goggame-*.ico</c> -&gt; EXE icon).
    /// Zero network calls are required.
    /// </summary>
    public ExtractedGameArtwork ExtractGogOfflineArtwork(
        string installDir,
        string gameId,
        string? gogGameId,
        string? mainExeFullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);

        string artworkDir = _paths.GetGameArtworkDirectory(gameId);

        string? iconPath = null;
        string? sidebarIconPath = null;
        string? logoPath = null;
        string? backgroundPath = null;
        string? verticalCoverPath = null;

        string webcachePath = Path.Combine(installDir, "webcache.zip");
        if (File.Exists(webcachePath))
        {
            try
            {
                using var fs = new FileStream(webcachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

                var resourcesEntry = FindZipEntry(archive, "resources.json");
                if (resourcesEntry is not null)
                {
                    using var stream = resourcesEntry.Open();
                    using var doc = JsonDocument.Parse(stream);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.String)
                            {
                                string normalizedKey = prop.Name.Replace('\\', '/').Trim('/');
                                string? targetName = prop.Value.GetString();
                                if (!string.IsNullOrWhiteSpace(targetName))
                                {
                                    map[normalizedKey] = targetName;
                                }
                            }
                        }

                        iconPath = TryExtractMappedZipAsset(archive, map, ["images/icon", "icon"], artworkDir, "icon");
                        sidebarIconPath = TryExtractMappedZipAsset(archive, map, ["images/sidebarIcon2x", "images/sidebarIcon", "sidebarIcon2x", "sidebarIcon"], artworkDir, "sidebarIcon2x");
                        logoPath = TryExtractMappedZipAsset(archive, map, ["images/logo2x", "images/logo", "logo2x", "logo"], artworkDir, "logo2x");
                        backgroundPath = TryExtractMappedZipAsset(archive, map, ["images/background", "background"], artworkDir, "background");
                        verticalCoverPath = TryExtractMappedZipAsset(archive, map, ["images/boxArtImage", "images/verticalCover", "boxArtImage", "verticalCover"], artworkDir, "cover");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "Failed reading webcache.zip in {InstallDir}; falling back to .ico / EXE icon.", installDir);
                }
            }
        }

        // Fallback icon from goggame-<id>.ico or goggame-*.ico if webcache.zip lacked an icon.
        if (string.IsNullOrWhiteSpace(iconPath))
        {
            iconPath = sidebarIconPath
                ?? TryCopyGogIcoFallback(installDir, gogGameId, artworkDir)
                ?? TryExtractExeIconToPng(mainExeFullPath, artworkDir);
        }

        string? coverPath = verticalCoverPath ?? logoPath ?? backgroundPath ?? iconPath;
        string? heroPath = backgroundPath ?? logoPath ?? coverPath;

        return new ExtractedGameArtwork(
            CoverImagePath: coverPath,
            IconPath: iconPath,
            HeroImagePath: heroPath,
            LogoImagePath: logoPath,
            SidebarIconPath: sidebarIconPath);
    }

    /// <summary>
    /// Extracts local icon / sidecar cover files (e.g. <c>cover.jpg</c>, <c>poster.png</c>, or PE EXE icon) for non-GOG games.
    /// </summary>
    public ExtractedGameArtwork ExtractLocalStandaloneArtwork(
        string installDir,
        string gameId,
        string? mainExeFullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);

        string artworkDir = _paths.GetGameArtworkDirectory(gameId);

        string? coverPath = TryCopyExistingLocalImage(
            installDir,
            artworkDir,
            targetStem: "cover",
            candidateFileStems: ["cover", "poster", "folder", "boxart", "header"]);

        string? heroPath = TryCopyExistingLocalImage(
            installDir,
            artworkDir,
            targetStem: "hero",
            candidateFileStems: ["hero", "background", "fanart", "header"]);

        string? iconPath = TryExtractExeIconToPng(mainExeFullPath, artworkDir);

        return new ExtractedGameArtwork(
            CoverImagePath: coverPath ?? heroPath ?? iconPath,
            IconPath: iconPath,
            HeroImagePath: heroPath ?? coverPath);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="candidatePath"/> is empty, missing on disk,
    /// points to <paramref name="iconPath"/>, or refers to a generic icon fallback file rather than a poster/header/hero image.
    /// </summary>
    internal static bool IsMissingOrIconFallbackArtwork(string? candidatePath, string? iconPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return true;
        }

        try
        {
            if (!File.Exists(candidatePath))
            {
                return true;
            }
        }
        catch
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(iconPath))
        {
            try
            {
                if (string.Equals(Path.GetFullPath(candidatePath), Path.GetFullPath(iconPath), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                if (string.Equals(candidatePath, iconPath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        string ext = Path.GetExtension(candidatePath);
        if (string.Equals(ext, ".ico", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string stem = Path.GetFileNameWithoutExtension(candidatePath);
        return IconFallbackFileStems.Contains(stem);
    }

    internal static bool HasDedicatedPosterArtwork(string? coverPath)
    {
        if (string.IsNullOrWhiteSpace(coverPath))
        {
            return false;
        }

        try
        {
            return File.Exists(coverPath)
                   && Path.GetFileNameWithoutExtension(coverPath).StartsWith("poster", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Performs read-only extraction of Steam's locally cached vertical cover, hero banner, horizontal header, and icon from
    /// <c>&lt;SteamInstallDir&gt;\appcache\librarycache\</c> and <c>&lt;SteamInstallDir&gt;\steam\games\</c>
    /// (supporting legacy flat <c>&lt;appId&gt;_*.jpg</c>, nested <c>&lt;appId&gt;\*[_lang].jpg</c>, and modern content-hashed
    /// <c>&lt;appId&gt;\&lt;sha1&gt;\*[_lang].jpg</c> layouts). Zero network calls; never modifies Steam's cache.
    /// </summary>
    public ExtractedGameArtwork EnrichFromSteamLocalLibraryCache(
        string? steamInstallDir,
        int steamAppId,
        string gameId,
        ExtractedGameArtwork existing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentNullException.ThrowIfNull(existing);

        if (steamAppId <= 0 || string.IsNullOrWhiteSpace(steamInstallDir))
        {
            return existing;
        }

        string normalizedSteamRoot;
        string cacheRoot;
        try
        {
            normalizedSteamRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(steamInstallDir));
            cacheRoot = Path.Combine(normalizedSteamRoot, "appcache", "librarycache");
            if (!Directory.Exists(cacheRoot))
            {
                return existing;
            }
        }
        catch
        {
            return existing;
        }

        string artworkDir = _paths.GetGameArtworkDirectory(gameId);
        string appIdText = steamAppId.ToString(CultureInfo.InvariantCulture);
        string nestedDir = Path.Combine(cacheRoot, appIdText);
        string steamGamesDir = Path.Combine(normalizedSteamRoot, "steam", "games");

        string? coverPath = existing.CoverImagePath;
        string? heroPath = existing.HeroImagePath;
        string? iconPath = existing.IconPath;

        SteamLocalCacheCandidates candidates = CollectSteamLocalCacheCandidates(cacheRoot, nestedDir, appIdText);

        // 1. Vertical cover poster (library_600x900* / library_capsule*, including <sha1>\ and _schinese/_<lang> variants).
        bool hasDedicatedPoster = HasDedicatedPosterArtwork(coverPath);
        string? localPoster = null;
        if (!hasDedicatedPoster && candidates.BestPosterPath is not null)
        {
            localPoster = TryCopyCachedImageFile(candidates.BestPosterPath, artworkDir, targetStem: "poster_600x900");
            if (!string.IsNullOrWhiteSpace(localPoster))
            {
                coverPath = localPoster;
                hasDedicatedPoster = true;
            }
        }

        // 2. Hero banner (library_hero* excluding *_blur*, falling back to library_header*/header*).
        if (IsMissingOrIconFallbackArtwork(heroPath, iconPath))
        {
            string? heroSource = candidates.BestHeroPath ?? candidates.BestHeaderPath;
            if (!string.IsNullOrWhiteSpace(heroSource))
            {
                string? localHero = TryCopyCachedImageFile(heroSource, artworkDir, targetStem: "hero");
                if (!string.IsNullOrWhiteSpace(localHero))
                {
                    heroPath = localHero;
                }
            }
        }

        // 3. Horizontal header fallback for CoverImagePath when no vertical poster exists and cover is missing or icon-only.
        // Saved as "header.*" (not "poster_*") so online enrichment can still upgrade to a vertical 600x900 poster if available.
        if (!hasDedicatedPoster && IsMissingOrIconFallbackArtwork(coverPath, iconPath))
        {
            if (!string.IsNullOrWhiteSpace(candidates.BestHeaderPath))
            {
                string? localHeader = TryCopyCachedImageFile(candidates.BestHeaderPath, artworkDir, targetStem: "header");
                if (!string.IsNullOrWhiteSpace(localHeader))
                {
                    coverPath = localHeader;
                }
            }
            else if (!IsMissingOrIconFallbackArtwork(heroPath, iconPath))
            {
                coverPath = heroPath;
            }
        }

        // 4. Icon extraction when EXE had no embedded icon (or iconPath is missing):
        //    prefer high-res multi-size <SteamRoot>\steam\games\<sha1>.ico -> icon.png, else cached icon image.
        bool hasValidIcon = !string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath);
        if (!hasValidIcon)
        {
            string? resolvedIcon = null;
            if (Directory.Exists(steamGamesDir))
            {
                foreach (string sha1Hash in candidates.IconSha1Hashes)
                {
                    string icoCandidate = Path.Combine(steamGamesDir, sha1Hash + ".ico");
                    if (File.Exists(icoCandidate))
                    {
                        resolvedIcon = TryExtractBestFrameFromIcoToPng(icoCandidate, artworkDir, targetFileName: "steam_icon.png");
                        if (!string.IsNullOrWhiteSpace(resolvedIcon))
                        {
                            break;
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(resolvedIcon) && !string.IsNullOrWhiteSpace(candidates.BestIconImagePath))
            {
                resolvedIcon = TryCopyCachedImageFile(candidates.BestIconImagePath, artworkDir, targetStem: "steam_icon");
            }

            if (!string.IsNullOrWhiteSpace(resolvedIcon))
            {
                iconPath = resolvedIcon;
            }
        }

        string? validExistingCover = !string.IsNullOrWhiteSpace(coverPath) && File.Exists(coverPath) ? coverPath : null;
        string? finalCover = !IsMissingOrIconFallbackArtwork(validExistingCover, existing.IconPath)
                             && !IsMissingOrIconFallbackArtwork(validExistingCover, iconPath)
            ? validExistingCover
            : (!IsMissingOrIconFallbackArtwork(heroPath, iconPath) ? heroPath : (validExistingCover ?? iconPath));

        string? finalHero = !IsMissingOrIconFallbackArtwork(heroPath, iconPath)
            ? heroPath
            : (!IsMissingOrIconFallbackArtwork(finalCover, iconPath) ? finalCover : null);

        return existing with
        {
            CoverImagePath = finalCover,
            IconPath = iconPath,
            HeroImagePath = finalHero,
        };
    }

    private sealed record SteamLocalCacheCandidates(
        string? BestPosterPath,
        string? BestHeroPath,
        string? BestHeaderPath,
        string? BestIconImagePath,
        IReadOnlyList<string> IconSha1Hashes);

    private static SteamLocalCacheCandidates CollectSteamLocalCacheCandidates(
        string cacheRoot,
        string nestedDir,
        string appIdText)
    {
        (string? Path, int Priority, long Size) bestPoster = (null, int.MaxValue, -1);
        (string? Path, int Priority, long Size) bestHero = (null, int.MaxValue, -1);
        (string? Path, int Priority, long Size) bestHeader = (null, int.MaxValue, -1);
        (string? Path, int Priority, long Size) bestIconImage = (null, int.MaxValue, -1);
        var iconHashes = new List<string>();
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void Consider(ref (string? Path, int Priority, long Size) current, string filePath, int priority, long size)
        {
            if (priority < current.Priority
                || (priority == current.Priority && size > current.Size)
                || (priority == current.Priority && size == current.Size
                    && string.Compare(filePath, current.Path, StringComparison.OrdinalIgnoreCase) < 0))
            {
                current = (filePath, priority, size);
            }
        }

        void InspectFile(string filePath, string? parentSubdirName, bool isFlatAppPrefixed)
        {
            string ext = Path.GetExtension(filePath);
            if (!IsSupportedSteamCacheImageExtension(ext))
            {
                return;
            }

            long size;
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists || info.Length < 256)
                {
                    return;
                }

                size = info.Length;
            }
            catch
            {
                return;
            }

            string stem = Path.GetFileNameWithoutExtension(filePath);
            if (isFlatAppPrefixed)
            {
                string prefix = appIdText + "_";
                if (!stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                stem = stem[prefix.Length..];
            }

            if (string.IsNullOrWhiteSpace(stem))
            {
                return;
            }

            // Never use blurred placeholder textures as posters or heroes.
            if (stem.Contains("_blur", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Direct 40-char SHA1 image in <appId>\<sha1>.jpg represents Steam's cached app icon hash.
            if (parentSubdirName is null && !isFlatAppPrefixed && IsSha1HexString(stem))
            {
                if (seenHashes.Add(stem))
                {
                    iconHashes.Add(stem);
                }

                Consider(ref bestIconImage, filePath, priority: 20, size);
                return;
            }

            // Explicit icon file (<appId>_icon.jpg or <appId>\icon.jpg).
            if (string.Equals(stem, "icon", StringComparison.OrdinalIgnoreCase))
            {
                Consider(ref bestIconImage, filePath, priority: isFlatAppPrefixed ? 10 : 5, size);
                return;
            }

            // Determine language hint from either folder name (e.g. <appId>\schinese\library_600x900.jpg) or filename suffix.
            int? posterPriority = ScoreSteamPosterStem(stem, parentSubdirName);
            if (posterPriority.HasValue)
            {
                Consider(ref bestPoster, filePath, posterPriority.Value + (isFlatAppPrefixed ? 50 : 0), size);
                return;
            }

            int? heroPriority = ScoreSteamHeroStem(stem, parentSubdirName);
            if (heroPriority.HasValue)
            {
                Consider(ref bestHero, filePath, heroPriority.Value + (isFlatAppPrefixed ? 50 : 0), size);
                return;
            }

            int? headerPriority = ScoreSteamHeaderStem(stem, parentSubdirName);
            if (headerPriority.HasValue)
            {
                Consider(ref bestHeader, filePath, headerPriority.Value + (isFlatAppPrefixed ? 50 : 0), size);
            }
        }

        // 1. Scan modern nested <cacheRoot>\<appId>\ (top-level files + 1-level child dirs such as <sha1>\ or schinese\).
        if (Directory.Exists(nestedDir))
        {
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
            };

            try
            {
                foreach (string file in Directory.EnumerateFiles(nestedDir, "*", opts))
                {
                    InspectFile(file, parentSubdirName: null, isFlatAppPrefixed: false);
                }

                foreach (string subDir in Directory.EnumerateDirectories(nestedDir, "*", opts))
                {
                    string subName = Path.GetFileName(subDir);
                    try
                    {
                        foreach (string file in Directory.EnumerateFiles(subDir, "*", opts))
                        {
                            InspectFile(file, parentSubdirName: subName, isFlatAppPrefixed: false);
                        }
                    }
                    catch
                    {
                        // Ignore transient read errors in live Steam cache subdirectory.
                    }
                }
            }
            catch
            {
                // Ignore transient read errors in live Steam cache directory.
            }
        }

        // 2. Scan legacy flat <cacheRoot>\<appId>_* files.
        try
        {
            var flatOpts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
            };
            foreach (string file in Directory.EnumerateFiles(cacheRoot, $"{appIdText}_*", flatOpts))
            {
                InspectFile(file, parentSubdirName: null, isFlatAppPrefixed: true);
            }
        }
        catch
        {
            // Ignore transient read errors in live Steam cache root.
        }

        iconHashes.Sort(StringComparer.OrdinalIgnoreCase);
        return new SteamLocalCacheCandidates(
            BestPosterPath: bestPoster.Path,
            BestHeroPath: bestHero.Path,
            BestHeaderPath: bestHeader.Path,
            BestIconImagePath: bestIconImage.Path,
            IconSha1Hashes: iconHashes);
    }

    private static int? ScoreSteamPosterStem(string stem, string? parentSubdirName)
    {
        bool is600x900 = stem.Equals("library_600x900", StringComparison.OrdinalIgnoreCase)
                         || stem.StartsWith("library_600x900_", StringComparison.OrdinalIgnoreCase);
        bool isCapsule = stem.Equals("library_capsule", StringComparison.OrdinalIgnoreCase)
                         || stem.StartsWith("library_capsule_", StringComparison.OrdinalIgnoreCase);
        if (!is600x900 && !isCapsule)
        {
            return null;
        }

        string rest = is600x900
            ? stem["library_600x900".Length..]
            : stem["library_capsule".Length..];

        bool is2x = rest.Contains("_2x", StringComparison.OrdinalIgnoreCase);
        string langRemainder = rest.Replace("_2x", string.Empty, StringComparison.OrdinalIgnoreCase).TrimStart('_');
        int langRank = ScoreSteamAssetLanguage(langRemainder, parentSubdirName);

        // Prefer 2x high-DPI vertical posters first, then schinese -> unlocalized -> tchinese -> english -> other locales.
        int baseTier = is2x ? 0 : 20;
        int kindTiebreak = is600x900 ? 0 : 1;
        return baseTier + (langRank * 2) + kindTiebreak;
    }

    private static int? ScoreSteamHeroStem(string stem, string? parentSubdirName)
    {
        if (!stem.Equals("library_hero", StringComparison.OrdinalIgnoreCase)
            && !stem.StartsWith("library_hero_", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string rest = stem["library_hero".Length..].TrimStart('_');
        return ScoreSteamAssetLanguage(rest, parentSubdirName);
    }

    private static int? ScoreSteamHeaderStem(string stem, string? parentSubdirName)
    {
        bool isLibHeader = stem.Equals("library_header", StringComparison.OrdinalIgnoreCase)
                           || stem.StartsWith("library_header_", StringComparison.OrdinalIgnoreCase);
        bool isHeader = stem.Equals("header", StringComparison.OrdinalIgnoreCase)
                        || stem.StartsWith("header_", StringComparison.OrdinalIgnoreCase);
        if (!isLibHeader && !isHeader)
        {
            return null;
        }

        string rest = isLibHeader
            ? stem["library_header".Length..].TrimStart('_')
            : stem["header".Length..].TrimStart('_');

        int langRank = ScoreSteamAssetLanguage(rest, parentSubdirName);
        return (isLibHeader ? 0 : 10) + langRank;
    }

    private static int ScoreSteamAssetLanguage(string suffixLang, string? parentSubdirName)
    {
        string effective = suffixLang;
        if (string.IsNullOrEmpty(effective) && !string.IsNullOrWhiteSpace(parentSubdirName) && !IsSha1HexString(parentSubdirName))
        {
            effective = parentSubdirName;
        }

        if (string.Equals(effective, "schinese", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (string.IsNullOrEmpty(effective))
        {
            return 1;
        }

        if (string.Equals(effective, "tchinese", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (string.Equals(effective, "english", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        return 4;
    }

    private static bool IsSupportedSteamCacheImageExtension(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext))
        {
            return false;
        }

        foreach (string allowed in SteamCacheImageExtensions)
        {
            if (string.Equals(ext, allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSha1HexString(string value)
    {
        if (value.Length != 40)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static string? TryCopyCachedImageFile(
        string sourcePath,
        string artworkDir,
        string targetStem)
    {
        try
        {
            var info = new FileInfo(sourcePath);
            if (!info.Exists || info.Length < 256)
            {
                return null;
            }

            string ext = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(ext))
            {
                ext = ".jpg";
            }

            Directory.CreateDirectory(artworkDir);
            string dest = Path.Combine(artworkDir, targetStem + ext);
            using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.Read);
            src.CopyTo(dst);
            return dest;
        }
        catch
        {
            // Ignore transient read errors from live Steam cache.
            return null;
        }
    }

    /// <summary>
    /// Extracts the highest-resolution frame (preferring lossless embedded 256x256 PNG frames) from a Win32 multi-size
    /// <c>.ico</c> file (such as <c>&lt;SteamRoot&gt;\steam\games\&lt;sha1&gt;.ico</c>) into <c>artworkDir\icon.png</c>.
    /// </summary>
    internal static string? TryExtractBestFrameFromIcoToPng(
        string icoFullPath,
        string artworkDir,
        string targetFileName = "steam_icon.png")
    {
        if (string.IsNullOrWhiteSpace(icoFullPath) || !File.Exists(icoFullPath))
        {
            return null;
        }

        try
        {
            byte[] raw;
            using (var fs = new FileStream(icoFullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length < 22 || fs.Length > 16 * 1024 * 1024)
                {
                    return null;
                }

                raw = new byte[fs.Length];
                fs.ReadExactly(raw);
            }

            ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(0, 2));
            ushort type = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(2, 2));
            ushort count = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(4, 2));
            if (reserved != 0 || type != 1 || count == 0)
            {
                return null;
            }

            int bestWidth = 0;
            int bestHeight = 0;
            int bestBpp = -1;
            int bestOffset = -1;
            int bestLength = 0;

            int maxEntries = Math.Min((int)count, (raw.Length - 6) / 16);
            for (int i = 0; i < maxEntries; i++)
            {
                int entryPos = 6 + (i * 16);
                int w = raw[entryPos] == 0 ? 256 : raw[entryPos];
                int h = raw[entryPos + 1] == 0 ? 256 : raw[entryPos + 1];
                int bpp = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(entryPos + 6, 2));
                uint bytesInRes = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(entryPos + 8, 4));
                uint imageOffset = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(entryPos + 12, 4));

                if (bytesInRes < 32 || imageOffset + (long)bytesInRes > raw.Length)
                {
                    continue;
                }

                int area = w * h;
                int bestArea = bestWidth * bestHeight;
                if (area > bestArea || (area == bestArea && bpp > bestBpp))
                {
                    bestWidth = w;
                    bestHeight = h;
                    bestBpp = bpp;
                    bestOffset = (int)imageOffset;
                    bestLength = (int)bytesInRes;
                }
            }

            if (bestOffset < 0 || bestLength <= 0)
            {
                return null;
            }

            Directory.CreateDirectory(artworkDir);
            string destPng = Path.Combine(artworkDir, targetFileName);

            // Case 1: Vista+ ICO entries (typically 256x256) embed a complete lossless PNG payload directly.
            ReadOnlySpan<byte> frameSpan = raw.AsSpan(bestOffset, bestLength);
            if (frameSpan.Length >= PngHeaderSignature.Length
                && frameSpan[..PngHeaderSignature.Length].SequenceEqual(PngHeaderSignature))
            {
                File.WriteAllBytes(destPng, frameSpan.ToArray());
                return destPng;
            }

            // Case 2: Classic BMP/DIB ICO frame decoded at the highest resolution present in the file.
            using var ms = new MemoryStream(raw, writable: false);
            using var icon = new Icon(ms, new Size(bestWidth, bestHeight));
            using Bitmap bmp = icon.ToBitmap();
            bmp.Save(destPng, ImageFormat.Png);
            return destPng;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Attempts to enrich missing or non-vertical cover / hero artwork from Steam CDN and GOG Product API.
    /// Respects short network timeouts and silently preserves offline artwork when offline.
    /// </summary>
    public async Task<ExtractedGameArtwork> EnrichOnlineArtworkAsync(
        string gameId,
        int? steamAppId,
        string? gogGameId,
        ExtractedGameArtwork existing,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentNullException.ThrowIfNull(existing);

        string artworkDir = _paths.GetGameArtworkDirectory(gameId);
        string? coverPath = existing.CoverImagePath;
        string? heroPath = existing.HeroImagePath;
        string? iconPath = existing.IconPath;
        string? logoPath = existing.LogoImagePath;

        bool hasDedicatedVerticalPoster = HasDedicatedPosterArtwork(coverPath);
        TimeSpan totalTimeout = timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(3.5) : timeout;
        TimeSpan perHostAttemptTimeout = TimeSpan.FromMilliseconds(Math.Clamp(totalTimeout.TotalMilliseconds * 0.25, 80, 1200));
        var timedOutHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(totalTimeout);
        var ct = linkedCts.Token;

        // 1. Official Steam CDN vertical 600x900 cover & hero banner when SteamAppId is known.
        if (steamAppId is > 0)
        {
            int appId = steamAppId.Value;
            if (!hasDedicatedVerticalPoster)
            {
                string[] coverUrls =
                [
                    $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/library_600x900_2x.jpg",
                    $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/library_600x900_2x.jpg",
                    $"https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/{appId}/library_600x900_2x.jpg",
                    $"https://cdn.akamai.steamstatic.com/steam/apps/{appId}/library_600x900.jpg",
                ];

                string? downloadedPoster = await TryDownloadFirstAvailableImageAsync(
                        coverUrls,
                        artworkDir,
                        "poster_600x900",
                        perHostAttemptTimeout,
                        timedOutHosts,
                        ct)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(downloadedPoster))
                {
                    coverPath = downloadedPoster;
                    hasDedicatedVerticalPoster = true;
                }
            }

            if (IsMissingOrIconFallbackArtwork(heroPath, iconPath))
            {
                string[] heroUrls =
                [
                    $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/library_hero.jpg",
                    $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/library_hero.jpg",
                    $"https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/{appId}/library_hero.jpg",
                ];

                string? downloadedHero = await TryDownloadFirstAvailableImageAsync(
                        heroUrls,
                        artworkDir,
                        "hero",
                        perHostAttemptTimeout,
                        timedOutHosts,
                        ct)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(downloadedHero))
                {
                    heroPath = downloadedHero;
                }
            }

            // Newer Steam apps (2024+) serve hashed asset URLs and return HTTP 404 on unhashed library_600x900 / header URLs.
            // Fall back to Steam's public appdetails endpoint to discover the official hashed header/background URLs.
            bool stillNeedsCover = !hasDedicatedVerticalPoster && IsMissingOrIconFallbackArtwork(coverPath, iconPath);
            bool stillNeedsHero = IsMissingOrIconFallbackArtwork(heroPath, iconPath);
            if ((stillNeedsCover || stillNeedsHero) && !ct.IsCancellationRequested)
            {
                var (hashedHeaderUrl, hashedBackgroundUrl) = await TryFetchSteamAppDetailsArtworkUrlsAsync(
                        appId,
                        perHostAttemptTimeout,
                        timedOutHosts,
                        ct)
                    .ConfigureAwait(false);

                if (stillNeedsCover)
                {
                    var headerCandidates = new List<string>(3);
                    if (!string.IsNullOrWhiteSpace(hashedHeaderUrl))
                    {
                        headerCandidates.Add(hashedHeaderUrl);
                    }

                    headerCandidates.Add($"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg");
                    headerCandidates.Add($"https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg");

                    string? downloadedHeader = await TryDownloadFirstAvailableImageAsync(
                            headerCandidates,
                            artworkDir,
                            "header",
                            perHostAttemptTimeout,
                            timedOutHosts,
                            ct)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(downloadedHeader))
                    {
                        coverPath = downloadedHeader;
                    }
                }

                if (stillNeedsHero)
                {
                    var bgCandidates = new List<string>(3);
                    if (!string.IsNullOrWhiteSpace(hashedBackgroundUrl))
                    {
                        bgCandidates.Add(hashedBackgroundUrl);
                    }

                    if (!string.IsNullOrWhiteSpace(hashedHeaderUrl))
                    {
                        bgCandidates.Add(hashedHeaderUrl);
                    }

                    bgCandidates.Add($"https://cdn.akamai.steamstatic.com/steam/apps/{appId}/header.jpg");

                    string? downloadedBg = await TryDownloadFirstAvailableImageAsync(
                            bgCandidates,
                            artworkDir,
                            "hero",
                            perHostAttemptTimeout,
                            timedOutHosts,
                            ct)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(downloadedBg))
                    {
                        heroPath = downloadedBg;
                    }
                }
            }
        }

        // 2. GOG Product API fallback when cover or hero is still missing (e.g., GOG folder without webcache.zip).
        if (!string.IsNullOrWhiteSpace(gogGameId)
            && (!hasDedicatedVerticalPoster || string.IsNullOrWhiteSpace(heroPath) || string.IsNullOrWhiteSpace(iconPath)))
        {
            try
            {
                string productUrl = $"https://api.gog.com/products/{Uri.EscapeDataString(gogGameId)}";
                using var response = await _httpClient.GetAsync(productUrl, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(stream);
                    if (doc.RootElement.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Object)
                    {
                        if (string.IsNullOrWhiteSpace(logoPath))
                        {
                            string? logoUrl = NormalizeProtocolRelativeUrl(TryGetJsonString(images, "logo2x") ?? TryGetJsonString(images, "logo"));
                            if (!string.IsNullOrWhiteSpace(logoUrl))
                            {
                                logoPath = await TryDownloadFirstAvailableImageAsync([logoUrl], artworkDir, "logo2x_online", perHostAttemptTimeout, timedOutHosts, ct)
                                    .ConfigureAwait(false);
                                if (IsMissingOrIconFallbackArtwork(coverPath, iconPath) && !string.IsNullOrWhiteSpace(logoPath))
                                {
                                    coverPath = logoPath;
                                }
                            }
                        }

                        if (IsMissingOrIconFallbackArtwork(heroPath, iconPath))
                        {
                            string? bgUrl = NormalizeProtocolRelativeUrl(TryGetJsonString(images, "background"));
                            if (!string.IsNullOrWhiteSpace(bgUrl))
                            {
                                heroPath = await TryDownloadFirstAvailableImageAsync([bgUrl], artworkDir, "background_online", perHostAttemptTimeout, timedOutHosts, ct)
                                    .ConfigureAwait(false);
                            }
                        }

                        if (string.IsNullOrWhiteSpace(iconPath))
                        {
                            string? icoUrl = NormalizeProtocolRelativeUrl(TryGetJsonString(images, "icon") ?? TryGetJsonString(images, "sidebarIcon2x"));
                            if (!string.IsNullOrWhiteSpace(icoUrl))
                            {
                                iconPath = await TryDownloadFirstAvailableImageAsync([icoUrl], artworkDir, "icon_online", perHostAttemptTimeout, timedOutHosts, ct)
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "GOG Product API enrichment skipped/timed out for GOG ID {GogGameId}.", gogGameId);
                }
            }
        }

        string? validExistingCover = !string.IsNullOrWhiteSpace(coverPath) && File.Exists(coverPath) ? coverPath : null;
        string? finalCover = !IsMissingOrIconFallbackArtwork(validExistingCover, existing.IconPath)
                             && !IsMissingOrIconFallbackArtwork(validExistingCover, iconPath)
            ? validExistingCover
            : (!IsMissingOrIconFallbackArtwork(heroPath, iconPath) ? heroPath : (validExistingCover ?? iconPath));

        string? finalHero = !IsMissingOrIconFallbackArtwork(heroPath, iconPath)
            ? heroPath
            : (!IsMissingOrIconFallbackArtwork(finalCover, iconPath) ? finalCover : null);

        return existing with
        {
            CoverImagePath = finalCover,
            IconPath = iconPath,
            HeroImagePath = finalHero,
            LogoImagePath = logoPath,
        };
    }

    public static string? TryExtractExeIconToPng(string? exeFullPath, string artworkDir)
    {
        if (string.IsNullOrWhiteSpace(exeFullPath) || !File.Exists(exeFullPath))
        {
            return null;
        }

        // Guard against Windows returning the generic default application icon when an executable
        // embeds zero Win32 RT_GROUP_ICON resources (e.g. bundled CLI/archive utilities).
        if (!PeBinaryInspector.HasEmbeddedIconResource(exeFullPath))
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(artworkDir);
            string destPath = Path.Combine(artworkDir, "icon.png");

            using Bitmap? highResBmp = TryExtractShellImageListIconBitmap(exeFullPath);
            if (highResBmp is not null)
            {
                highResBmp.Save(destPath, ImageFormat.Png);
                return destPath;
            }

            using Icon? associatedIcon = Icon.ExtractAssociatedIcon(exeFullPath);
            if (associatedIcon is null)
            {
                return null;
            }

            using Bitmap bmp = associatedIcon.ToBitmap();
            bmp.Save(destPath, ImageFormat.Png);
            return destPath;
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap? TryExtractShellImageListIconBitmap(string exeFullPath)
    {
        if (!TryGetSystemIconIndex(exeFullPath, out int iconIndex))
        {
            return null;
        }

        // 1. Prefer SHIL_JUMBO (256x256) when the executable embeds a genuinely high-resolution icon.
        Bitmap? jumboBmp = TryGetIconBitmapFromShellImageList(iconIndex, ShilJumbo);
        if (jumboBmp is not null)
        {
            if (TryMeasureOpaqueBounds(jumboBmp, out Rectangle jumboBounds))
            {
                bool isSmallIconPaddedInJumboCorner =
                    jumboBmp.Width >= 128
                    && jumboBounds.Right <= jumboBmp.Width / 2
                    && jumboBounds.Bottom <= jumboBmp.Height / 2
                    && jumboBounds.Width <= 64
                    && jumboBounds.Height <= 64;

                if (!isSmallIconPaddedInJumboCorner)
                {
                    return jumboBmp;
                }
            }

            // EXE only carries a small icon (Windows places it in the top-left corner of the 256x256 JUMBO slot).
            // Fall through to SHIL_EXTRALARGE (48x48) or cleanly crop the padded JUMBO region.
            Bitmap? extraLargeBmp = TryGetIconBitmapFromShellImageList(iconIndex, ShilExtraLarge);
            if (extraLargeBmp is not null)
            {
                jumboBmp.Dispose();
                return NormalizePaddedIconBitmap(extraLargeBmp);
            }

            return NormalizePaddedIconBitmap(jumboBmp);
        }

        // 2. Fallback to SHIL_EXTRALARGE (48x48) if SHIL_JUMBO is unavailable.
        Bitmap? xlFallback = TryGetIconBitmapFromShellImageList(iconIndex, ShilExtraLarge);
        return xlFallback is null ? null : NormalizePaddedIconBitmap(xlFallback);
    }

    private static unsafe bool TryGetSystemIconIndex(string exeFullPath, out int iconIndex)
    {
        iconIndex = -1;
        SHFILEINFOW shfi = default;
        nint result = SHGetFileInfoW(exeFullPath, 0, &shfi, (uint)sizeof(SHFILEINFOW), ShgfiSysIconIndex);
        if (result == nint.Zero || shfi.iIcon < 0)
        {
            return false;
        }

        iconIndex = shfi.iIcon;
        return true;
    }

    private static unsafe Bitmap? TryGetIconBitmapFromShellImageList(int iconIndex, int shilSize)
    {
        nint imageListPtr = nint.Zero;
        nint hIcon = nint.Zero;
        try
        {
            int hr = SHGetImageList(shilSize, in IidIImageList, out imageListPtr);
            if (hr != 0 || imageListPtr == nint.Zero)
            {
                return null;
            }

            // IImageList (GUID 46EB5926-582E-4017-9FDF-E8998DAA0950) vtable layout:
            // [0] QueryInterface, [1] AddRef, [2] Release, [3..9] list ops, [10] GetIcon(int i, uint flags, out nint picon).
            nint* vtable = *(nint**)imageListPtr;
            var getIcon = (delegate* unmanaged[Stdcall]<nint, int, uint, nint*, int>)vtable[10];
            int iconHr = getIcon(imageListPtr, iconIndex, IldTransparent | IldImage, &hIcon);
            if (iconHr != 0 || hIcon == nint.Zero)
            {
                return null;
            }

            using Icon managedIcon = Icon.FromHandle(hIcon);
            return managedIcon.ToBitmap();
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hIcon != nint.Zero)
            {
                _ = DestroyIcon(hIcon);
            }

            if (imageListPtr != nint.Zero)
            {
                nint* vtable = *(nint**)imageListPtr;
                var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtable[2];
                _ = release(imageListPtr);
            }
        }
    }

    private static Bitmap NormalizePaddedIconBitmap(Bitmap source)
    {
        if (!TryMeasureOpaqueBounds(source, out Rectangle bounds))
        {
            return source;
        }

        // If Windows Shell placed a smaller icon in the top-left corner of a larger slot, crop to a centered square.
        bool isTopLeftPadded = bounds.Right < (int)(source.Width * 0.78)
                               && bounds.Bottom < (int)(source.Height * 0.78);
        if (!isTopLeftPadded)
        {
            return source;
        }

        int side = Math.Max(bounds.Width, bounds.Height);
        side = Math.Clamp(side, 16, Math.Min(source.Width, source.Height));
        int destX = (side - bounds.Width) / 2;
        int destY = (side - bounds.Height) / 2;

        var cropped = new Bitmap(side, side, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(cropped))
        {
            g.Clear(Color.Transparent);
            g.DrawImage(
                source,
                new Rectangle(destX, destY, bounds.Width, bounds.Height),
                bounds,
                GraphicsUnit.Pixel);
        }

        source.Dispose();
        return cropped;
    }

    private static unsafe bool TryMeasureOpaqueBounds(Bitmap bitmap, out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        if (bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return false;
        }

        BitmapData? data = null;
        try
        {
            data = bitmap.LockBits(
                new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                ImageLockMode.ReadOnly,
                PixelFormat.Format32bppArgb);

            int minX = bitmap.Width;
            int minY = bitmap.Height;
            int maxX = -1;
            int maxY = -1;

            byte* scan0 = (byte*)data.Scan0;
            int stride = data.Stride;
            for (int y = 0; y < bitmap.Height; y++)
            {
                byte* row = scan0 + (y * stride);
                for (int x = 0; x < bitmap.Width; x++)
                {
                    byte alpha = row[(x * 4) + 3];
                    if (alpha > 8)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            if (maxX < minX || maxY < minY)
            {
                return false;
            }

            bounds = Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
            return true;
        }
        finally
        {
            if (data is not null)
            {
                bitmap.UnlockBits(data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct SHFILEINFOW
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        public fixed char szDisplayName[260];
        public fixed char szTypeName[80];
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHGetFileInfoW", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial nint SHGetFileInfoW(
        string pszPath,
        uint dwFileAttributes,
        SHFILEINFOW* psfi,
        uint cbFileInfo,
        uint uFlags);

    [LibraryImport("shell32.dll", EntryPoint = "SHGetImageList")]
    private static partial int SHGetImageList(int iImageList, in Guid riid, out nint ppvObj);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint hIcon);

    private static string? TryExtractMappedZipAsset(
        ZipArchive archive,
        Dictionary<string, string> resourceMap,
        ReadOnlySpan<string> candidateKeys,
        string artworkDir,
        string outputStem)
    {
        foreach (string key in candidateKeys)
        {
            if (!resourceMap.TryGetValue(key, out string? entryRef) || string.IsNullOrWhiteSpace(entryRef))
            {
                continue;
            }

            var entry = FindZipEntry(archive, entryRef);
            if (entry is null || entry.Length <= 0)
            {
                continue;
            }

            string ext = Path.GetExtension(entry.Name);
            if (string.IsNullOrWhiteSpace(ext))
            {
                ext = ".png";
            }

            string destPath = Path.Combine(artworkDir, outputStem + ext.ToLowerInvariant());
            using var src = entry.Open();
            using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            src.CopyTo(dst);
            return destPath;
        }

        return null;
    }

    private static ZipArchiveEntry? FindZipEntry(ZipArchive archive, string targetPathOrName)
    {
        string normalized = targetPathOrName.Replace('\\', '/').TrimStart('/');
        string fileNameOnly = Path.GetFileName(normalized);

        foreach (var entry in archive.Entries)
        {
            string entryNorm = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (string.Equals(entryNorm, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        foreach (var entry in archive.Entries)
        {
            if (string.Equals(entry.Name, fileNameOnly, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    private static string? TryCopyGogIcoFallback(string installDir, string? gogGameId, string artworkDir)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(gogGameId))
            {
                string exactIco = Path.Combine(installDir, $"goggame-{gogGameId}.ico");
                if (File.Exists(exactIco))
                {
                    string dest = Path.Combine(artworkDir, "icon.ico");
                    File.Copy(exactIco, dest, overwrite: true);
                    return dest;
                }
            }

            foreach (string icoFile in Directory.EnumerateFiles(installDir, "goggame-*.ico", SearchOption.TopDirectoryOnly))
            {
                string dest = Path.Combine(artworkDir, "icon.ico");
                File.Copy(icoFile, dest, overwrite: true);
                return dest;
            }
        }
        catch
        {
            // Ignore IO errors on read-only media.
        }

        return null;
    }

    private static string? TryCopyExistingLocalImage(
        string installDir,
        string artworkDir,
        string targetStem,
        ReadOnlySpan<string> candidateFileStems)
    {
        string[] extensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];
        try
        {
            foreach (string stem in candidateFileStems)
            {
                foreach (string ext in extensions)
                {
                    string candidate = Path.Combine(installDir, stem + ext);
                    if (File.Exists(candidate))
                    {
                        string dest = Path.Combine(artworkDir, targetStem + ext);
                        File.Copy(candidate, dest, overwrite: true);
                        return dest;
                    }
                }
            }
        }
        catch
        {
            // Ignore inaccessible files.
        }

        return null;
    }

    private async Task<(string? HeaderImageUrl, string? BackgroundImageUrl)> TryFetchSteamAppDetailsArtworkUrlsAsync(
        int appId,
        TimeSpan perAttemptTimeout,
        HashSet<string>? timedOutHosts,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return (null, null);
        }

        string url = $"https://store.steampowered.com/api/appdetails?appids={appId.ToString(CultureInfo.InvariantCulture)}&filters=basic";
        string? host = Uri.TryCreate(url, UriKind.Absolute, out Uri? parsedUri) ? parsedUri.Host : null;
        if (!string.IsNullOrWhiteSpace(host) && timedOutHosts?.Contains(host) == true)
        {
            return (null, null);
        }

        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (perAttemptTimeout > TimeSpan.Zero)
        {
            attemptCts.CancelAfter(perAttemptTimeout);
        }

        try
        {
            using var response = await _httpClient.GetAsync(url, attemptCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (null, null);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(attemptCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(stream);
            string key = appId.ToString(CultureInfo.InvariantCulture);
            if (doc.RootElement.TryGetProperty(key, out var appEntry)
                && appEntry.TryGetProperty("success", out var okProp)
                && okProp.ValueKind == JsonValueKind.True
                && appEntry.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object)
            {
                string? headerUrl = NormalizeProtocolRelativeUrl(
                    TryGetJsonString(data, "header_image")
                    ?? TryGetJsonString(data, "capsule_image"));
                string? bgUrl = NormalizeProtocolRelativeUrl(
                    TryGetJsonString(data, "background_raw")
                    ?? TryGetJsonString(data, "background"));
                return (headerUrl, bgUrl);
            }
        }
        catch (OperationCanceledException ex)
        {
            if (!cancellationToken.IsCancellationRequested && !string.IsNullOrWhiteSpace(host))
            {
                timedOutHosts?.Add(host);
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Steam appdetails artwork lookup timed out for AppId {AppId}.", appId);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Steam appdetails artwork lookup skipped for AppId {AppId}.", appId);
            }
        }

        return (null, null);
    }

    private async Task<string?> TryDownloadFirstAvailableImageAsync(
        IReadOnlyList<string> urls,
        string artworkDir,
        string outputStem,
        TimeSpan perAttemptTimeout,
        HashSet<string>? timedOutHosts,
        CancellationToken cancellationToken)
    {
        for (int i = 0; i < urls.Count; i++)
        {
            string url = urls[i];
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            string? host = Uri.TryCreate(url, UriKind.Absolute, out Uri? parsedUri) ? parsedUri.Host : null;
            if (!string.IsNullOrWhiteSpace(host) && timedOutHosts?.Contains(host) == true)
            {
                continue;
            }

            // Enforce perAttemptTimeout on EVERY attempt (including the last URL) so a stalled mirror
            // never exhausts the outer timeout and starves downstream fallbacks (e.g. Steam appdetails).
            using var attemptCts = perAttemptTimeout > TimeSpan.Zero
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            if (attemptCts is not null)
            {
                attemptCts.CancelAfter(perAttemptTimeout);
            }

            CancellationToken effectiveCt = attemptCts?.Token ?? cancellationToken;
            try
            {
                using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, effectiveCt)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                string? mediaType = response.Content.Headers.ContentType?.MediaType;
                if (mediaType is not null && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                byte[] bytes = await response.Content.ReadAsByteArrayAsync(effectiveCt).ConfigureAwait(false);
                if (bytes.Length < 256)
                {
                    continue;
                }

                Directory.CreateDirectory(artworkDir);
                string ext = GuessImageExtension(url, mediaType);
                string destPath = Path.Combine(artworkDir, outputStem + ext);
                await File.WriteAllBytesAsync(destPath, bytes, effectiveCt).ConfigureAwait(false);
                return destPath;
            }
            catch (OperationCanceledException)
            {
                if (!cancellationToken.IsCancellationRequested && !string.IsNullOrWhiteSpace(host))
                {
                    timedOutHosts?.Add(host);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                // Try next mirror URL cleanly.
            }
        }

        return null;
    }

    private static string GuessImageExtension(string url, string? mediaType)
    {
        if (string.Equals(mediaType, "image/png", StringComparison.OrdinalIgnoreCase))
        {
            return ".png";
        }

        if (string.Equals(mediaType, "image/webp", StringComparison.OrdinalIgnoreCase))
        {
            return ".webp";
        }

        try
        {
            var uri = new Uri(url);
            string ext = Path.GetExtension(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(ext) && ext.Length <= 5)
            {
                return ext.ToLowerInvariant();
            }
        }
        catch
        {
            // Ignore URI parse failure.
        }

        return ".jpg";
    }

    private static string? NormalizeProtocolRelativeUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return null;
        }

        string trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return "https:" + trimmed;
        }

        return trimmed.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? trimmed : null;
    }

    private static string? TryGetJsonString(JsonElement obj, string propName) =>
        obj.TryGetProperty(propName, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;

    internal static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(6),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SpawnLauncher/1.0 (Windows NT 10.0; Win64; x64)");
        return client;
    }
}
