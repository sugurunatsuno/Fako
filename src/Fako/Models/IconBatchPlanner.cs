namespace Fako.Models;

/// <summary>
/// サムネイルを読み込む順番を決める。表示範囲（ビューの並び）と一覧（コレクションの並び）は
/// 絞り込みや仮想化でずれるので、呼び出し側が一覧のインデックスへ直してから渡す。
/// </summary>
internal static class IconBatchPlanner
{
    /// <param name="count">一覧の件数。</param>
    /// <param name="priority">先に読みたい一覧のインデックス（表示中の範囲）。</param>
    /// <param name="fetched">取得済み・試行済みのフラグ。</param>
    /// <param name="batchSize">1 回に読み込む件数。</param>
    /// <returns>今回読むインデックス。読むものが無ければ空。</returns>
    public static int[] Next(int count, IEnumerable<int> priority, bool[] fetched, int batchSize)
    {
        if (count <= 0 || batchSize <= 0) return [];
        count = Math.Min(count, fetched.Length);

        var result = new List<int>(Math.Min(batchSize, count));
        var seen = new HashSet<int>();
        foreach (var index in priority)
        {
            if (result.Count >= batchSize) break;
            if (index < 0 || index >= count) continue;
            if (fetched[index] || !seen.Add(index)) continue;
            result.Add(index);
        }
        return result.ToArray();
    }
}
