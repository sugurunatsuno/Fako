using System.Collections.Concurrent;
using System.IO;
using System.Text;
using Fako.Interop;
using Fako.Models;
using Xunit;
using Xunit.Abstractions;

namespace Fako.Tests;

/// <summary>
/// RustyfilesBridge のタグストア・設定キャッシュを共有するテストを直列化する。
/// <see cref="RustyfilesBridge.TagsPathOverride"/> / <see cref="RustyfilesBridge.SettingsPathOverride"/> /
/// <see cref="RustyfilesBridge.SettingsClock"/> とキャッシュは静的状態なので、
/// 並列に走ると別のテストの差し替えパス・時計を読んでしまう。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RustyfilesTagBridgeCollection
{
    public const string Name = "RustyfilesTagBridgeState";
}

/// <summary>
/// タグストアのスレッド安全性（copy-on-write）の退行防止テスト。
/// <c>LoadTags()</c> が返すインスタンスはキャッシュと共有されるため、書き換えてはいけない。
/// 背景スレッドが <c>GetPathsForTag</c> で列挙している最中に UI スレッドが同じ List を
/// 書き換えると「コレクションが変更されました」で一覧の更新が静かに止まる。
/// </summary>
[Collection(RustyfilesTagBridgeCollection.Name)]
public sealed class RustyfilesTagConcurrencyTests
{
    private const string FileA = @"C:\Docs\plan.md";
    private const string FileB = @"C:\Docs\notes.txt";

    private readonly ITestOutputHelper _output;

    public RustyfilesTagConcurrencyTests(ITestOutputHelper output) => _output = output;

    /// <summary>defs 1 件・items 1 件の素直な tags.json（FileA にタグ 1 が付いている）。</summary>
    private const string SeedJson = """
        {
          "defs": [{ "id": 1, "name": "赤", "color": "#EF4444" }],
          "items": [{ "path": "C:\\Docs\\plan.md", "tags": [1] }],
          "next_id": 2
        }
        """;

    private static string WriteTagsFile(string json)
    {
        var dir = TestTemp.CreateDirectory();
        var path = Path.Combine(dir, "tags.json");
        File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    /// <summary>
    /// タグ 1 が付いた項目を多数持つ tags.json を作る。
    /// 列挙（GetPathsForTag）が一瞬で終わると、書き換えと重なる確率が低すぎて競合を再現できないため、
    /// 実際にタグを育てたユーザーに近い件数にして列挙の幅を広げる。
    /// </summary>
    private static string BuildSeedJson(int taggedCount)
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"defs\": [{ \"id\": 1, \"name\": \"赤\", \"color\": \"#EF4444\" }],\n  \"items\": [\n");
        for (int i = 0; i < taggedCount; i++)
        {
            if (i > 0) sb.Append(",\n");
            sb.Append($"    {{ \"path\": \"C:\\\\Docs\\\\seed{i}.md\", \"tags\": [1] }}");
        }
        sb.Append("\n  ],\n  \"next_id\": 2\n}\n");
        return sb.ToString();
    }

    /// <summary>差し替えパスとキャッシュを元に戻す（テスト間で持ち越さない）。</summary>
    private static void Reset()
    {
        RustyfilesBridge.TagsPathOverride = null;
        RustyfilesBridge.InvalidateTagsCache();
    }

    [Fact]
    public void Clone_CopiesDefsItemsAndTagsDeeply()
    {
        var origin = new RustyfilesTagStore();
        var red = origin.AddTagDef("赤", "#EF4444")!;
        origin.Items.Add(new RustyfilesTaggedItem { Path = FileA, Tags = new List<int> { red.Id } });

        var copy = origin.Clone();

        // 複製を変更しても元は変わらない（defs / items / tags のすべて）
        copy.Defs[0].Name = "青";
        copy.Defs.Add(new RustyfilesTagDef { Id = 9, Name = "緑", Color = "#22C55E" });
        copy.Items[0].Path = @"C:\Other\renamed.md";
        copy.Items[0].Tags.Add(9);
        copy.Items.Add(new RustyfilesTaggedItem { Path = FileB, Tags = new List<int> { 9 } });
        copy.NextId = 42;

        var onlyDef = Assert.Single(origin.Defs);
        Assert.Equal("赤", onlyDef.Name);
        Assert.Equal("#EF4444", onlyDef.Color);
        var onlyItem = Assert.Single(origin.Items);
        Assert.Equal(FileA, onlyItem.Path);
        Assert.Equal(new[] { 1 }, onlyItem.Tags);
        Assert.Equal(2, origin.NextId);

        // 逆向きも独立（元を変更しても複製は変わらない）
        origin.Defs[0].Name = "黄";
        origin.Items[0].Tags.Clear();
        Assert.Equal("青", copy.Defs[0].Name);
        Assert.Equal(new[] { 1, 9 }, copy.Items[0].Tags);
    }

    [Fact]
    public void LoadTagsSnapshot_ReturnsIndependentCopyOfPublishedStore()
    {
        var path = WriteTagsFile(SeedJson);
        try
        {
            RustyfilesBridge.TagsPathOverride = path;
            RustyfilesBridge.InvalidateTagsCache();

            var snapshot = RustyfilesBridge.LoadTagsSnapshot();
            var second = RustyfilesBridge.LoadTagsSnapshot();

            // 毎回新しいインスタンス（リストも共有しない）
            Assert.NotSame(snapshot, second);
            Assert.NotSame(snapshot.Defs, second.Defs);
            Assert.NotSame(snapshot.Items, second.Items);
            Assert.NotSame(snapshot.Items[0].Tags, second.Items[0].Tags);

            // 複製を変更しても公開中のストアは変わらない
            snapshot.Defs[0].Name = "改名";
            snapshot.AddTagDef("青", "#3B82F6");
            Assert.True(snapshot.SetTag(FileB, 1, assign: true));

            var published = RustyfilesBridge.LoadTags();
            var onlyDef = Assert.Single(published.Defs);
            Assert.Equal("赤", onlyDef.Name);
            Assert.Equal(new[] { FileA }, published.GetPathsForTag(1));
            Assert.Empty(published.GetTagsForPath(FileB));

            // 保存していないのでディスクも変わらない
            Assert.DoesNotContain("青", File.ReadAllText(path, Encoding.UTF8));
        }
        finally
        {
            Reset();
        }
    }

    [Fact]
    public void ToggleTag_DoesNotMutateStoreReadBeforeIt()
    {
        var path = WriteTagsFile(SeedJson);
        try
        {
            RustyfilesBridge.TagsPathOverride = path;
            RustyfilesBridge.InvalidateTagsCache();

            // 背景スレッドが列挙に使うインスタンス（＝公開中のストア）
            var before = RustyfilesBridge.LoadTags();
            var pathsBefore = before.GetPathsForTag(1);
            Assert.Equal(new[] { FileA }, pathsBefore);

            Assert.True(RustyfilesBridge.ToggleTag(new[] { FileB }, 1, assign: true));

            // 列挙に使っていたインスタンスは変更されない（これが競合の根本原因だった）
            Assert.Equal(new[] { FileA }, before.GetPathsForTag(1));
            Assert.Single(pathsBefore);
            Assert.Empty(before.GetTagsForPath(FileB));

            // 差し替わったキャッシュには反映されている
            Assert.Equal(new[] { FileA, FileB }, RustyfilesBridge.LoadTags().GetPathsForTag(1));

            // 解除も同じ（古いインスタンスは元のまま）
            var tagged = RustyfilesBridge.LoadTags();
            Assert.True(RustyfilesBridge.ToggleTag(new[] { FileA }, 1, assign: false));
            Assert.Equal(new[] { FileA, FileB }, tagged.GetPathsForTag(1));
            Assert.Equal(new[] { FileB }, RustyfilesBridge.LoadTags().GetPathsForTag(1));
        }
        finally
        {
            Reset();
        }
    }

    [Fact]
    public async Task ParallelReaders_DoNotFailWhileToggleTagRuns()
    {
        // 列挙の幅を確保するため、タグ付き項目を多めに持つストアを使う
        var path = WriteTagsFile(BuildSeedJson(600));
        try
        {
            RustyfilesBridge.TagsPathOverride = path;
            RustyfilesBridge.InvalidateTagsCache();

            var failures = new ConcurrentQueue<string>();
            int writes = 0;
            int reads = 0;
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));
            var token = stop.Token;

            // 書き手: 8 本のパスを順に付与／解除し、毎回キャッシュを差し替える
            var writer = Task.Run(() =>
            {
                try
                {
                    for (int i = 0; !token.IsCancellationRequested; i++)
                    {
                        var target = $@"C:\Docs\stress{i % 8}.txt";
                        // 8 回ごとに付与と解除を切り替える（毎回「変更あり」にする）
                        if (RustyfilesBridge.ToggleTag(new[] { target }, 1, assign: (i / 8) % 2 == 0))
                            Interlocked.Increment(ref writes);
                    }
                }
                catch (Exception ex)
                {
                    failures.Enqueue($"writer: {ex.GetType().Name}: {ex.Message}");
                }
            });

            // 読み手: アプリと同じ経路（LoadTags の列挙）と、複製してからの列挙を回す
            var readers = Enumerable.Range(0, 4).Select(n => Task.Run(() =>
            {
                try
                {
                    for (int i = 0; !token.IsCancellationRequested; i++)
                    {
                        if ((i & 1) == 0)
                        {
                            _ = RustyfilesBridge.LoadTags().GetPathsForTag(1);
                        }
                        else
                        {
                            _ = RustyfilesBridge.LoadTagsSnapshot().GetTagsForPath($@"C:\Docs\stress{i % 8}.txt");
                        }
                        Interlocked.Increment(ref reads);
                    }
                }
                catch (Exception ex)
                {
                    failures.Enqueue($"reader{n}: {ex.GetType().Name}: {ex.Message}");
                }
            })).ToArray();

            await Task.WhenAll(readers.Append(writer));

            _output.WriteLine($"ToggleTag 成功 {writes} 回 / 読み取り {reads} 回（並行 {readers.Length + 1} スレッド）");
            Assert.Empty(failures);
            // 書き込みが 1 度も成立しないと、並行状態を作れていない
            Assert.True(writes > 0, "ToggleTag が一度も保存できていない");
            Assert.True(reads > 0, "読み取りが一度も走っていない");
        }
        finally
        {
            Reset();
        }
    }

    [Fact]
    public void ToggleTag_WhenSaveFails_KeepsCacheAndDiscardsChanges()
    {
        var path = WriteTagsFile(SeedJson);
        var original = File.ReadAllText(path, Encoding.UTF8);
        try
        {
            RustyfilesBridge.TagsPathOverride = path;
            RustyfilesBridge.InvalidateTagsCache();

            var before = RustyfilesBridge.LoadTags();

            // 読めるが書けない tags.json（読み取り専用）を作る。壊れたファイルとは別の失敗経路
            File.SetAttributes(path, FileAttributes.ReadOnly);
            try
            {
                Assert.False(RustyfilesBridge.ToggleTag(new[] { FileB }, 1, assign: true));

                // キャッシュは差し替わらず、変更した複製も捨てられている
                Assert.Same(before, RustyfilesBridge.LoadTags());
                Assert.Equal(new[] { FileA }, before.GetPathsForTag(1));
                Assert.False(RustyfilesBridge.TagsUnreadable);
                Assert.Equal(original, File.ReadAllText(path, Encoding.UTF8));
            }
            finally
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }
        }
        finally
        {
            Reset();
        }
    }

    [Fact]
    public void SaveTags_WhenFileIsReadOnly_DoesNotReplacePublishedStore()
    {
        var path = WriteTagsFile(SeedJson);
        var original = File.ReadAllText(path, Encoding.UTF8);
        try
        {
            RustyfilesBridge.TagsPathOverride = path;
            RustyfilesBridge.InvalidateTagsCache();

            var before = RustyfilesBridge.LoadTags();

            File.SetAttributes(path, FileAttributes.ReadOnly);
            try
            {
                // TagPickerWindow.OnAddNewTag と同じ手順（複製を変更 → 保存失敗 → 変更は捨てる）
                var snapshot = RustyfilesBridge.LoadTagsSnapshot();
                var created = snapshot.AddTagDef("青", "#3B82F6")!;
                Assert.Equal(2, created.Id);
                Assert.False(RustyfilesBridge.SaveTags(snapshot));

                var published = RustyfilesBridge.LoadTags();
                Assert.Same(before, published);
                var onlyDef = Assert.Single(published.Defs);
                Assert.Equal("赤", onlyDef.Name);
                Assert.Equal(original, File.ReadAllText(path, Encoding.UTF8));
            }
            finally
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }
        }
        finally
        {
            Reset();
        }
    }
}
