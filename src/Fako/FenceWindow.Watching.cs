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

    internal void SetupWatchers()
    {
        DisposeWatchers();
        var directories = WatcherPolicy.Merge(WatchedDirectories());
        if (directories.Count == 0) return;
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
        foreach (var (dir, tagsOnly) in directories)
        {
            if (dir.StartsWith(@"\\", StringComparison.Ordinal) || dir.StartsWith("//", StringComparison.Ordinal))
                _ = Task.Run(() => WatchDirectory(dir, apps, tagsOnly, batch, reconcile: true));
            else
                WatchDirectory(dir, apps, tagsOnly, batch, reconcile: false);
        }
    }

    private void WatchDirectory(string dir, bool apps, bool tagsOnly, FileChangeBatch batch, bool reconcile)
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
            watcher.Error += (_, _) => batch.Signal(rescan: true, narrowed: tagsOnly);
            watcher.EnableRaisingEvents = true;
            lock (_watchGate)
            {
                if (_fileChanges != batch) return;
                _watchers.Add(watcher);
                watcher = null; // DisposeWatchers が所有する
            }
            // UNC の監視開始は列挙と並行。開始前の変更を取りこぼさないよう再照合する。
            if (reconcile) batch.Signal(rescan: true, narrowed: tagsOnly);
        }
        catch (Exception)
        {
            // フォルダーが無い・アクセスできない場合も手動更新は可能。
        }
        finally { watcher?.Dispose(); }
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
    }
}
