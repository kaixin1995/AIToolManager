using Core.Common.Utils;
using Xunit;

namespace Core.Common.Tests;

public sealed class AppPathsMigrationTests : IDisposable
{
    private readonly string _root;

    public AppPathsMigrationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"aitoolmgr-mig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void TryMigrateLegacyDataDirectory_CopiesAllFilesWithoutDeletingLegacy_AndIsIdempotent()
    {
        string legacyDir = Path.Combine(_root, "AntigravityAccountManager");
        string newDir = Path.Combine(_root, "AIToolManager");
        Directory.CreateDirectory(Path.Combine(legacyDir, "accounts"));
        Directory.CreateDirectory(Path.Combine(legacyDir, "enhancement"));
        File.WriteAllText(Path.Combine(legacyDir, "config.json"), """{"theme":"dark"}""");
        File.WriteAllText(Path.Combine(legacyDir, "device_original.json"), """{"machineId":"orig"}""");
        File.WriteAllText(Path.Combine(legacyDir, "accounts", "a1.json"), """{"email":"a1@example.com"}""");
        File.WriteAllText(Path.Combine(legacyDir, "enhancement", "settings.json"), """{"enabled":true}""");

        // 首次迁移应成功，且保留旧目录作为备份
        Assert.True(AppPaths.TryMigrateLegacyDataDirectory(legacyDir, newDir));
        Assert.Equal("""{"theme":"dark"}""", File.ReadAllText(Path.Combine(newDir, "config.json")));
        Assert.Equal("""{"machineId":"orig"}""", File.ReadAllText(Path.Combine(newDir, "device_original.json")));
        Assert.Equal("""{"email":"a1@example.com"}""", File.ReadAllText(Path.Combine(newDir, "accounts", "a1.json")));
        Assert.Equal("""{"enabled":true}""", File.ReadAllText(Path.Combine(newDir, "enhancement", "settings.json")));
        Assert.True(File.Exists(Path.Combine(legacyDir, "config.json")));

        // 幂等：再次调用不再重复迁移，也不会覆盖用户在新目录的后续修改
        File.WriteAllText(Path.Combine(newDir, "config.json"), """{"theme":"light"}""");
        Assert.False(AppPaths.TryMigrateLegacyDataDirectory(legacyDir, newDir));
        Assert.Equal("""{"theme":"light"}""", File.ReadAllText(Path.Combine(newDir, "config.json")));
    }

    [Fact]
    public void TryMigrateLegacyDataDirectory_SkipsWhenTargetAlreadyInitialized()
    {
        string legacyDir = Path.Combine(_root, "Legacy2");
        string newDir = Path.Combine(_root, "New2");
        Directory.CreateDirectory(legacyDir);
        Directory.CreateDirectory(newDir);
        File.WriteAllText(Path.Combine(legacyDir, "config.json"), """{"source":"legacy"}""");
        File.WriteAllText(Path.Combine(newDir, "config.json"), """{"source":"existing"}""");

        Assert.False(AppPaths.TryMigrateLegacyDataDirectory(legacyDir, newDir));
        Assert.Equal("""{"source":"existing"}""", File.ReadAllText(Path.Combine(newDir, "config.json")));
    }

    [Fact]
    public void ResolveDefaultDataDirectory_UsesProgramRootDataByDefault()
    {
        string appRoot = Path.Combine(_root, "AppRoot");
        string fallback = Path.Combine(_root, "FallbackAppData");
        Directory.CreateDirectory(appRoot);

        var (resolved, isPortable) = AppPaths.ResolveDefaultDataDirectory(appRoot, fallback);
        Assert.True(isPortable);
        Assert.Equal(Path.Combine(appRoot, "data"), resolved);
        Assert.True(Directory.Exists(resolved));
    }

    [Fact]
    public void TryMigrateFromLegacyDirectories_PrefersNewerAppDataOverOlderAntigravityAccountManager()
    {
        string newerLegacy = Path.Combine(_root, "AppData", "AIToolManager");
        string olderLegacy = Path.Combine(_root, "AppData", "AntigravityAccountManager");
        string targetData = Path.Combine(_root, "PortableApp", "data");

        Directory.CreateDirectory(Path.Combine(newerLegacy, "accounts"));
        Directory.CreateDirectory(Path.Combine(newerLegacy, "enhancement"));
        Directory.CreateDirectory(Path.Combine(newerLegacy, "warmup-profiles"));
        File.WriteAllText(Path.Combine(newerLegacy, "config.json"), """{"source":"aitoolmanager"}""");
        File.WriteAllText(Path.Combine(newerLegacy, "accounts", "acc1.json"), """{"email":"u1@example.com"}""");
        File.WriteAllText(Path.Combine(newerLegacy, "enhancement", "quota-samples.json"), """[{"ok":true}]""");
        File.WriteAllText(Path.Combine(newerLegacy, "codex-usage-cursor.json"), """{"cursor":42}""");
        File.WriteAllText(Path.Combine(newerLegacy, "warmup-profiles", "temp.txt"), "skip-me");

        Directory.CreateDirectory(olderLegacy);
        File.WriteAllText(Path.Combine(olderLegacy, "config.json"), """{"source":"older"}""");

        Assert.True(AppPaths.TryMigrateFromLegacyDirectories(new[] { newerLegacy, olderLegacy }, targetData));
        Assert.Equal("""{"source":"aitoolmanager"}""", File.ReadAllText(Path.Combine(targetData, "config.json")));
        Assert.Equal("""{"email":"u1@example.com"}""", File.ReadAllText(Path.Combine(targetData, "accounts", "acc1.json")));
        Assert.Equal("""[{"ok":true}]""", File.ReadAllText(Path.Combine(targetData, "enhancement", "quota-samples.json")));
        Assert.Equal("""{"cursor":42}""", File.ReadAllText(Path.Combine(targetData, "codex-usage-cursor.json")));
        Assert.False(Directory.Exists(Path.Combine(targetData, "warmup-profiles")));
        Assert.True(Directory.Exists(newerLegacy));
        Assert.True(File.Exists(Path.Combine(newerLegacy, "config.json")));

        // 幂等：重复执行不再覆盖
        File.WriteAllText(Path.Combine(targetData, "config.json"), """{"source":"modified"}""");
        Assert.False(AppPaths.TryMigrateFromLegacyDirectories(new[] { newerLegacy, olderLegacy }, targetData));
        Assert.Equal("""{"source":"modified"}""", File.ReadAllText(Path.Combine(targetData, "config.json")));
    }

    [Fact]
    public void TryMigrateFromLegacyDirectories_FallsBackToOlderLegacyWhenNewerMissing()
    {
        string missingNewer = Path.Combine(_root, "AppDataMissing", "AIToolManager");
        string olderLegacy = Path.Combine(_root, "AppData", "AntigravityAccountManager");
        string targetData = Path.Combine(_root, "PortableApp2", "data");

        Directory.CreateDirectory(olderLegacy);
        File.WriteAllText(Path.Combine(olderLegacy, "config.json"), """{"source":"older-only"}""");

        Assert.True(AppPaths.TryMigrateFromLegacyDirectories(new[] { missingNewer, olderLegacy }, targetData));
        Assert.Equal("""{"source":"older-only"}""", File.ReadAllText(Path.Combine(targetData, "config.json")));
    }

    [Fact]
    public void ForceMigrateFromLegacyDirectory_BacksUpExistingFilesBeforeOverwriting()
    {
        string legacyDir = Path.Combine(_root, "ManualLegacy");
        string targetDir = Path.Combine(_root, "ManualTarget");
        Directory.CreateDirectory(legacyDir);
        Directory.CreateDirectory(targetDir);
        Directory.CreateDirectory(Path.Combine(legacyDir, "warmup-profiles"));

        File.WriteAllText(Path.Combine(legacyDir, "config.json"), """{"source":"legacy-manual"}""");
        File.WriteAllText(Path.Combine(legacyDir, "warmup-profiles", "skip.tmp"), "tmp");
        File.WriteAllText(Path.Combine(targetDir, "config.json"), """{"source":"previous-target"}""");

        var (ok, copied, _) = AppPaths.ForceMigrateFromLegacyDirectory(legacyDir, targetDir);
        Assert.True(ok);
        Assert.True(copied >= 1);
        Assert.Equal("""{"source":"legacy-manual"}""", File.ReadAllText(Path.Combine(targetDir, "config.json")));
        Assert.Equal("""{"source":"previous-target"}""", File.ReadAllText(Path.Combine(targetDir, "config.json.pre-migrate.bak")));
        Assert.False(Directory.Exists(Path.Combine(targetDir, "warmup-profiles")));
        Assert.True(File.Exists(Path.Combine(legacyDir, "config.json")));
    }
}
