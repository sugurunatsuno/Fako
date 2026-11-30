using System.IO;
using Fako.Models;
using Xunit;

namespace Fako.Tests;

/// <summary>
/// タグ対象パスの正規化（表記ゆれの吸収）と、RustyfilesTagStore がそれを照合に使うことの退行防止テスト。
/// Rustyfiles は小文字化したキー（layouts.json）や <c>\\?\</c> 接頭辞付きのパス（desktop-layout.json）を
/// 書き出す箇所があり、完全一致のままだと Fako が同じファイルを別物として重複登録してしまう。
/// </summary>
public sealed class TagPathTests
{
    [Theory]
    [InlineData(@"C:\Docs\a.txt")]
    [InlineData(@"c:\docs\A.TXT")]
    [InlineData(@"\\?\C:\Docs\a.txt")]
    [InlineData(@"\??\C:\Docs\a.txt")]
    [InlineData(@"C:\Docs\a.txt\")]
    [InlineData("C:/Docs/a.txt")]
    public void Key_MakesEquivalentSpellingsIdentical(string spelling)
    {
        // 大文字小文字・拡張プレフィックス・区切りの種類・末尾の区切りが違っても同じキーになる
        Assert.Equal(@"C:\DOCS\A.TXT", TagPath.Key(spelling));
    }

    [Theory]
    [InlineData(@"C:\Docs\a.txt", @"C:\Docs\a.txt")]
    [InlineData(@"\\?\C:\Docs\a.txt", @"C:\Docs\a.txt")]
    [InlineData(@"C:/Docs/a.txt", @"C:\Docs\a.txt")]
    [InlineData(@"C:\Docs\a.txt\", @"C:\Docs\a.txt")]
    [InlineData(@"\\?\UNC\server\share\dir\a.txt", @"\\server\share\dir\a.txt")]
    [InlineData(@"C:/Docs/./sub/../a.txt", @"C:\Docs\a.txt")]   // 相対要素も畳む
    public void Canonicalize_ReturnsAbsolutePathWithoutExtendedPrefix(string input, string expected)
    {
        Assert.Equal(expected, TagPath.Canonicalize(input));
    }

    [Fact]
    public void Canonicalize_KeepsDriveAndUncRootsIntact()
    {
        // ルートは削り過ぎない（"C:\" を "C:" に、UNC ルートを区切り無しへ壊さない）
        Assert.Equal(@"C:\", TagPath.Canonicalize(@"C:\"));
        Assert.Equal(@"C:\", TagPath.Canonicalize("C:/"));
        Assert.Equal(@"C:\", TagPath.Canonicalize(@"\\?\C:\"));

        Assert.Equal(@"\\server\share", TagPath.Canonicalize(@"\\server\share"));
        Assert.Equal(@"\\server\share", TagPath.Canonicalize(@"\\server\share\"));
        Assert.Equal(@"\\server\share", TagPath.Canonicalize(@"\\?\UNC\server\share\"));

        // ルート配下のディレクトリは末尾の区切りだけ落ちる
        Assert.Equal(@"C:\Docs", TagPath.Canonicalize(@"C:\Docs\"));
        Assert.Equal(@"\\server\share\Docs", TagPath.Canonicalize(@"\\server\share\Docs\"));
    }

    [Fact]
    public void Canonicalize_ReturnsEmptyStringForNullOrEmpty()
    {
        Assert.Equal("", TagPath.Canonicalize(null));
        Assert.Equal("", TagPath.Canonicalize(""));
        Assert.Equal("", TagPath.Key(null));
        Assert.Equal("", TagPath.Key(""));
    }

    [Fact]
    public void Canonicalize_DoesNotThrowOnRelativeOrInvalidInput()
    {
        // 相対パスは絶対化する（例外にしない）
        var relative = TagPath.Canonicalize(@"docs\a.txt");
        Assert.True(Path.IsPathRooted(relative));
        Assert.NotEqual("", relative);

        // 不正な文字・空白だけ・制御文字でも例外にせず、入力をそのまま返す
        foreach (var bad in new[] { "C:\\Docs\\a\0b.txt", "C:\\Docs\\a|b.txt", "  ", "\u0001" })
        {
            var canonical = Record.Exception(() => TagPath.Canonicalize(bad));
            var key = Record.Exception(() => TagPath.Key(bad));

            Assert.Null(canonical);
            Assert.Null(key);
        }

        Assert.Equal("C:\\Docs\\a\0b.txt", TagPath.Canonicalize("C:\\Docs\\a\0b.txt"));
    }

    [Fact]
    public void SetTag_StoresCanonicalizedPathForNewItem()
    {
        var store = RustyfilesTagStore.Empty();
        var def = store.AddTagDef("赤", "#EF4444")!;

        Assert.True(store.SetTag("C:/Docs/./sub/../a.txt", def.Id, assign: true));

        // 新規追加のときだけ正規化した表記を保存する
        Assert.Equal(@"C:\Docs\a.txt", Assert.Single(store.Items).Path);
    }

    [Fact]
    public void SetTag_SameFileInThreeSpellings_AddsOnlyOneItem()
    {
        var store = RustyfilesTagStore.Empty();
        var def = store.AddTagDef("赤", "#EF4444")!;

        Assert.True(store.SetTag(@"C:\Docs\a.txt", def.Id, assign: true));
        Assert.False(store.SetTag(@"c:\docs\A.TXT", def.Id, assign: true));        // 既に付いている
        Assert.False(store.SetTag(@"\\?\C:\Docs\a.txt", def.Id, assign: true));     // 同上
        Assert.False(store.SetTag(@"C:\Docs\a.txt\", def.Id, assign: true));        // 同上

        // 表記が違っても items は 1 件だけ（重複登録しない）
        var only = Assert.Single(store.Items);
        Assert.Equal(@"C:\Docs\a.txt", only.Path);
        Assert.Single(only.Tags);

        _ = Assert.Single(store.GetTagsForPath("C:/Docs/a.txt"));
        _ = Assert.Single(store.GetPathsForTag(def.Id));

        // 解除も表記に依存しない
        Assert.True(store.SetTag(@"\\?\C:\Docs\a.txt", def.Id, assign: false));
        Assert.Empty(store.Items);
    }

    [Fact]
    public void SetTag_DoesNotRewriteExistingItemPath()
    {
        var store = RustyfilesTagStore.Empty();
        var red = store.AddTagDef("赤", "#EF4444")!;
        var blue = store.AddTagDef("青", "#3B82F6")!;

        Assert.True(store.SetTag(@"c:\docs\A.TXT", red.Id, assign: true));
        var stored = Assert.Single(store.Items).Path;

        // 別タグを別表記で付け外ししても、既存 item の Path 文字列は変わらない
        Assert.True(store.SetTag(@"\\?\C:\DOCS\a.txt", blue.Id, assign: true));
        Assert.True(store.SetTag(@"C:\Docs\a.txt\", red.Id, assign: false));

        var only = Assert.Single(store.Items);
        Assert.Equal(stored, only.Path);
        Assert.Equal(@"c:\docs\A.TXT", only.Path);
        Assert.Equal(new[] { blue.Id }, only.Tags);
        Assert.Equal(new[] { blue.Id }, store.GetTagsForPath(@"C:\Docs\a.txt").Select(d => d.Id));
    }

    [Fact]
    public void GetPathsForTag_CollapsesSpellingVariantsToFirstStoredPath()
    {
        var store = RustyfilesTagStore.Empty();
        var def = store.AddTagDef("赤", "#EF4444")!;

        // 既存の tags.json に表記違いで 3 件並んでいる状態を作る
        store.Items.Add(new RustyfilesTaggedItem { Path = @"C:\Docs\a.txt", Tags = new List<int> { def.Id } });
        store.Items.Add(new RustyfilesTaggedItem { Path = @"c:\docs\A.TXT", Tags = new List<int> { def.Id } });
        store.Items.Add(new RustyfilesTaggedItem { Path = @"\\?\C:\Docs\a.txt", Tags = new List<int> { def.Id } });

        // 返すのは最初の 1 件が保存しているパス文字列（ファイル操作にそのまま使える）
        Assert.Equal(@"C:\Docs\a.txt", Assert.Single(store.GetPathsForTag(def.Id)));
    }

    [Fact]
    public void CorruptItems_EmptyPathAndDuplicateKeys_DoNotThrow()
    {
        var store = RustyfilesTagStore.Empty();
        var def = store.AddTagDef("赤", "#EF4444")!;

        store.Items.Add(new RustyfilesTaggedItem { Path = "", Tags = new List<int> { def.Id } });
        store.Items.Add(new RustyfilesTaggedItem { Path = @"C:\Docs\a.txt", Tags = new List<int> { def.Id } });
        store.Items.Add(new RustyfilesTaggedItem { Path = @"C:\Docs\A.TXT", Tags = new List<int> { def.Id } });
        store.Items.Add(new RustyfilesTaggedItem { Path = null!, Tags = new List<int>() });

        // 空パスはどのファイルにも一致させない
        Assert.Empty(store.GetTagsForPath(""));
        Assert.Empty(store.GetTagsForPath(null!));

        // 重複 Key は最初の 1 件を優先する
        _ = Assert.Single(store.GetTagsForPath(@"C:\Docs\a.txt"));
        Assert.Equal(@"C:\Docs\a.txt", Assert.Single(store.GetPathsForTag(def.Id)));

        // 空パスでは item を増やさない
        Assert.False(store.SetTag("", def.Id, assign: true));
        Assert.False(store.SetTag("", def.Id, assign: false));
        Assert.Equal(4, store.Items.Count);

        // 解除も先頭の 1 件だけを対象にする（重複した 2 件目は残る）
        Assert.True(store.SetTag(@"\\?\C:\Docs\a.txt", def.Id, assign: false));
        Assert.Equal(3, store.Items.Count);
        Assert.DoesNotContain(store.Items, i => i.Path == @"C:\Docs\a.txt");
        Assert.Contains(store.Items, i => i.Path == @"C:\Docs\A.TXT");
    }
}
