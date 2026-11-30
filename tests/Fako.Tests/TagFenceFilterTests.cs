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
/// <para>
/// 重要なのは <see cref="TagPathStatus"/> が 3 値であること。ネットワーク切断・アクセス拒否でも
/// <see cref="File.Exists(string)"/> は false を返すので、「見つからない（Missing）」と
/// 「判断できない（Unknown）」を混ぜると、整理でタグ付与情報を消してしまう。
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

    /// <summary>指定したパスの判定を返す判定関数を作る（指定外は Missing）。</summary>
    private static Func<string, TagPathStatus> Statuses(params (string Path, TagPathStatus Status)[] entries)
    {
        var map = new Dictionary<string, TagPathStatus>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, status) in entries) map[path] = status;
        return path => map.TryGetValue(path, out var status) ? status : TagPathStatus.Missing;
    }

    // ------------------------------------------------------------------
    // Filter: Present / Missing / Unknown の分離
    // ------------------------------------------------------------------

    [Fact]
    public void Filter_KeepsPresentInOriginalOrderAndSplitsTheRest()
    {
        const string keepA = @"C:\Docs\a.txt";
        const string gone = @"C:\Docs\gone.txt";
        const string keepB = @"C:\Docs\b.txt";
        const string unreachable = @"\\nas\share\c.txt";

        var listing = TagFenceFilter.Filter(
            new[] { keepA, gone, keepB, unreachable },
            Statuses(
                (keepA, TagPathStatus.Present),
                (keepB, TagPathStatus.Present),
                (unreachable, TagPathStatus.Unknown)));

        // 元の順序（タグのお気に入り順ではなく列挙順）を保ち、見えない 2 件は理由つきで分ける
        Assert.Equal(new[] { keepA, keepB }, listing.Visible.ToArray());
        Assert.Equal(new[] { gone }, listing.Missing.ToArray());
        Assert.Equal(1, listing.Unknown);
        Assert.Equal(2, listing.HiddenCount);
        Assert.True(listing.HasUnreachable);
    }

    [Fact]
    public void Filter_UnknownIsNotTreatedAsMissing()
    {
        // 切断された共有・アクセス拒否は「存在しない」ではないので、整理の対象（Missing）に入れない
        const string present = @"C:\open\a.txt";
        const string denied = @"C:\locked\b.txt";
        const string disconnected = @"\\nas\share\c.txt";
        const string gone = @"C:\open\gone.txt";

        var listing = TagFenceFilter.Filter(
            new[] { present, denied, disconnected, gone },
            Statuses(
                (present, TagPathStatus.Present),
                (denied, TagPathStatus.Unknown),
                (disconnected, TagPathStatus.Unknown),
                (gone, TagPathStatus.Missing)));

        Assert.Equal(new[] { present }, listing.Visible.ToArray());
        Assert.Equal(new[] { gone }, listing.Missing.ToArray());
        Assert.Equal(2, listing.Unknown);
    }

    [Fact]
    public void Filter_EmptyInput_ReturnsEmptyAndNoHidden()
    {
        var listing = TagFenceFilter.Filter(Array.Empty<string>(), TagFenceFilter.Probe);

        Assert.Empty(listing.Visible);
        Assert.Empty(listing.Missing);
        Assert.Equal(0, listing.Unknown);
        Assert.Equal(0, listing.HiddenCount);
        Assert.False(listing.HasUnreachable);
    }

    [Fact]
    public void Filter_AllMissing_ReturnsEmptyVisibleAndCountsAll()
    {
        var listing = TagFenceFilter.Filter(
            new[] { @"C:\a.txt", @"C:\b.txt", @"C:\c.txt" }, _ => TagPathStatus.Missing);

        Assert.Empty(listing.Visible);
        Assert.Equal(3, listing.Missing.Count);
        Assert.Equal(0, listing.Unknown);
    }

    [Fact]
    public void Filter_KeepsDuplicatesAsGiven()
    {
        // 重複の除去はしない（GetPathsForTag がキーで 1 件にまとめる役目）。
        var listing = TagFenceFilter.Filter(
            new[] { @"C:\a.txt", @"C:\a.txt" },
            Statuses((@"C:\a.txt", TagPathStatus.Present)));

        Assert.Equal(2, listing.Visible.Count);
        Assert.Equal(0, listing.HiddenCount);
    }

    [Fact]
    public void Filter_ChecksEachPathOnceInOrder()
    {
        var asked = new List<string>();
        var paths = new[] { @"C:\a.txt", @"C:\b.txt", @"C:\c.txt" };

        TagFenceFilter.Filter(paths, path =>
        {
            asked.Add(path);
            return path == @"C:\b.txt" ? TagPathStatus.Unknown : TagPathStatus.Present;
        });

        // ファイルシステムへの問い合わせは 1 件 1 回だけ（同じパスを二度引かない）
        Assert.Equal(paths, asked);
    }

    // ------------------------------------------------------------------
    // MissingOnly: 整理の対象（Missing だけ）
    // ------------------------------------------------------------------

    [Fact]
    public void MissingOnly_ReturnsOnlyMissingPathsInOrder()
    {
        const string goneA = @"C:\Docs\gone-a.txt";
        const string goneB = @"C:\Docs\gone-b.txt";
        const string denied = @"C:\locked\denied.txt";

        var missing = TagFenceFilter.MissingOnly(
            new[] { @"C:\Docs\a.txt", goneA, denied, goneB },
            Statuses(
                (@"C:\Docs\a.txt", TagPathStatus.Present),
                (denied, TagPathStatus.Unknown)));

        Assert.Equal(new[] { goneA, goneB }, missing.ToArray());
    }

    [Fact]
    public void MissingOnly_ExcludesUnknownSoTagsAreNotRemovedForDisconnectedShares()
    {
        var missing = TagFenceFilter.MissingOnly(
            new[] { @"\\nas\share\a.txt", @"C:\locked\b.txt" },
            _ => TagPathStatus.Unknown);

        Assert.Empty(missing);
    }

    // ------------------------------------------------------------------
    // 判定の差し替え: Missing → Present / Missing → Unknown の遷移
    // ------------------------------------------------------------------

    [Fact]
    public void InjectedProbe_SeesMissingBecomePresentAfterTheFileComesBack()
    {
        const string path = @"D:\Projects\restored.bin";
        var current = TagPathStatus.Missing;
        Func<string, TagPathStatus> probe = _ => current;

        // 安定した Missing（2 回続けて同じ判定）
        Assert.Equal(new[] { path }, TagFenceFilter.MissingOnly(new[] { path }, probe).ToArray());
        Assert.Equal(new[] { path }, TagFenceFilter.MissingOnly(new[] { path }, probe).ToArray());

        // 接続が戻って実在するようになったら、整理の対象から外れる
        current = TagPathStatus.Present;
        Assert.Empty(TagFenceFilter.MissingOnly(new[] { path }, probe));
        Assert.Equal(new[] { path }, TagFenceFilter.Filter(new[] { path }, probe).Visible.ToArray());
    }

    [Fact]
    public void InjectedProbe_SeesMissingBecomeUnknownWhenTheShareGoesAway()
    {
        const string path = @"\\nas\share\folder\a.txt";
        var current = TagPathStatus.Missing;
        Func<string, TagPathStatus> probe = _ => current;

        Assert.Single(TagFenceFilter.MissingOnly(new[] { path }, probe));

        // 共有が切れたら「不在を確認できた」とは言えない（Missing → Unknown）
        current = TagPathStatus.Unknown;
        Assert.Empty(TagFenceFilter.MissingOnly(new[] { path }, probe));
        var listing = TagFenceFilter.Filter(new[] { path }, probe);
        Assert.Empty(listing.Visible);
        Assert.Empty(listing.Missing);
        Assert.Equal(1, listing.Unknown);
    }

    // ------------------------------------------------------------------
    // 既定の判定（実ファイルシステム）
    // ------------------------------------------------------------------

    [Fact]
    public void Probe_SeesFilesAndFoldersAsPresent()
    {
        var file = Path.Combine(_tempDir, "tagged.txt");
        var folder = Path.Combine(_tempDir, "tagged-folder");
        File.WriteAllText(file, "");
        Directory.CreateDirectory(folder);

        try
        {
            // フォルダーにもタグを付けられるので、ファイルと同じく実在として扱う
            Assert.Equal(TagPathStatus.Present, TagFenceFilter.Probe(file));
            Assert.Equal(TagPathStatus.Present, TagFenceFilter.Probe(folder));
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(folder);
        }
    }

    [Fact]
    public void Probe_ExistingParentWithNoSuchNameIsMissing()
    {
        var goneFile = Path.Combine(_tempDir, "missing.txt");
        var goneFolder = Path.Combine(_tempDir, "missing-folder");

        // 親（_tempDir）は読めるので、不在を確認できた＝Missing
        Assert.Equal(TagPathStatus.Missing, TagFenceFilter.Probe(goneFile));
        Assert.Equal(TagPathStatus.Missing, TagFenceFilter.Probe(goneFolder));

        // 何度引いても同じ（安定 Missing）
        Assert.Equal(TagPathStatus.Missing, TagFenceFilter.Probe(goneFile));
    }

    [Fact]
    public void Probe_MissingBecomesPresentWhenFileAppears()
    {
        var file = Path.Combine(_tempDir, "comes-back.txt");

        Assert.Equal(TagPathStatus.Missing, TagFenceFilter.Probe(file));

        File.WriteAllText(file, "");
        try
        {
            Assert.Equal(TagPathStatus.Present, TagFenceFilter.Probe(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Probe_MissingBecomesUnknownWhenTheParentDisappears()
    {
        var parent = Path.Combine(_tempDir, "sub");
        var file = Path.Combine(parent, "a.txt");
        Directory.CreateDirectory(parent);

        try
        {
            Assert.Equal(TagPathStatus.Missing, TagFenceFilter.Probe(file));
        }
        finally
        {
            Directory.Delete(parent);
        }

        // 親が無い＝不在を確認できない（切断・権限の可能性）。「存在しない」とは扱わない
        Assert.Equal(TagPathStatus.Unknown, TagFenceFilter.Probe(file));
    }

    [Fact]
    public void Probe_TrailingSeparatorIsJudgedLikeTheFolderItself()
    {
        var folder = Path.Combine(_tempDir, "tagged-folder");
        Directory.CreateDirectory(folder);

        try
        {
            Assert.Equal(TagPathStatus.Present, TagFenceFilter.Probe(folder));
            Assert.Equal(TagPathStatus.Present, TagFenceFilter.Probe(folder + "\\"));
        }
        finally
        {
            Directory.Delete(folder);
        }

        // 消えたフォルダーも、末尾の区切りの有無で判定が変わらない（親が読めるので Missing）
        Assert.Equal(TagPathStatus.Missing, TagFenceFilter.Probe(folder));
        Assert.Equal(TagPathStatus.Missing, TagFenceFilter.Probe(folder + "\\"));
    }

    [Fact]
    public void Probe_WildcardNameIsUnknown()
    {
        // ワイルドカードは親の列挙でパターン扱いになり、不在を確認できない
        Assert.Equal(TagPathStatus.Unknown, TagFenceFilter.Probe(Path.Combine(_tempDir, "*.txt")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Probe_BlankPathIsUnknown(string path) =>
        Assert.Equal(TagPathStatus.Unknown, TagFenceFilter.Probe(path));

    [Fact]
    public void Probe_ShellItemsAreUnknown()
    {
        // ごみ箱・PC などはファイルシステム上のパスではない（存在を判定できない）
        Assert.Equal(TagPathStatus.Unknown, TagFenceFilter.Probe("::{645FF040-5081-101B-9F08-00AA002F954E}"));
        Assert.Equal(TagPathStatus.Unknown, TagFenceFilter.Probe(@"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"));
    }

    [Fact]
    public void Probe_PathWithNulCharacterIsUnknownWithoutThrowing()
    {
        // 不正なパスは例外にせず「判断できない」にする
        Assert.Equal(TagPathStatus.Unknown, TagFenceFilter.Probe("C:\\temp\\bad\0name.txt"));
    }

    [Fact]
    public void Filter_MixesFilesFoldersAndGonePaths()
    {
        var file = Path.Combine(_tempDir, "tagged.txt");
        var folder = Path.Combine(_tempDir, "tagged-folder");
        var gone = Path.Combine(_tempDir, "missing.txt");
        File.WriteAllText(file, "");
        Directory.CreateDirectory(folder);

        try
        {
            var listing = TagFenceFilter.Filter(new[] { file, gone, folder }, TagFenceFilter.Probe);

            Assert.Equal(new[] { file, folder }, listing.Visible.ToArray());
            Assert.Equal(new[] { gone }, listing.Missing.ToArray());
            Assert.Equal(0, listing.Unknown);
            Assert.Equal(1, listing.HiddenCount);
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(folder);
        }
    }
}
