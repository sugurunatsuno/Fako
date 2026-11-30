using System.IO;
using Fako.Models;
using Xunit;

namespace Fako.Tests;

/// <summary>
/// タグフェンスの幽霊項目フィルター（<see cref="TagFenceFilter"/>）のテスト。
/// <para>
/// tags.json には削除・移動済みのパスが残る（ユーザーのデータなので自動では消さない）ため、
/// 一覧に出す前に実在するものだけを通す。ここでは実在判定を差し替え、
/// 順序・除外件数・フォルダー混在・空入力などの境界を見る。
/// </para>
/// </summary>
public sealed class TagFenceFilterTests : IDisposable
{
    private readonly string _tempDir;

    public TagFenceFilterTests()
    {
        _tempDir = TestTemp.CreateDirectory();
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    /// <summary>指定したパスだけが実在する、という判定を作る。</summary>
    private static Func<string, bool> Existing(params string[] paths)
    {
        var set = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return set.Contains;
    }

    [Fact]
    public void Visible_KeepsExistingPathsInOriginalOrder()
    {
        const string keepA = @"C:\Docs\a.txt";
        const string gone = @"C:\Docs\gone.txt";
        const string keepB = @"C:\Docs\b.txt";
        const string moved = @"C:\Old\moved.txt";

        var visible = TagFenceFilter.Visible(
            new[] { keepA, gone, keepB, moved }, Existing(keepB, keepA), out int hidden);

        // 元の順序（タグのお気に入り順ではなく列挙順）を保ち、消えた 2 件だけを外す
        Assert.Equal(new[] { keepA, keepB }, visible.ToArray());
        Assert.Equal(2, hidden);
    }

    [Fact]
    public void Visible_EmptyInput_ReturnsEmptyAndNoHidden()
    {
        var visible = TagFenceFilter.Visible(Array.Empty<string>(), TagFenceFilter.Exists, out int hidden);

        Assert.Empty(visible);
        Assert.Equal(0, hidden);
    }

    [Fact]
    public void Visible_AllMissing_ReturnsEmptyAndCountsAll()
    {
        var visible = TagFenceFilter.Visible(
            new[] { @"C:\a.txt", @"C:\b.txt", @"C:\c.txt" }, _ => false, out int hidden);

        Assert.Empty(visible);
        Assert.Equal(3, hidden);
    }

    [Fact]
    public void Visible_KeepsDuplicatesAsGiven()
    {
        // 重複の除去はしない（GetPathsForTag がキーで 1 件にまとめる役目）。
        var visible = TagFenceFilter.Visible(
            new[] { @"C:\a.txt", @"C:\a.txt" }, Existing(@"C:\a.txt"), out int hidden);

        Assert.Equal(2, visible.Count);
        Assert.Equal(0, hidden);
    }

    [Fact]
    public void Visible_ChecksEachPathOnceInOrder()
    {
        var asked = new List<string>();
        var paths = new[] { @"C:\a.txt", @"C:\b.txt", @"C:\c.txt" };

        TagFenceFilter.Visible(paths, path =>
        {
            asked.Add(path);
            return path != @"C:\b.txt";
        }, out int hidden);

        // ファイルシステムへの問い合わせは 1 件 1 回だけ（同じパスを二度引かない）
        Assert.Equal(paths, asked);
        Assert.Equal(1, hidden);
    }

    [Fact]
    public void Missing_ReturnsOnlyMissingPathsInOrder()
    {
        const string goneA = @"C:\Docs\gone-a.txt";
        const string goneB = @"C:\Docs\gone-b.txt";

        var missing = TagFenceFilter.Missing(
            new[] { @"C:\Docs\a.txt", goneA, goneB }, Existing(@"C:\Docs\a.txt"));

        Assert.Equal(new[] { goneA, goneB }, missing.ToArray());
    }

    [Fact]
    public void Exists_SeesFilesAndFoldersAndIgnoresGonePaths()
    {
        var file = Path.Combine(_tempDir, "tagged.txt");
        var folder = Path.Combine(_tempDir, "tagged-folder");
        File.WriteAllText(file, "");
        Directory.CreateDirectory(folder);

        try
        {
            // フォルダーにもタグを付けられるので、ファイルと同じく実在として扱う
            Assert.True(TagFenceFilter.Exists(file));
            Assert.True(TagFenceFilter.Exists(folder));
            Assert.False(TagFenceFilter.Exists(Path.Combine(_tempDir, "missing.txt")));
            Assert.False(TagFenceFilter.Exists(Path.Combine(_tempDir, "missing-folder")));
            Assert.False(TagFenceFilter.Exists(""));

            // ファイル・フォルダー・消えたパスを混ぜた列挙（フォルダー混在）
            var visible = TagFenceFilter.Visible(
                new[] { file, Path.Combine(_tempDir, "missing.txt"), folder },
                TagFenceFilter.Exists, out int hidden);

            Assert.Equal(new[] { file, folder }, visible.ToArray());
            Assert.Equal(1, hidden);
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(folder);
        }
    }
}
