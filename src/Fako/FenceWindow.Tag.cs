using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Fako.Interop;
using Fako.Models;

namespace Fako;

/// <summary>
/// Rustyfiles タグフェンス（<see cref="FenceMode.Tag"/>）の操作。
/// タグの付与・解除は tags.json への書き込み（一時ファイル・Flush・再試行）を伴うため、
/// すべて UI スレッドの外で行い、結果だけを Dispatcher で反映する。
/// 一覧は実体が見つからない項目を隠すだけで tags.json には触らないので、
/// 残ったエントリをユーザーの確認のもとで片付ける入口もここに置く。
/// </summary>
public partial class FenceWindow
{
    private TagWriteCoordinator? _tagWrites;

    /// <summary>「存在しない項目のタグを整理」の実行中フラグ（確認ダイアログを含めて二重に始めない）。</summary>
    private bool _tagCleanupBusy;

    /// <summary>
    /// 整理の保存が競合したとき、判定からやり直す回数と待ち時間。
    /// 判定（ファイルシステムへの問い合わせ）は毎回やり直すので、外部が更新し続けても
    /// 前回の「不在」判定でタグを外すことはない。
    /// </summary>
    private const int CleanupAttempts = 3;
    private static readonly int[] CleanupDelaysMs = { 20, 60 };

    private bool IsTag => Config.Mode == FenceMode.Tag;

    /// <summary>
    /// このフェンスのタグ書き込み。UI スレッドを止めず、同じフェンスで二重に走らせない
    /// （実行中の操作は見送る）。失敗時は読み直しと通知をコーディネーターが行う。
    /// </summary>
    private TagWriteCoordinator TagWrites => _tagWrites ??= new TagWriteCoordinator(
        post: action => Dispatcher.BeginInvoke(DispatcherPriority.Background, action),
        reload: () => App.Current.NotifyTagsChanged(),
        notify: message => App.Current.ShowBalloon("Fako", message));

    /// <summary>
    /// タグの付与・解除を UI スレッド外で実行する。
    /// <paramref name="invalidateIcons"/> はメニュー経由の操作向け（アイコンを読み直し、
    /// <see cref="App.NotifyTagsChanged"/> が読み直さないフェンスも更新する）。
    /// </summary>
    private void WriteTag(IReadOnlyList<string> paths, int tagId, bool assign, bool invalidateIcons = false)
    {
        if (paths.Count == 0) return;
        bool started = TagWrites.TryWrite(
            () => RustyfilesBridge.ToggleTagWithOutcome(paths, tagId, assign),
            after: outcome =>
            {
                // Saved 以外は何もしない。Unchanged は無通知、Conflict / Failed は
                // コーディネーターが読み直しと通知を済ませている。
                if (outcome is not TagsUpdateOutcome.Saved) return;
                App.Current.NotifyTagsChanged();
                if (!invalidateIcons) return;
                ShellIcons.Invalidate(paths);
                if (!TagsAlreadyReloadedByNotification()) Reload();
            });
        if (!started)
            Log.Info($"tag write: 実行中のため見送りました（{paths.Count} 件、tagId={tagId}、assign={assign}）");
    }

    /// <summary><see cref="App.NotifyTagsChanged"/> がこのフェンスを読み直すか。</summary>
    private bool TagsAlreadyReloadedByNotification() =>
        Config.Mode == FenceMode.Tag || Config.View == FenceView.Details;

    /// <summary>何もない所の右クリックメニューに入れる、タグフェンス用の項目。</summary>
    private void AddTagFenceMenuItems(ContextMenu m)
    {
        var cleanup = AddItem(m, "存在しない項目のタグを整理…", () => _ = CleanupMissingTaggedItemsAsync());
        // タグが未設定のフェンス（旧設定）では対象が決まらないので押せないようにする。
        cleanup.IsEnabled = Config.TagId is int;
        m.Items.Add(new Separator());
    }

    /// <summary>
    /// 実体が見つからない（＝不在を確認できた）タグ付き項目から、このフェンスのタグだけを外す。
    /// 削除・移動したファイルのパスは tags.json に残り続ける（勝手には消さない方針）ため、
    /// 溜まったエントリをユーザーの操作で片付ける。ファイルそのものには触らない。
    /// <para>
    /// 接続できない・アクセスできない項目（<see cref="TagPathStatus.Unknown"/>）は対象にしない。
    /// 見えていないだけで実在する可能性があり、外すとタグ付与情報が失われるため。
    /// </para>
    /// </summary>
    private async Task CleanupMissingTaggedItemsAsync()
    {
        if (Config.TagId is not int tagId) return;
        if (_tagCleanupBusy)
        {
            Log.Info("tag cleanup: 実行中のため見送りました");
            return;
        }

        _tagCleanupBusy = true;
        bool writeStarted = false;
        try
        {
            // 1. 候補の抽出（不在を確認できたものだけ）。tags.json の読み込みもファイルシステムへの
            //    問い合わせも UI スレッドの外で行い、tags.json のロック（Gate）は取らない。
            var listing = await Task.Run(() =>
            {
                var tagged = RustyfilesBridge.LoadTagsSnapshot().GetPathsForTag(tagId);
                return TagFenceFilter.Filter(tagged, TagFenceFilter.Probe);
            }).ConfigureAwait(true);

            if (listing.Missing.Count == 0)
            {
                MessageBox.Show(
                    listing.Unknown > 0
                        ? "実体が見つからない項目はありません。\n" +
                          $"接続できない項目が {listing.Unknown} 件あります（存在しないと確認できないため、タグは外しません）。"
                        : "実体が見つからない項目はありません。",
                    "Fako", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var tagName = string.IsNullOrEmpty(Config.TagName) ? "" : $"「{Config.TagName}」";
            var answer = MessageBox.Show(
                $"実体が見つからない項目 {listing.Missing.Count} 件から、タグ{tagName}を外します。\n" +
                "ファイルそのものは削除しません。よろしいですか？",
                "Fako", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) return;

            // 2. 保存直前の再判定。確認の間に戻ってきた（Present）・切断された（Unknown）ものは対象から外れる。
            var confirmed = await Task.Run(
                () => TagCleanupPlanner.SelectTargets(listing.Missing, TagFenceFilter.Probe)).ConfigureAwait(true);
            if (confirmed.Count == 0)
            {
                MessageBox.Show(
                    "対象はなくなりました（ファイルが見つかったか、接続できなくなりました）。",
                    "Fako", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // 3. 保存は最後。ロックの中ではファイルシステムへ問い合わせず、最新の tags.json を
            //    読み直して「実際にそのタグが付いている」ものだけを外す（lost update を避ける）。
            //    競合したときは前回の判定結果を使い回さず、判定からやり直す（確認の後に戻ってきた
            //    ファイルからタグを外さないため）。判定は UI スレッドの外（この書き込みスレッド）で行う。
            int removed = 0;
            writeStarted = TagWrites.TryWrite(
                () =>
                {
                    for (int attempt = 0; attempt < CleanupAttempts; attempt++)
                    {
                        // 再判定は毎回やり直す（前回の Missing の結果をそのまま使わない）
                        var targets = TagCleanupPlanner.SelectTargets(listing.Missing, TagFenceFilter.Probe);
                        if (targets.Count == 0) return TagsUpdateOutcome.Unchanged;

                        var result = RustyfilesBridge.UpdateTagsOnce<bool>(
                            store =>
                            {
                                removed = TagCleanupPlanner.RemoveTag(store, targets, tagId);
                                return (removed > 0, removed > 0);
                            },
                            out _);
                        if (result != TagsUpdateOutcome.Conflict) return result;
                        if (attempt < CleanupAttempts - 1)
                            Thread.Sleep(CleanupDelaysMs[Math.Min(attempt, CleanupDelaysMs.Length - 1)]);
                    }
                    // 外部が更新し続けている。古い判定のまま書き込まず、競合として通知する
                    return TagsUpdateOutcome.Conflict;
                },
                after: outcome =>
                {
                    _tagCleanupBusy = false;
                    // Saved 以外は何もしない。Conflict / Failed はコーディネーターが読み直しと
                    // 「保存できませんでした」の通知を済ませている（成功扱いにしない）。
                    if (outcome is not TagsUpdateOutcome.Saved) return;
                    Log.Info($"tag cleanup: {removed} 件からタグを外しました（tagId={tagId}）");
                });
            if (!writeStarted)
            {
                Log.Info("tag cleanup: タグ操作が実行中のため見送りました");
                return;
            }
        }
        catch (Exception ex)
        {
            Log.Error("タグを整理できません", ex);
            MessageBox.Show($"タグを整理できませんでした。\n\n{ex.Message}", "Fako",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            // 非同期の保存が走っている間は実行中フラグを保つ（完了時に after が解除する）。
            if (!writeStarted) _tagCleanupBusy = false;
        }
    }
}
