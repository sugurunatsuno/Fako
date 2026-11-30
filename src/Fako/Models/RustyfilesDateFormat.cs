using System.Globalization;

namespace Fako.Models;

/// <summary>
/// Rustyfiles の <c>date_format</c> を .NET の日時書式文字列へ変換する。
/// <para>
/// Rustyfiles の設定値は「書式そのもの」ではなく名前（<c>application</c> / <c>system</c> / <c>iso</c>）なので、
/// そのまま <see cref="DateTime.ToString(string)"/> へは渡せない。未知の値が来ても表示を壊さないよう、
/// 解釈できない値は <c>application</c>（Fako の既定）として扱う。
/// </para>
/// </summary>
public static class RustyfilesDateFormat
{
    /// <summary>Fako の既定の日時書式（Rustyfiles の <c>application</c> と同じ）。</summary>
    public const string Application = "yyyy/MM/dd HH:mm";

    /// <summary>ISO 8601 風の日時書式（Rustyfiles の <c>iso</c> / <c>iso8601</c>）。</summary>
    public const string Iso = "yyyy-MM-dd HH:mm";

    /// <summary>
    /// <paramref name="value"/> に対応する日時書式文字列を返す。
    /// <c>system</c> は現在のカルチャ（<paramref name="culture"/>、省略時は <see cref="CultureInfo.CurrentCulture"/>）の
    /// 短い日付＋短い時刻、<c>iso</c> / <c>iso8601</c> は <see cref="Iso"/>、それ以外は <see cref="Application"/>。
    /// null・空文字・未知の値も <see cref="Application"/> になる（Rustyfiles 側に値が増えても表示が壊れない）。
    /// </summary>
    public static string Format(string? value, CultureInfo? culture = null)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "system":
                var c = culture ?? CultureInfo.CurrentCulture;
                // 短い日付と短い時刻を空白でつなぐ（Rustyfiles の system 表記に合わせる）
                return c.DateTimeFormat.ShortDatePattern + " " + c.DateTimeFormat.ShortTimePattern;

            case "iso":
            case "iso8601":
                return Iso;

            case "application":
            default:
                // 未知の値は既定へ倒す（例外を投げない）
                return Application;
        }
    }
}
