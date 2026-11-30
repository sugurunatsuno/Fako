namespace Fako.Models;

/// <summary>
/// 「存在しない項目のタグを整理」の対象選別と、tags.json からの解除。
/// <para>
/// 対象にするのは <see cref="TagPathStatus.Missing"/>（親へ問い合わせて不在を確認できたもの）だけ。
/// 接続できない・アクセスできない <see cref="TagPathStatus.Unknown"/> は、見えていないだけで
/// 実在する可能性があるので外さない。
/// </para>
/// <para>
/// ユーザーの確認ダイアログの後にもう一度 <see cref="SelectTargets"/> を通す（再判定）。
/// 確認の間に戻ってきた（Present）・切断された（Unknown）ものは自動的に対象から外れる。
/// </para>
/// <para>
/// <see cref="RemoveTag"/> はファイルシステムへ問い合わせない（呼び出し側は tags.json の
/// ロックを取った状態で使う）。問い合わせは必ずロックの外で先に済ませること。
/// </para>
/// </summary>
internal static class TagCleanupPlanner
{
    /// <summary>
    /// 整理の対象（不在を確認できたものだけ）を元の順序で返す。
    /// 確認ダイアログの前後で同じ関数を通す（後段では Present / Unknown になったものが落ちる）。
    /// </summary>
    internal static IReadOnlyList<string> SelectTargets(
        IEnumerable<string> paths, Func<string, TagPathStatus> probe) =>
        TagFenceFilter.MissingOnly(paths, probe);

    /// <summary>
    /// 最新のタグストアから、<paramref name="paths"/> のうち実際に <paramref name="tagId"/> が
    /// 付いているものだけを外し、外した件数を返す。
    /// <para>
    /// 確認ダイアログの間に Rustyfiles（または別ウィンドウ）がタグを外していた場合は外さない
    /// （件数にも数えない）。ファイルシステムへは一切問い合わせない。
    /// </para>
    /// </summary>
    internal static int RemoveTag(RustyfilesTagStore latest, IEnumerable<string> paths, int tagId)
    {
        ArgumentNullException.ThrowIfNull(latest);
        ArgumentNullException.ThrowIfNull(paths);

        int removed = 0;
        foreach (var path in paths)
        {
            if (!HasTag(latest, path, tagId)) continue;
            if (latest.SetTag(path, tagId, assign: false)) removed++;
        }
        return removed;
    }

    private static bool HasTag(RustyfilesTagStore store, string path, int tagId)
    {
        foreach (var def in store.GetTagsForPath(path))
        {
            if (def.Id == tagId) return true;
        }
        return false;
    }
}
