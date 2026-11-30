using Fako.Interop;

namespace Fako;

/// <summary>
/// tags.json 更新の結果から「ユーザーに伝えるか」「表示を読み直すか」を決める規則。
/// 純粋な判定だけを置き、実際の通知・再読込は <see cref="TagWriteCoordinator"/> が行う。
/// </summary>
internal static class TagWriteNotice
{
    /// <summary>
    /// ユーザーへ知らせるべき結果か。
    /// <see cref="TagsUpdateOutcome.Saved"/> / <see cref="TagsUpdateOutcome.Unchanged"/> は
    /// 期待どおりなので黙って終わる（操作のたびにバルーンを出さない）。
    /// </summary>
    internal static bool NeedsAttention(TagsUpdateOutcome outcome) =>
        outcome is TagsUpdateOutcome.Conflict or TagsUpdateOutcome.Failed;

    /// <summary>
    /// 失敗のときに出す文言。原因によって次にすべきことが違うので区別する。
    /// 通知手段が無いときはログに同じ文言を残す。
    /// </summary>
    internal static string Message(TagsUpdateOutcome outcome) => outcome switch
    {
        TagsUpdateOutcome.Conflict =>
            "タグを保存できませんでした（他のアプリが更新した可能性があります）。もう一度お試しください。",
        TagsUpdateOutcome.Failed =>
            "タグを保存できませんでした（tags.json を読み書きできません）。もう一度お試しください。",
        _ => "",
    };
}

/// <summary>
/// タグの付与・解除を UI スレッドの外で実行し、結果を UI スレッドへ返す。
/// <para>
/// tags.json の更新は一時ファイルへの書き込み・<c>Flush(true)</c>・置換の再試行（待機を含む）を
/// 行うため、UI イベントから同期に呼ぶとフェンスが固まる。ここでは必ず
/// <see cref="Task.Run(System.Action)"/> 側で書き込み、表示の更新だけを Dispatcher へ戻す。
/// </para>
/// <para>
/// 連打で同じ操作が二重に走らないよう、インスタンスごとに 1 件だけ実行する
/// （実行中に来た操作は捨てる）。フェンス 1 枚につき 1 個持たせる想定。
/// </para>
/// <para>
/// 失敗（<see cref="TagsUpdateOutcome.Conflict"/> / <see cref="TagsUpdateOutcome.Failed"/>）したときは、
/// 付与済みに見える UI を残さないよう必ず読み直し（既定は
/// <see cref="App.NotifyTagsChanged"/>）を行い、そのうえでユーザーへ通知する。
/// </para>
/// </summary>
internal sealed class TagWriteCoordinator
{
    private readonly Func<Func<TagsUpdateOutcome>, Task<TagsUpdateOutcome>> _execute;
    private readonly Action<Action> _post;
    private readonly Action _reload;
    private readonly Action<string> _notify;
    private readonly Action<string> _log;
    private int _busy;

    /// <param name="execute">書き込みを実行する（既定は <see cref="Task.Run(System.Action)"/>）。</param>
    /// <param name="post">UI スレッドへ処理を戻す（既定は Dispatcher）。</param>
    /// <param name="reload">失敗時に表示を読み直す（既定は <see cref="App.NotifyTagsChanged"/>）。</param>
    /// <param name="notify">ユーザーへの通知（既定はトレイのバルーン）。</param>
    /// <param name="log">ログ出力（既定は <see cref="Log.Info(string)"/>）。</param>
    internal TagWriteCoordinator(
        Func<Func<TagsUpdateOutcome>, Task<TagsUpdateOutcome>>? execute = null,
        Action<Action>? post = null,
        Action? reload = null,
        Action<string>? notify = null,
        Action<string>? log = null)
    {
        _execute = execute ?? (write => Task.Run(write));
        _post = post ?? DefaultPost;
        _reload = reload ?? (() => App.Current.NotifyTagsChanged());
        _notify = notify ?? (message => App.Current.ShowBalloon("Fako", message));
        _log = log ?? (message => Log.Info(message));
    }

    /// <summary>いま書き込みを実行中か（実行中なら次の操作は見送られる）。</summary>
    internal bool IsBusy => Volatile.Read(ref _busy) != 0;

    /// <summary>
    /// タグの書き換えを開始する。実行中なら何もせず false を返す。
    /// <paramref name="after"/> は結果が届いたあと UI スレッドで呼ばれる（Saved 以外でも呼ばれる）。
    /// </summary>
    internal bool TryWrite(Func<TagsUpdateOutcome> write, Action<TagsUpdateOutcome>? after = null)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return false;
        _ = RunAsync(write, after);
        return true;
    }

    private async Task RunAsync(Func<TagsUpdateOutcome> write, Action<TagsUpdateOutcome>? after)
    {
        TagsUpdateOutcome outcome;
        try
        {
            outcome = await _execute(write).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 例外は UI スレッドへ投げ返さない（イベントハンドラーの中だとアプリが落ちる）
            _log($"タグの更新で例外が発生しました: {ex.Message}");
            outcome = TagsUpdateOutcome.Failed;
        }
        finally
        {
            // ディスクへの書き込みは終わったので、次の操作を受け付ける
            Volatile.Write(ref _busy, 0);
        }

        try
        {
            _post(() =>
            {
                // Dispatcher へ遅延させた場合、ここの例外はアプリの外へ抜けてしまう。
                // タグ操作の失敗でアプリを巻き込まないよう、ここで受け止めてログに残す。
                try
                {
                    if (TagWriteNotice.NeedsAttention(outcome))
                    {
                        // 失敗したかもしれない変更を付与済みのまま見せない（キャッシュも捨てる）
                        _log($"tag write: {outcome} のため一覧を読み直します");
                        _reload();
                        _notify(TagWriteNotice.Message(outcome));
                    }
                    after?.Invoke(outcome);
                }
                catch (Exception ex)
                {
                    _log($"タグ更新の結果を UI へ反映できません: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            // post 自体が受け付けられなかった（Dispatcher 停止など）
            _log($"タグ更新の結果を UI へ渡せません: {ex.Message}");
        }
    }

    /// <summary>既定の UI スレッド復帰。UI スレッド外なら Dispatcher へ、上ならそのまま実行する。</summary>
    private static void DefaultPost(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }
        dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, action);
    }
}
