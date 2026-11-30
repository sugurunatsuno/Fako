using Fako.Models;
using Xunit;

namespace Fako.Tests;

public class FileChangeBatchTests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);

    [Fact]
    public void Burst_PostsOnlyOnceAndIncludesBothNamesOfRename()
    {
        var clock = new ManualClock();
        var ui = new Queue<Action>();
        var results = new List<FileChangeBatch.Changes>();
        using var batch = new FileChangeBatch(Quiet, ui.Enqueue, results.Add, clock: clock);
        Parallel.For(0, 10000, i => batch.Signal($"file{i % 100}"));
        batch.Signal("NEW", "OLD");
        batch.Signal("new");
        Assert.Empty(ui);
        clock.Advance(Quiet);
        Assert.Single(ui);
        Parallel.For(0, 10000, i => batch.Signal($"file{i % 100}")); // UI がまだ処理していない
        clock.Advance(Quiet);
        Assert.Single(ui);
        ui.Dequeue()();
        var changes = Assert.Single(results);
        Assert.False(changes.Rescan);
        Assert.Equal(102, changes.Paths.Length);
        Assert.Contains("OLD", changes.Paths);
        Assert.Contains("NEW", changes.Paths);
    }

    [Fact]
    public void ChangeWhileUiCallbackIsQueued_WaitsForQuietAndIsNotLost()
    {
        var clock = new ManualClock();
        var ui = new Queue<Action>();
        var results = new List<FileChangeBatch.Changes>();
        using var batch = new FileChangeBatch(Quiet, ui.Enqueue, results.Add, clock: clock);
        batch.Signal("first");
        clock.Advance(Quiet);
        batch.Signal("second");
        ui.Dequeue()();
        Assert.Empty(ui);
        Assert.Empty(results);
        clock.Advance(Quiet);
        ui.Dequeue()();
        Assert.Equal(2, Assert.Single(results).Paths.Length);
        batch.Signal("third");
        clock.Advance(Quiet);
        ui.Dequeue()();
        Assert.Equal("third", Assert.Single(results[1].Paths));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WatcherErrorOrPathLimit_DropsPathsAndRequestsFullRescan(bool error)
    {
        var clock = new ManualClock();
        var ui = new Queue<Action>();
        var results = new List<FileChangeBatch.Changes>();
        using var batch = new FileChangeBatch(Quiet, ui.Enqueue, results.Add, pathLimit: 2, clock: clock);
        batch.Signal("a", "b");
        if (error) batch.Signal(rescan: true);
        else batch.Signal("c");
        batch.Signal("d");
        clock.Advance(Quiet);
        ui.Dequeue()();
        var changes = Assert.Single(results);
        Assert.True(changes.Rescan);
        Assert.Empty(changes.Paths);
    }

    [Fact]
    public void Dispose_DiscardsQueuedCallbackAndLateWatcherEvents()
    {
        var clock = new ManualClock();
        var ui = new Queue<Action>();
        var results = new List<FileChangeBatch.Changes>();
        using var batch = new FileChangeBatch(Quiet, ui.Enqueue, results.Add, clock: clock);
        batch.Signal();
        clock.Advance(Quiet);
        batch.Dispose();
        batch.Signal("late");
        ui.Dequeue()();
        clock.Advance(Quiet);
        Assert.Empty(results);
        Assert.Empty(ui);
    }

    [Fact]
    public void NarrowedSignals_AreReportedAsNarrowed()
    {
        var clock = new ManualClock();
        var ui = new Queue<Action>();
        var results = new List<FileChangeBatch.Changes>();
        using var batch = new FileChangeBatch(Quiet, ui.Enqueue, results.Add, clock: clock);
        batch.Signal("tags.json", narrowed: true);
        clock.Advance(Quiet);
        ui.Dequeue()();
        var changes = Assert.Single(results);
        Assert.True(changes.Narrowed);
        Assert.Equal("tags.json", Assert.Single(changes.Paths));
    }

    [Fact]
    public void OneWideSignal_MakesTheWholeBatchWide()
    {
        // 通常のディレクトリ監視が 1 件でも混ざれば、そのバッチは「狭い監視だけ」ではない
        var clock = new ManualClock();
        var ui = new Queue<Action>();
        var results = new List<FileChangeBatch.Changes>();
        using var batch = new FileChangeBatch(Quiet, ui.Enqueue, results.Add, clock: clock);
        batch.Signal("tags.json", narrowed: true);
        batch.Signal("a.txt");
        clock.Advance(Quiet);
        ui.Dequeue()();
        Assert.False(Assert.Single(results).Narrowed);
    }

    [Fact]
    public void NarrowedFlag_DoesNotLeakIntoTheNextBatch()
    {
        var clock = new ManualClock();
        var ui = new Queue<Action>();
        var results = new List<FileChangeBatch.Changes>();
        using var batch = new FileChangeBatch(Quiet, ui.Enqueue, results.Add, clock: clock);
        batch.Signal("tags.json", narrowed: true);
        clock.Advance(Quiet);
        ui.Dequeue()();
        batch.Signal("a.txt");
        clock.Advance(Quiet);
        ui.Dequeue()();
        batch.Signal("tags.json", narrowed: true);
        clock.Advance(Quiet);
        ui.Dequeue()();

        Assert.True(results[0].Narrowed);
        Assert.False(results[1].Narrowed);
        Assert.True(results[2].Narrowed);
    }

    // 監視側の時間と UI 側のキューを別々に進め、実時間や Dispatcher に依存せず競合を再現。
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        private ManualTimer? _timer;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timer = new ManualTimer(this, callback, state);
            _timer.Change(dueTime, period);
            return _timer;
        }
        public void Advance(TimeSpan duration)
        {
            _ticks += duration.Ticks;
            _timer?.FireDue();
        }

        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            private long _due = long.MaxValue;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                _due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock._ticks + dueTime.Ticks;
                return true;
            }
            public void FireDue()
            {
                if (clock._ticks < _due) return;
                _due = long.MaxValue;
                callback(state);
            }
            public void Dispose() => _due = long.MaxValue;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
