using System.Windows.Threading;

namespace Fako.Interop;

/// <summary>
/// シェル（COM）を触る処理専用の STA スレッド。UI スレッドを止めず、
/// 画像取得などの重い処理を少数のスレッドに直列化する。
/// 1 本だとアプリ一覧のような長い処理が他のフェンスの表示を待たせるため、複数本を回して使う。
/// </summary>
internal static class ShellListingWorker
{
    private static readonly Dispatcher[] Workers = StartWorkers();
    private static int _next;

    /// <summary>同時に動くシェル用スレッドの数。</summary>
    internal static int WorkerCount => Workers.Length;

    private static Dispatcher[] StartWorkers()
    {
        // シェルの拡張（サムネイル取得など）を同時に呼びすぎない範囲で並列化する。
        int count = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        var workers = new Dispatcher[count];
        for (int i = 0; i < count; i++)
        {
            Dispatcher? dispatcher = null;
            using var ready = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = $"Fako shell listing {i + 1}",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();
            workers[i] = dispatcher!;
        }
        return workers;
    }

    /// <summary>ワーカー スレッドで <paramref name="work"/> を実行する。</summary>
    public static Task<T> InvokeAsync<T>(Func<T> work, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<T>(cancellationToken);
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = Workers[(int)((uint)Interlocked.Increment(ref _next) % Workers.Length)];
        dispatcher.InvokeAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return;
            }
            try
            {
                tcs.TrySetResult(work());
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }, DispatcherPriority.Background);
        return tcs.Task;
    }
}
