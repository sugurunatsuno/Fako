namespace Fako.Models;

/// <summary>
/// 一覧 1 回分のタグ照合を辞書引きにする索引。
/// <para>
/// <see cref="RustyfilesTagStore.GetTagsForPath"/> は呼ぶたびに <c>Items</c> 全件のパスを
/// <see cref="TagPath.Key"/> へ揃えながら線形に探すため、一覧 1 回のコストは
/// 「ファイル数 × タグ付き件数」回のパス正規化になる。この索引は正規化を構築時に
/// 1 件 1 回だけ行い、照合はキーを作って辞書を引く 1 回だけにする。
/// </para>
/// <para>
/// 構築後は元のストアを参照しない（スナップショットとして独立）。一覧の読み込み中に
/// UI スレッドがタグを付け外ししても、走っている一覧の表示が途中で変わらない。
/// </para>
/// </summary>
internal sealed class RustyfilesTagIndex
{
    /// <summary>タグが付いていないパスに返す共有の空リスト（呼び出し側は書き換えないこと）。</summary>
    private static readonly IReadOnlyList<RustyfilesTagDef> NoTags = Array.Empty<RustyfilesTagDef>();

    /// <summary>パスのキー → そのパスに付いているタグ定義（<c>Tags</c> の順、重複も保存どおり）。</summary>
    private readonly Dictionary<string, IReadOnlyList<RustyfilesTagDef>> _tags;

    private RustyfilesTagIndex(Dictionary<string, IReadOnlyList<RustyfilesTagDef>> tags) => _tags = tags;

    /// <summary>
    /// ストアから索引を作る。重複したキーは先頭の item を優先し（<see cref="RustyfilesTagStore.GetTagsForPath"/>
    /// と同じ規則）、空キーは索引に載せない。<c>defs</c> に無い id は無視する。
    /// </summary>
    public static RustyfilesTagIndex FromStore(RustyfilesTagStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        // 読み込み時に defs の id 重複は弾いているが、呼び出し側が直接組み立てても落ちないように
        // 先頭優先で引けるようにしておく（GetTagsForPath の GroupBy/First と同じ規則）。
        // 定義は複製して持つ（構築後にストアの定義が書き換わっても索引の表示が動かないように）。
        var defs = new Dictionary<int, RustyfilesTagDef>();
        foreach (var def in store.Defs)
        {
            if (def is null) continue;
            defs.TryAdd(def.Id, new RustyfilesTagDef { Id = def.Id, Name = def.Name, Color = def.Color });
        }

        var tags = new Dictionary<string, IReadOnlyList<RustyfilesTagDef>>(StringComparer.Ordinal);
        foreach (var item in store.Items)
        {
            if (item is null) continue;
            // 正規化はここで 1 件 1 回だけ。照合時のコストを辞書引きに閉じ込める。
            var key = TagPath.Key(item.Path);
            if (key.Length == 0) continue;

            IReadOnlyList<RustyfilesTagDef> found = NoTags;
            if (item.Tags is { Count: > 0 })
            {
                var list = new List<RustyfilesTagDef>(item.Tags.Count);
                foreach (var id in item.Tags)
                {
                    if (defs.TryGetValue(id, out var def)) list.Add(def);
                }
                // 全部 defs に無ければ空と同じ。空リストを大量に持たないよう共有の空へ寄せる
                if (list.Count > 0) found = list;
            }

            // 重複キーは先頭優先（後から来た item は捨てる）
            tags.TryAdd(key, found);
        }

        return new RustyfilesTagIndex(tags);
    }

    /// <summary>
    /// 指定パスに付いているタグ定義を返す。内容・順序は
    /// <see cref="RustyfilesTagStore.GetTagsForPath"/> と一致する。
    /// 戻り値は索引内で共有しているので、呼び出し側は書き換えないこと。
    /// </summary>
    public IReadOnlyList<RustyfilesTagDef> TagsFor(string path)
    {
        // 正規化は 1 ファイルにつき 1 回だけ（GetFullPath はここで済ませる）
        var key = TagPath.Key(path);
        if (key.Length == 0) return NoTags;
        return _tags.TryGetValue(key, out var tags) ? tags : NoTags;
    }
}
