using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LocalWhiteboard;

internal static class StartupWindowBounds
{
    private const uint NearestMonitor = 2;
    private const uint KeepActivationAndOrder = 0x0004 | 0x0010 | 0x0200;

    internal static void Fit(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (!TryGetWorkArea(handle, out var work) || !GetWindowRect(handle, out var nativeBounds))
            return;

        var opening = nativeBounds.ToRect();
        var fitted = FitBounds(opening, work);
        if (fitted == opening)
            return;

        // Both rectangles use screen pixels. Translate only the WPF minimum size to device-independent units.
        var dpi = GetDpiForWindow(handle);
        if (dpi != 0)
        {
            window.MinWidth = Math.Min(window.MinWidth, Math.Floor(work.Width * 96d / dpi));
            window.MinHeight = Math.Min(window.MinHeight, Math.Floor(work.Height * 96d / dpi));
        }
        _ = SetWindowPos(handle, 0, fitted.X, fitted.Y, fitted.Width, fitted.Height, KeepActivationAndOrder);
    }

    internal static Size? GetWorkAreaSize(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var dpi = GetDpiForWindow(handle);
        if (dpi == 0 || !TryGetWorkArea(handle, out var work))
            return null;

        return new Size(Math.Floor(work.Width * 96d / dpi), Math.Floor(work.Height * 96d / dpi));
    }

    private static bool TryGetWorkArea(nint handle, out Int32Rect work)
    {
        work = default;
        if (handle == 0)
            return false;
        var monitor = MonitorFromWindow(handle, NearestMonitor);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info))
            return false;

        work = info.Work.ToRect();
        return work.Width > 0 && work.Height > 0;
    }

    internal static Int32Rect FitBounds(Int32Rect opening, Int32Rect work)
    {
        if (opening.X >= work.X && opening.Y >= work.Y &&
            (long)opening.X + opening.Width <= (long)work.X + work.Width &&
            (long)opening.Y + opening.Height <= (long)work.Y + work.Height)
            return opening;

        var width = Math.Min(opening.Width, work.Width);
        var height = Math.Min(opening.Height, work.Height);
        return new Int32Rect(work.X + (work.Width - width) / 2, work.Y + (work.Height - height) / 2, width, height);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly Int32Rect ToRect() => new(Left, Top, Right - Left, Bottom - Top);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out NativeRect bounds);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}
