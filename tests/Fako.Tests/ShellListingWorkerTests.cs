using Fako.Interop;
using Xunit;

namespace Fako.Tests;

public sealed class ShellListingWorkerTests
{
    [Fact]
    public async Task Runs_work_on_a_separate_sta_thread()
    {
        var caller = Environment.CurrentManagedThreadId;

        var (threadId, apartment) = await ShellListingWorker.InvokeAsync(
            () => (Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState()),
            CancellationToken.None);

        Assert.NotEqual(caller, threadId);
        Assert.Equal(ApartmentState.STA, apartment);
    }

    [Fact]
    public async Task Runs_concurrent_work_on_a_bounded_number_of_threads()
    {
        int running = 0, maxRunning = 0;
        var jobs = Enumerable.Range(0, 12).Select(_ => ShellListingWorker.InvokeAsync(() =>
        {
            int now = Interlocked.Increment(ref running);
            maxRunning = Math.Max(maxRunning, now);
            Thread.Sleep(20);
            Interlocked.Decrement(ref running);
            return 0;
        }, CancellationToken.None));

        await Task.WhenAll(jobs);

        Assert.InRange(maxRunning, 1, ShellListingWorker.WorkerCount);
    }

    [Fact]
    public async Task Does_not_run_work_that_was_already_cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool ran = false;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ShellListingWorker.InvokeAsync(() => { ran = true; return 1; }, cts.Token));

        Assert.False(ran);
    }

    [Fact]
    public async Task Skips_work_cancelled_before_it_starts()
    {
        using var cts = new CancellationTokenSource();
        using var started = new CountdownEvent(ShellListingWorker.WorkerCount);
        using var release = new ManualResetEventSlim();
        bool ran = false;

        // すべてのワーカーを塞いでから対象ジョブを積む。1 本だけ塞ぐと、別の空きワーカーで
        // 対象ジョブが走ってしまい、キャンセル前に完了することがある（ラウンドロビン配分）。
        var blockers = Enumerable.Range(0, ShellListingWorker.WorkerCount)
            .Select(_ => ShellListingWorker.InvokeAsync(() =>
            {
                started.Signal();
                release.Wait();
                return 0;
            }, CancellationToken.None))
            .ToArray();

        bool allStarted = started.Wait(TimeSpan.FromSeconds(10));
        try
        {
            Assert.True(allStarted, "すべてのワーカーを塞げませんでした");

            var queued = ShellListingWorker.InvokeAsync(() => { ran = true; return 1; }, cts.Token);
            cts.Cancel();
            release.Set();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAll(blockers);
        Assert.False(ran);
    }

    [Fact]
    public async Task Map_returns_results_in_input_order()
    {
        var input = Enumerable.Range(0, 50).ToArray();

        var result = await ShellListingWorker.MapAsync(input, i => i * 2, CancellationToken.None);

        Assert.Equal(input.Select(i => i * 2), result);
    }

    [Fact]
    public async Task Map_returns_empty_for_empty_input()
    {
        var result = await ShellListingWorker.MapAsync(Array.Empty<int>(), i => i, CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task Map_runs_on_a_worker_thread()
    {
        var caller = Environment.CurrentManagedThreadId;

        var threads = await ShellListingWorker.MapAsync(
            Enumerable.Range(0, 8).ToArray(),
            _ => Environment.CurrentManagedThreadId,
            CancellationToken.None);

        Assert.All(threads, id => Assert.NotEqual(caller, id));
    }

    [Fact]
    public async Task Map_honors_a_cancelled_token()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ShellListingWorker.MapAsync(new[] { 1, 2, 3 }, i => i, cts.Token));
    }
}
