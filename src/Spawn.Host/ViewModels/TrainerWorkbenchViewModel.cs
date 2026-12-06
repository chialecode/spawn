using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Core.AntiCheat;
using Spawn.Host.Helpers;
using Spawn.Modules.Progress.Catalog;
using Spawn.Modules.Progress.Runtime;
using Spawn.Modules.Progress.Security;

namespace Spawn.Host.ViewModels;

/// <summary>
/// ViewModel powering the Game Detail <c>修改器</c> sub-tab (<see cref="GameDetailSubTab.Trainers"/>):
/// four-state anti-cheat safety gate, single-primary-button 3-state machine (Unbound / Ready / Running),
/// clean-room FLiNG discovery + Challenge fallback + multi-EXE selection + 225/226 quarantine diagnostics,
/// virtualized hotkey proxy with FreeHosted manual entries, VirusTotal hash link, and pre-trainer save snapshot rollback.
/// </summary>
public sealed partial class TrainerWorkbenchViewModel : ObservableObject, IDisposable
{
    private readonly SpawnPaths _paths;
    private readonly SpawnDatabase _db;
    private readonly ITrainerCatalogService _catalogService;
    private readonly ITrainerRuntimeService _runtimeService;
    private readonly IPreTrainerSaveSnapshotService _snapshotService;
    private readonly ITrainerSafetyGate _safetyGate;
    private readonly IAntiCheatGuardService _antiCheatGuard;
    private readonly IGameLibraryService _libraryService;
    private readonly IGameLaunchService _launchService;
    private readonly Action<string> _openExternalUrl;
    private readonly Action<string> _copyToClipboard;
    private readonly Func<string, IReadOnlyList<SafeProcessEntry>> _directoryProcessFinder;
    private readonly ISaveTimeMachineService? _saveTimeMachineService;
    private readonly Dictionary<string, string> _gameTitleCache = new(StringComparer.OrdinalIgnoreCase);

    private GameListItemViewModel? _currentGame;
    private TrainerCandidate? _pendingMultiExeCandidate;
    private string? _pendingMultiExeLocalPath;
    private string? _pendingMultiExeReplaceTrainerId;
    private string? _guardActiveProtectedGameId;
    private IReadOnlyList<string> _guardDetectedResidualProcesses = [];
    private int _loadGeneration;
    private bool _disposed;

    public event Action<string, bool>? StatusFeedbackRequested;
    public event Action? OpenTrainerSettingsRequested;
    public event Func<string, Task>? GameRecordUpdatedRequested;
    public event Func<string, Task>? TrainerCatalogChangedRequested;

    public string? CurrentGameId => _currentGame?.GameId;

    public ObservableCollection<TrainerCatalogRecord> BoundTrainers { get; } = [];
    public ObservableCollection<TrainerCandidateItemViewModel> MatchCandidates { get; } = [];
    public ObservableCollection<TrainerHotkeyRowViewModel> Hotkeys { get; } = [];
    public ObservableCollection<PreTrainerSnapshotItemViewModel> PreTrainerSnapshots { get; } = [];
    public ObservableCollection<TrainerExecutableChoice> PendingExecutableChoices { get; } = [];
    public ObservableCollection<TrainerCompanionReadmeDto> CompanionReadmes { get; } = [];

    [ObservableProperty]
    private TrainerRuntimeState _runtimeState = TrainerRuntimeState.Unbound;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _busyMessage = string.Empty;

    [ObservableProperty]
    private TrainerCatalogRecord? _activeTrainer;

    [ObservableProperty]
    private TrainerAllowanceDecision? _allowanceDecision;

    [ObservableProperty]
    private VerifiedOfflineBypass? _offlineBypassStatus;

    [ObservableProperty]
    private LiveAntiCheatProbeReport? _liveAntiCheatProbe;

    [ObservableProperty]
    private AntiCheatGuardPhase _guardPhase = AntiCheatGuardPhase.IdleSafe;

    [ObservableProperty]
    private double _guardCooldownRemainingSeconds;

    [ObservableProperty]
    private string _guardActiveProtectedGameTitle = string.Empty;

    [ObservableProperty]
    private bool _isVanguardWarningExpanded;

    [ObservableProperty]
    private bool _isOfflinePanelExpanded = true;

    [ObservableProperty]
    private bool _offlineConfirmationChecked;

    [ObservableProperty]
    private bool _isOriginalWindowVisible = true;

    [ObservableProperty]
    private string _searchOverrideText = string.Empty;

    [ObservableProperty]
    private string _effectiveSearchQueryLabel = string.Empty;

    [ObservableProperty]
    private bool _showBrowserFallbackCard;

    [ObservableProperty]
    private string? _fallbackBrowserUrl;

    [ObservableProperty]
    private string _browserFallbackMessage = string.Empty;

    [ObservableProperty]
    private bool _showQuarantineCard;

    [ObservableProperty]
    private string _quarantineDiagnosticMessage = string.Empty;

    [ObservableProperty]
    private bool _isSmartAppControlBlocked;

    [ObservableProperty]
    private bool _showCheatEngineMissingCard;

    [ObservableProperty]
    private string _cheatEngineMissingMessage = string.Empty;

    [ObservableProperty]
    private bool _isReadmePreviewExpanded;

    [ObservableProperty]
    private TrainerCompanionReadmeDto? _selectedCompanionReadme;

    [ObservableProperty]
    private bool _showMultiExecutablePicker;

    [ObservableProperty]
    private TrainerExecutableChoice? _selectedExecutableChoice;

    [ObservableProperty]
    private string _gameUpdateDriftNotice = string.Empty;

    [ObservableProperty]
    private string _latestSnapshotNoticeText = string.Empty;

    [ObservableProperty]
    private string _externalGameLaunchNotice = string.Empty;

    [ObservableProperty]
    private string _otherRunningTrainerGameTitle = string.Empty;

    [ObservableProperty]
    private string _newManualHotkeyLabel = string.Empty;

    [ObservableProperty]
    private string _newManualHotkeyChord = "Num 1";

    [ObservableProperty]
    private TrainerHotkeyEntryKind _newManualHotkeyEntryKind = TrainerHotkeyEntryKind.Toggle;

    [ObservableProperty]
    private bool _inheritManualHotkeysOnReplace = true;

    [ObservableProperty]
    private PreTrainerSnapshotItemViewModel? _pendingRollbackSnapshot;

    [ObservableProperty]
    private bool _isRemoveConfirmOpen;

    [ObservableProperty]
    private bool _isSelectedGameRunning;

    [ObservableProperty]
    private double _downloadProgressPercent;

    [ObservableProperty]
    private string _downloadStageText = string.Empty;

    public bool HasSelectedGame => _currentGame is not null;
    public bool HasBoundTrainer => ActiveTrainer is not null;
    public bool HasMultipleBoundTrainers => BoundTrainers.Count > 1;
    public IReadOnlyList<string> GuardDetectedResidualProcesses => _guardDetectedResidualProcesses;
    public string GuardPhaseDisplayText => UiFormatters.FormatAntiCheatGuardPhase(GuardPhase);

    public TrainerCatalogRecord? SelectedTrainer
    {
        get => ActiveTrainer;
        set
        {
            if (value is not null
                && !string.Equals(ActiveTrainer?.TrainerId, value.TrainerId, StringComparison.OrdinalIgnoreCase))
            {
                _ = SelectTrainerAsync(value);
            }
        }
    }

    public bool NewManualHotkeyIsTriggerOnce
    {
        get => NewManualHotkeyEntryKind == TrainerHotkeyEntryKind.Trigger;
        set
        {
            TrainerHotkeyEntryKind next = value ? TrainerHotkeyEntryKind.Trigger : TrainerHotkeyEntryKind.Toggle;
            if (NewManualHotkeyEntryKind != next)
            {
                NewManualHotkeyEntryKind = next;
                OnPropertyChanged();
            }
        }
    }

    public bool IsRollbackConfirmOpen => PendingRollbackSnapshot is not null;

    public string RollbackConfirmPromptText => PendingRollbackSnapshot is null
        ? string.Empty
        : $"把存档恢复到 {PendingRollbackSnapshot.CreatedAtText} 的备份（{PendingRollbackSnapshot.MetricsText}）？恢复前会先自动备份当前存档。";

    public string RemoveConfirmPromptText => ActiveTrainer is null
        ? string.Empty
        : $"移除修改器「{TrainerDisplayTitle}」和它的热键设置？已有的存档备份不会被删除。";

    public bool IsRunningForCurrentGame =>
        _runtimeService.ActiveSession is { } active
        && _currentGame is not null
        && string.Equals(active.GameId, _currentGame.GameId, StringComparison.OrdinalIgnoreCase);

    public bool IsRunningForOtherGame =>
        _runtimeService.ActiveSession is { } active
        && (_currentGame is null
            || !string.Equals(active.GameId, _currentGame.GameId, StringComparison.OrdinalIgnoreCase));

    public string OtherRunningTrainerConflictText => IsRunningForOtherGame
        ? $"游戏「{(string.IsNullOrWhiteSpace(OtherRunningTrainerGameTitle) ? _runtimeService.ActiveSession?.GameId : OtherRunningTrainerGameTitle)}」的修改器正在运行，同一时间只能运行一个修改器。"
        : string.Empty;

    public bool HasExternalGameLaunchNotice => !string.IsNullOrWhiteSpace(ExternalGameLaunchNotice);
    public string SelectedExecutableChoiceSummaryText => SelectedExecutableChoice?.DisplaySummary ?? string.Empty;
    public bool CanRedownloadQuarantinedTrainer => ShowQuarantineCard && HasValidExternalSourceUrl && !IsBusy;

    public bool IsGuardLocked => GuardPhase != AntiCheatGuardPhase.IdleSafe;

    public string GuardLockBannerText => GuardPhase switch
    {
        AntiCheatGuardPhase.ProtectedRunning => !string.IsNullOrWhiteSpace(GuardActiveProtectedGameTitle)
            ? $"网游「{GuardActiveProtectedGameTitle}」正在运行，为保护你的账号，修改器和热键已停用。"
            : "有网游正在运行，为保护你的账号，修改器和热键已停用。",
        AntiCheatGuardPhase.ResidualGuardWatch => _guardDetectedResidualProcesses.Count > 0
            ? $"等待网游完全退出（还在运行：{string.Join("、", _guardDetectedResidualProcesses)}），退出 15 秒后恢复…"
            : "等待网游的反作弊程序完全退出…",
        AntiCheatGuardPhase.CooldownLocked =>
            string.Create(CultureInfo.InvariantCulture, $"网游刚退出，{Math.Max(1, Math.Ceiling(GuardCooldownRemainingSeconds)):0} 秒后修改器和热键可用"),
        _ => string.Empty,
    };

    /// <summary>
    /// True for Tier 1, Tier 3, or Tier 2 without verified single-player capability: physically hides ALL download/launch/hotkey controls.
    /// </summary>
    public bool IsProtectedOnlineGameBlocked =>
        _currentGame is not null
        && (AllowanceDecision?.Outcome == TrainerAllowanceOutcome.BlockedByTier
            || (_currentGame.Record.AntiCheatTier is AntiCheatTier.Tier1 or AntiCheatTier.Tier3));

    public bool IsOfflineSinglePlayerVerificationPending =>
        ShowProtectedFenceCard && AllowanceDecision?.IsOfflineSinglePlayerVerificationPending == true;

    public bool CanRetryOfflineVerification => IsOfflineSinglePlayerVerificationPending && !IsBusy;

    /// <summary>
    /// True for hybrid single-player Tier 2 games eligible for controlled <c>VerifiedOfflineBypass</c>.
    /// </summary>
    public bool IsHybridSinglePlayerGame =>
        _currentGame is not null
        && !IsProtectedOnlineGameBlocked
        && _currentGame.Record.AntiCheatTier == AntiCheatTier.Tier2
        && (OfflineBypassStatus?.IsEligible == true
            || AllowanceDecision?.CanConfirmOfflineBypass == true
            || AllowanceDecision?.UsedVerifiedOfflineBypass == true
            || _currentGame.Record.VerifiedOfflineBypass);

    public bool IsOfflineBypassConfirmed => OfflineBypassStatus?.IsConfirmed == true;
    public bool IsLiveAntiCheatClear => LiveAntiCheatProbe?.IsClearForTrainer ?? (OfflineBypassStatus?.IsLiveAntiCheatClear ?? true);

    public bool ShowProtectedFenceCard => HasSelectedGame && IsProtectedOnlineGameBlocked;
    public bool ShowTrainerWorkspaceControls => HasSelectedGame && !IsProtectedOnlineGameBlocked;
    public bool ShowHybridOfflinePanel => ShowTrainerWorkspaceControls && IsHybridSinglePlayerGame;

    public bool IsHybridExecutableAntiCheatLauncher =>
        ShowHybridOfflinePanel
        && _currentGame is not null
        && AntiCheatFeatureCatalog.IsAntiCheatLauncherExecutable(_currentGame.Record.ExecutableRelPath);

    public string HybridAntiCheatLauncherWarningText => IsHybridExecutableAntiCheatLauncher
        ? $"当前配置启动程序「{Path.GetFileName(_currentGame!.Record.ExecutableRelPath)}」会同时启动反作弊。请在游戏属性里改用离线模式的主程序。"
        : string.Empty;

    public bool ShowVanguardIdleWarning =>
        ShowTrainerWorkspaceControls
        && (AllowanceDecision?.IsVanguardIdleWarning == true
            || AllowanceDecision?.Outcome == TrainerAllowanceOutcome.VanguardIdleWarning
            || AllowanceDecision?.Outcome == TrainerAllowanceOutcome.BlockedByVanguardStrictMode
            || LiveAntiCheatProbe?.IsVanguardKernelIdleLoaded == true);

    public bool IsBlockedByVanguardStrictMode =>
        AllowanceDecision?.Outcome == TrainerAllowanceOutcome.BlockedByVanguardStrictMode;

    public string VanguardWarningSummaryText => IsBlockedByVanguardStrictMode
        ? "电脑上装有 Riot Vanguard，且开启了 Vanguard 严格模式，修改器不会启动。"
        : "电脑上装有 Riot Vanguard（Valorant / LoL 的反作弊），目前没在运行。用修改器前请确认没开 Valorant 或 LoL。";

    public string ProtectedFenceTitleText => _currentGame is null
        ? string.Empty
        : (IsOfflineSinglePlayerVerificationPending
            ? "暂时无法确认这个游戏有没有单人模式"
            : "网游 · 不能用修改器");

    /// <summary>Player explanation of the fence; the safety gate's own reason is in <see cref="ProtectedFenceTechnicalText"/>.</summary>
    public string ProtectedFenceDescriptionText => IsOfflineSinglePlayerVerificationPending
        ? "联网后点「重新检查」。确认有单人模式后，可以在离线模式下使用修改器；在那之前，为保护你的账号，不能搜索、下载或启动修改器。"
        : "这是有反作弊保护的网游。为防止账号被封，SPAWN 不会为它搜索、下载或启动修改器，也不会发送热键。";

    /// <summary>Raw reason from the trainer safety gate (Tier, signature, fallback); technical details only.</summary>
    public string ProtectedFenceTechnicalText => AllowanceDecision?.Message ?? string.Empty;

    public string LiveAntiCheatStatusText
    {
        get
        {
            if (LiveAntiCheatProbe is null)
            {
                return IsLiveAntiCheatClear
                    ? "反作弊没在运行"
                    : "反作弊正在运行，不能启动修改器";
            }

            if (LiveAntiCheatProbe.IsClearForTrainer)
            {
                return "检查通过：反作弊没在运行";
            }

            var indicators = LiveAntiCheatProbe.ActiveAntiCheatProcesses
                .Concat(LiveAntiCheatProbe.ActiveSessionAntiCheatDrivers)
                .ToList();
            if (LiveAntiCheatProbe.IsVanguardClientActive)
            {
                indicators.Add("vgc.exe");
            }

            return $"反作弊还在运行（{string.Join("、", indicators)}），请用离线模式重新启动游戏后再试。";
        }
    }

    public string HybridOfflineStatusBadgeText =>
        IsOfflineBypassConfirmed && IsLiveAntiCheatClear
            ? "离线模式 · 可用修改器"
            : (IsOfflineBypassConfirmed ? "等待反作弊退出" : "需确认离线模式");

    // 3-State Single Primary Button Machine
    public bool IsActiveTrainerCheatEngineTable => ActiveTrainer?.IsCheatEngineArtifact == true;
    public bool HasActiveTrainerArtifactBadge => IsActiveTrainerCheatEngineTable;
    public string ActiveTrainerArtifactBadgeText => ActiveTrainer?.ArtifactKind switch
    {
        TrainerArtifactKind.CheatTable => "修改表",
        TrainerArtifactKind.CheatEngineTrainer => "修改表",
        _ => string.Empty,
    };

    public bool HasCompanionReadmes => CompanionReadmes.Count > 0;
    public bool HasMultipleCompanionReadmes => CompanionReadmes.Count > 1;
    public string CompanionReadmeHeaderText => CompanionReadmes.Count == 1
        ? $"随包说明 · {CompanionReadmes[0].RelativePath}"
        : $"随包说明（{CompanionReadmes.Count} 份文档）";
    public string CompanionReadmeToggleText => IsReadmePreviewExpanded ? "收起" : "查看";
    public string ActiveCompanionReadmeContent =>
        SelectedCompanionReadme?.Content
        ?? (CompanionReadmes.Count > 0 ? CompanionReadmes[0].Content : string.Empty);
    public bool IsActiveCompanionReadmeTruncated =>
        (SelectedCompanionReadme ?? CompanionReadmes.FirstOrDefault())?.IsTruncated == true;

    public string PrimaryActionButtonText => IsRunningForCurrentGame
        ? (IsActiveTrainerCheatEngineTable ? "运行中 · 停止 Cheat Engine" : "运行中 · 停止修改器")
        : (HasBoundTrainer
            ? (IsActiveTrainerCheatEngineTable ? "使用 Cheat Engine 启动" : "启动修改器")
            : "匹配修改器");

    public bool IsPrimaryButtonRunningStyle => IsRunningForCurrentGame;
    public bool ShowUnboundSecondaryImportButton => ShowTrainerWorkspaceControls && !HasBoundTrainer && !IsRunningForCurrentGame;
    public bool ShowReadyMoreMenuButton => ShowTrainerWorkspaceControls && HasBoundTrainer;
    public bool CanModifyBoundTrainer => HasBoundTrainer && !IsRunningForCurrentGame && !IsBusy;
    public bool ShowRunningWindowToggleButton => ShowTrainerWorkspaceControls && IsRunningForCurrentGame;

    /// <summary>Header keeps one primary button (#84); every other action lives in the ⋯ menu, available in all states.</summary>
    public bool ShowMoreMenuButton => ShowTrainerWorkspaceControls;

    /// <summary>
    /// The English search-term strip shows before a trainer is installed, while search results or the browser fallback
    /// are on screen, or after the player picks 「换个词重新搜索…」 in ⋯ (#84 review).
    /// </summary>
    public bool ShowSearchOverrideStrip => ShowUnboundSecondaryImportButton
        || (ShowTrainerWorkspaceControls
            && !IsRunningForCurrentGame
            && (IsSearchOverrideRequested || HasMatchCandidates || RuntimeState == TrainerRuntimeState.FallbackBrowser));

    [ObservableProperty]
    private bool _isSearchOverrideRequested;

    partial void OnIsSearchOverrideRequestedChanged(bool value) => OnPropertyChanged(nameof(ShowSearchOverrideStrip));

    [RelayCommand]
    private void OpenSearchOverride() => IsSearchOverrideRequested = true;

    public string OriginalWindowToggleButtonText => IsOriginalWindowVisible ? "隐藏原窗口" : "显示原窗口";

    public bool CanLaunchOrRunTrainer =>
        ShowTrainerWorkspaceControls
        && !IsGuardLocked
        && !IsBlockedByVanguardStrictMode
        && (!IsHybridSinglePlayerGame || (IsOfflineBypassConfirmed && IsLiveAntiCheatClear));

    public bool IsPrimaryActionButtonEnabled =>
        !IsBusy
        && ShowTrainerWorkspaceControls
        && (IsRunningForCurrentGame
            || (!IsGuardLocked
                && (!HasBoundTrainer || CanLaunchOrRunTrainer)));

    public bool CanTriggerHotkeys => IsRunningForCurrentGame && !IsGuardLocked && !IsBusy;

    public bool IsFreeHostedMode => ActiveTrainer?.ParseMode == TrainerParseMode.FreeHosted;
    public bool HasMatchCandidates => MatchCandidates.Count > 0;
    public bool HasHotkeys => Hotkeys.Count > 0;
    public bool HasPreTrainerSnapshots => PreTrainerSnapshots.Count > 0;
    public bool HasGameUpdateDriftNotice => !string.IsNullOrWhiteSpace(GameUpdateDriftNotice);
    public bool HasLatestSnapshotNotice => !string.IsNullOrWhiteSpace(LatestSnapshotNoticeText);
    public bool IsDownloading => RuntimeState == TrainerRuntimeState.Downloading;

    /// <summary>Settings key remembering that the user confirmed the trainer source disclosure once (D-37).</summary>
    public const string SettingKeySourceDisclosureAcknowledged = "trainer.source_disclosure_acknowledged";

    private bool _sourceDisclosureAcknowledged;

    /// <summary>
    /// Shows a confirmation dialog and returns whether the user accepted. Wired by the shell to its native dialog;
    /// when unset (headless tests), the disclosure is treated as accepted but not persisted.
    /// </summary>
    public Func<ShellConfirmPrompt, bool>? ConfirmPromptHandler { get; set; }

    // Provenance disclosures & active trainer metadata summary
    public string OnlineDiscoveryDisclosureTitle { get; } = TrainerSourceProvenance.OnlineDiscoveryDisclosureTitle;
    public string OnlineDiscoveryDisclosureBody { get; } = TrainerSourceProvenance.OnlineDiscoveryDisclosureBody;
    public string UnboundProvenanceHintText { get; } = TrainerSourceProvenance.UnboundProvenanceHintText;

    public TrainerSourceProvenanceInfo? ActiveTrainerProvenance =>
        ActiveTrainer is null ? null : TrainerSourceProvenance.DescribeRecord(ActiveTrainer);

    public string TrainerDisplayTitle => ActiveTrainer?.DisplayName ?? "未绑定修改器";
    public bool IsActiveTrainerExternalWebSource => ActiveTrainerProvenance?.IsExternalWebsite == true;
    public string TrainerSourceDomainText => ActiveTrainer is not null
        && ActiveTrainer.Provider == TrainerProviderKind.LocalImport
        && ActiveTrainer.IsCheatEngineArtifact
            ? "本地导入 · Cheat Engine 表格"
            : (ActiveTrainerProvenance?.BadgeText ?? string.Empty);
    public string TrainerSourceHostText => ActiveTrainerProvenance?.SourceHost ?? string.Empty;
    public bool HasValidExternalSourceUrl => ActiveTrainerProvenance?.HasValidHttpsSourceUrl == true;
    public string TrainerSourcePageUrl => ActiveTrainerProvenance?.ValidatedHttpsSourceUrl ?? string.Empty;
    public string TrainerSourcePageDisplayLine => HasValidExternalSourceUrl
        ? $"来源网页：{TrainerSourcePageUrl}"
        : string.Empty;
    public string TrainerSourceCompactOriginText => ActiveTrainerProvenance?.CompactOriginSummary ?? string.Empty;
    public string TrainerSourceProvenanceNoteText => ActiveTrainerProvenance?.DetailedDisclosureText ?? string.Empty;
    public string TrainerVersionAndDateText => ActiveTrainer is null
        ? string.Empty
        : $"{ActiveTrainer.VersionLabel ?? "本地版本"}{(string.IsNullOrWhiteSpace(ActiveTrainer.SourceUpdatedAt) ? string.Empty : $" · {ActiveTrainer.SourceUpdatedAt}")}";
    public string TrainerFileMetaText => ActiveTrainer is null
        ? string.Empty
        : (ActiveTrainer.IsCheatEngineArtifact
            ? $"{UiFormatters.FormatByteSize(ActiveTrainer.FileSize ?? 0)} · {(ActiveTrainer.ArtifactKind == TrainerArtifactKind.CheatEngineTrainer ? "Cheat Engine 修改表 (.cetrainer)" : "Cheat Engine 修改表 (.ct)")}"
            : $"{UiFormatters.FormatByteSize(ActiveTrainer.FileSize ?? 0)} · {ActiveTrainer.PeMachine ?? "x64"} · {(ActiveTrainer.RequiresAdmin ? "需管理员 (Level 2 UAC)" : "普通权限 (Level 1)")} · {UiFormatters.FormatTrainerAuthenticodeLabel(ActiveTrainer.AuthenticodeStatus)}");
    public string TrainerPinnedSha256Short => ActiveTrainer is null
        ? string.Empty
        : (ActiveTrainer.FileSha256.Length > 16 ? $"{ActiveTrainer.FileSha256[..16]}…" : ActiveTrainer.FileSha256);
    public string TrainerPinnedSha256Full => ActiveTrainer?.FileSha256 ?? string.Empty;

    public string HotkeyProxyDisclaimerText => IsFreeHostedMode
        ? "SPAWN 会替你按下修改器的热键。可以在下方手动添加常用热键；开关只表示 SPAWN 按过的状态。"
        : "SPAWN 会替你按下修改器的热键；如果游戏本身也用了相同的键，会一起触发。开关只表示 SPAWN 按过的状态，和游戏里不一致时，可以在右上角 ⋯ 菜单点「重置开关状态」。";

    public TrainerWorkbenchViewModel(
        SpawnPaths paths,
        SpawnDatabase db,
        ITrainerCatalogService catalogService,
        ITrainerRuntimeService runtimeService,
        IPreTrainerSaveSnapshotService snapshotService,
        ITrainerSafetyGate safetyGate,
        IAntiCheatGuardService antiCheatGuard,
        IGameLibraryService libraryService,
        IGameLaunchService launchService,
        Action<string>? openExternalUrl = null,
        Action<string>? copyToClipboard = null,
        Func<string, IReadOnlyList<SafeProcessEntry>>? directoryProcessFinder = null,
        ISaveTimeMachineService? saveTimeMachineService = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _catalogService = catalogService ?? throw new ArgumentNullException(nameof(catalogService));
        _runtimeService = runtimeService ?? throw new ArgumentNullException(nameof(runtimeService));
        _snapshotService = snapshotService ?? throw new ArgumentNullException(nameof(snapshotService));
        _safetyGate = safetyGate ?? throw new ArgumentNullException(nameof(safetyGate));
        _antiCheatGuard = antiCheatGuard ?? throw new ArgumentNullException(nameof(antiCheatGuard));
        _libraryService = libraryService ?? throw new ArgumentNullException(nameof(libraryService));
        _launchService = launchService ?? throw new ArgumentNullException(nameof(launchService));
        _openExternalUrl = openExternalUrl ?? OpenUrlWithShell;
        _copyToClipboard = copyToClipboard ?? CopyTextToSystemClipboard;
        _directoryProcessFinder = directoryProcessFinder
            ?? (static dir => SafeProcessInspector.FindProcessesUnderDirectory(dir, excludeAuxiliary: true));
        _saveTimeMachineService = saveTimeMachineService;

        UpdateGuardSnapshot(_antiCheatGuard.CurrentSnapshot);
        _runtimeService.StateChanged += OnRuntimeStateChanged;
        _antiCheatGuard.StateChanged += OnAntiCheatGuardStateChanged;
    }

    partial void OnActiveTrainerChanged(TrainerCatalogRecord? value)
    {
        OnPropertyChanged(nameof(SelectedTrainer));
        OnPropertyChanged(nameof(RemoveConfirmPromptText));
        OnPropertyChanged(nameof(IsActiveTrainerCheatEngineTable));
        OnPropertyChanged(nameof(HasActiveTrainerArtifactBadge));
        OnPropertyChanged(nameof(ActiveTrainerArtifactBadgeText));
    }

    partial void OnIsReadmePreviewExpandedChanged(bool value) =>
        OnPropertyChanged(nameof(CompanionReadmeToggleText));

    partial void OnSelectedCompanionReadmeChanged(TrainerCompanionReadmeDto? value)
    {
        OnPropertyChanged(nameof(ActiveCompanionReadmeContent));
        OnPropertyChanged(nameof(IsActiveCompanionReadmeTruncated));
    }

    partial void OnPendingRollbackSnapshotChanged(PreTrainerSnapshotItemViewModel? value)
    {
        OnPropertyChanged(nameof(IsRollbackConfirmOpen));
        OnPropertyChanged(nameof(RollbackConfirmPromptText));
    }

    partial void OnSelectedExecutableChoiceChanged(TrainerExecutableChoice? value) =>
        OnPropertyChanged(nameof(SelectedExecutableChoiceSummaryText));

    partial void OnNewManualHotkeyEntryKindChanged(TrainerHotkeyEntryKind value) =>
        OnPropertyChanged(nameof(NewManualHotkeyIsTriggerOnce));

    partial void OnExternalGameLaunchNoticeChanged(string value) =>
        OnPropertyChanged(nameof(HasExternalGameLaunchNotice));

    partial void OnOtherRunningTrainerGameTitleChanged(string value) =>
        OnPropertyChanged(nameof(OtherRunningTrainerConflictText));

    partial void OnShowQuarantineCardChanged(bool value) =>
        OnPropertyChanged(nameof(CanRedownloadQuarantinedTrainer));

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanModifyBoundTrainer));
        OnPropertyChanged(nameof(CanRedownloadQuarantinedTrainer));
        OnPropertyChanged(nameof(CanRetryOfflineVerification));
    }

    public Task LoadForGameAsync(GameListItemViewModel? game, CancellationToken ct = default) =>
        LoadForGameAndTrainerAsync(game, preferredTrainerId: null, ct);

    public async Task LoadForGameAndTrainerAsync(
        GameListItemViewModel? game,
        string? preferredTrainerId,
        CancellationToken ct = default)
    {
        int generation = Interlocked.Increment(ref _loadGeneration);
        bool isDifferentGame = !string.Equals(_currentGame?.GameId, game?.GameId, StringComparison.OrdinalIgnoreCase);
        _currentGame = game;

        if (isDifferentGame)
        {
            // Clear stale per-game search override and transient notices whenever switching games.
            SearchOverrideText = string.Empty;
            EffectiveSearchQueryLabel = string.Empty;
            GameUpdateDriftNotice = string.Empty;
            LatestSnapshotNoticeText = string.Empty;
            ExternalGameLaunchNotice = string.Empty;
            MatchCandidates.Clear();
            IsSearchOverrideRequested = false;
        }

        PendingRollbackSnapshot = null;
        IsRemoveConfirmOpen = false;
        PendingExecutableChoices.Clear();
        ShowMultiExecutablePicker = false;
        ShowBrowserFallbackCard = false;
        ShowQuarantineCard = false;
        IsSmartAppControlBlocked = false;
        ShowCheatEngineMissingCard = false;
        CheatEngineMissingMessage = string.Empty;
        _pendingMultiExeCandidate = null;
        _pendingMultiExeLocalPath = null;
        _pendingMultiExeReplaceTrainerId = null;

        if (game is null)
        {
            IsSelectedGameRunning = false;
            ActiveTrainer = null;
            BoundTrainers.Clear();
            Hotkeys.Clear();
            CompanionReadmes.Clear();
            SelectedCompanionReadme = null;
            IsReadmePreviewExpanded = false;
            PreTrainerSnapshots.Clear();
            AllowanceDecision = null;
            OfflineBypassStatus = null;
            LiveAntiCheatProbe = null;
            RuntimeState = TrainerRuntimeState.Unbound;
            NotifyAllDerivedStates();
            return;
        }

        _gameTitleCache[game.GameId] = game.Title;
        UpdateGuardSnapshot(_antiCheatGuard.CurrentSnapshot);
        if (GuardPhase == AntiCheatGuardPhase.ProtectedRunning && !string.IsNullOrWhiteSpace(_guardActiveProtectedGameId))
        {
            await ResolveProtectedGameTitleAsync(_guardActiveProtectedGameId, ct).ConfigureAwait(true);
        }

        await RefreshOtherRunningTrainerConflictTitleAsync(ct).ConfigureAwait(true);

        TrainerSettingsDto settings = await _db.GetTrainerSettingsAsync(ct).ConfigureAwait(true);
        if (generation != Volatile.Read(ref _loadGeneration))
        {
            return;
        }

        // Single consolidated safety evaluation (1 live anti-cheat probe instead of 3).
        TrainerGameSafetySnapshot safetySnapshot = await _safetyGate
            .EvaluateGameSafetySnapshotAsync(game.Record, settings.StrictVanguardMode, ct)
            .ConfigureAwait(true);
        if (generation != Volatile.Read(ref _loadGeneration))
        {
            return;
        }

        bool blockedByTier = safetySnapshot.AllowanceDecision.Outcome == TrainerAllowanceOutcome.BlockedByTier
            || game.Record.AntiCheatTier is AntiCheatTier.Tier1 or AntiCheatTier.Tier3;

        IReadOnlyList<TrainerCatalogRecord> loadedTrainers = [];
        TrainerCatalogRecord? selectedTrainer = null;
        IReadOnlyList<TrainerHotkeyBindingRecord> loadedBindings = [];
        IReadOnlyList<TrainerCompanionReadmeDto> loadedReadmes = [];
        IReadOnlyList<MergedSnapshotEntry> loadedSnapshots = [];
        bool gameRunning = false;

        if (!blockedByTier)
        {
            loadedTrainers = await _catalogService.ListForGameAsync(game.GameId, ct).ConfigureAwait(true);
            selectedTrainer = ResolvePreferredTrainer(loadedTrainers, preferredTrainerId);

            if (selectedTrainer is not null)
            {
                loadedBindings = await _catalogService.GetHotkeysAsync(selectedTrainer.TrainerId, ct).ConfigureAwait(true);
                loadedReadmes = await _catalogService.GetCompanionReadmesAsync(selectedTrainer.TrainerId, ct).ConfigureAwait(true);
            }

            loadedSnapshots = await LoadMergedSnapshotsAsync(game.GameId, ct).ConfigureAwait(true);
            gameRunning = IsGameRunningIncludingExternal(game);

            if (generation != Volatile.Read(ref _loadGeneration))
            {
                return;
            }
        }

        // Atomically commit new state and swap observable collections after all async I/O completes (zero flicker).
        AllowanceDecision = safetySnapshot.AllowanceDecision;
        LiveAntiCheatProbe = safetySnapshot.LiveProbe;
        OfflineBypassStatus = safetySnapshot.OfflineBypass;
        OfflineConfirmationChecked = safetySnapshot.OfflineBypass.IsConfirmed;
        IsSelectedGameRunning = gameRunning;

        if (!blockedByTier)
        {
            ActiveTrainer = selectedTrainer;
            ReplaceCollection(BoundTrainers, loadedTrainers);
            ReplaceCollection(
                Hotkeys,
                loadedBindings.OrderBy(h => h.SortOrder).Select(h => CreateHotkeyRow(h)));
            ApplyCompanionReadmes(loadedReadmes);
            ReplaceCollection(
                PreTrainerSnapshots,
                loadedSnapshots.Select(s => new PreTrainerSnapshotItemViewModel(
                    s.Record,
                    gameRunning,
                    RequestRollbackSnapshotAsync,
                    isTimeMachineSnapshot: s.IsTimeMachine)));
            GameUpdateDriftNotice = ComputeGameUpdateDriftNotice(selectedTrainer, game);
            RuntimeState = ResolveRuntimeState(selectedTrainer);
        }
        else
        {
            ActiveTrainer = null;
            BoundTrainers.Clear();
            Hotkeys.Clear();
            ApplyCompanionReadmes([]);
            PreTrainerSnapshots.Clear();
            GameUpdateDriftNotice = string.Empty;
            RuntimeState = TrainerRuntimeState.Unbound;
        }

        NotifyAllDerivedStates();
    }

    public async Task SelectTrainerAsync(TrainerCatalogRecord? trainer, CancellationToken ct = default)
    {
        if (trainer is null || _currentGame is null)
        {
            return;
        }

        if (IsRunningForCurrentGame)
        {
            StatusFeedbackRequested?.Invoke("当前修改器正在运行，请先停止后再切换版本", true);
            return;
        }

        TrainerCatalogRecord? match = BoundTrainers.FirstOrDefault(
            t => string.Equals(t.TrainerId, trainer.TrainerId, StringComparison.OrdinalIgnoreCase)) ?? trainer;

        IReadOnlyList<TrainerHotkeyBindingRecord> bindings = await _catalogService.GetHotkeysAsync(match.TrainerId, ct).ConfigureAwait(true);
        IReadOnlyList<TrainerCompanionReadmeDto> readmes = await _catalogService.GetCompanionReadmesAsync(match.TrainerId, ct).ConfigureAwait(true);
        ActiveTrainer = match;
        ReplaceCollection(Hotkeys, bindings.OrderBy(h => h.SortOrder).Select(h => CreateHotkeyRow(h)));
        ApplyCompanionReadmes(readmes);
        ShowCheatEngineMissingCard = false;
        CheatEngineMissingMessage = string.Empty;
        GameUpdateDriftNotice = ComputeGameUpdateDriftNotice(match, _currentGame);
        IsRemoveConfirmOpen = false;
        RuntimeState = ResolveRuntimeState(match);
        NotifyAllDerivedStates();
    }

    public async Task SelectTrainerByIdAsync(string trainerId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(trainerId) || _currentGame is null)
        {
            return;
        }

        TrainerCatalogRecord? match = BoundTrainers.FirstOrDefault(
            t => string.Equals(t.TrainerId, trainerId, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            IReadOnlyList<TrainerCatalogRecord> refreshed = await _catalogService.ListForGameAsync(_currentGame.GameId, ct).ConfigureAwait(true);
            ReplaceCollection(BoundTrainers, refreshed);
            match = refreshed.FirstOrDefault(t => string.Equals(t.TrainerId, trainerId, StringComparison.OrdinalIgnoreCase));
        }

        if (match is not null)
        {
            await SelectTrainerAsync(match, ct).ConfigureAwait(true);
        }
    }

    public void UpdateSelectedGameRunningState(bool isRunning)
    {
        IsSelectedGameRunning = isRunning;
        foreach (var snap in PreTrainerSnapshots)
        {
            snap.IsGameRunning = isRunning;
        }
    }

    public void SyncOriginalWindowVisibility(bool visible)
    {
        IsOriginalWindowVisible = visible;
        OnPropertyChanged(nameof(OriginalWindowToggleButtonText));
    }

    public Task RefreshSnapshotsForCurrentGameAsync(CancellationToken ct = default) =>
        _currentGame is not null
            ? RefreshSnapshotsOnlyAsync(_currentGame.GameId, ct)
            : Task.CompletedTask;

    public async Task ReloadCurrentGameIfMatchesAsync(string gameId, CancellationToken ct = default)
    {
        if (_currentGame is null || !string.Equals(_currentGame.GameId, gameId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!IsProtectedOnlineGameBlocked)
        {
            await RefreshBoundTrainerAndSnapshotsAsync(_currentGame.GameId, ActiveTrainer?.TrainerId, ct).ConfigureAwait(true);
        }

        NotifyAllDerivedStates();
    }

    public void UpdateGuardSnapshot(AntiCheatGuardSnapshot snapshot)
    {
        GuardPhase = snapshot.Phase;
        GuardCooldownRemainingSeconds = snapshot.RemainingCooldownSeconds;
        _guardDetectedResidualProcesses = snapshot.DetectedResidualProcesses ?? [];
        _guardActiveProtectedGameId = snapshot.ActiveProtectedGameId;

        if (snapshot.Phase == AntiCheatGuardPhase.ProtectedRunning && !string.IsNullOrWhiteSpace(snapshot.ActiveProtectedGameId))
        {
            string resolved = TryResolveGameTitleSynchronously(snapshot.ActiveProtectedGameId);
            GuardActiveProtectedGameTitle = resolved;
            if (!_gameTitleCache.ContainsKey(snapshot.ActiveProtectedGameId))
            {
                _ = ResolveProtectedGameTitleAsync(snapshot.ActiveProtectedGameId, CancellationToken.None);
            }
        }
        else
        {
            GuardActiveProtectedGameTitle = string.Empty;
        }

        OnPropertyChanged(nameof(IsGuardLocked));
        OnPropertyChanged(nameof(GuardPhaseDisplayText));
        OnPropertyChanged(nameof(GuardDetectedResidualProcesses));
        OnPropertyChanged(nameof(GuardLockBannerText));
        OnPropertyChanged(nameof(CanLaunchOrRunTrainer));
        OnPropertyChanged(nameof(IsPrimaryActionButtonEnabled));
        OnPropertyChanged(nameof(CanTriggerHotkeys));
    }

    [RelayCommand]
    public async Task RecheckGuardStatusAsync()
    {
        AntiCheatGuardSnapshot snapshot = _antiCheatGuard is AntiCheatGuardService concreteGuard
            ? concreteGuard.RecheckLiveResiduals()
            : _antiCheatGuard.CurrentSnapshot;

        UpdateGuardSnapshot(snapshot);
        if (snapshot.Phase == AntiCheatGuardPhase.ProtectedRunning && !string.IsNullOrWhiteSpace(snapshot.ActiveProtectedGameId))
        {
            await ResolveProtectedGameTitleAsync(snapshot.ActiveProtectedGameId, CancellationToken.None).ConfigureAwait(true);
        }

        if (_currentGame is not null)
        {
            await RefreshLiveAntiCheatProbeAsync().ConfigureAwait(true);
            return;
        }

        StatusFeedbackRequested?.Invoke(
            IsGuardLocked ? GuardLockBannerText : "检查完成：修改器可以使用。",
            IsGuardLocked);
    }

    [RelayCommand]
    public async Task RetrySafetyVerificationAsync()
    {
        if (_currentGame is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        BusyMessage = "正在重新检查这个游戏能不能用修改器…";
        NotifyAllDerivedStates();
        try
        {
            await LoadForGameAndTrainerAsync(_currentGame, ActiveTrainer?.TrainerId).ConfigureAwait(true);
            StatusFeedbackRequested?.Invoke(
                IsProtectedOnlineGameBlocked
                    ? ProtectedFenceDescriptionText
                    : "检查完成：可以在离线模式下使用修改器。",
                IsProtectedOnlineGameBlocked);
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
            NotifyAllDerivedStates();
        }
    }

    [RelayCommand]
    private void ToggleVanguardWarning() => IsVanguardWarningExpanded = !IsVanguardWarningExpanded;

    [RelayCommand]
    private void ToggleOfflinePanel() => IsOfflinePanelExpanded = !IsOfflinePanelExpanded;

    [RelayCommand]
    private void OpenTrainerSettings() => OpenTrainerSettingsRequested?.Invoke();

    [RelayCommand]
    private void ToggleReadmePreview() => IsReadmePreviewExpanded = !IsReadmePreviewExpanded;

    [RelayCommand]
    public void OpenCheatEngineOfficialWebsite() =>
        OpenExternalUrlSafe(CheatEngineDetectionResult.OfficialWebsiteUrl);

    public void NotifyDropRequiresGameSelection() =>
        StatusFeedbackRequested?.Invoke("请先在左侧选一个游戏，再把修改器或修改表文件拖进来", false);

    [RelayCommand]
    private async Task RefreshLiveAntiCheatProbeAsync()
    {
        if (_currentGame is null)
        {
            return;
        }

        TrainerSettingsDto settings = await _db.GetTrainerSettingsAsync().ConfigureAwait(true);
        TrainerGameSafetySnapshot safety = await _safetyGate
            .EvaluateGameSafetySnapshotAsync(_currentGame.Record, settings.StrictVanguardMode)
            .ConfigureAwait(true);
        LiveAntiCheatProbe = safety.LiveProbe;
        OfflineBypassStatus = safety.OfflineBypass;
        AllowanceDecision = safety.AllowanceDecision;
        OfflineConfirmationChecked = safety.OfflineBypass.IsConfirmed;
        NotifyAllDerivedStates();
        StatusFeedbackRequested?.Invoke(LiveAntiCheatStatusText, !IsLiveAntiCheatClear);
    }

    [RelayCommand]
    public async Task ConfirmOfflineBypassAsync()
    {
        if (_currentGame is null || !IsHybridSinglePlayerGame)
        {
            return;
        }

        await _libraryService.UpdateGameMetadataAsync(
            _currentGame.GameId,
            new GameMetadataUpdate
            {
                VerifiedOfflineBypass = true,
                VerifiedOfflineBypassAtUtc = DateTimeOffset.UtcNow,
            }).ConfigureAwait(true);

        var refreshed = await _libraryService.GetGameByIdAsync(_currentGame.GameId).ConfigureAwait(true);
        if (refreshed is not null)
        {
            _currentGame.UpdateRecord(refreshed);
        }

        if (GameRecordUpdatedRequested is not null)
        {
            await GameRecordUpdatedRequested(_currentGame.GameId).ConfigureAwait(true);
        }

        await RefreshLiveAntiCheatProbeAsync().ConfigureAwait(true);
        StatusFeedbackRequested?.Invoke("已确认离线模式。每次启动修改器前仍会检查反作弊是否在运行", false);
    }

    [RelayCommand]
    public async Task RevokeOfflineBypassAsync()
    {
        if (_currentGame is null)
        {
            return;
        }

        await _libraryService.UpdateGameMetadataAsync(
            _currentGame.GameId,
            new GameMetadataUpdate
            {
                VerifiedOfflineBypass = false,
            }).ConfigureAwait(true);

        var refreshed = await _libraryService.GetGameByIdAsync(_currentGame.GameId).ConfigureAwait(true);
        if (refreshed is not null)
        {
            _currentGame.UpdateRecord(refreshed);
        }

        if (GameRecordUpdatedRequested is not null)
        {
            await GameRecordUpdatedRequested(_currentGame.GameId).ConfigureAwait(true);
        }

        await RefreshLiveAntiCheatProbeAsync().ConfigureAwait(true);
        StatusFeedbackRequested?.Invoke("已撤销离线模式确认", false);
    }

    [RelayCommand]
    public async Task ExecutePrimaryActionAsync()
    {
        if (IsRunningForCurrentGame)
        {
            await StopTrainerAsync().ConfigureAwait(true);
        }
        else if (HasBoundTrainer)
        {
            await LaunchTrainerAsync().ConfigureAwait(true);
        }
        else
        {
            await MatchTrainersAsync().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Before the first online search, download or local import, explain once where trainers come from.
    /// The confirmation is remembered in settings; afterwards pages only keep short source labels.
    /// </summary>
    public async Task<bool> EnsureSourceDisclosureAcknowledgedAsync()
    {
        if (_sourceDisclosureAcknowledged)
        {
            return true;
        }

        string? stored = await _db.GetSettingAsync(SettingKeySourceDisclosureAcknowledged).ConfigureAwait(true);
        if (string.Equals(stored, "true", StringComparison.OrdinalIgnoreCase))
        {
            _sourceDisclosureAcknowledged = true;
            return true;
        }

        if (ConfirmPromptHandler is null)
        {
            return true;
        }

        // Let the caller's input event (e.g. a drag-drop from Explorer) finish before showing a modal prompt,
        // otherwise the drag source stays blocked while the dialog is open.
        await Task.Yield();

        bool accepted = ConfirmPromptHandler(new ShellConfirmPrompt(
            TrainerSourceProvenance.FirstUseDisclosureTitle,
            TrainerSourceProvenance.FirstUseDisclosureMessage,
            ConfirmLabel: TrainerSourceProvenance.FirstUseDisclosureConfirmLabel,
            CancelLabel: "取消"));
        if (!accepted)
        {
            return false;
        }

        _sourceDisclosureAcknowledged = true;
        try
        {
            await _db.SetSettingAsync(SettingKeySourceDisclosureAcknowledged, "true").ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // The answer still holds for this session; we only fail to remember it for the next launch.
            StatusFeedbackRequested?.Invoke($"没能保存「已了解修改器来源」的设置，下次启动会再提示一次：{ex.Message}", true);
        }

        return true;
    }

    [RelayCommand]
    public async Task MatchTrainersAsync()
    {
        if (_currentGame is null || IsProtectedOnlineGameBlocked || IsBusy)
        {
            return;
        }

        if (!await EnsureSourceDisclosureAcknowledgedAsync().ConfigureAwait(true))
        {
            return;
        }

        IsBusy = true;
        BusyMessage = "正在第三方网站 FLiNG Trainer 搜索修改器…";
        RuntimeState = TrainerRuntimeState.Matching;
        ShowBrowserFallbackCard = false;
        ShowQuarantineCard = false;
        NotifyAllDerivedStates();

        try
        {
            string? overrideQuery = string.IsNullOrWhiteSpace(SearchOverrideText) ? null : SearchOverrideText.Trim();
            TrainerMatchResult result = await _catalogService.MatchAsync(_currentGame.GameId, overrideQuery).ConfigureAwait(true);
            EffectiveSearchQueryLabel = string.IsNullOrWhiteSpace(result.EffectiveQuery)
                ? string.Empty
                : $"搜索词：{result.EffectiveQuery}（{UiFormatters.FormatTrainerTitleSource(result.QuerySource)}）";

            MatchCandidates.Clear();
            foreach (TrainerCandidate cand in result.Candidates)
            {
                MatchCandidates.Add(new TrainerCandidateItemViewModel(
                    cand,
                    LoadCandidateDetailsAsync,
                    DownloadCandidateAsync,
                    OpenExternalUrlSafe,
                    CopyCandidatePageUrlSafe));
            }

            if (result.FallbackToBrowserRecommended)
            {
                RuntimeState = TrainerRuntimeState.FallbackBrowser;
                ShowBrowserFallbackCard = true;
                FallbackBrowserUrl = result.FallbackBrowserUrl ?? "https://flingtrainer.com/";
                BrowserFallbackMessage = "网站要求人工验证，已停止自动搜索。请在浏览器打开网页下载，再把文件拖进这个窗口。";
                StatusFeedbackRequested?.Invoke(BrowserFallbackMessage, true);
            }
            else
            {
                RuntimeState = HasBoundTrainer ? TrainerRuntimeState.Ready : TrainerRuntimeState.Unbound;
                StatusFeedbackRequested?.Invoke(
                    result.Candidates.Count > 0
                        ? $"在第三方网站找到 {result.Candidates.Count} 个结果，确认来源后再下载"
                        : (result.Message ?? "没找到修改器，可以换个英文搜索词，或导入电脑上的修改器文件"),
                    result.Candidates.Count == 0);
            }
        }
        catch (Exception ex)
        {
            RuntimeState = HasBoundTrainer ? TrainerRuntimeState.Ready : TrainerRuntimeState.Unbound;
            StatusFeedbackRequested?.Invoke($"搜索修改器失败：{ex.Message}", true);
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
            NotifyAllDerivedStates();
        }
    }

    [RelayCommand]
    private async Task ImportLocalTrainerAsync()
    {
        if (_currentGame is null || IsProtectedOnlineGameBlocked || IsBusy)
        {
            return;
        }

        if (IsRunningForCurrentGame)
        {
            StatusFeedbackRequested?.Invoke("修改器正在运行，请先停止再导入。", true);
            return;
        }

        if (!await EnsureSourceDisclosureAcknowledgedAsync().ConfigureAwait(true))
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = HasBoundTrainer ? "选择新的修改器或修改表替换当前版本" : "选择修改器、修改表 (.ct/.cetrainer) 或压缩包",
            Filter = "修改器与修改表 (*.exe;*.ct;*.cetrainer;*.zip;*.rar;*.7z)|*.exe;*.ct;*.cetrainer;*.zip;*.rar;*.7z|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        if (HasBoundTrainer)
        {
            await ImportReplaceTrainerPathAsync(dialog.FileName, ActiveTrainer!.TrainerId, InheritManualHotkeysOnReplace).ConfigureAwait(true);
        }
        else
        {
            await ImportLocalTrainerPathAsync(dialog.FileName).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task ImportReplaceTrainerAsync()
    {
        if (_currentGame is null || IsProtectedOnlineGameBlocked || IsBusy)
        {
            return;
        }

        if (IsRunningForCurrentGame)
        {
            StatusFeedbackRequested?.Invoke("修改器正在运行中，请先停止后再执行覆盖导入。", true);
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "选择新的本地修改器、修改表 (.ct/.cetrainer) 或压缩包以覆盖当前绑定",
            Filter = "修改器与修改表 (*.exe;*.ct;*.cetrainer;*.zip;*.rar;*.7z)|*.exe;*.ct;*.cetrainer;*.zip;*.rar;*.7z|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        await ImportReplaceTrainerPathAsync(dialog.FileName, ActiveTrainer?.TrainerId, InheritManualHotkeysOnReplace).ConfigureAwait(true);
    }

    public async Task ImportLocalTrainerPathAsync(string localFilePath, string? selectedExecutableRelPath = null)
    {
        if (_currentGame is null || IsProtectedOnlineGameBlocked || IsBusy || string.IsNullOrWhiteSpace(localFilePath))
        {
            return;
        }

        if (!await EnsureSourceDisclosureAcknowledgedAsync().ConfigureAwait(true))
        {
            return;
        }

        IsBusy = true;
        BusyMessage = "正在检查并导入修改器…";
        RuntimeState = TrainerRuntimeState.Importing;
        ShowBrowserFallbackCard = false;
        ShowQuarantineCard = false;
        ShowMultiExecutablePicker = false;
        NotifyAllDerivedStates();

        try
        {
            TrainerImportResult result = string.IsNullOrWhiteSpace(selectedExecutableRelPath)
                ? await _catalogService.ImportLocalAsync(_currentGame.GameId, localFilePath).ConfigureAwait(true)
                : await _catalogService.ImportLocalWithExecutableSelectionAsync(_currentGame.GameId, localFilePath, selectedExecutableRelPath).ConfigureAwait(true);

            await HandleImportOutcomeAsync(result, pendingCandidate: null, pendingLocalPath: localFilePath, pendingReplaceTrainerId: null).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            RuntimeState = HasBoundTrainer ? TrainerRuntimeState.Ready : TrainerRuntimeState.Unbound;
            StatusFeedbackRequested?.Invoke($"本地导入失败：{ex.Message}", true);
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
            NotifyAllDerivedStates();
        }
    }

    public async Task ImportReplaceTrainerPathAsync(
        string localFilePath,
        string? replaceTrainerId = null,
        bool? inheritManualHotkeys = null,
        string? selectedExecutableRelPath = null)
    {
        if (_currentGame is null || IsProtectedOnlineGameBlocked || IsBusy || string.IsNullOrWhiteSpace(localFilePath))
        {
            return;
        }

        if (IsRunningForCurrentGame)
        {
            StatusFeedbackRequested?.Invoke("修改器正在运行中，请先停止后再覆盖当前修改器。", true);
            return;
        }

        if (!await EnsureSourceDisclosureAcknowledgedAsync().ConfigureAwait(true))
        {
            return;
        }

        string? targetReplaceId = string.IsNullOrWhiteSpace(replaceTrainerId)
            ? ActiveTrainer?.TrainerId
            : replaceTrainerId;
        bool shouldInheritManual = inheritManualHotkeys ?? InheritManualHotkeysOnReplace;

        IsBusy = true;
        BusyMessage = "正在检查新版本并替换旧版本…";
        RuntimeState = TrainerRuntimeState.Importing;
        ShowBrowserFallbackCard = false;
        ShowQuarantineCard = false;
        ShowMultiExecutablePicker = false;
        NotifyAllDerivedStates();

        try
        {
            TrainerImportResult result = await _catalogService
                .ImportLocalReplacingAsync(
                    _currentGame.GameId,
                    localFilePath,
                    targetReplaceId,
                    shouldInheritManual,
                    selectedExecutableRelPath)
                .ConfigureAwait(true);

            await HandleImportOutcomeAsync(result, pendingCandidate: null, pendingLocalPath: localFilePath, pendingReplaceTrainerId: targetReplaceId).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            RuntimeState = HasBoundTrainer ? TrainerRuntimeState.Ready : TrainerRuntimeState.Unbound;
            StatusFeedbackRequested?.Invoke($"覆盖导入修改器失败：{ex.Message}", true);
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
            NotifyAllDerivedStates();
        }
    }

    [RelayCommand]
    private async Task ConfirmExecutableChoiceAsync()
    {
        if (_currentGame is null || SelectedExecutableChoice is null || IsBusy)
        {
            return;
        }

        string chosenRelPath = SelectedExecutableChoice.RelativePath;
        TrainerCandidate? cand = _pendingMultiExeCandidate;
        string? localPath = _pendingMultiExeLocalPath;
        string? replaceTrainerId = _pendingMultiExeReplaceTrainerId;
        ShowMultiExecutablePicker = false;
        PendingExecutableChoices.Clear();
        _pendingMultiExeCandidate = null;
        _pendingMultiExeLocalPath = null;
        _pendingMultiExeReplaceTrainerId = null;

        if (cand is not null)
        {
            await DownloadCandidateCoreAsync(cand, chosenRelPath).ConfigureAwait(true);
        }
        else if (!string.IsNullOrWhiteSpace(localPath))
        {
            if (!string.IsNullOrWhiteSpace(replaceTrainerId))
            {
                await ImportReplaceTrainerPathAsync(localPath, replaceTrainerId, InheritManualHotkeysOnReplace, chosenRelPath).ConfigureAwait(true);
            }
            else
            {
                await ImportLocalTrainerPathAsync(localPath, chosenRelPath).ConfigureAwait(true);
            }
        }
    }

    [RelayCommand]
    private void CancelExecutableChoice()
    {
        ShowMultiExecutablePicker = false;
        PendingExecutableChoices.Clear();
        _pendingMultiExeCandidate = null;
        _pendingMultiExeLocalPath = null;
        _pendingMultiExeReplaceTrainerId = null;
        RuntimeState = HasBoundTrainer ? TrainerRuntimeState.Ready : TrainerRuntimeState.Unbound;
        NotifyAllDerivedStates();
    }

    [RelayCommand]
    public async Task LaunchTrainerAsync()
    {
        if (_currentGame is null || ActiveTrainer is null || IsBusy || IsProtectedOnlineGameBlocked)
        {
            return;
        }

        IsBusy = true;
        BusyMessage = IsActiveTrainerCheatEngineTable
            ? "正在检查安全、备份存档并通过 Cheat Engine 打开修改表…"
            : "正在检查安全、备份存档并启动修改器…";
        ShowQuarantineCard = false;
        ShowCheatEngineMissingCard = false;
        CheatEngineMissingMessage = string.Empty;
        ExternalGameLaunchNotice = string.Empty;
        NotifyAllDerivedStates();

        try
        {
            TrainerSettingsDto settings = await _db.GetTrainerSettingsAsync().ConfigureAwait(true);
            var options = new TrainerLaunchOptions
            {
                HotkeyHoldMs = settings.HotkeyHoldMs,
                HideOriginalWindow = settings.HideOriginalWindowOnLaunch,
                StopWithGameExit = settings.StopWithGameExit,
                CreatePreTrainerSnapshot = settings.CreatePreTrainerSnapshot,
                ScanCodeMode = settings.DefaultScanCodeMode,
                AudioPolicyOverride = settings.ToAudioPolicy(),
                StrictVanguardMode = settings.StrictVanguardMode,
            };

            TrainerLaunchOutcome outcome = await _runtimeService.LaunchAsync(ActiveTrainer.TrainerId, options).ConfigureAwait(true);

            if (outcome.AllowanceDecision is not null)
            {
                AllowanceDecision = outcome.AllowanceDecision;
            }

            if (outcome.PreSnapshot is not null)
            {
                string skipLabel = UiFormatters.FormatPreTrainerSnapshotSkipReason(outcome.PreSnapshot.SkipReason);
                LatestSnapshotNoticeText = outcome.PreSnapshot.Status switch
                {
                    PreTrainerSnapshotStatus.Completed => !string.IsNullOrWhiteSpace(outcome.PreSnapshot.Message)
                        ? outcome.PreSnapshot.Message!
                        : $"启动前已自动备份存档（{outcome.PreSnapshot.Snapshot?.FileCount ?? 0} 个文件）",
                    PreTrainerSnapshotStatus.Skipped => $"这次没有备份存档（修改器照常启动）：{outcome.PreSnapshot.Message ?? (string.IsNullOrWhiteSpace(skipLabel) ? "已跳过" : skipLabel)}",
                    _ => $"存档没备份成功（修改器照常启动）：{outcome.PreSnapshot.Message ?? "备份异常"}",
                };
                await RefreshSnapshotsOnlyAsync(_currentGame.GameId).ConfigureAwait(true);
            }

            if (outcome.IntegrityReport is { GameFilesChangedSinceBinding: true })
            {
                GameUpdateDriftNotice = outcome.IntegrityReport.GameUpdateNotice
                    ?? "游戏文件相对绑定修改器时已发生变化，如热键失效建议检查新版修改器。";
            }

            if (!outcome.Succeeded)
            {
                if (outcome.FailureKind is TrainerLaunchFailureKind.AntivirusQuarantined or TrainerLaunchFailureKind.SmartAppControlBlocked)
                {
                    RuntimeState = TrainerRuntimeState.Quarantined;
                    ShowQuarantineCard = true;
                    IsSmartAppControlBlocked = outcome.FailureKind == TrainerLaunchFailureKind.SmartAppControlBlocked;
                    QuarantineDiagnosticMessage = outcome.Message ?? "修改器文件已被杀软隔离或受 Smart App Control 策略拦截。";
                }
                else if (outcome.FailureKind is TrainerLaunchFailureKind.CheatEngineNotConfigured or TrainerLaunchFailureKind.CheatEngineExecutableInvalid)
                {
                    RuntimeState = TrainerRuntimeState.Ready;
                    ShowCheatEngineMissingCard = true;
                    CheatEngineMissingMessage = outcome.Message
                        ?? "未检测到本机安装的官方 Cheat Engine。请先到官网自行安装，再前往「设置 → 修改器」配置路径。";
                }
                else
                {
                    RuntimeState = TrainerRuntimeState.Ready;
                }

                await RefreshOtherRunningTrainerConflictTitleAsync().ConfigureAwait(true);
                StatusFeedbackRequested?.Invoke(outcome.Message ?? "启动修改器未成功", outcome.FailureKind != TrainerLaunchFailureKind.UacCancelledByUser);
                return;
            }

            IsOriginalWindowVisible = ActiveTrainer.IsCheatEngineArtifact || !options.HideOriginalWindow;
            ExternalGameLaunchNotice = outcome.ExternalLaunchNotice ?? string.Empty;
            OtherRunningTrainerGameTitle = string.Empty;
            RuntimeState = TrainerRuntimeState.Running;
            await NotifyTrainerCatalogChangedAsync(_currentGame.GameId).ConfigureAwait(true);
            string elevationText = UiFormatters.FormatTrainerElevationLevel(outcome.Session?.ElevationLevel);
            string externalSuffix = outcome.IsTargetGameLaunchedExternally ? " · 检测到游戏非 SPAWN 启动，退出游戏后请手动停止" : string.Empty;
            StatusFeedbackRequested?.Invoke(
                $"修改器已启动（{elevationText}{externalSuffix}）",
                false);
        }
        catch (Exception ex)
        {
            RuntimeState = TrainerRuntimeState.Ready;
            StatusFeedbackRequested?.Invoke($"启动修改器失败：{ex.Message}", true);
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
            NotifyAllDerivedStates();
        }
    }

    [RelayCommand]
    public async Task StopOtherAndLaunchCurrentTrainerAsync()
    {
        if (_currentGame is null || ActiveTrainer is null || IsBusy || IsProtectedOnlineGameBlocked)
        {
            return;
        }

        if (_runtimeService.ActiveSession is { } otherSession
            && !string.Equals(otherSession.GameId, _currentGame.GameId, StringComparison.OrdinalIgnoreCase))
        {
            IsBusy = true;
            BusyMessage = "正在停止另一个游戏的修改器…";
            NotifyAllDerivedStates();
            try
            {
                await _runtimeService.StopAsync(otherSession.SessionId).ConfigureAwait(true);
                OtherRunningTrainerGameTitle = string.Empty;
                await NotifyTrainerCatalogChangedAsync(otherSession.GameId).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                StatusFeedbackRequested?.Invoke($"停止其他修改器失败：{ex.Message}", true);
                return;
            }
            finally
            {
                IsBusy = false;
                BusyMessage = string.Empty;
                NotifyAllDerivedStates();
            }
        }

        await LaunchTrainerAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task StopTrainerAsync()
    {
        if (_runtimeService.ActiveSession is not { } session)
        {
            ResetInMemoryHotkeyProxyStates();
            ExternalGameLaunchNotice = string.Empty;
            RuntimeState = HasBoundTrainer ? TrainerRuntimeState.Ready : TrainerRuntimeState.Unbound;
            NotifyAllDerivedStates();
            return;
        }

        IsBusy = true;
        BusyMessage = "正在优雅关闭修改器并清场隔离作业对象…";
        NotifyAllDerivedStates();

        try
        {
            await _runtimeService.StopAsync(session.SessionId).ConfigureAwait(true);
            ResetInMemoryHotkeyProxyStates();
            ExternalGameLaunchNotice = string.Empty;
            OtherRunningTrainerGameTitle = string.Empty;
            RuntimeState = HasBoundTrainer ? TrainerRuntimeState.Ready : TrainerRuntimeState.Unbound;
            await NotifyTrainerCatalogChangedAsync(session.GameId).ConfigureAwait(true);
            StatusFeedbackRequested?.Invoke("修改器已停止", false);
        }
        catch (Exception ex)
        {
            StatusFeedbackRequested?.Invoke($"停止修改器时出现异常：{ex.Message}", true);
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
            NotifyAllDerivedStates();
        }
    }

    [RelayCommand]
    public async Task ToggleOriginalWindowVisibilityAsync()
    {
        if (_runtimeService.ActiveSession is not { } session)
        {
            return;
        }

        bool nextVisible = !IsOriginalWindowVisible;
        try
        {
            TrainerSetWindowVisibilityResponse reply = await _runtimeService
                .SetOriginalWindowVisibleWithResultAsync(session.SessionId, nextVisible)
                .ConfigureAwait(true);

            if (!reply.Succeeded || reply.AffectedWindowCount <= 0)
            {
                StatusFeedbackRequested?.Invoke(
                    reply.ErrorMessage ?? "未检测到可切换显隐的修改器顶层窗口（可能尚在初始化或无可见窗口），窗口状态未变更。",
                    true);
                return;
            }

            IsOriginalWindowVisible = nextVisible;
            OnPropertyChanged(nameof(OriginalWindowToggleButtonText));
            StatusFeedbackRequested?.Invoke(
                nextVisible
                    ? $"已显示修改器原窗口（{reply.AffectedWindowCount} 个窗口）"
                    : $"已隐藏修改器原窗口（{reply.AffectedWindowCount} 个窗口）",
                false);
        }
        catch (Exception ex)
        {
            StatusFeedbackRequested?.Invoke($"切换修改器窗口显隐失败：{ex.Message}", true);
        }
    }

    [RelayCommand]
    private async Task OpenTrainerSandboxFolderAsync()
    {
        try
        {
            string targetDir = await ResolveActiveTrainerDirectoryAsync().ConfigureAwait(true);
            Directory.CreateDirectory(targetDir);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{targetDir}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusFeedbackRequested?.Invoke($"打开修改器文件夹失败：{ex.Message}", true);
        }
    }

    [RelayCommand]
    public async Task VerifyTrainerIntegrityAsync()
    {
        if (ActiveTrainer is null)
        {
            return;
        }

        TrainerIntegrityReport report = await _catalogService.VerifyAsync(ActiveTrainer.TrainerId).ConfigureAwait(true);
        if (report.GameFilesChangedSinceBinding && !string.IsNullOrWhiteSpace(report.GameUpdateNotice))
        {
            GameUpdateDriftNotice = report.GameUpdateNotice!;
            OnPropertyChanged(nameof(HasGameUpdateDriftNotice));
        }

        if (report.IsValid)
        {
            StatusFeedbackRequested?.Invoke("文件检查通过，和导入时一样", false);
        }
        else
        {
            if (report.Win32ErrorCode is 225 or 226 || !report.FileExists)
            {
                ShowQuarantineCard = true;
                QuarantineDiagnosticMessage = report.FailureMessage ?? "修改器文件不见了，可能被杀毒软件隔离。";
            }

            StatusFeedbackRequested?.Invoke(report.FailureMessage ?? "文件和导入时不一样，已阻止启动", true);
        }

        NotifyAllDerivedStates();
    }

    [RelayCommand]
    public async Task ResetHotkeyProxyStatesAsync()
    {
        if (ActiveTrainer is null)
        {
            return;
        }

        await _db.ResetTrainerHotkeyProxyStatesAsync(ActiveTrainer.TrainerId).ConfigureAwait(true);
        foreach (var row in Hotkeys)
        {
            row.ProxyState = false;
        }

        StatusFeedbackRequested?.Invoke("已重置所有开关状态", false);
    }

    [RelayCommand]
    public void OpenVirusTotalHash()
    {
        if (ActiveTrainer is null || string.IsNullOrWhiteSpace(ActiveTrainer.FileSha256))
        {
            return;
        }

        // Strict privacy rule: ONLY open the SHA-256 lookup URL on explicit user click; NEVER upload any file.
        string url = UiFormatters.BuildVirusTotalFileUrl(ActiveTrainer.FileSha256);
        OpenExternalUrlSafe(url);
        StatusFeedbackRequested?.Invoke("已在浏览器打开 VirusTotal（没有上传任何文件）", false);
    }

    [RelayCommand]
    public void OpenActiveTrainerSourcePage()
    {
        if (ActiveTrainer is null
            || !TrainerSourceProvenance.TryNormalizeHttpsSourceUrl(ActiveTrainer.SourcePageUrl, out string safeHttpsUrl, out string host))
        {
            return;
        }

        OpenExternalUrlSafe(safeHttpsUrl);
        StatusFeedbackRequested?.Invoke($"已在默认浏览器打开修改器外部来源网页（{host}）", false);
    }

    [RelayCommand]
    public void CopyActiveTrainerSourceUrl()
    {
        if (ActiveTrainer is null
            || !TrainerSourceProvenance.TryNormalizeHttpsSourceUrl(ActiveTrainer.SourcePageUrl, out string safeHttpsUrl, out string host))
        {
            return;
        }

        CopyTextSafe(safeHttpsUrl, $"已复制修改器外部来源网页链接（{host}）");
    }

    [RelayCommand]
    public void OpenFallbackBrowser()
    {
        if (TrainerSourceProvenance.TryNormalizeHttpsSourceUrl(FallbackBrowserUrl, out string safeHttpsUrl, out _))
        {
            OpenExternalUrlSafe(safeHttpsUrl);
        }
    }

    [RelayCommand]
    public void OpenSmartAppControlDocs() =>
        OpenExternalUrlSafe(DefenderExclusionAssistant.SmartAppControlLearnMoreUrl);

    [RelayCommand]
    public async Task RedownloadQuarantinedTrainerAsync()
    {
        if (_currentGame is null || IsProtectedOnlineGameBlocked || IsBusy)
        {
            return;
        }

        if (ActiveTrainer is not null
            && TrainerSourceProvenance.TryNormalizeHttpsSourceUrl(ActiveTrainer.SourcePageUrl, out string safeHttpsUrl, out _))
        {
            var candidate = new TrainerCandidate
            {
                CandidateId = ActiveTrainer.TrainerId,
                Provider = ActiveTrainer.Provider == TrainerProviderKind.FlingArchive
                    ? TrainerProviderKind.FlingArchive
                    : TrainerProviderKind.FlingMain,
                Title = ActiveTrainer.DisplayName ?? _currentGame.Title,
                PageUrl = safeHttpsUrl,
                VersionLabel = ActiveTrainer.VersionLabel,
                UpdatedDateText = ActiveTrainer.SourceUpdatedAt,
            };

            TrainerCandidateDetailsResult details = await _catalogService
                .LoadCandidateDetailsWithDiagnosticsAsync(_currentGame.GameId, candidate)
                .ConfigureAwait(true);
            if (details.ChallengeDetected)
            {
                RuntimeState = TrainerRuntimeState.FallbackBrowser;
                ShowBrowserFallbackCard = true;
                FallbackBrowserUrl = details.FallbackBrowserUrl ?? safeHttpsUrl;
                // Player wording; the site's own reason (HTTP status, Cloudflare) is not actionable for players.
                BrowserFallbackMessage = "网站要求人工验证，请在浏览器里下载后，把文件拖进窗口导入。";
                StatusFeedbackRequested?.Invoke(BrowserFallbackMessage, true);
                NotifyAllDerivedStates();
                return;
            }

            if (details.Candidate.Attachments.Count > 0)
            {
                await DownloadCandidateCoreAsync(details.Candidate, selectedExecutableRelPath: null).ConfigureAwait(true);
                return;
            }
        }

        await MatchTrainersAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    public Task ReimportQuarantinedTrainerAsync() =>
        HasBoundTrainer ? ImportReplaceTrainerAsync() : ImportLocalTrainerAsync();

    [RelayCommand]
    public void RequestRemoveTrainer()
    {
        if (ActiveTrainer is null || _currentGame is null)
        {
            return;
        }

        IsRemoveConfirmOpen = true;
        OnPropertyChanged(nameof(RemoveConfirmPromptText));
        StatusFeedbackRequested?.Invoke($"{RemoveConfirmPromptText} 请点击确认或再次点击「移除」执行。", false);
    }

    [RelayCommand]
    public void CancelRemoveTrainer()
    {
        IsRemoveConfirmOpen = false;
    }

    [RelayCommand]
    public async Task ConfirmRemoveTrainerAsync()
    {
        if (ActiveTrainer is null || _currentGame is null)
        {
            IsRemoveConfirmOpen = false;
            return;
        }

        IsRemoveConfirmOpen = false;
        if (IsRunningForCurrentGame)
        {
            await StopTrainerAsync().ConfigureAwait(true);
        }

        string trainerId = ActiveTrainer.TrainerId;
        string gameId = _currentGame.GameId;
        await _catalogService.RemoveAsync(trainerId).ConfigureAwait(true);
        GameUpdateDriftNotice = string.Empty;
        ShowQuarantineCard = false;
        await RefreshBoundTrainerAndSnapshotsAsync(gameId, preferredTrainerId: null, CancellationToken.None).ConfigureAwait(true);
        NotifyAllDerivedStates();
        await NotifyTrainerCatalogChangedAsync(gameId).ConfigureAwait(true);
        StatusFeedbackRequested?.Invoke("已移除修改器", false);
    }

    [RelayCommand]
    public Task RemoveTrainerAsync()
    {
        if (ActiveTrainer is null || _currentGame is null)
        {
            return Task.CompletedTask;
        }

        if (!IsRemoveConfirmOpen)
        {
            RequestRemoveTrainer();
            return Task.CompletedTask;
        }

        return ConfirmRemoveTrainerAsync();
    }

    [RelayCommand]
    public async Task AddManualHotkeyAsync()
    {
        if (ActiveTrainer is null)
        {
            return;
        }

        string label = NewManualHotkeyLabel.Trim();
        string chord = NewManualHotkeyChord.Trim();
        if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(chord))
        {
            StatusFeedbackRequested?.Invoke("请输入功能名称与目标热键（例如 Num 1、F1 或 Ctrl+F2）", true);
            return;
        }

        if (!HotkeyChordParser.TryParse(chord, out _))
        {
            StatusFeedbackRequested?.Invoke(
                $"无法识别热键「{chord}」，未保存。请使用规范格式，例如：Num 1、F1、Ctrl+F2、Alt+Num +、Shift+Home。",
                true);
            return;
        }

        string entryId = $"manual-{SpawnId.NewUlid()}";
        var record = new TrainerHotkeyBindingRecord
        {
            TrainerId = ActiveTrainer.TrainerId,
            EntryId = entryId,
            Label = label,
            OriginalChord = chord,
            EntryKind = NewManualHotkeyEntryKind,
            ProxyState = false,
            SortOrder = Hotkeys.Count,
        };

        Hotkeys.Add(CreateHotkeyRow(record, isManualEntry: true));
        await _catalogService.SaveHotkeyBindingsAsync(ActiveTrainer.TrainerId, Hotkeys.Select(h => h.ToRecord()).ToList()).ConfigureAwait(true);

        NewManualHotkeyLabel = string.Empty;
        OnPropertyChanged(nameof(HasHotkeys));
        string kindText = record.EntryKind == TrainerHotkeyEntryKind.Trigger ? "单次触发" : "开关";
        StatusFeedbackRequested?.Invoke($"已添加热键（{kindText}）：{label} ({chord})", false);
    }

    public async Task SaveHotkeyMappedChordAsync(TrainerHotkeyRowViewModel row, string? rawMappedChord)
    {
        if (ActiveTrainer is null)
        {
            return;
        }

        string? normalized = string.IsNullOrWhiteSpace(rawMappedChord) ? null : rawMappedChord.Trim();
        if (normalized is not null && !HotkeyChordParser.TryParse(normalized, out _))
        {
            StatusFeedbackRequested?.Invoke(
                $"映射热键「{normalized}」格式无效，未保存。请使用规范格式，例如：Num 1、F2、Ctrl+F2、Alt+Num +。",
                true);
            return;
        }

        if (normalized is not null && string.Equals(normalized, row.OriginalChord, StringComparison.OrdinalIgnoreCase))
        {
            normalized = null;
        }

        row.MappedChord = normalized;
        row.IsEditingMappedChord = false;
        row.EditingMappedChordText = string.Empty;

        await _catalogService.SaveHotkeyBindingsAsync(ActiveTrainer.TrainerId, Hotkeys.Select(h => h.ToRecord()).ToList()).ConfigureAwait(true);

        StatusFeedbackRequested?.Invoke(
            normalized is null
                ? $"已恢复「{row.Label}」默认热键（{row.OriginalChord}）"
                : $"已把「{row.Label}」的热键改为 {normalized}",
            false);
    }

    [RelayCommand]
    public async Task CreateManualSnapshotAsync()
    {
        if (_currentGame is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (_saveTimeMachineService is not null)
            {
                try
                {
                    CreateSaveSnapshotResult tmRes = await _saveTimeMachineService
                        .CreateSnapshotAsync(new CreateSaveSnapshotRequest
                        {
                            GameId = _currentGame.GameId,
                            TriggerKind = SaveSnapshotTriggerKind.PreTrainerImport,
                            Note = $"修改器工作台手动备份（{ActiveTrainer?.DisplayName ?? _currentGame.Title}）",
                            IncludeConfigFiles = false,
                            SkipIfUnchangedFromHead = false,
                        })
                        .ConfigureAwait(true);

                    if (tmRes.Succeeded)
                    {
                        LatestSnapshotNoticeText = string.IsNullOrWhiteSpace(tmRes.Message)
                            ? $"已备份存档（{tmRes.Snapshot?.FileCount ?? 0} 个文件）"
                            : (tmRes.Message.Contains("时光机", StringComparison.Ordinal)
                                ? tmRes.Message
                                : $"已备份存档：{tmRes.Message}");
                        await RefreshSnapshotsOnlyAsync(_currentGame.GameId).ConfigureAwait(true);
                        StatusFeedbackRequested?.Invoke(LatestSnapshotNoticeText, false);
                        return;
                    }

                    if (tmRes.Skipped && tmRes.SkipReason != SaveSnapshotSkipReason.DisabledBySettings)
                    {
                        string reasonText = UiFormatters.FormatPreTrainerSnapshotSkipReason(tmRes.SkipReason.ToString());
                        LatestSnapshotNoticeText = string.IsNullOrWhiteSpace(tmRes.Message)
                            ? $"这次没有备份（{reasonText}）"
                            : tmRes.Message;
                        await RefreshSnapshotsOnlyAsync(_currentGame.GameId).ConfigureAwait(true);
                        StatusFeedbackRequested?.Invoke(LatestSnapshotNoticeText, false);
                        return;
                    }
                }
                catch
                {
                    // Fall back smoothly to legacy pre-trainer snapshot service when Time Machine is unavailable.
                }
            }

            PreTrainerSnapshotResult res = await _snapshotService
                .CreateAsync(_currentGame.GameId, ActiveTrainer?.TrainerId, isManual: true)
                .ConfigureAwait(true);
            LatestSnapshotNoticeText = res.Message ?? UiFormatters.FormatPreTrainerSnapshotStatus(res.Status, res.SkipReason);
            await RefreshSnapshotsOnlyAsync(_currentGame.GameId).ConfigureAwait(true);
            StatusFeedbackRequested?.Invoke(LatestSnapshotNoticeText, res.Status == PreTrainerSnapshotStatus.Failed);
        }
        finally
        {
            IsBusy = false;
            NotifyAllDerivedStates();
        }
    }

    public async Task TriggerHotkeyRowAsync(TrainerHotkeyRowViewModel row)
    {
        if (_runtimeService.ActiveSession is not { } session || !IsRunningForCurrentGame || IsGuardLocked)
        {
            StatusFeedbackRequested?.Invoke("请先启动修改器（并确认没有网游在运行）再使用热键", true);
            return;
        }

        try
        {
            await _runtimeService.TriggerHotkeyAsync(session.SessionId, row.EntryId).ConfigureAwait(true);
            if (row.IsToggle)
            {
                // Persistence is owned exclusively by TrainerRuntimeService.TriggerHotkeyAsync; avoid duplicate DB write.
                row.ProxyState = !row.ProxyState;
            }

            StatusFeedbackRequested?.Invoke($"已向前台发送热键 {row.EffectiveChord}（{row.Label}）", false);
        }
        catch (Exception ex)
        {
            StatusFeedbackRequested?.Invoke($"发送热键失败：{ex.Message}", true);
        }
    }

    private async Task RemoveManualHotkeyRowAsync(TrainerHotkeyRowViewModel row)
    {
        if (ActiveTrainer is null)
        {
            return;
        }

        Hotkeys.Remove(row);
        await _catalogService.SaveHotkeyBindingsAsync(ActiveTrainer.TrainerId, Hotkeys.Select(h => h.ToRecord()).ToList()).ConfigureAwait(true);
        OnPropertyChanged(nameof(HasHotkeys));
    }

    private async Task LoadCandidateDetailsAsync(TrainerCandidateItemViewModel item)
    {
        if (_currentGame is null || item.IsLoadingDetails)
        {
            return;
        }

        item.IsLoadingDetails = true;
        try
        {
            TrainerCandidateDetailsResult details = await _catalogService
                .LoadCandidateDetailsWithDiagnosticsAsync(_currentGame.GameId, item.Candidate)
                .ConfigureAwait(true);
            item.UpdateCandidate(details.Candidate);

            if (details.ChallengeDetected)
            {
                RuntimeState = TrainerRuntimeState.FallbackBrowser;
                ShowBrowserFallbackCard = true;
                FallbackBrowserUrl = details.FallbackBrowserUrl ?? item.PageUrl;
                BrowserFallbackMessage = "网站要求人工验证，已停止自动搜索。请在浏览器里打开网页下载，再把文件拖进窗口导入。";
                StatusFeedbackRequested?.Invoke(BrowserFallbackMessage, true);
                NotifyAllDerivedStates();
                return;
            }

            if (details.Candidate.Attachments.Count == 0)
            {
                StatusFeedbackRequested?.Invoke(
                    details.ErrorMessage ?? "未能从详情页提取可下载附件，可点击「在浏览器打开」后手动拖放导入",
                    true);
            }
            else
            {
                StatusFeedbackRequested?.Invoke(
                    $"已加载 {details.Candidate.Attachments.Count} 个可选版本与 {details.Candidate.PreviewHotkeys.Count} 条预览热键，确认版本后点击「下载所选版本」。",
                    false);
            }
        }
        catch (Exception ex)
        {
            StatusFeedbackRequested?.Invoke($"加载候选详情失败：{ex.Message}", true);
        }
        finally
        {
            item.IsLoadingDetails = false;
        }
    }

    private Task DownloadCandidateAsync(TrainerCandidateItemViewModel item) =>
        DownloadCandidateCoreAsync(item.BuildSelectionCandidate(), selectedExecutableRelPath: null);

    private async Task DownloadCandidateCoreAsync(TrainerCandidate candidate, string? selectedExecutableRelPath)
    {
        if (_currentGame is null || IsProtectedOnlineGameBlocked || IsBusy)
        {
            return;
        }

        if (!await EnsureSourceDisclosureAcknowledgedAsync().ConfigureAwait(true))
        {
            return;
        }

        IsBusy = true;
        RuntimeState = TrainerRuntimeState.Downloading;
        DownloadProgressPercent = 0;
        string downloadHost = TrainerSourceProvenance.ResolveSourceHost(candidate.Provider, candidate.PageUrl);
        DownloadStageText = $"正在从第三方外部网站 ({downloadHost}) 下载所选修改器…";
        ShowBrowserFallbackCard = false;
        ShowQuarantineCard = false;
        NotifyAllDerivedStates();

        var progress = new Progress<TrainerDownloadProgress>(p =>
        {
            DownloadStageText = string.IsNullOrWhiteSpace(p.StageLabel)
                ? $"已下载 {UiFormatters.FormatByteSize(p.BytesReceived)}"
                : p.StageLabel;
            if (p.TotalBytes is > 0)
            {
                DownloadProgressPercent = Math.Clamp(p.BytesReceived * 100.0 / p.TotalBytes.Value, 0.0, 100.0);
            }
        });

        try
        {
            TrainerImportResult result = string.IsNullOrWhiteSpace(selectedExecutableRelPath)
                ? await _catalogService.DownloadAsync(_currentGame.GameId, candidate, progress).ConfigureAwait(true)
                : await _catalogService.DownloadWithExecutableSelectionAsync(_currentGame.GameId, candidate, selectedExecutableRelPath, progress).ConfigureAwait(true);

            await HandleImportOutcomeAsync(result, pendingCandidate: candidate, pendingLocalPath: null, pendingReplaceTrainerId: null).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            RuntimeState = HasBoundTrainer ? TrainerRuntimeState.Ready : TrainerRuntimeState.Unbound;
            StatusFeedbackRequested?.Invoke($"下载修改器失败：{ex.Message}", true);
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
            DownloadStageText = string.Empty;
            NotifyAllDerivedStates();
        }
    }

    private async Task HandleImportOutcomeAsync(
        TrainerImportResult result,
        TrainerCandidate? pendingCandidate,
        string? pendingLocalPath,
        string? pendingReplaceTrainerId)
    {
        if (result.Succeeded && result.Trainer is not null)
        {
            ActiveTrainer = result.Trainer;
            MatchCandidates.Clear();
            ShowMultiExecutablePicker = false;
            ShowBrowserFallbackCard = false;
            ShowQuarantineCard = false;
            ShowCheatEngineMissingCard = false;
            CheatEngineMissingMessage = string.Empty;
            IsRemoveConfirmOpen = false;
            RuntimeState = TrainerRuntimeState.Ready;

            IReadOnlyList<TrainerCatalogRecord> allTrainers = await _catalogService.ListForGameAsync(result.Trainer.GameId).ConfigureAwait(true);
            ReplaceCollection(
                BoundTrainers,
                allTrainers.Count > 0 ? allTrainers : [result.Trainer]);
            ReplaceCollection(
                Hotkeys,
                result.Hotkeys.OrderBy(h => h.SortOrder).Select(h => CreateHotkeyRow(h)));
            IReadOnlyList<TrainerCompanionReadmeDto> importedReadmes = result.CompanionReadmes.Count > 0
                ? result.CompanionReadmes
                : await _catalogService.GetCompanionReadmesAsync(result.Trainer.TrainerId).ConfigureAwait(true);
            ApplyCompanionReadmes(importedReadmes);

            await NotifyTrainerCatalogChangedAsync(ActiveTrainer.GameId).ConfigureAwait(true);
            StatusFeedbackRequested?.Invoke(
                ActiveTrainer.IsCheatEngineArtifact
                    ? $"已导入修改表「{ActiveTrainer.DisplayName}」（{TrainerSourceDomainText}）"
                    : $"已导入修改器「{ActiveTrainer.DisplayName}」（{TrainerSourceDomainText} · {Hotkeys.Count} 个热键）",
                false);
            return;
        }

        switch (result.FailureKind)
        {
            case TrainerImportFailureKind.MultipleExecutablesSelectionRequired:
                _pendingMultiExeCandidate = pendingCandidate;
                _pendingMultiExeLocalPath = pendingLocalPath;
                _pendingMultiExeReplaceTrainerId = pendingReplaceTrainerId;
                ReplaceCollection(PendingExecutableChoices, result.CandidateExecutables);
                SelectedExecutableChoice = PendingExecutableChoices.FirstOrDefault();
                ShowMultiExecutablePicker = true;
                RuntimeState = TrainerRuntimeState.Verifying;
                StatusFeedbackRequested?.Invoke("压缩包里有多个程序，请选择修改器主程序（其他程序不会运行）", false);
                break;

            case TrainerImportFailureKind.ChallengeOrHtmlFallback:
                RuntimeState = TrainerRuntimeState.FallbackBrowser;
                ShowBrowserFallbackCard = true;
                FallbackBrowserUrl = result.FallbackBrowserUrl ?? pendingCandidate?.PageUrl ?? "https://flingtrainer.com/";
                BrowserFallbackMessage = "网站要求人工验证，已停止自动下载。请在浏览器里打开网页下载，再把文件拖进窗口导入。";
                StatusFeedbackRequested?.Invoke(BrowserFallbackMessage, true);
                break;

            case TrainerImportFailureKind.AntivirusQuarantined:
            case TrainerImportFailureKind.SmartAppControlBlocked:
                RuntimeState = TrainerRuntimeState.Quarantined;
                ShowQuarantineCard = true;
                IsSmartAppControlBlocked = result.FailureKind == TrainerImportFailureKind.SmartAppControlBlocked;
                QuarantineDiagnosticMessage = result.Message
                    ?? (IsSmartAppControlBlocked
                        ? "文件被 Windows 智能应用控制拦截了。"
                        : "修改器文件被杀毒软件隔离或删除了。可以到「设置 → 修改器」把修改器文件夹加入白名单。");
                StatusFeedbackRequested?.Invoke(QuarantineDiagnosticMessage, true);
                break;

            default:
                RuntimeState = HasBoundTrainer ? TrainerRuntimeState.Ready : TrainerRuntimeState.Unbound;
                StatusFeedbackRequested?.Invoke(
                    result.Message ?? $"导入未完成：{UiFormatters.FormatTrainerImportFailureKind(result.FailureKind)}",
                    true);
                break;
        }
    }

    private async Task RefreshBoundTrainerAndSnapshotsAsync(string gameId, string? preferredTrainerId, CancellationToken ct)
    {
        IReadOnlyList<TrainerCatalogRecord> trainers = await _catalogService.ListForGameAsync(gameId, ct).ConfigureAwait(true);
        TrainerCatalogRecord? selected = ResolvePreferredTrainer(trainers, preferredTrainerId);

        IReadOnlyList<TrainerHotkeyBindingRecord> bindings = selected is not null
            ? await _catalogService.GetHotkeysAsync(selected.TrainerId, ct).ConfigureAwait(true)
            : [];
        IReadOnlyList<TrainerCompanionReadmeDto> readmes = selected is not null
            ? await _catalogService.GetCompanionReadmesAsync(selected.TrainerId, ct).ConfigureAwait(true)
            : [];

        ActiveTrainer = selected;
        ReplaceCollection(BoundTrainers, trainers);
        ReplaceCollection(Hotkeys, bindings.OrderBy(h => h.SortOrder).Select(h => CreateHotkeyRow(h)));
        ApplyCompanionReadmes(readmes);
        GameUpdateDriftNotice = _currentGame is not null
            ? ComputeGameUpdateDriftNotice(selected, _currentGame)
            : string.Empty;

        await RefreshSnapshotsOnlyAsync(gameId, ct).ConfigureAwait(true);
        RuntimeState = ResolveRuntimeState(selected);
    }

    private async Task RefreshSnapshotsOnlyAsync(string gameId, CancellationToken ct = default)
    {
        IReadOnlyList<MergedSnapshotEntry> snapshots = await LoadMergedSnapshotsAsync(gameId, ct).ConfigureAwait(true);
        bool running = _currentGame is not null && string.Equals(_currentGame.GameId, gameId, StringComparison.OrdinalIgnoreCase)
            ? IsGameRunningIncludingExternal(_currentGame)
            : _launchService.GetActiveSession(gameId) is not null;
        IsSelectedGameRunning = running;

        ReplaceCollection(
            PreTrainerSnapshots,
            snapshots.Select(s => new PreTrainerSnapshotItemViewModel(
                s.Record,
                running,
                RequestRollbackSnapshotAsync,
                isTimeMachineSnapshot: s.IsTimeMachine)));

        OnPropertyChanged(nameof(HasPreTrainerSnapshots));
    }

    private async Task<IReadOnlyList<MergedSnapshotEntry>> LoadMergedSnapshotsAsync(string gameId, CancellationToken ct)
    {
        IReadOnlyList<PreTrainerSnapshotRecord> legacySnapshots = await _snapshotService.ListAsync(gameId, ct).ConfigureAwait(true);
        var merged = new List<MergedSnapshotEntry>(legacySnapshots.Count);
        var seenSnapshotIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_saveTimeMachineService is not null)
        {
            try
            {
                SaveTreeGraphDto graph = await _saveTimeMachineService.GetSaveTreeGraphAsync(gameId, ct).ConfigureAwait(true);
                foreach (SaveTreeNodeDto node in graph.Nodes)
                {
                    if (node.Snapshot.TriggerKind != SaveSnapshotTriggerKind.PreTrainerImport)
                    {
                        continue;
                    }

                    SaveSnapshotRecord tmSnap = node.Snapshot;
                    if (!seenSnapshotIds.Add(tmSnap.SnapshotId))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(tmSnap.LegacyPreTrainerSnapshotId))
                    {
                        seenSnapshotIds.Add(tmSnap.LegacyPreTrainerSnapshotId!);
                    }

                    merged.Add(new MergedSnapshotEntry(
                        new PreTrainerSnapshotRecord
                        {
                            SnapshotId = tmSnap.SnapshotId,
                            GameId = tmSnap.GameId,
                            TriggerKind = PreTrainerSnapshotTriggerKind.PreTrainer,
                            Status = PreTrainerSnapshotStatus.Completed,
                            FileCount = tmSnap.FileCount,
                            TotalBytes = tmSnap.TotalRawBytes,
                            CreatedAtUtc = tmSnap.CreatedAtUtc,
                        },
                        IsTimeMachine: true));
                }
            }
            catch
            {
                // Ignore transient Time Machine graph errors so legacy pre-trainer snapshots remain accessible.
            }
        }

        foreach (PreTrainerSnapshotRecord legacy in legacySnapshots)
        {
            if (seenSnapshotIds.Add(legacy.SnapshotId))
            {
                merged.Add(new MergedSnapshotEntry(legacy, IsTimeMachine: false));
            }
        }

        merged.Sort(static (a, b) => b.Record.CreatedAtUtc.CompareTo(a.Record.CreatedAtUtc));
        return merged;
    }

    private sealed record MergedSnapshotEntry(PreTrainerSnapshotRecord Record, bool IsTimeMachine);

    private Task RequestRollbackSnapshotAsync(PreTrainerSnapshotItemViewModel item)
    {
        if (ReferenceEquals(PendingRollbackSnapshot, item))
        {
            return ConfirmRollbackAsync();
        }

        RequestRollbackSnapshot(item);
        return Task.CompletedTask;
    }

    [RelayCommand]
    public void RequestRollbackSnapshot(PreTrainerSnapshotItemViewModel? item)
    {
        if (item is null || _currentGame is null || IsBusy)
        {
            return;
        }

        if (IsGameRunningIncludingExternal(_currentGame))
        {
            UpdateSelectedGameRunningState(true);
            StatusFeedbackRequested?.Invoke("游戏正在运行，恢复存档可能损坏进度。请先退出游戏再恢复", true);
            return;
        }

        PendingRollbackSnapshot = item;
        StatusFeedbackRequested?.Invoke($"{RollbackConfirmPromptText} 点确认，或再点一次这个备份的「恢复」。", false);
    }

    [RelayCommand]
    public void CancelRollback()
    {
        PendingRollbackSnapshot = null;
    }

    [RelayCommand]
    public async Task ConfirmRollbackAsync()
    {
        PreTrainerSnapshotItemViewModel? target = PendingRollbackSnapshot;
        PendingRollbackSnapshot = null;
        if (target is null)
        {
            return;
        }

        await RestoreSnapshotAsync(target).ConfigureAwait(true);
    }

    public async Task RestoreSnapshotAsync(PreTrainerSnapshotItemViewModel item)
    {
        if (_currentGame is null || IsBusy)
        {
            return;
        }

        if (ReferenceEquals(PendingRollbackSnapshot, item))
        {
            PendingRollbackSnapshot = null;
        }

        if (IsGameRunningIncludingExternal(_currentGame))
        {
            UpdateSelectedGameRunningState(true);
            StatusFeedbackRequested?.Invoke("游戏正在运行，恢复存档可能损坏进度。请先退出游戏再恢复", true);
            return;
        }

        IsBusy = true;
        BusyMessage = "正在备份当前存档并恢复…";
        NotifyAllDerivedStates();

        try
        {
            if (item.IsTimeMachineSnapshot && _saveTimeMachineService is not null)
            {
                SaveRestoreOutcome tmRestore = await _saveTimeMachineService
                    .RollbackToSnapshotAsync(new RollbackSaveRequest
                    {
                        SnapshotId = item.SnapshotId,
                        IncludeConfigFiles = false,
                        CreateSafetySnapshot = true,
                        ModMismatchPolicy = SaveModMismatchPolicy.AbortAndPrompt,
                    })
                    .ConfigureAwait(true);

                await RefreshSnapshotsOnlyAsync(_currentGame.GameId).ConfigureAwait(true);
                StatusFeedbackRequested?.Invoke(
                    !string.IsNullOrWhiteSpace(tmRestore.Message)
                        ? tmRestore.Message
                        : (tmRestore.Succeeded ? $"已恢复存档（{tmRestore.RestoredFileCount} 个文件）" : "恢复存档失败"),
                    !tmRestore.Succeeded);
                return;
            }

            PreTrainerRestoreResult result = await _snapshotService.RestoreAsync(item.SnapshotId).ConfigureAwait(true);
            await RefreshSnapshotsOnlyAsync(_currentGame.GameId).ConfigureAwait(true);
            StatusFeedbackRequested?.Invoke(
                result.Message ?? (result.Succeeded ? $"已恢复存档（{result.RestoredFileCount} 个文件）" : "恢复存档失败"),
                !result.Succeeded);
        }
        catch (Exception ex)
        {
            StatusFeedbackRequested?.Invoke($"恢复存档出错：{ex.Message}", true);
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
            NotifyAllDerivedStates();
        }
    }

    public async Task<string> ResolveActiveTrainerDirectoryAsync(CancellationToken cancellationToken = default)
    {
        TrainerSettingsDto settings = await _db.GetTrainerSettingsAsync(cancellationToken).ConfigureAwait(true);
        string sandboxRoot = _paths.ResolveTrainerSandboxDirectory(settings.CustomSandboxRoot, requirePureAscii: false);
        if (ActiveTrainer is null)
        {
            return sandboxRoot;
        }

        string? relDir = Path.GetDirectoryName(ActiveTrainer.SandboxRelativePath);
        if (!string.IsNullOrWhiteSpace(relDir))
        {
            string combined = Path.GetFullPath(Path.Combine(sandboxRoot, relDir));
            if (Directory.Exists(combined))
            {
                return combined;
            }
        }

        return sandboxRoot;
    }

    private void OnRuntimeStateChanged(object? sender, TrainerRuntimeStateChanged ev)
    {
        void Apply()
        {
            if (_currentGame is null || !string.Equals(ev.GameId, _currentGame.GameId, StringComparison.OrdinalIgnoreCase))
            {
                _ = RefreshOtherRunningTrainerConflictTitleAsync(CancellationToken.None);
                OnPropertyChanged(nameof(IsRunningForOtherGame));
                OnPropertyChanged(nameof(OtherRunningTrainerConflictText));
                return;
            }

            RuntimeState = ev.CurrentState == TrainerRuntimeState.Ready && ActiveTrainer is null
                ? TrainerRuntimeState.Unbound
                : ev.CurrentState;

            if (ev.CurrentState is TrainerRuntimeState.Ready or TrainerRuntimeState.Unbound or TrainerRuntimeState.EmergencyStopped)
            {
                ResetInMemoryHotkeyProxyStates();
                ExternalGameLaunchNotice = string.Empty;
            }

            if (ev.CurrentState == TrainerRuntimeState.EmergencyStopped && !string.IsNullOrWhiteSpace(ev.Message))
            {
                StatusFeedbackRequested?.Invoke(ev.Message!, true);
            }

            NotifyAllDerivedStates();
        }

        if (Application.Current?.Dispatcher is { } dispatcher)
        {
            _ = dispatcher.InvokeAsync(Apply);
        }
        else
        {
            Apply();
        }
    }

    private void OnAntiCheatGuardStateChanged(object? sender, AntiCheatGuardSnapshot snap)
    {
        if (Application.Current?.Dispatcher is { } dispatcher)
        {
            _ = dispatcher.InvokeAsync(() => UpdateGuardSnapshot(snap));
        }
        else
        {
            UpdateGuardSnapshot(snap);
        }
    }

    private TrainerHotkeyRowViewModel CreateHotkeyRow(TrainerHotkeyBindingRecord record, bool isManualEntry = false) =>
        new(
            record,
            TriggerHotkeyRowAsync,
            RemoveManualHotkeyRowAsync,
            isManualEntry: isManualEntry,
            onSaveMappedChord: SaveHotkeyMappedChordAsync);

    private TrainerCatalogRecord? ResolvePreferredTrainer(
        IReadOnlyList<TrainerCatalogRecord> trainers,
        string? preferredTrainerId)
    {
        if (trainers.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferredTrainerId))
        {
            TrainerCatalogRecord? byPreferred = trainers.FirstOrDefault(
                t => string.Equals(t.TrainerId, preferredTrainerId, StringComparison.OrdinalIgnoreCase));
            if (byPreferred is not null)
            {
                return byPreferred;
            }
        }

        string? activeSessionTrainerId = _runtimeService.ActiveSession?.TrainerId;
        if (!string.IsNullOrWhiteSpace(activeSessionTrainerId))
        {
            TrainerCatalogRecord? bySession = trainers.FirstOrDefault(
                t => string.Equals(t.TrainerId, activeSessionTrainerId, StringComparison.OrdinalIgnoreCase));
            if (bySession is not null)
            {
                return bySession;
            }
        }

        return trainers[0];
    }

    private TrainerRuntimeState ResolveRuntimeState(TrainerCatalogRecord? selectedTrainer)
    {
        if (IsRunningForCurrentGame)
        {
            return TrainerRuntimeState.Running;
        }

        return selectedTrainer is not null ? TrainerRuntimeState.Ready : TrainerRuntimeState.Unbound;
    }

    private static string ComputeGameUpdateDriftNotice(TrainerCatalogRecord? trainer, GameListItemViewModel game)
    {
        if (trainer is not null
            && !string.IsNullOrWhiteSpace(trainer.BoundBuildId)
            && !string.IsNullOrWhiteSpace(game.Record.SteamBuildId)
            && !string.Equals(trainer.BoundBuildId, game.Record.SteamBuildId, StringComparison.OrdinalIgnoreCase))
        {
            return $"游戏 Steam BuildId 已从 {trainer.BoundBuildId} 更新至 {game.Record.SteamBuildId}，建议检查新版修改器。";
        }

        return string.Empty;
    }

    private bool IsGameRunningIncludingExternal(GameListItemViewModel game)
    {
        if (game.IsRunning || _launchService.GetActiveSession(game.GameId) is not null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(game.Record.InstallDir))
        {
            return false;
        }

        try
        {
            return _directoryProcessFinder(game.Record.InstallDir).Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private void ResetInMemoryHotkeyProxyStates()
    {
        foreach (var row in Hotkeys)
        {
            row.ProxyState = false;
        }
    }

    private string TryResolveGameTitleSynchronously(string gameId)
    {
        if (_currentGame is not null && string.Equals(_currentGame.GameId, gameId, StringComparison.OrdinalIgnoreCase))
        {
            return _currentGame.Title;
        }

        if (_gameTitleCache.TryGetValue(gameId, out string? cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        if (AntiCheatFeatureCatalog.KnownProtectedGameExecutables.TryGetValue(gameId, out var known))
        {
            return known.DisplayName;
        }

        return gameId;
    }

    private async Task ResolveProtectedGameTitleAsync(string gameId, CancellationToken ct)
    {
        string title = await LookupGameTitleAsync(gameId, ct).ConfigureAwait(true);
        if (string.Equals(_guardActiveProtectedGameId, gameId, StringComparison.OrdinalIgnoreCase))
        {
            GuardActiveProtectedGameTitle = title;
            OnPropertyChanged(nameof(GuardLockBannerText));
        }
    }

    private async Task RefreshOtherRunningTrainerConflictTitleAsync(CancellationToken ct = default)
    {
        if (!IsRunningForOtherGame || _runtimeService.ActiveSession is not { } otherSession)
        {
            OtherRunningTrainerGameTitle = string.Empty;
            return;
        }

        OtherRunningTrainerGameTitle = await LookupGameTitleAsync(otherSession.GameId, ct).ConfigureAwait(true);
    }

    private async Task<string> LookupGameTitleAsync(string gameId, CancellationToken ct)
    {
        if (_currentGame is not null && string.Equals(_currentGame.GameId, gameId, StringComparison.OrdinalIgnoreCase))
        {
            _gameTitleCache[gameId] = _currentGame.Title;
            return _currentGame.Title;
        }

        if (_gameTitleCache.TryGetValue(gameId, out string? cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        try
        {
            GameRecord? record = await _libraryService.GetGameByIdAsync(gameId, ct).ConfigureAwait(true)
                ?? await _db.GetGameByIdAsync(gameId, ct).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(record?.Title))
            {
                _gameTitleCache[gameId] = record.Title;
                return record.Title;
            }
        }
        catch
        {
            // Ignore transient lookup error and keep fallback identifier.
        }

        return TryResolveGameTitleSynchronously(gameId);
    }

    private void ApplyCompanionReadmes(IReadOnlyList<TrainerCompanionReadmeDto> readmes)
    {
        ReplaceCollection(CompanionReadmes, readmes);
        SelectedCompanionReadme = CompanionReadmes.FirstOrDefault();
        if (CompanionReadmes.Count == 0)
        {
            IsReadmePreviewExpanded = false;
        }

        OnPropertyChanged(nameof(HasCompanionReadmes));
        OnPropertyChanged(nameof(HasMultipleCompanionReadmes));
        OnPropertyChanged(nameof(CompanionReadmeHeaderText));
        OnPropertyChanged(nameof(CompanionReadmeToggleText));
        OnPropertyChanged(nameof(ActiveCompanionReadmeContent));
        OnPropertyChanged(nameof(IsActiveCompanionReadmeTruncated));
    }

    private static void ReplaceCollection<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (T item in items)
        {
            target.Add(item);
        }
    }

    private Task NotifyTrainerCatalogChangedAsync(string gameId) =>
        TrainerCatalogChangedRequested is not null
            ? TrainerCatalogChangedRequested(gameId)
            : Task.CompletedTask;

    private void CopyCandidatePageUrlSafe(string url) =>
        CopyTextSafe(url, $"已复制外部网站页面链接：{url}");

    private void CopyTextSafe(string text, string successMessage)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            _copyToClipboard(text);
            StatusFeedbackRequested?.Invoke(successMessage, false);
        }
        catch (Exception ex)
        {
            StatusFeedbackRequested?.Invoke($"复制链接失败：{ex.Message}", true);
        }
    }

    private void OpenExternalUrlSafe(string url)
    {
        if (!TrainerSourceProvenance.TryNormalizeHttpsSourceUrl(url, out string safeHttpsUrl, out _))
        {
            return;
        }

        try
        {
            _openExternalUrl(safeHttpsUrl);
        }
        catch (Exception ex)
        {
            StatusFeedbackRequested?.Invoke($"无法打开外部链接：{ex.Message}", true);
        }
    }

    private static void OpenUrlWithShell(string url)
    {
        if (!TrainerSourceProvenance.TryNormalizeHttpsSourceUrl(url, out string safeHttpsUrl, out _))
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = safeHttpsUrl,
            UseShellExecute = true,
        });
    }

    private static void CopyTextToSystemClipboard(string text) =>
        Clipboard.SetText(text);

    private void NotifyAllDerivedStates()
    {
        OnPropertyChanged(nameof(HasSelectedGame));
        OnPropertyChanged(nameof(HasBoundTrainer));
        OnPropertyChanged(nameof(HasMultipleBoundTrainers));
        OnPropertyChanged(nameof(SelectedTrainer));
        OnPropertyChanged(nameof(IsRunningForCurrentGame));
        OnPropertyChanged(nameof(IsRunningForOtherGame));
        OnPropertyChanged(nameof(OtherRunningTrainerConflictText));
        OnPropertyChanged(nameof(HasExternalGameLaunchNotice));
        OnPropertyChanged(nameof(SelectedExecutableChoiceSummaryText));
        OnPropertyChanged(nameof(CanRedownloadQuarantinedTrainer));
        OnPropertyChanged(nameof(IsRollbackConfirmOpen));
        OnPropertyChanged(nameof(RollbackConfirmPromptText));
        OnPropertyChanged(nameof(RemoveConfirmPromptText));
        OnPropertyChanged(nameof(IsGuardLocked));
        OnPropertyChanged(nameof(GuardPhaseDisplayText));
        OnPropertyChanged(nameof(GuardDetectedResidualProcesses));
        OnPropertyChanged(nameof(GuardLockBannerText));
        OnPropertyChanged(nameof(IsProtectedOnlineGameBlocked));
        OnPropertyChanged(nameof(IsOfflineSinglePlayerVerificationPending));
        OnPropertyChanged(nameof(CanRetryOfflineVerification));
        OnPropertyChanged(nameof(IsHybridSinglePlayerGame));
        OnPropertyChanged(nameof(IsHybridExecutableAntiCheatLauncher));
        OnPropertyChanged(nameof(HybridAntiCheatLauncherWarningText));
        OnPropertyChanged(nameof(IsOfflineBypassConfirmed));
        OnPropertyChanged(nameof(IsLiveAntiCheatClear));
        OnPropertyChanged(nameof(ShowProtectedFenceCard));
        OnPropertyChanged(nameof(ShowTrainerWorkspaceControls));
        OnPropertyChanged(nameof(ShowHybridOfflinePanel));
        OnPropertyChanged(nameof(ShowVanguardIdleWarning));
        OnPropertyChanged(nameof(IsBlockedByVanguardStrictMode));
        OnPropertyChanged(nameof(VanguardWarningSummaryText));
        OnPropertyChanged(nameof(ProtectedFenceTitleText));
        OnPropertyChanged(nameof(ProtectedFenceDescriptionText));
        OnPropertyChanged(nameof(ProtectedFenceTechnicalText));
        OnPropertyChanged(nameof(LiveAntiCheatStatusText));
        OnPropertyChanged(nameof(HybridOfflineStatusBadgeText));
        OnPropertyChanged(nameof(PrimaryActionButtonText));
        OnPropertyChanged(nameof(IsActiveTrainerCheatEngineTable));
        OnPropertyChanged(nameof(HasActiveTrainerArtifactBadge));
        OnPropertyChanged(nameof(ActiveTrainerArtifactBadgeText));
        OnPropertyChanged(nameof(HasCompanionReadmes));
        OnPropertyChanged(nameof(HasMultipleCompanionReadmes));
        OnPropertyChanged(nameof(CompanionReadmeHeaderText));
        OnPropertyChanged(nameof(CompanionReadmeToggleText));
        OnPropertyChanged(nameof(ActiveCompanionReadmeContent));
        OnPropertyChanged(nameof(IsActiveCompanionReadmeTruncated));
        OnPropertyChanged(nameof(IsPrimaryButtonRunningStyle));
        OnPropertyChanged(nameof(ShowUnboundSecondaryImportButton));
        OnPropertyChanged(nameof(ShowReadyMoreMenuButton));
        OnPropertyChanged(nameof(CanModifyBoundTrainer));
        OnPropertyChanged(nameof(ShowRunningWindowToggleButton));
        OnPropertyChanged(nameof(ShowMoreMenuButton));
        OnPropertyChanged(nameof(ShowSearchOverrideStrip));
        OnPropertyChanged(nameof(OriginalWindowToggleButtonText));
        OnPropertyChanged(nameof(CanLaunchOrRunTrainer));
        OnPropertyChanged(nameof(IsPrimaryActionButtonEnabled));
        OnPropertyChanged(nameof(CanTriggerHotkeys));
        OnPropertyChanged(nameof(IsFreeHostedMode));
        OnPropertyChanged(nameof(HasMatchCandidates));
        OnPropertyChanged(nameof(HasHotkeys));
        OnPropertyChanged(nameof(HasPreTrainerSnapshots));
        OnPropertyChanged(nameof(HasGameUpdateDriftNotice));
        OnPropertyChanged(nameof(HasLatestSnapshotNotice));
        OnPropertyChanged(nameof(IsDownloading));
        OnPropertyChanged(nameof(ActiveTrainerProvenance));
        OnPropertyChanged(nameof(TrainerDisplayTitle));
        OnPropertyChanged(nameof(IsActiveTrainerExternalWebSource));
        OnPropertyChanged(nameof(TrainerSourceDomainText));
        OnPropertyChanged(nameof(TrainerSourceHostText));
        OnPropertyChanged(nameof(HasValidExternalSourceUrl));
        OnPropertyChanged(nameof(TrainerSourcePageUrl));
        OnPropertyChanged(nameof(TrainerSourcePageDisplayLine));
        OnPropertyChanged(nameof(TrainerSourceCompactOriginText));
        OnPropertyChanged(nameof(TrainerSourceProvenanceNoteText));
        OnPropertyChanged(nameof(TrainerVersionAndDateText));
        OnPropertyChanged(nameof(TrainerFileMetaText));
        OnPropertyChanged(nameof(TrainerPinnedSha256Short));
        OnPropertyChanged(nameof(TrainerPinnedSha256Full));
        OnPropertyChanged(nameof(HotkeyProxyDisclaimerText));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _runtimeService.StateChanged -= OnRuntimeStateChanged;
        _antiCheatGuard.StateChanged -= OnAntiCheatGuardStateChanged;
    }
}
