using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Fako.Interop;
using Fako.Models;

namespace Fako;

public partial class TagPickerWindow : Window
{
    public sealed class TagRow
    {
        public required RustyfilesTagDef Def { get; init; }
        public int Count { get; init; }
        public string Name => Def.Name;
        public string Color => Def.Color;
        public string CountText => $"{Count} 件";
    }

    private static readonly string[] Palette =
    {
        "#EF4444", "#F97316", "#EAB308", "#22C55E", "#3B82F6", "#A855F7", "#EC4899", "#14B8A6",
    };

    public RustyfilesTagDef? SelectedTag { get; private set; }

    public TagPickerWindow(int? currentTagId = null)
    {
        InitializeComponent();
        LoadTags(currentTagId);
    }

    private void LoadTags(int? selectId)
    {
        RustyfilesBridge.InvalidateTagsCache();
        var store = RustyfilesBridge.LoadTags();
        var rows = store.Defs.Select(d => new TagRow
        {
            Def = d,
            Count = store.GetPathsForTag(d.Id).Count,
        }).ToList();

        TagList.ItemsSource = rows;
        if (selectId.HasValue)
            TagList.SelectedItem = rows.FirstOrDefault(r => r.Def.Id == selectId.Value);
        if (TagList.SelectedItem is null && rows.Count > 0)
            TagList.SelectedIndex = 0;
        OkButton.IsEnabled = TagList.SelectedItem is not null;

        // タグが 0 件でも新規作成はできる。読めない tags.json は上書きしない（作成も不可）ので理由を出す
        bool unreadable = RustyfilesBridge.TagsUnreadable;
        EmptyHint.Text = unreadable
            ? "Rustyfiles の tags.json を読み取れませんでした。タグを消さないよう読み取り専用にしています。Rustyfiles 側でタグを保存し直すと回復します。"
            : "Rustyfiles にタグがまだありません。下の入力欄から作成できます。";
        EmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AddTagButton.IsEnabled = !unreadable;
        NewTagNameBox.IsEnabled = !unreadable;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        OkButton.IsEnabled = TagList.SelectedItem is TagRow;
    }

    private void OnTagDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TagList.SelectedItem is TagRow row)
        {
            SelectedTag = row.Def;
            DialogResult = true;
        }
    }

    /// <summary>入力欄で Enter を押したら、OK ボタンではなくタグの追加として扱う。</summary>
    private void OnNewTagNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OnAddNewTag(sender, e);
    }

    private void OnAddNewTag(object sender, RoutedEventArgs e)
    {
        var name = NewTagNameBox.Text.Trim();
        if (name.Length == 0) return;

        // タグの作成も操作ベースの更新（UpdateTags）にする。ロック内で最新の tags.json を読み直してから
        // 追加するので、別ウィンドウや Rustyfiles が同時に増やしたタグ（定義・付与）を打ち消さない。
        // 公開中のストア（一覧の列挙が読んでいる）は書き換えない。
        int? existingId = null;
        bool noIdLeft = false;
        bool saved = RustyfilesBridge.UpdateTags<RustyfilesTagDef?>(
            store =>
            {
                var duplicate = store.Defs.FirstOrDefault(d =>
                    string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
                if (duplicate is not null)
                {
                    // 同名のタグが既にある（別経路で同時に作られた場合も含む）。作成せずそのタグを選ぶ
                    existingId = duplicate.Id;
                    return (false, null);
                }
                var color = Palette[store.Defs.Count % Palette.Length];
                var added = store.AddTagDef(name, color);
                if (added is null)
                {
                    // 既存の最大 id が int.MaxValue に達していて、壊れていない id を作れない
                    noIdLeft = true;
                    return (false, null);
                }
                return (true, added);
            },
            out var created);

        if (noIdLeft)
        {
            // 壊れた id（負値）を書き込むより、作成できないことを伝える
            NewTagNameBox.Text = "";
            LoadTags(null);
            MessageBox.Show(this,
                "タグ ID の上限に達しているため、これ以上タグを作成できません。",
                "タグを作成できません", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!saved)
        {
            // 書き込めなかった（読み取り専用・権限なし等）。既存のタグは保護されている
            NewTagNameBox.Text = "";
            LoadTags(null);
            MessageBox.Show(this,
                "Rustyfiles の tags.json にタグを保存できませんでした。既存のタグを消さないよう、書き込みを中止しました。",
                "タグを作成できません", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        NewTagNameBox.Text = "";
        LoadTags(created?.Id ?? existingId);
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (TagList.SelectedItem is not TagRow row) return;
        SelectedTag = row.Def;
        DialogResult = true;
    }

    public static RustyfilesTagDef? Pick(Window? owner = null, int? currentTagId = null)
    {
        var dlg = new TagPickerWindow(currentTagId);
        if (owner != null) dlg.Owner = owner;
        return dlg.ShowDialog() == true ? dlg.SelectedTag : null;
    }
}
