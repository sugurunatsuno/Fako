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

        // 公開中のストアは一覧の列挙（背景スレッド）と共有されているので、複製を変更してから保存する
        var store = RustyfilesBridge.LoadTagsSnapshot();
        var existing = store.Defs.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            LoadTags(existing.Id);
            NewTagNameBox.Text = "";
            return;
        }
        var color = Palette[store.Defs.Count % Palette.Length];
        var created = store.AddTagDef(name, color);
        if (!RustyfilesBridge.SaveTags(store))
        {
            // 書き込めなかった（読み取り専用・権限なし等）。変更した複製は捨て、公開中のストアはそのまま
            NewTagNameBox.Text = "";
            LoadTags(null);
            MessageBox.Show(this,
                "Rustyfiles の tags.json にタグを保存できませんでした。既存のタグを消さないよう、書き込みを中止しました。",
                "タグを作成できません", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        NewTagNameBox.Text = "";
        LoadTags(created.Id);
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
