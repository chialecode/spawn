using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Spawn.Contracts;
using Spawn.Host.Helpers;
using Spawn.Host.Services;
using Spawn.Host.ViewModels;
using Spawn.Modules.Launcher;

namespace Spawn.Host.Views;

public partial class MainWindow : Window
{
    private const int WmNcHitTest = 0x0084;
    private const int WmNcMouseMove = 0x00A0;
    private const int WmNcLButtonDown = 0x00A1;
    private const int WmNcLButtonUp = 0x00A2;
    private const int WmNcMouseLeave = 0x02A2;
    private const int HtMaxButton = 9;
    private const uint MonitorDefaultToNull = 0x00000000;

    private readonly MainWindowViewModel _viewModel;
    private readonly TrayIconService _trayService;
    private readonly Action _requestApplicationShutdown;
    private readonly ISteamClientLocator _steamClientLocator;
    private readonly ISteamShortcutService _steamShortcutService;
    private readonly HashSet<Popup> _openPopups = [];
    private readonly DispatcherTimer _placementSaveDebounceTimer;
    private HwndSource? _hwndSource;
    private bool _isManualImportImeComposing;
    private bool _isLibrarySearchImeComposing;
    private bool _isAchievementSidebarSearchImeComposing;
    private bool _isAchievementListSearchImeComposing;
    private bool _isTrainerSearchImeComposing;
    private bool _isTrainerOverrideSearchImeComposing;
    private bool _isSaveSearchImeComposing;
    private bool _isSyncingSteamApiKeyPassword;
    private bool _isApplicationExiting;
    private bool _restoreMaximizedOnLoad;
    private bool _isMaxButtonNcPressed;
    private bool _isMaxButtonNcHovered;

    public event Action? HiddenToTray;

    public MainWindow(
        MainWindowViewModel viewModel,
        TrayIconService trayService,
        Action requestApplicationShutdown,
        ISteamClientLocator? steamClientLocator = null,
        ISteamShortcutService? steamShortcutService = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(trayService);
        ArgumentNullException.ThrowIfNull(requestApplicationShutdown);

        _viewModel = viewModel;
        _trayService = trayService;
        _requestApplicationShutdown = requestApplicationShutdown;
        _steamClientLocator = steamClientLocator ?? viewModel.SteamClientLocator;
        _steamShortcutService = steamShortcutService ?? viewModel.SteamShortcutService;
        DataContext = _viewModel;

        InitializeComponent();

        Title = SpawnBuildInfo.DisplayProductName;
        var dynamicIcon = TrayIconService.CreateWindowIconImage(SpawnBuildInfo.IsDevOrSourceChannel);
        if (dynamicIcon is not null)
        {
            Icon = dynamicIcon;
        }

        _viewModel.ConfirmPromptHandler = ShowNativeConfirmDialog;
        _viewModel.EditGamePropertiesHandler = ShowGamePropertiesDialog;
        _viewModel.SteamBlockedPromptHandler = ShowSteamBlockedDialog;
        _viewModel.FolderPickerHandler = ShowFolderPicker;
        _viewModel.Settings.SaveBackupArchiveFilePickerHandler = ShowSaveBackupArchivePicker;
        _viewModel.Settings.OpenBackupArchiveFilePickerHandler = ShowOpenBackupArchivePicker;
        _viewModel.Settings.ConfirmPromptHandler = ShowNativeConfirmDialog;
        _viewModel.Settings.ImportCompletedNoticeHandler = ShowBackupImportCompletedDialog;

        // Coming back to the window after plugging a drive in or moving a folder in Explorer refreshes the
        // "找不到文件" state without a restart (#96).
        Activated += (_, _) => _viewModel.RecheckInstallFolders();

        _placementSaveDebounceTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(400),
        };
        _placementSaveDebounceTimer.Tick += (_, _) =>
        {
            _placementSaveDebounceTimer.Stop();
            SaveWindowPlacementNow();
        };

        RegisterImeHandlers(SettingsManualImportTextBox, v => _isManualImportImeComposing = v);
        RegisterImeHandlers(LibrarySidebarSearchTextBox, v => _isLibrarySearchImeComposing = v);
        RegisterImeHandlers(AchievementSidebarSearchTextBox, v => _isAchievementSidebarSearchImeComposing = v);
        RegisterImeHandlers(TrainerSidebarSearchTextBox, v => _isTrainerSearchImeComposing = v);
        RegisterImeHandlers(SaveSidebarSearchTextBox, v => _isSaveSearchImeComposing = v);

        ApplySavedWindowPlacement();

        SourceInitialized += OnWindowSourceInitialized;
        Loaded += OnWindowLoaded;
        LocationChanged += OnWindowLocationChanged;
        Closed += OnWindowClosed;
        _viewModel.Settings.PropertyChanged += OnSettingsPropertyChanged;
    }

    public void PrepareForApplicationExit()
    {
        _isApplicationExiting = true;
    }

    public void BringToFrontAndActivate()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        SyncDwmWindowFrameTheme();
        UpdateMaximizedLayoutChrome();
        _ = Activate();
        Topmost = true;
        Topmost = false;
        _ = Focus();
    }

    public static WindowPlacementDto ClampWindowPlacementToWorkArea(
        WindowPlacementDto saved,
        Rect workArea,
        double minWidth = 760,
        double minHeight = 560)
    {
        double safeMinW = Math.Max(320, minWidth);
        double safeMinH = Math.Max(240, minHeight);

        double maxW = workArea.Width > 0 ? workArea.Width : 1280;
        double maxH = workArea.Height > 0 ? workArea.Height : 720;

        double width = double.IsFinite(saved.Width) ? Math.Clamp(saved.Width, Math.Min(safeMinW, maxW), maxW) : Math.Min(1220, maxW);
        double height = double.IsFinite(saved.Height) ? Math.Clamp(saved.Height, Math.Min(safeMinH, maxH), maxH) : Math.Min(780, maxH);

        double left = double.IsFinite(saved.Left) ? saved.Left : workArea.Left + (workArea.Width - width) / 2.0;
        double top = double.IsFinite(saved.Top) ? saved.Top : workArea.Top + (workArea.Height - height) / 2.0;

        // Keep at least the title bar and window frame inside the target monitor's working area.
        left = Math.Clamp(left, workArea.Left, Math.Max(workArea.Left, workArea.Right - width));
        top = Math.Clamp(top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - height));

        return new WindowPlacementDto(left, top, width, height, saved.IsMaximized);
    }

    public static bool IsPointInsideMaximizeButton(Point localPoint, Size buttonSize, bool isVisible) =>
        isVisible
        && buttonSize.Width > 0
        && buttonSize.Height > 0
        && localPoint.X >= 0
        && localPoint.Y >= 0
        && localPoint.X <= buttonSize.Width
        && localPoint.Y <= buttonSize.Height;

    private static void RegisterImeHandlers(TextBox textBox, Action<bool> setComposing)
    {
        TextCompositionManager.AddPreviewTextInputStartHandler(textBox, (_, _) => setComposing(true));
        TextCompositionManager.AddPreviewTextInputUpdateHandler(textBox, (_, _) => setComposing(true));
        TextCompositionManager.AddPreviewTextInputHandler(textBox, (_, _) => setComposing(false));
    }

    private void ApplySavedWindowPlacement()
    {
        WindowPlacementDto? saved = _viewModel.Settings.SavedWindowPlacement;
        if (saved is null || !double.IsFinite(saved.Width) || !double.IsFinite(saved.Height))
        {
            return;
        }

        Rect targetWorkArea = ResolveTargetWorkAreaDip(saved);
        WindowPlacementDto clamped = ClampWindowPlacementToWorkArea(saved, targetWorkArea, MinWidth, MinHeight);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = clamped.Left;
        Top = clamped.Top;
        Width = clamped.Width;
        Height = clamped.Height;
        _restoreMaximizedOnLoad = clamped.IsMaximized;
    }

    private Rect ResolveTargetWorkAreaDip(WindowPlacementDto saved)
    {
        Rect fallback = SystemParameters.WorkArea;
        try
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            var rectPx = new NativeRect
            {
                Left = (int)Math.Round(saved.Left * scaleX),
                Top = (int)Math.Round(saved.Top * scaleY),
                Right = (int)Math.Round((saved.Left + Math.Max(saved.Width, MinWidth)) * scaleX),
                Bottom = (int)Math.Round((saved.Top + Math.Max(saved.Height, MinHeight)) * scaleY),
            };

            nint hMonitor = MonitorFromRect(ref rectPx, MonitorDefaultToNull);
            if (hMonitor == nint.Zero)
            {
                return fallback;
            }

            var info = new NativeMonitorInfo
            {
                CbSize = Marshal.SizeOf<NativeMonitorInfo>(),
            };
            if (!GetMonitorInfoW(hMonitor, ref info))
            {
                return fallback;
            }

            double left = info.RcWork.Left / scaleX;
            double top = info.RcWork.Top / scaleY;
            double width = (info.RcWork.Right - info.RcWork.Left) / scaleX;
            double height = (info.RcWork.Bottom - info.RcWork.Top) / scaleY;
            if (width >= 320 && height >= 240)
            {
                return new Rect(left, top, width, height);
            }
        }
        catch
        {
            // Fall back to primary monitor work area.
        }

        return fallback;
    }

    private void ScheduleWindowPlacementSave()
    {
        if (!IsLoaded || !IsVisible || WindowState == WindowState.Minimized)
        {
            return;
        }

        _placementSaveDebounceTimer.Stop();
        _placementSaveDebounceTimer.Start();
    }

    private void SaveWindowPlacementNow()
    {
        if (!IsLoaded)
        {
            return;
        }

        bool isMaximized = WindowState == WindowState.Maximized;
        Rect bounds = isMaximized && RestoreBounds != Rect.Empty && RestoreBounds.Width > 0 && RestoreBounds.Height > 0
            ? RestoreBounds
            : new Rect(Left, Top, Width, Height);

        if (!double.IsFinite(bounds.Left)
            || !double.IsFinite(bounds.Top)
            || !double.IsFinite(bounds.Width)
            || !double.IsFinite(bounds.Height)
            || bounds.Width < 200
            || bounds.Height < 200)
        {
            return;
        }

        var dto = new WindowPlacementDto(bounds.Left, bounds.Top, bounds.Width, bounds.Height, isMaximized);
        _ = _viewModel.Settings.SaveWindowPlacementAsync(dto);
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        SyncDwmWindowFrameTheme();

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(WindowWndProc);
        }
    }

    private nint WindowWndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case WmNcHitTest:
            {
                if (IsScreenPointOnMaximizeButton(lParam))
                {
                    handled = true;
                    return (nint)HtMaxButton;
                }

                break;
            }

            case WmNcMouseMove:
            {
                bool onMax = wParam == (nint)HtMaxButton;
                SetMaximizeButtonNcHover(onMax);
                if (onMax)
                {
                    handled = true;
                }

                break;
            }

            case WmNcMouseLeave:
            {
                _isMaxButtonNcPressed = false;
                SetMaximizeButtonNcHover(false);
                break;
            }

            case WmNcLButtonDown:
            {
                if (wParam == (nint)HtMaxButton)
                {
                    _isMaxButtonNcPressed = true;
                    handled = true;
                    return nint.Zero;
                }

                break;
            }

            case WmNcLButtonUp:
            {
                if (wParam == (nint)HtMaxButton && _isMaxButtonNcPressed)
                {
                    _isMaxButtonNcPressed = false;
                    SetMaximizeButtonNcHover(false);
                    ToggleMaximizeRestore();
                    handled = true;
                    return nint.Zero;
                }

                _isMaxButtonNcPressed = false;
                break;
            }
        }

        return nint.Zero;
    }

    private bool IsScreenPointOnMaximizeButton(nint lParam)
    {
        if (MaximizeRestoreButton is null || !MaximizeRestoreButton.IsVisible)
        {
            return false;
        }

        try
        {
            long lp = lParam.ToInt64();
            int screenX = unchecked((short)(lp & 0xFFFF));
            int screenY = unchecked((short)((lp >> 16) & 0xFFFF));
            Point local = MaximizeRestoreButton.PointFromScreen(new Point(screenX, screenY));
            return IsPointInsideMaximizeButton(
                local,
                new Size(MaximizeRestoreButton.ActualWidth, MaximizeRestoreButton.ActualHeight),
                MaximizeRestoreButton.IsVisible);
        }
        catch
        {
            return false;
        }
    }

    private void SetMaximizeButtonNcHover(bool hovered)
    {
        if (_isMaxButtonNcHovered == hovered || MaximizeRestoreButton is null)
        {
            return;
        }

        _isMaxButtonNcHovered = hovered;
        if (hovered)
        {
            MaximizeRestoreButton.Background = TryFindResource("ItemHoverBrush") as Brush ?? Brushes.Transparent;
        }
        else
        {
            MaximizeRestoreButton.ClearValue(BackgroundProperty);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _placementSaveDebounceTimer.Stop();
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WindowWndProc);
            _hwndSource = null;
        }

        LocationChanged -= OnWindowLocationChanged;
        _viewModel.Settings.PropertyChanged -= OnSettingsPropertyChanged;
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || string.Equals(e.PropertyName, nameof(SettingsViewModel.SelectedUiTheme), StringComparison.Ordinal))
        {
            SyncDwmWindowFrameTheme();
        }

        if (string.Equals(e.PropertyName, nameof(SettingsViewModel.SelectedCategory), StringComparison.Ordinal))
        {
            SettingsContentScrollViewer?.ScrollToTop();
        }

        if (string.Equals(e.PropertyName, nameof(SettingsViewModel.CustomSteamApiKeyInput), StringComparison.Ordinal)
            || string.Equals(e.PropertyName, nameof(SettingsViewModel.ShowCustomSteamApiKey), StringComparison.Ordinal))
        {
            SyncSteamApiKeyPasswordBoxFromViewModel();
        }
    }

    private void SyncSteamApiKeyPasswordBoxFromViewModel()
    {
        if (_isSyncingSteamApiKeyPassword || SteamApiKeyPasswordBox is null)
        {
            return;
        }

        string expected = _viewModel.Settings.CustomSteamApiKeyInput ?? string.Empty;
        if (!string.Equals(SteamApiKeyPasswordBox.Password, expected, StringComparison.Ordinal))
        {
            _isSyncingSteamApiKeyPassword = true;
            try
            {
                SteamApiKeyPasswordBox.Password = expected;
            }
            finally
            {
                _isSyncingSteamApiKeyPassword = false;
            }
        }
    }

    private void OnSteamApiKeyPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingSteamApiKeyPassword || sender is not PasswordBox pb)
        {
            return;
        }

        _isSyncingSteamApiKeyPassword = true;
        try
        {
            _viewModel.Settings.CustomSteamApiKeyInput = pb.Password;
        }
        finally
        {
            _isSyncingSteamApiKeyPassword = false;
        }
    }

    private void SyncDwmWindowFrameTheme()
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            _ = DwmWindowFrameHelper.TrySyncImmersiveDarkMode(hwnd, _viewModel.Settings.SelectedUiTheme);
        }
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_restoreMaximizedOnLoad)
        {
            _restoreMaximizedOnLoad = false;
            WindowState = WindowState.Maximized;
        }

        _viewModel.UpdateViewportWidth(ActualWidth);
        UpdateMaximizedLayoutChrome();
        SyncSteamApiKeyPasswordBoxFromViewModel();
    }

    private void OnWindowLocationChanged(object? sender, EventArgs e)
    {
        ScheduleWindowPlacementSave();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        _placementSaveDebounceTimer.Stop();
        SaveWindowPlacementNow();

        if (_isApplicationExiting)
        {
            return;
        }

        if (_viewModel.Settings.CloseWindowToTray && _trayService.IsActive)
        {
            e.Cancel = true;
            Hide();
            HiddenToTray?.Invoke();
            if (!_viewModel.Settings.HasShownFirstMinimizeToTrayNotice)
            {
                _ = _viewModel.Settings.MarkFirstMinimizeToTrayNotifiedAsync();
                _trayService.ShowNotification(
                    "SPAWN 已最小化至系统托盘",
                    "后台将继续保持游戏追踪与成就监听，右键托盘图标可重新打开主界面或彻底退出。",
                    isError: false);
            }

            return;
        }

        if (_viewModel.HasAnyRunningGame || _viewModel.HasAnyRunningTrainer)
        {
            var runningDetails = new List<string>(2);
            if (_viewModel.HasAnyRunningGame)
            {
                runningDetails.Add("• 有游戏正在运行（游戏不受影响，但这次的游玩时长和成就提示会中断）");
            }

            if (_viewModel.HasAnyRunningTrainer)
            {
                runningDetails.Add("• 有修改器正在运行（退出 SPAWN 会同时关闭修改器）");
            }

            bool confirmExit = ShowNativeConfirmDialog(new ShellConfirmPrompt(
                Title: "确认彻底退出 SPAWN？",
                Message: $"当前检测到以下活动任务：\n{string.Join("\n", runningDetails)}\n\n确定要现在彻底退出 SPAWN 吗？",
                ConfirmLabel: "彻底退出",
                CancelLabel: "取消",
                IsDanger: true));
            if (!confirmExit)
            {
                e.Cancel = true;
                return;
            }
        }

        // User opted out of minimize-to-tray -> trigger full graceful exit
        e.Cancel = true;
        _requestApplicationShutdown();
    }

    private void OnTitleBarDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject sourceObj && IsInsideInteractiveControl(sourceObj))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleMaximizeRestore();
            e.Handled = true;
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch
            {
                // Ignore transient mouse release race during DragMove.
            }
        }
    }

    private static bool IsInsideInteractiveControl(DependencyObject? current)
    {
        while (current is not null and not Window)
        {
            if (current is ButtonBase or TextBox or PasswordBox or ComboBox or Slider)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private void OnMinimizeButtonClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreButtonClick(object sender, RoutedEventArgs e) =>
        ToggleMaximizeRestore();

    private void OnCloseButtonClick(object sender, RoutedEventArgs e) =>
        Close();

    private void OnOpenUpdateSettingsFromBannerClick(object sender, RoutedEventArgs e)
    {
        _viewModel.ActiveSection = PrimaryNavSection.Settings;
        _viewModel.Settings.SelectedCategory = SettingsCategory.Updates;
    }

    private void OnNarrowSidebarBackdropClick(object sender, MouseButtonEventArgs e)
    {
        _viewModel.IsNarrowSidebarOpen = false;
        e.Handled = true;
    }

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        UpdateMaximizedLayoutChrome();
        ScheduleWindowPlacementSave();
    }

    private void UpdateMaximizedLayoutChrome()
    {
        if (WindowState == WindowState.Maximized)
        {
            Thickness resize = SystemParameters.WindowResizeBorderThickness;
            WindowOuterBorder.Padding = new Thickness(
                resize.Left + 3,
                resize.Top + 3,
                resize.Right + 3,
                resize.Bottom + 3);
            WindowOuterBorder.BorderThickness = new Thickness(0);
            MaximizeGlyphPath.Data = Geometry.Parse("M2.2,0 H10 V7.8 H7.8 M0,2.2 H7.8 V10 H0 Z");
        }
        else
        {
            WindowOuterBorder.Padding = new Thickness(0);
            WindowOuterBorder.BorderThickness = new Thickness(1);
            MaximizeGlyphPath.Data = Geometry.Parse("M0,0 H9.5 V9.5 H0 Z");
        }
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _viewModel.UpdateViewportWidth(e.NewSize.Width);
        ScheduleWindowPlacementSave();
    }

    private async void OnSettingsManualImportTextBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed)
        {
            _isManualImportImeComposing = true;
            return;
        }

        if (e.Key == Key.Enter && !_isManualImportImeComposing)
        {
            e.Handled = true;
            await _viewModel.Settings.ImportManualGamePathAsync().ConfigureAwait(true);
            return;
        }

        _isManualImportImeComposing = false;
    }

    private void OnLibrarySidebarSearchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed)
        {
            _isLibrarySearchImeComposing = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            if (_isLibrarySearchImeComposing)
            {
                return;
            }

            e.Handled = true;
            var matches = _viewModel.VisibleLibraryGroups.SelectMany(g => g.Items).Take(2).ToList();
            if (matches.Count == 1)
            {
                _viewModel.SelectLibraryGameCommand.Execute(matches[0]);
            }

            return;
        }

        if (e.Key == Key.Escape && !_isLibrarySearchImeComposing && !string.IsNullOrEmpty(_viewModel.LibrarySidebarSearchText))
        {
            _viewModel.LibrarySidebarSearchText = string.Empty;
            e.Handled = true;
            return;
        }

        _isLibrarySearchImeComposing = false;
    }

    private void OnAchievementSidebarSearchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed)
        {
            _isAchievementSidebarSearchImeComposing = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            if (_isAchievementSidebarSearchImeComposing)
            {
                return;
            }

            e.Handled = true;
            if (_viewModel.AchievementSidebarGames.Count == 1)
            {
                _viewModel.SelectAchievementSidebarGameCommand.Execute(_viewModel.AchievementSidebarGames[0]);
            }

            return;
        }

        if (e.Key == Key.Escape && !_isAchievementSidebarSearchImeComposing && !string.IsNullOrEmpty(_viewModel.AchievementSidebarSearchText))
        {
            _viewModel.AchievementSidebarSearchText = string.Empty;
            e.Handled = true;
            return;
        }

        _isAchievementSidebarSearchImeComposing = false;
    }

    private void OnAchievementListSearchLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && tb.Tag is not string)
        {
            tb.Tag = "ImeRegistered";
            RegisterImeHandlers(tb, v => _isAchievementListSearchImeComposing = v);
        }
    }

    private void OnAchievementListSearchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed)
        {
            _isAchievementListSearchImeComposing = true;
            return;
        }

        if (e.Key == Key.Escape && !_isAchievementListSearchImeComposing && !string.IsNullOrEmpty(_viewModel.AchievementSearchText))
        {
            _viewModel.ClearAchievementSearchCommand.Execute(null);
            e.Handled = true;
            return;
        }

        _isAchievementListSearchImeComposing = false;
    }

    private void OnTrainerSearchOverrideLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && tb.Tag is not string)
        {
            tb.Tag = "ImeRegistered";
            RegisterImeHandlers(tb, v => _isTrainerOverrideSearchImeComposing = v);
        }
    }

    private void OnTrainerSearchOverridePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed)
        {
            _isTrainerOverrideSearchImeComposing = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            if (_isTrainerOverrideSearchImeComposing)
            {
                return;
            }

            e.Handled = true;
            if (!_viewModel.Trainer.IsBusy && _viewModel.Trainer.MatchTrainersCommand.CanExecute(null))
            {
                _viewModel.Trainer.MatchTrainersCommand.Execute(null);
            }

            return;
        }

        _isTrainerOverrideSearchImeComposing = false;
    }

    private void OnTrainerSidebarSearchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed)
        {
            _isTrainerSearchImeComposing = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            if (_isTrainerSearchImeComposing)
            {
                return;
            }

            e.Handled = true;
            if (_viewModel.TrainerSidebarGames.Count == 1)
            {
                _viewModel.SelectTrainerSidebarGameCommand.Execute(_viewModel.TrainerSidebarGames[0]);
            }

            return;
        }

        if (e.Key == Key.Escape && !_isTrainerSearchImeComposing && !string.IsNullOrEmpty(_viewModel.TrainerSidebarSearchText))
        {
            _viewModel.TrainerSidebarSearchText = string.Empty;
            e.Handled = true;
            return;
        }

        _isTrainerSearchImeComposing = false;
    }

    private void OnSaveSidebarSearchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed)
        {
            _isSaveSearchImeComposing = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            if (_isSaveSearchImeComposing)
            {
                return;
            }

            e.Handled = true;
            if (_viewModel.SaveSidebarGames.Count == 1)
            {
                _viewModel.SelectSaveSidebarGameCommand.Execute(_viewModel.SaveSidebarGames[0]);
            }

            return;
        }

        if (e.Key == Key.Escape && !_isSaveSearchImeComposing && !string.IsNullOrEmpty(_viewModel.SaveSidebarSearchText))
        {
            _viewModel.SaveSidebarSearchText = string.Empty;
            e.Handled = true;
            return;
        }

        _isSaveSearchImeComposing = false;
    }

    private void OnManagedPopupOpened(object? sender, EventArgs e)
    {
        if (sender is Popup popup)
        {
            _openPopups.Add(popup);
        }
    }

    private void OnManagedPopupClosed(object? sender, EventArgs e)
    {
        if (sender is Popup popup)
        {
            _openPopups.Remove(popup);
        }
    }

    private void OnSteamBrowseMenuButtonClick(object sender, RoutedEventArgs e)
    {
        if (SteamBrowsePopup is not null)
        {
            SteamBrowsePopup.IsOpen = !SteamBrowsePopup.IsOpen;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            bool closedAny = false;
            if (GameHeaderMoreToggle.IsChecked == true)
            {
                GameHeaderMoreToggle.IsChecked = false;
                closedAny = true;
            }

            if (GuardRailToggle?.IsChecked == true)
            {
                GuardRailToggle.IsChecked = false;
                closedAny = true;
            }

            if (_openPopups.Count > 0)
            {
                foreach (Popup popup in _openPopups.ToArray())
                {
                    if (popup.IsOpen)
                    {
                        popup.IsOpen = false;
                        if (popup.PlacementTarget is ToggleButton toggle)
                        {
                            toggle.IsChecked = false;
                        }

                        closedAny = true;
                    }
                }
            }

            if (!closedAny && _viewModel.IsDrawerSidebarOpen)
            {
                _viewModel.IsNarrowSidebarOpen = false;
                closedAny = true;
            }

            if (closedAny)
            {
                e.Handled = true;
            }
        }
    }

    private void OnAnyPopupMenuItemClick(object sender, RoutedEventArgs e)
    {
        Popup? owningPopup = null;
        if (sender is DependencyObject dep)
        {
            DependencyObject? cur = dep;
            while (cur is not null)
            {
                if (cur is Popup popup)
                {
                    owningPopup = popup;
                    break;
                }

                cur = LogicalTreeHelper.GetParent(cur) ?? (cur is Visual ? VisualTreeHelper.GetParent(cur) : null);
            }
        }

        // WPF Button fires Click BEFORE executing ICommand. Defer closing the Popup until Background priority
        // so the bound Command always executes completely first!
        _ = Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() =>
            {
                if (GameHeaderMoreToggle.IsChecked == true)
                {
                    GameHeaderMoreToggle.IsChecked = false;
                }

                if (GuardRailToggle?.IsChecked == true)
                {
                    GuardRailToggle.IsChecked = false;
                }

                if (owningPopup is not null)
                {
                    owningPopup.IsOpen = false;
                    if (owningPopup.PlacementTarget is ToggleButton toggle)
                    {
                        toggle.IsChecked = false;
                    }
                }
            }));
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DragDropOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private void OnWindowDragLeave(object sender, DragEventArgs e)
    {
        DragDropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        DragDropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] dropped && dropped.Length > 0)
        {
            if (dropped.Length == 1
                && File.Exists(dropped[0])
                && IsCheatEngineTableDropExtension(Path.GetExtension(dropped[0])))
            {
                bool isLibraryTrainerSubTab = _viewModel.ActiveSection == PrimaryNavSection.Library
                    && _viewModel.SelectedGame is not null
                    && _viewModel.SelectedGameSubTab == GameDetailSubTab.Trainers;
                bool isDedicatedTrainerGameView = _viewModel.ActiveSection == PrimaryNavSection.Trainers
                    && !_viewModel.IsTrainerOverviewSelected
                    && _viewModel.SelectedTrainerGame is not null;

                if ((isLibraryTrainerSubTab || isDedicatedTrainerGameView) && !_viewModel.Trainer.IsProtectedOnlineGameBlocked)
                {
                    await _viewModel.Trainer.ImportLocalTrainerPathAsync(dropped[0]).ConfigureAwait(true);
                    return;
                }

                if (_viewModel.ActiveSection == PrimaryNavSection.Trainers
                    && (_viewModel.IsTrainerOverviewSelected || _viewModel.SelectedTrainerGame is null))
                {
                    _viewModel.Trainer.NotifyDropRequiresGameSelection();
                    return;
                }
            }

            await _viewModel.ImportDroppedPathsAsync(dropped).ConfigureAwait(true);
        }
    }

    private static bool IsCheatEngineTableDropExtension(string? ext) =>
        !string.IsNullOrWhiteSpace(ext)
        && (ext.Equals(".ct", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".cetrainer", StringComparison.OrdinalIgnoreCase));

    // -------------------------------------------------------------------------
    // Pure-WPF Native Modal Dialogs (Theme-Aware Confirm & Game Properties)
    // -------------------------------------------------------------------------

    private Brush ResolveThemeBrush(string key, Color fallbackColor) =>
        TryFindResource(key) as Brush ?? new SolidColorBrush(fallbackColor);

    private Style? ResolveStyle(string key) => TryFindResource(key) as Style;

    private Window CreateThemedModalWindow(string title, double width)
    {
        var dialog = new Window
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.SingleBorderWindow,
            ShowInTaskbar = false,
            Background = ResolveThemeBrush("PageBackgroundBrush", Colors.White),
            Foreground = ResolveThemeBrush("PrimaryTextBrush", Colors.Black),
            FontFamily = TryFindResource("SpawnUiFont") as FontFamily ?? FontFamily,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
        };

        if (IsLoaded && IsVisible)
        {
            dialog.Owner = this;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        dialog.SourceInitialized += (_, _) =>
        {
            nint h = new WindowInteropHelper(dialog).Handle;
            if (h != nint.Zero)
            {
                _ = DwmWindowFrameHelper.TrySyncImmersiveDarkMode(h, _viewModel.Settings.SelectedUiTheme);
            }
        };

        dialog.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                dialog.DialogResult = false;
                dialog.Close();
                args.Handled = true;
            }
        };

        return dialog;
    }

    private string? ShowSaveBackupArchivePicker(string suggestedFileName)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出 SPAWN 数据备份包",
            Filter = "SPAWN 备份包 (*.zip)|*.zip|所有文件 (*.*)|*.*",
            DefaultExt = ".zip",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = string.IsNullOrWhiteSpace(suggestedFileName)
                ? SettingsViewModel.BuildDefaultBackupFileName(DateTimeOffset.Now)
                : suggestedFileName,
        };

        return dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName)
            ? dialog.FileName
            : null;
    }

    private string? ShowOpenBackupArchivePicker()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要导入的 SPAWN 备份包",
            Filter = "SPAWN 备份包 (*.zip)|*.zip|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };

        return dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName)
            ? dialog.FileName
            : null;
    }

    private void ShowBackupImportCompletedDialog(UserDataImportResult result)
    {
        string credentialNote = result.HasLocalSecrets
            ? "本机已保存的密钥已完整保留；如果换到新电脑，请在设置中重新填写 API 密钥与云同步密码。"
            : "备份包不包含 API 密钥与云同步密码；如需使用相关功能，请在重启后前往设置页面重新填写。";

        string message = string.Join(
            Environment.NewLine + Environment.NewLine,
            "备份包已成功导入，原有数据已在导入前自动备份。",
            credentialNote,
            "建议现在关闭并重新打开 SPAWN，以让所有页面与后台记录完整加载新数据。");

        bool exitNow = ShowNativeConfirmDialog(new ShellConfirmPrompt(
            Title: "数据导入完成，建议重启 SPAWN",
            Message: message,
            ConfirmLabel: "立即退出 SPAWN",
            CancelLabel: "稍后手动重启",
            IsDanger: false));

        if (exitNow)
        {
            _requestApplicationShutdown();
        }
    }

    private string? ShowFolderPicker(ShellFolderPickerRequest request)
    {
        var dialog = new OpenFolderDialog
        {
            Title = request.Title,
            Multiselect = false,
        };

        // The view model already resolved an existing folder off the UI thread.
        if (!string.IsNullOrWhiteSpace(request.InitialDirectory))
        {
            dialog.InitialDirectory = request.InitialDirectory;
        }

        return dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName)
            ? dialog.FolderName
            : null;
    }

    private bool ShowNativeConfirmDialog(ShellConfirmPrompt prompt)
    {
        double dialogWidth = prompt.Message.Length > 200 ? 540 : 460;
        var dialog = CreateThemedModalWindow(prompt.Title, width: dialogWidth);

        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 20) };

        root.Children.Add(new TextBlock
        {
            Text = prompt.Title,
            FontSize = TypeScale.Section,
            FontWeight = FontWeights.SemiBold,
            Foreground = ResolveThemeBrush("PrimaryTextBrush", Colors.Black),
            TextWrapping = TextWrapping.Wrap,
        });

        var messageViewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Max(260, SystemParameters.WorkArea.Height - 240),
            Margin = new Thickness(0, 10, 0, 20),
            Content = new TextBlock
            {
                Text = prompt.Message,
                FontSize = TypeScale.Body,
                LineHeight = 20,
                Foreground = ResolveThemeBrush("SecondaryTextBrush", Colors.DimGray),
                TextWrapping = TextWrapping.Wrap,
            },
        };
        root.Children.Add(messageViewer);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var cancelBtn = new Button
        {
            Content = prompt.CancelLabel,
            IsCancel = true,
            IsDefault = prompt.IsDanger,
            Margin = new Thickness(0, 0, 10, 0),
            Style = ResolveStyle("SecondaryCapsuleButtonStyle"),
        };
        cancelBtn.Click += (_, _) =>
        {
            dialog.DialogResult = false;
            dialog.Close();
        };

        var confirmBtn = new Button
        {
            Content = prompt.ConfirmLabel,
            IsDefault = !prompt.IsDanger,
            Style = ResolveStyle(prompt.IsDanger ? "DangerPrimaryCapsuleButtonStyle" : "PrimaryCapsuleButtonStyle"),
        };
        confirmBtn.Click += (_, _) =>
        {
            dialog.DialogResult = true;
            dialog.Close();
        };

        actions.Children.Add(cancelBtn);
        actions.Children.Add(confirmBtn);
        root.Children.Add(actions);

        dialog.Content = root;
        return dialog.ShowDialog() == true;
    }

    private bool ShowSteamBlockedDialog(ShellSteamBlockedPrompt prompt)
    {
        var dialog = CreateThemedModalWindow(prompt.Title, width: 490);
        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 20) };

        root.Children.Add(new TextBlock
        {
            Text = prompt.Title,
            FontSize = TypeScale.Section,
            FontWeight = FontWeights.SemiBold,
            Foreground = ResolveThemeBrush("PrimaryTextBrush", Colors.Black),
            TextWrapping = TextWrapping.Wrap,
        });

        root.Children.Add(new TextBlock
        {
            Text = prompt.Message,
            FontSize = TypeScale.Body,
            LineHeight = 20,
            Foreground = ResolveThemeBrush("SecondaryTextBrush", Colors.DimGray),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 20),
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        if (prompt.CanOpenSteamSettings)
        {
            var closeBtn = new Button
            {
                Content = "关闭",
                IsCancel = true,
                Margin = new Thickness(0, 0, 10, 0),
                Style = ResolveStyle("SecondaryCapsuleButtonStyle"),
            };
            closeBtn.Click += (_, _) =>
            {
                dialog.DialogResult = false;
                dialog.Close();
            };

            var openSettingsBtn = new Button
            {
                Content = "前往设置 → 常规与游戏库",
                IsDefault = true,
                Style = ResolveStyle("PrimaryCapsuleButtonStyle"),
            };
            openSettingsBtn.Click += (_, _) =>
            {
                dialog.DialogResult = true;
                dialog.Close();
            };

            actions.Children.Add(closeBtn);
            actions.Children.Add(openSettingsBtn);
        }
        else
        {
            var okBtn = new Button
            {
                Content = "我知道了",
                IsDefault = true,
                IsCancel = true,
                Style = ResolveStyle("PrimaryCapsuleButtonStyle"),
            };
            okBtn.Click += (_, _) =>
            {
                dialog.DialogResult = false;
                dialog.Close();
            };

            actions.Children.Add(okBtn);
        }

        root.Children.Add(actions);
        dialog.Content = root;
        return dialog.ShowDialog() == true;
    }

    private GamePropertiesEditResult? ShowGamePropertiesDialog(GamePropertiesEditRequest req)
    {
        var dialog = CreateThemedModalWindow($"游戏属性与启动设置 · {req.Title}", width: 610);
        dialog.MaxHeight = Math.Max(560, SystemParameters.WorkArea.Height - 60);

        FontFamily monoFont = TryFindResource("SpawnMonoFont") as FontFamily ?? FontFamily;
        Brush secondaryBrush = ResolveThemeBrush("SecondaryTextBrush", Colors.DimGray);
        Brush mutedBrush = ResolveThemeBrush("MutedTextBrush", Colors.Gray);
        Brush primaryBrush = ResolveThemeBrush("PrimaryTextBrush", Colors.Black);
        Brush inputBg = ResolveThemeBrush("CapsuleInputBackgroundBrush", Colors.White);
        Brush borderBrush = ResolveThemeBrush("ControlBorderBrush", Colors.LightGray);
        Brush accentBrush = ResolveThemeBrush("AccentBrush", Colors.RoyalBlue);
        Brush dangerBrush = ResolveThemeBrush("Tier23BadgeForegroundBrush", Colors.Firebrick);
        Brush runningGreenBrush = ResolveThemeBrush("RunningGreenBrush", Colors.SeaGreen);
        Brush warningAmberBrush = ResolveThemeBrush("WarningAmberBrush", Colors.DarkGoldenrod);
        Brush infoBgBrush = ResolveThemeBrush("InfoBannerBackgroundBrush", Colors.AliceBlue);
        Brush infoBorderBrush = ResolveThemeBrush("InfoBannerBorderBrush", Colors.LightSteelBlue);
        Brush warningBgBrush = ResolveThemeBrush("WarningSoftBannerBackgroundBrush", Colors.Cornsilk);
        Brush warningBorderBrush = ResolveThemeBrush("WarningSoftBannerBorderBrush", Colors.Khaki);
        Brush dangerBgBrush = ResolveThemeBrush("DangerSoftBannerBackgroundBrush", Colors.MistyRose);
        Brush dangerBorderBrush = ResolveThemeBrush("DangerSoftBannerBorderBrush", Colors.LightCoral);
        Brush subtleBgBrush = ResolveThemeBrush("SubtleSurfaceBrush", Colors.WhiteSmoke);
        Brush selectedPillBrush = ResolveThemeBrush("SelectedPillBrush", Colors.AliceBlue);
        Brush dividerBrush = ResolveThemeBrush("DividerBrush", Colors.Gainsboro);

        TextBox CreateInput(string initialText, bool mono = false) => new()
        {
            Text = initialText,
            Height = 32,
            Padding = new Thickness(10, 0, 10, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = TypeScale.Body,
            FontFamily = mono ? monoFont : dialog.FontFamily,
            Background = inputBg,
            Foreground = primaryBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CaretBrush = accentBrush,
        };

        TextBlock CreateLabel(string text, double topMargin = 12) => new()
        {
            Text = text,
            FontSize = TypeScale.Caption,
            FontWeight = FontWeights.SemiBold,
            Foreground = primaryBrush,
            Margin = new Thickness(0, topMargin, 0, 4),
        };

        var outerGrid = new Grid { Margin = new Thickness(22, 16, 22, 20) };
        outerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        outerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var headerText = new TextBlock
        {
            Text = "游戏属性与启动设置",
            FontSize = TypeScale.Title,
            FontWeight = FontWeights.SemiBold,
            Foreground = primaryBrush,
            Margin = new Thickness(0, 0, 0, 4),
        };
        Grid.SetRow(headerText, 0);
        outerGrid.Children.Add(headerText);

        var root = new StackPanel { Margin = new Thickness(0, 0, 4, 4) };
        var contentScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Max(380, SystemParameters.WorkArea.Height - 210),
            Content = root,
        };
        Grid.SetRow(contentScroll, 1);
        outerGrid.Children.Add(contentScroll);

        // 1. Title
        root.Children.Add(CreateLabel("游戏标题", topMargin: 8));
        TextBox titleBox = CreateInput(req.Title);
        root.Children.Add(titleBox);

        // 2. Main Executable path + candidate dropdown + Browse
        root.Children.Add(CreateLabel("主程序可执行文件（相对安装目录或绝对路径）"));
        var exeRow = new Grid();
        exeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        exeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        TextBox exeBox = CreateInput(req.ExecutableRelPath, mono: true);
        Grid.SetColumn(exeBox, 0);
        exeRow.Children.Add(exeBox);

        var browseExeBtn = new Button
        {
            Content = "浏览 .exe",
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            Margin = new Thickness(8, 0, 0, 0),
            Style = ResolveStyle("SecondaryCapsuleButtonStyle"),
        };
        browseExeBtn.Click += (_, _) =>
        {
            var ofd = new OpenFileDialog
            {
                Title = "选择游戏主程序 (.exe)",
                Filter = "可执行程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
                InitialDirectory = Directory.Exists(req.InstallDir) ? req.InstallDir : string.Empty,
                CheckFileExists = true,
            };
            if (ofd.ShowDialog(dialog) == true)
            {
                string picked = ofd.FileName;
                if (Directory.Exists(req.InstallDir)
                    && picked.StartsWith(req.InstallDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    exeBox.Text = Path.GetRelativePath(req.InstallDir, picked).Replace('/', '\\');
                }
                else
                {
                    exeBox.Text = picked;
                }
            }
        };
        Grid.SetColumn(browseExeBtn, 1);
        exeRow.Children.Add(browseExeBtn);
        root.Children.Add(exeRow);

        if (req.CandidateExecutables.Count > 1)
        {
            var candidateRow = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            candidateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            candidateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var candidateHint = new TextBlock
            {
                Text = "快速切换目录内候选：",
                FontSize = TypeScale.Caption,
                Foreground = secondaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };
            Grid.SetColumn(candidateHint, 0);
            candidateRow.Children.Add(candidateHint);

            var candidateCombo = new ComboBox
            {
                Height = 28,
                FontFamily = monoFont,
                FontSize = TypeScale.Meta,
                ItemsSource = req.CandidateExecutables,
                SelectedItem = req.CandidateExecutables.FirstOrDefault(
                    c => string.Equals(c, req.ExecutableRelPath, StringComparison.OrdinalIgnoreCase)),
            };
            candidateCombo.SelectionChanged += (_, _) =>
            {
                if (candidateCombo.SelectedItem is string pickedRel && !string.IsNullOrWhiteSpace(pickedRel))
                {
                    exeBox.Text = pickedRel;
                }
            };
            Grid.SetColumn(candidateCombo, 1);
            candidateRow.Children.Add(candidateCombo);
            root.Children.Add(candidateRow);
        }

        // 3. Launch Arguments + Engine-Aware Quick Preset Chips
        root.Children.Add(CreateLabel("自定义启动参数（可选，如 -windowed -skipintro）"));
        TextBox argsBox = CreateInput(req.LaunchArguments, mono: true);
        root.Children.Add(argsBox);

        var quickArgsHeader = new TextBlock
        {
            Text = "常用启动参数（点击添加或移除）：",
            FontSize = TypeScale.Caption,
            Foreground = secondaryBrush,
            Margin = new Thickness(0, 6, 0, 4),
        };
        root.Children.Add(quickArgsHeader);

        var quickArgsWrap = new WrapPanel
        {
            Margin = new Thickness(0, 0, 0, 2),
        };
        root.Children.Add(quickArgsWrap);

        var quickArgChipButtons = new List<(Button Button, QuickLaunchArgumentPreset Preset)>();

        void UpdateQuickArgChipStates()
        {
            string currentArgs = argsBox.Text;
            foreach (var (chipBtn, preset) in quickArgChipButtons)
            {
                bool active = LaunchArgumentHelper.ContainsLaunchArgumentToken(currentArgs, preset.ArgumentToken);
                chipBtn.Background = active ? selectedPillBrush : subtleBgBrush;
                chipBtn.BorderBrush = active ? accentBrush : borderBrush;
                chipBtn.Foreground = active ? accentBrush : primaryBrush;
                chipBtn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }

        void RenderQuickArgPresets(GameEngineKind engineKind, IReadOnlyList<QuickLaunchArgumentPreset> presets)
        {
            quickArgsHeader.Text = engineKind == GameEngineKind.Unknown
                ? "常用启动参数（点击添加或移除）："
                : $"常用启动参数 · {LaunchArgumentHelper.GetEngineDisplayName(engineKind)}（点击添加或移除）：";

            quickArgsWrap.Children.Clear();
            quickArgChipButtons.Clear();

            foreach (QuickLaunchArgumentPreset preset in presets)
            {
                var chipBtn = new Button
                {
                    Content = $"{preset.DisplayLabel} ({preset.ArgumentToken})",
                    ToolTip = preset.Description,
                    Height = 28,
                    Padding = new Thickness(10, 0, 10, 0),
                    Margin = new Thickness(0, 0, 6, 6),
                    FontSize = TypeScale.Caption,
                    Cursor = Cursors.Hand,
                    Style = ResolveStyle("SecondaryCapsuleButtonStyle"),
                };
                chipBtn.Click += (_, _) =>
                {
                    argsBox.Text = LaunchArgumentHelper.ToggleLaunchArgumentToken(argsBox.Text, preset.ArgumentToken);
                    argsBox.CaretIndex = argsBox.Text.Length;
                    UpdateQuickArgChipStates();
                };
                quickArgChipButtons.Add((chipBtn, preset));
                quickArgsWrap.Children.Add(chipBtn);
            }

            UpdateQuickArgChipStates();
        }

        GameEngineKind initialEngine = LaunchArgumentHelper.DetectEngineKind(req.InstallDir);
        RenderQuickArgPresets(initialEngine, LaunchArgumentHelper.GetQuickLaunchPresets(initialEngine));

        // 3b. Game Language Section Card
        var languageCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = subtleBgBrush,
            BorderBrush = dividerBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 10, 0, 0),
        };
        var languageCardBody = new StackPanel();
        languageCard.Child = languageCardBody;

        var languageHeaderRow = new Grid();
        languageHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        languageHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var languageTitle = new TextBlock
        {
            Text = "游戏语言",
            FontSize = TypeScale.Body,
            FontWeight = FontWeights.SemiBold,
            Foreground = primaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(languageTitle, 0);
        languageHeaderRow.Children.Add(languageTitle);

        var languageCurrentBadge = new TextBlock
        {
            Text = "正在读取语言配置…",
            FontSize = TypeScale.Caption,
            FontWeight = FontWeights.SemiBold,
            Foreground = secondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(languageCurrentBadge, 1);
        languageHeaderRow.Children.Add(languageCurrentBadge);
        languageCardBody.Children.Add(languageHeaderRow);

        var languageSourceText = new TextBlock
        {
            FontSize = TypeScale.Caption,
            Foreground = secondaryBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        languageCardBody.Children.Add(languageSourceText);

        var languageTechnicalHost = new StackPanel { Margin = new Thickness(0, 2, 0, 0) };
        TechnicalDetail.SetOnly(languageTechnicalHost, true);
        var languageTechnicalText = new TextBlock
        {
            FontFamily = monoFont,
            FontSize = TypeScale.Meta,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        languageTechnicalHost.Children.Add(languageTechnicalText);
        languageCardBody.Children.Add(languageTechnicalHost);

        var languageBlockedBanner = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = infoBgBrush,
            BorderBrush = infoBorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        var languageBlockedText = new TextBlock
        {
            FontSize = TypeScale.Caption,
            LineHeight = 18,
            Foreground = primaryBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        languageBlockedBanner.Child = languageBlockedText;
        languageCardBody.Children.Add(languageBlockedBanner);

        var languageControlsPanel = new StackPanel
        {
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
        };

        const string CustomLanguageSentinel = "__custom__";
        var languageComboOptions = new List<NamedOption<string>>();
        foreach (GameLanguageOption opt in GameLanguageCatalog.StandardLanguages)
        {
            languageComboOptions.Add(new NamedOption<string>(opt.Code, opt.DisplayName));
        }

        languageComboOptions.Add(new NamedOption<string>(CustomLanguageSentinel, "自定义语言代码…"));

        var languagePickerRow = new Grid();
        languagePickerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        languagePickerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var languagePickerLabel = new TextBlock
        {
            Text = "目标语言：",
            FontSize = TypeScale.Caption,
            Foreground = secondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        Grid.SetColumn(languagePickerLabel, 0);
        languagePickerRow.Children.Add(languagePickerLabel);

        var languageCombo = new ComboBox
        {
            Height = 32,
            FontSize = TypeScale.Body,
            ItemsSource = languageComboOptions,
            DisplayMemberPath = nameof(NamedOption<string>.Label),
            SelectedValuePath = nameof(NamedOption<string>.Value),
            SelectedValue = "schinese",
        };
        Grid.SetColumn(languageCombo, 1);
        languagePickerRow.Children.Add(languageCombo);
        languageControlsPanel.Children.Add(languagePickerRow);

        var customLanguagePanel = new StackPanel
        {
            Margin = new Thickness(0, 6, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        var customLanguageBox = CreateInput(string.Empty, mono: true);
        customLanguageBox.ToolTip = "填写自定义语言代码，例如 italian、brazilian、polish";
        var customLanguageHint = new TextBlock
        {
            Text = "请输入目标语言代码（例如 italian、brazilian、polish）",
            FontSize = TypeScale.Caption,
            Foreground = mutedBrush,
            Margin = new Thickness(0, 3, 0, 0),
        };
        customLanguagePanel.Children.Add(customLanguageBox);
        customLanguagePanel.Children.Add(customLanguageHint);
        languageControlsPanel.Children.Add(customLanguagePanel);

        languageCombo.SelectionChanged += (_, _) =>
        {
            bool isCustom = string.Equals(languageCombo.SelectedValue as string, CustomLanguageSentinel, StringComparison.Ordinal);
            customLanguagePanel.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
        };

        var includeCompanionsCheckBox = new CheckBox
        {
            Content = "同步修改附属组件语言",
            IsChecked = false,
            FontSize = TypeScale.Caption,
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        languageControlsPanel.Children.Add(includeCompanionsCheckBox);

        languageCardBody.Children.Add(languageControlsPanel);

        var languageActionsWrap = new WrapPanel
        {
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
        };

        var applyLanguageBtn = new Button
        {
            Content = "应用语言",
            Height = 30,
            Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(0, 0, 8, 4),
            FontSize = TypeScale.Caption,
            Style = ResolveStyle("SecondaryCapsuleButtonStyle"),
            Visibility = Visibility.Collapsed,
        };
        var restoreLanguageBtn = new Button
        {
            Content = "还原原配置",
            Height = 30,
            Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(0, 0, 8, 4),
            FontSize = TypeScale.Caption,
            Style = ResolveStyle("SecondaryCapsuleButtonStyle"),
            Visibility = Visibility.Collapsed,
        };
        var gogLanguageSetupBtn = new Button
        {
            Content = "打开游戏自带语言工具",
            Height = 30,
            Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(0, 0, 8, 4),
            FontSize = TypeScale.Caption,
            Style = ResolveStyle("SecondaryCapsuleButtonStyle"),
            Visibility = Visibility.Collapsed,
        };

        languageActionsWrap.Children.Add(applyLanguageBtn);
        languageActionsWrap.Children.Add(restoreLanguageBtn);
        languageActionsWrap.Children.Add(gogLanguageSetupBtn);
        languageCardBody.Children.Add(languageActionsWrap);

        var languageFeedbackText = new TextBlock
        {
            FontSize = TypeScale.Caption,
            LineHeight = 18,
            Foreground = runningGreenBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        languageCardBody.Children.Add(languageFeedbackText);

        var languageFootnoteText = new TextBlock
        {
            Text = "说明：切换语言不会改变存档位置。若精简版游戏缺少对应语言包，或游戏仅在存档内保存语言，修改后可能不会生效。",
            FontSize = TypeScale.Caption,
            LineHeight = 18,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        };
        languageCardBody.Children.Add(languageFootnoteText);
        root.Children.Add(languageCard);

        CancellationTokenSource? languageActionCts = null;
        bool pendingFocusLanguageScroll = req.FocusLanguageSection;
        bool isLanguageBusy = false;
        GameLanguageInspectionResult? latestLanguageInspection = null;

        void UpdateLanguageButtonsEnabled()
        {
            GameLanguageInspectionResult? snap = latestLanguageInspection;
            bool canModify = !isLanguageBusy && snap is { CanModify: true };
            bool canRestore = !isLanguageBusy && snap is { CanRestore: true };
            bool canGogSetup = !isLanguageBusy && snap is { CanLaunchGogLanguageSetup: true };

            languageCombo.IsEnabled = canModify;
            customLanguageBox.IsEnabled = canModify;
            includeCompanionsCheckBox.IsEnabled = canModify;
            applyLanguageBtn.IsEnabled = canModify;
            restoreLanguageBtn.IsEnabled = canRestore;
            gogLanguageSetupBtn.IsEnabled = canGogSetup;
        }

        void ApplyLanguageInspectionToUi(GameLanguageInspectionResult snap)
        {
            latestLanguageInspection = snap;
            RenderQuickArgPresets(snap.DetectedEngine, snap.QuickLaunchPresets);

            if (snap.HasLanguageConfig && snap.PrimaryConfig is { } primary)
            {
                languageCurrentBadge.Text = !string.IsNullOrWhiteSpace(primary.CurrentLanguageDisplayName)
                    ? $"当前：{primary.CurrentLanguageDisplayName}"
                    : "当前：默认（未指定）";
                languageCurrentBadge.Foreground = !string.IsNullOrWhiteSpace(primary.CurrentLanguageDisplayName)
                    ? accentBrush
                    : secondaryBrush;

                languageSourceText.Text = $"配置来源：{primary.SourceDisplayName}";
                languageSourceText.Visibility = Visibility.Visible;

                string companionTech = snap.CompanionConfigs.Count > 0
                    ? $" (+{snap.CompanionConfigs.Count} companion: {string.Join(", ", snap.CompanionConfigs.Select(c => c.RelativePath))})"
                    : string.Empty;
                languageTechnicalText.Text = $"{primary.SourceTechnicalName} · {primary.RelativePath}{companionTech}";
                languageTechnicalText.Visibility = Visibility.Visible;

                if (!snap.IsReadOnlySteamOfficial)
                {
                    languageControlsPanel.Visibility = Visibility.Visible;
                    applyLanguageBtn.Visibility = Visibility.Visible;
                    restoreLanguageBtn.Visibility = Visibility.Visible;

                    if (!string.IsNullOrWhiteSpace(primary.CurrentLanguageCode))
                    {
                        bool inStandard = GameLanguageCatalog.StandardLanguages.Any(
                            o => string.Equals(o.Code, primary.CurrentLanguageCode, StringComparison.OrdinalIgnoreCase));
                        if (inStandard)
                        {
                            languageCombo.SelectedValue = GameLanguageCatalog.StandardLanguages
                                .First(o => string.Equals(o.Code, primary.CurrentLanguageCode, StringComparison.OrdinalIgnoreCase))
                                .Code;
                            customLanguagePanel.Visibility = Visibility.Collapsed;
                        }
                        else
                        {
                            languageCombo.SelectedValue = CustomLanguageSentinel;
                            customLanguageBox.Text = primary.CurrentLanguageCode;
                            customLanguagePanel.Visibility = Visibility.Visible;
                        }
                    }

                    if (snap.HasCompanionConfigs)
                    {
                        var companionLabels = snap.CompanionConfigs
                            .Select(c => c.CompanionLabel)
                            .Where(l => !string.IsNullOrWhiteSpace(l))
                            .Distinct(StringComparer.Ordinal)
                            .ToList();
                        includeCompanionsCheckBox.Content = companionLabels.Count > 0
                            ? string.Create(
                                CultureInfo.InvariantCulture,
                                $"同步修改附属组件语言（{string.Join("、", companionLabels)}，共 {snap.CompanionConfigs.Count} 处）")
                            : string.Create(
                                CultureInfo.InvariantCulture,
                                $"同步修改附属组件语言（共 {snap.CompanionConfigs.Count} 处）");
                        includeCompanionsCheckBox.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        includeCompanionsCheckBox.IsChecked = false;
                        includeCompanionsCheckBox.Visibility = Visibility.Collapsed;
                    }
                }
                else
                {
                    languageControlsPanel.Visibility = Visibility.Collapsed;
                    applyLanguageBtn.Visibility = Visibility.Collapsed;
                    restoreLanguageBtn.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                languageCurrentBadge.Text = snap.IsReadOnlySteamOfficial
                    ? "由 Steam 客户端管理"
                    : "未找到语言配置";
                languageCurrentBadge.Foreground = secondaryBrush;

                languageSourceText.Text = snap.HasGogLanguageSetup
                    ? "检测到游戏自带语言设置工具，可直接打开切换。"
                    : "当前游戏目录内未找到可自动修改的语言配置，可尝试使用上方启动参数或在游戏内设置中调整。";
                languageSourceText.Visibility = Visibility.Visible;
                languageTechnicalText.Visibility = Visibility.Collapsed;
                languageControlsPanel.Visibility = Visibility.Collapsed;
                applyLanguageBtn.Visibility = Visibility.Collapsed;
                restoreLanguageBtn.Visibility = Visibility.Collapsed;
            }

            gogLanguageSetupBtn.Visibility = snap.HasGogLanguageSetup ? Visibility.Visible : Visibility.Collapsed;
            languageActionsWrap.Visibility =
                applyLanguageBtn.Visibility == Visibility.Visible
                || restoreLanguageBtn.Visibility == Visibility.Visible
                || gogLanguageSetupBtn.Visibility == Visibility.Visible
                    ? Visibility.Visible
                    : Visibility.Collapsed;

            if (!string.IsNullOrWhiteSpace(snap.ModifyBlockedReason) && (!snap.CanModify || snap.IsReadOnlySteamOfficial))
            {
                languageBlockedText.Text = snap.ModifyBlockedReason;
                if (snap.IsReadOnlySteamOfficial)
                {
                    languageBlockedBanner.Background = infoBgBrush;
                    languageBlockedBanner.BorderBrush = infoBorderBrush;
                    languageBlockedText.Foreground = primaryBrush;
                }
                else if (req.AntiCheatTier != AntiCheatTier.Tier0)
                {
                    languageBlockedBanner.Background = dangerBgBrush;
                    languageBlockedBanner.BorderBrush = dangerBorderBrush;
                    languageBlockedText.Foreground = dangerBrush;
                }
                else
                {
                    languageBlockedBanner.Background = warningBgBrush;
                    languageBlockedBanner.BorderBrush = warningBorderBrush;
                    languageBlockedText.Foreground = primaryBrush;
                }

                languageBlockedBanner.Visibility = Visibility.Visible;
            }
            else
            {
                languageBlockedBanner.Visibility = Visibility.Collapsed;
            }

            UpdateLanguageButtonsEnabled();
        }

        async Task RefreshGameLanguageAsync()
        {
            languageActionCts?.Cancel();
            languageActionCts?.Dispose();
            var cts = new CancellationTokenSource();
            languageActionCts = cts;
            CancellationToken ct = cts.Token;

            Func<CancellationToken, Task<GameLanguageInspectionResult>> inspector =
                req.InspectGameLanguageAsync ?? (token => _viewModel.GameLanguageService.InspectAsync(req.GameId, token));

            try
            {
                GameLanguageInspectionResult snap = await Task.Run(() => inspector(ct), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                await dialog.Dispatcher.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested && dialog.IsVisible)
                    {
                        ApplyLanguageInspectionToUi(snap);
                        if (pendingFocusLanguageScroll)
                        {
                            pendingFocusLanguageScroll = false;
                            _ = dialog.Dispatcher.InvokeAsync(
                                () =>
                                {
                                    if (dialog.IsVisible)
                                    {
                                        languageCard.BringIntoView();
                                    }
                                },
                                DispatcherPriority.Loaded);
                        }
                    }
                });
            }
            catch (OperationCanceledException)
            {
                // Dialog closed or superseded.
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    await dialog.Dispatcher.InvokeAsync(() =>
                    {
                        if (!ct.IsCancellationRequested && dialog.IsVisible)
                        {
                            languageCurrentBadge.Text = "读取失败";
                            languageCurrentBadge.Foreground = dangerBrush;
                            languageFeedbackText.Text = $"读取游戏语言配置失败：{ex.Message}";
                            languageFeedbackText.Foreground = dangerBrush;
                            languageFeedbackText.Visibility = Visibility.Visible;
                        }
                    });
                }
            }
        }

        applyLanguageBtn.Click += async (_, _) =>
        {
            if (isLanguageBusy)
            {
                return;
            }

            string? chosenCode = languageCombo.SelectedValue as string;
            if (string.Equals(chosenCode, CustomLanguageSentinel, StringComparison.Ordinal))
            {
                chosenCode = customLanguageBox.Text.Trim();
            }

            if (string.IsNullOrWhiteSpace(chosenCode))
            {
                languageFeedbackText.Text = "请先选择或输入目标语言代码。";
                languageFeedbackText.Foreground = dangerBrush;
                languageFeedbackText.Visibility = Visibility.Visible;
                return;
            }

            bool includeCompanions = includeCompanionsCheckBox.Visibility == Visibility.Visible
                                     && includeCompanionsCheckBox.IsChecked == true;
            isLanguageBusy = true;
            UpdateLanguageButtonsEnabled();
            languageFeedbackText.Visibility = Visibility.Collapsed;

            Func<string, bool, CancellationToken, Task<GameLanguageSwitchResult>> switcher =
                req.SwitchGameLanguageAsync
                ?? ((code, comp, token) => _viewModel.GameLanguageService.SwitchLanguageAsync(req.GameId, code, comp, token));

            try
            {
                GameLanguageSwitchResult res = await Task.Run(() => switcher(chosenCode, includeCompanions, CancellationToken.None)).ConfigureAwait(true);
                if (!dialog.IsVisible)
                {
                    return;
                }

                string feedback = res.Message;
                if (res.Warnings.Count > 0)
                {
                    feedback += "\n提示：" + string.Join(" ", res.Warnings);
                }

                languageFeedbackText.Text = feedback;
                languageFeedbackText.Foreground = res.Succeeded
                    ? (res.Warnings.Count > 0 ? warningAmberBrush : runningGreenBrush)
                    : dangerBrush;
                languageFeedbackText.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                if (dialog.IsVisible)
                {
                    languageFeedbackText.Text = $"切换语言失败：{ex.Message}";
                    languageFeedbackText.Foreground = dangerBrush;
                    languageFeedbackText.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                isLanguageBusy = false;
                if (dialog.IsVisible)
                {
                    await RefreshGameLanguageAsync().ConfigureAwait(true);
                }
            }
        };

        restoreLanguageBtn.Click += async (_, _) =>
        {
            if (isLanguageBusy)
            {
                return;
            }

            isLanguageBusy = true;
            UpdateLanguageButtonsEnabled();
            languageFeedbackText.Visibility = Visibility.Collapsed;

            Func<bool, CancellationToken, Task<GameLanguageRestoreResult>> restorer =
                req.RestoreGameLanguageAsync
                ?? ((comp, token) => _viewModel.GameLanguageService.RestoreOriginalAsync(req.GameId, comp, token));

            try
            {
                GameLanguageRestoreResult res = await Task.Run(() => restorer(true, CancellationToken.None)).ConfigureAwait(true);
                if (!dialog.IsVisible)
                {
                    return;
                }

                languageFeedbackText.Text = res.Message;
                languageFeedbackText.Foreground = res.Succeeded ? runningGreenBrush : dangerBrush;
                languageFeedbackText.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                if (dialog.IsVisible)
                {
                    languageFeedbackText.Text = $"还原原配置失败：{ex.Message}";
                    languageFeedbackText.Foreground = dangerBrush;
                    languageFeedbackText.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                isLanguageBusy = false;
                if (dialog.IsVisible)
                {
                    await RefreshGameLanguageAsync().ConfigureAwait(true);
                }
            }
        };

        gogLanguageSetupBtn.Click += async (_, _) =>
        {
            if (isLanguageBusy)
            {
                return;
            }

            isLanguageBusy = true;
            UpdateLanguageButtonsEnabled();
            languageFeedbackText.Visibility = Visibility.Collapsed;

            Func<CancellationToken, Task<GameLanguageSwitchResult>> launcher =
                req.LaunchGogLanguageSetupAsync
                ?? (token => _viewModel.GameLanguageService.LaunchGogLanguageSetupAsync(req.GameId, token));

            try
            {
                GameLanguageSwitchResult res = await Task.Run(() => launcher(CancellationToken.None)).ConfigureAwait(true);
                if (!dialog.IsVisible)
                {
                    return;
                }

                languageFeedbackText.Text = res.Message;
                languageFeedbackText.Foreground = res.Succeeded ? runningGreenBrush : dangerBrush;
                languageFeedbackText.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                if (dialog.IsVisible)
                {
                    languageFeedbackText.Text = $"打开游戏自带语言工具失败：{ex.Message}";
                    languageFeedbackText.Foreground = dangerBrush;
                    languageFeedbackText.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                isLanguageBusy = false;
                if (dialog.IsVisible)
                {
                    UpdateLanguageButtonsEnabled();
                }
            }
        };

        // 4. Steam AppID & GOG Game ID
        var idsGrid = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        idsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        idsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        idsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var steamPanel = new StackPanel();
        steamPanel.Children.Add(CreateLabel("Steam AppID（用于匹配成就与封面）", topMargin: 0));
        TextBox steamIdBox = CreateInput(
            req.SteamAppId.HasValue ? req.SteamAppId.Value.ToString(CultureInfo.InvariantCulture) : string.Empty,
            mono: true);
        steamPanel.Children.Add(steamIdBox);
        Grid.SetColumn(steamPanel, 0);
        idsGrid.Children.Add(steamPanel);

        var gogPanel = new StackPanel();
        gogPanel.Children.Add(CreateLabel("GOG Game ID（可选）", topMargin: 0));
        TextBox gogIdBox = CreateInput(req.GogGameId ?? string.Empty, mono: true);
        gogPanel.Children.Add(gogIdBox);
        Grid.SetColumn(gogPanel, 2);
        idsGrid.Children.Add(gogPanel);
        root.Children.Add(idsGrid);

        // 4b. Per-Game Launch Mode (Direct vs Launch via Steam / Steam Input)
        bool isOfficialSteamInitial = GameSteamLaunchSettings.IsOfficialSteamLaunchTarget(req.PlatformSource, req.SteamAppId);
        GameSteamLaunchSettings initialSteamSettings = req.SteamLaunchSettings
            ?? GameSteamLaunchSettings.CreateDefaultFor(req.PlatformSource, req.SteamAppId);
        root.Children.Add(CreateLabel("启动方式"));

        NamedOption<GameLaunchMode>[] launchModeOptions = isOfficialSteamInitial
            ?
            [
                new NamedOption<GameLaunchMode>(GameLaunchMode.Steam, "通过 Steam 启动（默认）"),
                new NamedOption<GameLaunchMode>(GameLaunchMode.Direct, "直接启动"),
            ]
            :
            [
                new NamedOption<GameLaunchMode>(GameLaunchMode.Direct, "直接启动（默认）"),
                new NamedOption<GameLaunchMode>(GameLaunchMode.Steam, "通过 Steam 启动（Steam Input 手柄映射）"),
            ];

        var launchModeCombo = new ComboBox
        {
            Height = 34,
            ItemsSource = launchModeOptions,
            DisplayMemberPath = nameof(NamedOption<GameLaunchMode>.Label),
            SelectedValuePath = nameof(NamedOption<GameLaunchMode>.Value),
            SelectedValue = initialSteamSettings.LaunchMode,
        };
        root.Children.Add(launchModeCombo);

        var steamContextPanel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        root.Children.Add(steamContextPanel);

        var tierBlockedBanner = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = dangerBgBrush,
            BorderBrush = dangerBorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 8, 11, 8),
            Visibility = Visibility.Collapsed,
        };
        var tierBlockedText = new TextBlock
        {
            FontSize = TypeScale.Caption,
            LineHeight = 18,
            Foreground = dangerBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        tierBlockedBanner.Child = tierBlockedText;
        steamContextPanel.Children.Add(tierBlockedBanner);

        var officialSteamBanner = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = infoBgBrush,
            BorderBrush = infoBorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 8, 11, 8),
            Visibility = Visibility.Collapsed,
        };
        var officialSteamText = new TextBlock
        {
            FontSize = TypeScale.Caption,
            LineHeight = 18,
            Foreground = primaryBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        officialSteamBanner.Child = officialSteamText;
        steamContextPanel.Children.Add(officialSteamBanner);

        var nonSteamOptionsPanel = new StackPanel
        {
            Visibility = Visibility.Collapsed,
        };

        var useAppIdNameCheckBox = new CheckBox
        {
            Content = "使用 Steam AppID 作为快捷方式名（解锁 Steam 社区手柄布局）",
            IsChecked = initialSteamSettings.UseSteamAppIdAsShortcutName,
            FontSize = TypeScale.Caption,
            Margin = new Thickness(0, 2, 0, 0),
        };
        nonSteamOptionsPanel.Children.Add(useAppIdNameCheckBox);

        var missingAppIdHintText = new TextBlock
        {
            Text = "提示：请先在上方填写正整数 Steam AppID 后方可启用社区手柄布局匹配。",
            FontSize = TypeScale.Caption,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(23, 3, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        nonSteamOptionsPanel.Children.Add(missingAppIdHintText);
        steamContextPanel.Children.Add(nonSteamOptionsPanel);

        var steamLiveStatusBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = subtleBgBrush,
            BorderBrush = dividerBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 8, 11, 8),
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        var steamLiveStatusText = new TextBlock
        {
            FontSize = TypeScale.Caption,
            LineHeight = 18,
            Foreground = secondaryBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        steamLiveStatusBorder.Child = steamLiveStatusText;
        steamContextPanel.Children.Add(steamLiveStatusBorder);

        var steamWarningsBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = warningBgBrush,
            BorderBrush = warningBorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 8, 11, 8),
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        var steamWarningsPanel = new StackPanel();
        steamWarningsBorder.Child = steamWarningsPanel;
        steamContextPanel.Children.Add(steamWarningsBorder);

        CancellationTokenSource? steamPreviewCts = null;

        int? TryParseCurrentSteamAppId()
        {
            string raw = steamIdBox.Text.Trim();
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sid) && sid > 0
                ? sid
                : null;
        }

        GameLaunchMode GetSelectedLaunchMode() =>
            launchModeCombo.SelectedValue is GameLaunchMode m
                ? m
                : GameSteamLaunchSettings.GetDefaultLaunchMode(req.PlatformSource, TryParseCurrentSteamAppId());

        void RefreshSteamLaunchSection(bool debounce = false)
        {
            steamPreviewCts?.Cancel();
            steamPreviewCts?.Dispose();
            steamPreviewCts = null;

            int? parsedAppId = TryParseCurrentSteamAppId();
            bool isOfficialSteam = GameSteamLaunchSettings.IsOfficialSteamLaunchTarget(req.PlatformSource, parsedAppId);
            bool isNonSteamTier23 = !isOfficialSteam && req.AntiCheatTier >= AntiCheatTier.Tier2;
            GameLaunchMode selectedMode = GetSelectedLaunchMode();

            if (isNonSteamTier23)
            {
                if (selectedMode == GameLaunchMode.Direct)
                {
                    launchModeCombo.IsEnabled = false;
                }
                else
                {
                    launchModeCombo.IsEnabled = true;
                }

                tierBlockedText.Text =
                    $"反作弊覆盖层隔离边界：当前游戏为非 Steam 来源且静态反作弊等级为 {req.AntiCheatTier}，"
                    + "为防止 Steam 覆盖层注入与内核反作弊冲突，已禁止保存「通过 Steam 启动」（仅正版 Steam 本地库游戏支持通过 Steam 启动）。";
                tierBlockedBanner.Visibility = Visibility.Visible;
                officialSteamBanner.Visibility = Visibility.Collapsed;
                nonSteamOptionsPanel.Visibility = Visibility.Collapsed;
                steamLiveStatusBorder.Visibility = Visibility.Collapsed;
                steamWarningsBorder.Visibility = Visibility.Collapsed;
                return;
            }

            launchModeCombo.IsEnabled = true;
            tierBlockedBanner.Visibility = Visibility.Collapsed;

            if (selectedMode != GameLaunchMode.Steam)
            {
                officialSteamBanner.Visibility = Visibility.Collapsed;
                nonSteamOptionsPanel.Visibility = Visibility.Collapsed;
                steamLiveStatusBorder.Visibility = Visibility.Collapsed;
                steamWarningsBorder.Visibility = Visibility.Collapsed;
                return;
            }

            if (isOfficialSteam)
            {
                string customArgsNote = !string.IsNullOrWhiteSpace(argsBox.Text)
                    ? "\n提示：通过 Steam 启动时将使用 Steam 客户端内设置的启动选项；上方填写的启动参数仅在「直接启动」时生效。"
                    : string.Empty;
                string tierNote = req.AntiCheatTier >= AntiCheatTier.Tier2
                    ? "\n安全保护：该游戏带有反作弊，通过 Steam 启动会自动清理修改器并在退出后等待 15 秒再解锁修改器功能。"
                    : string.Empty;
                officialSteamText.Text =
                    "Steam 游戏默认通过本机 Steam 客户端启动，完整支持手柄映射、云存档、Steam 覆盖层与 Steam 成就，不会修改非 Steam 快捷方式或重启 Steam。"
                    + customArgsNote
                    + tierNote;
                officialSteamBanner.Visibility = Visibility.Visible;
                nonSteamOptionsPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                officialSteamBanner.Visibility = Visibility.Collapsed;
                nonSteamOptionsPanel.Visibility = Visibility.Visible;
                bool hasAppId = parsedAppId is > 0;
                useAppIdNameCheckBox.IsEnabled = hasAppId;
                if (!hasAppId && useAppIdNameCheckBox.IsChecked == true)
                {
                    useAppIdNameCheckBox.IsChecked = false;
                }

                missingAppIdHintText.Visibility = hasAppId ? Visibility.Collapsed : Visibility.Visible;
            }

            steamLiveStatusBorder.Visibility = Visibility.Visible;
            steamLiveStatusText.Foreground = secondaryBrush;
            steamLiveStatusText.Text = "正在检测 Steam 快捷方式状态与兼容性…";
            steamWarningsBorder.Visibility = Visibility.Collapsed;

            var cts = new CancellationTokenSource();
            steamPreviewCts = cts;
            CancellationToken ct = cts.Token;

            string draftTitle = string.IsNullOrWhiteSpace(titleBox.Text) ? req.Title : titleBox.Text.Trim();
            string draftExe = string.IsNullOrWhiteSpace(exeBox.Text) ? req.ExecutableRelPath : exeBox.Text.Trim();
            string draftArgs = argsBox.Text.Trim();

            var draftGame = new GameRecord
            {
                GameId = req.GameId,
                Title = draftTitle,
                InstallDir = req.InstallDir,
                ExecutableRelPath = draftExe,
                LaunchArguments = draftArgs,
                PlatformSource = req.PlatformSource,
                AntiCheatTier = req.AntiCheatTier,
                AchievementCaptureMode = req.AchievementCaptureMode,
                SteamAppId = parsedAppId,
                GogGameId = gogIdBox.Text.Trim(),
            };

            var draftSettings = initialSteamSettings with
            {
                LaunchMode = GameLaunchMode.Steam,
                UseSteamAppIdAsShortcutName = useAppIdNameCheckBox.IsChecked == true && parsedAppId is > 0 && !isOfficialSteam,
            };

            _ = Task.Run(async () =>
            {
                try
                {
                    if (debounce)
                    {
                        await Task.Delay(150, ct).ConfigureAwait(false);
                    }

                    string? steamOverride = _viewModel.Settings.AppliedSteamInstallDirectoryOverride;
                    uint? preferredAccountId = _viewModel.Settings.SelectedSteamTargetAccountId;

                    SteamLaunchPreparationResult prep = req.PreviewSteamLaunchAsync is not null
                        ? await req.PreviewSteamLaunchAsync(draftGame, draftSettings, ct).ConfigureAwait(false)
                        : await _steamShortcutService.PrepareLaunchAsync(
                            draftGame,
                            draftSettings,
                            steamOverride,
                            preferredAccountId,
                            ct).ConfigureAwait(false);

                    string? targetAccountLabel = null;
                    if (prep.TargetAccountId is > 0)
                    {
                        SteamClientDiscoveryResult discovery = _steamClientLocator.Discover(steamOverride, preferredAccountId);
                        targetAccountLabel = discovery.Accounts
                            .FirstOrDefault(a => a.AccountId == prep.TargetAccountId.Value)
                            ?.DisplayLabel;
                    }

                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    await dialog.Dispatcher.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || !dialog.IsVisible)
                        {
                            return;
                        }

                        string accountSuffix = !string.IsNullOrWhiteSpace(targetAccountLabel)
                            ? $" · 账号：{targetAccountLabel}"
                            : string.Empty;

                        switch (prep.Status)
                        {
                            case SteamLaunchPreparationStatus.ReadyOfficialSteam:
                                steamLiveStatusText.Foreground = runningGreenBrush;
                                steamLiveStatusText.Text = "Steam 客户端已就绪 · 点击启动将直接通过 Steam 打开游戏";
                                break;
                            case SteamLaunchPreparationStatus.ReadyNonSteamShortcut:
                                steamLiveStatusText.Foreground = runningGreenBrush;
                                steamLiveStatusText.Text = !string.IsNullOrWhiteSpace(prep.ShortcutAppName)
                                    ? $"已同步至 Steam 快捷方式（名称：{prep.ShortcutAppName}{accountSuffix}）· 启动时无需重启 Steam"
                                    : $"已同步至 Steam 快捷方式{accountSuffix} · 启动时无需重启 Steam";
                                break;
                            case SteamLaunchPreparationStatus.NeedsShortcutWriteSteamClosed:
                                steamLiveStatusText.Foreground = accentBrush;
                                steamLiveStatusText.Text = $"首次启动将自动登记至 Steam 快捷方式{accountSuffix}（当前 Steam 未运行，无需重启）";
                                break;
                            case SteamLaunchPreparationStatus.NeedsSteamRestartToSync:
                                steamLiveStatusText.Foreground = warningAmberBrush;
                                steamLiveStatusText.Text = initialSteamSettings.RegisteredShortcutAppId is { } registeredAppId && registeredAppId != 0
                                    ? $"检测到快捷方式配置有更新{accountSuffix}；若 Steam 运行中，下次启动前会先询问是否优雅重启以同步"
                                    : $"首次启动将自动登记{accountSuffix}，若 Steam 运行中会先询问是否优雅重启";
                                break;
                            default:
                                steamLiveStatusText.Foreground = dangerBrush;
                                steamLiveStatusText.Text = prep.ErrorMessage ?? "当前无法通过 Steam 启动，请检查 Steam 客户端配置。";
                                break;
                        }

                        steamWarningsPanel.Children.Clear();
                        if (prep.Warnings.Count > 0)
                        {
                            steamWarningsPanel.Children.Add(new TextBlock
                            {
                                Text = "兼容性提示（不阻塞启动）：",
                                FontSize = TypeScale.Caption,
                                FontWeight = FontWeights.SemiBold,
                                Foreground = warningAmberBrush,
                                Margin = new Thickness(0, 0, 0, 4),
                            });

                            foreach (SteamLaunchWarning warning in prep.Warnings)
                            {
                                steamWarningsPanel.Children.Add(new TextBlock
                                {
                                    Text = $"• {warning.Message}",
                                    FontSize = TypeScale.Caption,
                                    LineHeight = 17,
                                    Foreground = primaryBrush,
                                    TextWrapping = TextWrapping.Wrap,
                                    Margin = new Thickness(0, 2, 0, 0),
                                });
                            }

                            steamWarningsBorder.Visibility = Visibility.Visible;
                        }
                        else
                        {
                            steamWarningsBorder.Visibility = Visibility.Collapsed;
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                    // Superseded by newer input or dialog closed.
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _ = dialog.Dispatcher.InvokeAsync(() =>
                        {
                            if (!ct.IsCancellationRequested && dialog.IsVisible)
                            {
                                steamLiveStatusText.Foreground = dangerBrush;
                                steamLiveStatusText.Text = $"检测 Steam 快捷方式状态失败：{ex.Message}";
                            }
                        });
                    }
                }
            }, ct);
        }

        launchModeCombo.SelectionChanged += (_, _) => RefreshSteamLaunchSection();
        useAppIdNameCheckBox.Checked += (_, _) => RefreshSteamLaunchSection();
        useAppIdNameCheckBox.Unchecked += (_, _) => RefreshSteamLaunchSection();
        steamIdBox.TextChanged += (_, _) => RefreshSteamLaunchSection(debounce: true);
        titleBox.TextChanged += (_, _) =>
        {
            if (GetSelectedLaunchMode() == GameLaunchMode.Steam)
            {
                RefreshSteamLaunchSection(debounce: true);
            }
        };
        exeBox.TextChanged += (_, _) =>
        {
            if (GetSelectedLaunchMode() == GameLaunchMode.Steam)
            {
                RefreshSteamLaunchSection(debounce: true);
            }
        };
        argsBox.TextChanged += (_, _) =>
        {
            UpdateQuickArgChipStates();
            if (GetSelectedLaunchMode() == GameLaunchMode.Steam)
            {
                RefreshSteamLaunchSection(debounce: true);
            }
        };

        dialog.Loaded += (_, _) =>
        {
            RefreshSteamLaunchSection();
            _ = RefreshGameLanguageAsync();
            if (req.FocusLanguageSection)
            {
                languageCard.BorderBrush = accentBrush;
                _ = dialog.Dispatcher.InvokeAsync(
                    () =>
                    {
                        if (dialog.IsVisible)
                        {
                            languageCard.BringIntoView();
                        }
                    },
                    DispatcherPriority.Loaded);
            }
        };
        dialog.Closed += (_, _) =>
        {
            steamPreviewCts?.Cancel();
            steamPreviewCts?.Dispose();
            steamPreviewCts = null;

            languageActionCts?.Cancel();
            languageActionCts?.Dispose();
            languageActionCts = null;
        };

        // 5. Custom Cover Image & Icon Image
        Grid CreateImagePickerRow(string initialPath, out TextBox box)
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBox tb = CreateInput(initialPath, mono: true);
            Grid.SetColumn(tb, 0);
            g.Children.Add(tb);

            var browseBtn = new Button
            {
                Content = "浏览",
                Height = 32,
                Padding = new Thickness(12, 0, 12, 0),
                Margin = new Thickness(8, 0, 0, 0),
                Style = ResolveStyle("SecondaryCapsuleButtonStyle"),
            };
            browseBtn.Click += (_, _) =>
            {
                var ofd = new OpenFileDialog
                {
                    Title = "选择本地图片",
                    Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.ico;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.ico;*.bmp|所有文件 (*.*)|*.*",
                    CheckFileExists = true,
                };
                if (ofd.ShowDialog(dialog) == true)
                {
                    tb.Text = ofd.FileName;
                }
            };
            Grid.SetColumn(browseBtn, 1);
            g.Children.Add(browseBtn);

            var clearBtn = new Button
            {
                Content = "清空",
                Height = 32,
                Padding = new Thickness(10, 0, 10, 0),
                Margin = new Thickness(6, 0, 0, 0),
                Style = ResolveStyle("SecondaryCapsuleButtonStyle"),
            };
            clearBtn.Click += (_, _) => tb.Text = string.Empty;
            Grid.SetColumn(clearBtn, 2);
            g.Children.Add(clearBtn);

            box = tb;
            return g;
        }

        root.Children.Add(CreateLabel("自定义本地封面图（可选）"));
        root.Children.Add(CreateImagePickerRow(req.CoverImagePath ?? string.Empty, out TextBox coverBox));

        root.Children.Add(CreateLabel("自定义本地图标（可选）"));
        root.Children.Add(CreateImagePickerRow(req.IconPath ?? string.Empty, out TextBox iconBox));

        // 6. Install Directory (read-only + Open Folder)
        root.Children.Add(CreateLabel("安装目录"));
        var dirRow = new Grid();
        dirRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dirRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dirText = new TextBlock
        {
            Text = req.InstallDir,
            FontFamily = monoFont,
            FontSize = TypeScale.Meta,
            Foreground = secondaryBrush,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };
        Grid.SetColumn(dirText, 0);
        dirRow.Children.Add(dirText);

        var openDirBtn = new Button
        {
            Content = "打开目录",
            Height = 28,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = TypeScale.Caption,
            Style = ResolveStyle("SecondaryCapsuleButtonStyle"),
        };
        openDirBtn.Click += (_, _) =>
        {
            if (Directory.Exists(req.InstallDir))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{req.InstallDir}\"",
                        UseShellExecute = true,
                    });
                }
                catch
                {
                    // Ignore shell open error.
                }
            }
        };
        Grid.SetColumn(openDirBtn, 1);
        dirRow.Children.Add(openDirBtn);
        root.Children.Add(dirRow);

        var footerContainer = new StackPanel();
        var validationText = new TextBlock
        {
            FontSize = TypeScale.Caption,
            Foreground = dangerBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        footerContainer.Children.Add(validationText);

        GamePropertiesEditResult? result = null;
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };

        var cancelBtn = new Button
        {
            Content = "取消",
            IsCancel = true,
            Margin = new Thickness(0, 0, 10, 0),
            Style = ResolveStyle("SecondaryCapsuleButtonStyle"),
        };
        cancelBtn.Click += (_, _) =>
        {
            dialog.DialogResult = false;
            dialog.Close();
        };

        var saveBtn = new Button
        {
            Content = "保存设置",
            IsDefault = true,
            Style = ResolveStyle("PrimaryCapsuleButtonStyle"),
        };
        saveBtn.Click += (_, _) =>
        {
            string titleVal = titleBox.Text.Trim();
            string exeVal = exeBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(titleVal))
            {
                validationText.Text = "请输入有效的游戏标题。";
                validationText.Visibility = Visibility.Visible;
                return;
            }

            if (string.IsNullOrWhiteSpace(exeVal))
            {
                validationText.Text = "请指定游戏主程序 .exe 路径。";
                validationText.Visibility = Visibility.Visible;
                return;
            }

            int? parsedSteamId = null;
            string rawSteamId = steamIdBox.Text.Trim();
            if (!string.IsNullOrEmpty(rawSteamId))
            {
                if (!int.TryParse(rawSteamId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sid) || sid <= 0)
                {
                    validationText.Text = "Steam AppID 必须为正整数（留空则清除）。";
                    validationText.Visibility = Visibility.Visible;
                    return;
                }

                parsedSteamId = sid;
            }

            GameLaunchMode chosenMode = GetSelectedLaunchMode();
            bool isOfficialSteam = GameSteamLaunchSettings.IsOfficialSteamLaunchTarget(req.PlatformSource, parsedSteamId);
            if (chosenMode == GameLaunchMode.Steam && !isOfficialSteam && req.AntiCheatTier >= AntiCheatTier.Tier2)
            {
                validationText.Text = "非 Steam 来源的反作弊游戏不能启用「通过 Steam 启动」，请改回「直接启动」。";
                validationText.Visibility = Visibility.Visible;
                return;
            }

            bool useAppIdName = chosenMode == GameLaunchMode.Steam
                                && !isOfficialSteam
                                && parsedSteamId is > 0
                                && useAppIdNameCheckBox.IsChecked == true;

            result = new GamePropertiesEditResult(
                Title: titleVal,
                ExecutableRelPath: exeVal,
                LaunchArguments: argsBox.Text.Trim(),
                SteamAppId: parsedSteamId,
                GogGameId: gogIdBox.Text.Trim(),
                CoverImagePath: coverBox.Text.Trim(),
                IconPath: iconBox.Text.Trim(),
                LaunchMode: chosenMode,
                UseSteamAppIdAsShortcutName: useAppIdName);
            dialog.DialogResult = true;
            dialog.Close();
        };

        footer.Children.Add(cancelBtn);
        footer.Children.Add(saveBtn);
        footerContainer.Children.Add(footer);
        Grid.SetRow(footerContainer, 2);
        outerGrid.Children.Add(footerContainer);

        dialog.Content = outerGrid;
        return dialog.ShowDialog() == true ? result : null;
    }

    // -------------------------------------------------------------------------
    // Benign Monitor Geometry Win32 Interop (Display Work Area Validation Only)
    // -------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo
    {
        public int CbSize;
        public NativeRect RcMonitor;
        public NativeRect RcWork;
        public uint DwFlags;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromRect(ref NativeRect lprc, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref NativeMonitorInfo lpmi);
}
