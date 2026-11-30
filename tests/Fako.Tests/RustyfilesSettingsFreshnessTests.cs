using System.Diagnostics;
using System.IO;
using System.Text;
using Fako.Interop;
using Xunit;

namespace Fako.Tests;

/// <summary>
/// settings.toml の鮮度（キャッシュの TTL）の境界テスト。
/// <para>
/// 詳細表示は 1 項目ごとに <see cref="RustyfilesBridge.LoadSettings"/> を呼ぶため、直近に読んだ結果を
/// 250ms だけそのまま返す（毎回のファイル照会を避ける）。ここでは「猶予の内側では古い値を返す」
/// 「猶予を過ぎたら読み直す」「<see cref="RustyfilesBridge.InvalidateSettingsCache"/> なら即座に反映する」
/// 「読み取り／解析に失敗したら猶予を切って次回すぐ確認する」を、差し替え可能な時計で確かめる
/// （実時間に依存させない）。
/// </para>
/// <para>
/// 差し替えるパス・時計は静的状態なので、既存のタグ／設定テストと同じ
/// <see cref="RustyfilesTagBridgeCollection"/> で直列に走らせる。
/// </para>
/// </summary>
[Collection(RustyfilesTagBridgeCollection.Name)]
public sealed class RustyfilesSettingsFreshnessTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void LoadSettings_WithinTtl_ReturnsPreviousValueWithoutCheckingFile()
    {
        using var scope = new SettingsScope();
        scope.Write("theme = \"dark\"\ncompact_items = true\n", T0);
        var first = RustyfilesBridge.LoadSettings();
        Assert.Equal("dark", first.Theme);

        // 更新日時が変わった（＝本来なら読み直される）が、猶予の内側なので前回の値をそのまま返す
        scope.Write("theme = \"light\"\ncompact_items = false\n", T0.AddSeconds(1));
        var second = RustyfilesBridge.LoadSettings();

        Assert.Same(first, second);
        Assert.Equal("dark", second.Theme);
        Assert.True(second.CompactItems);
    }

    [Fact]
    public void LoadSettings_JustBeforeTtl_StillReturnsPreviousValue()
    {
        using var scope = new SettingsScope();
        scope.Write("theme = \"dark\"\n", T0);
        Assert.Equal("dark", RustyfilesBridge.LoadSettings().Theme);

        scope.Write("theme = \"light\"\n", T0.AddSeconds(1));
        scope.Advance(RustyfilesBridge.SettingsCacheTtlTicks - 1);   // 猶予の 1 目盛り手前
        Assert.Equal("dark", RustyfilesBridge.LoadSettings().Theme);

        // ここでちょうど猶予が切れる（満了時刻そのものは「切れた」として扱う）
        scope.Advance(1);
        Assert.Equal("light", RustyfilesBridge.LoadSettings().Theme);
    }

    [Fact]
    public void LoadSettings_AfterTtl_ReadsLatestValue()
    {
        using var scope = new SettingsScope();
        scope.Write("theme = \"dark\"\n[columns]\ncreated = true\n", T0);
        var first = RustyfilesBridge.LoadSettings();
        Assert.True(first.Columns.Created);

        scope.Write("theme = \"light\"\n[columns]\ncreated = false\n", T0.AddSeconds(1));
        scope.Advance(RustyfilesBridge.SettingsCacheTtlTicks);

        var second = RustyfilesBridge.LoadSettings();
        Assert.NotSame(first, second);
        Assert.Equal("light", second.Theme);
        Assert.False(second.Columns.Created);
    }

    [Fact]
    public void InvalidateSettingsCache_ReflectsChangeImmediatelyEvenWithinTtl()
    {
        using var scope = new SettingsScope();
        scope.Write("theme = \"dark\"\n", T0);
        Assert.Equal("dark", RustyfilesBridge.LoadSettings().Theme);

        // 猶予の内側（時計は進めない）でも、無効化すれば次の呼び出しで読み直す。
        // 設定画面の「取り込む」はこの経路を通るので、取り込みが遅れて見えることはない。
        scope.Write("theme = \"light\"\n", T0.AddSeconds(1));
        RustyfilesBridge.InvalidateSettingsCache();

        Assert.Equal("light", RustyfilesBridge.LoadSettings().Theme);
        Assert.Equal("light", RustyfilesBridge.LoadSettings().Theme);   // 読み直した結果が新たなキャッシュになる
    }

    [Fact]
    public void LoadSettings_ParseFailureKeepsPreviousValueAndExpiresTtl()
    {
        using var scope = new SettingsScope();
        scope.Write("theme = \"dark\"\ncompact_items = true\n", T0);
        var first = RustyfilesBridge.LoadSettings();

        // 書き込み途中の内容（閉じていない複数行文字列）。既定値で置き換えない
        scope.Write("theme = \"\"\"\n書き込み途中\n", T0.AddSeconds(1));
        scope.Advance(RustyfilesBridge.SettingsCacheTtlTicks);
        var second = RustyfilesBridge.LoadSettings();
        Assert.Same(first, second);
        Assert.Equal("dark", second.Theme);

        // 失敗したら猶予を切る（時計を進めなくても、次は必ず確認し直す）:
        // 同じ更新日時のまま中身だけ直れば、次の呼び出しで反映される
        scope.Write("theme = \"light\"\n[columns]\nsize = false\n", T0.AddSeconds(1));
        var third = RustyfilesBridge.LoadSettings();
        Assert.NotSame(second, third);
        Assert.Equal("light", third.Theme);
    }

    [Fact]
    public void LoadSettings_ReadFailureKeepsPreviousValue()
    {
        using var scope = new SettingsScope();
        scope.Write("theme = \"dark\"\n", T0);
        var first = RustyfilesBridge.LoadSettings();

        // 読めない状態（他プロセスが排他で掴んでいる等）を作る。例外にせず前回値を保持する
        scope.Advance(RustyfilesBridge.SettingsCacheTtlTicks);
        using (new FileStream(scope.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Same(first, RustyfilesBridge.LoadSettings());
        }

        // 掴んでいる側が離れて内容が直れば、次の確認で反映される
        scope.Write("theme = \"light\"\n", T0.AddSeconds(1));
        scope.Advance(RustyfilesBridge.SettingsCacheTtlTicks);
        Assert.Equal("light", RustyfilesBridge.LoadSettings().Theme);
    }

    [Fact]
    public void Ttl_IsAboutQuarterSecondInStopwatchTicks()
    {
        // 250ms であること（実測の根拠になる値なので、変えるときは性能を測り直す）
        double ms = RustyfilesBridge.SettingsCacheTtlTicks * 1000.0 / Stopwatch.Frequency;
        Assert.InRange(ms, 240.0, 260.0);
    }

    /// <summary>
    /// テストごとに settings.toml のパス・時計・キャッシュを差し替え、終わったら必ず戻す。
    /// （どれも静的状態なので、既存のタグ／設定テストと同じく finally で戻す）
    /// </summary>
    private sealed class SettingsScope : IDisposable
    {
        private long _clock;

        public SettingsScope()
        {
            Path = System.IO.Path.Combine(TestTemp.CreateDirectory(), "settings.toml");
            RustyfilesBridge.SettingsPathOverride = Path;
            RustyfilesBridge.SettingsClock = () => Volatile.Read(ref _clock);
            RustyfilesBridge.InvalidateSettingsCache();
        }

        public string Path { get; }

        /// <summary>settings.toml を書いて更新日時を固定する（実時間の分解能に依存させない）。</summary>
        public void Write(string content, DateTime stamp)
        {
            File.WriteAllText(Path, content, Utf8NoBom);
            File.SetLastWriteTimeUtc(Path, stamp);
        }

        /// <summary>差し替えた時計を進める。</summary>
        public void Advance(long ticks) => Interlocked.Add(ref _clock, ticks);

        public void Dispose()
        {
            RustyfilesBridge.SettingsPathOverride = null;
            RustyfilesBridge.SettingsClock = null;
            RustyfilesBridge.InvalidateSettingsCache();
        }
    }
}
