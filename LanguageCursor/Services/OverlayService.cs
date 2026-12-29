using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using LanguageCursor.Models;
using LanguageCursor.Native;
using LanguageCursor.Rendering;
using Forms = System.Windows.Forms;

namespace LanguageCursor.Services;

public sealed record OverlayOptions(
    BadgePosition Position,
    double OffsetX,
    double OffsetY,
    double Opacity,
    BadgeVisibility Visibility,
    double AfterSwitchSeconds,
    bool HideWhenPointerHidden,
    bool HideInFullScreen,
    bool ShowAtCaret)
{
    public static OverlayOptions From(OverlaySettings s) =>
        new(s.Position, s.OffsetX, s.OffsetY, s.Opacity, s.Visibility, s.AfterSwitchSeconds, s.HideWhenPointerHidden, s.HideInFullScreen, s.ShowAtCaret);
}

/// <summary>
/// Shows the language label next to the pointer in a click-through layered window. It runs on its own thread, so
/// the label keeps up with the pointer even while the settings window is busy, and it never changes Windows cursors.
/// </summary>
public sealed class OverlayService : IDisposable
{
    private const byte FadeInStep = 48;
    private const byte FadeOutStep = 32;
    /// <summary>Gap between the text caret and the label, in device-independent pixels.</summary>
    private const double CaretGap = 4;

    private readonly AppLogger _logger;
    private readonly Thread _thread;
    private Dispatcher? _dispatcher;
    private volatile bool _disposed;

    // Everything below is touched only on the overlay thread.
    private readonly TextFieldProbe _textFieldProbe;
    private OverlayWindow? _window;
    private DispatcherTimer? _pollTimer;
    private DispatcherTimer? _fadeTimer;
    private NativeMethods.LowLevelMouseProc? _hookProc;
    private Action? _processMove;
    private IntPtr _hook;
    private bool _active;
    private BadgeStyle? _badge;
    private OverlayOptions _options = OverlayOptions.From(new OverlaySettings());
    private RenderedBadge? _rendered;
    private double _renderedScale;
    private bool _bitmapDirty;
    private NativeMethods.POINT _pointer;
    private bool _hasPointer;
    private bool _pointerShowing = true;
    private bool _pointerOverText;
    private bool _atCaret;
    private NativeMethods.RECT _caret;
    private NativeMethods.POINT _caretFrom, _polledPointer;
    private uint _lastInput;
    private DateTime _caretSeen = DateTime.MinValue;
    private IntPtr _monitor;
    private double _monitorScale = 1;
    private NativeMethods.RECT _monitorBounds;
    private bool _fullScreen;
    private int _tick;
    private DateTime _transientUntil = DateTime.MinValue;
    private byte _alpha;
    private byte _targetAlpha;
    private bool _shown;
    private int _windowX = int.MinValue, _windowY = int.MinValue;
    private bool _movePending;
    private int _pendingX, _pendingY;

    public OverlayService(AppLogger logger)
    {
        _logger = logger;
        _textFieldProbe = new TextFieldProbe(logger);
        var ready = new ManualResetEventSlim();
        _thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "Pointer label" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait();
        ready.Dispose();
    }

    /// <summary>Updates what is shown. <paramref name="active"/> false hides the label and removes the mouse hook.</summary>
    public void Update(bool active, BadgeStyle? badge, OverlayOptions options) => Post(() => ApplyState(active, badge, options));

    /// <summary>Starts the "briefly after switching" window.</summary>
    public void NotifyLanguageSwitched() => Post(() =>
    {
        _transientUntil = DateTime.UtcNow.AddSeconds(_options.AfterSwitchSeconds);
        Refresh();
    });

    private void Post(Action action)
    {
        if (_disposed || _dispatcher is null) return;
        _dispatcher.BeginInvoke(action);
    }

    private void Run(ManualResetEventSlim ready)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _dispatcher.UnhandledException += (_, e) =>
        {
            _logger.Error("Pointer label error", e.Exception);
            e.Handled = true;
        };
        try
        {
            _window = new OverlayWindow();
            _pollTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = TimeSpan.FromMilliseconds(50) };
            _pollTimer.Tick += (_, _) => OnPoll();
            _fadeTimer = new DispatcherTimer(DispatcherPriority.Render, _dispatcher) { Interval = TimeSpan.FromMilliseconds(15) };
            _fadeTimer.Tick += (_, _) => OnFade();
            _hookProc = HookCallback;
            _processMove = ProcessMove;
        }
        catch (Exception ex)
        {
            _logger.Error("Could not create the pointer label window", ex);
            _window = null;
        }
        finally
        {
            ready.Set();
        }
        Dispatcher.Run();
    }

    private void ApplyState(bool active, BadgeStyle? badge, OverlayOptions options)
    {
        if (_window is null) return;
        _options = options;
        if (badge != _badge)
        {
            _badge = badge;
            _rendered = null;
        }
        _active = active && badge is not null;
        if (_active)
        {
            InstallHook();
            _pollTimer!.Start();
            SyncPointer(includePosition: true);
            _fullScreen = QueryFullScreen();
        }
        else
        {
            RemoveHook();
            _pollTimer!.Stop();
        }
        Refresh();
    }

    private void InstallHook()
    {
        if (_hook != IntPtr.Zero) return;
        _hook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _hookProc!, NativeMethods.GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
        {
            // Without the hook the label still follows the pointer through polling, just less smoothly.
            _logger.Error($"Could not install the pointer-move hook (Win32 error {Marshal.GetLastWin32Error()}); using polling");
            _pollTimer!.Interval = TimeSpan.FromMilliseconds(16);
        }
        else
        {
            _pollTimer!.Interval = TimeSpan.FromMilliseconds(50);
        }
    }

    private void RemoveHook()
    {
        if (_hook == IntPtr.Zero) return;
        NativeMethods.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // Keep this minimal: a slow low-level hook delays every mouse event in the system.
        if (nCode >= 0 && wParam == NativeMethods.WM_MOUSEMOVE)
        {
            _pendingX = Marshal.ReadInt32(lParam);
            _pendingY = Marshal.ReadInt32(lParam, 4);
            if (!_movePending)
            {
                _movePending = true;
                _dispatcher!.BeginInvoke(DispatcherPriority.Input, _processMove!);
            }
        }
        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private void ProcessMove()
    {
        _movePending = false;
        if (!_active) return;
        _pointer = new NativeMethods.POINT(_pendingX, _pendingY);
        _hasPointer = true;
        LeaveCaretIfMouseMoved();
        SyncPointer(includePosition: false);
        Refresh();
    }

    private void OnPoll()
    {
        if (!_active) return;
        if (++_tick % 10 == 0)
        {
            _fullScreen = QueryFullScreen();
            _monitor = IntPtr.Zero; // re-read monitor bounds/DPI in case display settings changed
            if (_shown) _window!.BringToTop();
        }
        SyncPointer(includePosition: true);
        SyncCaret();
        Refresh();
    }

    /// <summary>
    /// Moves the label to the text caret when typing starts and back to the pointer when the mouse moves.
    /// Typing is seen as input that is not a mouse move or a click, so no keyboard hook is needed, and the
    /// caret is only asked for when the label could actually be shown there.
    /// </summary>
    private void SyncCaret()
    {
        var mouseMoved = _pointer.X != _polledPointer.X || _pointer.Y != _polledPointer.Y;
        _polledPointer = _pointer;
        var input = new NativeMethods.LASTINPUTINFO { cbSize = Marshal.SizeOf<NativeMethods.LASTINPUTINFO>() };
        var inputTick = NativeMethods.GetLastInputInfo(ref input) ? input.dwTime : _lastInput;
        var otherInput = inputTick != _lastInput && !mouseMoved;
        _lastInput = inputTick;
        // Down now, or pressed since the last check.
        static bool Pressed(int key) => (NativeMethods.GetAsyncKeyState(key) & 0x8001) != 0;
        var buttons = Pressed(NativeMethods.VK_LBUTTON) | Pressed(NativeMethods.VK_RBUTTON) | Pressed(NativeMethods.VK_MBUTTON);

        var allowed = _options.ShowAtCaret
            && !(_options.HideInFullScreen && _fullScreen)
            && (_options.Visibility != BadgeVisibility.AfterSwitch || DateTime.UtcNow < _transientUntil);
        if (!allowed)
        {
            _atCaret = false;
            return;
        }

        LeaveCaretIfMouseMoved();
        var begin = !_atCaret && !mouseMoved && ((otherInput && !buttons) || !_pointerShowing);
        if (!_atCaret && !begin) return;
        if (TryGetCaret(out var found))
        {
            _caret = found;
            _caretSeen = DateTime.UtcNow;
            if (!_atCaret)
            {
                _atCaret = true;
                _caretFrom = _pointer;
            }
        }
        else if (DateTime.UtcNow - _caretSeen > TimeSpan.FromMilliseconds(700))
        {
            _atCaret = false; // a short gap in the app's answers must not make the label flicker
        }
    }

    private void LeaveCaretIfMouseMoved()
    {
        if (_atCaret && (Math.Abs(_pointer.X - _caretFrom.X) > 4 || Math.Abs(_pointer.Y - _caretFrom.Y) > 4)) _atCaret = false;
    }

    /// <summary>
    /// Screen rectangle of the text caret in the foreground app. Classic controls report it through the GUI thread
    /// info; browsers and many other apps through the accessibility caret object. False when the app reports neither.
    /// </summary>
    private static bool TryGetCaret(out NativeMethods.RECT caret)
    {
        caret = default;
        var info = new NativeMethods.GUITHREADINFO { cbSize = Marshal.SizeOf<NativeMethods.GUITHREADINFO>() };
        if (!NativeMethods.GetGUIThreadInfo(0, ref info)) return false;
        if (info.hwndCaret != IntPtr.Zero && info.rcCaret.Bottom > info.rcCaret.Top)
        {
            var topLeft = new NativeMethods.POINT(info.rcCaret.Left, info.rcCaret.Top);
            var bottomRight = new NativeMethods.POINT(info.rcCaret.Right, info.rcCaret.Bottom);
            if (!NativeMethods.ClientToScreen(info.hwndCaret, ref topLeft) || !NativeMethods.ClientToScreen(info.hwndCaret, ref bottomRight)) return false;
            caret = new NativeMethods.RECT { Left = topLeft.X, Top = topLeft.Y, Right = bottomRight.X, Bottom = bottomRight.Y };
            return true;
        }

        var target = info.hwndFocus != IntPtr.Zero ? info.hwndFocus : info.hwndActive;
        if (target == IntPtr.Zero || NativeMethods.IsHungAppWindow(target)) return false;
        object? accessible = null;
        try
        {
            var iid = NativeMethods.IID_IAccessible;
            if (NativeMethods.AccessibleObjectFromWindow(target, NativeMethods.OBJID_CARET, ref iid, out accessible) != 0) return false;
            if (accessible is not Accessibility.IAccessible caretObject) return false;
            caretObject.accLocation(out var left, out var top, out var width, out var height, 0);
            if (height <= 0) return false;
            caret = new NativeMethods.RECT { Left = left, Top = top, Right = left + Math.Max(width, 1), Bottom = top + height };
            return true;
        }
        catch
        {
            return false; // The app doesn't expose a caret, or went away mid-call.
        }
        finally
        {
            if (accessible is not null && Marshal.IsComObject(accessible)) Marshal.ReleaseComObject(accessible);
        }
    }

    private void SyncPointer(bool includePosition)
    {
        var info = new NativeMethods.CURSORINFO { cbSize = Marshal.SizeOf<NativeMethods.CURSORINFO>() };
        if (!NativeMethods.GetCursorInfo(ref info)) return;
        _pointerShowing = (info.flags & NativeMethods.CURSOR_SHOWING) != 0;
        _pointerOverText = info.hCursor != IntPtr.Zero && info.hCursor == NativeMethods.LoadCursor(IntPtr.Zero, NativeMethods.IDC_IBEAM);
        if (!_pointerOverText && _pointerShowing && _active && _options.Visibility == BadgeVisibility.OverText)
        {
            _pointerOverText = _textFieldProbe.IsOverText(info.ptScreenPos);
        }
        if (includePosition)
        {
            _pointer = info.ptScreenPos;
            _hasPointer = true;
        }
    }

    private static bool QueryFullScreen()
    {
        // QUNS_BUSY (2), QUNS_RUNNING_D3D_FULL_SCREEN (3) and QUNS_PRESENTATION_MODE (4) all mean a full-screen app or presentation.
        return NativeMethods.SHQueryUserNotificationState(out var state) == 0 && state is 2 or 3 or 4;
    }

    private bool ShouldShow()
    {
        if (!_active || !_hasPointer || _badge is null) return false;
        if (_options.HideInFullScreen && _fullScreen) return false;
        if (_options.HideWhenPointerHidden && !_pointerShowing && !_atCaret) return false;
        return _options.Visibility switch
        {
            BadgeVisibility.OverText => _pointerOverText || _atCaret,
            BadgeVisibility.AfterSwitch => DateTime.UtcNow < _transientUntil,
            _ => true
        };
    }

    private void Refresh()
    {
        if (_window is null) return;
        var visible = ShouldShow();
        if (visible) Reposition();
        FadeTo(visible ? (byte)Math.Round(Math.Clamp(_options.Opacity, 0.2, 1) * 255) : (byte)0);
    }

    private void Reposition()
    {
        // At the caret the label sits just below and to the right of it, whatever the pointer placement is.
        int anchorX = _atCaret ? _caret.Right : _pointer.X, anchorY = _atCaret ? _caret.Bottom : _pointer.Y;
        UpdateMonitor(new NativeMethods.POINT(anchorX, anchorY));
        var scale = _monitorScale;
        if (_rendered is null || Math.Abs(_renderedScale - scale) > 0.001)
        {
            _rendered = BadgeRenderer.Render(_badge!, scale);
            _renderedScale = scale;
            _bitmapDirty = true;
        }

        var badge = _rendered;
        var position = _atCaret ? BadgePosition.BottomRight : _options.Position;
        double width = badge.ContentWidth, height = badge.ContentHeight;
        double offsetX = (_atCaret ? CaretGap : _options.OffsetX) * scale, offsetY = (_atCaret ? CaretGap : _options.OffsetY) * scale;
        var placed = BadgeLayout.Place(position, anchorX, anchorY, width, height, offsetX, offsetY);
        double x = placed.X, y = placed.Y;
        var bounds = _monitorBounds;

        // Flip to the other side of the pointer near screen edges, then keep the label fully on screen.
        if (x + width > bounds.Right && BadgeLayout.IsRight(position)) x = anchorX - offsetX - width;
        else if (x < bounds.Left && BadgeLayout.IsLeft(position)) x = anchorX + offsetX;
        if (y + height > bounds.Bottom && BadgeLayout.IsBottom(position)) y = anchorY - offsetY - height;
        else if (y < bounds.Top && BadgeLayout.IsTop(position)) y = anchorY + offsetY;
        x = Math.Clamp(x, bounds.Left, Math.Max(bounds.Left, bounds.Right - width));
        y = Math.Clamp(y, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - height));

        var windowX = (int)Math.Round(x) - badge.ContentX;
        var windowY = (int)Math.Round(y) - badge.ContentY;
        if (_bitmapDirty)
        {
            _window!.SetBitmap(badge, windowX, windowY, _alpha);
            _bitmapDirty = false;
        }
        else if (windowX != _windowX || windowY != _windowY)
        {
            _window!.Move(windowX, windowY);
        }
        _windowX = windowX;
        _windowY = windowY;
    }

    private void UpdateMonitor(NativeMethods.POINT anchor)
    {
        var monitor = NativeMethods.MonitorFromPoint(anchor, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (monitor == _monitor && monitor != IntPtr.Zero) return;
        _monitor = monitor;
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (NativeMethods.GetMonitorInfo(monitor, ref info)) _monitorBounds = info.rcMonitor;
        _monitorScale = NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 && dpiX > 0 ? dpiX / 96.0 : 1;
    }

    private void FadeTo(byte target)
    {
        _targetAlpha = target;
        if (target > 0 && !_shown)
        {
            _window!.Show();
            _shown = true;
        }
        if (_alpha != target && !_fadeTimer!.IsEnabled) _fadeTimer.Start();
    }

    private void OnFade()
    {
        if (_alpha < _targetAlpha) _alpha = (byte)Math.Min(_targetAlpha, _alpha + FadeInStep);
        else if (_alpha > _targetAlpha) _alpha = (byte)Math.Max(_targetAlpha, _alpha - FadeOutStep);
        _window!.SetAlpha(_alpha);
        if (_alpha != _targetAlpha) return;
        _fadeTimer!.Stop();
        if (_alpha == 0 && _shown)
        {
            _window.Hide();
            _shown = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var dispatcher = _dispatcher;
        if (dispatcher is null) return;
        try
        {
            dispatcher.Invoke(() =>
            {
                RemoveHook();
                _pollTimer?.Stop();
                _fadeTimer?.Stop();
                _textFieldProbe.Dispose();
                _window?.Dispose();
                _window = null;
            }, DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            _logger.Error("Pointer label did not shut down cleanly", ex);
        }
        dispatcher.InvokeShutdown();
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    /// <summary>Topmost, click-through, never-activated popup painted with UpdateLayeredWindow.</summary>
    private sealed class OverlayWindow : Forms.NativeWindow, IDisposable
    {
        public OverlayWindow()
        {
            CreateHandle(new Forms.CreateParams
            {
                Caption = "Language Cursor label",
                Style = NativeMethods.WS_POPUP,
                ExStyle = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW
                          | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOPMOST,
                Width = 1,
                Height = 1
            });
        }

        protected override void WndProc(ref Forms.Message m)
        {
            switch (m.Msg)
            {
                case NativeMethods.WM_NCHITTEST:
                    m.Result = NativeMethods.HTTRANSPARENT;
                    return;
                case NativeMethods.WM_MOUSEACTIVATE:
                    m.Result = NativeMethods.MA_NOACTIVATE;
                    return;
                default:
                    base.WndProc(ref m);
                    return;
            }
        }

        public void SetBitmap(RenderedBadge badge, int x, int y, byte alpha)
        {
            var screen = NativeMethods.GetDC(IntPtr.Zero);
            var memory = NativeMethods.CreateCompatibleDC(screen);
            var header = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = badge.PixelWidth,
                biHeight = -badge.PixelHeight, // top-down rows, matching RenderTargetBitmap
                biPlanes = 1,
                biBitCount = 32
            };
            var bitmap = NativeMethods.CreateDIBSection(screen, ref header, 0, out var bits, IntPtr.Zero, 0);
            try
            {
                if (bitmap == IntPtr.Zero) return;
                Marshal.Copy(badge.Pixels, 0, bits, badge.Pixels.Length);
                var previous = NativeMethods.SelectObject(memory, bitmap);
                var position = new NativeMethods.POINT(x, y);
                var size = new NativeMethods.SIZE(badge.PixelWidth, badge.PixelHeight);
                var source = new NativeMethods.POINT(0, 0);
                var blend = Blend(alpha);
                NativeMethods.UpdateLayeredWindow(Handle, screen, ref position, ref size, memory, ref source, 0, ref blend, NativeMethods.ULW_ALPHA);
                NativeMethods.SelectObject(memory, previous);
            }
            finally
            {
                if (bitmap != IntPtr.Zero) NativeMethods.DeleteObject(bitmap);
                NativeMethods.DeleteDC(memory);
                NativeMethods.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        public void SetAlpha(byte alpha)
        {
            var blend = Blend(alpha);
            NativeMethods.UpdateLayeredWindowAlpha(Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref blend, NativeMethods.ULW_ALPHA);
        }

        public void Move(int x, int y) =>
            NativeMethods.SetWindowPos(Handle, IntPtr.Zero, x, y, 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER);

        public void BringToTop() =>
            NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER);

        public void Show()
        {
            NativeMethods.ShowWindow(Handle, NativeMethods.SW_SHOWNOACTIVATE);
            BringToTop();
        }

        public void Hide() => NativeMethods.ShowWindow(Handle, NativeMethods.SW_HIDE);

        public void Dispose() => DestroyHandle();

        private static NativeMethods.BLENDFUNCTION Blend(byte alpha) => new()
        {
            BlendOp = NativeMethods.AC_SRC_OVER,
            SourceConstantAlpha = alpha,
            AlphaFormat = NativeMethods.AC_SRC_ALPHA
        };
    }
}
