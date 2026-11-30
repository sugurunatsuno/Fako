using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Fako.Controls;
using Fako.Interop;
using Fako.Models;

namespace Fako;

/// <summary>
/// 一覧の読み込み。列挙とシェルの問い合わせは UI スレッドから外し、
/// できあがった内容だけを差分で反映する（大きなフォルダーでも操作が固まらない）。
/// サムネイルは表示範囲から先に読み込む。
/// </summary>
public partial class FenceWindow
{
    private const int MetaChunkSize = 256;
    private const int IconBatchSize = 64;

    private CancellationTokenSource? _listingCts;
    private Task? _currentListing;
    private bool _listingClosed;
    private bool _portalMissing;
    /// <summary>直前に一覧から隠した「実体が見つからないタグ付き項目」の件数（ログの抑制用。-1 = 未計測）。</summary>
    private int _tagHidden = -1;
    /// <summary>直前に一覧から隠した「接続できず実在を確認できないタグ付き項目」の件数（-1 = 未計測）。</summary>
    private int _tagUnreachable = -1;
    private VirtualizingWrapPanel? _itemsPanel;
    private IconLoadState? _iconLoad;

    /// <summary>サムネイルを後から埋めるときの進行状況（一覧 1 回分）。</summary>
    private sealed class IconLoadState
    {
        public required List<FenceItem> Items { get; init; }
        public required bool[] Fetched { get; init; }
        public required int IconPx { get; init; }
        public required string PageId { get; init; }
        /// <summary>この一覧を作ったときのタグ索引（アイコンだけ取り直すときも同じ照合を使う）。</summary>
        public required RustyfilesTagIndex? TagsIndex { get; init; }
        /// <summary>この一覧だけのための中断トークン（一覧本体のタスクより長生きする）。</summary>
        public required CancellationTokenSource Cts { get; init; }
        public bool Busy { get; set; }
        public bool ReportedError { get; set; }
    }

    private void CloseLocalListing()
    {
        _listingClosed = true;
        CancelLocalListing();
    }

    /// <summary>実行中の読み込みを打ち切る（次の読み込み・ページ切り替え・終了時）。</summary>
    private void CancelLocalListing()
    {
        var cts = _listingCts;
        _listingCts = null;
        _currentListing = null;
        var icons = _iconLoad;
        _iconLoad = null;
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
        // アイコンの読み込みは一覧のタスクと独立して続くので、こちらも止める。
        try { icons?.Cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task LoadLocalListingAsync()
    {
        var cts = _listingCts;
        if (cts == null) return;
        var ct = cts.Token;
        try
        {
            // await をまたいで Config が変わり得るので、必要な値はここで固定する。
            var mode = Config.Mode;
            var portalPath = Config.PortalPath;
            var recentHours = Config.RecentHours;
            var tagId = Config.TagId;
            var pageId = Config.Id;
            var sortKey = EffectiveSortKey;
            var descending = Config.SortDescending;
            var iconPx = _iconPx;
            var includeGit = NeedsGitMetadata();
            var includeGitCommit = NeedsGitCommitMetadata();
            var manual = Config.Items.ToList();
            var fenced = mode == FenceMode.Unsorted ? App.Current.AllShortcutPaths() : null;

            var (paths, portalMissing, tagHidden, tagUnreachable) = await Task.Run(
                () => EnumerateLocal(mode, portalPath, recentHours, tagId, manual, fenced), ct).ConfigureAwait(true);
            if (IsStale(cts, pageId)) return;

            _portalMissing = portalMissing;

            // 一覧から隠した件数は、変わったときだけ書く
            // （同じフェンスを何度も読み直すたびにログが伸びないように）。
            if (tagHidden != _tagHidden || tagUnreachable != _tagUnreachable)
            {
                _tagHidden = tagHidden;
                _tagUnreachable = tagUnreachable;
                if (tagHidden > 0 || tagUnreachable > 0)
                {
                    Log.Info(
                        $"tag fence: 実体が見つからない {tagHidden} 件と、接続できず確認できない {tagUnreachable} 件を" +
                        $"一覧から隠しました（tagId={tagId}、tags.json は変更していません）");
                }
            }
            ApplyTagStatus(tagUnreachable);

            // タグ照合の索引は一覧 1 回につき 1 個だけ作る。パスの正規化をここでまとめて済ませるので、
            // 各チャンクの CreateItem は辞書引き 1 回になり、ファイルごとのストア全件走査が起きない。
            RustyfilesTagIndex? tagsIndex = null;
            if (paths.Count > 0)
            {
                tagsIndex = await Task.Run(
                    () => RustyfilesTagIndex.FromStore(RustyfilesBridge.LoadTagsSnapshot()), ct).ConfigureAwait(true);
                if (IsStale(cts, pageId)) return;
            }

            var loaded = new List<FenceItem>(paths.Count);
            var index = tagsIndex;
            for (int i = 0; i < paths.Count; i += MetaChunkSize)
            {
                var chunk = paths.GetRange(i, Math.Min(MetaChunkSize, paths.Count - i));
                var batch = await ShellListingWorker.InvokeAsync(
                    () => chunk.Select(p => ShellIcons.CreateItem(p, 0, includeGit, includeGitCommit, index)).ToList(),
                    ct).ConfigureAwait(true);
                if (IsStale(cts, pageId)) return;
                loaded.AddRange(batch);
            }

            var ordered = Sort(loaded, sortKey, descending).ToList();
            CommitListing(ordered, pageId);
            if (iconPx <= 0 || IsStale(cts, pageId)) return;

            _iconLoad = new IconLoadState
            {
                Items = ordered,
                // 内容が同じで残した項目のアイコンは取り直さない。
                Fetched = ordered.Select(i => i.Icon is not null).ToArray(),
                IconPx = iconPx,
                PageId = pageId,
                TagsIndex = tagsIndex,
                Cts = new CancellationTokenSource(),
            };
            QueueVisibleIcons();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error("一覧を読み込めません", ex);
        }
        finally
        {
            if (ReferenceEquals(_listingCts, cts)) _currentListing = null;
            cts.Dispose();
        }
    }

    /// <summary>
    /// 一覧の内容を作る（UI スレッド以外で動く）。
    /// <c>TagHidden</c> は実体が見つからないタグ付き項目を隠した件数、
    /// <c>TagUnreachable</c> は接続できず実在を確認できなかった件数（タグフェンス以外は 0）。
    /// </summary>
    private static (List<string> Paths, bool PortalMissing, int TagHidden, int TagUnreachable) EnumerateLocal(
        FenceMode mode, string? portalPath, int recentHours, int? tagId, List<string> manual, HashSet<string>? fenced)
    {
        switch (mode)
        {
            case FenceMode.Portal:
                bool missing = string.IsNullOrEmpty(portalPath) || !Directory.Exists(portalPath);
                return (FolderListing.List(portalPath).ToList(), missing, 0, 0);
            case FenceMode.Unsorted:
                return (UnsortedPaths(fenced ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase)).ToList(), false, 0, 0);
            case FenceMode.Recent:
                return (FolderListing.RecentFiles(recentHours, 100).ToList(), false, 0, 0);
            case FenceMode.Tag:
                if (tagId is not int id) return (new List<string>(), false, 0, 0);
                // この処理は Task.Run（UI スレッド外）で動く。公開中のストアは UI スレッドの
                // タグ操作が差し替えるため、列挙には独立した複製を使う。
                var store = RustyfilesBridge.LoadTagsSnapshot();
                // 削除・移動済みのパスは表示しない（tags.json のエントリは消さない）。
                // 実在の問い合わせはこの背景スレッド上でだけ行う。接続できない項目（Unknown）は
                // 「無い」ではないので隠すが、件数は返して呼び出し側が状態表示できるようにする。
                var listing = TagFenceFilter.Filter(store.GetPathsForTag(id), TagFenceFilter.Probe);
                // 呼び出し側はチャンク分割に List を使うので、ここで 1 回だけ詰め替える。
                // 不在（Missing）と判断できない（Unknown）は別々に返し、ログ・件数表示で混ぜない。
                return (listing.Visible.ToList(), false, listing.Missing.Count, listing.Unknown);
            default:
                return (manual, false, 0, 0);
        }
    }

    /// <summary>
    /// タグフェンスで「接続できず隠した項目」があるとき、フェンス内の状態表示に件数を出す。
    /// 一覧が空でなくても見えるよう、空表示（EmptyHint）ではなく専用の 1 行を使う。
    /// </summary>
    private void ApplyTagStatus(int unreachable)
    {
        if (Config.Mode != FenceMode.Tag || unreachable <= 0)
        {
            if (TagStatus.Visibility != Visibility.Collapsed) TagStatus.Visibility = Visibility.Collapsed;
            if (TagStatus.Text.Length > 0) TagStatus.Text = "";
            return;
        }
        TagStatus.Text = $"接続できない項目が {unreachable} 件あります（一覧から隠しています）";
        TagStatus.Visibility = Visibility.Visible;
    }

    /// <summary>表示中のページのままか、読み込みが打ち切られていないか。</summary>
    private bool IsStale(CancellationTokenSource cts, string pageId) =>
        _listingClosed || cts.IsCancellationRequested || !ReferenceEquals(_listingCts, cts) || Config.Id != pageId;

    private void CommitListing(IReadOnlyList<FenceItem> next, string pageId)
    {
        if (_listingClosed || Config.Id != pageId) return;
        var selected = ItemsList.SelectedItems.Cast<FenceItem>().Select(i => i.Path).ToHashSet(PathComparer);

        if (_items.Apply(next) > 0 && selected.Count > 0)
        {
            foreach (var item in _items.Where(i => selected.Contains(i.Path) && !ItemsList.SelectedItems.Contains(i)))
                ItemsList.SelectedItems.Add(item);
        }
        if (_searchText.Length > 0 && ItemsList.SelectedItem is null)
            ItemsList.SelectedItem = FirstVisibleItem();

        EmptyHint.Text = DefaultEmptyHint();
        UpdateEmptyHint();
    }

    /// <summary>
    /// 表示中の範囲（と少し先）のサムネイルを、1 回に 1 バッチずつ読む。
    /// 見えていない項目までまとめて画像を作らないので、大きなフォルダーでもメモリと時間を使いすぎない。
    /// </summary>
    private void QueueVisibleIcons()
    {
        var state = _iconLoad;
        if (state == null || state.Busy) return;
        var batch = NextIconBatch(state);
        if (batch.Length == 0) return;
        _ = FetchIconsAsync(state, batch);
    }

    private async Task FetchIconsAsync(IconLoadState state, int[] batch)
    {
        state.Busy = true;
        // Dispose 後でも安全に使えるよう、トークンはここで受け取っておく。
        var token = state.Cts.Token;
        try
        {
            var targets = batch.Select(i => state.Items[i]).ToArray();
            ImageSource?[] icons;
            try
            {
                icons = await ShellListingWorker.InvokeAsync(
                    () => targets.Select(t => ShellIcons.CreateItem(t.Path, state.IconPx, tagsIndex: state.TagsIndex).Icon).ToArray(),
                    token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (IsIconStale(state)) return;

            var selected = ItemsList.SelectedItems.Cast<FenceItem>().Select(i => i.Path).ToHashSet(PathComparer);
            bool selectionTouched = false;
            for (int k = 0; k < batch.Length; k++)
            {
                int index = batch[k];
                state.Fetched[index] = true;
                // アイコンだけを差し替える。作り直すとタグ・Git・作成日時などの列が落ちる。
                var item = state.Items[index].WithIcon(icons[k]);
                state.Items[index] = item;
                if (index >= _items.Count) continue;
                // その間に一覧が入れ替わっていたら、この位置には触らない。
                if (!PathComparer.Equals(_items[index].Path, item.Path)) continue;
                if (_items.Replace(index, item) && selected.Contains(item.Path)) selectionTouched = true;
            }

            // 差し替えで選択が外れた項目だけを選び直す（見た目のちらつきを最小にする）。
            if (selectionTouched)
            {
                foreach (var item in _items.Where(i => selected.Contains(i.Path) && !ItemsList.SelectedItems.Contains(i)))
                    ItemsList.SelectedItems.Add(item);
                if (_searchText.Length > 0 && ItemsList.SelectedItem is null)
                    ItemsList.SelectedItem = FirstVisibleItem();
            }
        }
        catch (Exception ex)
        {
            // 同じバッチを何度も投げ直さないよう、失敗した範囲も「試した」ことにする。
            foreach (var index in batch) state.Fetched[index] = true;
            if (!state.ReportedError)
            {
                state.ReportedError = true;
                Log.Error("サムネイルを読み込めません", ex);
            }
            return;
        }
        finally
        {
            state.Busy = false;
        }

        // 表示範囲が広い・スクロールしたなどで、まだ足りない分を続けて読む。
        // 同期のまま再帰すると、連続して失敗したときにスタックを使い切るので、一度 UI に返す。
        if (ReferenceEquals(_iconLoad, state))
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, QueueVisibleIcons);
    }

    /// <summary>この一覧のアイコン読み込みを続けてよいか。</summary>
    private bool IsIconStale(IconLoadState state) =>
        _listingClosed || !ReferenceEquals(_iconLoad, state) || Config.Id != state.PageId || state.Cts.IsCancellationRequested;

    /// <summary>画面に実体化されている項目のうち、まだアイコンを読んでいないものを返す。</summary>
    private int[] NextIconBatch(IconLoadState state) =>
        IconBatchPlanner.Next(state.Items.Count, VisibleCollectionIndices(), state.Fetched, IconBatchSize);

    /// <summary>
    /// 実際にコンテナーが作られている項目を、一覧（コレクション）のインデックスで返す。
    /// 絞り込み中や Details 表示でも、ビューの並びと一覧の並びを取り違えない。
    /// </summary>
    private List<int> VisibleCollectionIndices()
    {
        var result = new List<int>();
        if (Descendant<VirtualizingPanel>(ItemsList) is not { } host) return result;
        int count = VisualTreeHelper.GetChildrenCount(host);
        for (int i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(host, i) is not ListBoxItem { DataContext: FenceItem item }) continue;
            int index = _items.IndexOf(item);
            if (index >= 0) result.Add(index);
        }
        return result;
    }

    /// <summary>スクロールなどで一覧のレイアウトが変わったら、見えている分のサムネイルを読む。</summary>
    private void OnListingLayoutUpdated(object? sender, EventArgs e)
    {
        if (_iconLoad is { Busy: false }) QueueVisibleIcons();
    }

    private VirtualizingWrapPanel? FindItemsPanel()
    {
        if (_itemsPanel is { IsVisible: true } panel && IsDescendant(ItemsList, panel)) return _itemsPanel;
        _itemsPanel = Descendant<VirtualizingWrapPanel>(ItemsList);
        return _itemsPanel;
    }

    private static bool IsDescendant(DependencyObject ancestor, DependencyObject child)
    {
        for (var d = child; d != null; d = VisualTreeHelper.GetParent(d))
            if (ReferenceEquals(d, ancestor)) return true;
        return false;
    }

    private static T? Descendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (Descendant<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
