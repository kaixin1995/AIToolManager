using System.Security.Principal;

namespace Core.Common.Utils;

public static class AdminCheck
{
    public static bool IsAdministrator()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>命名互斥体单实例（对齐 netch SingleInstanceService 语义，同时防与旧版 AntigravityManager 并发抢占内核驱动）。</summary>
public sealed class SingleInstance : IDisposable
{
    public const string DefaultMutexName = @"Global\AIToolManager";
    public const string LegacyMutexName = @"Global\AntigravityAccountManager";

    private Mutex? _mutex;
    private bool _owned;

    /// <summary>尝试成为首个实例。返回 false 表示已有实例（含旧版 AntigravityManager）在运行。</summary>
    public bool TryAcquire(string name = DefaultMutexName)
    {
        try
        {
            if (string.Equals(name, DefaultMutexName, StringComparison.Ordinal))
            {
                try
                {
                    if (Mutex.TryOpenExisting(LegacyMutexName, out var legacy))
                    {
                        legacy.Dispose();
                        return false;
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    return false;
                }
            }

            _mutex = new Mutex(initiallyOwned: true, name, out var createdNew);
            if (createdNew)
            {
                _owned = true;
                return true;
            }
            _mutex.Dispose();
            _mutex = null;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // 其他高权限/不同会话实例已创建同名互斥体
            return false;
        }
    }

    public void Dispose()
    {
        if (_owned)
        {
            try { _mutex?.ReleaseMutex(); } catch { /* ignore */ }
            _owned = false;
        }
        _mutex?.Dispose();
        _mutex = null;
    }
}
