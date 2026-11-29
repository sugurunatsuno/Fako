using System.IO;
using Fako.Models;
using Xunit;

namespace Fako.Tests;

public sealed class ConfigRecoveryTests : IDisposable
{
    private readonly string _dir = TestTemp.CreateDirectory();
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void MissingDirectory_AllowsFirstSave()
    {
        var store = new ConfigStore(Path.Combine(_dir, "first-run"));
        var config = store.Load();
        Assert.False(store.SaveBlocked);
        Assert.Null(store.RecoveryBackupPath);
        store.Save(config);
        Assert.True(File.Exists(store.FilePath));
    }

    [Fact]
    public void FirstSave_DoesNotReplaceFileRestoredAfterLoad()
    {
        var store = new ConfigStore(_dir);
        var fresh = store.Load();
        File.WriteAllText(store.FilePath, "{}");
        Assert.Throws<ConfigConflictException>(() => store.Save(fresh));
        Assert.Equal("{}", File.ReadAllText(store.FilePath));
        store.Save(store.Load(), allowOverwrite: true);
    }

    [Fact]
    public void LockedValidConfig_BlocksEvenAfterUnlockUntilSuccessfulReload()
    {
        var store = new ConfigStore(_dir);
        var original = """{"Fences":[{"Title":"元の配置"}]}""";
        File.WriteAllText(store.FilePath, original);
        using (File.Open(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => store.Load());

        Assert.True(store.SaveBlocked);
        Assert.Throws<InvalidOperationException>(() => store.Save(new AppConfig()));
        Assert.Equal(original, File.ReadAllText(store.FilePath));
        Assert.Empty(Directory.GetFiles(_dir, "config.bad-*.json"));
        var loaded = store.Load();
        Assert.Equal("元の配置", Assert.Single(loaded.Fences).Title);
        Assert.False(store.SaveBlocked);
        store.Save(loaded);
    }

    [Fact]
    public void UnreadablePath_IsNotTreatedAsFirstRun()
    {
        var store = new ConfigStore(_dir);
        Directory.CreateDirectory(store.FilePath); // File.Exists は false だが、読み取れる設定ファイルではない
        Assert.Throws<IOException>(() => store.Load());
        Assert.Throws<InvalidOperationException>(() => store.Save(new AppConfig()));
    }

    [Theory]
    [InlineData("{interrupted")]
    [InlineData("null")]
    public void FailedQuarantine_BlocksSaveUntilOriginalHasBeenPreserved(string broken)
    {
        var store = new ConfigStore(_dir);
        File.WriteAllText(store.FilePath, broken);
        // 読み込みは許し、退避のための名前変更だけを Windows の共有モードで拒否する。
        using (File.Open(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => store.Load());
        Assert.Null(store.RecoveryBackupPath);
        Assert.Throws<InvalidOperationException>(() => store.Save(new AppConfig()));
        Assert.Equal(broken, File.ReadAllText(store.FilePath));

        var fresh = store.Load();
        var backup = Assert.Single(Directory.GetFiles(_dir, "config.bad-*.json"));
        Assert.Equal(backup, store.RecoveryBackupPath);
        store.Save(fresh);
        Assert.Equal(broken, File.ReadAllText(backup));
        Assert.Empty(store.Load().Fences);
        Assert.Null(store.RecoveryBackupPath);
    }

    [Fact]
    public void FirstSave_WhenAnotherConfigAppears_ThrowsConflictAndLeavesNoTempFile()
    {
        var store = new ConfigStore(Path.Combine(_dir, "conflict"));
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        var fresh = store.Load();
        File.WriteAllText(store.FilePath, "{}");

        var conflict = Assert.Throws<ConfigConflictException>(() => store.Save(fresh));

        Assert.Contains("config.json", conflict.Message);
        Assert.Equal("{}", File.ReadAllText(store.FilePath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(store.FilePath)!, "*.tmp"));
    }

    [Fact]
    public void ExplicitOverwrite_ReplacesTheRestoredFileAfterConfirmation()
    {
        var store = new ConfigStore(Path.Combine(_dir, "overwrite"));
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        var fresh = store.Load();
        fresh.Fences.Add(new FenceConfig { Title = "この設定" });
        File.WriteAllText(store.FilePath, "{}");

        store.Save(fresh, allowOverwrite: true);

        var reloaded = store.Load();
        Assert.Equal("この設定", Assert.Single(reloaded.Fences).Title);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(store.FilePath)!, "*.tmp"));
    }

    [Fact]
    public void BlockSaves_StopsFurtherSavesUntilReload()
    {
        var store = new ConfigStore(_dir);
        var config = store.Load();

        store.BlockSaves();

        Assert.True(store.SaveBlocked);
        Assert.Throws<InvalidOperationException>(() => store.Save(config));
    }

    [Fact]
    public void FailedSave_LeavesNoTempFileBehind()
    {
        var store = new ConfigStore(_dir);
        var config = store.Load();
        // 保存先を開いている間は置き換えに失敗する（内容は壊さない）
        using (File.Open(store.FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<Exception>(() => store.Save(config));

        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }
}
