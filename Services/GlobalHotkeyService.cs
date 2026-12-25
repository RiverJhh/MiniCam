using System.Runtime.InteropServices;
using System.Threading;
using MiniCam.Native;

namespace MiniCam.Services;

/// <summary>
/// Clean single-engine global hotkey listener backed by Windows Raw Input (RIDEV_INPUTSINK)
/// on a dedicated AboveNormal Win32 message-only window thread.
/// - Receives hardware & synthetic keyboard events directly from the Windows input subsystem.
/// - Immune to Windows' 300ms LowLevelHooksTimeout silent hook eviction and third-party hook chains.
/// - Supports every key including bare F12 / Shift+F12 without swallowing keys from games.
/// - Strict exact modifier matching (holding extra Ctrl/Alt/Shift/Win never misfires) + self-healing repeat filter.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const long AutoRepeatWindowMs = 1100;

    private readonly Win32.WndProcDelegate _wndProcCallback;

    private Thread? _inputThread;
    private nint _msgHwnd;
    private bool _rawInputActive;
    private volatile bool _disposed;

    private volatile uint _startStopMods;
    private volatile uint _startStopVk;
    private volatile uint _pauseResumeMods;
    private volatile uint _pauseResumeVk;
    private volatile bool _isSuspended;

    // Accessed exclusively on the dedicated input thread
    private readonly Dictionary<uint, long> _downTicks = new();

    public bool IsSuspended
    {
        get => _isSuspended;
        set => _isSuspended = value;
    }

    public bool IsHookActive => _rawInputActive;

    public event Action? StartStopPressed;
    public event Action? PauseResumePressed;

    public GlobalHotkeyService()
    {
        _wndProcCallback = InputWndProc;
    }

    public bool Install()
    {
        if (_disposed) return false;
        if (_inputThread != null && _inputThread.IsAlive)
            return _rawInputActive;

        using var readyEvent = new ManualResetEventSlim(false);
        _inputThread = new Thread(() => RunInputMessageLoop(readyEvent))
        {
            Name = "MiniCam.RawInput",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _inputThread.Start();
        readyEvent.Wait(TimeSpan.FromSeconds(2));
        return _rawInputActive;
    }

    public void Configure(
        uint startStopMods, uint startStopVk,
        uint pauseResumeMods, uint pauseResumeVk)
    {
        const uint modMask = Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_SHIFT | Win32.MOD_WIN;
        _startStopMods = startStopMods & modMask;
        _startStopVk = startStopVk;
        _pauseResumeMods = pauseResumeMods & modMask;
        _pauseResumeVk = pauseResumeVk;

        if (!_rawInputActive && !_disposed)
        {
            Install();
        }
    }

    private void RunInputMessageLoop(ManualResetEventSlim readyEvent)
    {
        nint hInst = Win32.GetModuleHandle(null);
        string className = $"MiniCamRawInput_{Environment.ProcessId}_{Environment.TickCount64}";
        bool classRegistered = false;

        try
        {
            var wc = new Win32.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEX>(),
                lpfnWndProc = _wndProcCallback,
                hInstance = hInst,
                lpszClassName = className
            };
            classRegistered = Win32.RegisterClassEx(ref wc) != 0;

            if (classRegistered)
            {
                _msgHwnd = Win32.CreateWindowEx(
                    0, className, string.Empty, 0,
                    0, 0, 0, 0,
                    Win32.HWND_MESSAGE, nint.Zero, hInst, nint.Zero);

                if (_msgHwnd != nint.Zero)
                {
                    var rid = new[]
                    {
                        new Win32.RAWINPUTDEVICE
                        {
                            usUsagePage = 0x01, // HID_USAGE_PAGE_GENERIC
                            usUsage = 0x06,     // HID_USAGE_GENERIC_KEYBOARD
                            dwFlags = Win32.RIDEV_INPUTSINK,
                            hwndTarget = _msgHwnd
                        }
                    };
                    _rawInputActive = Win32.RegisterRawInputDevices(
                        rid, (uint)rid.Length, (uint)Marshal.SizeOf<Win32.RAWINPUTDEVICE>());
                }
            }
        }
        catch (Exception ex)
        {
            LogService.WriteCrash("GlobalHotkeyInstall", ex);
        }
        finally
        {
            readyEvent.Set();
        }

        try
        {
            while (Win32.GetMessage(out var msg, nint.Zero, 0, 0) > 0)
            {
                Win32.TranslateMessage(ref msg);
                Win32.DispatchMessage(ref msg);
            }
        }
        catch (Exception ex)
        {
            LogService.WriteCrash("GlobalHotkeyLoop", ex);
        }
        finally
        {
            if (_rawInputActive)
            {
                var removeRid = new[]
                {
                    new Win32.RAWINPUTDEVICE
                    {
                        usUsagePage = 0x01,
                        usUsage = 0x06,
                        dwFlags = Win32.RIDEV_REMOVE,
                        hwndTarget = nint.Zero
                    }
                };
                Win32.RegisterRawInputDevices(removeRid, 1, (uint)Marshal.SizeOf<Win32.RAWINPUTDEVICE>());
                _rawInputActive = false;
            }

            if (_msgHwnd != nint.Zero)
            {
                Win32.DestroyWindow(_msgHwnd);
                _msgHwnd = nint.Zero;
            }

            if (classRegistered)
            {
                Win32.UnregisterClass(className, hInst);
            }

            _downTicks.Clear();
        }
    }

    private nint InputWndProc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == Win32.WM_INPUT)
        {
            ProcessRawInput(lParam);
            return nint.Zero;
        }
        if (msg == Win32.WM_CLOSE)
        {
            Win32.PostQuitMessage(0);
            return nint.Zero;
        }
        return Win32.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void ProcessRawInput(nint hRawInput)
    {
        uint size = (uint)Marshal.SizeOf<Win32.RAWINPUT_KEYBOARD>();
        uint headerSize = (uint)Marshal.SizeOf<Win32.RAWINPUTHEADER>();

        uint read = Win32.GetRawInputData(hRawInput, Win32.RID_INPUT, out var data, ref size, headerSize);
        if (read == uint.MaxValue || data.header.dwType != Win32.RIM_TYPEKEYBOARD)
            return;

        uint vk = data.keyboard.VKey;
        if (vk == 0 || vk == 0xFF)
            return;

        bool isKeyUp = (data.keyboard.Flags & Win32.RI_KEY_BREAK) != 0;
        if (isKeyUp)
        {
            _downTicks.Remove(vk);
            return;
        }

        long now = Environment.TickCount64;
        if (_downTicks.TryGetValue(vk, out long lastTick) && (now - lastTick) < AutoRepeatWindowMs)
        {
            _downTicks[vk] = now;
            return;
        }
        _downTicks[vk] = now;

        if (_isSuspended) return;

        uint pauseVk = _pauseResumeVk;
        uint startVk = _startStopVk;
        if (vk != pauseVk && vk != startVk) return;

        // Strict exact modifier match (holding extra Ctrl/Alt/Shift/Win never misfires bare hotkeys)
        uint currentMods = GetCurrentModifiers();

        if (pauseVk != 0 && vk == pauseVk && currentMods == _pauseResumeMods)
        {
            PauseResumePressed?.Invoke();
        }
        else if (startVk != 0 && vk == startVk && currentMods == _startStopMods)
        {
            StartStopPressed?.Invoke();
        }
    }

    private static uint GetCurrentModifiers()
    {
        uint mods = 0;
        if ((Win32.GetAsyncKeyState(Win32.VK_CONTROL) & 0x8000) != 0) mods |= Win32.MOD_CONTROL;
        if ((Win32.GetAsyncKeyState(Win32.VK_MENU) & 0x8000) != 0) mods |= Win32.MOD_ALT;
        if ((Win32.GetAsyncKeyState(Win32.VK_SHIFT) & 0x8000) != 0) mods |= Win32.MOD_SHIFT;
        if (((Win32.GetAsyncKeyState(Win32.VK_LWIN) | Win32.GetAsyncKeyState(Win32.VK_RWIN)) & 0x8000) != 0)
            mods |= Win32.MOD_WIN;
        return mods;
    }

    public void Uninstall()
    {
        var hwnd = _msgHwnd;
        if (hwnd != nint.Zero)
        {
            Win32.PostMessage(hwnd, Win32.WM_CLOSE, nint.Zero, nint.Zero);
        }

        if (_inputThread != null && _inputThread.IsAlive && Thread.CurrentThread != _inputThread)
        {
            _inputThread.Join(TimeSpan.FromMilliseconds(500));
        }
        _inputThread = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Uninstall();
    }
}
