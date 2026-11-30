namespace Fako.Models;

/// <summary>
/// フェンスのファイル監視で「どの変更に反応するか」を決める。
/// <para>
/// Rustyfiles の置き場所（%APPDATA%\rustyfiles）には tags.json のほかに
/// rustyfiles.log（動作中に追記される）・settings.toml・desktop-layout.json（デスクトップの
/// アイコン操作で書き換わる）などがある。これらまで拾うと、ログが 1 行増えただけ、
/// アイコンを 1 つ動かしただけでフェンス全体を作り直してしまう。
/// そのため「タグを見るためだけ」の監視は tags.json の変更だけに絞る。
/// </para>
/// <para>
/// <see cref="System.IO.FileSystemWatcher.Filter"/> はプラットフォームによって当たり方が違うので、
/// それだけに頼らず変更バッチ側でも同じ判定を通す（二重の防御）。
/// </para>
/// </summary>
internal static class WatcherPolicy
{
    /// <summary>
    /// タグ定義のファイル名（Rustyfiles の tags.json）。
    /// <see cref="Interop.RustyfilesBridge.TagsPath"/> もこの名前を使う（監視の絞り込みと実ファイルをずらさない）。
    /// </summary>
    internal const string TagsFileName = "tags.json";

    /// <summary>
    /// パスが <see cref="TagsFileName"/> か。ディレクトリ部分の有無・大文字小文字の違いは問わない
    /// （"tags.json" / @"C:\...\rustyfiles\tags.json" / "TAGS.JSON" は true、"tags.json.tmp" は false）。
    /// null・空文字は false（例外は投げない）。
    /// </summary>
    internal static bool IsTagsFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        // ディレクトリ部分を落としてファイル名だけを見る（比較のための文字列は作らない）。
        var name = path.AsSpan().Trim();
        int cut = name.LastIndexOfAny('\\', '/');
        if (cut >= 0) name = name[(cut + 1)..];
        return name.Equals(TagsFileName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 変更バッチを受けてフェンスを読み直すか。
    /// <paramref name="tagsOnly"/> が false（通常のディレクトリ監視）なら従来どおりどんな変更でも true。
    /// true（Rustyfiles ディレクトリをタグのためだけに見ている）なら tags.json の変更だけ true。
    /// ただし取りこぼしの可能性がある rescan は呼び出し側で別に扱う（常に読み直す）。
    /// </summary>
    internal static bool ShouldReload(IReadOnlyCollection<string>? changedPaths, bool tagsOnly)
    {
        if (!tagsOnly) return true;
        if (changedPaths is null) return false;

        foreach (var path in changedPaths)
        {
            if (IsTagsFile(path)) return true;
        }
        return false;
    }

    /// <summary>
    /// Rustyfiles の置き場所（tags.json）を監視する必要があるか。監視の要否は「表示のしかた」で
    /// 変わるので、監視を張る時点の設定ではなく、この純粋な規則で決める。
    /// <list type="bullet">
    /// <item>タグフェンス（<see cref="FenceMode.Tag"/>）は常に必要。</item>
    /// <item>それ以外は詳細表示でタグ列を表示しているときだけ必要（タグが変われば列の内容が変わる）。</item>
    /// </list>
    /// </summary>
    internal static bool ShouldWatchTags(FenceMode mode, FenceView view, bool tagsColumnVisible) =>
        mode == FenceMode.Tag || (view == FenceView.Details && tagsColumnVisible);

    /// <summary>
    /// <see cref="ShouldWatchTags(FenceMode, FenceView, bool)"/> と同じ規則だが、
    /// タグ列の可視性を<b>必要になったときだけ</b>評価する版。
    /// <para>
    /// タグ列の可視性は Rustyfiles の settings.toml を読んで決まる（tags.json の書き込みと同じ
    /// ロックを取る）ため、タグフェンス・詳細表示以外で評価すると、UI スレッドが書込の完了を
    /// 待つ場面が生まれる。呼び出し側（監視を張る経路）はこちらを使い、判定に不要な読み取りを避ける。
    /// </para>
    /// </summary>
    internal static bool ShouldWatchTags(FenceMode mode, FenceView view, Func<bool> tagsColumnVisible)
    {
        ArgumentNullException.ThrowIfNull(tagsColumnVisible);
        if (mode == FenceMode.Tag) return true;   // タグフェンスは常に必要（可視性の評価も不要）
        return view == FenceView.Details && tagsColumnVisible();
    }

    /// <summary>
    /// 同じディレクトリの監視指定を 1 つにまとめる（大文字小文字は区別しない）。
    /// 同じディレクトリが通常監視と絞り込み監視の両方で挙がったときは通常監視を優先する
    /// （ユーザーがそのフォルダーをポータルとして指定しているなら、中身の変化は全部見たい）。
    /// 空のディレクトリ名は捨てる。
    /// </summary>
    internal static IReadOnlyList<(string Dir, bool TagsOnly)> Merge(
        IEnumerable<(string Dir, bool TagsOnly)> directories)
    {
        ArgumentNullException.ThrowIfNull(directories);

        var merged = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var (dir, tagsOnly) in directories)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            merged[dir] = merged.TryGetValue(dir, out bool existing) ? existing && tagsOnly : tagsOnly;
        }
        return merged.Select(pair => (pair.Key, pair.Value)).ToArray();
    }
}
