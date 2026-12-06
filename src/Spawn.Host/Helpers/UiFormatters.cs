using System.Globalization;
using Spawn.Contracts;

namespace Spawn.Host.Helpers;

public static class UiFormatters
{
    public static string FormatDurationHms(long totalSeconds)
    {
        long clamped = Math.Max(0, totalSeconds);
        long hours = clamped / 3600;
        long minutes = (clamped % 3600) / 60;
        long seconds = clamped % 60;
        return string.Create(CultureInfo.InvariantCulture, $"{hours:D2}:{minutes:D2}:{seconds:D2}");
    }

    /// <summary>Player-facing playtime: "不到 1 分钟" / "25 分钟" / "1.5 小时" / "12 小时".</summary>
    public static string FormatPlaytimeShort(long totalSeconds)
    {
        long clamped = Math.Max(0, totalSeconds);
        if (clamped < 60)
        {
            return "不到 1 分钟";
        }

        if (clamped < 3600)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{clamped / 60} 分钟");
        }

        double hours = clamped / 3600.0;
        return hours < 10
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Floor(hours * 10) / 10:0.#} 小时")
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Floor(hours):0} 小时");
    }

    /// <summary>Player-facing relative time: "刚刚" / "5 分钟前" / "3 小时前" / "昨天" / "4 天前" / "2026-10-01".</summary>
    public static string FormatRelativeTime(DateTimeOffset timestampUtc) =>
        FormatRelativeTime(timestampUtc, DateTimeOffset.Now);

    public static string FormatRelativeTime(DateTimeOffset timestampUtc, DateTimeOffset now)
    {
        DateTimeOffset local = timestampUtc.ToLocalTime();
        DateTimeOffset localNow = now.ToLocalTime();
        TimeSpan elapsed = localNow - local;
        if (elapsed < TimeSpan.FromMinutes(1))
        {
            return "刚刚";
        }

        if (elapsed < TimeSpan.FromHours(1))
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalMinutes} 分钟前");
        }

        int dayGap = (localNow.Date - local.Date).Days;
        if (dayGap == 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalHours} 小时前");
        }

        if (dayGap == 1)
        {
            return "昨天";
        }

        return dayGap < 30
            ? string.Create(CultureInfo.InvariantCulture, $"{dayGap} 天前")
            : local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public static string FormatByteSize(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        if (bytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }

        double kb = bytes / 1024.0;
        if (kb < 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{kb:0.0} KB");
        }

        double mb = kb / 1024.0;
        if (mb < 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{mb:0.00} MB");
        }

        double gb = mb / 1024.0;
        return string.Create(CultureInfo.InvariantCulture, $"{gb:0.00} GB");
    }

    public static string FormatGameDataCategoryTitle(GameDataCategory category) => category switch
    {
        GameDataCategory.SaveData => "存档数据",
        GameDataCategory.AchievementData => "离线成就文件",
        GameDataCategory.ConfigAndLogs => "配置与日志",
        GameDataCategory.RegistryData => "注册表项",
        _ => "游戏数据",
    };

    public static string FormatPlatformShortLabel(PlatformSource source) => source switch
    {
        PlatformSource.GogOffline => "GOG",
        PlatformSource.Steamrip => "Steamrip",
        PlatformSource.SteamLocal => "Steam",
        _ => "单机",
    };

    public static string FormatPlatformFullLabel(PlatformSource source) => source switch
    {
        PlatformSource.GogOffline => "GOG 离线版",
        PlatformSource.Steamrip => "Steamrip 免安装",
        PlatformSource.SteamLocal => "Steam 本地库",
        _ => "独立单机",
    };

    /// <summary>
    /// Player-facing anti-cheat badge. Single-player titles show nothing (normal state is not labelled).
    /// Tier 1/3 are always locked; Tier 2 may still have an offline single-player mode the trainer page can confirm,
    /// so its library badge stays neutral. The tier code lives in <see cref="FormatAntiCheatTierTechnicalLabel"/>.
    /// </summary>
    public static string FormatAntiCheatTierBadge(AntiCheatTier tier) => tier switch
    {
        AntiCheatTier.Tier1 or AntiCheatTier.Tier3 => ProtectedOnlineGameBadge,
        AntiCheatTier.Tier2 => "有反作弊 · 修改器受限",
        _ => string.Empty,
    };

    /// <summary>Label for games where trainers are definitely off (also used by the trainer sidebar).</summary>
    public const string ProtectedOnlineGameBadge = "网游 · 不能用修改器";

    /// <summary>Technical-details label for the anti-cheat tier (shown as tooltip / with technical details on).</summary>
    public static string FormatAntiCheatTierTechnicalLabel(AntiCheatTier tier) => tier switch
    {
        AntiCheatTier.Tier1 => "AntiCheatTier 1：联网验证的单机或抽卡客户端，修改器锁定",
        AntiCheatTier.Tier2 => "AntiCheatTier 2：用户态 / 轻内核反作弊（EAC、BattlEye、VAC），启动前清场 + 15 秒冷却",
        AntiCheatTier.Tier3 => "AntiCheatTier 3：内核级反作弊（ACE、Vanguard、Ricochet），严格锁定 + 守护进程退出确认 + 15 秒冷却",
        _ => "AntiCheatTier 0：纯离线单机，全部功能可用",
    };

    public static string FormatAntiCheatTierHexColor(AntiCheatTier tier) => tier switch
    {
        AntiCheatTier.Tier0 => "#10B981",
        AntiCheatTier.Tier1 => "#F59E0B",
        AntiCheatTier.Tier2 => "#DC2626",
        AntiCheatTier.Tier3 => "#DC2626",
        _ => "#10B981",
    };

    public static string BuildVirusTotalFileUrl(string sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
        {
            return string.Empty;
        }

        string clean = sha256.Trim().ToLowerInvariant();
        return $"https://www.virustotal.com/gui/file/{Uri.EscapeDataString(clean)}";
    }

    public static string FormatTrainerProviderLabel(TrainerProviderKind provider) => provider switch
    {
        TrainerProviderKind.FlingMain => "flingtrainer.com",
        TrainerProviderKind.FlingArchive => "archive.flingtrainer.com",
        _ => "本地导入",
    };

    public static string FormatTrainerVersionConfidenceLabel(TrainerVersionConfidence confidence) => confidence switch
    {
        TrainerVersionConfidence.RangeMatched => "版本范围匹配",
        TrainerVersionConfidence.PossiblyOutdated => "可能已过期",
        _ => "建议按更新日期核对",
    };

    public static string FormatTrainerAuthenticodeLabel(TrainerAuthenticodeStatus status) => status switch
    {
        TrainerAuthenticodeStatus.ValidSigned => "有数字签名",
        TrainerAuthenticodeStatus.InvalidOrUntrustedSignature => "签名无效",
        TrainerAuthenticodeStatus.Unsigned => "无数字签名（修改器通常如此）",
        _ => "未检测",
    };

    public static string FormatTrainerElevationLevel(TrainerElevationLevel? level) => level switch
    {
        TrainerElevationLevel.Level1MediumIl => "普通权限",
        TrainerElevationLevel.Level2HighIlUac => "管理员权限",
        _ => "默认权限",
    };

    public static string FormatTrainerTitleSource(TrainerTitleSource source) => source switch
    {
        TrainerTitleSource.AcfName => "Steam 清单名称",
        TrainerTitleSource.SteamAppDetails => "Steam 商店英文名",
        TrainerTitleSource.GogInfo => "GOG 游戏信息",
        TrainerTitleSource.Cleaner => "按文件夹名识别",
        TrainerTitleSource.User => "手动填写的搜索词",
        _ => "自动解析",
    };

    public static string FormatPreTrainerSnapshotSkipReason(PreTrainerSnapshotSkipReason reason) => reason switch
    {
        PreTrainerSnapshotSkipReason.DisabledBySettings => "已在设置中关闭自动备份",
        PreTrainerSnapshotSkipReason.NoSaveLocationsFound => "没找到存档位置",
        PreTrainerSnapshotSkipReason.SizeThresholdExceeded => "存档太大，超过备份上限",
        PreTrainerSnapshotSkipReason.FileLockedSharingViolation => "存档正被游戏占用",
        PreTrainerSnapshotSkipReason.ConcurrentModificationDetected => "备份时游戏正在写存档",
        PreTrainerSnapshotSkipReason.SafetyFenceBlocked => "为安全起见已跳过这个存档位置",
        PreTrainerSnapshotSkipReason.Timeout => "备份超时",
        _ => string.Empty,
    };

    public static string FormatPreTrainerSnapshotSkipReason(string? rawSkipReason)
    {
        if (string.IsNullOrWhiteSpace(rawSkipReason))
        {
            return string.Empty;
        }

        string trimmed = rawSkipReason.Trim();
        if (Enum.TryParse<PreTrainerSnapshotSkipReason>(trimmed, ignoreCase: true, out PreTrainerSnapshotSkipReason parsed))
        {
            return FormatPreTrainerSnapshotSkipReason(parsed);
        }

        if (string.Equals(trimmed, nameof(SaveSnapshotSkipReason.UnchangedFromHead), StringComparison.OrdinalIgnoreCase))
        {
            return "存档和最近一次备份一样";
        }

        return trimmed;
    }

    public static string FormatPreTrainerSnapshotStatus(PreTrainerSnapshotStatus status, PreTrainerSnapshotSkipReason skipReason) =>
        FormatPreTrainerSnapshotStatus(status, FormatPreTrainerSnapshotSkipReason(skipReason));

    public static string FormatPreTrainerSnapshotStatus(PreTrainerSnapshotStatus status, string? skipReason)
    {
        string formattedReason = FormatPreTrainerSnapshotSkipReason(skipReason);
        return status switch
        {
            PreTrainerSnapshotStatus.Completed => "已备份",
            PreTrainerSnapshotStatus.Skipped => string.IsNullOrWhiteSpace(formattedReason) ? "已跳过" : $"已跳过（{formattedReason}）",
            PreTrainerSnapshotStatus.Failed => string.IsNullOrWhiteSpace(formattedReason) ? "备份失败" : $"备份失败（{formattedReason}）",
            _ => "未知",
        };
    }

    public static string FormatAntiCheatGuardPhase(AntiCheatGuardPhase phase) => phase switch
    {
        AntiCheatGuardPhase.IdleSafe => "可以使用",
        AntiCheatGuardPhase.ProtectedRunning => "网游运行中",
        AntiCheatGuardPhase.ResidualGuardWatch => "等待网游完全退出",
        AntiCheatGuardPhase.CooldownLocked => "网游刚退出，稍等 15 秒",
        _ => "暂不可用",
    };

    public static string FormatTrainerImportFailureKind(TrainerImportFailureKind kind) => kind switch
    {
        TrainerImportFailureKind.NetworkError => "网络连接失败",
        TrainerImportFailureKind.ChallengeOrHtmlFallback => "网站要求人工验证",
        TrainerImportFailureKind.InvalidMagicOrFormat => "文件格式不对",
        TrainerImportFailureKind.ZipSlipRejected => "压缩包里有不安全的路径",
        TrainerImportFailureKind.SizeLimitExceeded => "文件太大",
        TrainerImportFailureKind.AntivirusQuarantined => "被杀毒软件拦截",
        TrainerImportFailureKind.SmartAppControlBlocked => "被 Windows 智能应用控制拦截",
        TrainerImportFailureKind.MultipleExecutablesSelectionRequired => "请选择要用的修改器程序",
        TrainerImportFailureKind.IntegrityHashMismatch => "文件和上次不一样",
        TrainerImportFailureKind.UnsupportedArchiveFormat => "不支持的压缩包格式",
        TrainerImportFailureKind.Cancelled => "操作已取消",
        _ => "导入未完成",
    };

    public static string FormatDefenderStatusBadge(DefenderExclusionStatus status) => status switch
    {
        DefenderExclusionStatus.AlreadyExcluded => "已在白名单",
        DefenderExclusionStatus.AddedAndVerified => "已加入白名单",
        DefenderExclusionStatus.TamperProtectionBlocked => "被篡改防护拦截，需手动添加",
        DefenderExclusionStatus.ThirdPartyAntivirusPassiveMode => "正在用其他杀毒软件",
        DefenderExclusionStatus.SmartAppControlNotice => "智能应用控制已开启",
        DefenderExclusionStatus.UacCancelledByUser => "已取消管理员确认",
        DefenderExclusionStatus.VerificationReadbackFailed => "没能确认是否加入",
        DefenderExclusionStatus.Failed => "加入失败",
        _ => "未加入",
    };

    public static string FormatOverlayThemeLabel(OverlayThemeKind theme) => theme switch
    {
        OverlayThemeKind.Ps5Trophy => "PS5 奖杯（全成就时追加白金）",
        OverlayThemeKind.XboxRare => "Xbox 稀有紫钻",
        _ => "Steam 原版样式",
    };

    public static string FormatOverlayPositionLabel(OverlayPositionKind pos) => pos switch
    {
        OverlayPositionKind.BottomRight => "右下角（推荐）",
        OverlayPositionKind.TopRight => "右上角",
        OverlayPositionKind.BottomLeft => "左下角",
        OverlayPositionKind.TopLeft => "左上角",
        OverlayPositionKind.TopCenter => "顶部居中",
        OverlayPositionKind.BottomCenter => "底部居中",
        _ => "右下角（推荐）",
    };

    public static string FormatOverlaySoundPresetLabel(OverlaySoundPreset preset) => preset switch
    {
        OverlaySoundPreset.ThemeSynthesized => "主题配套音效",
        OverlaySoundPreset.CustomWav => "自定义音效（WAV）",
        _ => "Steam 原版同款音效（推荐）",
    };

    public static string FormatSaveTriggerLabel(SaveSnapshotTriggerKind trigger) => trigger switch
    {
        SaveSnapshotTriggerKind.Manual => "手动备份",
        SaveSnapshotTriggerKind.ManualPin => "手动备份（固定）",
        SaveSnapshotTriggerKind.AutoQuiescent => "游玩中备份",
        SaveSnapshotTriggerKind.PostExit => "退出后备份",
        SaveSnapshotTriggerKind.PreRollbackSafety => "恢复前自动备份",
        SaveSnapshotTriggerKind.PreBranchSwitchSafety => "换路线前自动备份",
        SaveSnapshotTriggerKind.PreTrainerImport => "开修改器前备份",
        SaveSnapshotTriggerKind.CloudPull => "从云端下载",
        SaveSnapshotTriggerKind.CloudDivergenceBackup => "同步冲突时保留的备份",
        SaveSnapshotTriggerKind.BranchFork => "新路线起点",
        _ => "备份",
    };

    public static string FormatSaveFileCategoryTag(SaveFileCategory category) => category switch
    {
        SaveFileCategory.Save => "[save]",
        SaveFileCategory.Config => "[config]",
        SaveFileCategory.RegistryExport => "[registry]",
        _ => "[save]",
    };

    public static string FormatCloudProviderLabel(CloudSyncProviderType provider) => provider switch
    {
        CloudSyncProviderType.LocalFolder => "文件夹 / 网盘同步文件夹",
        CloudSyncProviderType.WebDav => "WebDAV 服务器",
        CloudSyncProviderType.S3 => "S3 / R2 对象存储",
        _ => "文件夹",
    };

    public static string FormatCloudSyncRelationLabel(CloudSyncRelation relation) => relation switch
    {
        CloudSyncRelation.NotConfigured => "还没设置云同步",
        CloudSyncRelation.UpToDate => "已与云端同步",
        CloudSyncRelation.FastForwardPush => "这台电脑的进度更新 · 待上传",
        CloudSyncRelation.FastForwardPull => "云端有新进度 · 待下载",
        CloudSyncRelation.Diverged => "两台电脑的进度不同",
        CloudSyncRelation.Error => "云同步出错",
        _ => "未知状态",
    };

    public static string FormatSaveWatcherStatusLabel(SaveWatcherStatusKind status) => status switch
    {
        SaveWatcherStatusKind.Watching => "自动备份中",
        SaveWatcherStatusKind.Debouncing => "游戏正在存档，稍后备份",
        SaveWatcherStatusKind.Capturing => "正在备份…",
        SaveWatcherStatusKind.Error => "自动备份出错",
        _ => "未开启自动备份",
    };

    public static string FormatDeduplicationPercent(double ratio)
    {
        double pct = Math.Clamp(ratio, 0.0, 1.0) * 100.0;
        return string.Create(CultureInfo.InvariantCulture, $"节省 {pct:0}% 空间");
    }

    public static string FormatByteDelta(long deltaBytes)
    {
        if (deltaBytes == 0)
        {
            return "±0 B";
        }

        string sign = deltaBytes > 0 ? "+" : "-";
        return $"{sign}{FormatByteSize(Math.Abs(deltaBytes))}";
    }
}
