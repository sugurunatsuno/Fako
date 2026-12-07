using System.IO;
using System.Windows.Threading;
using Fako.Interop;
using Fako.Models;

namespace Fako;

public partial class FenceWindow
{
    private readonly object _watchGate = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private FileChangeBatch? _fileChanges;

    /// <summary>
    /// %APPDATA%\rustyfiles がまだ無いとき、作られたことを検知して監視を張り直すタイマー。
    /// 起動直後は Rustyfiles が一度もタグを付けていない（＝ディレクトリが無い）ことがあるため、
    /// 監視開始時に無いだけで「監視しない」と決めると、後から作られても拾えなくなる。
    /// </summary>
    private DispatcherTimer? _tagsDirRetry;

    /// <summary>ディレクトリの存在確認（背景スレッド）が走っているか。二重に始めない。</summary>
    private bool _tagsDirCheckBusy;

    /// <summary>Rustyfiles ディレクトリが無いまま再試行した回数（待ち時間を指数的に伸ばす）。</summary>
    private int _tagsDirRetryAttempts;

    /// <summary>
    /// 壊れた監視（<see cref="FileSystemWatcher.Error"/>）を張り直すときの待ち時間と上限。
    /// 監視は壊れると復帰しないため作り直すが、相手が回復していない間に即座に繰り返さないよう、
    /// 間隔を伸ばしながら有限回だけ試す（成功したら回数を戻す）。
    /// </summary>
    private readonly WatcherReconnect _watchReconnect = new();

    /// <summary>壊れた監視を張り直すためのタイマー（作成・変更は UI スレッドで行う）。</summary>
    private DispatcherTimer? _watchRetry;

    /// <summary>
    /// 監視を張り直す。既に張ってあるものは必ず捨ててから張り直す
    /// （表示モード・詳細列・タブが変わると監視対象も変わるため、呼び出し側は変更のたびに呼ぶ）。
    /// </summary>
    /// <returns>1 つ以上の監視を張れたか（壊れた監視の再試行が「成功したか」の判定に使う）。</returns>
    internal bool SetupWatchers()
    {
        DisposeWatchers();

        // 監視の要否は「タグフェンスか」「詳細表示でタグ列を出しているか」で決まる（純粋な規則）。
        // タグ列の可視性は Rustyfiles の settings.toml を読む（tags.json の書込と同じ Gate を取る）
        // ため、必要になるときだけ評価されるようデリゲートで渡す。タグフェンス・詳細表示以外では
        // 評価そのものを省き、UI スレッドが Gate を待つ場面を作らない。
        bool needsTags = WatcherPolicy.ShouldWatchTags(Config.Mode, Config.View, HasVisibleTagsColumn);

        if (needsTags && !Directory.Exists(RustyfilesBridge.RoamingDir))
        {
            // 監視対象のディレクトリがまだ無い。作られたら張り直す（数秒おきの存在確認だけ）
            ScheduleTagsDirRetry();
        }

        var directories = WatcherPolicy.Merge(WatchedDirectories(needsTags));
        if (directories.Count == 0) return false;

        bool apps = IsApps;
        var batch = new FileChangeBatch(TimeSpan.FromMilliseconds(300),
            action => Dispatcher.BeginInvoke(DispatcherPriority.Background, action),
            changes =>
            {
                if (apps)
                {
                    ShellApps.InvalidateCache();
                    ShellIcons.InvalidateApps();
                }
                else if (changes.Rescan)
                {
                    // 取りこぼした可能性があるので作り直す（タグの絞り込み監視でも同じ）。
                    RustyfilesBridge.InvalidateTagsCache();
                    ShellIcons.InvalidateAll();
                }
                else
                {
                    if (changes.Paths.Any(WatcherPolicy.IsTagsFile))
                        RustyfilesBridge.InvalidateTagsCache();
                    ShellIcons.Invalidate(changes.Paths);
                    // Rustyfiles ディレクトリをタグのためだけに見ているときは、tags.json 以外の変更
                    // （rustyfiles.log の追記、settings.toml、desktop-layout.json など）で作り直さない。
                    if (!WatcherPolicy.ShouldReload(changes.Paths, changes.Narrowed)) return;
                }
                Reload();
            });
        lock (_watchGate) _fileChanges = batch;

        bool armed = false;
        foreach (var (dir, tagsOnly) in directories)
        {
            if (dir.StartsWith(@"\\", StringComparison.Ordinal) || dir.StartsWith("//", StringComparison.Ordinal))
            {
                // UNC の監視開始は共有への問い合わせで待たされることがあるので UI スレッドでは行わない
                _ = Task.Run(() => WatchDirectory(dir, apps, tagsOnly, batch, reconcile: true));
                armed = true;   // 開始を試みた（張れなければ Error 経由で再試行に回る）
            }
            else
            {
                armed |= WatchDirectory(dir, apps, tagsOnly, batch, reconcile: false);
            }
        }

        // 張れたら再試行の回数を戻す（次に壊れたときは短い待ち時間から始める）
        if (armed) _watchReconnect.OnSuccess();
        return armed;
    }

    /// <summary>監視を張る。<paramref name="reconcile"/> が true なら開始直後に再照合を促す。</summary>
    /// <returns>監視を張れたか。</returns>
    private bool WatchDirectory(string dir, bool apps, bool tagsOnly, FileChangeBatch batch, bool reconcile)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(dir)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Attributes
                               | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = apps,
                // タグを見るためだけの監視は tags.json だけに絞る。
                // ここを絞らないと %APPDATA%\rustyfiles のログ追記やアイコン移動でフェンス全体を作り直すことになる。
                Filter = tagsOnly ? WatcherPolicy.TagsFileName : "*",
            };
            FileSystemEventHandler changed = (_, e) =>
            {
                // Filter はプラットフォームによって当たり方が違うので、ここでも同じ判定を通す。
                if (tagsOnly && !WatcherPolicy.IsTagsFile(e.FullPath)) return;
                batch.Signal(e.FullPath, narrowed: tagsOnly);
            };
            watcher.Created += changed;
            watcher.Changed += changed;
            watcher.Deleted += changed;
            watcher.Renamed += (_, e) =>
            {
                // tags.json が別名へ逃げた（＝タグが消えた）場合も拾えるよう、新旧どちらかで判定する。
                if (tagsOnly && !WatcherPolicy.IsTagsFile(e.FullPath) && !WatcherPolicy.IsTagsFile(e.OldFullPath))
                    return;
                batch.Signal(e.FullPath, e.OldFullPath, narrowed: tagsOnly);
            };
            // 壊れた監視は復帰しない。捨てて、少し待ってから張り直す
            var created = watcher;
            created.Error += (_, _) => OnWatcherError(created, batch, tagsOnly);
            created.EnableRaisingEvents = true;
            lock (_watchGate)
            {
                if (_fileChanges != batch) return false;
                _watchers.Add(created);
                watcher = null; // DisposeWatchers が所有する
            }
            // UNC の監視開始は列挙と並行。開始前の変更を取りこぼさないよう再照合する。
            if (reconcile) batch.Signal(rescan: true, narrowed: tagsOnly);
            return true;
        }
        catch (Exception)
        {
            // フォルダーが無い・アクセスできない場合も手動更新は可能。
            return false;
        }
        finally { watcher?.Dispose(); }
    }

    /// <summary>
    /// 監視が壊れた（<see cref="FileSystemWatcher.Error"/>）ときの後始末。壊れた監視は使えなくなるので
    /// 捨て、取りこぼした変更を作り直しで拾ったうえで、少し待って張り直す。
    /// これにより、ディレクトリが消えて作り直された場合でも監視が復帰する。
    /// <para>
    /// Error は任意のスレッドから来るので、破棄と張り直しは UI スレッドへ戻してから行う
    /// （監視のコールバックの中で <see cref="FileSystemWatcher.Dispose()"/> すると、
    /// 監視スレッドの終了待ちで自分自身を待つことがある）。
    /// </para>
    /// </summary>
    private void OnWatcherError(FileSystemWatcher watcher, FileChangeBatch batch, bool tagsOnly)
    {
        // 取りこぼした変更は作り直しで拾う（読み直しの要求は先に投げておく）
        batch.Signal(rescan: true, narrowed: tagsOnly);

        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                lock (_watchGate)
                {
                    // 既に張り直されていれば（別のバッチに替わっていれば）何もしない
                    if (_fileChanges != batch) return;
                    _watchers.Remove(watcher);
                }
                try { watcher.Dispose(); }
                catch (Exception) { /* 壊れた監視の破棄は失敗しても無視してよい */ }
                ScheduleWatcherReconnect();
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // フェンスを閉じている最中（Dispatcher 停止・監視の破棄と競合）。復帰は不要
            try { watcher.Dispose(); }
            catch (Exception) { /* 破棄できなくてもフェンスは閉じている */ }
        }
    }

    private void DisposeWatchers()
    {
        FileSystemWatcher[] watchers;
        lock (_watchGate)
        {
            _fileChanges?.Dispose();
            _fileChanges = null;
            watchers = _watchers.ToArray();
            _watchers.Clear();
        }
        foreach (var watcher in watchers) watcher.Dispose();
        StopTagsDirRetry();
        StopWatchRetry();
    }

    /// <summary>詳細表示でタグ列を表示しているか（監視の要否に関わるので 1 か所で判定する）。</summary>
    private bool HasVisibleTagsColumn() =>
        EffectiveDetailColumns().Any(c => c.Id == DetailColumnId.Tags && c.Visible);

    /// <summary>
    /// %APPDATA%\rustyfiles が作られるのを待つ。存在確認は最初は数秒おきだが、見つからないままなら
    /// 間隔を伸ばして（最大 5 分）常駐時の無駄な起こし続けを減らす。見つかったら
    /// <see cref="SetupWatchers"/> を呼び直して実際の監視を張る。
    /// </summary>
    private void ScheduleTagsDirRetry()
    {
        if (_tagsDirRetry is null)
        {
            var timer = new DispatcherTimer();
            timer.Tick += OnTagsDirRetryTick;
            _tagsDirRetry = timer;
        }

        // 5 秒 → 10 秒 → 20 秒 → 40 秒 → 60 秒（上限）。Rustyfiles を使わない環境で
        // フェンスごとに 5 秒おきのタイマーが永久に動き続けるのを避ける。
        int doublings = Math.Min(_tagsDirRetryAttempts, 4);
        long ticks = Math.Min(TagsDirRetryMax.Ticks, TagsDirRetryInitial.Ticks << doublings);
        _tagsDirRetry.Interval = TimeSpan.FromTicks(ticks);
        if (!_tagsDirRetry.IsEnabled) _tagsDirRetry.Start();
    }

    private static readonly TimeSpan TagsDirRetryInitial = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TagsDirRetryMax = TimeSpan.FromSeconds(60);

    private void StopTagsDirRetry()
    {
        if (_tagsDirRetry is { IsEnabled: true }) _tagsDirRetry.Stop();
    }

    private async void OnTagsDirRetryTick(object? sender, EventArgs e)
    {
        if (_listingClosed)
        {
            StopTagsDirRetry();
            return;
        }
        if (_tagsDirCheckBusy) return;

        // 存在確認は UI スレッドで行わない（共有やドライブが応答しないとフェンスが固まる）。
        // 背景スレッドで 1 回だけ確認し、結果の反映だけ UI スレッドへ戻す。
        _tagsDirCheckBusy = true;
        bool exists;
        try
        {
            exists = await Task.Run(() => Directory.Exists(RustyfilesBridge.RoamingDir)).ConfigureAwait(true);
        }
        finally
        {
            _tagsDirCheckBusy = false;
        }
        if (_listingClosed) return;
        if (!exists)
        {
            // まだ無い。次の確認までの間隔を伸ばす（Tick 中に Interval を変えても
            // 反映されない場合があるため、いったん止めて張り直す）。
            _tagsDirRetryAttempts++;
            StopTagsDirRetry();
            ScheduleTagsDirRetry();
            return;
        }

        _tagsDirRetryAttempts = 0;
        // SetupWatchers がタイマーを止めて、今度はディレクトリ自体を監視する
        SetupWatchers();
        RustyfilesBridge.InvalidateTagsCache();
        Reload();
    }

    /// <summary>
    /// 壊れた監視を、<see cref="WatcherReconnect"/> が決めた間隔で張り直す。
    /// 上限に達したら諦めてログに残す（次に設定が変わったときの <see cref="SetupWatchers"/> で復帰する）。
    /// UI スレッドから呼ぶこと（<see cref="DispatcherTimer"/> を作るため）。
    /// </summary>
    private void ScheduleWatcherReconnect()
    {
        if (_listingClosed) return;
        if (!_watchReconnect.TryNext(out var delay))
        {
            Log.Info(
                $"ファイル監視を復帰できませんでした（再試行 {_watchReconnect.MaxAttempts} 回で中止）。" +
                "設定を変えるかフェンスを開き直すと張り直します");
            return;
        }

        if (_watchRetry is null)
        {
            var timer = new DispatcherTimer();
            timer.Tick += OnWatchRetryTick;
            _watchRetry = timer;
        }
        _watchRetry.Interval = delay;
        if (_watchRetry.IsEnabled) _watchRetry.Stop();
        _watchRetry.Start();
    }

    private void StopWatchRetry()
    {
        if (_watchRetry is { IsEnabled: true }) _watchRetry.Stop();
    }

    private void OnWatchRetryTick(object? sender, EventArgs e)
    {
        StopWatchRetry();
        if (_listingClosed) return;

        // 張り直せたら成功（SetupWatchers が回数を戻す）。駄目なら次の間隔で再試行する
        if (SetupWatchers()) return;
        ScheduleWatcherReconnect();
    }
}
