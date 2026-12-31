using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace StreamRecorder.App.Services;

/// <summary>Win32 helpers for the borderless main window.</summary>
internal static class NativeWindow
{
    private const int WmGetMinMaxInfo = 0x0024;
    private const int WmNcLButtonDown = 0x00A1;
    private const int WmNcRButtonDown = 0x00A4;
    private const int WmNcMButtonDown = 0x00A7;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    private const int MonitorDefaultToNearest = 2;
    private const int MonitorDefaultToNull = 0;
    private const int SmCxSmIcon = 49;

    /// <summary>Windows 11 rounded corners. Quietly does nothing on Windows 10.</summary>
    public static void UseRoundedCorners(IntPtr hwnd)
    {
        var preference = DwmwcpRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
    }

    /// <summary>
    /// Keeps a maximized borderless window inside the work area of its monitor
    /// (otherwise it overflows by the invisible resize border and goes under the taskbar).
    /// </summary>
    public static void FitMaximizedToWorkArea(HwndSource source)
    {
        source.AddHook(static (IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg != WmGetMinMaxInfo) return IntPtr.Zero;
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                mmi.MaxPosition = new Point { X = info.Work.Left - info.Monitor.Left, Y = info.Work.Top - info.Monitor.Top };
                mmi.MaxSize = new Point { X = info.Work.Right - info.Work.Left, Y = info.Work.Bottom - info.Work.Top };
                Marshal.StructureToPtr(mmi, lParam, true);
            }
            return IntPtr.Zero;
        });
    }

    /// <summary>
    /// Calls <paramref name="pressed"/> for a mouse press on the frame (title band, resize edges). WPF raises no mouse event
    /// for those. The message is left alone, so dragging, maximising and the system menu work as before.
    /// </summary>
    public static void OnFramePress(HwndSource source, Action pressed)
    {
        source.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg is WmNcLButtonDown or WmNcRButtonDown or WmNcMButtonDown) pressed();
            return IntPtr.Zero;
        });
    }

    /// <summary>True when the middle of the window's title strip lies on a monitor, so the user can still grab it.</summary>
    public static bool IsTitleStripOnScreen(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var rect)) return true;
        var centre = (rect.Left + rect.Right) / 2;
        var strip = new Rect { Left = centre - 50, Right = centre + 50, Top = rect.Top, Bottom = rect.Top + 40 };
        return MonitorFromRect(ref strip, MonitorDefaultToNull) != IntPtr.Zero;
    }

    /// <summary>Width of a small icon (tray icon) in pixels at the current DPI.</summary>
    public static int SmallIconSize() => GetSystemMetrics(SmCxSmIcon);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo { public Point Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor, Work; public int Flags; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref Rect rect, int flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
