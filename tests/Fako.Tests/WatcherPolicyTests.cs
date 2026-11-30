using System.IO;
using Fako.Models;
using Xunit;

namespace Fako.Tests;

/// <summary>
/// 監視範囲を絞る判定（<see cref="WatcherPolicy"/>）のテスト。
/// <para>
/// %APPDATA%\rustyfiles には tags.json のほかに rustyfiles.log（動作中に追記される）・
/// settings.toml・desktop-layout.json（デスクトップのアイコン操作で書き換わる）がある。
/// これらでフェンス全体を作り直さないよう、タグを見るためだけの監視は tags.json だけに反応させる。
/// ここではパス文字列だけで決まる純粋な判定を、表記ゆれ・別名・混在・空入力まで見る。
/// </para>
/// </summary>
public sealed class WatcherPolicyTests
{
    private const string Roaming = @"C:\Users\user\AppData\Roaming\rustyfiles";

    private static string InRoaming(string fileName) => Path.Combine(Roaming, fileName);

    // ------------------------------------------------------------------
    // IsTagsFile
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("tags.json")]                       // 相対名
    [InlineData("TAGS.JSON")]                       // 大文字
    [InlineData("Tags.Json")]                       // 混在
    [InlineData(@"C:\Users\user\AppData\Roaming\rustyfiles\tags.json")]
    [InlineData(@"C:/Users/user/AppData/Roaming/rustyfiles/tags.json")] // 区切りが / でも同じ
    [InlineData(@"\\nas\profile\AppData\Roaming\rustyfiles\tags.json")] // UNC
    [InlineData("  tags.json  ")]                   // 前後の空白
    public void IsTagsFile_AcceptsTagsFileInAnyNotation(string path) =>
        Assert.True(WatcherPolicy.IsTagsFile(path));

    [Theory]
    [InlineData("rustyfiles.log")]
    [InlineData("settings.toml")]
    [InlineData("desktop-layout.json")]
    [InlineData("tags.json.tmp")]   // 書き込み中の一時ファイル
    [InlineData("tags.json.bak")]
    [InlineData("tags.jsonx")]      // 前方一致だけの別ファイル
    [InlineData("mytags.json")]
    [InlineData("tags")]
    [InlineData("tags.json\\")]     // ディレクトリ側
    public void IsTagsFile_RejectsOtherEntries(string path) =>
        Assert.False(WatcherPolicy.IsTagsFile(path));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void IsTagsFile_NullOrBlankIsFalseWithoutThrowing(string? path) =>
        Assert.False(WatcherPolicy.IsTagsFile(path));

    // ------------------------------------------------------------------
    // ShouldReload: 絞り込み監視（tags.json だけ）
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("tags.json")]
    [InlineData("TAGS.JSON")]
    [InlineData(@"C:\Users\user\AppData\Roaming\rustyfiles\tags.json")]
    public void ShouldReload_TagsOnly_ReloadsOnTagsFile(string path) =>
        Assert.True(WatcherPolicy.ShouldReload(new[] { path }, tagsOnly: true));

    [Theory]
    [InlineData("rustyfiles.log")]      // 動作中に追記される
    [InlineData("settings.toml")]
    [InlineData("desktop-layout.json")] // デスクトップのアイコン操作で書き換わる
    [InlineData("tags.json.tmp")]       // 書き込み中の一時ファイル
    public void ShouldReload_TagsOnly_IgnoresOtherChanges(string fileName)
    {
        // 監視するディレクトリは同じでも、タグの監視は tags.json 以外に反応しない
        Assert.False(WatcherPolicy.ShouldReload(new[] { InRoaming(fileName) }, tagsOnly: true));
    }

    [Fact]
    public void ShouldReload_TagsOnly_ReloadsWhenAnyPathIsTagsFile()
    {
        var paths = new[]
        {
            InRoaming("rustyfiles.log"),
            InRoaming("desktop-layout.json"),
            InRoaming("tags.json"),
        };

        Assert.True(WatcherPolicy.ShouldReload(paths, tagsOnly: true));
    }

    [Fact]
    public void ShouldReload_TagsOnly_IgnoresBatchWithoutTagsFile()
    {
        var paths = new[]
        {
            InRoaming("rustyfiles.log"),
            InRoaming("settings.toml"),
            InRoaming("tags.json.tmp"),
        };

        Assert.False(WatcherPolicy.ShouldReload(paths, tagsOnly: true));
    }

    [Fact]
    public void ShouldReload_TagsOnly_EmptyOrNullIsFalse()
    {
        Assert.False(WatcherPolicy.ShouldReload(Array.Empty<string>(), tagsOnly: true));
        Assert.False(WatcherPolicy.ShouldReload(null, tagsOnly: true));
    }

    [Fact]
    public void ShouldReload_TagsOnly_NullElementDoesNotThrow()
    {
        var paths = new string?[] { null, InRoaming("rustyfiles.log"), null };

        // null は「判定できない＝反応しない」として扱う（例外は投げない）
        Assert.False(WatcherPolicy.ShouldReload(paths!, tagsOnly: true));
        Assert.True(WatcherPolicy.ShouldReload(new string?[] { null, "tags.json" }!, tagsOnly: true));
    }

    // ------------------------------------------------------------------
    // ShouldReload: 通常のディレクトリ監視（従来どおり何でも読み直す）
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("rustyfiles.log")]
    [InlineData("settings.toml")]
    [InlineData("desktop-layout.json")]
    [InlineData("tags.json.tmp")]
    [InlineData("a.txt")]
    [InlineData("")]
    public void ShouldReload_Normal_WatchesAnyChange(string path) =>
        Assert.True(WatcherPolicy.ShouldReload(new[] { path }, tagsOnly: false));

    [Fact]
    public void ShouldReload_Normal_EmptyOrNullStillReloads()
    {
        // パスの無い通知（従来の振り分け用 Signal）でも、通常監視ならこれまでどおり読み直す
        Assert.True(WatcherPolicy.ShouldReload(Array.Empty<string>(), tagsOnly: false));
        Assert.True(WatcherPolicy.ShouldReload(null, tagsOnly: false));
    }

    [Fact]
    public void ShouldReload_Normal_NullElementDoesNotThrow()
    {
        var paths = new string?[] { null, InRoaming("rustyfiles.log") };

        Assert.True(WatcherPolicy.ShouldReload(paths!, tagsOnly: false));
    }

    // ------------------------------------------------------------------
    // ShouldWatchTags: tags.json を見る必要があるか（表示のしかたで変わる）
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(FenceMode.Tag, FenceView.Medium, false)]
    [InlineData(FenceMode.Tag, FenceView.Details, false)]
    [InlineData(FenceMode.Tag, FenceView.List, true)]
    public void ShouldWatchTags_TagFenceAlwaysWatches(FenceMode mode, FenceView view, bool tagsColumnVisible) =>
        Assert.True(WatcherPolicy.ShouldWatchTags(mode, view, tagsColumnVisible));

    [Theory]
    [InlineData(FenceView.ExtraLarge)]
    [InlineData(FenceView.Large)]
    [InlineData(FenceView.Medium)]
    [InlineData(FenceView.Small)]
    [InlineData(FenceView.List)]
    [InlineData(FenceView.Tiles)]
    public void ShouldWatchTags_OtherViewsWithoutTagsColumnDoNotWatch(FenceView view)
    {
        // タグを見せる場所が無いので、tags.json の変更を拾う必要はない
        Assert.False(WatcherPolicy.ShouldWatchTags(FenceMode.Shortcuts, view, tagsColumnVisible: false));
        Assert.False(WatcherPolicy.ShouldWatchTags(FenceMode.Portal, view, tagsColumnVisible: false));
        // タグフェンスは表示のしかたによらず必要
        Assert.True(WatcherPolicy.ShouldWatchTags(FenceMode.Tag, view, tagsColumnVisible: false));
    }

    [Fact]
    public void ShouldWatchTags_DetailsWithTagsColumnWatches()
    {
        // 詳細表示に切り替えた／タグ列を表示した時点で監視を張り直す必要がある
        Assert.True(WatcherPolicy.ShouldWatchTags(FenceMode.Shortcuts, FenceView.Details, tagsColumnVisible: true));
        Assert.True(WatcherPolicy.ShouldWatchTags(FenceMode.Portal, FenceView.Details, tagsColumnVisible: true));
        Assert.True(WatcherPolicy.ShouldWatchTags(FenceMode.Unsorted, FenceView.Details, tagsColumnVisible: true));
    }

    [Fact]
    public void ShouldWatchTags_DetailsWithoutTagsColumnDoesNotWatch() =>
        Assert.False(WatcherPolicy.ShouldWatchTags(FenceMode.Shortcuts, FenceView.Details, tagsColumnVisible: false));

    [Fact]
    public void ShouldWatchTags_TagsColumnOutsideDetailsIsIgnoredForNonTagFences()
    {
        // タグ列は詳細表示でしか出ないので、他の表示で「列が表示」と言われても監視しない
        Assert.False(WatcherPolicy.ShouldWatchTags(FenceMode.Shortcuts, FenceView.Medium, tagsColumnVisible: true));
    }

    // ------------------------------------------------------------------
    // Merge: ディレクトリと種別のまとめ
    // ------------------------------------------------------------------

    [Fact]
    public void Merge_DeduplicatesSameDirectoryIgnoringCase()
    {
        var merged = WatcherPolicy.Merge(new[]
        {
            (@"C:\Data", false),
            (@"c:\data", false),
        });

        var entry = Assert.Single(merged);
        Assert.Equal(@"C:\Data", entry.Dir);
        Assert.False(entry.TagsOnly);
    }

    [Fact]
    public void Merge_NormalWatchWinsForSameDirectory()
    {
        // ポータルとしてそのフォルダーを指定しているなら、中身の変化は全部見たい
        var merged = WatcherPolicy.Merge(new[]
        {
            (Roaming, true),
            (Roaming.ToUpperInvariant(), false),
        });

        var entry = Assert.Single(merged);
        Assert.False(entry.TagsOnly);
    }

    [Fact]
    public void Merge_KeepsTagsOnlyFlagForSeparateDirectories()
    {
        var merged = WatcherPolicy.Merge(new[]
        {
            (@"C:\Portal", false),
            (Roaming, true),
        });

        var byName = merged.ToDictionary(e => e.Dir, e => e.TagsOnly, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(2, byName.Count);
        Assert.False(byName[@"C:\Portal"]);
        Assert.True(byName[Roaming]);
    }

    [Fact]
    public void Merge_DropsBlankDirectoryNames()
    {
        var merged = WatcherPolicy.Merge(new[]
        {
            ("", false),
            ("   ", true),
            (Roaming, true),
        });

        Assert.True(Assert.Single(merged).TagsOnly);
    }

    [Fact]
    public void Merge_EmptyInputIsEmpty()
    {
        Assert.Empty(WatcherPolicy.Merge(Array.Empty<(string, bool)>()));
    }
}
