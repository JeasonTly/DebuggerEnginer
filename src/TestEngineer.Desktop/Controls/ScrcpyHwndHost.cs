using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TestEngineer.Mirror;

namespace TestEngineer.Desktop.Controls;

/// <summary>
/// 嵌入 scrcpy（SetParent）。
/// 宿主 HWND 对齐到本控件在屏幕上的矩形（全屏/还原时 WPF 经常不改这个 HWND）。
/// 子窗口按视频宽高比放入舞台，窗口比等于画面比，避免拉伸，也避免 SDL 把画面留在左上角。
/// 宿主底色与窗口背景相同。缩放交给外层先停再开，这里只按最终尺寸摆放。
/// </summary>
public sealed class ScrcpyHwndHost : HwndHost
{
    private const int MinHostPx = 16;

    private IntPtr _child;
    private IntPtr _host;
    private IntPtr _bgBrush;
    private int _bgColor = int.MinValue;
    private double _aspectRatio; // 宽/高；<=0 时暂铺满
    private const int ParkedX = -32000;
    private const int ParkedY = -32000;

    private DispatcherTimer? _resizeDebounce;
    private DispatcherTimer? _recoveryTimer;
    private DispatcherTimer? _parentWatchdog;
    private int _lastX = int.MinValue, _lastY = int.MinValue, _lastW, _lastH;
    private bool _pendingRecovery;
    private int _suspendCount;
    private bool _transferringFocus;
    private uint _attachedInputThread;

    public ScrcpyHwndHost()
    {
        Focusable = true;
    }

    protected override bool TabIntoCore(TraversalRequest request) => FocusChild();

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        FocusChild();
    }

    private bool FocusChild()
    {
        if (_suspendCount > 0 || _child == IntPtr.Zero || !IsWindow(_child)) return false;
        if (_transferringFocus) return true;
        _transferringFocus = true;
        try
        {
            // Keep WPF's logical focus on the host so reactivation restores the SDL child, not the last text box.
            if (!IsKeyboardFocusWithin) Keyboard.Focus(this);
            SetFocus(_child);
            var focused = GetFocus();
            return focused == _child || IsChild(_child, focused);
        }
        finally
        {
            _transferringFocus = false;
        }
    }

    public IntPtr ChildHandle => _child;

    /// <summary>设备画面宽高比（宽÷高）。例如竖屏 0.45，横屏 2.2。</summary>
    public double AspectRatio
    {
        get => _aspectRatio;
        set
        {
            if (Math.Abs(_aspectRatio - value) < 0.0001)
            {
                return;
            }

            _aspectRatio = value;
            _lastX = int.MinValue;
            ForceSyncSize();
        }
    }

    public void Attach(IntPtr childHwnd)
    {
        if (childHwnd == IntPtr.Zero || !IsWindow(childHwnd))
        {
            Detach();
            return;
        }

        if (_host == IntPtr.Zero)
        {
            _child = childHwnd;
            return;
        }

        if (_child == childHwnd && IsWindow(_child))
        {
            EnsureEmbedded();
            ForceSyncSize();
            StartParentWatchdog();
            return;
        }

        SoftReleaseChild();
        _child = childHwnd;
        Embed(_child);
        ForceSyncSize();
        StartParentWatchdog();
    }

    /// <summary>断开嵌入。默认不把子窗弹成独立顶层窗（避免拖窗尺寸时闪一下再丢）。</summary>
    public void Detach(bool showAsTopLevel = false)
    {
        StopParentWatchdog();
        SoftReleaseChild(showAsTopLevel);
        _lastX = int.MinValue;
        _pendingRecovery = false;
        _recoveryTimer?.Stop();
    }

    public void ForceSyncSize()
    {
        _resizeDebounce?.Stop();
        PlaceHostOverElement();
        ResizeChild();
    }

    /// <summary>模态对话框期间藏起嵌入画面，避免子 HWND 盖住对话框。</summary>
    public void SuspendAirspace()
    {
        _suspendCount++;
        HideChild();
    }

    /// <summary>
    /// 用 PrintWindow 截取当前嵌入画面，供重连期间显示最后一帧。
    /// 拿不到画面、或者显卡只给回全黑时返回 null（调用方退回纯色底）。
    /// </summary>
    public BitmapSource? CaptureFrame()
    {
        if (_child == IntPtr.Zero || !IsWindow(_child) || !GetClientRect(_child, out var rc))
        {
            return null;
        }

        var w = rc.Right - rc.Left;
        var h = rc.Bottom - rc.Top;
        if (w < MinHostPx || h < MinHostPx)
        {
            return null;
        }

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return null;
        }

        var memDc = IntPtr.Zero;
        var bitmap = IntPtr.Zero;
        var previous = IntPtr.Zero;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            bitmap = CreateCompatibleBitmap(screenDc, w, h);
            if (memDc == IntPtr.Zero || bitmap == IntPtr.Zero)
            {
                return null;
            }

            previous = SelectObject(memDc, bitmap);
            if (!PrintWindow(_child, memDc, PwClientOnly | PwRenderFullContent))
            {
                return null;
            }

            SelectObject(memDc, previous);
            previous = IntPtr.Zero;
            var raw = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

            // 兼容位图的 alpha 可能全为 0，转成 Bgr32 丢掉 alpha，避免画成透明。
            var source = new FormatConvertedBitmap(raw, PixelFormats.Bgr32, null, 0);
            source.Freeze();
            return IsMostlyBlack(source) ? null : source;
        }
        catch (Exception ex) when (ex is ExternalException or ArgumentException or OutOfMemoryException)
        {
            return null;
        }
        finally
        {
            if (previous != IntPtr.Zero)
            {
                SelectObject(memDc, previous);
            }

            if (bitmap != IntPtr.Zero)
            {
                DeleteObject(bitmap);
            }

            if (memDc != IntPtr.Zero)
            {
                DeleteDC(memDc);
            }

            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>抽样 16×16 个点，几乎全黑视为截图失败。</summary>
    private static bool IsMostlyBlack(BitmapSource source)
    {
        var bgra = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        var bright = 0;
        for (var gy = 0; gy < 16; gy++)
        {
            for (var gx = 0; gx < 16; gx++)
            {
                var x = (int)((gx + 0.5) * bgra.PixelWidth / 16);
                var y = (int)((gy + 0.5) * bgra.PixelHeight / 16);
                bgra.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
                if (pixel[0] > 12 || pixel[1] > 12 || pixel[2] > 12)
                {
                    bright++;
                }
            }
        }

        return bright < 4;
    }

    public void ResumeAirspace()
    {
        if (_suspendCount == 0)
        {
            return;
        }

        _suspendCount--;
        if (_suspendCount == 0)
        {
            ForceSyncSize();
        }
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _host = CreateWindowEx(
            0,
            "static",
            "",
            WsChild | WsVisible | WsClipChildren | WsClipSiblings,
            0,
            0,
            Math.Max(1, (int)ActualWidth),
            Math.Max(1, (int)ActualHeight),
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        EnsureBackgroundBrush();
        InvalidateRect(_host, IntPtr.Zero, true);

        if (_child != IntPtr.Zero && IsWindow(_child))
        {
            Embed(_child);
            ForceSyncSize();
            StartParentWatchdog();
        }

        return new HandleRef(this, _host);
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmMouseActivate && FocusChild())
        {
            handled = true;
            return (IntPtr)1; // MA_ACTIVATE keeps the click available to SDL.
        }

        if (msg == WmSetFocus || (msg == WmParentNotify && (wParam.ToInt64() & 0xffff) is WmLButtonDown or WmRButtonDown or WmMButtonDown))
        {
            if (FocusChild())
            {
                handled = true;
                return IntPtr.Zero;
            }
        }

        if (msg == WmEraseBkgnd)
        {
            EnsureBackgroundBrush();
            if (_bgBrush != IntPtr.Zero)
            {
                GetClientRect(hwnd, out var rc);
                FillRect(wParam, ref rc, _bgBrush);
                handled = true;
                return (IntPtr)1;
            }
        }

        if (msg is WmSize or WmWindowPosChanged)
        {
            ScheduleResize();
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    /// <summary>WPF 移动宿主后立刻按客户区重排子窗口，避免全屏后仍用旧尺寸。</summary>
    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        ResizeChild();
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        _resizeDebounce?.Stop();
        _recoveryTimer?.Stop();
        StopParentWatchdog();
        // 宿主销毁时不要 ShowWindow 顶层，避免 scrcpy 被拽出再因进程状态异常消失
        SoftReleaseChild(showAsTopLevel: false);
        DestroyWindow(hwnd.Handle);
        _host = IntPtr.Zero;
        if (_bgBrush != IntPtr.Zero)
        {
            DeleteObject(_bgBrush);
            _bgBrush = IntPtr.Zero;
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        PlaceHostOverElement(arranged);
        ResizeChild();
        return arranged;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ScheduleResize();
    }

    /// <summary>
    /// 把宿主 HWND 拉到控件当前的屏幕矩形。
    /// 全屏/退出全屏时 HwndHost 经常不更新这个窗口，子画面就停在原来的左上角。
    /// </summary>
    private void PlaceHostOverElement(Size? dipSize = null)
    {
        if (_host == IntPtr.Zero || !IsWindow(_host))
        {
            return;
        }

        if (PresentationSource.FromVisual(this) is not { CompositionTarget: { } target })
        {
            return;
        }

        var width = dipSize?.Width ?? (RenderSize.Width >= 1 ? RenderSize.Width : ActualWidth);
        var height = dipSize?.Height ?? (RenderSize.Height >= 1 ? RenderSize.Height : ActualHeight);
        if (width < 1 || height < 1)
        {
            return;
        }

        var device = target.TransformToDevice;
        var sx = device.M11 > 0.5 ? device.M11 : 1d;
        var sy = device.M22 > 0.5 ? device.M22 : 1d;
        var w = Math.Max(1, (int)Math.Round(width * sx));
        var h = Math.Max(1, (int)Math.Round(height * sy));

        Point screen;
        try
        {
            screen = PointToScreen(new Point(0, 0));
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var left = (int)Math.Round(screen.X);
        var top = (int)Math.Round(screen.Y);
        if (GetWindowRect(_host, out var hostRect))
        {
            var samePlace = Math.Abs(hostRect.Left - left) <= 2
                            && Math.Abs(hostRect.Top - top) <= 2
                            && Math.Abs(hostRect.Right - hostRect.Left - w) <= 2
                            && Math.Abs(hostRect.Bottom - hostRect.Top - h) <= 2;
            if (samePlace)
            {
                return;
            }
        }

        var parent = GetParent(_host);
        var origin = new POINT { X = left, Y = top };
        if (parent == IntPtr.Zero || !ScreenToClient(parent, ref origin))
        {
            SetWindowPos(_host, IntPtr.Zero, 0, 0, w, h, SwpNoZOrder | SwpNoActivate | SwpNoMove | SwpShowWindow);
            return;
        }

        SetWindowPos(_host, IntPtr.Zero, origin.X, origin.Y, w, h, SwpNoZOrder | SwpNoActivate | SwpShowWindow);
    }

    private void ScheduleResize()
    {
        _resizeDebounce ??= new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        _resizeDebounce.Tick -= OnResizeDebounceTick;
        _resizeDebounce.Tick += OnResizeDebounceTick;
        _resizeDebounce.Stop();
        _resizeDebounce.Start();
    }

    private void OnResizeDebounceTick(object? sender, EventArgs e)
    {
        _resizeDebounce?.Stop();
        PlaceHostOverElement();
        ResizeChild();
    }

    private void SoftReleaseChild(bool showAsTopLevel = false)
    {
        if (_attachedInputThread != 0)
        {
            AttachThreadInput(GetCurrentThreadId(), _attachedInputThread, false);
            _attachedInputThread = 0;
        }
        if (_child == IntPtr.Zero)
        {
            return;
        }

        var child = _child;
        _child = IntPtr.Zero;
        if (!IsWindow(child))
        {
            return;
        }

        // 脱嵌前先藏起并挪到屏外：SetParent(NULL) 后 Windows/SDL 常把窗口还原到创建坐标 (0,0)。
        ShowWindow(child, SwHide);
        SetParent(child, IntPtr.Zero);
        SetWindowPos(
            child,
            IntPtr.Zero,
            ParkedX,
            ParkedY,
            0,
            0,
            SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpHideWindow);

        if (showAsTopLevel)
        {
            ShowWindow(child, SwShow);
        }
    }

    private void Embed(IntPtr child)
    {
        if (!IsWindow(child) || _host == IntPtr.Zero || !IsWindow(_host))
        {
            return;
        }

        SetParent(child, _host);
        var childThread = GetWindowThreadProcessId(child, out _);
        // Keep input queues joined for the embedded session; detaching after SetFocus loses cross-process keyboard focus.
        if (_attachedInputThread == 0 && childThread != GetCurrentThreadId()
            && AttachThreadInput(GetCurrentThreadId(), childThread, true))
            _attachedInputThread = childThread;
        var style = GetWindowLong(child, GwlStyle);
        style = (style | WsChild | WsVisible | WsClipSiblings)
                & ~WsPopup & ~WsCaption & ~WsThickFrame & ~WsMinimizeBox & ~WsMaximizeBox & ~WsSysMenu;
        _ = SetWindowLong(child, GwlStyle, style);
        // 去掉可能残留的顶层扩展样式
        var ex = GetWindowLong(child, GwlExStyle);
        ex &= ~(WsExDlgModalFrame | WsExClientEdge | WsExStaticEdge | WsExAppWindow | WsExToolWindow | WsExNoParentNotify);
        _ = SetWindowLong(child, GwlExStyle, ex);
        var show = _suspendCount > 0 ? 0u : SwpShowWindow;
        ShowWindow(child, _suspendCount > 0 ? SwHide : SwShow);
        SetWindowPos(child, IntPtr.Zero, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged | show);
    }

    private void EnsureEmbedded()
    {
        if (_child == IntPtr.Zero || _host == IntPtr.Zero)
        {
            return;
        }

        if (!IsWindow(_child) || !IsWindow(_host))
        {
            return;
        }

        var parent = GetParent(_child);
        if (parent != _host)
        {
            Embed(_child);
            _lastX = int.MinValue; // 强制下一次 Move
        }
    }

    private void HideChild()
    {
        if (_child != IntPtr.Zero && IsWindow(_child))
        {
            ShowWindow(_child, SwHide);
        }
    }

    private void ResizeChild()
    {
        if (_suspendCount > 0)
        {
            HideChild();
            return;
        }

        if (_host == IntPtr.Zero || !IsWindow(_host))
        {
            return;
        }

        if (!GetClientRect(_host, out var rc))
        {
            return;
        }

        var hostW = Math.Max(0, rc.Right - rc.Left);
        var hostH = Math.Max(0, rc.Bottom - rc.Top);

        // 拖动边界/布局切换时客户区常短暂为 0；此时切勿把 scrcpy 缩成 1×1，否则易黑屏卡死
        if (hostW < MinHostPx || hostH < MinHostPx)
        {
            ScheduleRecovery();
            return;
        }

        if (_child == IntPtr.Zero || !IsWindow(_child))
        {
            return;
        }

        EnsureEmbedded();
        if (!IsEmbeddedUnderHost())
        {
            // 子窗已变成顶层：绝不能用宿主相对坐标 MoveWindow，否则会落到显示器左上角附近。
            ShowWindow(_child, SwHide);
            ParkTopLevelChild(_child);
            ScheduleRecovery();
            return;
        }

        var fit = MirrorFrame.Fit(hostW, hostH, _aspectRatio);
        var x = fit.X;
        var y = fit.Y;
        var w = fit.Width;
        var h = fit.Height;

        if (IsChildPlaced(x, y, w, h))
        {
            _lastX = x;
            _lastY = y;
            _lastW = w;
            _lastH = h;
            ShowWindow(_child, SwShow);
            return;
        }

        _lastX = x;
        _lastY = y;
        _lastW = w;
        _lastH = h;

        MoveWindow(_child, x, y, w, h, true);
        var packed = (IntPtr)unchecked((int)(((uint)h << 16) | ((uint)w & 0xFFFF)));
        SendMessage(_child, WmSize, IntPtr.Zero, packed);
        ShowWindow(_child, SwShow);
        InvalidateRect(_host, IntPtr.Zero, true);
        InvalidateRect(_child, IntPtr.Zero, true);
        _pendingRecovery = false;
        _recoveryTimer?.Stop();
    }

    private bool IsEmbeddedUnderHost() =>
        _child != IntPtr.Zero
        && _host != IntPtr.Zero
        && IsWindow(_child)
        && IsWindow(_host)
        && GetParent(_child) == _host;

    private static void ParkTopLevelChild(IntPtr child)
    {
        if (child == IntPtr.Zero || !IsWindow(child))
        {
            return;
        }

        SetWindowPos(
            child,
            IntPtr.Zero,
            ParkedX,
            ParkedY,
            0,
            0,
            SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpHideWindow);
    }

    private void StartParentWatchdog()
    {
        if (_child == IntPtr.Zero || _host == IntPtr.Zero)
        {
            return;
        }

        _parentWatchdog ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(400),
        };
        _parentWatchdog.Tick -= OnParentWatchdogTick;
        _parentWatchdog.Tick += OnParentWatchdogTick;
        _parentWatchdog.Start();
    }

    private void StopParentWatchdog()
    {
        _parentWatchdog?.Stop();
    }

    private void OnParentWatchdogTick(object? sender, EventArgs e)
    {
        if (_suspendCount > 0 || _child == IntPtr.Zero || _host == IntPtr.Zero)
        {
            return;
        }

        if (!IsWindow(_child) || !IsWindow(_host))
        {
            return;
        }

        if (IsEmbeddedUnderHost())
        {
            return;
        }

        // SDL/scrcpy 偶发把自己变成顶层窗并显示在创建坐标；立刻藏起并重新嵌入。
        ShowWindow(_child, SwHide);
        ParkTopLevelChild(_child);
        Embed(_child);
        ForceSyncSize();
    }

    private bool IsChildPlaced(int x, int y, int w, int h)
    {
        if (!GetWindowRect(_child, out var wr))
        {
            return false;
        }

        var origin = new POINT { X = wr.Left, Y = wr.Top };
        if (!ScreenToClient(_host, ref origin))
        {
            return false;
        }

        return origin.X == x
               && origin.Y == y
               && wr.Right - wr.Left == w
               && wr.Bottom - wr.Top == h;
    }

    private void ScheduleRecovery()
    {
        _pendingRecovery = true;
        _recoveryTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(120),
        };
        _recoveryTimer.Tick -= OnRecoveryTick;
        _recoveryTimer.Tick += OnRecoveryTick;
        _recoveryTimer.Stop();
        _recoveryTimer.Start();
    }

    private void OnRecoveryTick(object? sender, EventArgs e)
    {
        if (!_pendingRecovery)
        {
            _recoveryTimer?.Stop();
            return;
        }

        ForceSyncSize();
        if (!_pendingRecovery)
        {
            _recoveryTimer?.Stop();
        }
    }

    /// <summary>宿主擦除色跟窗口最底层背景一致，留白不再用另一套深色。</summary>
    private void EnsureBackgroundBrush()
    {
        var color = ReadBackgroundColorRef();
        if (_bgBrush != IntPtr.Zero && color == _bgColor)
        {
            return;
        }

        if (_bgBrush != IntPtr.Zero)
        {
            DeleteObject(_bgBrush);
            _bgBrush = IntPtr.Zero;
        }

        _bgColor = color;
        _bgBrush = CreateSolidBrush(color);
    }

    private int ReadBackgroundColorRef()
    {
        if (TryFindResource("Brush.Background") is SolidColorBrush brush)
        {
            var color = brush.Color;
            return color.R | (color.G << 8) | (color.B << 16);
        }

        return 0x00F6F1EE;
    }

    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipChildren = 0x02000000;
    private const int WsClipSiblings = 0x04000000;
    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsCaption = 0x00C00000;
    private const int WsThickFrame = 0x00040000;
    private const int WsMinimizeBox = 0x00020000;
    private const int WsMaximizeBox = 0x00010000;
    private const int WsSysMenu = 0x00080000;
    private const int WsExDlgModalFrame = 0x00000001;
    private const int WsExClientEdge = 0x00000200;
    private const int WsExStaticEdge = 0x00020000;
    private const int WsExAppWindow = 0x00040000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoParentNotify = 0x00000004;
    private const int SwShow = 5;
    private const int SwHide = 0;
    private const int WmEraseBkgnd = 0x0014;
    private const int WmSize = 0x0005;
    private const int WmWindowPosChanged = 0x0047;
    private const int WmSetFocus = 0x0007;
    private const int WmParentNotify = 0x0210;
    private const int WmMouseActivate = 0x0021;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpHideWindow = 0x0080;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        int dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    private const uint PwClientOnly = 0x1;
    private const uint PwRenderFullContent = 0x2;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int nWidth, int nHeight, bool bRepaint);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(int crColor);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
