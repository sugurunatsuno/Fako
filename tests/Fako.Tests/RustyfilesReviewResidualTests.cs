using System.IO;
using System.Text;
using Fako.Interop;
using Fako.Models;
using Xunit;
using Xunit.Abstractions;

namespace Fako.Tests;

/// <summary>
/// レビューで「一部残る」と判定された 3 点（外部更新との競合・相対パスの誤判定・欠落キーの空扱い）と、
/// 監視まわりの副作用（UI スレッドでの存在確認・監視が壊れた後の復帰）の退行防止テスト。
/// <para>
/// 1. 書き込みは「退避 → 指紋照合 → 即置換 → 書き込み内容の読み直し確認」の順で行う。
///    照合と置換の間に I/O を挟まず、置換後に外部が上書きしたら競合として検出する。
/// 2. <see cref="TagFenceFilter.Probe"/> は相対パス・ドライブ相対パスを CWD で解決せず Unknown にする
///    （Missing はタグを外す条件なので、別の対象の不在と取り違えてはいけない）。
/// 3. defs / items / 各 item の path・tags の欠落は「読めないファイル」として読み取り専用にする。
/// </para>
/// <para>
/// パスの差し替えとフックは静的な状態なので <see cref="RustyfilesTagBridgeCollection"/> で直列化し、
/// 書き込み先は必ずテンポラリディレクトリにする（実在する %APPDATA%\rustyfiles\tags.json は触らない）。
/// </para>
/// </summary>
[Collection(RustyfilesTagBridgeCollection.Name)]
public sealed class RustyfilesReviewResidualTests
{
    private const string FileA = @"C:\Docs\plan.md";
    private const string FileB = @"C:\Docs\budget.xlsx";

    /// <summary>defs 1 件・items 1 件の素直な tags.json（FileA にタグ 1 が付いている）。</summary>
    private const string SeedJson = """
        {
          "defs": [{ "id": 1, "name": "赤", "color": "#EF4444" }],
          "items": [{ "path": "C:\\Docs\\plan.md", "tags": [1] }],
          "next_id": 2
        }
        """;

    /// <summary>外部プロセス（Rustyfiles 等）が書いた後の tags.json。notes.txt とタグ 2 が増えている。</summary>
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

    public RustyfilesReviewResidualTests(ITestOutputHelper output) => _output = output;

    private static string RealTagsPath => Path.Combine(RustyfilesBridge.RoamingDir, "tags.json");

    private static (bool Exists, long Length, DateTime Stamp) RealTagsFingerprint()
    {
        var path = RealTagsPath;
        if (!File.Exists(path)) return (false, -1, default);
        return (true, new FileInfo(path).Length, File.GetLastWriteTimeUtc(path));
    }

    /// <summary>
    /// テンポラリの tags.json を用意してパスを差し替え、テスト後に必ず元へ戻す
    /// （フックも必ず null に戻す）。実在の tags.json を触っていないことも確認する。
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
            Assert.Equal(path, RustyfilesBridge.TagsPath);
            Assert.NotEqual(RealTagsPath, RustyfilesBridge.TagsPath);

            body(dir, path);

            Assert.Equal(realBefore, RealTagsFingerprint());
            if (!realBefore.Exists) Assert.False(File.Exists(RealTagsPath));
        }
        finally
        {
            RustyfilesBridge.TagsBackupCompleted = null;
            RustyfilesBridge.TagsReplaced = null;
            RustyfilesBridge.TagsPathOverride = null;
            RustyfilesBridge.InvalidateTagsCache();
        }
    }

    // ---- 1. 退避 → 照合 → 置換 の順序と、置換後の読み直し確認 ------------------

    [Fact]
    public void Update_BacksUpBeforeFingerprintCheck_SoExternalUpdateDuringBackupIsNotOverwritten()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            int calls = 0;
            string? backupAtFirstAttempt = null;

            RustyfilesBridge.TagsBackupCompleted = tagsPath =>
            {
                // 退避は指紋照合より前に済んでいる（この時点で .bak は既に存在する）
                Assert.True(File.Exists(tagsPath + ".bak"));
                if (calls++ > 0) return;

                backupAtFirstAttempt = File.ReadAllText(tagsPath + ".bak", Encoding.UTF8);

                // 退避の直後（＝指紋照合の直前）に外部が tags.json を書き換えた
                File.WriteAllText(tagsPath, ExternalJson, Utf8NoBom);
            };

            var outcome = RustyfilesBridge.ToggleTagWithOutcome(new[] { FileB }, 1, assign: true);

            // 1 回目は照合で「読み込み後に変わった」と分かるので上書きせず、読み直してから適用する。
            // そのため外部が付けたタグ（notes.txt）は残り、自分の変更（budget.xlsx）も入る。
            // 「照合 → 退避 → 置換」の順（旧実装）なら、退避中の外部更新がそのまま上書きされて
            // notes.txt が消える。ここが順序の退行を検出する箇所。
            Assert.Equal(TagsUpdateOutcome.Saved, outcome);
            var final = File.ReadAllText(path, Encoding.UTF8);
            Assert.Contains("notes.txt", final);
            Assert.Contains("budget.xlsx", final);

            // 退避したのは「外部更新の前」の内容（notes.txt はまだ入っていない）
            Assert.NotNull(backupAtFirstAttempt);
            Assert.Contains("plan.md", backupAtFirstAttempt);
            Assert.DoesNotContain("notes.txt", backupAtFirstAttempt);

            // 一時ファイルは残さない
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            _output.WriteLine($"退避フック: calls={calls}, outcome={outcome}");
        });
    }

    [Fact]
    public void Update_ExternalUpdateDuringEveryBackup_IsReportedAsConflict()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            // 毎回の退避の直後に外部が更新し続ける（こちらの更新は決して通らない）状況
            RustyfilesBridge.TagsBackupCompleted = tagsPath =>
            {
                Assert.True(File.Exists(tagsPath + ".bak"));
                File.WriteAllText(tagsPath, ExternalJson, Utf8NoBom);
            };

            var outcome = RustyfilesBridge.ToggleTagWithOutcome(new[] { FileB }, 1, assign: true);

            // 古い内容で上書きせず、競合として返す（外部の内容はそのまま）
            Assert.Equal(TagsUpdateOutcome.Conflict, outcome);
            Assert.Equal(ExternalJson, File.ReadAllText(path, Encoding.UTF8));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        });
    }

    [Fact]
    public void Update_VerifiesWrittenContent_AndReportsConflictWhenOverwrittenRightAfterReplace()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            // 置換の直後（内容の確認前）に外部が上書きした状況を作る（毎回上書きし続ける）
            int replaced = 0;
            RustyfilesBridge.TagsReplaced = tagsPath =>
            {
                replaced++;
                File.WriteAllText(tagsPath, ExternalJson, Utf8NoBom);
            };

            var outcome = RustyfilesBridge.ToggleTagWithOutcome(new[] { FileB }, 1, assign: true);

            // 読み直した内容が自分が書いたものと違うので、成功にしない（上書きされたことを検出）
            Assert.Equal(TagsUpdateOutcome.Conflict, outcome);
            Assert.True(replaced > 0);

            // 外部の内容は残っている（こちらが上書きして消してはいない）
            Assert.Equal(ExternalJson, File.ReadAllText(path, Encoding.UTF8));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            _output.WriteLine($"replace 後の上書き検出: replaced={replaced}, outcome={outcome}");
        });
    }

    [Fact]
    public void Update_WithoutExternalChange_StillSavesAndLeavesBackup()
    {
        // 順序を変えても通常の保存は壊れない（退避が先に来るだけで、成功時は Saved）
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            var outcome = RustyfilesBridge.ToggleTagWithOutcome(new[] { FileB }, 1, assign: true);

            Assert.Equal(TagsUpdateOutcome.Saved, outcome);
            var store = RustyfilesBridge.LoadTags();
            Assert.Equal(new[] { FileA, FileB }, store.GetPathsForTag(1));

            // 復旧用の退避は残る（tags.json と tags.json.bak の 2 件）
            Assert.True(File.Exists(path + ".bak"));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        });
    }

    // ---- 1'. タグ作成の経路で Conflict / Failed を成功扱いにしない ---------------

    private static TagCreationFlow.TagsUpdater<RustyfilesTagDef?> UpdaterReturning(TagsUpdateOutcome outcome) =>
        (Func<RustyfilesTagStore, (bool Changed, RustyfilesTagDef? Result)> mutate, out RustyfilesTagDef? result) =>
        {
            // 実装と同じく「保存できなかった」ときは結果を返さない
            _ = mutate;
            result = null;
            return outcome;
        };

    [Fact]
    public void TagCreation_Conflict_IsNotTreatedAsSuccess()
    {
        // TagPickerWindow の「新しいタグ」と同じ経路。同期の bool ラッパーで握り潰さず、
        // Conflict は失敗として文言を返す（成功したように一覧を進めない）
        var result = TagCreationFlow.Create("新色", _ => "#123456", UpdaterReturning(TagsUpdateOutcome.Conflict));

        Assert.Equal(TagsUpdateOutcome.Conflict, result.Outcome);
        Assert.False(result.Succeeded);
        Assert.Null(result.Created);
        Assert.NotNull(result.Message);
        Assert.Contains("保存できませんでした", result.Message);
        Assert.Contains("他のアプリ", result.Message);
    }

    [Fact]
    public void TagCreation_Failed_IsNotTreatedAsSuccess()
    {
        var result = TagCreationFlow.Create("新色", _ => "#123456", UpdaterReturning(TagsUpdateOutcome.Failed));

        Assert.Equal(TagsUpdateOutcome.Failed, result.Outcome);
        Assert.False(result.Succeeded);
        Assert.NotNull(result.Message);
        Assert.Contains("保存できませんでした", result.Message);
    }

    [Fact]
    public void TagCreation_Saved_CreatesTagAndUnchanged_SelectsExistingTag()
    {
        RunWithTempTags(SeedJson, (dir, path) =>
        {
            // 新しいタグは保存され、作成した定義が返る
            var created = TagCreationFlow.Create("青", _ => "#3B82F6");
            Assert.True(created.Succeeded);
            Assert.NotNull(created.Created);
            Assert.Null(created.Message);
            Assert.Contains("青", RustyfilesBridge.LoadTags().Defs.Select(d => d.Name));

            // 同名のタグは作り直さず、その id を返す（Unchanged は成功。ただし書き込みはしない）
            var duplicate = TagCreationFlow.Create("青", _ => "#000000");
            Assert.Equal(TagsUpdateOutcome.Unchanged, duplicate.Outcome);
            Assert.True(duplicate.Succeeded);
            Assert.Equal(created.Created!.Id, duplicate.ExistingId);
            Assert.Single(RustyfilesBridge.LoadTags().Defs, d => d.Name == "青");
        });
    }

    // ---- 2. 相対パス・ドライブ相対パスを Missing にしない -----------------------

    [Theory]
    [InlineData("a.txt")]                    // 相対パス（CWD 基準で解決してはいけない）
    [InlineData("sub\\dir\\a.txt")]          // 相対パス（サブディレクトリ）
    [InlineData("C:foo")]                    // ドライブ相対パス（C:\ ではなく C ドライブの CWD 基準）
    [InlineData("C:")]                       // ドライブだけ
    [InlineData(@"\foo")]                    // ルート相対（ドライブが決まらない）
    public void Probe_RelativeAndDriveRelativePaths_AreUnknownNotMissing(string path)
    {
        Assert.Equal(TagPathStatus.Unknown, TagFenceFilter.Probe(path));

        // Missing はタグを外す条件なので、整理の対象にも MissingOnly にも入らない
        Assert.Empty(TagFenceFilter.MissingOnly(new[] { path }, TagFenceFilter.Probe));
        Assert.Empty(TagCleanupPlanner.SelectTargets(new[] { path }, TagFenceFilter.Probe));
    }

    [Fact]
    public void Probe_AbsolutePathUnderExistingParent_IsStillMissing()
    {
        // 判定を全部 Unknown に倒したわけではないこと（絶対パスの不在は今までどおり Missing）
        var dir = TestTemp.CreateDirectory();
        var missing = Path.Combine(dir, "not-here.txt");

        Assert.Equal(TagPathStatus.Missing, TagFenceFilter.Probe(missing));
        Assert.Equal(new[] { missing }, TagFenceFilter.MissingOnly(new[] { missing }, TagFenceFilter.Probe));
    }

    [Fact]
    public void Probe_EmptyAndWildcardAndShellItems_AreUnknown()
    {
        Assert.Equal(TagPathStatus.Unknown, TagFenceFilter.Probe(""));
        Assert.Equal(TagPathStatus.Unknown, TagFenceFilter.Probe("   "));
        Assert.Equal(TagPathStatus.Unknown, TagFenceFilter.Probe(@"C:\Docs\*.txt"));
        Assert.Equal(TagPathStatus.Unknown, TagFenceFilter.Probe(@"C:\Docs\a?.txt"));
        Assert.Equal(TagPathStatus.Unknown, TagFenceFilter.Probe("shell:RecycleBinFolder"));
    }

    // ---- 3. 欠落キーは「読めないファイル」＝読み取り専用 ------------------------

    [Theory]
    [InlineData("""{ "items": [] }""")]                                           // defs 欠落
    [InlineData("""{ "items": [{ "path": "C:\\a.txt", "tags": [1] }] }""")]       // defs 欠落（items あり）
    [InlineData("""{ "defs": [] }""")]                                            // items 欠落
    [InlineData("""{ "defs": [], "items": [{ "path": "C:\\a.txt" }] }""")]         // item の tags 欠落
    [InlineData("""{ "defs": [], "items": [{ "tags": [1] }] }""")]                 // item の path 欠落
    public void MissingRequiredKeys_AreReadOnlyAndKeepFileBytes(string json)
    {
        RunWithTempTags(json, (dir, path) =>
        {
            var before = File.ReadAllBytes(path);

            // 解析は失敗し、理由が 1 行で返る
            Assert.False(RustyfilesTagStore.TryParseJson(json, out _, out var failure));
            Assert.False(string.IsNullOrWhiteSpace(failure));
            Assert.DoesNotContain("\n", failure!);

            // 読み込みは例外を投げず「タグ無し」を返し、書き込みは拒否される
            var ex = Record.Exception(() => RustyfilesBridge.LoadTags());
            Assert.Null(ex);
            Assert.True(RustyfilesBridge.TagsUnreadable);
            Assert.Empty(RustyfilesBridge.LoadTags().Defs);

            Assert.False(RustyfilesBridge.SaveTags(RustyfilesTagStore.Empty()));
            Assert.Equal(TagsUpdateOutcome.Failed,
                RustyfilesBridge.ToggleTagWithOutcome(new[] { FileB }, 1, assign: true));

            // ファイルは 1 バイトも変わらない・一時ファイルも残さない
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            _output.WriteLine($"欠落キー: {failure}");
        });
    }

    [Fact]
    public void ValidEmptyStore_IsReadableAndWritable()
    {
        // 正当な空ストア（defs / items が空配列で存在する）は今までどおり読めて書ける
        RunWithTempTags("""{ "defs": [], "items": [], "next_id": 1 }""", (dir, path) =>
        {
            Assert.False(RustyfilesBridge.TagsUnreadable);
            var store = RustyfilesBridge.LoadTags();
            Assert.Empty(store.Defs);
            Assert.Empty(store.Items);

            Assert.Equal(TagsUpdateOutcome.Saved,
                RustyfilesBridge.ToggleTagWithOutcome(new[] { FileA }, 1, assign: true));
            Assert.False(RustyfilesBridge.TagsUnreadable);
            Assert.Equal(new[] { FileA }, RustyfilesBridge.LoadTags().GetPathsForTag(1));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        });
    }

    // ---- 4. 監視の復帰（純粋な規則）と、判定の不要な評価をしないこと ----------

    [Fact]
    public void WatcherReconnect_BacksOffThenStopsAtLimitAndResetsOnSuccess()
    {
        var policy = new WatcherReconnect(
            maxAttempts: 3,
            firstDelay: TimeSpan.FromSeconds(1),
            maxDelay: TimeSpan.FromSeconds(4));

        Assert.True(policy.TryNext(out var first));
        Assert.True(policy.TryNext(out var second));
        Assert.True(policy.TryNext(out var third));
        Assert.Equal(TimeSpan.FromSeconds(1), first);
        Assert.Equal(TimeSpan.FromSeconds(2), second);
        Assert.Equal(TimeSpan.FromSeconds(4), third);

        // 上限に達したら諦める（無限に張り直さない）
        Assert.False(policy.TryNext(out var afterLimit));
        Assert.Equal(TimeSpan.Zero, afterLimit);

        // 復帰できたら回数を戻す（次の失敗はまた短い待ち時間から）
        policy.OnSuccess();
        Assert.Equal(0, policy.Attempts);
        Assert.True(policy.TryNext(out var again));
        Assert.Equal(TimeSpan.FromSeconds(1), again);
    }

    [Fact]
    public void WatcherReconnect_CapsDelayAtMaximum()
    {
        var policy = new WatcherReconnect(
            maxAttempts: 5,
            firstDelay: TimeSpan.FromSeconds(1),
            maxDelay: TimeSpan.FromSeconds(3));

        var delays = new List<TimeSpan>();
        while (policy.TryNext(out var delay)) delays.Add(delay);

        Assert.Equal(5, delays.Count);
        Assert.Equal(TimeSpan.FromSeconds(1), delays[0]);
        Assert.Equal(TimeSpan.FromSeconds(2), delays[1]);
        Assert.All(delays.Skip(2), d => Assert.Equal(TimeSpan.FromSeconds(3), d));
    }

    [Fact]
    public void ShouldWatchTags_EvaluatesColumnVisibilityOnlyWhenNeeded()
    {
        int evaluated = 0;
        bool Visible()
        {
            evaluated++;
            return false;
        }

        // タグフェンスは常に必要（可視性の評価そのものを省く＝settings.toml を読まない）
        Assert.True(WatcherPolicy.ShouldWatchTags(FenceMode.Tag, FenceView.Medium, Visible));
        Assert.Equal(0, evaluated);

        // 詳細表示以外も不要（同じく評価しない）
        Assert.False(WatcherPolicy.ShouldWatchTags(FenceMode.Shortcuts, FenceView.Medium, Visible));
        Assert.Equal(0, evaluated);

        // 詳細表示のときだけ評価する
        Assert.False(WatcherPolicy.ShouldWatchTags(FenceMode.Shortcuts, FenceView.Details, Visible));
        Assert.Equal(1, evaluated);

        // 既存の bool 版と同じ結果になる
        Assert.Equal(
            WatcherPolicy.ShouldWatchTags(FenceMode.Shortcuts, FenceView.Details, tagsColumnVisible: true),
            WatcherPolicy.ShouldWatchTags(FenceMode.Shortcuts, FenceView.Details, () => true));
    }
}
