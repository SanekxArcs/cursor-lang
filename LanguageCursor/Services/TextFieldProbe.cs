using System.Runtime.InteropServices;
using LanguageCursor.Native;

namespace LanguageCursor.Services;

/// <summary>
/// Tells whether a text field is under the pointer in the top bars of File Explorer. They live in a WinUI island where
/// the system pointer keeps switching between the arrow and the I-beam, or stays an arrow, so its shape is no use there.
/// UI Automation is asked instead. The answer comes from Explorer and can be slow, so it is fetched on a separate
/// thread and the label never waits for it.
/// </summary>
internal sealed class TextFieldProbe(AppLogger logger) : IDisposable
{
    private const long MovedIntervalMs = 100;
    private const long RestingIntervalMs = 500;
    private const long AnswerLifetimeMs = 1500;

    private readonly AutoResetEvent _wake = new(false);
    private readonly object _lock = new();
    private Thread? _thread;
    private volatile bool _stopped;

    // Guarded by _lock.
    private NativeMethods.POINT _requested;
    private bool _isText;
    private System.Windows.Rect _field;
    private long _answeredAt;

    // Touched only by the caller's thread.
    private NativeMethods.POINT _asked = new(int.MinValue, int.MinValue);
    private long _askedAt;

    /// <summary>
    /// The last known answer for this point. Asks again when the pointer has moved, and now and then while it rests,
    /// because the field under it can appear or go away.
    /// </summary>
    public bool IsOverText(NativeMethods.POINT point)
    {
        if (_stopped || !IsExplorerIsland(point)) return false;
        if (_thread is null)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "Text field probe" };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        var now = Environment.TickCount64;
        var moved = point.X != _asked.X || point.Y != _asked.Y;
        lock (_lock)
        {
            if (now - _askedAt >= (moved ? MovedIntervalMs : RestingIntervalMs))
            {
                _askedAt = now;
                _asked = point;
                _requested = point;
                _wake.Set();
            }
            return _isText && _field.Contains(point.X, point.Y) && now - _answeredAt < AnswerLifetimeMs;
        }
    }

    private static bool IsExplorerIsland(NativeMethods.POINT point)
    {
        var window = NativeMethods.WindowFromPoint(point);
        if (window == IntPtr.Zero) return false;
        var root = NativeMethods.GetAncestor(window, NativeMethods.GA_ROOT);
        if (NativeMethods.GetClassName(root) != "CabinetWClass") return false;
        for (; window != IntPtr.Zero && window != root; window = NativeMethods.GetAncestor(window, NativeMethods.GA_PARENT))
        {
            if (NativeMethods.GetClassName(window) == "Microsoft.UI.Content.DesktopChildSiteBridge") return true;
        }
        return false;
    }

    private void Run()
    {
        UiAutomation.IUIAutomation automation;
        try
        {
            automation = UiAutomation.Create();
        }
        catch (Exception ex)
        {
            logger.Error("UI Automation is not available; the label can't recognize File Explorer text fields", ex);
            return;
        }

        while (true)
        {
            _wake.WaitOne();
            if (_stopped) return;
            NativeMethods.POINT point;
            lock (_lock) point = _requested;

            var isText = TryGetTextField(automation, point, out var field);
            lock (_lock)
            {
                _isText = isText;
                _field = field;
                _answeredAt = Environment.TickCount64;
            }
        }
    }

    private static bool TryGetTextField(UiAutomation.IUIAutomation automation, NativeMethods.POINT point, out System.Windows.Rect field)
    {
        field = System.Windows.Rect.Empty;
        UiAutomation.IUIAutomationElement? element = null;
        try
        {
            if (automation.ElementFromPoint(point, out element) != 0 || element is null) return false;
            if (element.GetCurrentPropertyValue(UiAutomation.ControlTypePropertyId, out var type) != 0
                || type is not UiAutomation.EditControlTypeId) return false;
            if (element.GetCurrentPropertyValue(UiAutomation.BoundingRectanglePropertyId, out var bounds) != 0
                || bounds is not double[] { Length: 4 } box) return false;
            field = new System.Windows.Rect(box[0], box[1], Math.Max(box[2], 0), Math.Max(box[3], 0));
            return true;
        }
        catch
        {
            return false; // The window went away or did not answer. The next request tries again.
        }
        finally
        {
            if (element is not null) Marshal.ReleaseComObject(element);
        }
    }

    /// <summary>Doesn't wait for the thread: Explorer may be slow to answer, and a background thread can't block exit.</summary>
    public void Dispose()
    {
        _stopped = true;
        _wake.Set();
    }
}
