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
        var directories = WatchedDirectories().Distinct(PathComparer).ToArray();
        if (directories.Length == 0) return;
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
                    RustyfilesBridge.InvalidateTagsCache();
                    ShellIcons.InvalidateAll();
                }
                else
                {
                    if (changes.Paths.Any(p => p.EndsWith("tags.json", StringComparison.OrdinalIgnoreCase)))
                        RustyfilesBridge.InvalidateTagsCache();
                    ShellIcons.Invalidate(changes.Paths);
                }
                Reload();
            });
        lock (_watchGate) _fileChanges = batch;
        foreach (var dir in directories)
        {
            if (dir.StartsWith(@"\\", StringComparison.Ordinal) || dir.StartsWith("//", StringComparison.Ordinal))
                _ = Task.Run(() => WatchDirectory(dir, apps, batch, reconcile: true));
            else
                WatchDirectory(dir, apps, batch, reconcile: false);
        }
    }

    private void WatchDirectory(string dir, bool apps, FileChangeBatch batch, bool reconcile)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(dir)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Attributes
                               | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = apps,
            };
            FileSystemEventHandler changed = (_, e) => batch.Signal(e.FullPath);
            watcher.Created += changed;
            watcher.Changed += changed;
            watcher.Deleted += changed;
            watcher.Renamed += (_, e) => batch.Signal(e.FullPath, e.OldFullPath);
            watcher.Error += (_, _) => batch.Signal(rescan: true);
            watcher.EnableRaisingEvents = true;
            lock (_watchGate)
            {
                if (_fileChanges != batch) return;
                _watchers.Add(watcher);
                watcher = null; // DisposeWatchers が所有する
            }
            // UNC の監視開始は列挙と並行。開始前の変更を取りこぼさないよう再照合する。
            if (reconcile) batch.Signal(rescan: true);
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
