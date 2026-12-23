using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using MiniCam.Models;
using MiniCam.Native;

namespace MiniCam.Services;

public sealed class WindowEnumerationService
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow"
    };

    public List<WindowTarget> GetCapturableWindows()
    {
        var results = new List<WindowTarget>();
        uint currentPid = (uint)Environment.ProcessId;

        Win32.EnumWindows((hwnd, _) =>
        {
            if (!Win32.IsWindowVisible(hwnd) || Win32.IsIconic(hwnd))
                return true;

            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == currentPid || pid == 0)
                return true;

            int exStyle = Win32.GetWindowLong(hwnd, Win32.GWL_EXSTYLE);
            if ((exStyle & Win32.WS_EX_TOOLWINDOW) != 0 || (exStyle & Win32.WS_EX_TRANSPARENT) != 0)
                return true;

            if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            int titleLen = Win32.GetWindowTextLength(hwnd);
            if (titleLen <= 0)
                return true;

            var classSb = new StringBuilder(128);
            Win32.GetClassName(hwnd, classSb, classSb.Capacity);
            var className = classSb.ToString();
            if (IgnoredClasses.Contains(className))
                return true;

            if (!TryGetVisibleRect(hwnd, out var rect))
                return true;

            if (rect.Width < 80 || rect.Height < 50)
                return true;

            var titleSb = new StringBuilder(titleLen + 1);
            Win32.GetWindowText(hwnd, titleSb, titleSb.Capacity);
            var title = titleSb.ToString().Trim();
            if (string.IsNullOrEmpty(title))
                return true;

            uint effectivePid = pid;
            string procName = string.Empty;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;

                // UWP apps are hosted inside ApplicationFrameHost; resolve real child app PID for audio capture
                if (procName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                {
                    uint childAppPid = 0;
                    Win32.EnumChildWindows(hwnd, (childHwnd, _) =>
                    {
                        Win32.GetWindowThreadProcessId(childHwnd, out uint cpid);
                        if (cpid != 0 && cpid != pid)
                        {
                            childAppPid = cpid;
                            return false;
                        }
                        return true;
                    }, nint.Zero);

                    if (childAppPid != 0)
                    {
                        effectivePid = childAppPid;
                        try
                        {
                            using var childProc = Process.GetProcessById((int)childAppPid);
                            procName = childProc.ProcessName;
                        }
                        catch { }
                    }
                }
            }
            catch
            {
                // Process may have exited
            }

            results.Add(new WindowTarget
            {
                Hwnd = hwnd,
                ProcessId = effectivePid,
                Title = title,
                ProcessName = procName,
                PhysicalLeft = rect.Left,
                PhysicalTop = rect.Top,
                PhysicalWidth = rect.Width,
                PhysicalHeight = rect.Height
            });

            return true;
        }, nint.Zero);

        return results;
    }

    internal static bool TryGetVisibleRect(nint hwnd, out Win32.RECT rect)
    {
        int hr = Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<Win32.RECT>());
        if (hr == 0 && rect.Width > 0 && rect.Height > 0)
            return true;

        return Win32.GetWindowRect(hwnd, out rect) && rect.Width > 0 && rect.Height > 0;
    }

    public WindowTarget? FindWindowAtPoint(int physX, int physY, IReadOnlyList<WindowTarget> zOrderedWindows)
    {
        foreach (var win in zOrderedWindows)
        {
            if (physX >= win.PhysicalLeft && physX < win.PhysicalLeft + win.PhysicalWidth &&
                physY >= win.PhysicalTop && physY < win.PhysicalTop + win.PhysicalHeight)
            {
                return win;
            }
        }
        return null;
    }
}
