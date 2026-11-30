using System.Diagnostics;
using Fako.Models;
using Xunit;
using Xunit.Abstractions;

namespace Fako.Tests;

/// <summary>
/// タグ照合の索引（<see cref="RustyfilesTagIndex"/>）の退行防止テスト。
/// <para>
/// 索引は一覧 1 回につき 1 個だけ作り、ファイルごとの照合を辞書引き 1 回にするもの。
/// 導入で表示されるタグが変わらないよう、<see cref="RustyfilesTagStore.GetTagsForPath"/> と
/// 同じ内容・同じ順序を返すこと（表記ゆれ・重複キー・空パス・defs に無い id を含む）と、
/// 構築後にストアが書き換わっても結果が動かないこと（スナップショット性）を見る。
/// </para>
/// <para>
/// ストアのパス差し替えは静的状態なので、既存のタグテストと同じ
/// <see cref="RustyfilesTagBridgeCollection"/> で直列に走らせる。
/// </para>
/// </summary>
[Collection(RustyfilesTagBridgeCollection.Name)]
public sealed class RustyfilesTagIndexTests
{
    private const string FileUpper = @"C:\Docs\plan.md";
    private const string FileLower = @"c:\docs\PLAN.MD";

    /// <summary>MAX_PATH を超える長いパス（<c>\\?\</c> を付けない表記でも扱えること）。</summary>
    private static readonly string LongPath = @"C:\Docs\長いパス\" + new string('a', 300) + @"\deep.txt";

    private readonly ITestOutputHelper _output;

    public RustyfilesTagIndexTests(ITestOutputHelper output) => _output = output;

    /// <summary>比較用の文字列化（参照ではなく内容と順序を見る）。</summary>
    private static string[] Describe(IReadOnlyList<RustyfilesTagDef> tags) =>
        tags.Select(t => $"{t.Id}:{t.Name}:{t.Color}").ToArray();

    /// <summary>
    /// 表記ゆれ・重複キー・空パス・defs に無い id・id の重複定義を混ぜたストア。
    /// items は「先に書いたものが勝つ」並びにしてある。
    /// </summary>
    private static RustyfilesTagStore CreateMixedStore()
    {
        var store = new RustyfilesTagStore
        {
            Defs = new List<RustyfilesTagDef>
            {
                new() { Id = 1, Name = "赤", Color = "#EF4444" },
                new() { Id = 2, Name = "青", Color = "#3B82F6" },
                // 直接組み立てたときの id 重複。GetTagsForPath は先頭を優先する
                new() { Id = 2, Name = "青（重複）", Color = "#0000FF" },
                new() { Id = 9, Name = "未使用", Color = "#999999" },
            },
            Items = new List<RustyfilesTaggedItem>
            {
                // 同じキーの 2 件目（FileLower）は重複キーとして捨てられる
                new() { Path = FileUpper, Tags = new List<int> { 1, 2 } },
                new() { Path = FileLower, Tags = new List<int> { 2, 2 } },
                new() { Path = @"\\?\C:\Docs\notes.txt", Tags = new List<int> { 2 } },
                new() { Path = LongPath, Tags = new List<int> { 1 } },
                new() { Path = @"C:\Docs\trail\", Tags = new List<int> { 2 } },
                new() { Path = @"C:\Docs\tags-empty.txt", Tags = new List<int>() },
                new() { Path = @"C:\Docs\unknown-id.txt", Tags = new List<int> { 1, 999 } },
                new() { Path = "", Tags = new List<int> { 1 } },
                new() { Path = @"C:\Docs\dup-tags.txt", Tags = new List<int> { 2, 2 } },
            },
        };
        store.NormalizeNextId();
        return store;
    }

    /// <summary>索引とストアに同じ質問を投げるための照会パス（表記ゆれを一通り含む）。</summary>
    private static string?[] QueryPaths() =>
    [
        FileUpper,
        FileLower,
        @"\\?\C:\Docs\plan.md",
        @"\??\C:\Docs\plan.md",
        @"C:\Docs\plan.md\",
        @"C:\Docs\notes.txt",
        @"C:\Docs\NOTES.TXT",
        LongPath,
        LongPath.ToUpperInvariant(),
        @"C:\Docs\trail",
        @"C:\Docs\trail\",
        @"C:\Docs\tags-empty.txt",
        @"C:\Docs\unknown-id.txt",
        @"C:\Docs\dup-tags.txt",
        @"C:\Docs\not-tagged.txt",
        @"C:\Docs\",
        @"C:\",
        "",
        null,
    ];

    [Fact]
    public void TagsFor_ReturnsSameAsStoreForEverySpelling()
    {
        var store = CreateMixedStore();
        var index = RustyfilesTagIndex.FromStore(store);

        foreach (var path in QueryPaths())
        {
            var expected = Describe(store.GetTagsForPath(path!));
            var actual = Describe(index.TagsFor(path!));
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void TagsFor_PinsFirstWinsAndUnresolvedIds()
    {
        var index = RustyfilesTagIndex.FromStore(CreateMixedStore());

        // 重複キーは先頭の item（赤・青）。後から来た表記違いの [2, 2] は使わない
        Assert.Equal(new[] { "1:赤:#EF4444", "2:青:#3B82F6" }, Describe(index.TagsFor(FileUpper)));
        Assert.Equal(new[] { "1:赤:#EF4444", "2:青:#3B82F6" }, Describe(index.TagsFor(FileLower)));

        // \\?\ 付きで保存されていても、素の表記で引ける
        Assert.Equal(new[] { "2:青:#3B82F6" }, Describe(index.TagsFor(@"C:\Docs\notes.txt")));

        // 長いパスも大文字小文字違いで引ける
        Assert.Equal(new[] { "1:赤:#EF4444" }, Describe(index.TagsFor(LongPath.ToLowerInvariant())));

        // 末尾区切りは保存時も照合時も落ちる
        Assert.Equal(new[] { "2:青:#3B82F6" }, Describe(index.TagsFor(@"C:\Docs\trail")));

        // defs に無い id は無視し、残りの順序は保存どおり
        Assert.Equal(new[] { "1:赤:#EF4444" }, Describe(index.TagsFor(@"C:\Docs\unknown-id.txt")));

        // 同じ id が並んでいれば、その回数だけ返る（GetTagsForPath と同じ）
        Assert.Equal(new[] { "2:青:#3B82F6", "2:青:#3B82F6" }, Describe(index.TagsFor(@"C:\Docs\dup-tags.txt")));

        // 空パス・空キーはタグの対象外
        Assert.Empty(index.TagsFor(""));
        Assert.Empty(index.TagsFor(null!));
    }

    [Fact]
    public void Index_IsSnapshotOfStoreAtBuildTime()
    {
        var store = new RustyfilesTagStore
        {
            Defs = new List<RustyfilesTagDef> { new() { Id = 1, Name = "赤", Color = "#EF4444" } },
            Items = new List<RustyfilesTaggedItem>
            {
                new() { Path = @"C:\Docs\a.txt", Tags = new List<int> { 1 } },
            },
        };
        var index = RustyfilesTagIndex.FromStore(store);

        // 索引を作った後の変更（一覧の読み込み中に UI スレッドがタグを操作する状況）
        store.Items[0].Tags.Add(2);
        store.Defs[0].Name = "変更後";
        store.Defs.Add(new RustyfilesTagDef { Id = 2, Name = "青", Color = "#3B82F6" });
        store.Items.Add(new RustyfilesTaggedItem { Path = @"C:\Docs\new.txt", Tags = new List<int> { 1 } });

        // 索引は構築時の内容を保つ（定義も複製して持つ）
        Assert.Equal(new[] { "1:赤:#EF4444" }, Describe(index.TagsFor(@"C:\Docs\a.txt")));
        Assert.Empty(index.TagsFor(@"C:\Docs\new.txt"));

        // 元のストアは変わっている（索引が古いことを取り違えないための確認）
        Assert.Equal(new[] { "1:変更後:#EF4444", "2:青:#3B82F6" }, Describe(store.GetTagsForPath(@"C:\Docs\a.txt")));

        // ストアを空にしても索引は影響を受けない
        store.Items.Clear();
        store.Defs.Clear();
        Assert.Equal(new[] { "1:赤:#EF4444" }, Describe(index.TagsFor(@"C:\Docs\a.txt")));
    }

    [Fact]
    public void EmptyStoreAndUntaggedPath_ReturnEmpty()
    {
        var empty = RustyfilesTagIndex.FromStore(RustyfilesTagStore.Empty());
        Assert.Empty(empty.TagsFor(@"C:\Docs\a.txt"));
        Assert.Empty(empty.TagsFor(""));
        Assert.Empty(empty.TagsFor(null!));

        var store = new RustyfilesTagStore
        {
            // defs はあるが、items が無い／タグが空／defs に無い id だけ、という組み合わせ
            Defs = new List<RustyfilesTagDef> { new() { Id = 1, Name = "赤", Color = "#EF4444" } },
            Items = new List<RustyfilesTaggedItem>
            {
                new() { Path = @"C:\Docs\no-tags.txt", Tags = new List<int>() },
                new() { Path = @"C:\Docs\missing-defs.txt", Tags = new List<int> { 999 } },
            },
        };
        var index = RustyfilesTagIndex.FromStore(store);

        Assert.Empty(index.TagsFor(@"C:\Docs\no-tags.txt"));
        Assert.Empty(index.TagsFor(@"C:\Docs\missing-defs.txt"));
        Assert.Empty(index.TagsFor(@"C:\Docs\not-in-store.txt"));
        // 元のストアと一致する
        Assert.Empty(store.GetTagsForPath(@"C:\Docs\missing-defs.txt"));
    }

    // ------------------------------------------------------------------
    // 性能の実測（合否には使わない。結果はテスト出力に残す）
    // ------------------------------------------------------------------

    /// <summary>実際の一覧に近い「タグ付き 5,000 件」のストアを作る。</summary>
    private static RustyfilesTagStore CreateLargeStore(int itemCount)
    {
        var defs = new List<RustyfilesTagDef>
        {
            new() { Id = 1, Name = "赤", Color = "#EF4444" },
            new() { Id = 2, Name = "青", Color = "#3B82F6" },
        };
        var items = new List<RustyfilesTaggedItem>(itemCount);
        for (int i = 0; i < itemCount; i++)
        {
            items.Add(new RustyfilesTaggedItem
            {
                Path = $@"C:\Perf\dir{i % 50}\file{i}.txt",
                Tags = new List<int> { i % 2 == 0 ? 1 : 2 },
            });
        }
        return new RustyfilesTagStore { Defs = defs, Items = items };
    }

    /// <summary>ウォームアップ付き・中央値で 1 回分の所要時間（ms）を測る。</summary>
    private static double MedianMs(Func<int> body, int iterations)
    {
        var samples = new double[iterations];
        for (int i = 0; i < iterations; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            int value = body();
            stopwatch.Stop();
            GC.KeepAlive(value);
            samples[i] = stopwatch.Elapsed.TotalMilliseconds;
        }
        Array.Sort(samples);
        return samples[samples.Length / 2];
    }

    /// <summary>
    /// 一覧 1 回分（5,000 ファイル）の所要時間を、索引ありと従来の線形探索で比べる。
    /// <para>
    /// 線形探索は 1 回あたり最大 5,000 件分のパス正規化を行うので全件では時間がかかるが、
    /// 中央値が取れる程度（3 パス）は測れる。加えて等間隔の標本でも 1 件あたりの中央値を出し、
    /// 全件の実測値と食い違っていないことを確認できるようにしておく。
    /// </para>
    /// </summary>
    [Fact]
    public void IndexLookup_IsFasterThanLinearScan_ReportOnly()
    {
        const int itemCount = 5000;
        const int sampleCount = 200;

        var store = CreateLargeStore(itemCount);
        var paths = store.Items.Select(i => i.Path).ToArray();
        var sample = new string[sampleCount];
        for (int i = 0; i < sampleCount; i++)
            sample[i] = paths[(int)((long)i * itemCount / sampleCount)];   // 全件に散らした標本

        // ウォームアップ（JIT と GetFullPath の初回コストを計測から外す）
        var warm = RustyfilesTagIndex.FromStore(store);
        int sink = 0;
        foreach (var path in paths) sink += warm.TagsFor(path).Count;
        foreach (var path in sample) sink += store.GetTagsForPath(path).Count;
        Assert.True(sink > 0);

        var index = RustyfilesTagIndex.FromStore(store);

        double buildMs = MedianMs(() => RustyfilesTagIndex.FromStore(store).TagsFor(paths[0]).Count, 5);
        double indexMs = MedianMs(
            () =>
            {
                int n = 0;
                foreach (var path in paths) n += index.TagsFor(path).Count;
                return n;
            }, 5);
        double sampleMs = MedianMs(
            () =>
            {
                int n = 0;
                foreach (var path in sample) n += store.GetTagsForPath(path).Count;
                return n;
            }, 3);

        // 従来の線形探索で全件（5,000 件 × 5,000 件の照合）。標本からの推定ではなく実測
        double fullMs = MedianMs(
            () =>
            {
                int n = 0;
                foreach (var path in paths) n += store.GetTagsForPath(path).Count;
                return n;
            }, 3);

        double perFileScanMs = sampleMs / sampleCount;
        double indexedTotalMs = buildMs + indexMs;

        _output.WriteLine($"items={itemCount:N0} / files={itemCount:N0}（ウォームアップあり）");
        _output.WriteLine($"索引の構築（中央値）            : {buildMs,10:F2} ms");
        _output.WriteLine($"索引で全件照会（中央値）        : {indexMs,10:F2} ms（{indexMs / itemCount * 1000,7:F1} µs/件）");
        _output.WriteLine($"索引ありの合計（構築＋照会）    : {indexedTotalMs,10:F2} ms");
        _output.WriteLine($"線形探索 標本 {sampleCount} 件（中央値）  : {sampleMs,10:F2} ms（{perFileScanMs * 1000,7:F1} µs/件）");
        _output.WriteLine($"線形探索 全件（中央値）        : {fullMs,10:F1} ms（{fullMs / itemCount * 1000,7:F1} µs/件）");
        if (fullMs > 0)
            _output.WriteLine($"短縮率（全件実測との比較）      : {(1 - indexedTotalMs / fullMs):P2}");

        // 計測値の大小は合否にしない（環境依存のため）。ここでは索引の結果だけ確認する。
        Assert.Equal(Describe(store.GetTagsForPath(paths[itemCount - 1])), Describe(index.TagsFor(paths[itemCount - 1])));
    }
}
