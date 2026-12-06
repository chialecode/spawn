using System.Text;
using Spawn.Contracts;

namespace Spawn.Modules.Launcher;

/// <summary>
/// Pure engine-detection, curated quick launch-argument presets, and deduped argument-token toggling helpers.
/// </summary>
public static class LaunchArgumentHelper
{
    private static readonly IReadOnlyList<QuickLaunchArgumentPreset> UnrealPresets =
    [
        new("-culture=zh-Hans", "简体中文", "尝试以简体中文启动虚幻引擎界面（若游戏读取语言配置，请优先使用下方语言切换）", GameEngineKind.Unreal),
        new("-culture=zh-Hant", "繁體中文", "尝试以繁體中文启动虚幻引擎界面", GameEngineKind.Unreal),
        new("-dx11", "DirectX 11", "强制使用 DirectX 11 渲染，适合排查闪退或画面异常", GameEngineKind.Unreal),
        new("-dx12", "DirectX 12", "强制使用 DirectX 12 渲染", GameEngineKind.Unreal),
        new("-windowed", "窗口模式", "以窗口模式启动游戏", GameEngineKind.Unreal),
        new("-noborder", "无边框窗口", "以无边框窗口模式启动游戏", GameEngineKind.Unreal),
    ];

    private static readonly IReadOnlyList<QuickLaunchArgumentPreset> UnityPresets =
    [
        new("-screen-fullscreen 0", "窗口模式", "强制游戏以窗口模式启动", GameEngineKind.Unity),
        new("-popupwindow", "无边框窗口", "以无边框窗口模式启动游戏", GameEngineKind.Unity),
        new("-force-d3d11", "DirectX 11", "强制使用 DirectX 11 渲染", GameEngineKind.Unity),
        new("-force-vulkan", "Vulkan", "强制使用 Vulkan 渲染", GameEngineKind.Unity),
    ];

    private static readonly IReadOnlyList<QuickLaunchArgumentPreset> SourcePresets =
    [
        new("-language schinese", "简体中文", "以简体中文启动 Source 引擎游戏", GameEngineKind.Source),
        new("-novid", "跳过开场动画", "启动时跳过开场品牌视频", GameEngineKind.Source),
        new("-windowed", "窗口模式", "以窗口模式启动游戏", GameEngineKind.Source),
    ];

    private static readonly IReadOnlyList<QuickLaunchArgumentPreset> GenericPresets =
    [
        new("-windowed", "窗口模式", "尝试以窗口模式启动游戏", GameEngineKind.Unknown),
        new("-noborder", "无边框窗口", "尝试以无边框窗口模式启动游戏", GameEngineKind.Unknown),
        new("-dx11", "DirectX 11", "尝试强制使用 DirectX 11 渲染", GameEngineKind.Unknown),
        new("-novid", "跳过开场动画", "尝试跳过开场视频", GameEngineKind.Unknown),
    ];

    /// <summary>
    /// Detects the game engine family from offline directory layout markers (Unreal Engine 4/5, Unity, Source/Source 2).
    /// </summary>
    public static GameEngineKind DetectEngineKind(string? installDir)
    {
        if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
        {
            return GameEngineKind.Unknown;
        }

        if (GameEngineInspector.TryDetectUnrealProjectName(installDir) is not null
            || (Directory.Exists(Path.Combine(installDir, "Engine"))
                && Directory.Exists(Path.Combine(installDir, "Engine", "Binaries"))))
        {
            return GameEngineKind.Unreal;
        }

        if (GameEngineInspector.TryReadUnityAppInfo(installDir) is not null
            || File.Exists(Path.Combine(installDir, "UnityPlayer.dll"))
            || HasUnityDataDirectory(installDir))
        {
            return GameEngineKind.Unity;
        }

        if (HasSourceEngineMarkers(installDir))
        {
            return GameEngineKind.Source;
        }

        return GameEngineKind.Unknown;
    }

    public static IReadOnlyList<QuickLaunchArgumentPreset> GetQuickLaunchPresets(GameEngineKind engineKind) =>
        engineKind switch
        {
            GameEngineKind.Unreal => UnrealPresets,
            GameEngineKind.Unity => UnityPresets,
            GameEngineKind.Source => SourcePresets,
            _ => GenericPresets,
        };

    public static string GetEngineDisplayName(GameEngineKind engineKind) =>
        engineKind switch
        {
            GameEngineKind.Unreal => "虚幻引擎",
            GameEngineKind.Unity => "Unity 引擎",
            GameEngineKind.Source => "Source 引擎",
            _ => "通用",
        };

    /// <summary>
    /// Splits a command-line argument string into whitespace-delimited tokens while keeping quoted segments intact.
    /// </summary>
    public static IReadOnlyList<string> SplitArguments(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return [];
        }

        var tokens = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < arguments.Length; i++)
        {
            char ch = arguments[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                current.Append(ch);
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="presetToken"/> (single-word or multi-word flag such as
    /// <c>-screen-fullscreen 0</c>) already exists in <paramref name="currentArguments"/>.
    /// </summary>
    public static bool ContainsLaunchArgumentToken(string? currentArguments, string? presetToken)
    {
        IReadOnlyList<string> presetParts = SplitArguments(presetToken);
        if (presetParts.Count == 0)
        {
            return false;
        }

        IReadOnlyList<string> tokens = SplitArguments(currentArguments);
        return IndexOfSubsequence(tokens, presetParts, 0) >= 0;
    }

    /// <summary>
    /// Toggles <paramref name="presetToken"/> inside <paramref name="currentArguments"/>:
    /// removes all occurrences when already present, or appends a single copy when absent.
    /// </summary>
    public static string ToggleLaunchArgumentToken(string? currentArguments, string? presetToken)
    {
        IReadOnlyList<string> tokens = SplitArguments(currentArguments);
        IReadOnlyList<string> presetParts = SplitArguments(presetToken);
        if (presetParts.Count == 0)
        {
            return string.Join(' ', tokens);
        }

        var output = new List<string>(tokens.Count + presetParts.Count);
        bool removedAny = false;
        int i = 0;
        while (i < tokens.Count)
        {
            if (MatchesAt(tokens, i, presetParts))
            {
                removedAny = true;
                i += presetParts.Count;
                continue;
            }

            output.Add(tokens[i]);
            i++;
        }

        if (!removedAny)
        {
            output.AddRange(presetParts);
        }

        return string.Join(' ', output);
    }

    private static int IndexOfSubsequence(
        IReadOnlyList<string> tokens,
        IReadOnlyList<string> pattern,
        int startIndex)
    {
        for (int i = startIndex; i <= tokens.Count - pattern.Count; i++)
        {
            if (MatchesAt(tokens, i, pattern))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool MatchesAt(
        IReadOnlyList<string> tokens,
        int index,
        IReadOnlyList<string> pattern)
    {
        if (index + pattern.Count > tokens.Count)
        {
            return false;
        }

        for (int j = 0; j < pattern.Count; j++)
        {
            if (!string.Equals(tokens[index + j], pattern[j], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasUnityDataDirectory(string installDir)
    {
        try
        {
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
            };

            foreach (string subDir in Directory.EnumerateDirectories(installDir, "*_Data", opts))
            {
                if (File.Exists(Path.Combine(subDir, "globalgamemanagers"))
                    || File.Exists(Path.Combine(subDir, "data.unity3d"))
                    || Directory.Exists(Path.Combine(subDir, "Managed"))
                    || Directory.Exists(Path.Combine(subDir, "il2cpp_data")))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore unreadable directories.
        }

        return false;
    }

    private static bool HasSourceEngineMarkers(string installDir)
    {
        if (File.Exists(Path.Combine(installDir, "bin", "tier0.dll"))
            || File.Exists(Path.Combine(installDir, "bin", "vstdlib.dll"))
            || File.Exists(Path.Combine(installDir, "bin", "engine.dll"))
            || File.Exists(Path.Combine(installDir, "bin", "win64", "tier0.dll"))
            || File.Exists(Path.Combine(installDir, "game", "bin", "win64", "tier0.dll"))
            || File.Exists(Path.Combine(installDir, "game", "bin", "win64", "engine2.dll")))
        {
            return true;
        }

        try
        {
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
            };

            foreach (string subDir in Directory.EnumerateDirectories(installDir, "*", opts))
            {
                if (File.Exists(Path.Combine(subDir, "gameinfo.txt"))
                    || File.Exists(Path.Combine(subDir, "gameinfo.gi")))
                {
                    return true;
                }
            }

            string gameSub = Path.Combine(installDir, "game");
            if (Directory.Exists(gameSub))
            {
                foreach (string subDir in Directory.EnumerateDirectories(gameSub, "*", opts))
                {
                    if (File.Exists(Path.Combine(subDir, "gameinfo.gi")))
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Ignore IO errors.
        }

        return false;
    }
}
