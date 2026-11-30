using System.IO;
using System.Text;
using Fako.Interop;
using Fako.Models;
using Xunit;
using Xunit.Abstractions;

namespace Fako.Tests;

/// <summary>
/// Rustyfiles の settings.toml 読み取り（手書き TOML パーサ）の退行防止テスト。
/// 実ファイルの書式（BOM・行末コメント・複数行配列・シングルクォートの Windows パス）を模す。
/// </summary>
[Collection(RustyfilesTagBridgeCollection.Name)]
public sealed class RustyfilesTomlTests
{
    private readonly ITestOutputHelper _output;

    public RustyfilesTomlTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void ParseToml_HandlesBomCommentsMultilineArraysAndArrayOfTables()
    {
        // 先頭 BOM + 文字列内の '#' + 行末コメント + 末尾カンマ + 閉じ括弧が単独行 + [[...]]
        string toml = "\uFEFF" + """
            # 先頭のコメント
            theme = "dark"                 # 行末コメント
            accent_color = "#3B82F6"       # 文字列内の '#' はコメントではない
            background_opacity = 2e-1
            compact_items = true
            show_hidden = true             # 意図的に読み取らないキー（解析は壊れないこと）

            [columns]
            created = true
            kind = false
            name_width = 250
            order = [
                "tags",                    # 行内コメント
                "size",
            ]
            widths = [
                150,
                150,
                150,
                100,
            ]

            [[unknown_array_of_tables]]
            theme = "must-be-ignored"
            created = false
            widths = [1, 2]

            [menu]
            compress = false
            terminal = true
            """;

        var s = RustyfilesSettings.ParseToml(toml);

        Assert.Equal("dark", s.Theme);
        Assert.Equal("#3B82F6", s.AccentColor);
        Assert.Equal(0.2, s.BackgroundOpacity, 6);
        Assert.True(s.CompactItems);

        // show_hidden / show_dot_files / show_system_files / backdrop / row_selection_box は
        // 意図的に読み取らない（隠しファイルの表示はエクスプローラー設定に従わせる）。
        // それらが混ざっていても解析は壊れず、他のキーが生きていることを確認する。
        Assert.Equal("application", s.DateFormat);

        // [[...]] の中のキーがトップレベルや [columns] を上書きしていないこと
        Assert.True(s.Columns.Created);
        Assert.False(s.Columns.Kind);
        Assert.Equal(250, s.Columns.NameWidth);
        Assert.Equal(new[] { "tags", "size" }, s.Columns.Order);
        Assert.Equal(new[] { 150.0, 150.0, 150.0, 100.0 }, s.Columns.Widths);

        Assert.False(s.Menu.Compress);
        Assert.True(s.Menu.Terminal);
        Assert.True(s.Menu.Pin);   // 書いていないキーは既定値のまま
    }

    [Fact]
    public void ParseToml_DecodesEscapesInBasicStrings()
    {
        const string toml = """
            text_editor_path = "C:\\Tools\\a b.exe"
            terminal_path = "\u65e5\u672c"
            theme = "a\tb\nc\"d"
            date_format = "application"
            """;

        var s = RustyfilesSettings.ParseToml(toml);

        Assert.Equal(@"C:\Tools\a b.exe", s.TextEditorPath);
        Assert.Equal("日本", s.TerminalPath);
        Assert.Equal("a\tb\nc\"d", s.Theme);
        Assert.Equal("application", s.DateFormat);
    }

    [Fact]
    public void ParseToml_KeepsBackslashesInLiteralStrings()
    {
        // 実際の settings.toml と同じ形: シングルクォート内の '\' はエスケープではなくパス区切り。
        // 文字列内の '[' ']' で配列の終端を誤認しないこと（後続のキーが消えないこと）も確認する。
        const string toml = """
            session_tabs = ['C:\Users\sugur\Downloads\[2026.11.07] BanG Dream! [FLAC 96kHz／24bit]']
            theme = "system"
            text_editor_path = 'C:\Users\sugur\AppData\Local\Programs\Microsoft VS Code\Code.exe'
            terminal_path = ""
            """;

        var s = RustyfilesSettings.ParseToml(toml);

        Assert.Equal(
            @"C:\Users\sugur\AppData\Local\Programs\Microsoft VS Code\Code.exe",
            s.TextEditorPath);
        Assert.Equal("system", s.Theme);
        Assert.Equal("", s.TerminalPath);
    }

    [Fact]
    public void ParseToml_HandlesMultilineStringsAndNestedArrays()
    {
        // 実ファイルの window_display / picker_size と同じ形（入れ子配列・閉じ括弧が単独行）
        string toml =
            "theme = \"\"\"\n" +
            "line1\n" +
            "line2\"\"\"\n" +
            "window_display = [\n" +
            "    \"f9ccc0db-fdd7-5f24-af35-1f664121641f\",\n" +
            "    [\n" +
            "        33.0,\n" +
            "        117.0,\n" +
            "    ],\n" +
            "]\n" +
            "picker_size = [\n" +
            "    1100,\n" +
            "    700,\n" +
            "]\n" +
            "[columns]\n" +
            "widths = [\n" +
            "    150,\n" +
            "    150,\n" +
            "    150,\n" +
            "    100,\n" +
            "]\n";

        var s = RustyfilesSettings.ParseToml(toml);

        Assert.Equal("line1\nline2", s.Theme);   // 複数行文字列の先頭改行は落とす
        Assert.Equal(new[] { 150.0, 150.0, 150.0, 100.0 }, s.Columns.Widths);
    }

    [Theory]
    [InlineData("theme = \"dark")]                                        // 閉じていない文字列
    [InlineData("theme = \"dark\"\n[columns]\nwidths = [\n 150,\n")]      // 閉じていない配列
    [InlineData("theme = \"dark\"\nterminal_path =")]                     // 値が無い（書き込み途中）
    [InlineData("theme = \"dark\"\n[columns")]                            // 閉じていないセクション
    public void TryParseToml_TreatsTruncatedInputAsFailure(string toml)
    {
        Assert.False(RustyfilesSettings.TryParseToml(toml, out _, out var failure));
        Assert.NotNull(failure);

        // 公開 API は例外を投げず、既定値を返す（呼び出し側の退行防止は LoadSettings 側で行う）
        var fallback = RustyfilesSettings.ParseToml(toml);
        Assert.Equal("system", fallback.Theme);
    }

    [Fact]
    public void TryParseToml_TreatsUnknownFormatAsFailure()
    {
        // 既知キーが 1 件も無い＝書式が変わった可能性。既定値へ静かに落とさない。
        const string toml = """
            unknown_alpha = 1
            unknown_beta = "x"

            [future_section]
            unknown_gamma = true
            """;

        Assert.False(RustyfilesSettings.TryParseToml(toml, out _, out var failure));
        Assert.Contains("既知", failure);
    }

    [Fact]
    public void TryParseToml_EmptyInputIsNotAnError()
    {
        Assert.False(RustyfilesSettings.TryParseToml("", out var settings, out _));
        Assert.Equal("system", settings.Theme);

        Assert.False(RustyfilesSettings.TryParseToml("   \r\n# コメントだけ\n", out _, out _));
    }

    [Fact]
    public void LoadSettings_KeepsPreviousSettingsWhenFileIsTruncated()
    {
        var dir = TestTemp.CreateDirectory();
        var path = Path.Combine(dir, "settings.toml");
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        // 設定の読み込みには鮮度の猶予（250ms）がある。このテストは「更新日時が変わったら読み直す」
        // ことを確かめるので、時計を手で進めて猶予を明示的に切らす（実時間に依存させない）。
        long clock = 0;
        try
        {
            RustyfilesBridge.SettingsPathOverride = path;
            RustyfilesBridge.SettingsClock = () => Volatile.Read(ref clock);
            RustyfilesBridge.InvalidateSettingsCache();

            WriteWithStamp(path, "theme = \"dark\"\ncompact_items = true\n[columns]\ncreated = true\n", t0);
            var first = RustyfilesBridge.LoadSettings();
            Assert.Equal("dark", first.Theme);
            Assert.True(first.Columns.Created);

            // 書き込み中を模した内容（閉じていない複数行文字列）: 既定値で置き換えない
            var t1 = t0.AddSeconds(1);
            WriteWithStamp(path, "theme = \"\"\"\n書き込み途中\n", t1);
            clock += RustyfilesBridge.SettingsCacheTtlTicks;
            var second = RustyfilesBridge.LoadSettings();
            Assert.Same(first, second);
            Assert.Equal("dark", second.Theme);
            Assert.True(second.Columns.Created);

            // 失敗時に更新日時を覚え直していないこと:
            // 同じ更新日時のまま中身だけ直れば、次回の呼び出しで読み直される
            // （失敗した時点で猶予は切れているので、時計を進めなくても確認し直される）
            WriteWithStamp(path, "theme = \"light\"\n[columns]\nsize = false\n", t1);
            var third = RustyfilesBridge.LoadSettings();
            Assert.NotSame(second, third);
            Assert.Equal("light", third.Theme);
            Assert.False(third.Columns.Size);

            // 壊れた内容が続いても直前の値を保持し続ける
            var t2 = t0.AddSeconds(2);
            WriteWithStamp(path, "[columns]\nwidths = [\n 150,\n", t2);
            clock += RustyfilesBridge.SettingsCacheTtlTicks;
            var fourth = RustyfilesBridge.LoadSettings();
            Assert.Same(third, fourth);
            Assert.Equal("light", fourth.Theme);
        }
        finally
        {
            RustyfilesBridge.SettingsPathOverride = null;
            RustyfilesBridge.SettingsClock = null;
            RustyfilesBridge.InvalidateSettingsCache();
        }
    }

    [Fact]
    public void LoadSettings_UsesDefaultsOnlyWhenFileIsMissingOrEmpty()
    {
        var dir = TestTemp.CreateDirectory();
        var path = Path.Combine(dir, "settings.toml");
        try
        {
            RustyfilesBridge.SettingsPathOverride = path;
            RustyfilesBridge.InvalidateSettingsCache();

            // ファイルが無い
            var missing = RustyfilesBridge.LoadSettings();
            Assert.Equal("system", missing.Theme);
            Assert.True(missing.FoldersFirst);

            // 内容が空（Rustyfiles がまだ何も書いていない初期状態）
            var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            WriteWithStamp(path, "", t0);
            RustyfilesBridge.InvalidateSettingsCache();
            var empty = RustyfilesBridge.LoadSettings();
            Assert.Equal("system", empty.Theme);
        }
        finally
        {
            RustyfilesBridge.SettingsPathOverride = null;
            RustyfilesBridge.InvalidateSettingsCache();
        }
    }

    [Fact]
    public void RealSettingsFile_ParsesWhenAvailable()
    {
        // Rustyfiles が入っている環境での実ファイル読み取り確認（無ければ何もしない）
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "rustyfiles",
            "settings.toml");
        if (!File.Exists(path)) return;

        var text = File.ReadAllText(path, Encoding.UTF8);
        Assert.True(RustyfilesSettings.TryParseToml(text, out var s, out var failure), failure);

        _output.WriteLine(
            $"theme={s.Theme} opacity={s.BackgroundOpacity} editor={s.TextEditorPath} " +
            $"widths={string.Join(",", s.Columns.Widths)} name_width={s.Columns.NameWidth} " +
            $"menu_pin={s.Menu.Pin}");

        Assert.False(string.IsNullOrWhiteSpace(s.Theme));
        Assert.InRange(s.BackgroundOpacity, 0, 1);
        Assert.True(s.Columns.NameWidth >= 80);
    }

    private static void WriteWithStamp(string path, string content, DateTime stamp)
    {
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        // 更新日時を明示してテストをタイマー分解能に依存させない
        File.SetLastWriteTimeUtc(path, stamp);
    }
}
