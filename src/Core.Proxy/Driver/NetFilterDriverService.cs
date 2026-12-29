using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.ServiceProcess;
using Core.Common.Logging;
using Core.Proxy.Interop;

namespace Core.Proxy.Driver;

/// <summary>内核驱动服务抽象（便于单测隔离，绝不触碰宿主机 System32）。</summary>
public interface INetFilterDriverService
{
    bool EnsureInstalled();
    void Uninstall();
    bool IsServiceInstalled();
    bool IsServiceRunning();
}

/// <summary>
/// netfilter2 驱动管理（对齐 netch NFController.CheckDriver / UninstallDriver）：
/// 比较 bin\nfdriver.sys 与 %SystemRoot%\System32\drivers\netfilter2.sys 的文件版本，
/// 缺失/过期/主版本不同则重装，随后 aio_register 注册为内核服务；
/// 若服务已存在但被外部软件改为 DISABLED（已禁用），则自动恢复为按需启动（DEMAND_START）避免 aio_init 被拒。
/// </summary>
[SupportedOSPlatform("windows")]
public class NetFilterDriverService : INetFilterDriverService
{
    private const string ServiceName = "netfilter2";
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceChangeConfigAccess = 0x0002;
    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const uint ServiceDemandStart = 0x00000003;

    private readonly string _bundledSysPath;
    private readonly IAioInterop _aio;
    private readonly string _systemDriverPath;
    private readonly Func<ServiceStartMode?> _probeServiceStartType;
    private readonly Func<bool> _enableServiceToDemandStart;
    private readonly Action _stopServiceIfRunning;

    public NetFilterDriverService(string bundledSysPath, IAioInterop aio)
        : this(
            bundledSysPath,
            aio,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "netfilter2.sys"),
            ProbeRealServiceStartType,
            EnableRealServiceToDemandStart,
            StopRealServiceIfRunning)
    {
    }

    internal NetFilterDriverService(
        string bundledSysPath,
        IAioInterop aio,
        string systemDriverPath,
        Func<ServiceStartMode?> probeServiceStartType,
        Func<bool> enableServiceToDemandStart,
        Action? stopServiceIfRunning = null)
    {
        _bundledSysPath = bundledSysPath;
        _aio = aio;
        _systemDriverPath = systemDriverPath;
        _probeServiceStartType = probeServiceStartType;
        _enableServiceToDemandStart = enableServiceToDemandStart;
        _stopServiceIfRunning = stopServiceIfRunning ?? (() => { });
    }

    private string SystemDriverPath => _systemDriverPath;

    /// <summary>确保驱动已安装、与内置版本一致且未被禁用。返回 true 表示就绪。</summary>
    public bool EnsureInstalled()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("netfilter2 仅支持 Windows");
        if (!File.Exists(_bundledSysPath))
            throw new FileNotFoundException($"缺少内置驱动文件：{_bundledSysPath}", _bundledSysPath);

        var bundledVersion = GetFileVersion(_bundledSysPath);
        var systemVersion = File.Exists(SystemDriverPath) ? GetFileVersion(SystemDriverPath) : null;

        bool needInstall = !File.Exists(SystemDriverPath)
            || systemVersion is null
            || bundledVersion is null
            || bundledVersion != systemVersion;

        if (!needInstall)
        {
            // 版本一致，确保服务存在且未处于已禁用状态（DISABLED 会导致 aio_init / nf_init 直接被系统拒绝）
            ServiceStartMode? startType = _probeServiceStartType();
            if (startType is null)
            {
                needInstall = true; // 服务未注册
            }
            else if (startType == ServiceStartMode.Disabled)
            {
                AppLog.Warn("检测到 netfilter2 驱动服务处于已禁用状态（DISABLED），正在自动恢复为按需启动…");
                if (_enableServiceToDemandStart())
                {
                    AppLog.Info("已自动恢复 netfilter2 驱动服务为按需启动（DEMAND_START）");
                    return true;
                }
                AppLog.Warn("无法直接修改 netfilter2 服务启动类型，将尝试重新注册驱动服务");
                needInstall = true;
            }
            else
            {
                return true;
            }
        }

        AppLog.Info($"安装 netfilter2 驱动（内置 {bundledVersion?.ToString() ?? "?"} → 系统 {systemVersion?.ToString() ?? "缺失"}）…");

        // 1. 停止并注销旧服务
        try { _stopServiceIfRunning(); } catch { /* 服务不存在或已停止 */ }
        try { _aio.Unregister(ServiceName); } catch (Exception ex) { AppLog.Warn($"aio_unregister: {ex.Message}"); }

        // 2. 覆盖复制驱动文件
        var systemDir = Path.GetDirectoryName(SystemDriverPath)!;
        Directory.CreateDirectory(systemDir);
        File.Copy(_bundledSysPath, SystemDriverPath, overwrite: true);

        // 3. 注册内核服务（Redirector 内部 CreateService）
        if (!_aio.Register(ServiceName))
            throw new InvalidOperationException("aio_register(netfilter2) 失败：驱动注册被拒绝（检查文件与权限）");

        // 某些情况下 SCM 标记了待删除后复用旧配置，注册后复检启动类型确保非 Disabled
        if (_probeServiceStartType() == ServiceStartMode.Disabled)
            _enableServiceToDemandStart();

        AppLog.Info("netfilter2 驱动安装完成");
        return true;
    }

    /// <summary>卸载驱动服务（菜单「卸载 NF 服务」）。</summary>
    public void Uninstall()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { _stopServiceIfRunning(); } catch { /* ignore */ }
        try { _aio.Unregister(ServiceName); } catch { /* ignore */ }
        try { if (File.Exists(SystemDriverPath)) File.Delete(SystemDriverPath); } catch { /* ignore */ }
        AppLog.Info("netfilter2 驱动已卸载");
    }

    /// <summary>驱动是否就绪（服务存在）。</summary>
    public bool IsServiceInstalled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        return _probeServiceStartType() is not null;
    }

    /// <summary>netfilter2 内核服务当前是否处于 Running 状态（供看门狗健康巡检使用）。</summary>
    public bool IsServiceRunning()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var sc = new ServiceController(ServiceName);
            return sc.Status == ServiceControllerStatus.Running;
        }
        catch
        {
            return false;
        }
    }

    private static ServiceStartMode? ProbeRealServiceStartType()
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            _ = sc.Status;
            return sc.StartType;
        }
        catch
        {
            return null;
        }
    }

    private static void StopRealServiceIfRunning()
    {
        using var sc = new ServiceController(ServiceName);
        if (sc.Status != ServiceControllerStatus.Stopped)
        {
            sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(5));
        }
    }

    private static bool EnableRealServiceToDemandStart()
    {
        IntPtr scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return false;
        try
        {
            IntPtr svc = OpenServiceW(scm, ServiceName, ServiceChangeConfigAccess);
            if (svc == IntPtr.Zero) return false;
            try
            {
                return ChangeServiceConfigW(
                    svc,
                    ServiceNoChange,
                    ServiceDemandStart,
                    ServiceNoChange,
                    null, null, IntPtr.Zero, null, null, null, null);
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint dwAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfigW(
        IntPtr hService,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string? lpBinaryPathName,
        string? lpLoadOrderGroup,
        IntPtr lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword,
        string? lpDisplayName);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    internal static Version? GetFileVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            if (info.FileMajorPart != 0 || info.FileMinorPart != 0 || info.FileBuildPart != 0 || info.FilePrivatePart != 0)
            {
                return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
            }
            if (!string.IsNullOrWhiteSpace(info.FileVersion))
            {
                var cleaned = info.FileVersion.Replace(',', '.').Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (Version.TryParse(cleaned, out var parsed)) return parsed;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }
}
