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

        var targetPaths = paths as IReadOnlyList<string> ?? paths.ToArray();

        // 1 件だけなら索引を作るより従来の 1 回走査のほうが速い（先頭付近の item が大半）。
        if (targetPaths.Count <= 1)
        {
            int single = 0;
            foreach (var path in targetPaths)
            {
                if (!HasTag(latest, path, tagId)) continue;
                if (latest.SetTag(path, tagId, assign: false)) single++;
            }
            return single;
        }

        // 1 回の整理で同じストアを何度も走査しない。Key の正規化と「最初の 1 件優先」の
        // 対応付けはバッチ開始時に 1 件 1 回だけ行い、各パスは辞書引きで引く。
        // 同じ Key の item は追加順に並べておき、消えた分だけ位置を進める（FindItem と同じ規則）。
        var byKey = new Dictionary<string, List<RustyfilesTaggedItem>>(StringComparer.Ordinal);
        foreach (var item in latest.Items)
        {
            if (item is null) continue;
            var key = TagPath.Key(item.Path);
            if (key.Length == 0) continue;
            if (!byKey.TryGetValue(key, out var list)) byKey[key] = list = new List<RustyfilesTaggedItem>();
            list.Add(item);
        }
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);

        // GetTagsForPath は呼ぶたびに Defs を GroupBy していた。ここでは 1 回だけ作る。
        // 遅延生成にして、タグ付き項目が見つからないときに Defs へ触れないという
        // 従来の挙動（壊れた Defs で例外にならない）も保つ。
        HashSet<int>? defIds = null;

        int removed = 0;
        foreach (var path in targetPaths)
        {
            var key = TagPath.Key(path);
            if (key.Length == 0) continue;
            if (!byKey.TryGetValue(key, out var list)) continue;
            int position = positions.GetValueOrDefault(key);
            if (position >= list.Count) continue;
            var item = list[position];
            if (item.Tags is not { Count: > 0 }) continue;

            defIds ??= latest.Defs.Select(d => d.Id).ToHashSet();
            if (!defIds.Contains(tagId) || !item.Tags.Contains(tagId)) continue;

            if (!item.Tags.Remove(tagId)) continue;
            removed++;
            if (item.Tags.Count != 0) continue;

            // タグが空になった item は SetTag と同じくストアから外す。
            // 同じ Key の重複 item が残っていれば、次に引くときはそちらを見る
            // （FindItem は常に Items の先頭一致を返すため）。
            latest.Items.Remove(item);
            positions[key] = position + 1;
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
