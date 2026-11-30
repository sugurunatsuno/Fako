using System.Globalization;
using Fako.Models;
using Xunit;

namespace Fako.Tests;

/// <summary>
/// Rustyfiles の <c>date_format</c>（名前で書かれた日付書式）を .NET の書式へ変換する処理の退行防止テスト。
/// 未知の値・未設定でフェンスの日時表示が壊れないことも確認する。
/// </summary>
public sealed class RustyfilesDateFormatTests
{
    private static readonly CultureInfo JaJp = CultureInfo.GetCultureInfo("ja-JP");
    private static readonly CultureInfo EnUs = CultureInfo.GetCultureInfo("en-US");

    /// <summary>検証用の日時（タイムゾーンに依存しないよう書式だけを見る）。</summary>
    private static readonly DateTime Sample = new(2026, 11, 30, 22, 59, 0, DateTimeKind.Unspecified);

    [Fact]
    public void Format_Application_IsFakoDefault()
    {
        Assert.Equal("yyyy/MM/dd HH:mm", RustyfilesDateFormat.Format("application", JaJp));
        Assert.Equal("2026/11/30 22:59", Sample.ToString(RustyfilesDateFormat.Format("application", JaJp), JaJp));
    }

    [Fact]
    public void Format_IsCaseInsensitiveAndTrimsWhitespace()
    {
        Assert.Equal(RustyfilesDateFormat.Application, RustyfilesDateFormat.Format(" Application ", JaJp));
        Assert.Equal(RustyfilesDateFormat.Iso, RustyfilesDateFormat.Format("\tISO\n", JaJp));
    }

    [Fact]
    public void Format_System_UsesCultureShortDateAndShortTime()
    {
        // ja-JP: yyyy/MM/dd + H:mm
        var ja = RustyfilesDateFormat.Format("system", JaJp);
        Assert.Equal(JaJp.DateTimeFormat.ShortDatePattern + " " + JaJp.DateTimeFormat.ShortTimePattern, ja);
        Assert.Equal("2026/11/30 22:59", Sample.ToString(ja, JaJp));

        // en-US: M/d/yyyy + h:mm tt（12 時間制 + AM/PM がそのまま出ること）
        var en = RustyfilesDateFormat.Format("system", EnUs);
        Assert.Equal(EnUs.DateTimeFormat.ShortDatePattern + " " + EnUs.DateTimeFormat.ShortTimePattern, en);
        Assert.Equal("11/30/2026 10:59 PM", Sample.ToString(en, EnUs));
    }

    [Theory]
    [InlineData("iso")]
    [InlineData("iso8601")]
    public void Format_Iso_UsesHyphenSeparatedDate(string value)
    {
        var pattern = RustyfilesDateFormat.Format(value, JaJp);
        Assert.Equal("yyyy-MM-dd HH:mm", pattern);
        Assert.Equal("2026-11-30 22:59", Sample.ToString(pattern, JaJp));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("application ")]
    [InlineData("yyyy/MM/dd HH:mm")]   // 書式そのものが書かれていても名前として扱い、既定へ倒す
    [InlineData("ISO_8601")]
    public void Format_UnknownValue_FallsBackToApplication(string value)
    {
        Assert.Equal(RustyfilesDateFormat.Application, RustyfilesDateFormat.Format(value, JaJp));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Format_EmptyValue_FallsBackToApplication(string? value)
    {
        Assert.Equal(RustyfilesDateFormat.Application, RustyfilesDateFormat.Format(value, JaJp));
    }

    [Fact]
    public void Format_WithoutCulture_UsesCurrentCulture()
    {
        // カルチャを渡さない呼び出し（FenceItem からの利用）でも既定の書式が返る
        Assert.Equal(
            CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern + " " +
            CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern,
            RustyfilesDateFormat.Format("system"));
        Assert.Equal(RustyfilesDateFormat.Application, RustyfilesDateFormat.Format(null));
    }

    [Fact]
    public void Format_AlwaysProducesAUsablePattern()
    {
        // どの値でも例外なく整形できること（設定ファイルの値が何であってもフェンスが壊れない）
        foreach (var value in new[] { null, "", "application", "system", "iso", "iso8601", "？？", "0" })
        {
            var pattern = RustyfilesDateFormat.Format(value, JaJp);
            var text = Sample.ToString(pattern, JaJp);
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.Contains("2026", text);
        }
    }
}
