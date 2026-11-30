using System.Diagnostics;
using System.IO;
using System.Text;
using Fako.Interop;
using Fako.Models;
using Xunit;
using Xunit.Abstractions;

namespace Fako.Tests;

/// <summary>
/// Rustyfiles の tags.json への書き込み（操作ベースの更新・原子的な置換）の退行防止テスト。
/// <para>
/// 保存は「スナップショット全体を書き戻す」のではなく、ロック内で読み直した最新の内容に操作を
/// 適用する。読み込みから保存までの間に Rustyfiles（または別ウィンドウ）が付けたタグを
/// 丸ごと失わないこと（lost update の防止）と、置換に失敗したときに既存ファイルを壊さないことを見る。
/// </para>
/// <para>
/// パスの差し替えは静的状態なので <see cref="RustyfilesTagBridgeCollection"/> で直列化し、
/// 書き込み先は必ずテンポラリディレクトリにする（実在する %APPDATA%\rustyfiles\tags.json は触らない）。
/// </para>
/// </summary>
[Collection(RustyfilesTagBridgeCollection.Name)]
public sealed class RustyfilesTagWriteTests
{
    private const string FileA = @"C:\Docs\plan.md";
    private const string FileB = @"C:\Docs\budget.xlsx";
    private const string FileC = @"C:\Docs\notes.txt";

    /// <summary>defs 1 件・items 1 件の素直な tags.json（FileA にタグ 1 が付いている）。</summary>
    private const string SeedJson = """
        {
          "defs": [{ "id": 1, "name": "赤", "color": "#EF4444" }],
          "items": [{ "path": "C:\\Docs\\plan.md", "tags": [1] }],
          "next_id": 2
        }
        """;

    /// <summary>
    /// Rustyfiles が「タグ定義を増やし、別ファイルに付けた」あとの tags.json。
    /// 外部プロセス相当の書き込みとして、ファイル全体をこれで置き換える。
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

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ITestOutputHelper _output;

    public RustyfilesTagWriteTests(ITestOutputHelper output) => _output = output;

    /// <summary>実在する tags.json（テストで絶対に触ってはいけないパス）。</summary>
    private static string RealTagsPath => Path.Combine(RustyfilesBridge.RoamingDir, "tags.json");

    /// <summary>
    /// 実在する %APPDATA%\rustyfiles\tags.json の指紋。読み書きしていないことの確認に使う。
    /// </summary>
    private static (bool Exists, long Length, DateTime Stamp) RealTagsFingerprint()
    {
        var path = RealTagsPath;
        if (!File.Exists(path)) return (false, -1, default);
        return (true, new FileInfo(path).Length, File.GetLastWriteTimeUtc(path));
    }

    /// <summary>
    /// テンポラリの tags.json を用意してパスを差し替え、テスト後に必ず元へ戻す。
    /// 本文の後で、実在する %APPDATA%\rustyfiles\tags.json が変わっていないことも確認する。
    /// </summary>
    private static void RunWithTempTags(string? json, Action<string, string> body)
    {
        var dir = TestTemp.CreateDirectory();
        var path = Path.Combine(dir, "tags.json");
        var realBefore = RealTagsFingerprint();

        if (json is not null) File.WriteAllText(path, json, Utf8NoBom);

        RustyfilesBridge.TagsPathOverride = path;
        RustyfilesBridge.InvalidateTagsCache();
        try
        {
            // 差し替えが効いていること（実在のファイルへ書かないための前提）
            Assert.Equal(path, RustyfilesBridge.TagsPath);
            Assert.NotEqual(RealTagsPath, RustyfilesBridge.TagsPath);

            body(dir, path);

            // 実在する %APPDATA%\rustyfiles\tags.json は 1 バイトも触っていない
            Assert.Equal(realBefore, RealTagsFingerprint());
            if (!realBefore.Exists) Assert.False(File.Exists(RealTagsPath));
        }
        finally
        {
            RustyfilesBridge.TagsPathOverride = null;
            RustyfilesBridge.InvalidateTagsCache();
        }
    }

    /// <summary>ディレクトリに残っている一時ファイル（tags.json の置換用）を返す。</summary>
    private static string[] TempFiles(string dir) => Directory.GetFiles(dir, "*.tmp");

    [Fact]
    public void ToggleTag_KeepsTagsAddedExternallyAfterLoad()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            // 一度読む（キャッシュに載る）。この複製をそのまま書き戻すと外部の更新を消してしまう
            var loaded = RustyfilesBridge.LoadTags();
            Assert.Equal(new[] { FileA }, loaded.GetPathsForTag(1));
            Assert.Single(loaded.Defs);          // この時点のスナップショットには「青」が無い
            Assert.Empty(loaded.GetPathsForTag(2));

            // 外部プロセス（Rustyfiles／別ウィンドウ）がタグ定義を増やし、別ファイルに付けた
            File.WriteAllText(path, ExternalJson, Utf8NoBom);

            // 古いスナップショットではなく、読み直した最新の内容にだけ変更が乗る
            Assert.True(RustyfilesBridge.ToggleTag(new[] { FileB }, 1, assign: true));

            // ディスクの内容をそのまま確かめる（キャッシュ経由の取りこぼしを避ける）
            RustyfilesBridge.InvalidateTagsCache();
            var reloaded = RustyfilesBridge.LoadTags();

            // 外部が増やしたタグ定義・付与が残っている
            Assert.Equal(new[] { 1, 2 }, reloaded.Defs.Select(d => d.Id));
            Assert.Equal(new[] { "赤", "青" }, reloaded.Defs.Select(d => d.Name));
            Assert.Equal(new[] { FileC }, reloaded.GetPathsForTag(2));

            // 要求したタグだけが付く
            Assert.Equal(new[] { FileA, FileB }, reloaded.GetPathsForTag(1));
            Assert.Equal(3, reloaded.NextId);

            var saved = File.ReadAllText(path, Encoding.UTF8);
            Assert.Contains("青", saved);
            Assert.Contains("notes.txt", saved);
            Assert.Empty(TempFiles(dir));
        });
    }

    [Fact]
    public void ToggleTag_WhenExternalFileIsCorrupt_ReturnsFalseAndKeepsFileBytes()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            // 正常な状態を一度読んでから、外部が書き込み途中の内容で壊した
            Assert.Single(RustyfilesBridge.LoadTags().Defs);
            const string corrupt = "{\"defs\": [{\"id\": 1, \"name\": \"赤\", \"colo";
            File.WriteAllText(path, corrupt, Utf8NoBom);
            var broken = File.ReadAllBytes(path);

            Assert.False(RustyfilesBridge.ToggleTag(new[] { FileB }, 1, assign: true));

            // 壊れたファイルは上書きしない（1 バイトも変えない）
            Assert.Equal(broken, File.ReadAllBytes(path));
            Assert.True(RustyfilesBridge.TagsUnreadable);
            Assert.Empty(TempFiles(dir));

            // タグ作成（UpdateTags 経由）も同じく拒否する
            Assert.False(RustyfilesBridge.UpdateTags(store =>
            {
                store.AddTagDef("緑", "#22C55E");
                return true;
            }));
            Assert.Equal(broken, File.ReadAllBytes(path));
            Assert.Empty(TempFiles(dir));
        });
    }

    [Fact]
    public void ToggleTag_LeavesNoTempFileAfterSuccessfulSave()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            Assert.True(RustyfilesBridge.ToggleTag(new[] { FileB }, 1, assign: true));

            // 置換に使った一時ファイルを残さない（固定名の .tmp も含めて 0 件）。
            // 置換前の退避（tags.json.bak）は復旧用に意図的に残すので、tags.json と .bak の 2 件になる
            Assert.Empty(TempFiles(dir));
            Assert.False(File.Exists(path + ".tmp"));
            Assert.Equal(
                new[] { path, path + ".bak" },
                Directory.GetFiles(dir).OrderBy(p => p, StringComparer.Ordinal));
        });
    }

    [Fact]
    public void ToggleTag_WhenNothingChanges_DoesNotWriteFile()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            // 書き込みが起きたことを検出できるよう、更新日時を過去にずらしておく
            var stamp = DateTime.UtcNow.AddMinutes(-10);
            File.SetLastWriteTimeUtc(path, stamp);
            var before = File.ReadAllBytes(path);

            // 既に付いているタグをもう一度付ける→変更なし（従来どおり false）
            Assert.False(RustyfilesBridge.ToggleTag(new[] { FileA }, 1, assign: true));
            // 付いていないタグを解除する→変更なし
            Assert.False(RustyfilesBridge.ToggleTag(new[] { FileB }, 1, assign: false));

            Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Empty(TempFiles(dir));
        });
    }

    [Fact]
    public void UpdateTags_AddTagDef_UsesLatestFileAndNormalizesNextId()
    {
        // next_id がずれている（3）ファイル。既存の最大 id は 9
        const string seed = """
            {
              "defs": [
                { "id": 5, "name": "赤", "color": "#EF4444" },
                { "id": 9, "name": "青", "color": "#3B82F6" }
              ],
              "items": [],
              "next_id": 3
            }
            """;

        RunWithTempTags(seed, (dir, path) =>
        {
            // 一度読んでキャッシュに載せる（キャッシュではなくディスクが読まれることの確認）
            Assert.Equal(2, RustyfilesBridge.LoadTags().Defs.Count);

            bool saved = RustyfilesBridge.UpdateTags<RustyfilesTagDef?>(
                store => (true, store.AddTagDef("緑", "#22C55E")),
                out var created);

            Assert.True(saved);
            Assert.NotNull(created);
            Assert.Equal(10, created!.Id);   // 既存の最大 id + 1（キャッシュの古い next_id は使わない）
            Assert.Equal("緑", created.Name);
            Assert.Equal("#22C55E", created.Color);
            Assert.Empty(TempFiles(dir));

            RustyfilesBridge.InvalidateTagsCache();
            var reloaded = RustyfilesBridge.LoadTags();
            Assert.Equal(new[] { 5, 9, 10 }, reloaded.Defs.Select(d => d.Id));

            // 書き込んだ next_id も最大 id + 1 に揃っている（Rustyfiles 側の検証対策）
            Assert.Contains("\"next_id\": 11", File.ReadAllText(path, Encoding.UTF8), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void UpdateTags_WhenNothingChanges_DoesNotWriteFile()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            var stamp = DateTime.UtcNow.AddMinutes(-10);
            File.SetLastWriteTimeUtc(path, stamp);

            // 同名のタグが既にあるので「作成しない」（変更なし）を返す経路
            bool saved = RustyfilesBridge.UpdateTags<RustyfilesTagDef?>(
                store =>
                {
                    var duplicate = store.Defs.FirstOrDefault(d =>
                        string.Equals(d.Name, "赤", StringComparison.OrdinalIgnoreCase));
                    return duplicate is not null ? (false, null) : (true, store.AddTagDef("赤", "#EF4444"));
                },
                out var created);

            Assert.True(saved);       // 失敗ではない（書き込み不要だった）
            Assert.Null(created);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            Assert.Empty(TempFiles(dir));
        });
    }

    [Fact]
    public void TryWriteTagsAtomically_RetriesAndFailsWhileDestinationIsLocked()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            var before = File.ReadAllBytes(path);
            var store = RustyfilesBridge.LoadTagsSnapshot();
            store.AddTagDef("青", "#3B82F6");

            // FileShare.Read で掴む: 読み取りは許すが置換（DELETE 要求）は許さない。
            // 読み取りは成功するので、置換の再試行経路が実際に走る
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var stopwatch = Stopwatch.StartNew();
                Assert.False(RustyfilesBridge.TryWriteTagsAtomically(path, store, out var attempts));
                stopwatch.Stop();

                _output.WriteLine($"置換の試行回数={attempts}, 失敗までの時間={stopwatch.Elapsed.TotalMilliseconds:0.0}ms");
                Assert.Equal(3, attempts);   // 上限まで試して諦める
                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"有限時間で戻ること: {stopwatch.Elapsed}");
            }

            // 失敗しても既存ファイルは無傷で、一時ファイルも残らない
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Empty(TempFiles(dir));
        });
    }

    [Fact]
    public void ToggleTag_WhileDestinationIsLocked_ReturnsFalseWithoutThrowing()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            var before = File.ReadAllBytes(path);

            // 置換だけが阻塞される（読み取りは通る）状態
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var stopwatch = Stopwatch.StartNew();
                Assert.False(RustyfilesBridge.ToggleTag(new[] { FileB }, 1, assign: true));
                stopwatch.Stop();
                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"有限時間で戻ること: {stopwatch.Elapsed}");
            }

            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Empty(TempFiles(dir));
        });
    }

    [Fact]
    public void ToggleTag_WhileFileIsHeldExclusively_ReturnsFalseWithoutThrowing()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            var before = File.ReadAllBytes(path);

            // 他プロセスが排他で開いている（読み取りもできない）
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var stopwatch = Stopwatch.StartNew();
                Assert.False(RustyfilesBridge.ToggleTag(new[] { FileB }, 1, assign: true));
                stopwatch.Stop();
                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"有限時間で戻ること: {stopwatch.Elapsed}");
            }

            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Empty(TempFiles(dir));
        });
    }
}
