namespace Fako;

/// <summary>
/// 壊れたファイル監視（<see cref="System.IO.FileSystemWatcher.Error"/>）を張り直すときの
/// 「待ち時間」と「上限」を決める純粋な規則。
/// <para>
/// 監視は一度壊れると復帰しない（同じインスタンスは通知を再開しない）ため、作り直す必要がある。
/// ただし相手（ディレクトリが消えて作り直されている等）が回復していない間に即座に張り直すと、
/// 失敗と再試行を高速に繰り返して UI スレッドを空回りさせる。そこで待ち時間を倍々に伸ばし、
/// 上限に達したら諦める（次に設定が変わったとき＝<see cref="FenceWindow.SetupWatchers"/> で
/// 改めて張り直される）。
/// </para>
/// <para>
/// 成功したら <see cref="OnSuccess"/> で回数を戻す（一度復帰した後の 1 回目の失敗は、また
/// 短い待ち時間から始めたいため）。
/// </para>
/// </summary>
internal sealed class WatcherReconnect
{
    private readonly object _gate = new();
    private readonly int _maxAttempts;
    private readonly TimeSpan _firstDelay;
    private readonly TimeSpan _maxDelay;
    private int _attempts;

    /// <param name="maxAttempts">連続して失敗したときに諦めるまでの回数（1 以上）。</param>
    /// <param name="firstDelay">1 回目の待ち時間（省略時 1 秒）。</param>
    /// <param name="maxDelay">待ち時間の上限（省略時 30 秒）。</param>
    internal WatcherReconnect(int maxAttempts = 5, TimeSpan? firstDelay = null, TimeSpan? maxDelay = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        _maxAttempts = maxAttempts;
        _firstDelay = firstDelay ?? TimeSpan.FromSeconds(1);
        _maxDelay = maxDelay ?? TimeSpan.FromSeconds(30);
        if (_firstDelay <= TimeSpan.Zero) _firstDelay = TimeSpan.FromMilliseconds(1);
        if (_maxDelay < _firstDelay) _maxDelay = _firstDelay;
    }

    /// <summary>連続して失敗した回数（成功すると 0 に戻る）。</summary>
    internal int Attempts
    {
        get { lock (_gate) return _attempts; }
    }

    /// <summary>諦めるまでの回数。</summary>
    internal int MaxAttempts => _maxAttempts;

    /// <summary>
    /// 次の再試行までの待ち時間を得る（呼ぶたびに試行回数が 1 増える）。
    /// 上限に達していたら false を返し、待ち時間は <see cref="TimeSpan.Zero"/> になる。
    /// </summary>
    internal bool TryNext(out TimeSpan delay)
    {
        lock (_gate)
        {
            if (_attempts >= _maxAttempts)
            {
                delay = TimeSpan.Zero;
                return false;
            }
            delay = DelayFor(_attempts);
            _attempts++;
            return true;
        }
    }

    /// <summary>監視を張り直せた。連続失敗の回数を戻す。</summary>
    internal void OnSuccess()
    {
        lock (_gate) _attempts = 0;
    }

    /// <summary>
    /// <paramref name="attempt"/> 回目（0 始まり）の待ち時間。倍々に伸ばして上限で止める
    /// （オーバーフローしないよう long ではなく上限で打ち切る）。
    /// </summary>
    private TimeSpan DelayFor(int attempt)
    {
        double ms = _firstDelay.TotalMilliseconds;
        for (int i = 0; i < attempt; i++)
        {
            ms *= 2;
            if (ms >= _maxDelay.TotalMilliseconds) return _maxDelay;
        }
        return ms >= _maxDelay.TotalMilliseconds ? _maxDelay : TimeSpan.FromMilliseconds(ms);
    }
}
