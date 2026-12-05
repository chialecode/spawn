using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Modules.Progress.Runtime;

namespace Spawn.Modules.Progress.Security;

/// <summary>
/// Opt-in Windows Defender single-folder sandbox exclusion assistant and Smart App Control diagnostic service
/// implementing <see cref="IDefenderExclusionAssistant"/> (<c>REQ-PRG-04</c>, <c>M3-A-15</c>).
/// <list type="bullet">
///   <item>Strictly restricts exclusions to SPAWN's trainer sandbox root (<c>vault\Sandbox\Trainers</c> or configured pure-ASCII root);</item>
///   <item>Pre-reads <c>TPExclusions</c>, Defender passive mode / third-party AV, Smart App Control, and current <c>ExclusionPath</c>;</item>
///   <item>Delegates single Level 2 UAC WMI <c>MSFT_MpPreference.Add</c> (zero <c>powershell.exe</c>) to <see cref="IElevatedDefenderExecutor"/> with mandatory readback verification;</item>
///   <item>Never disables Real-Time Protection, Tamper Protection, or Smart App Control.</item>
/// </list>
/// </summary>
public sealed class DefenderExclusionAssistant : IDefenderExclusionAssistant
{
    public const string DefenderExclusionsSettingsUri = "windowsdefender://exclusions";
    public const string DefenderSettingsFallbackUri = "ms-settings:windowsdefender";
    public const string SmartAppControlLearnMoreUrl =
        "https://support.microsoft.com/windows/what-is-smart-app-control-285ea03d-fa88-4d56-882e-6698afdb7003";

    private readonly SpawnPaths _paths;
    private readonly SpawnDatabase _database;
    private readonly IDefenderEnvironmentProbe _probe;
    private readonly IElevatedDefenderExecutor _elevatedExecutor;
    private readonly ILogger<DefenderExclusionAssistant> _logger;

    public DefenderExclusionAssistant(
        SpawnPaths paths,
        SpawnDatabase database,
        IDefenderEnvironmentProbe? probe = null,
        IElevatedDefenderExecutor? elevatedExecutor = null,
        ILogger<DefenderExclusionAssistant>? logger = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _probe = probe ?? WindowsDefenderEnvironmentProbe.Instance;
        _elevatedExecutor = elevatedExecutor ?? new WorkerElevatedDefenderExecutor(paths);
        _logger = logger ?? NullLogger<DefenderExclusionAssistant>.Instance;
    }

    public async Task<DefenderExclusionStatusReport> InspectStatusAsync(
        string sandboxPath,
        CancellationToken ct = default)
    {
        var validation = await ValidateAllowedSandboxTargetAsync(sandboxPath, ct).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return new DefenderExclusionStatusReport
            {
                Status = DefenderExclusionStatus.Failed,
                SandboxPath = sandboxPath ?? string.Empty,
                IsExcluded = false,
                Message = validation.RejectReason!,
                GuidanceUrl = DefenderExclusionsSettingsUri,
            };
        }

        DefenderEnvironmentProbeSnapshot snap = await _probe.ProbeAsync(ct).ConfigureAwait(false);
        return BuildInspectionReport(validation.NormalizedPath, snap);
    }

    public async Task<DefenderExclusionStatusReport> RequestExclusionAsync(
        string sandboxPath,
        CancellationToken ct = default)
    {
        var validation = await ValidateAllowedSandboxTargetAsync(sandboxPath, ct).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return new DefenderExclusionStatusReport
            {
                Status = DefenderExclusionStatus.Failed,
                SandboxPath = sandboxPath ?? string.Empty,
                IsExcluded = false,
                Message = validation.RejectReason!,
                GuidanceUrl = DefenderExclusionsSettingsUri,
            };
        }

        string normalizedSandbox = validation.NormalizedPath;

        // 1. Pre-read environment BEFORE prompting UAC (prevents unnecessary UAC prompts on blocked/already-excluded systems).
        DefenderEnvironmentProbeSnapshot preSnap = await _probe.ProbeAsync(ct).ConfigureAwait(false);
        bool isSacEnforced = preSnap.SmartAppControlState == SmartAppControlMode.Enforced;
        bool isTamperOn = preSnap.IsTamperProtectionEnabled == true || preSnap.TamperProtectionExclusionsProtected == true;

        if (ContainsPath(preSnap.CurrentExclusionPaths, normalizedSandbox))
        {
            return new DefenderExclusionStatusReport
            {
                Status = DefenderExclusionStatus.AlreadyExcluded,
                SandboxPath = normalizedSandbox,
                IsExcluded = true,
                IsTamperProtectionEnabled = isTamperOn,
                IsDefenderPassiveMode = preSnap.IsThirdPartyPassiveMode,
                IsSmartAppControlEnforced = isSacEnforced,
                Message = isSacEnforced
                    ? "修改器文件夹已在 Defender 白名单里。但这台电脑开启了 Windows 智能应用控制，它仍可能拦截没有签名的修改器，白名单绕不过它。"
                    : "修改器文件夹已在 Defender 白名单里，不用重复添加。",
                GuidanceUrl = isSacEnforced ? SmartAppControlLearnMoreUrl : null,
            };
        }

        if (preSnap.IsThirdPartyPassiveMode || !preSnap.IsDefenderServiceAvailable)
        {
            return new DefenderExclusionStatusReport
            {
                Status = DefenderExclusionStatus.ThirdPartyAntivirusPassiveMode,
                SandboxPath = normalizedSandbox,
                IsExcluded = false,
                IsTamperProtectionEnabled = isTamperOn,
                IsDefenderPassiveMode = true,
                IsSmartAppControlEnforced = isSacEnforced,
                Message = "这台电脑用的是其他杀毒软件（Defender 没有启用）。请复制修改器文件夹路径，在你的杀毒软件里把它加入信任。",
                GuidanceUrl = DefenderExclusionsSettingsUri,
            };
        }

        if (isSacEnforced)
        {
            return new DefenderExclusionStatusReport
            {
                Status = DefenderExclusionStatus.SmartAppControlNotice,
                SandboxPath = normalizedSandbox,
                IsExcluded = false,
                IsTamperProtectionEnabled = isTamperOn,
                IsDefenderPassiveMode = false,
                IsSmartAppControlEnforced = true,
                Message = "这台电脑开启了 Windows 智能应用控制，白名单绕不过它，SPAWN 也不会去关闭它。可以查看微软的官方说明。",
                GuidanceUrl = SmartAppControlLearnMoreUrl,
            };
        }

        if (preSnap.TamperProtectionExclusionsProtected == true)
        {
            return new DefenderExclusionStatusReport
            {
                Status = DefenderExclusionStatus.TamperProtectionBlocked,
                SandboxPath = normalizedSandbox,
                IsExcluded = false,
                IsTamperProtectionEnabled = true,
                IsDefenderPassiveMode = false,
                IsSmartAppControlEnforced = false,
                Message = "Windows 的篡改防护不允许程序修改白名单。请点「复制文件夹路径」，再打开 Windows 安全中心手动添加。",
                GuidanceUrl = DefenderExclusionsSettingsUri,
            };
        }

        // Ensure the sandbox directory exists before asking Defender WMI to exclude it.
        try
        {
            Directory.CreateDirectory(normalizedSandbox);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not create trainer sandbox directory {SandboxPath} before Defender exclusion.", normalizedSandbox);
        }

        // 2. Execute single Level 2 UAC WMI MSFT_MpPreference.Add via W05 IElevatedDefenderExecutor (zero powershell.exe).
        TrainerAddDefenderExclusionResponse execResult = await _elevatedExecutor
            .AddSandboxExclusionAsync(normalizedSandbox, ct)
            .ConfigureAwait(false);

        if (execResult.Status == DefenderExclusionStatus.UacCancelledByUser)
        {
            return new DefenderExclusionStatusReport
            {
                Status = DefenderExclusionStatus.UacCancelledByUser,
                SandboxPath = normalizedSandbox,
                IsExcluded = false,
                IsTamperProtectionEnabled = isTamperOn,
                IsDefenderPassiveMode = false,
                IsSmartAppControlEnforced = false,
                Message = "你取消了管理员确认，Defender 没有任何改动。需要时可以再点一次，或手动添加文件夹路径。",
                GuidanceUrl = DefenderExclusionsSettingsUri,
            };
        }

        if (execResult.Status == DefenderExclusionStatus.ThirdPartyAntivirusPassiveMode)
        {
            return new DefenderExclusionStatusReport
            {
                Status = DefenderExclusionStatus.ThirdPartyAntivirusPassiveMode,
                SandboxPath = normalizedSandbox,
                IsExcluded = false,
                IsTamperProtectionEnabled = isTamperOn,
                IsDefenderPassiveMode = true,
                IsSmartAppControlEnforced = false,
                Message = "Defender 现在没有运行（可能由其他杀毒软件接管）。请复制文件夹路径，在你的杀毒软件里手动加入信任。",
                GuidanceUrl = DefenderExclusionsSettingsUri,
            };
        }

        if (execResult.Status == DefenderExclusionStatus.TamperProtectionBlocked)
        {
            return new DefenderExclusionStatusReport
            {
                Status = DefenderExclusionStatus.TamperProtectionBlocked,
                SandboxPath = normalizedSandbox,
                IsExcluded = false,
                IsTamperProtectionEnabled = true,
                IsDefenderPassiveMode = false,
                IsSmartAppControlEnforced = false,
                Message = "Windows 的篡改防护拦下了这次添加。请复制文件夹路径，打开 Windows 安全中心手动添加。",
                GuidanceUrl = DefenderExclusionsSettingsUri,
            };
        }

        // 3. Mandatory readback verification (both Worker elevated readback and Host re-probe when readable).
        if (!execResult.Succeeded || !execResult.VerifiedByReadback)
        {
            bool looksLikeSilentTamperDrop = execResult.WmiReturnValue == 0 || isTamperOn;
            return new DefenderExclusionStatusReport
            {
                Status = looksLikeSilentTamperDrop
                    ? DefenderExclusionStatus.TamperProtectionBlocked
                    : DefenderExclusionStatus.VerificationReadbackFailed,
                SandboxPath = normalizedSandbox,
                IsExcluded = false,
                IsTamperProtectionEnabled = isTamperOn || looksLikeSilentTamperDrop,
                IsDefenderPassiveMode = false,
                IsSmartAppControlEnforced = false,
                Message = looksLikeSilentTamperDrop
                    ? "已尝试添加，但再次检查时没找到这个文件夹，可能被 Windows 的篡改防护拦下了。请复制文件夹路径，在 Windows 安全中心手动添加。"
                    : $"没能确认已加入白名单：{execResult.ErrorMessage ?? "未知原因"}。请复制文件夹路径手动添加。",
                GuidanceUrl = DefenderExclusionsSettingsUri,
            };
        }

        DefenderEnvironmentProbeSnapshot postSnap = await _probe.ProbeAsync(ct).ConfigureAwait(false);
        if (postSnap.CanReadExclusionPaths && !ContainsPath(postSnap.CurrentExclusionPaths, normalizedSandbox))
        {
            bool tamperActive = postSnap.IsTamperProtectionEnabled == true || postSnap.TamperProtectionExclusionsProtected == true;
            return new DefenderExclusionStatusReport
            {
                Status = tamperActive
                    ? DefenderExclusionStatus.TamperProtectionBlocked
                    : DefenderExclusionStatus.VerificationReadbackFailed,
                SandboxPath = normalizedSandbox,
                IsExcluded = false,
                IsTamperProtectionEnabled = tamperActive,
                IsDefenderPassiveMode = postSnap.IsThirdPartyPassiveMode,
                IsSmartAppControlEnforced = postSnap.SmartAppControlState == SmartAppControlMode.Enforced,
                Message = tamperActive
                    ? "再次检查时没找到这个文件夹，添加被 Windows 的篡改防护拒绝了。请复制文件夹路径，在 Windows 安全中心手动添加。"
                    : "再次检查时没找到这个文件夹，没法确认已加入白名单。请复制文件夹路径，在 Windows 安全中心手动检查。",
                GuidanceUrl = DefenderExclusionsSettingsUri,
            };
        }

        return new DefenderExclusionStatusReport
        {
            Status = DefenderExclusionStatus.AddedAndVerified,
            SandboxPath = normalizedSandbox,
            IsExcluded = true,
            IsTamperProtectionEnabled = postSnap.IsTamperProtectionEnabled == true,
            IsDefenderPassiveMode = false,
            IsSmartAppControlEnforced = postSnap.SmartAppControlState == SmartAppControlMode.Enforced,
            Message = $"已把修改器文件夹加入 Defender 白名单，并确认生效：{normalizedSandbox}",
            GuidanceUrl = null,
        };
    }

    /// <summary>
    /// Validates a user-chosen custom pure-ASCII sandbox root path before saving or migrating trainers.
    /// Rejects non-ASCII characters, relative/traversal paths, drive roots, broad system/user roots,
    /// and any known game installation directory.
    /// </summary>
    public static bool TryValidateCustomAsciiSandboxRoot(
        string? rawPath,
        SpawnPaths paths,
        IEnumerable<string>? knownGameDirectories,
        out string normalizedPath,
        out string? rejectReason)
    {
        ArgumentNullException.ThrowIfNull(paths);
        normalizedPath = string.Empty;
        rejectReason = null;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            rejectReason = "修改器文件夹路径不能为空。";
            return false;
        }

        string trimmed = rawPath.Trim().Trim('"');
        if (!IsPureAsciiPath(trimmed))
        {
            rejectReason = "修改器文件夹路径只能用英文字母、数字和符号（例如 D:\\SpawnSandbox\\Trainers），否则部分旧版修改器打不开。";
            return false;
        }

        if (ContainsPathTraversalSegment(trimmed))
        {
            rejectReason = "文件夹路径不能包含「..」。";
            return false;
        }

        if (!Path.IsPathFullyQualified(trimmed) || trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            rejectReason = "请填写这台电脑上的完整文件夹路径（不支持网络共享路径）。";
            return false;
        }

        try
        {
            normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            rejectReason = $"文件夹路径格式不对：{ex.Message}";
            return false;
        }

        if (IsForbiddenBroadRoot(normalizedPath, paths, out string? broadReason))
        {
            rejectReason = broadReason;
            return false;
        }

        if (knownGameDirectories is not null)
        {
            foreach (string gameDir in knownGameDirectories)
            {
                if (string.IsNullOrWhiteSpace(gameDir))
                {
                    continue;
                }

                if (PathsOverlap(normalizedPath, gameDir))
                {
                    rejectReason = $"不能把游戏安装文件夹（或它的上下级文件夹）用作修改器文件夹：{normalizedPath}";
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Safely moves existing trainer subdirectories (<c>&lt;GameId&gt;\&lt;TrainerId&gt;</c>) when the user changes
    /// the custom sandbox root, keeping <c>sandbox_relative_path</c> stable across migration.
    /// </summary>
    /// <remarks>
    /// Data-safety contract: a user-chosen destination must be empty (ignoring <c>.staging</c>) so that SPAWN only ever
    /// manages content it created there; every source subtree is copied without overwriting and its old copy is removed
    /// only after the copy has been verified (same regular file count and total bytes, zero reparse points). Anything that
    /// fails verification stays in place untouched.
    /// </remarks>
    public static Task<(bool Succeeded, int MovedTrainerCount, string Message)> MigrateSandboxContentsAsync(
        string previousSandboxRoot,
        string newSandboxRoot,
        bool destinationIsSpawnOwnedDefaultRoot = false,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            string srcRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(previousSandboxRoot));
            string dstRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(newSandboxRoot));

            if (string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase))
            {
                return (true, 0, "文件夹没有变化。");
            }

            if (PathsOverlap(srcRoot, dstRoot))
            {
                return (false, 0, "新旧文件夹不能互相包含，请选一个独立的英文路径文件夹。");
            }

            if (!destinationIsSpawnOwnedDefaultRoot
                && Directory.Exists(dstRoot)
                && Directory.EnumerateFileSystemEntries(dstRoot).Any(static e => !IsStagingEntry(e)))
            {
                return (false, 0, $"新文件夹必须是空的（SPAWN 会专门管理它），请新建或选择一个空的英文路径文件夹：{dstRoot}");
            }

            Directory.CreateDirectory(dstRoot);
            if (!Directory.Exists(srcRoot))
            {
                return (true, 0, $"修改器文件夹已改为：{dstRoot}");
            }

            int movedCount = 0;
            var keptInPlace = new List<string>();
            foreach (string subDir in Directory.EnumerateDirectories(srcRoot).ToArray())
            {
                ct.ThrowIfCancellationRequested();
                if (IsStagingEntry(subDir))
                {
                    continue;
                }

                string dirName = Path.GetFileName(subDir);
                string targetSubDir = Path.Combine(dstRoot, dirName);
                try
                {
                    if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0 || Directory.Exists(targetSubDir))
                    {
                        keptInPlace.Add(dirName);
                        continue;
                    }

                    CopyDirectoryNonReparse(subDir, targetSubDir, ct);
                    var (srcFiles, srcBytes, srcHasReparse) = MeasureTree(subDir);
                    var (dstFiles, dstBytes, _) = MeasureTree(targetSubDir);
                    if (srcHasReparse || srcFiles != dstFiles || srcBytes != dstBytes)
                    {
                        keptInPlace.Add(dirName);
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    keptInPlace.Add(dirName);
                    continue;
                }

                movedCount++;
                try
                {
                    // Verified copy: the source subtree contains no reparse points, so recursive delete stays inside it.
                    Directory.Delete(subDir, recursive: true);
                }
                catch
                {
                    // Best-effort cleanup; the verified copy already lives in the new root.
                }
            }

            string message = movedCount > 0
                ? $"修改器文件夹已改为：{dstRoot}，并移过去了 {movedCount} 个游戏的修改器"
                : $"修改器文件夹已改为：{dstRoot}";
            if (keptInPlace.Count > 0)
            {
                message += $"；{keptInPlace.Count} 个文件夹没能完整移动，已原样留在旧位置：{srcRoot}（{string.Join("、", keptInPlace)}）";
            }

            return (true, movedCount, message);
        }, ct);
    }

    private static bool IsStagingEntry(string path) =>
        string.Equals(Path.GetFileName(path), ".staging", StringComparison.OrdinalIgnoreCase);

    private static (long FileCount, long TotalBytes, bool HasReparsePoint) MeasureTree(string root)
    {
        long files = 0;
        long bytes = 0;
        bool hasReparse = false;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            DirectoryInfo dir = pending.Pop();
            foreach (FileSystemInfo entry in dir.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    hasReparse = true;
                    continue;
                }

                if (entry is DirectoryInfo sub)
                {
                    pending.Push(sub);
                }
                else if (entry is FileInfo file)
                {
                    files++;
                    bytes += file.Length;
                }
            }
        }

        return (files, bytes, hasReparse);
    }

    public static bool IsPureAsciiPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        foreach (char ch in path)
        {
            if (ch < 0x20 || ch > 0x7E)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<(bool IsValid, string NormalizedPath, string? RejectReason)> ValidateAllowedSandboxTargetAsync(
        string? rawPath,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return (false, string.Empty, "无法加入白名单：修改器文件夹路径为空。");
        }

        string trimmed = rawPath.Trim().Trim('"');
        if (ContainsPathTraversalSegment(trimmed))
        {
            return (false, string.Empty, "无法加入白名单：路径不能包含「..」。");
        }

        if (!Path.IsPathFullyQualified(trimmed) || trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return (false, string.Empty, "无法加入白名单：只能添加这台电脑上的完整文件夹路径。");
        }

        string normalizedCandidate;
        try
        {
            normalizedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (false, string.Empty, $"无法加入白名单：路径格式不对（{ex.Message}）。");
        }

        if (IsForbiddenBroadRoot(normalizedCandidate, _paths, out string? broadReason))
        {
            return (false, string.Empty, $"拒绝排除：{broadReason}");
        }

        var games = await _database.GetAllGamesAsync(ct).ConfigureAwait(false);
        var gameDirs = games
            .Select(static g => g.InstallDir)
            .Where(static d => !string.IsNullOrWhiteSpace(d))
            .ToArray();

        foreach (string gameDir in gameDirs)
        {
            if (PathsOverlap(normalizedCandidate, gameDir))
            {
                return (false, string.Empty, "为了安全，不能把游戏安装文件夹加入白名单，只能加入 SPAWN 的修改器文件夹。");
            }
        }

        string defaultSandbox = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.TrainerSandboxDirectory));
        if (string.Equals(normalizedCandidate, defaultSandbox, StringComparison.OrdinalIgnoreCase))
        {
            return (true, normalizedCandidate, null);
        }

        TrainerSettingsDto settings = await _database.GetTrainerSettingsAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(settings.CustomSandboxRoot)
            && TryValidateCustomAsciiSandboxRoot(settings.CustomSandboxRoot, _paths, gameDirs, out string validCustomRoot, out _)
            && string.Equals(normalizedCandidate, validCustomRoot, StringComparison.OrdinalIgnoreCase))
        {
            return (true, normalizedCandidate, null);
        }

        return (false, string.Empty,
            $"为了安全，只能把当前的修改器文件夹（{defaultSandbox} 或你设置的英文路径文件夹）加入白名单，已拒绝：{normalizedCandidate}");
    }

    private static DefenderExclusionStatusReport BuildInspectionReport(
        string normalizedSandbox,
        DefenderEnvironmentProbeSnapshot snap)
    {
        bool isSacEnforced = snap.SmartAppControlState == SmartAppControlMode.Enforced;
        bool isTamperOn = snap.IsTamperProtectionEnabled == true || snap.TamperProtectionExclusionsProtected == true;

        if (ContainsPath(snap.CurrentExclusionPaths, normalizedSandbox))
        {
            return new DefenderExclusionStatusReport
            {
                Status = DefenderExclusionStatus.AlreadyExcluded,
                SandboxPath = normalizedSandbox,
                IsExcluded = true,
                IsTamperProtectionEnabled = isTamperOn,
                IsDefenderPassiveMode = snap.IsThirdPartyPassiveMode,
                IsSmartAppControlEnforced = isSacEnforced,
                Message = isSacEnforced
                    ? "修改器文件夹已在 Defender 白名单里；但这台电脑开启了 Windows 智能应用控制，白名单绕不过它的拦截。"
                    : "修改器文件夹已在 Defender 白名单里。",
                GuidanceUrl = isSacEnforced ? SmartAppControlLearnMoreUrl : null,
            };
        }

        if (snap.IsThirdPartyPassiveMode || !snap.IsDefenderServiceAvailable)
        {
            return new DefenderExclusionStatusReport
            {
                Status = DefenderExclusionStatus.ThirdPartyAntivirusPassiveMode,
                SandboxPath = normalizedSandbox,
                IsExcluded = false,
                IsTamperProtectionEnabled = isTamperOn,
                IsDefenderPassiveMode = true,
                IsSmartAppControlEnforced = isSacEnforced,
                Message = "这台电脑用的是其他杀毒软件（Defender 没有启用）。如果修改器被误删，请复制文件夹路径，在你的杀毒软件里把它加入信任。",
                GuidanceUrl = DefenderExclusionsSettingsUri,
            };
        }

        if (isSacEnforced)
        {
            return new DefenderExclusionStatusReport
            {
                Status = DefenderExclusionStatus.SmartAppControlNotice,
                SandboxPath = normalizedSandbox,
                IsExcluded = false,
                IsTamperProtectionEnabled = isTamperOn,
                IsDefenderPassiveMode = false,
                IsSmartAppControlEnforced = true,
                Message = "这台电脑开启了 Windows 智能应用控制，它可能拦截没有签名的修改器，白名单绕不过它，SPAWN 也不会去关闭它。",
                GuidanceUrl = SmartAppControlLearnMoreUrl,
            };
        }

        if (snap.TamperProtectionExclusionsProtected == true)
        {
            return new DefenderExclusionStatusReport
            {
                Status = DefenderExclusionStatus.TamperProtectionBlocked,
                SandboxPath = normalizedSandbox,
                IsExcluded = false,
                IsTamperProtectionEnabled = true,
                IsDefenderPassiveMode = false,
                IsSmartAppControlEnforced = false,
                Message = "Windows 的篡改防护不允许程序修改白名单。请复制文件夹路径，打开 Windows 安全中心手动添加。",
                GuidanceUrl = DefenderExclusionsSettingsUri,
            };
        }

        string statusHint = snap.CanReadExclusionPaths
            ? "修改器文件夹还没加入 Defender 白名单。如果修改器被误删或拦截，可以点下方按钮加入（需要管理员确认一次）。"
            : "没有管理员权限时 Windows 不让查看白名单。如果修改器被误删，可以点下方按钮加入（需要管理员确认一次）。";

        return new DefenderExclusionStatusReport
        {
            Status = DefenderExclusionStatus.Unknown,
            SandboxPath = normalizedSandbox,
            IsExcluded = false,
            IsTamperProtectionEnabled = isTamperOn,
            IsDefenderPassiveMode = false,
            IsSmartAppControlEnforced = false,
            Message = statusHint,
            GuidanceUrl = DefenderExclusionsSettingsUri,
        };
    }

    private static bool IsForbiddenBroadRoot(string normalizedPath, SpawnPaths paths, out string? reason)
    {
        reason = null;

        string? root = Path.GetPathRoot(normalizedPath);
        if (string.IsNullOrWhiteSpace(root)
            || string.Equals(Path.TrimEndingDirectorySeparator(root), normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            reason = "不能把整个磁盘（如 D:\\）用作修改器文件夹或加入白名单。";
            return true;
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] forbiddenExact =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            userProfile,
            string.IsNullOrWhiteSpace(userProfile) ? string.Empty : Path.Combine(userProfile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Path.GetTempPath(),
            paths.DataRoot,
            paths.VaultDirectory,
        ];

        foreach (string item in forbiddenExact)
        {
            if (string.IsNullOrWhiteSpace(item))
            {
                continue;
            }

            string normForbidden = Path.TrimEndingDirectorySeparator(Path.GetFullPath(item));
            if (string.Equals(normalizedPath, normForbidden, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"不能把系统文件夹、下载文件夹或整个用户文件夹用作修改器文件夹或加入白名单：{normalizedPath}";
                return true;
            }
        }

        // Also disallow placing a custom sandbox directly inside %USERPROFILE%\Downloads or %SystemRoot%.
        string[] forbiddenAncestors =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            string.IsNullOrWhiteSpace(userProfile) ? string.Empty : Path.Combine(userProfile, "Downloads"),
        ];

        foreach (string ancestor in forbiddenAncestors)
        {
            if (string.IsNullOrWhiteSpace(ancestor))
            {
                continue;
            }

            string normAncestor = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ancestor)) + Path.DirectorySeparatorChar;
            if (normalizedPath.StartsWith(normAncestor, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"严禁将 Windows 系统目录或 Downloads 目录及其子目录加入杀软排除：{normalizedPath}";
                return true;
            }
        }

        return false;
    }

    private static bool ContainsPathTraversalSegment(string rawPath)
    {
        string[] segments = rawPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(static s => s == "..");
    }

    private static bool PathsOverlap(string pathA, string pathB)
    {
        try
        {
            string normA = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pathA));
            string normB = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pathB));
            if (string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return normA.StartsWith(normB + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || normB.StartsWith(normA + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool ContainsPath(IReadOnlyList<string> exclusionPaths, string expectedNormalizedPath)
    {
        foreach (string entry in exclusionPaths)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            try
            {
                string norm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.Trim()));
                if (string.Equals(norm, expectedNormalizedPath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // Skip malformed system entry.
            }
        }

        return false;
    }

    private static void CopyDirectoryNonReparse(string sourceDir, string destDir, CancellationToken ct)
    {
        var dirInfo = new DirectoryInfo(sourceDir);
        if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return;
        }

        Directory.CreateDirectory(destDir);
        foreach (FileInfo file in dirInfo.EnumerateFiles())
        {
            ct.ThrowIfCancellationRequested();
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            file.CopyTo(Path.Combine(destDir, file.Name), overwrite: false);
        }

        foreach (DirectoryInfo sub in dirInfo.EnumerateDirectories())
        {
            ct.ThrowIfCancellationRequested();
            CopyDirectoryNonReparse(sub.FullName, Path.Combine(destDir, sub.Name), ct);
        }
    }
}
