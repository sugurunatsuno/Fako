using System.IO;
using System.Text;
using Fako.Interop;
using Fako.Models;
using Xunit;

namespace Fako.Tests;

/// <summary>
/// Rustyfiles の tags.json の扱い（初回作成・next_id の正規化・壊れたファイルの保護）の退行防止テスト。
/// Rustyfiles は tags.json を起動時に作らず、最初にタグを付けたときに作る。
/// そのため「ファイルが無い＝タグ 0 件」であり、Fako 側が既定タグを捏造してはいけない。
/// <para>
/// tags.json のパス差し替えは静的状態なので、<see cref="RustyfilesTagBridgeCollection"/> で
/// 同じ状態を使うテストと直列に走らせる。
/// </para>
/// </summary>
[Collection(RustyfilesTagBridgeCollection.Name)]
public sealed class RustyfilesTagStoreTests
{
    [Fact]
    public void LoadTags_WhenFileMissing_ReturnsNoTagsAndDoesNotCreateFile()
    {
        var dir = TestTemp.CreateDirectory();
        var path = Path.Combine(dir, "tags.json");
        try
        {
            RustyfilesBridge.TagsPathOverride = path;
            RustyfilesBridge.InvalidateTagsCache();

            var store = RustyfilesBridge.LoadTags();

            // 既定タグ（英語名の 7 色）を捏造しない
            Assert.Empty(store.Defs);
            Assert.Empty(store.Items);
            Assert.Equal(1, store.NextId);
            Assert.False(RustyfilesBridge.TagsUnreadable);

            // 読み込みだけでファイルもディレクトリも作らない
            Assert.False(File.Exists(path));
            Assert.Empty(Directory.GetFileSystemEntries(dir));

            // 2 回目も同じ（キャッシュした既定タグを返さない）
            Assert.Empty(RustyfilesBridge.LoadTags().Defs);
            Assert.False(File.Exists(path));
        }
        finally
        {
            RustyfilesBridge.TagsPathOverride = null;
            RustyfilesBridge.InvalidateTagsCache();
        }
    }

    [Fact]
    public void CreateFirstTag_OnEmptyStore_AssignsIdOneAndNextIdTwo()
    {
        // モデル単体: 空ストアから最初のタグを作る
        var store = RustyfilesTagStore.Empty();
        var def = store.AddTagDef("  赤  ", "#EF4444")!;

        Assert.Equal(1, def.Id);
        Assert.Equal("赤", def.Name);   // 前後の空白だけ落とし、名前はそのまま
        Assert.Equal(2, store.NextId);
        Assert.Equal(2, store.NextTagId());
        Assert.Single(store.Defs);
    }

    [Fact]
    public void SaveTags_OnMissingFile_CreatesFileWithUserIdAndNormalizedNextId()
    {
        var dir = TestTemp.CreateDirectory();
        var path = Path.Combine(dir, "tags.json");
        try
        {
            RustyfilesBridge.TagsPathOverride = path;
            RustyfilesBridge.InvalidateTagsCache();

            var store = RustyfilesBridge.LoadTags();
            store.AddTagDef("赤", "#EF4444");
            Assert.True(RustyfilesBridge.SaveTags(store));

            Assert.True(File.Exists(path));
            var reloaded = RustyfilesBridge.LoadTags();
            var only = Assert.Single(reloaded.Defs);
            Assert.Equal(1, only.Id);
            Assert.Equal("赤", only.Name);
            Assert.Equal("#EF4444", only.Color);
            Assert.Equal(2, reloaded.NextId);

            // 2 件目は id=2、next_id=3
            reloaded.AddTagDef("青", "#3B82F6");
            Assert.True(RustyfilesBridge.SaveTags(reloaded));
            var again = RustyfilesBridge.LoadTags();
            Assert.Equal(new[] { "赤", "青" }, again.Defs.Select(d => d.Name));
            Assert.Equal(3, again.NextId);
        }
        finally
        {
            RustyfilesBridge.TagsPathOverride = null;
            RustyfilesBridge.InvalidateTagsCache();
        }
    }

    [Fact]
    public void ParseJson_NormalizesNextIdToMaxIdPlusOne()
    {
        // 既存 defs が id 5, 9（next_id がずれている）→ 10 に正規化する
        const string json = """
            {
              "defs": [
                { "id": 5, "name": "赤", "color": "#EF4444" },
                { "id": 9, "name": "青", "color": "#3B82F6" }
              ],
              "items": [],
              "next_id": 3
            }
            """;

        var store = RustyfilesTagStore.ParseJson(json);

        Assert.Equal(new[] { 5, 9 }, store.Defs.Select(d => d.Id));
        Assert.Equal(10, store.NextId);
        Assert.Equal(10, store.NextTagId());

        // 追加したタグは 10、next_id は 11
        Assert.Equal(10, store.AddTagDef("緑", "#22C55E")!.Id);
        Assert.Equal(11, store.NextId);
    }

    [Fact]
    public void CorruptJson_ReadsAsEmptyAndSaveIsRefusedWithoutChangingFile()
    {
        var dir = TestTemp.CreateDirectory();
        var path = Path.Combine(dir, "tags.json");
        const string corrupt = "{\"defs\": [{\"id\": 1, \"name\": \"赤\", \"colo";
        try
        {
            RustyfilesBridge.TagsPathOverride = path;
            RustyfilesBridge.InvalidateTagsCache();
            File.WriteAllText(path, corrupt, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var store = RustyfilesBridge.LoadTags();

            // 読み取りは「タグ無し」として扱う
            Assert.Empty(store.Defs);
            Assert.True(RustyfilesBridge.TagsUnreadable);

            // 保存は拒否され、ファイル内容は 1 バイトも変わらない
            store.AddTagDef("赤", "#EF4444");
            Assert.False(RustyfilesBridge.SaveTags(store));
            Assert.Equal(corrupt, File.ReadAllText(path, Encoding.UTF8));
            Assert.False(File.Exists(path + ".tmp"));

            // 拒否は繰り返し呼んでも同じ（キャッシュを固定していないので毎回読み直す）
            Assert.False(RustyfilesBridge.SaveTags(RustyfilesTagStore.Empty()));
            Assert.Equal(corrupt, File.ReadAllText(path, Encoding.UTF8));
        }
        finally
        {
            RustyfilesBridge.TagsPathOverride = null;
            RustyfilesBridge.InvalidateTagsCache();
        }
    }

    [Fact]
    public void UnreadableFile_RecoversOnNextLoadWhenFileIsRepaired()
    {
        var dir = TestTemp.CreateDirectory();
        var path = Path.Combine(dir, "tags.json");
        try
        {
            RustyfilesBridge.TagsPathOverride = path;
            RustyfilesBridge.InvalidateTagsCache();

            File.WriteAllText(path, "{ \"defs\": ", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Assert.Empty(RustyfilesBridge.LoadTags().Defs);
            Assert.True(RustyfilesBridge.TagsUnreadable);

            // Rustyfiles 側でタグが保存し直された（キャッシュを固定していないので次の読み込みで回復する）
            File.WriteAllText(
                path,
                """
                {
                  "defs": [{ "id": 1, "name": "赤", "color": "#EF4444" }],
                  "items": [{ "path": "C:\\Docs\\plan.md", "tags": [1] }],
                  "next_id": 2
                }
                """,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var recovered = RustyfilesBridge.LoadTags();

            Assert.False(RustyfilesBridge.TagsUnreadable);
            Assert.Equal("赤", Assert.Single(recovered.Defs).Name);
            Assert.Equal(2, recovered.NextId);
            Assert.Single(recovered.GetPathsForTag(1));

            // 回復後は保存できる
            recovered.AddTagDef("青", "#3B82F6");
            Assert.True(RustyfilesBridge.SaveTags(recovered));
        }
        finally
        {
            RustyfilesBridge.TagsPathOverride = null;
            RustyfilesBridge.InvalidateTagsCache();
        }
    }

    [Fact]
    public void JapaneseTagNames_ArePreservedWithoutTranslatingToEnglish()
    {
        var dir = TestTemp.CreateDirectory();
        var path = Path.Combine(dir, "tags.json");
        try
        {
            RustyfilesBridge.TagsPathOverride = path;
            RustyfilesBridge.InvalidateTagsCache();

            // 日本語 UI の Rustyfiles が書き出す形（名前は UI 言語の表示名）
            File.WriteAllText(
                path,
                """
                {
                  "defs": [
                    { "id": 1, "name": "赤", "color": "#EF4444" },
                    { "id": 2, "name": "オレンジ", "color": "#F97316" },
                    { "id": 3, "name": "黄", "color": "#EAB308" }
                  ],
                  "items": [],
                  "next_id": 4
                }
                """,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var store = RustyfilesBridge.LoadTags();

            Assert.Equal(new[] { "赤", "オレンジ", "黄" }, store.Defs.Select(d => d.Name));
            Assert.Equal(new[] { "#EF4444", "#F97316", "#EAB308" }, store.Defs.Select(d => d.Color));
            Assert.Equal(new[] { 1, 2, 3 }, store.Defs.Select(d => d.Id));
            Assert.Equal(4, store.NextId);

            // 保存し直しても名前は日本語のまま（英語名へ変換しない）
            Assert.True(RustyfilesBridge.SaveTags(store));
            RustyfilesBridge.InvalidateTagsCache();
            var reloaded = RustyfilesBridge.LoadTags();
            Assert.Equal(new[] { "赤", "オレンジ", "黄" }, reloaded.Defs.Select(d => d.Name));
        }
        finally
        {
            RustyfilesBridge.TagsPathOverride = null;
            RustyfilesBridge.InvalidateTagsCache();
        }
    }

    [Theory]
    [InlineData("")]                                                       // 空ファイル（書き込み途中）
    [InlineData("[]")]                                                     // ルートが配列
    [InlineData("{\"defs\": {}}")]                                         // defs が配列でない
    [InlineData("{\"defs\": [1, 2]}")]                                     // defs の要素がオブジェクトでない
    [InlineData("{\"defs\": [{\"name\": \"赤\"}]}")]                        // id が無い
    [InlineData("{\"defs\": [{\"id\": \"1\"}]}")]                           // id が数値でない
    [InlineData("{\"defs\": [{\"id\": 1}, {\"id\": 1}]}")]                  // id が重複
    [InlineData("{\"defs\": [], \"items\": {}}")]                           // items が配列でない
    [InlineData("{\"defs\": [], \"items\": [{\"path\": 1}]}")]              // path が文字列でない
    [InlineData("{\"defs\": [], \"items\": [{\"tags\": 1}]}")]              // tags が配列でない
    public void TryParseJson_RejectsBrokenStructure(string json)
    {
        Assert.False(RustyfilesTagStore.TryParseJson(json, out var store, out var failure));
        Assert.NotNull(failure);
        Assert.Empty(store.Defs);   // 失敗時は「タグ無し」を返す
    }

    [Theory]
    [InlineData("{\"defs\": [], \"items\": [], \"next_id\": 1}")]
    [InlineData("{\"defs\": [], \"items\": []}")]                          // next_id が無くても読める（1 に正規化）
    [InlineData("{\"defs\": [{\"id\": 1, \"name\": \"赤\", \"color\": \"#EF4444\"}], \"items\": []}")]   // items は空配列で省略可（キー自体は必須）
    [InlineData("{ \"DEFS\": [{ \"ID\": 2, \"NAME\": \"青\" }], \"ITEMS\": [] }")]        // 大小文字違い
    [InlineData("{\"defs\": [], \"items\": [], \"next_id\": 1,}")]         // 末尾カンマ
    public void TryParseJson_AcceptsMinimalAndCaseInsensitiveShapes(string json)
    {
        Assert.True(RustyfilesTagStore.TryParseJson(json, out var store, out var failure), failure);
        Assert.Equal(store.NextTagId(), store.NextId);
    }

    [Fact]
    public void TryParseJson_KeepsUnknownColorsAndMissingNamesReadable()
    {
        Assert.True(RustyfilesTagStore.TryParseJson(
            "{\"defs\": [{\"id\": 7}], \"items\": []}", out var store, out var failure), failure);

        var only = Assert.Single(store.Defs);
        Assert.Equal(7, only.Id);
        Assert.Equal("", only.Name);
        Assert.Equal("#888888", only.Color);   // 色が無いときだけ従来の灰色で補う
        Assert.Equal(8, store.NextId);
    }
}
