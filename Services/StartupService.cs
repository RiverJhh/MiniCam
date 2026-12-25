using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace MiniCam.Services;

/// <summary>
/// Manages Windows startup registration using Windows Task Scheduler (AtLogon + HighestAvailable)
/// so MiniCam launches silently with elevated privileges on login without UAC prompts.
/// Automatically migrates/cleans legacy HKCU\Run entries and falls back to HKCU\Run on
/// standard non-administrator user accounts.
/// </summary>
public static class StartupService
{
    private const string TaskName = "MiniCamAutoStart";
    private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string LegacyValueName = "MiniCam";

    private static bool? _cachedEnabled;

    public static bool IsRunningAsAdmin()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsAutoStartEnabled()
    {
        if (_cachedEnabled.HasValue)
            return _cachedEnabled.Value;

        bool enabled = HasScheduledTask() || HasLegacyRegistryEntry();
        _cachedEnabled = enabled;
        return enabled;
    }

    public static bool SetAutoStart(bool enable)
    {
        try
        {
            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                    return false;

                if (IsRunningAsAdmin() && TryCreateScheduledTask(exePath))
                {
                    RemoveLegacyRegistryEntry();
                    _cachedEnabled = true;
                    return true;
                }

                // Graceful fallback for non-admin standard accounts
                bool regOk = SetLegacyRegistryEntry(exePath);
                _cachedEnabled = regOk;
                return regOk;
            }
            else
            {
                DeleteScheduledTask();
                RemoveLegacyRegistryEntry();
                _cachedEnabled = false;
                return true;
            }
        }
        catch
        {
            _cachedEnabled = null;
            return false;
        }
    }

    private static bool HasScheduledTask()
    {
        return RunSchtasks($"/Query /TN \"{TaskName}\"") == 0;
    }

    private static bool TryCreateScheduledTask(string exePath)
    {
        string? userSid;
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            userSid = id.User?.Value ?? id.Name;
        }
        catch
        {
            userSid = Environment.UserName;
        }

        string safeUser = SecurityElement.Escape(userSid) ?? Environment.UserName;
        string safeCmd = SecurityElement.Escape(exePath) ?? exePath;
        string exeDir = Path.GetDirectoryName(exePath) ?? string.Empty;
        string safeDir = SecurityElement.Escape(exeDir) ?? string.Empty;

        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>MiniCam Screen Recorder</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{safeUser}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{safeUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>false</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{safeCmd}</Command>
                  <WorkingDirectory>{safeDir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;

        string tempXml = Path.Combine(Path.GetTempPath(), $"minicam_task_{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempXml, xml, Encoding.Unicode);
            return RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tempXml}\" /F") == 0;
        }
        finally
        {
            try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
        }
    }

    private static void DeleteScheduledTask()
    {
        RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
    }

    private static int RunSchtasks(string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc == null) return -1;
            proc.WaitForExit(5000);
            return proc.HasExited ? proc.ExitCode : -1;
        }
        catch
        {
            return -1;
        }
    }

    private static bool HasLegacyRegistryEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var val = key?.GetValue(LegacyValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    private static bool SetLegacyRegistryEntry(string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key == null) return false;
            key.SetValue(LegacyValueName, $"\"{exePath}\"");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void RemoveLegacyRegistryEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key?.GetValue(LegacyValueName) != null)
                key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
        }
        catch { }
    }
}
