using System.Windows;
using System.Windows.Controls;
using Fako.Interop;
using Fako.Models;

namespace Fako;

/// <summary>
/// Rustyfiles タグフェンス（<see cref="FenceMode.Tag"/>）のメニュー。
/// 一覧は実体が見つからない項目を隠すだけで tags.json には触らないので、
/// 残ったエントリをユーザーの確認のもとで片付ける入口をここに置く。
/// </summary>
public partial class FenceWindow
{
    private bool IsTag => Config.Mode == FenceMode.Tag;

    /// <summary>何もない所の右クリックメニューに入れる、タグフェンス用の項目。</summary>
    private void AddTagFenceMenuItems(ContextMenu m)
    {
        var cleanup = AddItem(m, "存在しない項目のタグを整理…", () => _ = CleanupMissingTaggedItemsAsync());
        // タグが未設定のフェンス（旧設定）では対象が決まらないので押せないようにする。
        cleanup.IsEnabled = Config.TagId is int;
        m.Items.Add(new Separator());
    }

    /// <summary>
    /// 実体が見つからないタグ付き項目から、このフェンスのタグだけを外す。
    /// 削除・移動したファイルのパスは tags.json に残り続ける（勝手には消さない方針）ため、
    /// 溜まったエントリをユーザーの操作で片付ける。ファイルそのものには触らない。
    /// </summary>
    private async Task CleanupMissingTaggedItemsAsync()
    {
        if (Config.TagId is not int tagId) return;
        try
        {
            // 実在の判定は一覧の列挙と同じく背景スレッドで行う。
            var missing = await Task.Run(() => TagFenceFilter.Missing(
                RustyfilesBridge.LoadTagsSnapshot().GetPathsForTag(tagId),
                TagFenceFilter.Exists)).ConfigureAwait(true);

            if (missing.Count == 0)
            {
                MessageBox.Show("実体が見つからない項目はありません。", "Fako",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var tagName = string.IsNullOrEmpty(Config.TagName) ? "" : $"「{Config.TagName}」";
            var answer = MessageBox.Show(
                $"実体が見つからない項目 {missing.Count} 件から、タグ{tagName}を外します。\n" +
                "ファイルそのものは削除しません。よろしいですか？",
                "Fako", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) return;

            // ロック内で最新の tags.json を読み直してから外す（確認の間に Rustyfiles が付けたタグを
            // 打ち消さない）。公開中のストア（一覧の列挙が読んでいる）は書き換えない。
            int removed = 0;
            bool saved = await Task.Run(() => RustyfilesBridge.UpdateTags(store =>
            {
                int count = 0;
                foreach (var path in missing)
                {
                    if (store.SetTag(path, tagId, false)) count++;
                }
                removed = count;
                return count > 0;
            })).ConfigureAwait(true);

            if (!saved)
            {
                // 読めない・壊れている・書き込めない tags.json は 1 バイトも変えていない
                MessageBox.Show(
                    "Rustyfiles の tags.json を更新できませんでした。既存のタグを消さないよう、書き込みを中止しました。",
                    "Fako", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Log.Info($"tag cleanup: {removed} 件からタグを外しました（tagId={tagId}）");
            // タグが変わったので、タグフェンスと詳細表示のタグ列を作り直す（この一覧も読み直される）。
            if (removed > 0) App.Current.NotifyTagsChanged();
        }
        catch (Exception ex)
        {
            Log.Error("タグを整理できません", ex);
            MessageBox.Show($"タグを整理できませんでした。\n\n{ex.Message}", "Fako",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
