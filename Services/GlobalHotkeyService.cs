using System.Runtime.InteropServices;
using MiniCam.Native;

namespace MiniCam.Services;

/// <summary>
/// Global hotkey listener backed by Win32 WH_KEYBOARD_LL so keys like bare F12 / Shift+F12
/// work reliably without being blocked by RegisterHotKey's debugger reservation (error 1409).
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private readonly Win32.LowLevelKeyboardProc _hookCallback;
    private nint _hookHandle;
    private bool _disposed;

    private uint _startStopMods;
    private uint _startStopVk;
    private uint _pauseResumeMods;
    private uint _pauseResumeVk;

    private readonly HashSet<uint> _pressedVks = new();

    public bool IsSuspended { get; set; }
    public bool IsHookActive => _hookHandle != nint.Zero;

    public event Action? StartStopPressed;
    public event Action? PauseResumePressed;

    public GlobalHotkeyService()
    {
        _hookCallback = HookProc;
    }

    public bool Install()
    {
        if (_hookHandle != nint.Zero)
            return true;

        nint hMod = Win32.GetModuleHandle(null);
        _hookHandle = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _hookCallback, hMod, 0);
        return _hookHandle != nint.Zero;
    }

    public void Configure(
        uint startStopMods, uint startStopVk,
        uint pauseResumeMods, uint pauseResumeVk)
    {
        _startStopMods = startStopMods & (Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_SHIFT | Win32.MOD_WIN);
        _startStopVk = startStopVk;
        _pauseResumeMods = pauseResumeMods & (Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_SHIFT | Win32.MOD_WIN);
        _pauseResumeVk = pauseResumeVk;

        if (_hookHandle == nint.Zero)
        {
            Install();
        }
    }

    private nint HookProc(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && lParam != nint.Zero)
        {
            int msg = wParam.ToInt32();
            var info = Marshal.PtrToStructure<Win32.KBDLLHOOKSTRUCT>(lParam);
            uint vk = info.vkCode;

            if (msg is Win32.WM_KEYDOWN or Win32.WM_SYSKEYDOWN)
            {
                // Ignore key auto-repeat while held down
                if (_pressedVks.Add(vk) && !IsSuspended)
                {
                    uint currentMods = GetCurrentModifiers();

                    if (_pauseResumeVk != 0 && vk == _pauseResumeVk && currentMods == _pauseResumeMods)
                    {
                        PauseResumePressed?.Invoke();
                    }
                    else if (_startStopVk != 0 && vk == _startStopVk && currentMods == _startStopMods)
                    {
                        StartStopPressed?.Invoke();
                    }
                }
            }
            else if (msg is Win32.WM_KEYUP or Win32.WM_SYSKEYUP)
            {
                _pressedVks.Remove(vk);
            }
        }

        return Win32.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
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
        if (_hookHandle != nint.Zero)
        {
            Win32.UnhookWindowsHookEx(_hookHandle);
            _hookHandle = nint.Zero;
        }
        _pressedVks.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Uninstall();
    }
}
