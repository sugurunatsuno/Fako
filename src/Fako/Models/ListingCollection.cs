using System.Collections.ObjectModel;

namespace Fako.Models;

/// <summary>
/// フェンスの一覧。並びが同じ場所は差分だけを通知するので、
/// 一覧の再取得で無関係な行のコンテナーが作り直されない。
/// </summary>
internal sealed class ListingCollection : ObservableCollection<FenceItem>
{
    /// <summary>
    /// <paramref name="next"/> の内容に合わせる。同じ位置に同じインスタンスがあれば触らない。
    /// </summary>
    /// <returns>置き換えた件数。0 なら一覧は変化していない。</returns>
    public int Apply(IReadOnlyList<FenceItem> next)
    {
        int changed = 0;
        int common = Math.Min(Count, next.Count);
        for (int i = 0; i < common; i++)
        {
            if (ReferenceEquals(this[i], next[i])) continue;
            this[i] = next[i];
            changed++;
        }
        for (int i = Count - 1; i >= next.Count; i--)
        {
            RemoveAt(i);
            changed++;
        }
        for (int i = Count; i < next.Count; i++)
        {
            Add(next[i]);
            changed++;
        }
        return changed;
    }

    /// <summary>1 件だけ差し替える。アイコンを後から埋めるときに使う。</summary>
    public bool Replace(int index, FenceItem item)
    {
        if (index < 0 || index >= Count) return false;
        if (ReferenceEquals(this[index], item)) return false;
        this[index] = item;
        return true;
    }
}
