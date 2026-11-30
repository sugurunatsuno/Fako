using Fako;
using Fako.Interop;
using Xunit;

namespace Fako.Tests;

/// <summary>
/// タグ書き込みの非同期化（<see cref="TagWriteCoordinator"/>）のテスト。
/// <para>
/// tags.json の更新は一時ファイル・<c>Flush(true)</c>・置換の再試行を伴うため UI スレッドから
/// 切り離す。ここでは実行・UI 復帰・通知・再読込をすべて差し替え、UI スレッドに依存せずに
/// 「保存できた／変更なし／競合／失敗」で通知と再読込が変わることを確かめる。
/// </para>
/// </summary>
public sealed class TagWriteCoordinatorTests
{
    private sealed class Recorder
    {
        public List<string> Notifications { get; } = new();
        public List<string> Logs { get; } = new();
        public List<TagsUpdateOutcome> Completed { get; } = new();
        public int Reloads { get; set; }
    }

    /// <summary>同期的に書き込みを実行するコーディネーター（結果の分岐だけを見る）。</summary>
    private static TagWriteCoordinator Create(Recorder recorder) =>
        new(execute: write => Task.FromResult(write()),
            post: action => action(),
            reload: () => recorder.Reloads++,
            notify: message => recorder.Notifications.Add(message),
            log: message => recorder.Logs.Add(message));

    [Fact]
    public void Saved_RefreshesWithoutNotifying()
    {
        var recorder = new Recorder();
        var coordinator = Create(recorder);

        Assert.True(coordinator.TryWrite(() => TagsUpdateOutcome.Saved, recorder.Completed.Add));

        Assert.Empty(recorder.Notifications);
        Assert.Equal(0, recorder.Reloads);
        Assert.Equal(new[] { TagsUpdateOutcome.Saved }, recorder.Completed);
        Assert.False(coordinator.IsBusy);
    }

    [Fact]
    public void Unchanged_IsSilent()
    {
        var recorder = new Recorder();
        var coordinator = Create(recorder);

        Assert.True(coordinator.TryWrite(() => TagsUpdateOutcome.Unchanged, recorder.Completed.Add));

        // 変更が無かっただけなので通知も再読込もしない（操作のたびにバルーンを出さない）
        Assert.Empty(recorder.Notifications);
        Assert.Equal(0, recorder.Reloads);
        Assert.Equal(new[] { TagsUpdateOutcome.Unchanged }, recorder.Completed);
    }

    [Fact]
    public void Conflict_NotifiesAndReloadsBecauseTheUiMayShowUnsavedState()
    {
        var recorder = new Recorder();
        var coordinator = Create(recorder);

        Assert.True(coordinator.TryWrite(() => TagsUpdateOutcome.Conflict, recorder.Completed.Add));

        var message = Assert.Single(recorder.Notifications);
        Assert.Contains("他のアプリ", message, StringComparison.Ordinal);
        Assert.Contains("もう一度", message, StringComparison.Ordinal);
        // 付与済みに見える UI を残さないため読み直す
        Assert.Equal(1, recorder.Reloads);
        Assert.Equal(new[] { TagsUpdateOutcome.Conflict }, recorder.Completed);
        Assert.NotEmpty(recorder.Logs);
    }

    [Fact]
    public void Failed_NotifiesDifferentlyAndReloads()
    {
        var recorder = new Recorder();
        var coordinator = Create(recorder);

        Assert.True(coordinator.TryWrite(() => TagsUpdateOutcome.Failed, recorder.Completed.Add));

        var message = Assert.Single(recorder.Notifications);
        Assert.Contains("tags.json", message, StringComparison.Ordinal);
        Assert.Equal(1, recorder.Reloads);
        Assert.Equal(new[] { TagsUpdateOutcome.Failed }, recorder.Completed);
    }

    [Fact]
    public void ExceptionInWrite_IsTreatedAsFailedAndDoesNotEscape()
    {
        var recorder = new Recorder();
        var coordinator = new TagWriteCoordinator(
            execute: _ => throw new InvalidOperationException("boom"),
            post: action => action(),
            reload: () => recorder.Reloads++,
            notify: message => recorder.Notifications.Add(message),
            log: message => recorder.Logs.Add(message));

        Assert.True(coordinator.TryWrite(() => TagsUpdateOutcome.Saved, recorder.Completed.Add));

        Assert.Single(recorder.Notifications);
        Assert.Equal(1, recorder.Reloads);
        Assert.Equal(new[] { TagsUpdateOutcome.Failed }, recorder.Completed);
        Assert.Contains(recorder.Logs, log => log.Contains("boom", StringComparison.Ordinal));
    }

    [Fact]
    public void TryWrite_WhileRunning_IsDroppedInsteadOfQueueingASecondWrite()
    {
        var recorder = new Recorder();
        var pending = new TaskCompletionSource<TagsUpdateOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var completed = new ManualResetEventSlim(false);

        var coordinator = new TagWriteCoordinator(
            execute: _ => pending.Task,
            post: action => action(),
            reload: () => recorder.Reloads++,
            notify: message => recorder.Notifications.Add(message),
            log: message => recorder.Logs.Add(message));

        Assert.True(coordinator.TryWrite(() => TagsUpdateOutcome.Saved, _ => completed.Set()));
        Assert.True(coordinator.IsBusy);

        // 連打しても 2 件目は走らない（同じ操作が二重に書かれない）
        Assert.False(coordinator.TryWrite(() => TagsUpdateOutcome.Saved, _ => completed.Set()));

        pending.SetResult(TagsUpdateOutcome.Saved);
        Assert.True(completed.Wait(TimeSpan.FromSeconds(10)));

        // 完了後は次の操作を受け付ける
        Assert.False(coordinator.IsBusy);
        Assert.True(coordinator.TryWrite(() => TagsUpdateOutcome.Saved, _ => completed.Set()));
        Assert.True(completed.Wait(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void DefaultExecute_RunsTheWriteOffTheCallingThread()
    {
        var recorder = new Recorder();
        int caller = Environment.CurrentManagedThreadId;
        int worker = -1;
        using var completed = new ManualResetEventSlim(false);

        // execute を渡さない＝Task.Run（UI スレッドを止めない既定の経路）
        var coordinator = new TagWriteCoordinator(
            post: action => action(),
            reload: () => recorder.Reloads++,
            notify: message => recorder.Notifications.Add(message),
            log: message => recorder.Logs.Add(message));

        Assert.True(coordinator.TryWrite(
            () =>
            {
                worker = Environment.CurrentManagedThreadId;
                return TagsUpdateOutcome.Saved;
            },
            _ => completed.Set()));

        Assert.True(completed.Wait(TimeSpan.FromSeconds(10)));
        Assert.NotEqual(caller, worker);
    }

    [Fact]
    public void ExceptionInAfterCallbackOnTheUiThreadIsContained()
    {
        var recorder = new Recorder();
        Action? deferred = null;

        // Dispatcher へ遅延させた場合（既定の post）を模す
        var coordinator = new TagWriteCoordinator(
            execute: write => Task.FromResult(write()),
            post: action => deferred = action,
            reload: () => recorder.Reloads++,
            notify: message => recorder.Notifications.Add(message),
            log: message => recorder.Logs.Add(message));

        Assert.True(coordinator.TryWrite(
            () => TagsUpdateOutcome.Saved,
            _ => throw new InvalidOperationException("ui boom")));
        Assert.NotNull(deferred);

        // ここで例外が投げ返されると、Dispatcher 経由でアプリが落ちる
        Assert.Null(Record.Exception(() => deferred!()));
        Assert.Contains(recorder.Logs, log => log.Contains("ui boom", StringComparison.Ordinal));

        // 壊れた後も次の操作は受け付ける
        Assert.False(coordinator.IsBusy);
        Assert.True(coordinator.TryWrite(() => TagsUpdateOutcome.Saved, recorder.Completed.Add));
    }

    // ------------------------------------------------------------------
    // 通知の要否（純粋な規則）
    // ------------------------------------------------------------------

    [Theory]
    [InlineData((int)TagsUpdateOutcome.Saved, false)]
    [InlineData((int)TagsUpdateOutcome.Unchanged, false)]
    [InlineData((int)TagsUpdateOutcome.Conflict, true)]
    [InlineData((int)TagsUpdateOutcome.Failed, true)]
    public void NeedsAttention_OnlyForConflictAndFailed(int outcome, bool expected) =>
        Assert.Equal(expected, TagWriteNotice.NeedsAttention((TagsUpdateOutcome)outcome));

    [Fact]
    public void Message_ExplainsEachFailure()
    {
        Assert.Contains("他のアプリ", TagWriteNotice.Message(TagsUpdateOutcome.Conflict), StringComparison.Ordinal);
        Assert.Contains("tags.json", TagWriteNotice.Message(TagsUpdateOutcome.Failed), StringComparison.Ordinal);
        Assert.Equal("", TagWriteNotice.Message(TagsUpdateOutcome.Saved));
        Assert.Equal("", TagWriteNotice.Message(TagsUpdateOutcome.Unchanged));
    }
}
