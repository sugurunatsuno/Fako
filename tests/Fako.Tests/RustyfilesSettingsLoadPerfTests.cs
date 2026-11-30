using System.Diagnostics;
using System.IO;
using System.Text;
using Fako.Interop;
using Fako.Models;
using Xunit;
using Xunit.Abstractions;

namespace Fako.Tests;

/// <summary>
/// settings.toml の読み込み経路（<see cref="RustyfilesBridge.LoadSettings"/>）のコストを
/// <b>報告する</b>ためのテスト。合否に時間を使わない（速度は環境依存なのでアサートしない）。
/// <para>
/// 詳細表示や一覧の描画では、1 項目ごとに <c>SizeText</c> / <c>ModifiedText</c> / <c>CreatedText</c> が
/// 呼ばれ、そのたびに <see cref="RustyfilesBridge.LoadSettings"/> が呼ばれる。ここでは実際に
/// 「同じ設定ファイルに対する連続呼び出し」を同じプロセスで測り、経路ごとの差を数値で残す。
/// </para>
/// <para>
/// 計測は Release ビルドで行うこと（<c>dotnet test -c Release --filter ...</c>）。
/// ほかのテストと並列に走ると数値がぶれるため、単独実行した値だけを報告に使う。
/// 報告用の本計測（ファイル照会を含む経路も 10,000 回 × 20 サンプル）は
/// <c>$env:FAKO_PERF_FULL=1</c> を設定して実行する（既定はテスト全体を遅くしない回数）。
/// </para>
/// <para>
/// <see cref="RustyfilesBridge.SettingsPathOverride"/> と <see cref="RustyfilesBridge.SettingsClock"/> は
/// 静的な状態なので、既存のタグ／設定テストと同じ <see cref="RustyfilesTagBridgeCollection"/> で直列に走らせる。
/// </para>
/// </summary>
[Collection(RustyfilesTagBridgeCollection.Name)]
public sealed class RustyfilesSettingsLoadPerfTests(ITestOutputHelper output)
{
    /// <summary>1 サンプルあたりの呼び出し回数（数千件の一覧 × 数プロパティを見込んだ回数）。</summary>
    private const int Iterations = 10_000;

    /// <summary>サンプル数（中央値を代表値にする）。</summary>
    private const int Samples = 20;

    /// <summary>
    /// ファイル照会を含む経路の回数。1 回あたり約 50µs なので、通常のテスト実行では
    /// 10,000 回 × 20 サンプルにすると 20 秒以上かかりテスト全体を遅くしてしまう。
    /// <c>FAKO_PERF_FULL=1</c> を設定したときだけ、報告用の本計測（10,000 回 × 20 サンプル）で走らせる。
    /// </summary>
    private static readonly bool Full = Environment.GetEnvironmentVariable("FAKO_PERF_FULL") == "1";
    private static readonly int SlowIterations = Full ? Iterations : 1_000;
    private static readonly int SlowSamples = Full ? Samples : 7;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private const string Toml =
        "theme = \"dark\"\n" +
        "accent_color = \"#FF7D00\"\n" +
        "background_opacity = 0.35\n" +
        "compact_items = true\n" +
        "show_extensions = true\n" +
        "folders_first = true\n" +
        "binary_prefixes = true\n" +
        "decimal_sizes = false\n" +
        "date_format = \"%Y/%m/%d %H:%M\"\n" +
        "text_editor_path = \"C:\\\\Program Files\\\\Notepad++\\\\notepad++.exe\"\n" +
        "terminal_path = \"C:\\\\Windows\\\\System32\\\\cmd.exe\"\n" +
        "[columns]\n" +
        "modified = true\n" +
        "created = true\n" +
        "size = true\n" +
        "[menu]\n" +
        "pin = true\n";

    [Fact]
    public void Report_LoadSettings_SteadyStateCost()
    {
        var dir = TestTemp.CreateDirectory();
        var path = Path.Combine(dir, "settings.toml");
        try
        {
            File.WriteAllText(path, Toml, Utf8NoBom);
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            RustyfilesBridge.InvalidateSettingsCache();
            RustyfilesBridge.SettingsPathOverride = path;

            // ウォームアップ（JIT・初回ファイル読込を計測から外す）
            for (int i = 0; i < Iterations; i++) Sink += Checksum(RustyfilesBridge.LoadSettings());

            // (1) 現行の呼び出し経路: そのまま繰り返す（更新日時が変わらないのでキャッシュが返る）
            var steady = Measure(
                () => { for (int i = 0; i < Iterations; i++) Sink += Checksum(RustyfilesBridge.LoadSettings()); },
                Iterations, Samples, warmup: true);

            // (2) 猶予（TTL）を使わない場合: 時計を毎回 1 秒進めて鮮度を必ず切らす。
            //     ロック内で更新日時を確認する＝変更前のコードと同じ仕事をする経路。
            long jumping = Stopwatch.GetTimestamp();
            RustyfilesBridge.SettingsClock = () => Interlocked.Add(ref jumping, Stopwatch.Frequency);
            var noTtl = Measure(
                () => { for (int i = 0; i < SlowIterations; i++) Sink += Checksum(RustyfilesBridge.LoadSettings()); },
                SlowIterations, SlowSamples, warmup: true);
            RustyfilesBridge.SettingsClock = null;

            // (3) 毎回キャッシュを捨てる経路: ファイル読み取り + TOML 解析まで毎回やり直す
            var forced = Measure(
                () =>
                {
                    for (int i = 0; i < SlowIterations; i++)
                    {
                        RustyfilesBridge.InvalidateSettingsCache();
                        Sink += Checksum(RustyfilesBridge.LoadSettings());
                    }
                },
                SlowIterations, SlowSamples, warmup: false);

            // (4) 内訳の切り分け: ロック無しの生のファイル API だけを同じ回数だけ呼ぶ
            var rawStat = Measure(
                () =>
                {
                    for (int i = 0; i < SlowIterations; i++)
                    {
                        if (File.Exists(path)) Sink += 1;
                        Sink += File.GetLastWriteTimeUtc(path).Ticks != 0 ? 1 : 0;
                    }
                },
                SlowIterations, SlowSamples, warmup: true);
            var rawLock = Measure(
                () =>
                {
                    for (int i = 0; i < Iterations; i++)
                    {
                        lock (LockProbe) Sink += 1;
                    }
                },
                Iterations, Samples, warmup: true);

            // (5) 項目 1 件ぶんの換算（SizeText + ModifiedText + CreatedText の 3 回／項目）
            double perCallUs = steady.MedianMs * 1000.0 / Iterations;
            double noTtlUs = noTtl.MedianMs * 1000.0 / SlowIterations;
            output.WriteLine($"## LoadSettings 計測（Release / 速い経路 {Iterations:N0} 回 × {Samples} サンプル、ファイル照会を含む経路 {SlowIterations:N0} 回 × {SlowSamples} サンプル、中央値）");
            output.WriteLine($"- (1) 猶予あり（TTL ヒット・現行の既定）: 中央値 {steady.MedianMs:F3} ms / {Iterations:N0} 回 " +
                             $"= {perCallUs:F3} µs/回 (min {steady.MinMs:F3} ms, max {steady.MaxMs:F3} ms)");
            output.WriteLine($"    5,000 項目 × 3 プロパティ = 15,000 回 → {perCallUs * 15_000 / 1000.0:F1} ms");
            output.WriteLine($"- (2) 猶予なし（毎回ロック内で更新日時を確認 = 変更前と同じ仕事）: " +
                             $"中央値 {noTtl.MedianMs:F3} ms / {SlowIterations:N0} 回 = {noTtlUs:F3} µs/回 " +
                             $"(min {noTtl.MinMs:F3} ms, max {noTtl.MaxMs:F3} ms)");
            output.WriteLine($"    5,000 項目 × 3 プロパティ = 15,000 回 → {noTtlUs * 15_000 / 1000.0:F1} ms");
            output.WriteLine($"    改善率: {(noTtlUs - perCallUs) / noTtlUs * 100.0:F2}% 短縮（{(perCallUs > 0 ? noTtlUs / perCallUs : 0):F1} 倍）");
            output.WriteLine($"- (3) 毎回 InvalidateSettingsCache()（ファイル読み取り + TOML 解析）: " +
                             $"中央値 {forced.MedianMs:F3} ms / {SlowIterations:N0} 回 " +
                             $"= {forced.MedianMs * 1000.0 / SlowIterations:F3} µs/回 (min {forced.MinMs:F3} ms, max {forced.MaxMs:F3} ms)");
            output.WriteLine($"- (4a) 生の File.Exists + File.GetLastWriteTimeUtc のみ（ロック無し）: " +
                             $"中央値 {rawStat.MedianMs:F3} ms / {SlowIterations:N0} 回 = {rawStat.MedianMs * 1000.0 / SlowIterations:F3} µs/回");
            output.WriteLine($"- (4b) 空の lock のみ: 中央値 {rawLock.MedianMs:F3} ms / {Iterations:N0} 回 " +
                             $"= {rawLock.MedianMs * 1000.0 / Iterations:F3} µs/回");
            output.WriteLine($"- 計測値の指紋（JIT に消されていないことの確認）: {Sink}");
            output.WriteLine($"- 環境: .NET {Environment.Version}, OS {Environment.OSVersion}");

            Assert.True(steady.MedianMs > 0);
        }
        finally
        {
            RustyfilesBridge.SettingsClock = null;
            RustyfilesBridge.SettingsPathOverride = null;
            RustyfilesBridge.InvalidateSettingsCache();
        }
    }

    /// <summary>読みだした値をまとめて、呼び出しが JIT に消されないようにする。</summary>
    private static int Checksum(RustyfilesSettings settings) =>
        settings.Theme.Length + settings.DateFormat.Length + (settings.CompactItems ? 1 : 0) + settings.Columns.Widths.Count;

    private static long Sink;

    /// <summary>空のロックのコストを測るためのダミー（<see cref="RustyfilesBridge"/> のロックとは無関係）。</summary>
    private static readonly object LockProbe = new();

    private readonly record struct Stats(double MedianMs, double MinMs, double MaxMs);

    private static Stats Measure(Action body, int iterations, int samples, bool warmup)
    {
        if (warmup) body();
        var timings = new double[samples];
        var sw = new Stopwatch();
        for (int s = 0; s < samples; s++)
        {
            sw.Restart();
            body();
            sw.Stop();
            timings[s] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(timings);
        return new Stats(timings[samples / 2], timings[0], timings[samples - 1]);
    }
}
