using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Captail.Interop;

internal static class CaptureInterop
{
    private delegate bool MonitorEnumProc(nint monitor, nint hdc, ref Rect rect, nint data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(
        nint hdc,
        nint clip,
        MonitorEnumProc callback,
        nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfoNative info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(
        string? device,
        uint deviceNumber,
        ref DisplayDevice displayDevice,
        uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder text, int count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder text, int count);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(
        nint window,
        out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        internal int Left;
        internal int Top;
        internal int Right;
        internal int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoNative
    {
        internal uint Size;
        internal Rect Monitor;
        internal Rect Work;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        internal string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        internal uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        internal string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        internal string DeviceString;
        internal uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        internal string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        internal string DeviceKey;
    }

    private const uint EddGetDeviceInterfaceName = 1;
    private const uint MonitorDefaultToNearest = 2;
    private const uint MonitorInfoPrimary = 1;

    public sealed record MonitorInfo(
        nint Handle,
        int Width,
        int Height,
        int Index,
        string DeviceId,
        int Left,
        int Top);

    public sealed record ForegroundAppInfo(
        string Executable,
        string FullPath,
        bool IsFullscreen)
    {
        public nint Window { get; init; }
        public string Title { get; init; } = "";
        public string WindowClass { get; init; } = "";
        public uint ProcessId { get; init; }
        public long CreationTime { get; init; }
    }

    public static List<MonitorInfo> EnumerateMonitors()
    {
        var monitors = new List<MonitorInfo>();
        EnumDisplayMonitors(0, 0, (nint monitor, nint _, ref Rect rect, nint _) =>
        {
            string deviceId = "";
            var monitorInfo = new MonitorInfoNative
            {
                Size = (uint)Marshal.SizeOf<MonitorInfoNative>(),
                Device = "",
            };
            if (GetMonitorInfo(monitor, ref monitorInfo))
            {
                var display = new DisplayDevice
                {
                    Size = (uint)Marshal.SizeOf<DisplayDevice>(),
                    DeviceName = "",
                    DeviceString = "",
                    DeviceId = "",
                    DeviceKey = "",
                };
                if (EnumDisplayDevices(
                        monitorInfo.Device,
                        0,
                        ref display,
                        EddGetDeviceInterfaceName))
                {
                    deviceId = display.DeviceId;
                }
            }

            monitors.Add(new MonitorInfo(
                monitor,
                rect.Right - rect.Left,
                rect.Bottom - rect.Top,
                monitors.Count,
                deviceId,
                rect.Left,
                rect.Top));
            return true;
        }, 0);
        return monitors;
    }

    internal static nint FindSecondaryMonitor()
    {
        nint secondary = 0;
        EnumDisplayMonitors(0, 0, (nint monitor, nint _, ref Rect bounds, nint _) =>
        {
            var info = new MonitorInfoNative
            {
                Size = (uint)Marshal.SizeOf<MonitorInfoNative>(),
                Device = "",
            };
            if (bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top ||
                !GetMonitorInfo(monitor, ref info) || (info.Flags & MonitorInfoPrimary) != 0)
            {
                return true;
            }

            secondary = monitor;
            return false;
        }, 0);
        return secondary;
    }

    public static string ForegroundExecutable()
        => ForegroundApplication().Executable;

    public static ForegroundAppInfo ForegroundApplication()
    {
        nint window = GetForegroundWindow();
        ForegroundAppInfo info = WindowApplication(window);
        return GetForegroundWindow() == window ? info : new ForegroundAppInfo("", "", false);
    }

    internal static ForegroundAppInfo WindowApplication(nint window)
    {
        if (window == 0 || GetWindowThreadProcessId(window, out uint processId) == 0)
            return new ForegroundAppInfo("", "", false);
        try
        {
            using var process = ProcessNative.OpenProcess(ProcessNative.ProcessQueryLimitedInformation, false, processId);
            if (process.IsInvalid) return new ForegroundAppInfo("", "", false);
            string fullPath = ProcessSnapshot.QueryExecutablePath(process);
            string executable = System.IO.Path.GetFileName(fullPath);
            ProcessNative.GetProcessTimes(process, out ProcessNative.FileTime creation, out _, out _, out _);

            var title = new StringBuilder(1025);
            var windowClass = new StringBuilder(256);
            int titleLength = GetWindowText(window, title, title.Capacity);
            int classLength = GetClassName(window, windowClass, windowClass.Capacity);
            if (GetWindowThreadProcessId(window, out uint currentId) == 0 || currentId != processId)
                return new ForegroundAppInfo("", "", false);
            return new ForegroundAppInfo(
                executable,
                fullPath,
                CoversMonitor(window))
            {
                Window = window,
                Title = titleLength > 0 ? title.ToString() : "",
                WindowClass = classLength > 0 ? windowClass.ToString() : "",
                ProcessId = processId,
                CreationTime = unchecked((long)(((ulong)creation.HighDateTime << 32) | creation.LowDateTime)),
            };
        }
        catch (Exception exception) when (
            exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return new ForegroundAppInfo("", "", false);
        }
    }

    private static bool CoversMonitor(nint window)
    {
        if (!GetWindowRect(window, out Rect windowRect))
            return false;

        nint monitor = MonitorFromWindow(window, MonitorDefaultToNearest);
        var monitorInfo = new MonitorInfoNative
        {
            Size = (uint)Marshal.SizeOf<MonitorInfoNative>(),
            Device = "",
        };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref monitorInfo))
            return false;

        const int tolerance = 2;
        return windowRect.Left <= monitorInfo.Monitor.Left + tolerance &&
               windowRect.Top <= monitorInfo.Monitor.Top + tolerance &&
               windowRect.Right >= monitorInfo.Monitor.Right - tolerance &&
               windowRect.Bottom >= monitorInfo.Monitor.Bottom - tolerance;
    }

}
