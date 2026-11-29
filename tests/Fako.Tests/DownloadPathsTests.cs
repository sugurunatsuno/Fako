using System.IO;
using Fako.Remote;
using Xunit;

namespace Fako.Tests;

public class DownloadPathsTests : IDisposable
{
    private readonly string _dir = TestTemp.CreateDirectory();
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void RecursiveNames_CollidingAfterConversion_KeepAllFilesAndFolders()
    {
        string SaveFolder(string parent, string remote, Action<string> fill) =>
            DownloadPaths.SaveDirectory(Path.Combine(parent, RemoteSession.SafeName(remote)), fill);
        string SaveByte(string parent, string remote, byte value) =>
            DownloadPaths.SaveFile(Path.Combine(parent, RemoteSession.SafeName(remote)), s => s.WriteByte(value));

        var result = SaveFolder(_dir, "parent", parent =>
        {
            SaveFolder(parent, "a:b", first =>
            {
                SaveByte(first, "a:b.txt", 1);
                SaveByte(first, "a?b.txt", 2);
            });
            SaveFolder(parent, "a?b", second => SaveByte(second, "child", 3));
            SaveByte(parent, "a_b", 4); // ファイルとフォルダーでも名前がぶつかる
        });
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Path.Combine(result, "a_b", "a_b.txt")));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Path.Combine(result, "a_b", "a_b (2).txt")));
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(Path.Combine(result, "a_b (2)", "child")));
        Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(Path.Combine(result, "a_b (3)")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedTransfer_LeavesDestinationAndLegacyPartIntact(bool overwrite)
    {
        var path = Path.Combine(_dir, "foo");
        File.WriteAllText(path, "destination");
        File.WriteAllText(path + ".fako-part", "not ours");
        Assert.Throws<EndOfStreamException>(() => DownloadPaths.SaveFile(path, s =>
        {
            s.WriteByte(1);
            throw new EndOfStreamException();
        }, overwrite));
        Assert.Equal("destination", File.ReadAllText(path));
        Assert.Equal("not ours", File.ReadAllText(path + ".fako-part"));
        Assert.Equal(2, Directory.GetFileSystemEntries(_dir).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SuccessfulTransfer_ReplacesDestinationOnlyOnExplicitOverwrite(bool overwrite)
    {
        var path = Path.Combine(_dir, "foo");
        File.WriteAllText(path, "before");
        File.WriteAllText(path + ".fako-part", "unrelated");
        var saved = DownloadPaths.SaveFile(path, s =>
        {
            s.WriteByte(42);
            Assert.Equal("before", File.ReadAllText(path));
        }, overwrite);
        Assert.Equal(overwrite ? path : Path.Combine(_dir, "foo (2)"), saved);
        if (!overwrite) Assert.Equal("before", File.ReadAllText(path));
        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(saved));
        Assert.Equal("unrelated", File.ReadAllText(path + ".fako-part"));
        Assert.Equal(overwrite ? 2 : 3, Directory.GetFileSystemEntries(_dir).Length);
    }

    [Fact]
    public void DestinationCreatedDuringTransfer_IsNotOverwritten()
    {
        var path = Path.Combine(_dir, "result.txt");
        var saved = DownloadPaths.SaveFile(path, s =>
        {
            s.WriteByte(2);
            File.WriteAllText(path, "concurrent");
        });
        Assert.Equal("concurrent", File.ReadAllText(path));
        Assert.Equal(Path.Combine(_dir, "result (2).txt"), saved);
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(saved));
    }

    [Fact]
    public void DirectoryTransferFailure_DoesNotPublishPartialTreeOrTouchExistingTree()
    {
        var path = Directory.CreateDirectory(Path.Combine(_dir, "tree")).FullName;
        File.WriteAllText(Path.Combine(path, "child"), "old");
        Assert.Throws<IOException>(() => DownloadPaths.SaveDirectory(path, staging =>
        {
            File.WriteAllText(Path.Combine(staging, "child"), "new");
            throw new IOException();
        }));
        Assert.Equal("old", File.ReadAllText(Path.Combine(path, "child")));
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(_dir)));
    }

    [Fact]
    public void SaveFile_MissingParent_CreatesIt()
    {
        var target = Path.Combine(_dir, "nested", "deeper", "file.bin");

        var saved = DownloadPaths.SaveFile(target, s => s.WriteByte(7));

        Assert.Equal(target, saved);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(target));
    }

    [Fact]
    public void SaveDirectory_MissingParent_CreatesIt()
    {
        var target = Path.Combine(_dir, "nested", "deeper", "folder");

        var saved = DownloadPaths.SaveDirectory(target, dir => File.WriteAllText(Path.Combine(dir, "a.txt"), "a"));

        Assert.Equal(target, saved);
        Assert.Equal("a", File.ReadAllText(Path.Combine(target, "a.txt")));
    }
}