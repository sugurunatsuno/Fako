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

    private void OnAddNewTag(object sender, RoutedEventArgs e)
    {
        var name = NewTagNameBox.Text.Trim();
        if (name.Length == 0) return;

        var store = RustyfilesBridge.LoadTags();
        var existing = store.Defs.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            LoadTags(existing.Id);
            NewTagNameBox.Text = "";
            return;
        }
        var color = Palette[store.Defs.Count % Palette.Length];
        var created = store.AddTagDef(name, color);
        RustyfilesBridge.SaveTags(store);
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
