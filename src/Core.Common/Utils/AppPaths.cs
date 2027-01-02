namespace Core.Common.Utils;

/// <summary>
/// 应用路径解析：默认 %APPDATA%\AIToolManager，
/// 支持便携模式（exe 同目录存在 portable.flag 时使用 .\data），并在首次升级启动时从旧目录
/// %APPDATA%\AntigravityAccountManager 无损平滑迁移账号、配置、指纹与日志。
/// </summary>
public static class AppPaths
{
    public const string AppFolderName = "AIToolManager";
    public const string LegacyAppFolderName = "AntigravityAccountManager";
    private const string LegacyMigrationMarker = ".migrated-from-legacy";

    private static string? _override;

    public static void OverrideDataDirectory(string path) => _override = path;

    public static string LegacyDataDirectory
    {
        get
        {
            var appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appdata, LegacyAppFolderName);
        }
    }

    public static string DataDirectory
    {
        get
        {
            if (!string.IsNullOrEmpty(_override)) return _override;
            var portableFlag = Path.Combine(AppBaseDirectory, "portable.flag");
            if (File.Exists(portableFlag))
                return Path.Combine(AppBaseDirectory, "data");
            var appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appdata, AppFolderName);
        }
    }

    /// <summary>当前可执行文件完整路径（例如 D:\Tools\AIToolManager.exe）；非 .exe 宿主时为 null。</summary>
    public static string? ExecutablePath
    {
        get
        {
            var exe = Environment.ProcessPath;
            return !string.IsNullOrWhiteSpace(exe) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? exe
                : null;
        }
    }

    /// <summary>实际可执行文件（.exe）所在目录——单文件发布时始终指向真实 .exe 目录而非 %TEMP% 解压目录。</summary>
    public static string ExecutableDirectory
    {
        get
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var dir = Path.GetDirectoryName(exe);
                if (!string.IsNullOrEmpty(dir)) return dir;
            }
            var baseDir = AppContext.BaseDirectory;
            return string.IsNullOrEmpty(baseDir)
                ? Environment.CurrentDirectory
                : baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    /// <summary>应用基目录（用于 portable.flag、便携数据与自身绕过规则）。</summary>
    public static string AppBaseDirectory => ExecutableDirectory;

    /// <summary>
    /// 原生二进制目录（兼容常规发布与单文件自解压发布）：
    /// 依次探测 &lt;ExeDir&gt;\bin、&lt;AppContext.BaseDirectory&gt;\bin、&lt;ExeDir&gt;。
    /// </summary>
    public static string NativeBinDirectory
    {
        get
        {
            var exeBin = Path.Combine(ExecutableDirectory, "bin");
            if (File.Exists(Path.Combine(exeBin, "Redirector.bin"))) return exeBin;

            var extractBase = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(extractBase))
            {
                var extractBin = Path.Combine(extractBase, "bin");
                if (File.Exists(Path.Combine(extractBin, "Redirector.bin"))) return extractBin;
            }

            if (File.Exists(Path.Combine(ExecutableDirectory, "Redirector.bin")))
                return ExecutableDirectory;

            return exeBin;
        }
    }
    public static string LogsDirectory => Path.Combine(DataDirectory, "logs");
    public static string AccountsDirectory => Path.Combine(DataDirectory, "accounts");
    public static string AccountsIndexPath => Path.Combine(DataDirectory, "accounts.json");
    public static string ConfigPath => Path.Combine(DataDirectory, "config.json");
    public static string DeviceOriginalPath => Path.Combine(DataDirectory, "device_original.json");
    public static string WarmupProfilesDirectory => Path.Combine(DataDirectory, "warmup-profiles");
    public static string WarmupStatePath => Path.Combine(DataDirectory, "warmup-state.json");

    public static string RedirectorDllPath => Path.Combine(NativeBinDirectory, "Redirector.bin");
    public static string NfDriverSysPath => Path.Combine(NativeBinDirectory, "nfdriver.sys");
    public static string NfApiDllPath => Path.Combine(NativeBinDirectory, "nfapi.dll");

    public static void EnsureAll()
    {
        // 仅在非测试覆写且非便携模式下执行一次从旧数据目录的无损平滑迁移
        if (string.IsNullOrEmpty(_override) && !File.Exists(Path.Combine(AppBaseDirectory, "portable.flag")))
        {
            TryMigrateLegacyDataDirectory(LegacyDataDirectory, DataDirectory);
        }
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(AccountsDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }

    /// <summary>
    /// 首次从 AntigravityAccountManager 升级至 AIToolManager 时，将旧目录中的配置、DPAPI 令牌、本地账号、
    /// 设备指纹基线、切号时间线、用量游标与增强数据无损复制到新目录（绝不删除旧目录，保留天然备份）。
    /// </summary>
    public static bool TryMigrateLegacyDataDirectory(string legacyDir, string targetDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(legacyDir) || string.IsNullOrWhiteSpace(targetDir)) return false;
            if (string.Equals(Path.GetFullPath(legacyDir).TrimEnd('\\'), Path.GetFullPath(targetDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return false;
            if (!Directory.Exists(legacyDir)) return false;

            string markerPath = Path.Combine(targetDir, LegacyMigrationMarker);
            if (File.Exists(markerPath)) return false;

            // 若目标目录已存在有效数据（config.json 或 accounts.json），不覆盖现有状态
            if (File.Exists(Path.Combine(targetDir, "config.json"))
                || File.Exists(Path.Combine(targetDir, "accounts.json")))
                return false;

            // 仅当旧目录确实包含有效用户数据时才迁移
            if (!File.Exists(Path.Combine(legacyDir, "config.json"))
                && !File.Exists(Path.Combine(legacyDir, "accounts.json"))
                && !Directory.Exists(Path.Combine(legacyDir, "accounts")))
                return false;

            Directory.CreateDirectory(targetDir);
            CopyDirectoryRecursiveNoOverwrite(legacyDir, targetDir);
            File.WriteAllText(markerPath, DateTimeOffset.UtcNow.ToString("O"));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void CopyDirectoryRecursiveNoOverwrite(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            string name = Path.GetFileName(file);
            string dest = Path.Combine(destDir, name);
            if (File.Exists(dest)) continue;
            try { File.Copy(file, dest, overwrite: false); } catch { /* 跳过被占用日志等临时文件 */ }
        }
        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
        {
            string name = Path.GetFileName(subDir);
            CopyDirectoryRecursiveNoOverwrite(subDir, Path.Combine(destDir, name));
        }
    }
}
