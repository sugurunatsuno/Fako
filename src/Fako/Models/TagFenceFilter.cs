using System.IO;

namespace Fako.Models;

/// <summary>
/// タグフェンスの一覧から、実体が見つからないパスを外す。
/// <para>
/// tags.json には削除・移動したファイルのパスが残り続ける（ユーザーのデータなので自動では消さない）。
/// そのまま並べると <see cref="FenceItem.Exists"/> が false の「幽霊」だけが薄く残るため、
/// 列挙の最後に実在するものだけを通す。
/// </para>
/// <para>
/// 実在の判定はファイルシステムへの問い合わせなので、<see cref="Exists"/> を直接呼ばず
/// デリゲートで受け取る（呼び出し側は背景スレッドで実行し、テストでは差し替える）。
/// </para>
/// </summary>
internal static class TagFenceFilter
{
    /// <summary>
    /// ファイル・フォルダーのどちらかとして実在するか（見つからない・不正なパスは false）。
    /// フォルダーにもタグを付けられるので両方を見る。どちらも例外を投げない。
    /// </summary>
    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>
    /// 実在するパスだけを元の順序で返す（重複はそのまま残す）。
    /// <paramref name="hidden"/> には除外した件数を返す。
    /// </summary>
    public static IReadOnlyList<string> Visible(IEnumerable<string> paths, Func<string, bool> exists, out int hidden)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(exists);

        var visible = new List<string>();
        int hiddenCount = 0;
        foreach (var path in paths)
        {
            if (exists(path)) visible.Add(path);
            else hiddenCount++;
        }
        hidden = hiddenCount;
        return visible;
    }

    /// <summary>
    /// 実在しないパスだけを元の順序で返す（「存在しない項目のタグを整理」で外す対象）。
    /// </summary>
    public static IReadOnlyList<string> Missing(IEnumerable<string> paths, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(exists);

        var missing = new List<string>();
        foreach (var path in paths)
        {
            if (!exists(path)) missing.Add(path);
        }
        return missing;
    }
}
