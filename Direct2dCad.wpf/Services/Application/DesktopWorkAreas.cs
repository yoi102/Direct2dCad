using System.Runtime.InteropServices;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.wpf.Services.Application;

/// <summary>The working areas of the connected monitors, in a single consistent WPF coordinate space.</summary>
internal static class DesktopWorkAreas
{
    private const uint PrimaryMonitorFlag = 1;

    internal readonly record struct MonitorWorkArea(int Left, int Top, int Right, int Bottom, uint Dpi, bool IsPrimary);

    public static IReadOnlyList<CadScreenWorkArea> Get() => ToUniformDipAreas(GetMonitors());

    /// <summary>
    /// Converts physical virtual-screen work areas into one uniform DIP coordinate space using the primary
    /// monitor's DPI scale. Dividing each monitor's shared virtual-screen origin by its own DPI would introduce
    /// overlaps or phantom gaps whenever connected monitors have different DPI scales.
    /// </summary>
    internal static IReadOnlyList<CadScreenWorkArea> ToUniformDipAreas(IReadOnlyList<MonitorWorkArea> monitors)
    {
        if (monitors.Count == 0)
            return [];
        var primary = monitors.FirstOrDefault(monitor => monitor.IsPrimary, monitors[0]);
        var scale = primary.Dpi > 0 ? primary.Dpi / 96.0 : 1.0;
        return ToDipAreasForScale(monitors, scale);
    }

    /// <summary>
    /// Converts physical virtual-screen work areas into the uniform DIP coordinate space of a window at
    /// <paramref name="dpiScale"/>, so a live PerMonitorV2 floating window on a secondary-DPI monitor is
    /// evaluated in its own WPF coordinate space without introducing overlaps or phantom gaps.
    /// </summary>
    internal static IReadOnlyList<CadScreenWorkArea> ToDipAreasForScale(
        IReadOnlyList<MonitorWorkArea> monitors, double dpiScale)
    {
        if (monitors.Count == 0)
            return [];
        var scale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1.0;
        return monitors
            .Select(monitor => new CadScreenWorkArea(
                new(monitor.Left / scale, monitor.Top / scale, (monitor.Right - monitor.Left) / scale, (monitor.Bottom - monitor.Top) / scale),
                monitor.IsPrimary))
            .ToArray();
    }

    internal static IReadOnlyList<MonitorWorkArea> GetMonitors()
    {
        var systemDpi = GetDpiForSystem();
        var monitors = new List<MonitorWorkArea>();
        MonitorEnumProc callback = (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfoW(monitor, ref info))
            {
                var dpi = GetDpiForMonitor(monitor, EffectiveDpi, out var dpiX, out _) == 0 && dpiX > 0 ? dpiX : systemDpi;
                var work = info.Work;
                monitors.Add(new(work.Left, work.Top, work.Right, work.Bottom, dpi, (info.Flags & PrimaryMonitorFlag) != 0));
            }
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return monitors;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr deviceContext, IntPtr bounds, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr deviceContext, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    private const int EffectiveDpi = 0;

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
}
