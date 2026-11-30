using System.IO;
using System.Text;
using Fako.Interop;
using Fako.Models;
using Xunit;
using Xunit.Abstractions;

namespace Fako.Tests;

/// <summary>
/// 外部から書き換えられる tags.json / settings.toml を入力にしたときの「実害のある挙動」の退行防止テスト。
/// <para>
/// 対象は 7 件。(1) next_id の桁あふれ、(2) 孤立サロゲートで保存時に例外、(3) 型不一致の黙殺、
/// (4) 重複パス item でタグが見えなくなる、(5) TOML の範囲外エスケープで例外、
/// (6) デバイスパス・末尾ドットの誤解決、(7) 再試行で古い直列化結果を書き戻す（lost update）。
/// </para>
/// <para>
/// tags.json / settings.toml のパス差し替えは静的状態なので、既存のタグテストと同じ
/// <see cref="RustyfilesTagBridgeCollection"/> で直列に走らせる。
/// </para>
/// </summary>
[Collection(RustyfilesTagBridgeCollection.Name)]
public sealed class RustyfilesRobustnessTests
{
    private const string FileA = @"C:\Docs\plan.md";
    private const string FileB = @"C:\Docs\budget.xlsx";
    private const string FileC = @"C:\Docs\notes.txt";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ITestOutputHelper _output;

    public RustyfilesRobustnessTests(ITestOutputHelper output) => _output = output;

    /// <summary>defs 1 件・items 1 件の素直な tags.json（<see cref="FileA"/> にタグ 1）。</summary>
    private const string SeedJson = """
        {
          "defs": [{ "id": 1, "name": "赤", "color": "#EF4444" }],
          "items": [{ "path": "C:\\Docs\\plan.md", "tags": [1] }],
          "next_id": 2
        }
        """;

    /// <summary>
    /// 「外部（Rustyfiles／別ウィンドウ）がタグ定義を増やし、別ファイルに付けた」あとの tags.json。
    /// 再試行のテストで、読み込み後に外部が書いた内容として使う。
    /// </summary>
    private const string ExternalJson = """
        {
          "defs": [
            { "id": 1, "name": "赤", "color": "#EF4444" },
            { "id": 2, "name": "青", "color": "#3B82F6" }
          ],
          "items": [
            { "path": "C:\\Docs\\plan.md", "tags": [1] },
            { "path": "C:\\Docs\\notes.txt", "tags": [2] }
          ],
          "next_id": 3
        }
        """;

    // ---- 共通ヘルパー -------------------------------------------------------

    private static string[] TempFiles(string dir) => Directory.GetFiles(dir, "*.tmp");

    /// <summary>一時ディレクトリに tags.json を用意し、パスを差し替えて本文を実行する（必ず元へ戻す）。</summary>
    private static void RunWithTempTags(string? json, Action<string, string> body)
    {
        var dir = TestTemp.CreateDirectory();
        var path = Path.Combine(dir, "tags.json");
        if (json is not null) File.WriteAllText(path, json, Utf8NoBom);

        RustyfilesBridge.TagsPathOverride = path;
        RustyfilesBridge.InvalidateTagsCache();
        try
        {
            Assert.Equal(path, RustyfilesBridge.TagsPath);
            body(dir, path);
        }
        finally
        {
            RustyfilesBridge.TagsPathOverride = null;
            RustyfilesBridge.InvalidateTagsCache();
        }
    }

    // ---- 1. next_id の桁あふれ ----------------------------------------------

    [Fact]
    public void NextId_ClampsAtInt32MaxAndAddTagDefRefusesWhenNoIdIsAvailable()
    {
        // 最大 id が int.MaxValue の tags.json。+1 を int で計算すると next_id が負へ回り込む
        const string json = """
            {
              "defs": [{ "id": 2147483647, "name": "上限", "color": "#EF4444" }],
              "items": [],
              "next_id": 1
            }
            """;

        var store = RustyfilesTagStore.ParseJson(json);

        Assert.Equal(int.MaxValue, store.NextId);
        Assert.Equal(int.MaxValue, store.NextTagId());

        // 追加できる id が無いので、壊れた id（負値）を書かずに失敗を返す
        var def = store.AddTagDef("これ以上", "#3B82F6");
        _output.WriteLine($"最大 id=int.MaxValue → next_id={store.NextId}, NextTagId={store.NextTagId()}, AddTagDef={(def is null ? "null" : def.Id.ToString())}");
        Assert.Null(def);
        Assert.Single(store.Defs);
        Assert.DoesNotContain(store.Defs, d => d.Id < 0);
        Assert.Equal(int.MaxValue, store.NextId);
    }

    [Fact]
    public void AddTagDef_UsesLastAvailableIdThenRefusesWithoutOverflowing()
    {
        // 最大 id が int.MaxValue - 1 なら、あと 1 件だけ追加できる（id = int.MaxValue）
        const string json = """
            {
              "defs": [{ "id": 2147483646, "name": "手前", "color": "#EF4444" }],
              "items": [],
              "next_id": 1
            }
            """;

        var store = RustyfilesTagStore.ParseJson(json);
        Assert.Equal(int.MaxValue, store.NextId);   // 2147483646 + 1 は int.MaxValue

        var added = store.AddTagDef("最後", "#22C55E");
        Assert.NotNull(added);
        Assert.Equal(int.MaxValue, added!.Id);
        Assert.Equal(int.MaxValue, store.NextId);   // +1 できなのでクランプ

        // 2 件目はもう id が無い。負値へ回り込まず失敗を返す
        Assert.Null(store.AddTagDef("溢れる", "#EAB308"));
        Assert.Equal(2, store.Defs.Count);
    }

    // ---- 2. 孤立サロゲート（不正な UTF-16） ---------------------------------

    /// <summary>isolated surrogate を含む tags.json（name / color / path の 3 通り）。</summary>
    public static TheoryData<string> LoneSurrogateJson => new()
    {
        // name に孤立サロゲート（JSON の \u エスケープで書かれた 1 個の上位サロゲート）
        """{ "defs": [{ "id": 1, "name": "\uD800", "color": "#EF4444" }], "items": [], "next_id": 2 }""",

        // color に孤立サロゲート
        """{ "defs": [{ "id": 1, "name": "赤", "color": "#EF\uDC00" }], "items": [], "next_id": 2 }""",

        // path に孤立サロゲート
        """{ "defs": [{ "id": 1, "name": "赤", "color": "#EF4444" }], "items": [{ "path": "C:\\Docs\\\uD800.txt", "tags": [1] }], "next_id": 2 }""",
    };

    [Theory]
    [MemberData(nameof(LoneSurrogateJson))]
    public void LoadTags_WithLoneSurrogate_IsReadOnlyAndKeepsFileBytes(string json)
    {
        RunWithTempTags(json, (dir, path) =>
        {
            var before = File.ReadAllBytes(path);

            // 読み込みで例外を投げない（保存時のシリアライズ例外を読み込み側で止める）
            var ex = Record.Exception(() => RustyfilesBridge.LoadTags());
            Assert.Null(ex);

            // 「読めないファイル」として読み取り専用にする（タグを消さない）
            Assert.True(RustyfilesBridge.TagsUnreadable);
            Assert.Empty(RustyfilesBridge.LoadTags().Defs);

            // 書き込みは拒否され、元のバイト列は 1 バイトも変わらない
            Assert.False(RustyfilesBridge.SaveTags(RustyfilesTagStore.Empty()));
            Assert.False(RustyfilesBridge.ToggleTag(new[] { FileB }, 1, assign: true));
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Empty(TempFiles(dir));

            // 1 行で「どの項目が不正か」がログに残る（失敗理由を捨てない）
            Assert.False(RustyfilesTagStore.TryParseJson(json, out _, out var failure));
            Assert.NotNull(failure);
            _output.WriteLine($"孤立サロゲート: {failure}");
            Assert.Contains("UTF-16", failure);
            Assert.DoesNotContain("\n", failure);   // 1 行でログに残せること
        });
    }

    [Fact]
    public void SaveTags_WithLoneSurrogateConstructedInMemory_ReturnsFalseWithoutWriting()
    {
        // 読み込み経路以外（呼び出し側が直接組み立てた）でも、書けない内容は例外にせず保存失敗にする
        RunWithTempTags(null, (dir, path) =>
        {
            var store = RustyfilesTagStore.Empty();
            store.Defs.Add(new RustyfilesTagDef { Id = 1, Name = "\uD800", Color = "#EF4444" });
            store.NormalizeNextId();

            var ex = Record.Exception(() => RustyfilesBridge.SaveTags(store));
            Assert.Null(ex);
            Assert.False(RustyfilesBridge.SaveTags(store));

            Assert.False(File.Exists(path));
            Assert.Empty(Directory.GetFiles(dir));
        });
    }

    // ---- 3. 型不一致・構造不正の黙殺 ----------------------------------------

    [Fact]
    public void LoadTags_WithNonIntegerTag_IsReadOnlyAndKeepsFileBytes()
    {
        // tags に文字列 "2" が混ざっている。黙って捨てるとタグを失うので「読めないファイル」にする
        const string json = """
            {
              "defs": [{ "id": 1, "name": "赤", "color": "#EF4444" }],
              "items": [{ "path": "C:\\Docs\\plan.md", "tags": [1, "2"] }],
              "next_id": 2
            }
            """;

        RunWithTempTags(json, (dir, path) =>
        {
            var before = File.ReadAllBytes(path);

            var ex = Record.Exception(() => RustyfilesBridge.LoadTags());
            Assert.Null(ex);
            Assert.True(RustyfilesBridge.TagsUnreadable);
            Assert.Empty(RustyfilesBridge.LoadTags().Defs);

            // 元のバイト列を保持（書き換えない・タグを落とさない）
            Assert.False(RustyfilesBridge.SaveTags(RustyfilesTagStore.Empty()));
            Assert.False(RustyfilesBridge.ToggleTag(new[] { FileB }, 1, assign: true));
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Empty(TempFiles(dir));

            // どの項目が不正かを 1 行で示す
            Assert.False(RustyfilesTagStore.TryParseJson(json, out _, out var failure));
            Assert.NotNull(failure);
            _output.WriteLine($"型不一致: {failure}");
            Assert.Contains("tags", failure);
            Assert.Contains("items[0]", failure);
            Assert.DoesNotContain("\n", failure);
        });
    }

    [Fact]
    public void TryParseJson_RejectsMissingItemsAndBrokenShapes()
    {
        // items 欠落は「書き込み途中の内容」として読めないファイル扱いにする。
        // 欠落を空と解釈して書き戻すと、他アプリが書いたタグを消してしまう
        Assert.False(
            RustyfilesTagStore.TryParseJson(
                """{ "defs": [{ "id": 1, "name": "赤" }] }""",
                out _,
                out var missingItems));
        Assert.False(string.IsNullOrWhiteSpace(missingItems));
        Assert.Contains("items", missingItems!);

        // 型不一致・構造不正は読み取り専用（失敗）側に倒す
        foreach (var broken in new[]
                 {
                     """{ "defs": {}, "items": [] }""",
                     """{ "defs": [{ "id": "1" }], "items": [] }""",
                     """{ "defs": [], "items": [{ "path": 1 }] }""",
                     """{ "defs": [], "items": [{ "path": "C:\\a.txt", "tags": [1.5] }] }""",
                 })
        {
            Assert.False(RustyfilesTagStore.TryParseJson(broken, out _, out var reason));
            Assert.False(string.IsNullOrWhiteSpace(reason));
            Assert.DoesNotContain("\n", reason!);
        }
    }

    // ---- 4. 重複パス item でタグが消える ------------------------------------

    [Fact]
    public void LoadTags_MergesDuplicatePathItemsSoEveryViewAgrees()
    {
        // 同じファイルが 3 表記で並び、タグが 1 件目と 2 件目に分かれている状態
        const string json = """
            {
              "defs": [
                { "id": 1, "name": "赤", "color": "#EF4444" },
                { "id": 2, "name": "青", "color": "#3B82F6" }
              ],
              "items": [
                { "path": "C:\\Docs\\plan.md", "tags": [1] },
                { "path": "c:\\docs\\PLAN.MD", "tags": [2] },
                { "path": "\\\\?\\C:\\Docs\\plan.md", "tags": [1, 2] }
              ],
              "next_id": 3
            }
            """;

        var store = RustyfilesTagStore.ParseJson(json);

        // 重複は 1 件に統合され、タグ id の和集合を先頭のパス表記で持つ（順序は初出順）
        var only = Assert.Single(store.Items);
        Assert.Equal(FileA, only.Path);
        Assert.Equal(new[] { 1, 2 }, only.Tags);
        _output.WriteLine($"重複統合: items={store.Items.Count}, path={only.Path}, tags=[{string.Join(",", only.Tags)}], GetPathsForTag(2)=[{string.Join(",", store.GetPathsForTag(2))}]");

        // 表示（GetTagsForPath）・逆引き（GetPathsForTag）・索引が同じ答えになる
        Assert.Equal(new[] { "赤", "青" }, store.GetTagsForPath(@"c:\docs\plan.md").Select(d => d.Name));
        Assert.Equal(new[] { FileA }, store.GetPathsForTag(2));
        Assert.Equal(
            new[] { "赤", "青" },
            RustyfilesTagIndex.FromStore(store).TagsFor(@"\\?\C:\Docs\plan.md").Select(d => d.Name));

        // 2 件目だけが持っていたタグも解除できる（以前は先頭しか見ないので解除できなかった）
        Assert.True(store.SetTag(@"C:\Docs\plan.md", 2, assign: false));
        Assert.Equal(new[] { "赤" }, store.GetTagsForPath(FileA).Select(d => d.Name));
        Assert.Empty(store.GetPathsForTag(2));
        _ = Assert.Single(store.Items);
    }

    [Fact]
    public void LoadTags_MergedDuplicatesArePersistedOnNextSave()
    {
        RunWithTempTags(
            """
            {
              "defs": [{ "id": 1, "name": "赤", "color": "#EF4444" }],
              "items": [
                { "path": "C:\\Docs\\plan.md", "tags": [1] },
                { "path": "c:\\docs\\PLAN.MD", "tags": [1] }
              ],
              "next_id": 2
            }
            """,
            (dir, path) =>
            {
                Assert.Single(RustyfilesBridge.LoadTags().Items);

                // 読み込んだ内容をそのまま保存し直すと、統合済みの 1 件になる（データは失わない）
                Assert.True(RustyfilesBridge.SaveTags(RustyfilesBridge.LoadTagsSnapshot()));

                RustyfilesBridge.InvalidateTagsCache();
                var reloaded = RustyfilesBridge.LoadTags();
                var only = Assert.Single(reloaded.Items);
                Assert.Equal(FileA, only.Path);
                Assert.Equal(new[] { 1 }, only.Tags);
                Assert.Empty(TempFiles(dir));
            });
    }

    // ---- 5. TOML エスケープの範囲外 ----------------------------------------

    [Theory]
    [InlineData("theme = \"\\UFFFFFFFF\"")]     // int へ畳むと負になる（範囲外）
    [InlineData("theme = \"\\U0000D800\"")]     // サロゲート（スカラー値でない）
    [InlineData("theme = \"\\U00110000\"")]     // 0x10FFFF を超える
    [InlineData("theme = \"\\uD800\"")]         // \u でもサロゲートは不正
    public void TryParseToml_TreatsOutOfRangeEscapeAsParseFailureWithoutThrowing(string toml)
    {
        var ex = Record.Exception(() => RustyfilesSettings.TryParseToml(toml, out _, out _));
        Assert.Null(ex);
        Assert.False(RustyfilesSettings.TryParseToml(toml, out _, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
        _output.WriteLine($"{toml} → {reason}");

        // 公開 API は例外を投げず既定値を返す
        var fallback = Record.Exception(() => RustyfilesSettings.ParseToml(toml));
        Assert.Null(fallback);
    }

    [Fact]
    public void LoadSettings_KeepsPreviousSettingsWhenEscapeIsOutOfRange()
    {
        var dir = TestTemp.CreateDirectory();
        var path = Path.Combine(dir, "settings.toml");
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        try
        {
            RustyfilesBridge.SettingsPathOverride = path;
            RustyfilesBridge.InvalidateSettingsCache();

            WriteWithStamp(path, "theme = \"dark\"\ncompact_items = true\n", t0);
            var first = RustyfilesBridge.LoadSettings();
            Assert.Equal("dark", first.Theme);

            // Rustyfiles 側が壊れたエスケープを書いた（例外にせず前回値を保持する）
            WriteWithStamp(path, "theme = \"\\UFFFFFFFF\"\ncompact_items = false\n", t0.AddSeconds(1));
            var ex = Record.Exception(() => RustyfilesBridge.LoadSettings());
            Assert.Null(ex);

            var second = RustyfilesBridge.LoadSettings();
            Assert.Same(first, second);
            Assert.Equal("dark", second.Theme);
            Assert.True(second.CompactItems);
        }
        finally
        {
            RustyfilesBridge.SettingsPathOverride = null;
            RustyfilesBridge.InvalidateSettingsCache();
        }
    }

    private static void WriteWithStamp(string path, string content, DateTime stamp)
    {
        File.WriteAllText(path, content, Utf8NoBom);
        File.SetLastWriteTimeUtc(path, stamp);
    }

    // ---- 6. TagPath の誤解決 ------------------------------------------------

    [Fact]
    public void DevicePaths_AreNotResolvedAgainstCurrentDirectory()
    {
        // \\?\Volume{...} は GetFullPath に渡すと CWD 配下の相対パスとして解決されてしまう
        const string volume = @"\\?\Volume{1a2b3c4d-0000-0000-0000-000000000000}\x";
        Assert.Equal(volume, TagPath.Canonicalize(volume));

        var key = TagPath.Key(@"\\?\volume{1a2b3c4d-0000-0000-0000-000000000000}\x");
        Assert.Equal(@"\\?\VOLUME{1A2B3C4D-0000-0000-0000-000000000000}\X", key);
        Assert.DoesNotContain(
            TagPath.Key(Environment.CurrentDirectory),
            key,
            StringComparison.Ordinal);

        // GLOBALROOT などのデバイス系接頭辞も加工しない
        const string globalRoot = @"\\?\GLOBALROOT\Device\HarddiskVolume1\Windows\notepad.exe";
        Assert.Equal(globalRoot, TagPath.Canonicalize(globalRoot));
        Assert.Equal(globalRoot.ToUpperInvariant(), TagPath.Key(globalRoot));

        // 通常のドライブパス・UNC は今までどおり正規化する
        Assert.Equal(@"C:\DOCS\A.TXT", TagPath.Key(@"\\?\C:\Docs\a.txt"));
        Assert.Equal(@"\\SERVER\SHARE\A.TXT", TagPath.Key(@"\\?\UNC\server\share\a.txt"));
    }

    [Fact]
    public void TrailingDotAndSpace_MakeDistinctKeys()
    {
        // Windows 的には同じに見えるが、GetFullPath が落とす前に別物として扱う（セパレータ以外は加工しない）
        Assert.Equal(@"C:\DOCS\A.TXT.", TagPath.Key(@"C:\Docs\a.txt."));
        Assert.Equal(@"C:\DOCS\A.TXT ", TagPath.Key(@"C:\Docs\a.txt "));
        Assert.NotEqual(TagPath.Key(@"C:\Docs\a.txt"), TagPath.Key(@"C:\Docs\a.txt."));
        Assert.NotEqual(TagPath.Key(@"C:\Docs\a.txt"), TagPath.Key(@"C:\Docs\a.txt "));

        // 相対表記でも葉の表記を保ったまま絶対化する
        var relative = TagPath.Canonicalize(@"docs\a.txt.");
        Assert.True(Path.IsPathRooted(relative));
        Assert.EndsWith(@"docs\a.txt.", relative, StringComparison.Ordinal);

        // "." / ".." だけの要素は正規の相対要素なので今までどおり畳む
        Assert.Equal(@"C:\Docs\a.txt", TagPath.Canonicalize(@"C:\Docs\.\a.txt"));
        Assert.Equal(@"C:\Docs\a.txt", TagPath.Canonicalize(@"C:\Docs\sub\..\a.txt"));
    }

    // ---- 7. 再試行で mutate を再適用していない ------------------------------

    [Fact]
    public void UpdateTags_ReappliesMutationAfterExternalUpdateDuringSave()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            int calls = 0;

            bool saved = RustyfilesBridge.UpdateTags(store =>
            {
                calls++;

                // 1 回目の mutate の直後（＝置換の前）に外部が tags.json を更新した状況を再現する。
                // 直列化済みの結果を再置換するだけの実装だと、ここで外部の更新を丸ごと失う
                if (calls == 1) File.WriteAllText(path, ExternalJson, Utf8NoBom);

                return store.SetTag(FileB, 2, assign: true);
            });

            Assert.True(saved);

            // 再試行で「読む → mutate → 直列化 → 置換」をやり直しているので mutate は 2 回走る
            Assert.Equal(2, calls);
            _output.WriteLine($"mutate={calls} 回, tags.json.bak={new FileInfo(path + ".bak").Length} bytes");

            RustyfilesBridge.InvalidateTagsCache();
            var reloaded = RustyfilesBridge.LoadTags();

            // 外部が増やしたタグ定義・付与が残っている
            Assert.Equal(new[] { 1, 2 }, reloaded.Defs.Select(d => d.Id));
            Assert.Contains(FileC, reloaded.GetPathsForTag(2));

            // こちらの変更も乗っている（和集合）。同じ tag id を 2 回 add しても 1 件のまま
            Assert.Contains(FileB, reloaded.GetPathsForTag(2));
            var added = Assert.Single(reloaded.Items, i => i.Path == FileB);
            Assert.Equal(new[] { 2 }, added.Tags);

            // 置換前に既存内容を tags.json.bak へ退避している（復旧用）
            Assert.True(File.Exists(path + ".bak"));
            Assert.Equal(ExternalJson, File.ReadAllText(path + ".bak", Encoding.UTF8));

            // 一時ファイルは残さない
            Assert.Empty(TempFiles(dir));
            Assert.False(File.Exists(path + ".tmp"));
        });
    }

    [Fact]
    public void UpdateTags_WhenFileKeepsChanging_ReturnsConflictWithoutOverwriting()
    {
        // 毎回 mutate の直後に外部更新が入る状況。指紋が一致しないので上書きせず競合で止める。
        // 更新日時の分解能に依存しないよう、毎回長さの違う内容を書く（指紋は長さも見る）
        const string template = """
            {
              "defs": [{ "id": 9, "name": "外部", "color": "#22C55E" }],
              "items": [],
              "next_id": 10,
              "note": "<N>"
            }
            """;

        RunWithTempTags(SeedJson, (dir, path) =>
        {
            int calls = 0;
            string last = "";

            var outcome = RustyfilesBridge.UpdateTagsWithOutcome<bool>(
                store =>
                {
                    calls++;
                    last = template.Replace("<N>", new string('x', calls), StringComparison.Ordinal);
                    File.WriteAllText(path, last, Utf8NoBom);
                    return (store.SetTag(FileB, 1, assign: true), true);
                },
                out _);

            // 有限回で諦め、呼び出し側が「競合」を区別できる
            Assert.Equal(TagsUpdateOutcome.Conflict, outcome);
            Assert.True(calls >= 2, $"mutate が再適用されていない（{calls} 回）");
            _output.WriteLine($"outcome={outcome}, mutate={calls} 回");

            // 最後に外部が書いた内容をそのまま残している（こちらで上書きしない）
            Assert.Equal(last, File.ReadAllText(path, Encoding.UTF8));
            Assert.Empty(TempFiles(dir));
        });
    }

    [Fact]
    public void ToggleTagWithOutcome_DistinguishesSavedUnchangedAndFailed()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            // 付与できた → Saved
            Assert.Equal(
                TagsUpdateOutcome.Saved,
                RustyfilesBridge.ToggleTagWithOutcome(new[] { FileB }, 1, assign: true));

            // 既に付いていて変化なし → Unchanged（書き込みしない）
            Assert.Equal(
                TagsUpdateOutcome.Unchanged,
                RustyfilesBridge.ToggleTagWithOutcome(new[] { FileB }, 1, assign: true));

            // 書けない → Failed（既存ファイルは 1 バイトも変えない）
            var before = File.ReadAllBytes(path);
            File.SetAttributes(path, FileAttributes.ReadOnly);
            try
            {
                Assert.Equal(
                    TagsUpdateOutcome.Failed,
                    RustyfilesBridge.ToggleTagWithOutcome(new[] { FileA }, 1, assign: false));
            }
            finally
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }

            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Empty(TempFiles(dir));
        });
    }
}
