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
}
