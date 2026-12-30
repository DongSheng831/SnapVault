using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using SnapVault.Native;

namespace SnapVault.Core;

internal readonly record struct AutoStartResult(bool Success, bool CancelledByUser, string Message);

internal static class AutoStartScheduler
{
    private const string TaskName = "SnapVault_AutoStart";

    internal static unsafe bool IsCurrentProcessElevated()
    {
        if (!Win32.OpenProcessToken(Win32.GetCurrentProcess(), Win32.TOKEN_QUERY, out nint tokenHandle))
        {
            return false;
        }

        try
        {
            uint size = (uint)sizeof(Win32.TOKEN_ELEVATION);
            if (Win32.GetTokenInformation(tokenHandle, Win32.TokenElevation, out Win32.TOKEN_ELEVATION elevation, size, out _))
            {
                return elevation.TokenIsElevated != 0;
            }
            return false;
        }
        finally
        {
            Win32.CloseHandle(tokenHandle);
        }
    }

    internal static bool IsEnabled()
    {
        try
        {
            using var process = new Process();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{TaskName}\" /XML",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            process.Start();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);

            if (process.ExitCode != 0)
            {
                return false;
            }

            // Check if the task settings explicitly disable it.
            int settingsIdx = output.IndexOf("<Settings>", StringComparison.OrdinalIgnoreCase);
            if (settingsIdx >= 0)
            {
                int endSettingsIdx = output.IndexOf("</Settings>", settingsIdx, StringComparison.OrdinalIgnoreCase);
                string settingsSection = endSettingsIdx > settingsIdx
                    ? output[settingsIdx..endSettingsIdx]
                    : output[settingsIdx..];
                if (settingsSection.Contains("<Enabled>false</Enabled>", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static AutoStartResult SetEnabled(bool enable) => enable ? Enable() : Disable();

    internal static AutoStartResult Enable()
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return new AutoStartResult(false, false, "无法定位当前可执行文件路径。");
        }

        string exeDir = Path.GetDirectoryName(exePath) ?? AppPaths.RootDir;
        string userId = string.IsNullOrEmpty(Environment.UserDomainName)
            ? Environment.UserName
            : $"{Environment.UserDomainName}\\{Environment.UserName}";

        string escapedUser = SecurityElement.Escape(userId) ?? userId;
        string escapedExe = SecurityElement.Escape(exePath) ?? exePath;
        string escapedDir = SecurityElement.Escape(exeDir) ?? exeDir;

        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>SnapVault AutoStart (Standard User, UIPI-Safe DragDrop)</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{escapedUser}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{escapedUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>false</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>"{escapedExe}"</Command>
                  <WorkingDirectory>{escapedDir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;

        AppPaths.EnsureDirectories();
        string tempXmlPath = Path.Combine(AppPaths.RootDir, "autostart_task.xml");

        try
        {
            File.WriteAllText(tempXmlPath, xml, Encoding.Unicode);
            return RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tempXmlPath}\" /F", "已开启开机自启（普通用户权限，支持跨应用拖拽）。");
        }
        catch (Exception ex)
        {
            return new AutoStartResult(false, false, $"写入计划任务配置失败: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempXmlPath))
                {
                    File.Delete(tempXmlPath);
                }
            }
            catch
            {
                // Ignore cleanup error.
            }
        }
    }

    internal static AutoStartResult Disable()
    {
        if (!IsEnabled())
        {
            return new AutoStartResult(true, false, "已关闭开机自启。");
        }

        return RunSchtasks($"/Delete /TN \"{TaskName}\" /F", "已关闭开机自启。");
    }

    private static AutoStartResult RunSchtasks(string arguments, string successMessage)
    {
        try
        {
            using (var direct = new Process())
            {
                direct.StartInfo = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                direct.Start();
                string directStderr = direct.StandardError.ReadToEnd();
                direct.WaitForExit(10000);
                if (direct.ExitCode == 0)
                {
                    return new AutoStartResult(true, false, successMessage);
                }

                if (IsCurrentProcessElevated())
                {
                    string detail = string.IsNullOrWhiteSpace(directStderr)
                        ? $"schtasks 退出码 {direct.ExitCode}"
                        : directStderr.Trim();
                    return new AutoStartResult(false, false, $"设置开机自启失败: {detail}");
                }
            }

            using var elevatedProc = new Process();
            elevatedProc.StartInfo = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            elevatedProc.Start();
            elevatedProc.WaitForExit(10000);

            if (elevatedProc.ExitCode == 0)
            {
                return new AutoStartResult(true, false, successMessage);
            }

            return new AutoStartResult(false, false, $"设置开机自启失败: schtasks 退出码 {elevatedProc.ExitCode}");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new AutoStartResult(false, true, "已取消 UAC 授权。");
        }
        catch (Exception ex)
        {
            return new AutoStartResult(false, false, $"设置开机自启失败: {ex.Message}");
        }
    }
}
