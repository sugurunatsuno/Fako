using System.Collections.ObjectModel;

namespace Fako.Models;

/// <summary>
/// フェンスの一覧。同じ位置に表示内容が同じ項目があれば既存のインスタンスを残すので、
/// 一覧の再取得で無関係な行のコンテナーやアイコンが作り直されない。
/// </summary>
internal sealed class ListingCollection : ObservableCollection<FenceItem>
{
    /// <summary>
    /// <paramref name="next"/> の内容に合わせる。同じ位置の項目が同じ内容なら、そのまま残す。
    /// </summary>
    /// <returns>置き換えた件数。0 なら一覧は変化していない。</returns>
    public int Apply(IReadOnlyList<FenceItem> next)
    {
        int changed = 0;
        int common = Math.Min(Count, next.Count);
        for (int i = 0; i < common; i++)
        {
            var current = this[i];
            var incoming = next[i];
            if (ReferenceEquals(current, incoming)) continue;
            // 再取得しただけの項目は、読み込み済みのアイコンを保つために差し替えない。
            if (SameContent(current, incoming) && (current.Icon is not null || incoming.Icon is null)) continue;
            this[i] = incoming;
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

    private static bool SameContent(FenceItem a, FenceItem b) =>
        string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase)
        && a.Name == b.Name
        && a.Exists == b.Exists
        && a.IsFolder == b.IsFolder
        && a.TypeName == b.TypeName
        && a.Size == b.Size
        && a.Modified == b.Modified
        && a.Created == b.Created
        && a.TagsText == b.TagsText
        && a.SyncStatus == b.SyncStatus
        && a.GitStatus == b.GitStatus;
}
