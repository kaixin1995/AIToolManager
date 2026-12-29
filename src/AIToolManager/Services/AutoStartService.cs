using System.Diagnostics;
using Core.Common.Logging;
using Microsoft.Win32;

namespace AIToolManager.App.Services;

/// <summary>
/// 开机自启（通过 Windows 任务计划程序 /RL HIGHEST 实现）。
/// 说明：带 requireAdministrator 清单的程序放 HKCU\Run 会被 Windows 静默拦截，
/// 任务计划程序 + 最高权限才是提权软件的标准开机自启方式。
/// </summary>
public static class AutoStartService
{
    private const string TaskName = "AIToolManager_AutoStart";
    private const string LegacyTaskName = "AntigravityAccountManager_AutoStart";
    private const string LegacyRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string LegacyValueName = "AntigravityAccountManager";

    public static bool IsEnabled()
    {
        return RunSchtasks($"/Query /TN \"{TaskName}\"") == 0
            || RunSchtasks($"/Query /TN \"{LegacyTaskName}\"") == 0;
    }

    /// <summary>升级兼容：若旧版 AntigravityAccountManager_AutoStart 计划任务存在，自动平滑迁移到 AIToolManager_AutoStart。</summary>
    public static void MigrateLegacyTaskIfNeeded()
    {
        try
        {
            if (RunSchtasks($"/Query /TN \"{LegacyTaskName}\"") != 0)
                return;
            if (RunSchtasks($"/Query /TN \"{TaskName}\"") == 0)
            {
                RunSchtasks($"/Delete /F /TN \"{LegacyTaskName}\"");
                return;
            }
            if (SetEnabled(true, out _))
                AppLog.Info($"已自动将开机自启计划任务从 {LegacyTaskName} 迁移至 {TaskName}");
        }
        catch { /* ignore */ }
    }

    public static bool SetEnabled(bool enabled, out string? error)
    {
        error = null;
        // 清理遗留的无效 HKCU\Run 键与旧版计划任务，避免残留失效项或重复自启
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LegacyRunKey, writable: true);
            key?.DeleteValue(LegacyValueName, throwOnMissingValue: false);
        }
        catch { /* ignore */ }

        if (enabled)
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                error = "无法定位应用主程序路径（.exe）";
                return false;
            }

            // /F 覆盖既有任务；/RL HIGHEST 管理员提权运行；/SC ONLOGON 用户登录时启动
            var args = $"/Create /F /TN \"{TaskName}\" /TR \"\\\"{exe}\\\"\" /SC ONLOGON /RL HIGHEST";
            int code = RunSchtasks(args);
            if (code != 0)
            {
                error = $"注册开机自启计划任务失败（schtasks 退出码 {code}）";
                AppLog.Warn(error);
                return false;
            }
            // 新任务注册成功后再清理旧版计划任务，避免失败时丢失原有自启
            RunSchtasks($"/Delete /F /TN \"{LegacyTaskName}\"");
            AppLog.Info($"已启用开机自启计划任务：{TaskName}");
            return true;
        }
        else
        {
            RunSchtasks($"/Delete /F /TN \"{TaskName}\"");
            RunSchtasks($"/Delete /F /TN \"{LegacyTaskName}\"");
            AppLog.Info($"已关闭开机自启计划任务：{TaskName}");
            return true;
        }
    }

    private static int RunSchtasks(string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p is null) return -1;
            p.WaitForExit(5000);
            return p.HasExited ? p.ExitCode : -1;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"schtasks 调用异常：{ex.Message}");
            return -1;
        }
    }
}
