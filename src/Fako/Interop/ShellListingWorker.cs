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

    /// <summary>
    /// 件数の多いシェル問い合わせを複数のワーカーへ分けて並列に実行し、元の順序で結果を返す。
    /// ワーカー 1 本で 1 件ずつ処理すると、件数 × 10〜20ms がそのまま待ち時間になる。
    /// </summary>
    public static async Task<TResult[]> MapAsync<TSource, TResult>(
        IReadOnlyList<TSource> items, Func<TSource, TResult> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(work);
        if (cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(cancellationToken);
        if (items.Count == 0) return [];

        int workers = Math.Min(WorkerCount, items.Count);
        if (workers <= 1)
            return await InvokeAsync(() => MapChunk(items, 0, items.Count, work), cancellationToken)
                .ConfigureAwait(false);

        // 件数をワーカー数で割り、連続した範囲ずつ担当させる。結果は範囲の順に連結すれば元の順序になる。
        int perChunk = (items.Count + workers - 1) / workers;
        var tasks = new List<Task<TResult[]>>(workers);
        for (int start = 0; start < items.Count; start += perChunk)
        {
            int from = start;
            int to = Math.Min(items.Count, start + perChunk);
            tasks.Add(InvokeAsync(() => MapChunk(items, from, to, work), cancellationToken));
        }

        var chunks = await Task.WhenAll(tasks).ConfigureAwait(false);
        var result = new TResult[items.Count];
        int offset = 0;
        foreach (var chunk in chunks)
        {
            chunk.CopyTo(result, offset);
            offset += chunk.Length;
        }
        return result;
    }

    private static TResult[] MapChunk<TSource, TResult>(
        IReadOnlyList<TSource> items, int from, int to, Func<TSource, TResult> work)
    {
        var result = new TResult[to - from];
        for (int i = from; i < to; i++)
            result[i - from] = work(items[i]);
        return result;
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
