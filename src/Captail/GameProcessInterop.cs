using System.Runtime.InteropServices;
using System.Text;
using Captail.Interop;

namespace Captail;

internal static class GameProcessInterop
{
    internal delegate void WinEventProc(nint hook, uint eventType, nint window, int objectId, int childId, uint threadId, uint time);
    private delegate bool EnumWindowsProc(nint window, nint data);
    [DllImport("user32.dll")] internal static extern nint SetWinEventHook(uint minimum, uint maximum, nint module,
        WinEventProc callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] internal static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint QueryDosDevice(string device, StringBuilder target, int capacity);

    internal static IReadOnlyList<CaptureInterop.ForegroundAppInfo> GameWindows(IReadOnlySet<uint> processIds)
    {
        var result = new List<CaptureInterop.ForegroundAppInfo>();
        EnumWindows((window, _) =>
        {
            if (IsWindowVisible(window) && GetWindow(window, 4) == 0 &&
                GetWindowThreadProcessId(window, out uint id) != 0 && processIds.Contains(id))
            {
                CaptureInterop.ForegroundAppInfo info = CaptureInterop.WindowApplication(window);
                if (info.WindowClass.Length > 0 && info.Title.Length > 0) result.Add(info);
            }
            return true;
        }, 0);
        return result;
    }

    internal static bool StillSameWindow(CaptureInterop.ForegroundAppInfo target)
    {
        if (target.Window == 0) return false;
        CaptureInterop.ForegroundAppInfo live = CaptureInterop.WindowApplication(target.Window);
        return live.ProcessId != 0 && live.ProcessId == target.ProcessId && live.CreationTime == target.CreationTime &&
            live.FullPath.Equals(target.FullPath, StringComparison.OrdinalIgnoreCase);
    }

    internal static string DevicePathToDosPath(string devicePath)
    {
        if (!devicePath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return GameClassifier.NormalizePath(devicePath);
        foreach (string drive in Environment.GetLogicalDrives())
        {
            var buffer = new StringBuilder(32768);
            if (QueryDosDevice(drive[..2], buffer, buffer.Capacity) == 0) continue;
            string prefix = buffer.ToString();
            if (devicePath.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase))
                return GameClassifier.NormalizePath(drive[..2] + devicePath[prefix.Length..]);
        }
        return "";
    }
}
