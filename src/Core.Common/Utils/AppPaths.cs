namespace Core.Common.Utils;

/// <summary>
/// 应用路径解析：默认使用程序根目录下的 <c>.\data</c>（开箱即便携，配置/账号/日志/统计全部随程序保存）；
/// 仅当程序目录只读不可写时自动回退至 <c>%APPDATA%\AIToolManager</c>。
/// 首次启动时自动按优先级从旧版 <c>%APPDATA%\AIToolManager</c> 或更早的
/// <c>%APPDATA%\AntigravityAccountManager</c> 无损平滑迁移数据（保留旧目录作为备份）。
/// </summary>
public static class AppPaths
{
    public const string AppFolderName = "AIToolManager";
    public const string LegacyAppFolderName = "AntigravityAccountManager";
    private const string LegacyMigrationMarker = ".migrated-from-legacy";
    private const string WriteProbePrefix = ".write-probe-";

    private static readonly object ResolutionGate = new();
    private static string? _override;
    private static string? _cachedBaseDir;
    private static string? _cachedDataDir;
    private static bool _cachedIsPortable;

    public static void OverrideDataDirectory(string? path)
    {
        lock (ResolutionGate)
        {
            _override = string.IsNullOrEmpty(path) ? null : path;
            _cachedBaseDir = null;
            _cachedDataDir = null;
            _cachedIsPortable = false;
        }
    }

    /// <summary>早期旧版目录：<c>%APPDATA%\AntigravityAccountManager</c>（保留属性以兼容历史调用）。</summary>
    public static string LegacyDataDirectory
    {
        get
        {
            var appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appdata, LegacyAppFolderName);
        }
    }

    /// <summary>上一代默认目录：<c>%APPDATA%\AIToolManager</c>。</summary>
    public static string LegacyAppDataDirectory
    {
        get
        {
            var appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appdata, AppFolderName);
        }
    }

    /// <summary>程序根目录下的默认数据目录：<c>&lt;ExeDir&gt;\data</c>。</summary>
    public static string PortableDataDirectory => Path.Combine(AppBaseDirectory, "data");

    /// <summary>按新到旧排列的自动迁移候选旧目录。</summary>
    public static IReadOnlyList<string> LegacyCandidateDirectories => new[]
    {
        LegacyAppDataDirectory,
        LegacyDataDirectory,
    };

    /// <summary>当前进程是否正在使用程序根目录下的 <c>.\data</c>（而非回退的 AppData 目录）。</summary>
    public static bool IsUsingPortableDataDirectory
    {
        get
        {
            lock (ResolutionGate)
            {
                if (!string.IsNullOrEmpty(_override)) return false;
            }
            _ = DataDirectory;
            lock (ResolutionGate) return _cachedIsPortable;
        }
    }

    /// <summary>本次启动自动/手动迁移的数据来源目录（未发生迁移时为 null）。</summary>
    public static string? LastMigratedFromDirectory { get; private set; }

    /// <summary>本次启动自动/手动迁移的文件数量。</summary>
    public static int LastMigratedFileCount { get; private set; }

    public static string DataDirectory
    {
        get
        {
            lock (ResolutionGate)
            {
                if (!string.IsNullOrEmpty(_override)) return _override;

                string baseDir = AppBaseDirectory;
                if (_cachedDataDir is not null && string.Equals(_cachedBaseDir, baseDir, StringComparison.OrdinalIgnoreCase))
                    return _cachedDataDir;

                var (resolved, isPortable) = ResolveDefaultDataDirectory(baseDir, LegacyAppDataDirectory);
                _cachedBaseDir = baseDir;
                _cachedDataDir = resolved;
                _cachedIsPortable = isPortable;
                return resolved;
            }
        }
    }

    /// <summary>
    /// 解析默认数据目录：优先 <c>&lt;appBaseDir&gt;\data</c>；若目录不可写（例如只读介质或受限 ACL），
    /// 自动回退至 <paramref name="fallbackAppDataDir"/>。
    /// </summary>
    public static (string DataDirectory, bool IsPortable) ResolveDefaultDataDirectory(string appBaseDir, string fallbackAppDataDir)
    {
        if (!string.IsNullOrWhiteSpace(appBaseDir))
        {
            string primary = Path.Combine(appBaseDir, "data");
            if (IsDirectoryWritable(primary))
                return (primary, true);
        }
        return (fallbackAppDataDir, false);
    }

    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, $"{WriteProbePrefix}{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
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

    /// <summary>应用基目录（默认数据目录 <c>.\data</c>、portable.flag 与自身绕过规则均以此为基准）。</summary>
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
        // 仅在非测试覆写时执行多代旧数据目录的无损平滑迁移（目标若已回退到 %APPDATA%\AIToolManager 会自动跳过同目录）
        bool hasOverride;
        lock (ResolutionGate) hasOverride = !string.IsNullOrEmpty(_override);
        if (!hasOverride)
        {
            string target = DataDirectory;
            TryMigrateFromLegacyDirectories(LegacyCandidateDirectories, target);
        }
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(AccountsDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }

    /// <summary>判断目录是否包含有效用户数据（避免将空目录误判为旧版数据源）。</summary>
    public static bool HasValidUserData(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
        try
        {
            if (File.Exists(Path.Combine(dir, "config.json"))) return true;
            if (File.Exists(Path.Combine(dir, "accounts.json"))) return true;
            if (File.Exists(Path.Combine(dir, "device_original.json"))) return true;
            if (File.Exists(Path.Combine(dir, "enhancement", "settings.json"))) return true;

            string accountsDir = Path.Combine(dir, "accounts");
            if (Directory.Exists(accountsDir) && Directory.EnumerateFiles(accountsDir).Any())
                return true;
        }
        catch { /* 忽略权限异常 */ }
        return false;
    }

    /// <summary>查找首个与当前数据目录不同且包含有效用户数据的旧版目录。</summary>
    public static string? FindBestLegacyDataDirectory(
        IEnumerable<string>? candidates = null,
        string? currentDataDir = null)
    {
        string targetNorm = NormalizeDir(currentDataDir ?? DataDirectory);
        foreach (var candidate in candidates ?? LegacyCandidateDirectories)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            if (string.Equals(NormalizeDir(candidate), targetNorm, StringComparison.OrdinalIgnoreCase))
                continue;
            if (HasValidUserData(candidate))
                return candidate;
        }
        return null;
    }

    /// <summary>
    /// 首次从旧版目录升级迁移至新目录（保留方法签名以兼容历史调用与单测）。
    /// </summary>
    public static bool TryMigrateLegacyDataDirectory(string legacyDir, string targetDir)
        => TryMigrateFromLegacyDirectories(new[] { legacyDir }, targetDir);

    /// <summary>
    /// 首次启动时按优先级从候选旧目录（默认 <c>%APPDATA%\AIToolManager</c> → <c>%APPDATA%\AntigravityAccountManager</c>）
    /// 将配置、DPAPI 令牌、本地账号、设备指纹基线、切号时间线、用量游标与增强数据无损复制到目标目录
    /// （跳过临时 <c>warmup-profiles</c>，绝不删除旧目录）。
    /// </summary>
    public static bool TryMigrateFromLegacyDirectories(IEnumerable<string> legacyCandidates, string targetDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(targetDir)) return false;

            string markerPath = Path.Combine(targetDir, LegacyMigrationMarker);
            if (File.Exists(markerPath)) return false;

            // 若目标目录已存在有效数据（config.json 或 accounts.json），不覆盖现有状态
            if (File.Exists(Path.Combine(targetDir, "config.json"))
                || File.Exists(Path.Combine(targetDir, "accounts.json")))
                return false;

            string? sourceDir = FindBestLegacyDataDirectory(legacyCandidates, targetDir);
            if (sourceDir is null) return false;

            Directory.CreateDirectory(targetDir);
            int copied = CopyDirectoryRecursive(sourceDir, targetDir, overwrite: false, backupBeforeOverwrite: false, isRoot: true);
            File.WriteAllText(markerPath, $"{DateTimeOffset.UtcNow:O}\nfrom={sourceDir}\nfiles={copied}");
            LastMigratedFromDirectory = sourceDir;
            LastMigratedFileCount = copied;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 手动触发从旧目录重新迁移数据：覆盖前自动为目标目录已有文件保存 <c>.pre-migrate.bak</c> 备份，
    /// 绝不删除旧目录，跳过临时 <c>warmup-profiles</c> 目录与被占用日志。
    /// </summary>
    public static (bool Success, int CopiedFiles, string Message) ForceMigrateFromLegacyDirectory(string legacyDir, string targetDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(legacyDir) || string.IsNullOrWhiteSpace(targetDir))
                return (false, 0, "目录路径为空");
            if (string.Equals(NormalizeDir(legacyDir), NormalizeDir(targetDir), StringComparison.OrdinalIgnoreCase))
                return (false, 0, "源目录与当前数据目录相同，无需迁移");
            if (!HasValidUserData(legacyDir))
                return (false, 0, $"旧目录中未检测到有效数据：{legacyDir}");

            Directory.CreateDirectory(targetDir);
            int copied = CopyDirectoryRecursive(legacyDir, targetDir, overwrite: true, backupBeforeOverwrite: true, isRoot: true);
            string markerPath = Path.Combine(targetDir, LegacyMigrationMarker);
            File.WriteAllText(markerPath, $"{DateTimeOffset.UtcNow:O}\nfrom={legacyDir}\nfiles={copied}\nmanual=true");
            LastMigratedFromDirectory = legacyDir;
            LastMigratedFileCount = copied;
            return (true, copied, $"已从旧目录迁移 {copied} 个文件到 {targetDir}（原有文件已备份为 .pre-migrate.bak）");
        }
        catch (Exception ex)
        {
            return (false, 0, $"迁移失败：{ex.Message}");
        }
    }

    private static string NormalizeDir(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static int CopyDirectoryRecursive(
        string sourceDir,
        string destDir,
        bool overwrite,
        bool backupBeforeOverwrite,
        bool isRoot)
    {
        int copied = 0;
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            string name = Path.GetFileName(file);
            if (string.Equals(name, LegacyMigrationMarker, StringComparison.OrdinalIgnoreCase)) continue;
            if (name.StartsWith(WriteProbePrefix, StringComparison.OrdinalIgnoreCase)) continue;

            string dest = Path.Combine(destDir, name);
            if (!overwrite && File.Exists(dest)) continue;
            try
            {
                if (overwrite && backupBeforeOverwrite && File.Exists(dest) && !name.EndsWith(".pre-migrate.bak", StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Copy(dest, dest + ".pre-migrate.bak", overwrite: true); } catch { }
                }
                File.Copy(file, dest, overwrite: overwrite);
                copied++;
            }
            catch
            {
                /* 跳过被占用日志等临时文件 */
            }
        }
        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
        {
            string name = Path.GetFileName(subDir);
            if (isRoot && string.Equals(name, "warmup-profiles", StringComparison.OrdinalIgnoreCase))
                continue;
            copied += CopyDirectoryRecursive(subDir, Path.Combine(destDir, name), overwrite, backupBeforeOverwrite, isRoot: false);
        }
        return copied;
    }
}
