using System.IO;

namespace Fako.Models;

/// <summary>
/// タグ付きパスの実在判定の 3 値。
/// <para>
/// 「見つからない」と「判断できない」を混ぜてはいけない。ネットワーク切断・共有の切断・
/// アクセス拒否・ドライブ未接続でも <see cref="System.IO.File.Exists"/> は false を返すため、
/// 2 値（存在する／しない）で扱うと <b>タグ付与情報を消す</b>判断（整理）まで走ってしまう。
/// </para>
/// </summary>
internal enum TagPathStatus
{
    /// <summary>対象が存在する。</summary>
    Present,

    /// <summary>親ディレクトリへ正常に問い合わせでき、対象の不在を確認できた。</summary>
    Missing,

    /// <summary>
    /// 判断できない（アクセス拒否・共有／ドライブの切断・タイムアウト・親の不在・
    /// 曖昧なパス・その他の IO 例外）。「存在しない」とは扱わない。
    /// </summary>
    Unknown,
}

/// <summary>
/// <see cref="TagFenceFilter"/> の結果。一覧に出すパスと、隠した内訳（不在／判断できない）を持つ。
/// </summary>
internal readonly record struct TagFenceListing(
    IReadOnlyList<string> Visible,
    IReadOnlyList<string> Missing,
    int Unknown)
{
    /// <summary>一覧から隠した件数（不在 + 判断できない）。</summary>
    public int HiddenCount => Missing.Count + Unknown;

    /// <summary>接続できないなどで判断できなかった項目があるか。</summary>
    public bool HasUnreachable => Unknown > 0;
}

/// <summary>
/// タグフェンスの一覧から、実体が見つからないパスを外す。
/// <para>
/// tags.json には削除・移動したファイルのパスが残り続ける（ユーザーのデータなので自動では消さない）。
/// そのまま並べると <see cref="FenceItem.Exists"/> が false の「幽霊」だけが薄く残るため、
/// 列挙の最後に実在するものだけを通す。
/// </para>
/// <para>
/// 実在の判定はファイルシステムへの問い合わせなので、<see cref="Probe"/> を直接呼ばず
/// デリゲートで受け取る（呼び出し側は背景スレッドで実行し、テストでは差し替える）。
/// </para>
/// <para>
/// 判定は <see cref="TagPathStatus"/> の 3 値で行う。<see cref="TagPathStatus.Present"/> 以外を
/// 一覧から隠すのは同じだが、隠した理由（不在／接続できない）を呼び出し側が区別できる。
/// </para>
/// </summary>
internal static class TagFenceFilter
{
    /// <summary>ボリュームの準備状態を使い回す時間（切断の検出はこの分だけ遅れてよい）。</summary>
    private const long DriveReadinessTtlMs = 2000;

    /// <summary>使い回すボリューム数の上限（ドライブ・共有の数だけなので通常は数件）。</summary>
    private const int MaxCachedRoots = 64;

    /// <summary>ボリュームのルート → 準備状態と計測時刻（<see cref="Environment.TickCount64"/>）。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (bool Ready, long AtMs)> DriveReadiness =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// パスの実在を判定する既定の実装（ファイル・フォルダーのどちらでもよい）。
    /// <para>
    /// <see cref="TagPathStatus.Missing"/> を返すのは<b>親ディレクトリを列挙でき、
    /// 対象の名前が無いことを確認できたときだけ</b>。親が無い・読めない・ドライブが
    /// 未接続／切断・パスが不正、などは <see cref="TagPathStatus.Unknown"/> にする。
    /// </para>
    /// <para>
    /// ファイルシステムへの問い合わせは共有の切断などで待たされることがあるため、
    /// UI スレッドから直接呼ばず背景スレッドで使うこと。
    /// </para>
    /// <para>
    /// 相対パス・ドライブ相対パス（<c>a.txt</c> / <c>C:foo</c>）は、カレントディレクトリ基準で
    /// 解決すると別の対象を見てしまうため <see cref="TagPathStatus.Unknown"/> にする。
    /// 絶対パスとして扱えないものは「不在を確認できた」とは言えない。
    /// </para>
    /// </summary>
    internal static TagPathStatus Probe(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return TagPathStatus.Unknown;

        // シェル項目（ごみ箱・PC など）はファイルシステム上のパスではない。
        // タグの対象にはならないので「存在しない」とも「判断できない」とも決めず Unknown にする
        if (FolderListing.IsShellItem(path) || FolderListing.IsAppItem(path)) return TagPathStatus.Unknown;

        // 保存されているのは絶対パスだけ。相対パス（"a.txt"）やドライブ相対パス（"C:foo"）を
        // カレントディレクトリ基準で絶対化すると、まったく別の場所を見て「不在」と判定してしまう。
        // Missing はタグを外す条件なので、CWD で解決せず「判断できない」に倒す。
        if (!Path.IsPathFullyQualified(path)) return TagPathStatus.Unknown;

        string full;
        try
        {
            // 絶対パスだけを通したうえで正規化する（"C:\a\..\b" のような表記ゆれを揃える）。
            // CWD に依存する解決はここでは起きない
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                       or IOException or System.Security.SecurityException)
        {
            return TagPathStatus.Unknown;   // 不正な文字・長すぎる・曖昧なパス
        }

        if (!HasFileSystemRoot(full)) return TagPathStatus.Unknown;

        // 末尾の区切り（"C:\dir\"）は親の求め方を変えてしまうので落とす（ルートは残す）
        var probePath = TrimTrailingSeparators(full);

        // 切断された共有・未接続のドライブは「無い」ではなく「判断できない」
        if (!IsDriveReady(probePath)) return TagPathStatus.Unknown;

        // ファイル・フォルダーのどちらかとして見えれば存在する（どちらも例外を投げない）
        if (File.Exists(probePath) || Directory.Exists(probePath)) return TagPathStatus.Present;

        // ここから「不在の確認」。親へ正常に問い合わせできるときだけ Missing と決める
        string? parent;
        try
        {
            parent = Path.GetDirectoryName(probePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                       or IOException or System.Security.SecurityException)
        {
            return TagPathStatus.Unknown;
        }
        if (string.IsNullOrEmpty(parent)) return TagPathStatus.Unknown;   // ルート直下は不在を確認しにくい

        try
        {
            // 親が無い（ドライブの切断・共有の消失を含む）＝ 対象の不在を確認できない
            if (!Directory.Exists(parent)) return TagPathStatus.Unknown;

            // 親を列挙できたときだけ「名前が無い＝不在」と言える。アクセス拒否なら例外になる
            var name = Path.GetFileName(probePath);
            if (name.Length == 0) return TagPathStatus.Unknown;
            // ワイルドカードは Win32 の列挙でパターン扱いになるので、不在の確認には使えない
            if (name.AsSpan().IndexOfAny('*', '?') >= 0) return TagPathStatus.Unknown;
            foreach (var _ in Directory.EnumerateFileSystemEntries(parent, name)) return TagPathStatus.Present;
            return TagPathStatus.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            return TagPathStatus.Unknown;   // アクセス拒否・共有違反・切断など
        }
    }

    /// <summary>
    /// 実在するパスだけを元の順序で返す（重複はそのまま残す）。
    /// 不在と「判断できない」を分けて返すので、呼び出し側は隠した理由を出せる。
    /// </summary>
    internal static TagFenceListing Filter(IEnumerable<string> paths, Func<string, TagPathStatus> probe)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(probe);

        var visible = new List<string>();
        var missing = new List<string>();
        int unknown = 0;
        foreach (var path in paths)
        {
            switch (probe(path))
            {
                case TagPathStatus.Present:
                    visible.Add(path);
                    break;
                case TagPathStatus.Missing:
                    missing.Add(path);
                    break;
                default:
                    // Present / Missing 以外（将来の値も含む）は「判断できない」として隠す
                    unknown++;
                    break;
            }
        }
        return new TagFenceListing(visible, missing, unknown);
    }

    /// <summary>
    /// 実在しない（不在を確認できた）パスだけを元の順序で返す。
    /// <see cref="TagPathStatus.Unknown"/> は<b>含めない</b>（消してよいとは言えないため）。
    /// </summary>
    internal static IReadOnlyList<string> MissingOnly(IEnumerable<string> paths, Func<string, TagPathStatus> probe) =>
        Filter(paths, probe).Missing;

    /// <summary>絶対パスとして扱えるルート（ドライブまたは UNC）を持つか。</summary>
    private static bool HasFileSystemRoot(string full)
    {
        if (full.Length == 0) return false;
        if (full.Length >= 2 && full[1] == ':') return true;
        if (full.Length >= 2 && IsSeparator(full[0]) && IsSeparator(full[1])) return true;   // UNC
        return IsSeparator(full[0]);   // ドライブを持たない絶対パス
    }

    /// <summary>
    /// 対象のボリュームが読める状態か。未接続のドライブ・切断された共有・メディアの無い
    /// ドライブは false（＝「無い」ではなく「判断できない」）。
    /// 判定できないルート（デバイスパスなど）は、ここでは判断を保留して true を返す。
    /// </summary>
    private static bool IsDriveReady(string full)
    {
        string root;
        try
        {
            root = Path.GetPathRoot(full) ?? "";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return true;
        }
        if (root.Length == 0) return true;

        // 一覧では同じボリュームのパスを何百件も調べる。切断された共有への問い合わせは
        // 1 回ごとに待たされることがあるため、結果を数秒だけ使い回す（切断の検出が
        // 数秒遅れても、タグを消さない側に倒れるので問題ない）。
        long now = Environment.TickCount64;
        if (DriveReadiness.TryGetValue(root, out var cached) && now - cached.AtMs < DriveReadinessTtlMs)
            return cached.Ready;

        bool ready = QueryDriveReady(root);
        if (DriveReadiness.Count > MaxCachedRoots) DriveReadiness.Clear();
        DriveReadiness[root] = (ready, now);
        return ready;
    }

    private static bool QueryDriveReady(string root)
    {
        try
        {
            return new DriveInfo(root).IsReady;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
                                       or System.Security.SecurityException)
        {
            return true;
        }
    }

    private static bool IsSeparator(char c) => c is '\\' or '/';

    /// <summary>
    /// 末尾の区切りを落とす（ドライブのルート <c>C:\</c> だけは残す）。
    /// <see cref="Path.GetDirectoryName(string)"/> は末尾の区切りの有無で親の返し方が変わるため、
    /// 「\ 付きで保存されたフォルダーのパス」でも同じ判定になるよう揃える。
    /// </summary>
    private static string TrimTrailingSeparators(string full)
    {
        int end = full.Length;
        while (end > 1 && IsSeparator(full[end - 1])) end--;
        if (end == full.Length) return full;
        var trimmed = full[..end];
        // "C:" まで削るとドライブ相対の意味になってしまうので、ルートは元のまま
        return trimmed.Length == 2 && trimmed[1] == ':' ? full : trimmed;
    }
}
