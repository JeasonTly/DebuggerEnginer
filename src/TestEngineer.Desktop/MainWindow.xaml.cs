using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TestEngineer.Core.Settings;
using TestEngineer.Desktop.Services;
using TestEngineer.Desktop.ViewModels;
using TestEngineer.Mirror;

namespace TestEngineer.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly IMirrorSession _mirror;

    /// <summary>投屏栏处于用户偏好宽度时的主窗口宽度；横屏加宽时在此基础上向右扩展。</summary>
    private double _windowWidthAtPreferredMirror;
    private WindowState _windowStateBeforeFullscreen = WindowState.Normal;
    private double _widthBeforeFullscreen;
    private double _heightBeforeFullscreen;
    private double _leftBeforeFullscreen;
    private double _topBeforeFullscreen;
    private DispatcherTimer? _resizeSettledTimer;
    private DispatcherTimer? _mirrorRestartTimer;
    private WindowState _lastWindowState = WindowState.Normal;
    private bool _restartMirrorWhenShown;
    private bool _mirrorReloading;
    private bool _restartInProgress;
    private bool _splitterDragging;
    private bool _applyingLayout;
    private double _mirrorShare = double.NaN;
    private int _lastAppliedStageW;
    private int _lastAppliedStageH;
    private Task? _mirrorPauseTask;

    public MainWindow(MainViewModel viewModel, IMirrorSession mirror)
    {
        _viewModel = viewModel;
        _mirror = mirror;
        InitializeComponent();
        DataContext = viewModel;
        _viewModel.MirrorAttachRequested += OnMirrorAttachRequested;
        _viewModel.MirrorAspectChanged += OnMirrorAspectChanged;
        _viewModel.MirrorLayoutChanged += OnMirrorLayoutChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _mirror.StateChanged += (_, _) => Dispatcher.Invoke(SyncMirrorHost);
        Loaded += OnLoaded;
        PreviewKeyDown += OnPreviewKeyDown;
        SizeChanged += OnWindowSizeChanged;
        StateChanged += OnWindowStateChanged;
        Closing += OnClosing;
        _lastWindowState = WindowState;
    }

    private int _closeGate;
    private bool _closing;

    /// <summary>先停掉 scrcpy，再真正关闭。否则子窗口会被拆回桌面，进程也来不及退出。</summary>
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        // 清理结束后的第二次关闭，让窗口真正退出。
        if (Volatile.Read(ref _closeGate) >= 2)
        {
            return;
        }

        // 必须先取消。若在本次 Closing 返回前再调用 Close，WPF 会抛
        // 「窗口关闭期间无法调用 Close」，并且窗口会停在关闭中。
        e.Cancel = true;
        if (Interlocked.CompareExchange(ref _closeGate, 1, 0) != 0)
        {
            return;
        }

        // 先执行驱动分析页的异步收尾（若录音中可让用户选择保存、放弃或取消关窗）
        using (SuspendMirrorAirspace())
        {
            var allowClose = await _viewModel.DriverPage.ConfirmAndShutdownForWindowCloseAsync(this).ConfigureAwait(true);
            if (!allowClose)
            {
                Interlocked.Exchange(ref _closeGate, 0);
                return;
            }
        }

        _closing = true;
        _resizeSettledTimer?.Stop();
        _mirrorRestartTimer?.Stop();
        try
        {
            MirrorHost.Detach(showAsTopLevel: false);
        }
        catch (InvalidOperationException)
        {
            // 宿主已经在拆。
        }

        try
        {
            await _viewModel.StopRecordingForExitAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            // 录屏收尾失败也要继续退出。
        }

        try
        {
            _viewModel.StopMirrorForExit();
            await _mirror.DisposeAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            // 停投屏失败也要继续退出。
        }

        Interlocked.Exchange(ref _closeGate, 2);
        try
        {
            // 等本次 Closing 完全返回、_isClosing 清掉之后再关。
            _ = Dispatcher.InvokeAsync(CloseAfterCleanup, DispatcherPriority.Background);
        }
        catch (InvalidOperationException)
        {
            // 调度器已停止。下次点击关闭时 _closeGate 已是 2，不会再取消。
        }
    }

    private void CloseAfterCleanup()
    {
        try
        {
            Close();
        }
        catch (InvalidOperationException)
        {
            try
            {
                Application.Current?.Shutdown();
            }
            catch (InvalidOperationException)
            {
                // 进程已经在退出。
            }
        }
    }

    /// <summary>对话框打开期间隐藏嵌入的投屏窗口，结束时恢复。</summary>
    public IDisposable SuspendMirrorAirspace() => new AirspaceLease(MirrorHost);

    private sealed class AirspaceLease : IDisposable
    {
        private Controls.ScrcpyHwndHost? _host;

        public AirspaceLease(Controls.ScrcpyHwndHost host)
        {
            _host = host;
            host.SuspendAirspace();
        }

        public void Dispose()
        {
            _host?.ResumeAirspace();
            _host = null;
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        StartFrameCache();
        _windowWidthAtPreferredMirror = Width;
        MirrorColumn.MinWidth = MainViewModel.MirrorPaneMin;
        MirrorColumn.MaxWidth = MainViewModel.MirrorPaneMax;
        MirrorColumn.Width = new GridLength(_viewModel.MirrorWidth);
        UpdateLayout();
        RememberMirrorShare();
        ReportMirrorPanelSize();
        await _viewModel.InitializeMirrorAsync();
        SyncMirrorHost();
    }

    /// <summary>工作区最小宽度；窗口宽度低于 <see cref="NarrowWidth"/> 时自动折叠导航。</summary>
    private const double WorkMinWidth = 480;
    private const double NarrowWidth = 1100;

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            return;
        }

        if (e.WidthChanged && !_viewModel.IsMirrorFullscreen)
        {
            _viewModel.ApplyNarrowLayout(e.NewSize.Width < NarrowWidth);
        }

        // 仅在投屏栏为偏好宽度时记住壳宽，避免把横屏加宽写进基准
        if (!_viewModel.IsMirrorFullscreen
            && !_applyingLayout
            && Math.Abs(_viewModel.MirrorWidth - _viewModel.PreferredMirrorWidth) < 1.0)
        {
            _windowWidthAtPreferredMirror = Width;
        }

        if (e.WidthChanged)
        {
            ApplyMirrorShare();
        }

        // 不在拖动过程中改 scrcpy 尺寸，停下后整段重开
        ConsiderMirrorRestart();
    }

    private void OnMirrorSplitterDragStarted(object sender, DragStartedEventArgs e)
    {
        _splitterDragging = true;
        if (_viewModel.MirrorShouldRun
            && _mirror.State is MirrorSessionState.Running or MirrorSessionState.Starting)
        {
            BeginMirrorReload();
        }
    }

    private void OnMirrorSplitterDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _splitterDragging = false;
        var width = Math.Clamp(MirrorColumn.ActualWidth, MainViewModel.MirrorPaneMin, MainViewModel.MirrorPaneMax);
        _applyingLayout = true;
        try
        {
            WorkColumn.MinWidth = WorkMinWidth;
            WorkColumn.Width = new GridLength(1, GridUnitType.Star);
            _viewModel.MirrorWidth = width;
            MirrorColumn.Width = new GridLength(_viewModel.MirrorWidth);
        }
        finally
        {
            _applyingLayout = false;
        }

        UpdateLayout();
        RememberMirrorShare();
        if (_mirrorReloading)
        {
            ScheduleMirrorRestart();
            return;
        }

        ConsiderMirrorRestart();
    }

    /// <summary>窗口变宽时投屏栏按当前占比一起变，画面随后按设备比例重开。</summary>
    private void ApplyMirrorShare()
    {
        if (_applyingLayout || _splitterDragging || _viewModel.IsMirrorFullscreen)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            return;
        }

        if (double.IsNaN(_mirrorShare) || _mirrorShare <= 0)
        {
            RememberMirrorShare();
            return;
        }

        var usable = UsableContentWidth(ActualWidth);
        if (usable < 200)
        {
            return;
        }

        var max = Math.Min(MainViewModel.MirrorPaneMax, Math.Max(MainViewModel.MirrorPaneMin, usable - WorkColumn.MinWidth));
        var next = Math.Clamp(usable * _mirrorShare, MainViewModel.MirrorPaneMin, max);
        if (Math.Abs(next - MirrorColumn.ActualWidth) < 1 && Math.Abs(next - _viewModel.MirrorWidth) < 1)
        {
            return;
        }

        _applyingLayout = true;
        try
        {
            _viewModel.MirrorWidth = next;
            MirrorColumn.Width = new GridLength(_viewModel.MirrorWidth);
        }
        finally
        {
            _applyingLayout = false;
        }
    }

    private void RememberMirrorShare()
    {
        if (_viewModel.IsMirrorFullscreen)
        {
            return;
        }

        var usable = UsableContentWidth(ActualWidth);
        var mirror = MirrorColumn.ActualWidth;
        if (usable < 200 || mirror < 1)
        {
            return;
        }

        _mirrorShare = mirror / usable;
    }

    private double UsableContentWidth(double windowWidth)
    {
        var nav = NavPane.ActualWidth;
        var split = SplitterColumn.ActualWidth;
        if (split < 1)
        {
            split = 5;
        }

        return Math.Max(1, windowWidth - nav - split);
    }

    private void ConsiderMirrorRestart()
    {
        ReportMirrorPanelSize();
        if (_splitterDragging || _restartInProgress || WindowState == WindowState.Minimized || MirrorStageBorder is null)
        {
            return;
        }

        if (!_viewModel.MirrorShouldRun)
        {
            return;
        }

        if (_mirror.State is not (MirrorSessionState.Running or MirrorSessionState.Starting) && !_mirrorReloading)
        {
            return;
        }

        var stageW = (int)Math.Round(MirrorStageBorder.ActualWidth);
        var stageH = (int)Math.Round(MirrorStageBorder.ActualHeight);
        if (stageW < 16 || stageH < 16)
        {
            return;
        }

        if (Math.Abs(stageW - _lastAppliedStageW) < 4 && Math.Abs(stageH - _lastAppliedStageH) < 4)
        {
            return;
        }

        if (!_mirrorReloading)
        {
            BeginMirrorReload();
        }

        ScheduleMirrorRestart();
    }

    private void RememberAppliedStage()
    {
        if (MirrorStageBorder is null)
        {
            return;
        }

        _lastAppliedStageW = (int)Math.Round(MirrorStageBorder.ActualWidth);
        _lastAppliedStageH = (int)Math.Round(MirrorStageBorder.ActualHeight);
    }

    private void ScheduleResizeSettledSync()
    {
        _resizeSettledTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(180),
        };
        _resizeSettledTimer.Tick -= OnResizeSettled;
        _resizeSettledTimer.Tick += OnResizeSettled;
        _resizeSettledTimer.Stop();
        _resizeSettledTimer.Start();
    }

    private void OnResizeSettled(object? sender, EventArgs e)
    {
        _resizeSettledTimer?.Stop();
        if (_closing)
        {
            return;
        }

        ReportMirrorPanelSize();
        if (_mirror.State != MirrorSessionState.Running || _mirror.WindowHandle == IntPtr.Zero || _mirrorReloading)
        {
            return;
        }

        // 尺寸稳定后：重新确认父窗关系 + 按舞台居中（不 Detach，避免闪断）
        MirrorPlaceholder.Visibility = Visibility.Collapsed;
        MirrorHost.Visibility = Visibility.Visible;
        MirrorHost.Attach(_mirror.WindowHandle);
        RefreshMirrorSurface();
    }

    private void ReportMirrorPanelSize()
    {
        if (MirrorStageBorder is null) return;
        var w = MirrorStageBorder.ActualWidth;
        var h = MirrorStageBorder.ActualHeight;
        if (w > 1 && h > 1)
        {
            var (sx, sy) = DeviceScale(MirrorStageBorder);
            _viewModel.ReportMirrorPanelSize(w * sx, h * sy);
        }
    }

    private static (double X, double Y) DeviceScale(Visual visual)
    {
        if (PresentationSource.FromVisual(visual) is { CompositionTarget: { } target })
        {
            var sx = target.TransformToDevice.M11;
            var sy = target.TransformToDevice.M22;
            if (sx > 0.5 && sy > 0.5)
            {
                return (sx, sy);
            }
        }

        return (1, 1);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_viewModel.IsMirrorFullscreen)
            {
                _viewModel.IsMirrorFullscreen = false;
                e.Handled = true;
                return;
            }

            if (_viewModel.IsDeviceMenuOpen)
            {
                _viewModel.CloseDeviceMenuCommand.Execute(null);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.F11)
        {
            _viewModel.ToggleMirrorFullscreenCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentPageViewModel))
        {
            PlayPageEnterAnimation();
        }
        else if (e.PropertyName == nameof(MainViewModel.CurrentIdentity))
        {
            // 换了设备，上一台的最后一帧不能再拿来顶替。
            _lastFrame = null;
        }
        else if (e.PropertyName == nameof(MainViewModel.IsMirrorFullscreen))
        {
            ApplyMirrorFullscreenLayout();
        }
        else if (e.PropertyName == nameof(MainViewModel.MirrorWidth))
        {
            ApplyMirrorColumnFromViewModel();
        }
    }

    private void ApplyMirrorColumnFromViewModel()
    {
        if (_applyingLayout || _viewModel.IsMirrorFullscreen || _splitterDragging)
        {
            return;
        }

        if (Math.Abs(MirrorColumn.Width.Value - _viewModel.MirrorWidth) > 0.5)
        {
            _applyingLayout = true;
            try
            {
                MirrorColumn.Width = new GridLength(_viewModel.MirrorWidth);
            }
            finally
            {
                _applyingLayout = false;
            }
        }

        UpdateLayout();
        ReportMirrorPanelSize();
    }

    private void ApplyMirrorFullscreenLayout()
    {
        RequestMirrorReload();

        if (_viewModel.IsMirrorFullscreen)
        {
            _windowStateBeforeFullscreen = WindowState;
            _widthBeforeFullscreen = Width;
            _heightBeforeFullscreen = Height;
            _leftBeforeFullscreen = Left;
            _topBeforeFullscreen = Top;

            // 投屏占满工作区列：导航/工作区/分隔条已 Collapsed，列宽让给投屏
            NavColumn.Width = new GridLength(0);
            WorkColumn.Width = new GridLength(0);
            WorkColumn.MinWidth = 0;
            SplitterColumn.Width = new GridLength(0);
            MirrorColumn.MinWidth = 0;
            MirrorColumn.MaxWidth = double.PositiveInfinity;
            MirrorColumn.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(MirrorPane, 0);
            Grid.SetColumnSpan(MirrorPane, 4);
            MirrorPane.ClearValue(FrameworkElement.WidthProperty);
            MirrorPane.ClearValue(FrameworkElement.MaxWidthProperty);
            MirrorPane.HorizontalAlignment = HorizontalAlignment.Stretch;
            MirrorPane.BorderThickness = new Thickness(0);
            MirrorFullscreenIcon.Content = FindResource("Icon.Mirror.FullscreenExit");

            WindowState = WindowState.Maximized;
        }
        else
        {
            Grid.SetColumn(MirrorPane, 3);
            Grid.SetColumnSpan(MirrorPane, 1);
            NavColumn.Width = GridLength.Auto;
            WorkColumn.Width = new GridLength(1, GridUnitType.Star);
            WorkColumn.MinWidth = WorkMinWidth;
            SplitterColumn.Width = new GridLength(5);
            MirrorColumn.MinWidth = MainViewModel.MirrorPaneMin;
            MirrorColumn.MaxWidth = MainViewModel.MirrorPaneMax;
            MirrorColumn.Width = new GridLength(_viewModel.MirrorWidth);
            MirrorPane.ClearValue(FrameworkElement.WidthProperty);
            MirrorPane.ClearValue(FrameworkElement.MaxWidthProperty);
            MirrorPane.HorizontalAlignment = HorizontalAlignment.Stretch;
            MirrorPane.BorderThickness = new Thickness(1, 0, 0, 0);
            MirrorFullscreenIcon.Content = FindResource("Icon.Mirror.Fullscreen");

            WindowState = _windowStateBeforeFullscreen == WindowState.Maximized
                ? WindowState.Normal
                : _windowStateBeforeFullscreen;
            if (WindowState == WindowState.Normal)
            {
                Width = Math.Max(MinWidth, _widthBeforeFullscreen);
                Height = Math.Max(MinHeight, _heightBeforeFullscreen);
                Left = _leftBeforeFullscreen;
                Top = _topBeforeFullscreen;
            }

            ExpandWindowForMirrorWidth();
        }

        UpdateLayout();
        ScheduleMirrorRestart();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        var previous = _lastWindowState;
        _lastWindowState = WindowState;

        if (WindowState == WindowState.Minimized)
        {
            _mirrorRestartTimer?.Stop();
            if (_viewModel.MirrorShouldRun)
            {
                _restartMirrorWhenShown = true;
                BeginMirrorReload();
            }

            return;
        }

        var restored = (previous == WindowState.Maximized && WindowState == WindowState.Normal)
                       || (previous == WindowState.Minimized && _restartMirrorWhenShown);
        _restartMirrorWhenShown = false;
        if (restored)
        {
            RequestMirrorReload();
            return;
        }

        if (_mirrorReloading)
        {
            return;
        }

        ConsiderMirrorRestart();
    }

    /// <summary>关掉当前画面并盖上加载层，等布局稳定后再启动。</summary>
    private void RequestMirrorReload()
    {
        if (!_viewModel.MirrorShouldRun)
        {
            return;
        }

        BeginMirrorReload();
        ScheduleMirrorRestart();
    }

    private void BeginMirrorReload()
    {
        if (_closing || _mirrorReloading)
        {
            return;
        }

        _mirrorReloading = true;
        CacheLastFrame();
        MirrorPlaceholder.Visibility = Visibility.Collapsed;
        MirrorHost.Detach(showAsTopLevel: false);
        MirrorHost.Visibility = Visibility.Collapsed;
        ShowMirrorLoading();
        _mirrorPauseTask = _viewModel.PauseMirrorForReloadAsync();
    }

    /// <summary>等布局稳定后再启动，让新会话按当前舞台尺寸打开。</summary>
    private void ScheduleMirrorRestart()
    {
        if (!_viewModel.MirrorShouldRun)
        {
            return;
        }

        _mirrorRestartTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200),
        };
        _mirrorRestartTimer.Tick -= OnMirrorRestartTick;
        _mirrorRestartTimer.Tick += OnMirrorRestartTick;
        _mirrorRestartTimer.Stop();
        _mirrorRestartTimer.Start();
    }

    private async void OnMirrorRestartTick(object? sender, EventArgs e)
    {
        _mirrorRestartTimer?.Stop();
        if (_closing)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            _restartMirrorWhenShown = _viewModel.MirrorShouldRun;
            return;
        }

        _restartInProgress = true;
        try
        {
            await RestartMirrorAfterLayoutAsync();
        }
        finally
        {
            _restartInProgress = false;
        }
    }

    private async Task RestartMirrorAfterLayoutAsync()
    {
        if (_closing)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            _restartMirrorWhenShown = _viewModel.MirrorShouldRun;
            return;
        }

        var pause = _mirrorPauseTask;
        _mirrorPauseTask = null;
        if (pause is not null)
        {
            try
            {
                await pause.ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _viewModel.MirrorStatus = Loc.T("启动失败：") + ex.Message;
            }
        }

        if (_closing || !_viewModel.MirrorShouldRun || WindowState == WindowState.Minimized)
        {
            EndMirrorReload(showPlaceholder: !_closing && !_viewModel.MirrorShouldRun);
            return;
        }

        UpdateLayout();
        ReportMirrorPanelSize();
        try
        {
            await _viewModel.RestartMirrorAsync();
        }
        catch (Exception ex)
        {
            _viewModel.MirrorStatus = Loc.T("启动失败：") + ex.Message;
        }

        UpdateLayout();
        RememberAppliedStage();
        if (_mirror.State != MirrorSessionState.Running)
        {
            EndMirrorReload(showPlaceholder: true);
        }
    }

    private void EndMirrorReload(bool showPlaceholder)
    {
        if (_closing)
        {
            _mirrorReloading = false;
            return;
        }

        _mirrorReloading = false;
        HideMirrorLoading();
        if (showPlaceholder && _mirror.State != MirrorSessionState.Running)
        {
            MirrorPlaceholder.Visibility = Visibility.Visible;
        }
    }

    private void RefreshMirrorSurface()
    {
        if (MirrorHost is null || _mirrorReloading)
        {
            return;
        }

        ReportMirrorPanelSize();
        if (_mirror.State == MirrorSessionState.Running && _mirror.WindowHandle != IntPtr.Zero)
        {
            MirrorHost.ForceSyncSize();
        }
    }

    /// <summary>页卡切换：轻微右滑 + 淡入，避免生硬跳切。</summary>
    private void PlayPageEnterAnimation()
    {
        if (PageHost is null) return;

        PageHost.BeginAnimation(OpacityProperty, null);
        PageHostSlide.BeginAnimation(TranslateTransform.XProperty, null);

        PageHost.Opacity = 0;
        PageHostSlide.X = 18;

        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };
        var slide = new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
        PageHost.BeginAnimation(OpacityProperty, fade);
        PageHostSlide.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    private void OnMirrorAttachRequested(object? sender, EventArgs e) => SyncMirrorHost();

    private void OnMirrorAspectChanged(object? sender, double aspect)
    {
        if (aspect > 0.05)
        {
            MirrorHost.AspectRatio = aspect;
        }

        ScheduleForceSync();
    }

    private void OnMirrorLayoutChanged(object? sender, EventArgs e)
    {
        if (_viewModel.IsMirrorFullscreen)
        {
            return;
        }

        // 横屏加宽投屏栏：整窗向右扩展，不挤占左侧功能区
        ExpandWindowForMirrorWidth();
        ConsiderMirrorRestart();
    }

    /// <summary>
    /// 投屏栏超出用户偏好宽度时，主窗口增加同样像素并向右伸展；
    /// 竖屏恢复偏好宽度时，窗口回到基准宽。
    /// </summary>
    private void ExpandWindowForMirrorWidth()
    {
        if (_windowWidthAtPreferredMirror < MinWidth)
        {
            _windowWidthAtPreferredMirror = Math.Max(MinWidth, Width);
        }

        var preferred = _viewModel.PreferredMirrorWidth;
        var extra = Math.Max(0, _viewModel.MirrorWidth - preferred);
        var targetWidth = _windowWidthAtPreferredMirror + extra;
        targetWidth = Math.Max(MinWidth, targetWidth);

        var work = SystemParameters.WorkArea;
        var maxWidth = Math.Max(MinWidth, work.Right - Left);
        if (targetWidth > maxWidth)
        {
            // 右侧不够时整体左移，尽量保住扩展，避免挤压工作区
            var need = targetWidth - maxWidth;
            var shift = Math.Min(need, Math.Max(0, Left - work.Left));
            if (shift > 0.5)
            {
                Left -= shift;
                maxWidth = Math.Max(MinWidth, work.Right - Left);
            }

            targetWidth = Math.Min(targetWidth, maxWidth);
        }

        _applyingLayout = true;
        try
        {
            if (Math.Abs(Width - targetWidth) > 0.5)
            {
                Width = targetWidth;
            }
        }
        finally
        {
            _applyingLayout = false;
        }

        UpdateLayout();
        RememberMirrorShare();
    }

    private void OnMirrorStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ConsiderMirrorRestart();
    }

    private void ScheduleForceSync()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing || _mirrorReloading || _mirror.State != MirrorSessionState.Running || _mirror.WindowHandle == IntPtr.Zero)
            {
                return;
            }

            ReportMirrorPanelSize();
            MirrorHost.ForceSyncSize();
        }, DispatcherPriority.Loaded);
    }

    private void SyncMirrorHost()
    {
        if (_closing)
        {
            return;
        }

        if (_mirror.State == MirrorSessionState.Running && _mirror.WindowHandle != IntPtr.Zero)
        {
            _mirrorReloading = false;
            HideMirrorLoading();
            MirrorPlaceholder.Visibility = Visibility.Collapsed;
            MirrorHost.Visibility = Visibility.Visible;
            if (_mirror.VideoSize is { Width: > 0, Height: > 0 } vs)
            {
                MirrorHost.AspectRatio = vs.AspectRatio;
            }

            MirrorHost.Attach(_mirror.WindowHandle);
            RememberAppliedStage();
            ScheduleForceSync();
            ScheduleResizeSettledSync();
            Dispatcher.BeginInvoke(() =>
            {
                if (_mirrorReloading)
                {
                    return;
                }

                ReportMirrorPanelSize();
                MirrorHost.ForceSyncSize();
            }, DispatcherPriority.ContextIdle);
        }
        else if (_mirrorReloading || _mirror.State is MirrorSessionState.Starting)
        {
            CacheLastFrame();
            MirrorHost.Visibility = Visibility.Collapsed;
            MirrorPlaceholder.Visibility = Visibility.Collapsed;
            ShowMirrorLoading();
        }
        else
        {
            MirrorHost.Detach(showAsTopLevel: false);
            MirrorHost.Visibility = Visibility.Collapsed;
            HideMirrorLoading();
            MirrorPlaceholder.Visibility = Visibility.Visible;
            if (!_viewModel.MirrorShouldRun)
            {
                // 用户手动停止后，下次启动不该再看到上一次会话的画面。
                _lastFrame = null;
            }
        }
    }

    // ---------- 重连期间的最后一帧 ----------
    private BitmapSource? _lastFrame;
    private DispatcherTimer? _frameCacheTimer;

    /// <summary>投屏运行时每 5 秒缓存一帧；投屏意外中断时原生窗口已经没了，只能用缓存。</summary>
    private void StartFrameCache()
    {
        _frameCacheTimer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
        _frameCacheTimer.Tick -= OnFrameCacheTick;
        _frameCacheTimer.Tick += OnFrameCacheTick;
        _frameCacheTimer.Start();
    }

    private void OnFrameCacheTick(object? sender, EventArgs e)
    {
        if (_closing)
        {
            _frameCacheTimer?.Stop();
            return;
        }

        if (!_mirrorReloading && MirrorHost.Visibility == Visibility.Visible && _mirror.State == MirrorSessionState.Running)
        {
            CacheLastFrame();
        }
    }

    private void CacheLastFrame()
    {
        if (MirrorHost.ChildHandle == IntPtr.Zero)
        {
            return;
        }

        var frame = MirrorHost.CaptureFrame();
        if (frame is not null)
        {
            _lastFrame = frame;
        }
    }

    /// <summary>显示加载/重连层：有缓存帧时铺在下面并盖半透明遮罩，否则保持纯色底。</summary>
    private void ShowMirrorLoading()
    {
        if (_lastFrame is not null)
        {
            MirrorLastFrame.Source = _lastFrame;
            MirrorLastFrame.Visibility = Visibility.Visible;
            MirrorLoading.SetResourceReference(BackgroundProperty, "Brush.Overlay");
        }
        else
        {
            MirrorLastFrame.Visibility = Visibility.Collapsed;
            MirrorLoading.SetResourceReference(BackgroundProperty, "Brush.Background");
        }

        MirrorLoading.Visibility = Visibility.Visible;
    }

    private void HideMirrorLoading()
    {
        MirrorLoading.Visibility = Visibility.Collapsed;
        MirrorLastFrame.Visibility = Visibility.Collapsed;
        MirrorLastFrame.Source = null;
    }

    // ---------- 一键证据配置菜单 ----------
    private void OnEvidenceMenuClick(object sender, RoutedEventArgs e)
    {
        var evidence = _viewModel.Evidence;
        var options = evidence.Options;
        var menu = new ContextMenu { PlacementTarget = EvidenceMenuButton, Placement = PlacementMode.Bottom };
        foreach (var minutes in new[] { 1, 2, 5, 10 })
        {
            var item = new MenuItem
            {
                Header = Loc.F($"logcat：最近 {minutes} 分钟"),
                IsCheckable = true,
                IsChecked = options.LogcatMinutes == minutes,
            };
            var value = minutes;
            item.Click += (_, _) =>
            {
                options.LogcatMinutes = value;
                evidence.SaveOptions();
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var dmesg = new MenuItem { Header = Loc.T("附带 dmesg（需要 root）"), IsCheckable = true, IsChecked = options.IncludeDmesg };
        dmesg.Click += (_, _) =>
        {
            options.IncludeDmesg = dmesg.IsChecked;
            evidence.SaveOptions();
        };
        menu.Items.Add(dmesg);
        var anr = new MenuItem { Header = Loc.T("附带最新 ANR（需要 root）"), IsCheckable = true, IsChecked = options.IncludeAnr };
        anr.Click += (_, _) =>
        {
            options.IncludeAnr = anr.IsChecked;
            evidence.SaveOptions();
        };
        menu.Items.Add(anr);
        menu.Items.Add(new Separator());
        menu.Items.Add(BuildDumpsysMenu(evidence, options));
        menu.Items.Add(new Separator());
        var open = new MenuItem { Header = Loc.T("打开证据目录") };
        open.Click += (_, _) => evidence.OpenDirectory();
        menu.Items.Add(open);
        menu.IsOpen = true;
    }

    /// <summary>dumpsys 子菜单：勾选的服务在取证时各导出一份；勾选后菜单不关，便于连续多选。</summary>
    private static MenuItem BuildDumpsysMenu(EvidenceService evidence, EvidenceOptions options)
    {
        options.DumpsysServices ??= [];
        var root = new MenuItem();
        void UpdateHeader() => root.Header = options.DumpsysServices.Count == 0
            ? Loc.T("附带 dumpsys…")
            : Loc.F($"附带 dumpsys（已选 {options.DumpsysServices.Count} 项）");
        UpdateHeader();

        var items = new List<MenuItem>();
        foreach (var (service, label) in EvidenceDumpsysCatalog.Items)
        {
            var item = new MenuItem
            {
                Header = label,
                Tag = service,
                IsCheckable = true,
                StaysOpenOnClick = true,
                IsChecked = options.DumpsysServices.Contains(service, StringComparer.Ordinal),
            };
            item.Click += (_, _) =>
            {
                options.DumpsysServices.RemoveAll(s => string.Equals(s, service, StringComparison.Ordinal));
                if (item.IsChecked)
                {
                    options.DumpsysServices.Add(service);
                }

                UpdateHeader();
                evidence.SaveOptions();
            };
            items.Add(item);
        }

        var common = new MenuItem { Header = Loc.T("选择常用（wm / am / pm / audio）"), StaysOpenOnClick = true };
        common.Click += (_, _) =>
        {
            string[] picks = ["window", "activity", "package", "audio"];
            foreach (var item in items)
            {
                var service = (string)item.Tag;
                if (picks.Contains(service, StringComparer.Ordinal))
                {
                    item.IsChecked = true;
                    if (!options.DumpsysServices.Contains(service, StringComparer.Ordinal))
                    {
                        options.DumpsysServices.Add(service);
                    }
                }
            }

            UpdateHeader();
            evidence.SaveOptions();
        };
        var clear = new MenuItem { Header = Loc.T("全部不选"), StaysOpenOnClick = true };
        clear.Click += (_, _) =>
        {
            options.DumpsysServices.Clear();
            foreach (var item in items)
            {
                item.IsChecked = false;
            }

            UpdateHeader();
            evidence.SaveOptions();
        };

        root.Items.Add(common);
        root.Items.Add(clear);
        root.Items.Add(new Separator());
        foreach (var item in items)
        {
            root.Items.Add(item);
        }

        return root;
    }
}
