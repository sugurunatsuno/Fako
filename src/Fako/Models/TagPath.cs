using System.IO;

namespace Fako.Models;

/// <summary>
/// Rustyfiles の tags.json に保存するファイルパスの表記ゆれを吸収する。
/// Rustyfiles 自身はパスを小文字化したキーで扱う箇所（layouts.json）や <c>\\?\</c> 接頭辞を
/// 付けたまま扱う箇所（desktop-layout.json）があり、同じファイルが別表記で保存され得る。
/// Fako の照合はこの Key に揃え、保存するときは Canonicalize した表記を使う。
/// </summary>
internal static class TagPath
{
    /// <summary>Win32 の拡張プレフィックス（長いパス・デバイスパス用）。</summary>
    private const string ExtendedPrefix = @"\\?\";

    /// <summary>NT オブジェクトマネージャー形式のプレフィックス（<c>\??\</c>）。</summary>
    private const string NtPrefix = @"\??\";

    /// <summary>拡張 UNC プレフィックス（<c>\\?\UNC\server\share</c>）。</summary>
    private const string ExtendedUncPrefix = @"UNC\";

    /// <summary>
    /// 保存用の表記に揃える。絶対パス化したうえで <c>\\?\</c> / <c>\??\</c> 接頭辞を外し、
    /// ドライブ・UNC ルートを壊さない範囲で末尾の区切りを落とす。
    /// 空・null は空文字を返す。絶対化に失敗したときは入力をそのまま返す（例外にしない）。
    /// <para>
    /// 次の 2 つは「加工しない」:<br/>
    /// ・デバイス系のパス（<c>\\?\Volume{...}</c> / <c>\\?\GLOBALROOT\...</c>）。GetFullPath に渡すと
    ///   カレントディレクトリ配下の相対パスとして解決されてしまい、別のファイルを指すキーになる。<br/>
    /// ・末尾のドット・空白を含む名前（<c>a.txt.</c>）。GetFullPath（Windows の正規化）が落としてしまい、
    ///   <c>a.txt</c> と同一視される。区切り以外は加工しない方針に合わせて葉の表記を保つ。
    /// </para>
    /// </summary>
    public static string Canonicalize(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";

        try
        {
            // デバイスパスはファイルとしての同一性を持たない（CWD へ解決しない）
            if (IsDevicePath(path)) return path;

            // 拡張プレフィックス付きのまま GetFullPath に渡すと表記が残ることがあるので先に外す
            var text = StripExtendedPrefix(path);

            if (TryCanonicalizeKeepingLeaf(text, out var kept)) return kept;

            text = Path.GetFullPath(text);
            text = StripExtendedPrefix(text);
            return TrimTrailingSeparators(text);
        }
        catch (Exception)
        {
            // 不正な文字・長すぎるパスなど。照合できなくても呼び出し側を止めない
            return path;
        }
    }

    /// <summary>
    /// 葉（ファイル名）が末尾のドット・空白で終わるとき、親だけを絶対化して葉の表記をそのまま残す。
    /// 対象外（通常のパス・「.」「..」だけの要素・空白だけの不正入力）のときは false を返す。
    /// </summary>
    private static bool TryCanonicalizeKeepingLeaf(string text, out string canonical)
    {
        canonical = "";
        int end = text.Length;
        while (end > 0 && IsSeparator(text[end - 1])) end--;
        if (end == 0) return false;

        char last = text[end - 1];
        if (last != '.' && last != ' ') return false;

        int start = end - 1;
        while (start > 0 && !IsSeparator(text[start - 1])) start--;
        var leaf = text[start..end];

        // "." ".." だけの要素は正規の相対要素なので、今までどおり絶対化して畳む
        bool hasName = false;
        foreach (var c in leaf)
        {
            if (c != '.' && c != ' ') { hasName = true; break; }
        }
        if (!hasName) return false;

        var parent = Path.GetFullPath(start == 0 ? "." : text[..start]);
        canonical = TrimTrailingSeparators(Path.Combine(parent, leaf));
        return true;
    }

    /// <summary>
    /// 比較用のキー。Canonicalize の結果を大文字化した文字列で、<see cref="StringComparer.Ordinal"/> で比較する。
    /// 空・null は空文字。
    /// </summary>
    public static string Key(string? path) => Canonicalize(path).ToUpperInvariant();

    /// <summary><c>\\?\</c> / <c>\??\</c> を外す（UNC は <c>\\server\share</c> に戻す）。</summary>
    private static string StripExtendedPrefix(string path)
    {
        if (path.Length < 4) return path;
        if (!path.StartsWith(ExtendedPrefix, StringComparison.Ordinal)
            && !path.StartsWith(NtPrefix, StringComparison.Ordinal))
        {
            return path;
        }

        var rest = path[4..];
        if (rest.Length >= ExtendedUncPrefix.Length
            && rest.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + rest[ExtendedUncPrefix.Length..];
        }
        return rest;
    }

    /// <summary>
    /// デバイス系のパス（<c>\\?\Volume{GUID}\...</c> / <c>\\?\GLOBALROOT\...</c>）か。
    /// 接頭辞を外した先がドライブ（<c>C:\</c>）でも UNC（<c>UNC\</c>）でもないものをデバイスとみなす。
    /// これらは <see cref="Path.GetFullPath"/> がカレントディレクトリ配下の相対パスとして解決してしまう。
    /// </summary>
    private static bool IsDevicePath(string path)
    {
        if (path.Length < 4) return false;
        if (!path.StartsWith(ExtendedPrefix, StringComparison.Ordinal)
            && !path.StartsWith(NtPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = path[4..];
        if (rest.Length >= ExtendedUncPrefix.Length
            && rest.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;   // \\?\UNC\server\share は通常の UNC として正規化する
        }
        // ドライブ文字 + ':'（\\?\C:\...）も通常のパス
        if (rest.Length >= 2 && rest[1] == ':') return false;
        return true;
    }

    /// <summary>末尾の区切り（<c>\</c> / <c>/</c>）を、ルート部分を残して落とす。</summary>
    private static string TrimTrailingSeparators(string path)
    {
        int root = RootLength(path);
        int end = path.Length;
        while (end > root && IsSeparator(path[end - 1])) end--;
        return end == path.Length ? path : path[..end];
    }

    /// <summary>
    /// ルート部分の長さ。<c>C:\</c> と <c>\\server\share</c> を削り過ぎないための下限になる。
    /// ここで返す長さより短くは切り詰めない。
    /// </summary>
    private static int RootLength(string path)
    {
        // UNC（\\server\share）は共有名の終わりまでをルートとして残す
        if (path.Length >= 3 && IsSeparator(path[0]) && IsSeparator(path[1]))
        {
            int serverEnd = IndexOfSeparator(path, 2);
            if (serverEnd < 0) return path.Length;
            int shareStart = serverEnd + 1;
            if (shareStart >= path.Length) return path.Length;
            int shareEnd = IndexOfSeparator(path, shareStart);
            return shareEnd < 0 ? path.Length : shareEnd;
        }

        // ドライブ（C:\）。区切りまで含めてルートなので "C:\" を "C:" にしない
        if (path.Length >= 2 && path[1] == ':')
        {
            return path.Length >= 3 && IsSeparator(path[2]) ? 3 : 2;
        }

        // ドライブを持たない絶対パス（\foo）や、想定外の形は先頭の区切りだけ守る
        return path.Length >= 1 && IsSeparator(path[0]) ? 1 : 0;
    }

    private static int IndexOfSeparator(string path, int start)
    {
        for (int i = start; i < path.Length; i++)
        {
            if (IsSeparator(path[i])) return i;
        }
        return -1;
    }

    private static bool IsSeparator(char c) => c is '\\' or '/';
}
