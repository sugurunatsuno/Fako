namespace Fako.Models;

/// <summary>監視イベントを UI に渡す前にまとめる。タイマーまたは UI 通知は常に一つだけ。</summary>
internal sealed class FileChangeBatch : IDisposable
{
    internal sealed record Changes(bool Rescan, string[] Paths);

    private readonly object _gate = new();
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly TimeSpan _quiet;
    private readonly Action<Action> _post;
    private readonly Action<Changes> _apply;
    private readonly int _pathLimit;
    private long _latest;
    private bool _pending, _rescan, _disposed;

    public FileChangeBatch(TimeSpan quiet, Action<Action> post, Action<Changes> apply,
        int pathLimit = 4096, TimeProvider? clock = null)
    {
        _quiet = quiet;
        _post = post;
        _apply = apply;
        _pathLimit = pathLimit;
        _clock = clock ?? TimeProvider.System;
        _timer = _clock.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    // path のない Signal は振り分け用（変更があったことだけを記録）。
    public void Signal(string? path = null, string? oldPath = null, bool rescan = false)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (!_rescan)
            {
                if (path != null) _paths.Add(path);
                if (oldPath != null) _paths.Add(oldPath);
                if (rescan || _paths.Count > _pathLimit)
                {
                    _paths.Clear();
                    _rescan = true;
                }
            }
            _latest = _clock.GetTimestamp();
            if (_pending) return;
            _pending = true;
            _timer.Change(_quiet, Timeout.InfiniteTimeSpan);
        }
    }

    // ロック中に呼ぶ。静止するまで UI スレッドを起こさない。
    private bool WaitForQuiet()
    {
        var remaining = _quiet - _clock.GetElapsedTime(_latest);
        if (remaining <= TimeSpan.Zero) return false;
        _timer.Change(remaining < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : remaining,
            Timeout.InfiniteTimeSpan);
        return true;
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            if (_disposed || WaitForQuiet()) return;
        }
        _post(Drain);
    }

    // UI で実行。Dispose も UI 側なので、古いタブ・閉じたウィンドウには適用されない。
    private void Drain()
    {
        Changes changes;
        lock (_gate)
        {
            if (_disposed || WaitForQuiet()) return;
            changes = new(_rescan, _paths.ToArray());
            _paths.Clear();
            _rescan = _pending = false;
        }
        _apply(changes);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _paths.Clear();
            _timer.Dispose();
        }
    }
}
