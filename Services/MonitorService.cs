using MiniCam.Models;
using MiniCam.Native;
using Vortice.DXGI;

namespace MiniCam.Services;

public sealed class MonitorService
{
    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var list = new List<MonitorInfo>();

        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint adapterIdx = 0; factory.EnumAdapters1(adapterIdx, out var adapter).Success; adapterIdx++)
            {
                using (adapter)
                {
                    if ((adapter.Description1.Flags & AdapterFlags.Software) != 0)
                        continue;

                    for (uint outputIdx = 0; adapter.EnumOutputs(outputIdx, out var output).Success; outputIdx++)
                    {
                        using (output)
                        {
                            var desc = output.Description;
                            if (!desc.AttachedToDesktop)
                                continue;

                            var coords = desc.DesktopCoordinates;
                            int left = coords.Left;
                            int top = coords.Top;
                            int width = coords.Right - coords.Left;
                            int height = coords.Bottom - coords.Top;
                            if (width <= 0 || height <= 0)
                                continue;

                            double dpiScale = 1.0;
                            if (desc.Monitor != nint.Zero &&
                                Win32.GetDpiForMonitor(desc.Monitor, Win32.MonitorDpiType.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 &&
                                dpiX > 0)
                            {
                                dpiScale = dpiX / 96.0;
                            }

                            list.Add(new MonitorInfo
                            {
                                AdapterIndex = (int)adapterIdx,
                                OutputIndex = (int)outputIdx,
                                DeviceName = desc.DeviceName,
                                IsPrimary = left == 0 && top == 0,
                                PhysicalLeft = left,
                                PhysicalTop = top,
                                PhysicalWidth = width,
                                PhysicalHeight = height,
                                DpiScale = dpiScale
                            });
                        }
                    }
                }
            }
        }
        catch
        {
            // Fallback below if DXGI enumeration fails
        }

        if (list.Count == 0)
        {
            int w = Math.Max(1920, Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN));
            int h = Math.Max(1080, Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));
            list.Add(new MonitorInfo
            {
                Index = 0,
                AdapterIndex = 0,
                OutputIndex = 0,
                DeviceName = @"\\.\DISPLAY1",
                IsPrimary = true,
                PhysicalLeft = 0,
                PhysicalTop = 0,
                PhysicalWidth = w,
                PhysicalHeight = h,
                DpiScale = 1.0
            });
            return list;
        }

        // Order: Primary monitor first, then remaining monitors left-to-right
        var ordered = list
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.PhysicalLeft)
            .ThenBy(m => m.PhysicalTop)
            .Select((m, idx) => new MonitorInfo
            {
                Index = idx,
                AdapterIndex = m.AdapterIndex,
                OutputIndex = m.OutputIndex,
                DeviceName = m.DeviceName,
                IsPrimary = m.IsPrimary,
                PhysicalLeft = m.PhysicalLeft,
                PhysicalTop = m.PhysicalTop,
                PhysicalWidth = m.PhysicalWidth,
                PhysicalHeight = m.PhysicalHeight,
                DpiScale = m.DpiScale
            })
            .ToList();

        return ordered;
    }

    public MonitorInfo FindMonitorForPoint(int physX, int physY, IReadOnlyList<MonitorInfo>? monitors = null)
    {
        monitors ??= GetMonitors();
        foreach (var m in monitors)
        {
            if (physX >= m.PhysicalLeft && physX < m.PhysicalRight &&
                physY >= m.PhysicalTop && physY < m.PhysicalBottom)
            {
                return m;
            }
        }
        return monitors[0];
    }
}
