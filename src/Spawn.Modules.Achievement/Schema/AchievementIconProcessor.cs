using System.Globalization;
using System.Security.Cryptography;
using SkiaSharp;
using Spawn.Contracts;
using Spawn.Core;

namespace Spawn.Modules.Achievement;

/// <summary>
/// Downloads/caches achievement color icons and synthesizes ITU-R BT.709 (Rec.709) grayscale locked icons via <see cref="SkiaSharp"/>
/// whenever a game omits <c>icongray</c> or uploads an identical color image as its gray icon.
/// </summary>
public sealed class AchievementIconProcessor(SpawnPaths paths)
{
    public const string SteamPrimaryCommunityAssetsBaseUrl = "https://shared.fastly.steamstatic.com/community_assets/images/apps";
    public const string SteamSecondaryCommunityAssetsBaseUrl = "https://shared.akamai.steamstatic.com/community_assets/images/apps";
    private const string SteamLegacyCommunityPublicBaseUrl = "https://cdn.akamai.steamstatic.com/steamcommunity/public/images/apps";

    private static readonly HashSet<string> KnownSteamAchievementIconHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "shared.fastly.steamstatic.com",
        "shared.akamai.steamstatic.com",
        "steamcdn-a.akamaihd.net",
        "cdn.akamai.steamstatic.com",
        "cdn.cloudflare.steamstatic.com",
        "cdn.fastly.steamstatic.com",
        "media.steampowered.com",
    };

    private static readonly string[] SteamAchievementPathPrefixes =
    [
        "/community_assets/images/apps/",
        "/steamcommunity/public/images/apps/",
    ];

    // Rec.709 luminance weights (0.2126 R + 0.7152 G + 0.0722 B) slightly dimmed (0.78x) for clear locked distinction, alpha * 0.90
    private static readonly float[] Rec709GrayscaleColorMatrix =
    [
        0.2126f * 0.78f, 0.7152f * 0.78f, 0.0722f * 0.78f, 0f, 0f,
        0.2126f * 0.78f, 0.7152f * 0.78f, 0.0722f * 0.78f, 0f, 0f,
        0.2126f * 0.78f, 0.7152f * 0.78f, 0.0722f * 0.78f, 0f, 0f,
        0f,              0f,              0f,              0.90f, 0f,
    ];

    private const string FallbackSubdirectoryName = "_fallback";
    private static readonly Lock FallbackBadgeLock = new();

    internal bool IsIsolatedOverride => paths.IsIsolatedOverride;

    public Task<IReadOnlyList<AchievementDefinitionDto>> CacheAndProcessIconsAsync(
        string schemaKey,
        IReadOnlyList<AchievementDefinitionDto> definitions,
        HttpClient httpClient,
        bool allowNetworkDownloads = true,
        CancellationToken cancellationToken = default) =>
        CacheAndProcessIconsAsync(schemaKey, definitions, httpClient, allowNetworkDownloads, forceRefresh: false, cancellationToken);

    public async Task<IReadOnlyList<AchievementDefinitionDto>> CacheAndProcessIconsAsync(
        string schemaKey,
        IReadOnlyList<AchievementDefinitionDto> definitions,
        HttpClient httpClient,
        bool allowNetworkDownloads,
        bool forceRefresh,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaKey);
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(httpClient);

        if (definitions.Count == 0)
        {
            return definitions;
        }

        string iconDir = paths.GetAchievementIconDirectory(schemaKey);
        var updated = new AchievementDefinitionDto[definitions.Count];

        // Bounded concurrency (max 16 concurrent HTTP/2 icon fetches for 200+ achievement titles like Vampire Survivors)
        using var gate = new SemaphoreSlim(16, 16);
        var tasks = definitions.Select(async (def, idx) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                updated[idx] = await ProcessSingleDefinitionIconAsync(
                    iconDir, def, httpClient, allowNetworkDownloads, forceRefresh, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return updated;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="path"/> points to a shared procedural offline fallback badge
    /// rather than a real cached per-achievement icon (<c>{safeApi}_color.png</c> / <c>{safeApi}_gray.png</c>).
    /// </summary>
    public static bool IsFallbackPlaceholderPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string normalized = path.Replace('/', '\\');
        return normalized.Contains($@"\{FallbackSubdirectoryName}\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <see langword="true"/> when any definition points to a shared procedural offline fallback badge
    /// or references a cached local icon file that is missing from disk.
    /// </summary>
    public static bool NeedsIconRepair(IReadOnlyList<AchievementDefinitionDto>? definitions) =>
        CountBrokenIcons(definitions) > 0;

    /// <summary>
    /// Counts how many color/gray icon slots across <paramref name="definitions"/> currently point to a
    /// procedural offline fallback badge or a missing local cache file.
    /// </summary>
    public static int CountBrokenIcons(IReadOnlyList<AchievementDefinitionDto>? definitions)
    {
        if (definitions is null || definitions.Count == 0)
        {
            return 0;
        }

        int broken = 0;
        foreach (var def in definitions)
        {
            if (NeedsSingleIconRepair(def.IconPath))
            {
                broken++;
            }

            if (NeedsSingleIconRepair(def.IconGrayPath))
            {
                broken++;
            }
        }

        return broken;
    }

    /// <summary>
    /// Builds a canonical modern Steam community_assets achievement icon URL from either a bare icon filename/hash
    /// or an existing Steam CDN URL (upgrading legacy <c>steamcdn-a.akamaihd.net</c> / <c>cdn.akamai.steamstatic.com</c>
    /// <c>/steamcommunity/public/images/apps/</c> URLs that return HTTP 404 on newer Steam apps).
    /// Non-Steam URLs (e.g., GOG or test hosts) are returned unchanged.
    /// </summary>
    public static string? BuildCanonicalSteamAchievementIconUrl(int appId, string? iconHashOrUrl)
    {
        if (string.IsNullOrWhiteSpace(iconHashOrUrl))
        {
            return null;
        }

        string trimmed = iconHashOrUrl.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalizeSteamAchievementIconUrl(trimmed);
        }

        if (appId <= 0)
        {
            return null;
        }

        string normalized = trimmed.Replace('\\', '/').TrimStart('/');
        string appIdStr = appId.ToString(CultureInfo.InvariantCulture);
        foreach (string prefix in SteamAchievementPathPrefixes)
        {
            string relPrefix = $"{prefix.TrimStart('/')}{appIdStr}/";
            if (normalized.StartsWith(relPrefix, StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized[relPrefix.Length..].TrimStart('/');
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(normalized) || normalized.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        return $"{SteamPrimaryCommunityAssetsBaseUrl}/{appIdStr}/{normalized}";
    }

    /// <summary>
    /// Rewrites recognized Steam achievement icon CDN URLs to the modern primary
    /// <c>shared.fastly.steamstatic.com/community_assets/images/apps/&lt;appId&gt;/&lt;file&gt;</c> endpoint.
    /// Non-Steam URLs are returned unchanged.
    /// </summary>
    public static string? CanonicalizeSteamAchievementIconUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        string trimmed = url.Trim();
        if (TryParseSteamAchievementIconUrl(trimmed, out int appId, out string iconFileName))
        {
            return $"{SteamPrimaryCommunityAssetsBaseUrl}/{appId.ToString(CultureInfo.InvariantCulture)}/{iconFileName}";
        }

        return trimmed;
    }

    /// <summary>
    /// Expands a recognized Steam achievement icon URL into an ordered, deduplicated CDN mirror list
    /// (<c>shared.fastly</c> -&gt; <c>shared.akamai</c> -&gt; original URL -&gt; legacy <c>cdn.akamai</c>).
    /// Non-Steam URLs return a single-element list containing only the original URL.
    /// </summary>
    public static IReadOnlyList<string> EnumerateCandidateDownloadUrls(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return [];
        }

        string trimmed = url.Trim();
        if (!TryParseSteamAchievementIconUrl(trimmed, out int appId, out string iconFileName))
        {
            return [trimmed];
        }

        string appIdStr = appId.ToString(CultureInfo.InvariantCulture);
        var candidates = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string candidate)
        {
            if (seen.Add(candidate))
            {
                candidates.Add(candidate);
            }
        }

        Add($"{SteamPrimaryCommunityAssetsBaseUrl}/{appIdStr}/{iconFileName}");
        Add($"{SteamSecondaryCommunityAssetsBaseUrl}/{appIdStr}/{iconFileName}");
        Add(trimmed);
        Add($"{SteamLegacyCommunityPublicBaseUrl}/{appIdStr}/{iconFileName}");
        return candidates;
    }

    public static bool TryParseSteamAchievementIconUrl(string? url, out int appId, out string iconFileName)
    {
        appId = 0;
        iconFileName = string.Empty;

        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)
            || (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && !uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            || !KnownSteamAchievementIconHosts.Contains(uri.Host))
        {
            return false;
        }

        string path = uri.AbsolutePath;
        foreach (string prefix in SteamAchievementPathPrefixes)
        {
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string remainder = path[prefix.Length..];
            int slash = remainder.IndexOf('/');
            if (slash <= 0 || slash >= remainder.Length - 1)
            {
                return false;
            }

            string appIdPart = remainder[..slash];
            string filePart = remainder[(slash + 1)..].TrimStart('/');
            if (int.TryParse(appIdPart, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedAppId)
                && parsedAppId > 0
                && !string.IsNullOrWhiteSpace(filePart)
                && !filePart.Contains("..", StringComparison.Ordinal))
            {
                appId = parsedAppId;
                iconFileName = filePart;
                return true;
            }

            return false;
        }

        return false;
    }

    private static bool NeedsSingleIconRepair(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (IsFallbackPlaceholderPath(path))
        {
            return true;
        }

        if (!path.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && !File.Exists(path))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Converts encoded color image bytes (PNG/JPEG/BMP/WebP) into a Rec.709 grayscale PNG byte array using <see cref="SkiaSharp"/>.
    /// </summary>
    public static byte[]? SynthesizeRec709GrayscalePng(ReadOnlySpan<byte> colorImageBytes)
    {
        if (colorImageBytes.IsEmpty)
        {
            return null;
        }

        try
        {
            using var sourceBitmap = SKBitmap.Decode(colorImageBytes);
            if (sourceBitmap is null || sourceBitmap.Width <= 0 || sourceBitmap.Height <= 0)
            {
                return null;
            }

            var info = new SKImageInfo(sourceBitmap.Width, sourceBitmap.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var grayBitmap = new SKBitmap(info);
            using (var canvas = new SKCanvas(grayBitmap))
            {
                canvas.Clear(SKColors.Transparent);
                using var paint = new SKPaint
                {
                    IsAntialias = true,
                    ColorFilter = SKColorFilter.CreateColorMatrix(Rec709GrayscaleColorMatrix),
                };
                canvas.DrawBitmap(sourceBitmap, 0, 0, paint);
            }

            using var image = SKImage.FromBitmap(grayBitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 95);
            return encoded?.ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Generates a clean 64x64 procedural vector badge PNG when offline and no remote/local icon is available.
    /// </summary>
    public static byte[] GenerateProceduralFallbackBadgePng(bool grayscale, bool isRare = false)
    {
        var info = new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap(info);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.Transparent);
            SKColor bg = grayscale
                ? new SKColor(58, 62, 68)
                : (isRare ? new SKColor(108, 62, 198) : new SKColor(34, 114, 212));
            SKColor fg = grayscale
                ? new SKColor(150, 155, 162)
                : (isRare ? new SKColor(255, 218, 106) : new SKColor(255, 255, 255));

            using var bgPaint = new SKPaint { IsAntialias = true, Color = bg, Style = SKPaintStyle.Fill };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(2, 2, 62, 62), 12, 12), bgPaint);

            using var ringPaint = new SKPaint
            {
                IsAntialias = true,
                Color = fg.WithAlpha(grayscale ? (byte)90 : (byte)210),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3f,
            };
            canvas.DrawCircle(32, 32, 16, ringPaint);
        }

        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 95);
        return data.ToArray();
    }

    private static async Task<AchievementDefinitionDto> ProcessSingleDefinitionIconAsync(
        string iconDir,
        AchievementDefinitionDto def,
        HttpClient httpClient,
        bool allowNetworkDownloads,
        bool forceRefresh,
        CancellationToken ct)
    {
        string safeApi = SanitizeFileStem(def.ApiName);
        string colorPath = Path.Combine(iconDir, $"{safeApi}_color.png");
        string grayPath = Path.Combine(iconDir, $"{safeApi}_gray.png");

        byte[]? colorBytes = null;
        if (!forceRefresh && File.Exists(colorPath))
        {
            colorBytes = await ResilientFileReader.ReadSharedBytesWithRetryAsync(colorPath, ct).ConfigureAwait(false);
        }

        if (colorBytes is null || colorBytes.Length == 0)
        {
            byte[]? fetchedColor = await ResolveSourceImageBytesAsync(def.IconPath, httpClient, allowNetworkDownloads, ct).ConfigureAwait(false);
            if (fetchedColor is { Length: > 0 })
            {
                colorBytes = NormalizeToPngBytes(fetchedColor) ?? fetchedColor;
                await WriteBytesAtomicallyAsync(colorPath, colorBytes, ct).ConfigureAwait(false);
            }
            else if (forceRefresh && File.Exists(colorPath))
            {
                // Preserve existing valid cached icon if force-refresh failed offline.
                colorBytes = await ResilientFileReader.ReadSharedBytesWithRetryAsync(colorPath, ct).ConfigureAwait(false);
            }
        }

        byte[]? grayBytes = null;
        if (!forceRefresh && File.Exists(grayPath))
        {
            grayBytes = await ResilientFileReader.ReadSharedBytesWithRetryAsync(grayPath, ct).ConfigureAwait(false);
        }

        if (grayBytes is null || grayBytes.Length == 0)
        {
            bool sameUrlAsColor = !string.IsNullOrWhiteSpace(def.IconPath)
                                 && string.Equals(def.IconPath, def.IconGrayPath, StringComparison.OrdinalIgnoreCase);

            byte[]? candidateGray = null;
            if (!sameUrlAsColor && !string.IsNullOrWhiteSpace(def.IconGrayPath))
            {
                candidateGray = await ResolveSourceImageBytesAsync(def.IconGrayPath, httpClient, allowNetworkDownloads, ct).ConfigureAwait(false);
            }

            bool identicalToColor = candidateGray is { Length: > 0 }
                                    && colorBytes is { Length: > 0 }
                                    && CryptographicOperations.FixedTimeEquals(
                                        SHA256.HashData(candidateGray),
                                        SHA256.HashData(colorBytes));

            if (candidateGray is { Length: > 0 } && !identicalToColor)
            {
                grayBytes = NormalizeToPngBytes(candidateGray) ?? candidateGray;
            }
            else if (colorBytes is { Length: > 0 })
            {
                grayBytes = SynthesizeRec709GrayscalePng(colorBytes);
            }

            if (grayBytes is { Length: > 0 })
            {
                await WriteBytesAtomicallyAsync(grayPath, grayBytes, ct).ConfigureAwait(false);
            }
            else if (forceRefresh && File.Exists(grayPath))
            {
                grayBytes = await ResilientFileReader.ReadSharedBytesWithRetryAsync(grayPath, ct).ConfigureAwait(false);
            }
        }

        // CRITICAL: Never write procedural fallback badges into the formal `{safeApi}_color.png` / `{safeApi}_gray.png` cache paths!
        // Keep formal paths clean so a later online sync automatically downloads real icons, while pointing offline UI rendering
        // to an isolated shared fallback badge under `_fallback/`.
        string? effectiveColorPath = File.Exists(colorPath)
            ? colorPath
            : EnsureSharedFallbackBadgePath(iconDir, grayscale: false, isRare: def.IsRare);

        string? effectiveGrayPath = File.Exists(grayPath)
            ? grayPath
            : EnsureSharedFallbackBadgePath(iconDir, grayscale: true, isRare: def.IsRare);

        return def with
        {
            IconPath = effectiveColorPath,
            IconGrayPath = effectiveGrayPath,
        };
    }

    private static string EnsureSharedFallbackBadgePath(
        string iconDir,
        bool grayscale,
        bool isRare)
    {
        string fallbackDir = Path.Combine(iconDir, FallbackSubdirectoryName);
        string stem = isRare ? "rare" : "default";
        string variant = grayscale ? "gray" : "color";
        string targetPath = Path.Combine(fallbackDir, $"{stem}_{variant}.png");

        if (File.Exists(targetPath))
        {
            return targetPath;
        }

        lock (FallbackBadgeLock)
        {
            if (File.Exists(targetPath))
            {
                return targetPath;
            }

            Directory.CreateDirectory(fallbackDir);
            byte[] badgeBytes = GenerateProceduralFallbackBadgePng(grayscale: grayscale, isRare: isRare);
            string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tempPath, badgeBytes);
            File.Move(tempPath, targetPath, overwrite: true);
        }

        return targetPath;
    }

    private static async Task<byte[]?> ResolveSourceImageBytesAsync(
        string? urlOrPath,
        HttpClient httpClient,
        bool allowNetworkDownloads,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(urlOrPath) || IsFallbackPlaceholderPath(urlOrPath))
        {
            return null;
        }

        if (urlOrPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || urlOrPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!allowNetworkDownloads)
            {
                return null;
            }

            IReadOnlyList<string> candidates = EnumerateCandidateDownloadUrls(urlOrPath);
            bool validateDecodedImage = candidates.Count > 1;

            foreach (string candidateUrl in candidates)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(6));
                    using var resp = await httpClient.GetAsync(candidateUrl, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        continue;
                    }

                    byte[] payload = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                    if (payload.Length == 0)
                    {
                        continue;
                    }

                    if (validateDecodedImage && !IsDecodableImage(payload))
                    {
                        continue;
                    }

                    return payload;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Try the next CDN mirror on timeout/transient failure.
                }
            }

            return null;
        }

        if (File.Exists(urlOrPath))
        {
            return await ResilientFileReader.ReadSharedBytesWithRetryAsync(urlOrPath, ct).ConfigureAwait(false);
        }

        return null;
    }

    private static bool IsDecodableImage(ReadOnlySpan<byte> encodedBytes)
    {
        if (encodedBytes.IsEmpty)
        {
            return false;
        }

        try
        {
            using var bmp = SKBitmap.Decode(encodedBytes);
            return bmp is { Width: > 0, Height: > 0 };
        }
        catch
        {
            return false;
        }
    }

    private static byte[]? NormalizeToPngBytes(ReadOnlySpan<byte> encodedBytes)
    {
        try
        {
            using var bmp = SKBitmap.Decode(encodedBytes);
            if (bmp is null)
            {
                return null;
            }

            using var img = SKImage.FromBitmap(bmp);
            using var png = img.Encode(SKEncodedImageFormat.Png, 95);
            return png?.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static async Task WriteBytesAtomicallyAsync(string targetPath, byte[] bytes, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllBytesAsync(tempPath, bytes, ct).ConfigureAwait(false);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    private static string SanitizeFileStem(string raw)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var chars = raw.Select(c => Array.IndexOf(invalid, c) >= 0 || c is ':' or '/' or '\\' ? '_' : c).ToArray();
        string s = new string(chars).Trim();
        return s.Length > 0 ? s : "ach";
    }
}
