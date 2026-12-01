using System.Collections.Specialized;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Fako.Interop;
using Fako.Models;
using Microsoft.VisualBasic.FileIO;

namespace Fako.Controls;

/// <summary>
/// Rustyfiles のコンテキストメニュー構成・見た目・settings.toml [menu] 設定に合わせた
/// モダンな WPF コンテキストメニューを構築する。
/// 「その他のオプションを確認…」から従来の Windows シェルメニューへフォールバックできる。
/// </summary>
internal static class RustyfilesContextMenu
{
    public sealed record Callbacks(
        Action<List<FenceItem>> Open,
        Action<string> Rename,
        Action? RemoveFromFence,
        string? RemoveFromFenceLabel,
        Action ShowClassicShellMenu,
        Action RefreshAfterChange,
        /// <summary>
        /// タグの付与・解除（path, tagId, assign）。書き込み（ディスク I/O）は UI スレッドの外で
        /// 行う必要があるため、メニューは同期実行せず必ず呼び出し側へ渡す。
        /// </summary>
        Action<IReadOnlyList<string>, int, bool> ApplyTag);

    public static ContextMenu Build(List<FenceItem> items, Callbacks cb)
    {
        var rf = RustyfilesBridge.LoadSettings();
        var menuCfg = rf.Menu;
        var first = items[0];
        bool single = items.Count == 1;
        bool isRealFile = !FolderListing.IsShellItem(first.Path) && !FolderListing.IsAppItem(first.Path);
        var realPaths = items.Where(i => i.Exists && !FolderListing.IsShellItem(i.Path) && !FolderListing.IsAppItem(i.Path))
                             .Select(i => i.Path).ToList();

        bool dark = !string.Equals(rf.Theme, "light", StringComparison.OrdinalIgnoreCase);
        var palette = MenuPalette.For(dark);
        var menu = CreateStyledMenu(palette);

        // 開く
        var openItem = AddMenuItem(menu, "開く", "Enter", () => cb.Open(items), palette);
        openItem.FontWeight = FontWeights.SemiBold;

        // Rustyfiles で開く
        if (isRealFile && RustyfilesBridge.IsInstalled)
        {
            if (first.IsFolder)
            {
                if (menuCfg.OpenInNewTab)
                    AddMenuItem(menu, "Rustyfiles で開く", null, () => RustyfilesBridge.OpenInRustyfiles(first.Path, newWindow: false), palette);
                if (menuCfg.OpenInNewWindow)
                    AddMenuItem(menu, "Rustyfiles の新しいウィンドウで開く", null, () => RustyfilesBridge.OpenInRustyfiles(first.Path, newWindow: true), palette);
            }
            else
            {
                AddMenuItem(menu, "Rustyfiles でファイルの場所を開く", null, () => RustyfilesBridge.OpenInRustyfiles(first.Path, newWindow: false), palette);
            }
        }
        else if (isRealFile)
        {
            AddMenuItem(menu, "ファイルの場所を開く", null, () => ShellActions.OpenLocation(first.Path), palette);
        }

        // エディタで開く
        if (single && isRealFile && !first.IsFolder && !string.IsNullOrWhiteSpace(rf.TextEditorPath) && File.Exists(rf.TextEditorPath))
        {
            AddMenuItem(menu, "エディタで開く", null, () => RustyfilesBridge.OpenInEditor(first.Path), palette);
        }

        // ターミナルで開く
        if (menuCfg.Terminal && isRealFile)
        {
            AddMenuItem(menu, "ターミナルで開く", null, () => RustyfilesBridge.OpenTerminal(first.Path), palette);
        }

        menu.Items.Add(CreateSeparator(palette));

        // 切り取り / コピー
        if (realPaths.Count > 0)
        {
            AddMenuItem(menu, "切り取り", "Ctrl+X", () => SetFileClipboard(realPaths, cut: true), palette);
            AddMenuItem(menu, "コピー", "Ctrl+C", () => SetFileClipboard(realPaths, cut: false), palette);
        }

        // パスをコピー
        if (menuCfg.CopyPath)
        {
            AddMenuItem(menu, "パスをコピー", "Ctrl+Shift+C", () =>
            {
                try { Clipboard.SetText(string.Join(Environment.NewLine, items.Select(i => i.Path))); }
                catch (Exception ex) { Log.Error("クリップボードへのコピーに失敗", ex); }
            }, palette);
        }

        // 圧縮 (ZIP)
        if (menuCfg.Compress && realPaths.Count > 0)
        {
            AddMenuItem(menu, "ZIP に圧縮", null, () => CompressToZip(realPaths, cb.RefreshAfterChange), palette);
        }

        // タグ（Rustyfiles の tags.json と直接同期）
        if (menuCfg.Tags && realPaths.Count > 0)
        {
            menu.Items.Add(CreateSeparator(palette));
            menu.Items.Add(BuildTagsSubmenu(realPaths, cb.ApplyTag, palette));
        }

        // 名前の変更 / 削除 / フェンスから外す
        menu.Items.Add(CreateSeparator(palette));
        if (single && isRealFile && first.Exists)
        {
            AddMenuItem(menu, "名前の変更", "F2", () => cb.Rename(first.Path), palette);
        }
        if (cb.RemoveFromFence != null && !string.IsNullOrEmpty(cb.RemoveFromFenceLabel))
        {
            AddMenuItem(menu, cb.RemoveFromFenceLabel, null, cb.RemoveFromFence, palette);
        }
        if (realPaths.Count > 0)
        {
            AddMenuItem(menu, items.Count > 1 ? $"ごみ箱へ移動（{items.Count} 件）" : "ごみ箱へ移動", "Del",
                () => DeleteToRecycleBin(realPaths, cb.RefreshAfterChange), palette);
        }

        menu.Items.Add(CreateSeparator(palette));

        // プロパティ
        if (single && first.Exists && !FolderListing.IsAppItem(first.Path))
        {
            AddMenuItem(menu, "プロパティ", "Alt+Enter", () => ShellActions.ShowProperties(first.Path), palette);
        }

        // その他のオプション（従来の Windows シェルメニュー）
        if (menuCfg.ShellSubmenu)
        {
            AddMenuItem(menu, "その他のオプションを確認…", "Shift+F10", cb.ShowClassicShellMenu, palette);
        }

        return menu;
    }

    private sealed class MenuPalette
    {
        public required Brush Bg { get; init; }
        public required Brush Fg { get; init; }
        public required Brush SubFg { get; init; }
        public required Brush Border { get; init; }
        public required Brush Hover { get; init; }
        public required Brush Separator { get; init; }
        public required Style ItemStyle { get; init; }

        public static MenuPalette For(bool dark)
        {
            Brush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
            var p = new MenuPalette
            {
                Bg = Freeze(dark ? Color.FromArgb(0xF5, 0x1E, 0x20, 0x24) : Color.FromArgb(0xF8, 0xFA, 0xFA, 0xFC)),
                Fg = Freeze(dark ? Color.FromRgb(0xF3, 0xF4, 0xF6) : Color.FromRgb(0x18, 0x18, 0x1B)),
                SubFg = Freeze(dark ? Color.FromRgb(0x9C, 0xA3, 0xAF) : Color.FromRgb(0x6B, 0x72, 0x80)),
                Border = Freeze(dark ? Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x22, 0x00, 0x00, 0x00)),
                Hover = Freeze(dark ? Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x14, 0x00, 0x00, 0x00)),
                Separator = Freeze(dark ? Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x18, 0x00, 0x00, 0x00)),
                ItemStyle = new Style(typeof(MenuItem)),
            };
            p.ItemStyle.Setters.Add(new Setter(Control.ForegroundProperty, p.Fg));
            p.ItemStyle.Setters.Add(new Setter(Control.FontFamilyProperty, new FontFamily("Yu Gothic UI")));
            p.ItemStyle.Setters.Add(new Setter(Control.FontSizeProperty, 12.5));
            p.ItemStyle.Setters.Add(new Setter(Control.TemplateProperty, BuildMenuItemTemplate(p)));
            return p;
        }
    }

    private static ContextMenu CreateStyledMenu(MenuPalette p)
    {
        var menu = new ContextMenu
        {
            Background = p.Bg,
            Foreground = p.Fg,
            BorderBrush = p.Border,
            BorderThickness = new Thickness(1),
            HasDropShadow = false,
            Template = BuildContextMenuTemplate(p),
        };
        return menu;
    }

    /// <summary>
    /// RustyfilesContextMenu.Build を経由せずに作られた既存の ContextMenu
    /// （フェンス本体の右クリックメニューなど）を後から Rustyfiles 風に整える。
    /// </summary>
    public static void ApplyTo(ContextMenu menu, bool dark)
    {
        var p = MenuPalette.For(dark);
        menu.Background = p.Bg;
        menu.Foreground = p.Fg;
        menu.BorderBrush = p.Border;
        menu.BorderThickness = new Thickness(1);
        menu.HasDropShadow = false;
        menu.Template = BuildContextMenuTemplate(p);
        ApplyItemStyle(menu.Items, p.ItemStyle);
    }

    /// <summary>ネストしたサブメニューまで再帰的にスタイルを適用する。</summary>
    private static void ApplyItemStyle(ItemCollection items, Style style)
    {
        foreach (var item in items.OfType<MenuItem>())
        {
            item.Style = style;
            ApplyItemStyle(item.Items, style);
        }
    }

    private static ControlTemplate BuildContextMenuTemplate(MenuPalette p)
    {
        var outer = new FrameworkElementFactory(typeof(Border));
        outer.SetValue(Border.BackgroundProperty, p.Bg);
        outer.SetValue(Border.BorderBrushProperty, p.Border);
        outer.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        outer.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        outer.SetValue(Border.PaddingProperty, new Thickness(4));
        outer.SetValue(FrameworkElement.MarginProperty, new Thickness(4));
        outer.SetValue(UIElement.EffectProperty, new DropShadowEffect
        {
            BlurRadius = 12,
            ShadowDepth = 2,
            Opacity = 0.45,
            Color = Colors.Black,
        });

        var presenter = new FrameworkElementFactory(typeof(ItemsPresenter));
        presenter.SetValue(FrameworkElement.MinWidthProperty, 220.0);
        outer.AppendChild(presenter);

        return new ControlTemplate(typeof(ContextMenu)) { VisualTree = outer };
    }

    private static ControlTemplate BuildMenuItemTemplate(MenuPalette p)
    {
        var root = new FrameworkElementFactory(typeof(Border));
        root.Name = "Bd";
        root.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        root.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        root.SetValue(Border.PaddingProperty, new Thickness(10, 5, 10, 5));
        root.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 1, 0, 1));

        var dock = new FrameworkElementFactory(typeof(DockPanel));
        dock.SetValue(DockPanel.LastChildFillProperty, true);

        // 右端: サブメニュー矢印（子項目があるときだけ表示）
        var arrow = new FrameworkElementFactory(typeof(TextBlock));
        arrow.Name = "SubArrow";
        arrow.SetValue(DockPanel.DockProperty, Dock.Right);
        arrow.SetValue(TextBlock.TextProperty, "›");
        arrow.SetValue(TextBlock.FontSizeProperty, 14.0);
        arrow.SetValue(TextBlock.ForegroundProperty, p.SubFg);
        arrow.SetValue(FrameworkElement.MarginProperty, new Thickness(10, -1, 0, 0));
        arrow.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        arrow.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        dock.AppendChild(arrow);

        // 右端: ショートカット表示
        var gesture = new FrameworkElementFactory(typeof(TextBlock));
        gesture.SetValue(DockPanel.DockProperty, Dock.Right);
        gesture.SetBinding(TextBlock.TextProperty, new Binding(nameof(MenuItem.InputGestureText))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent),
        });
        gesture.SetValue(TextBlock.ForegroundProperty, p.SubFg);
        gesture.SetValue(TextBlock.FontSizeProperty, 11.5);
        gesture.SetValue(FrameworkElement.MarginProperty, new Thickness(18, 0, 0, 0));
        gesture.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        dock.AppendChild(gesture);

        // 左端: アイコン（Icon が設定されている項目のみ幅を使う）
        var iconHost = new FrameworkElementFactory(typeof(ContentPresenter));
        iconHost.Name = "IconHost";
        iconHost.SetValue(DockPanel.DockProperty, Dock.Left);
        iconHost.SetValue(ContentPresenter.ContentSourceProperty, "Icon");
        iconHost.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        iconHost.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        dock.AppendChild(iconHost);

        // チェックマーク（IsChecked = true のときだけ表示）
        var check = new FrameworkElementFactory(typeof(TextBlock));
        check.Name = "CheckMark";
        check.SetValue(DockPanel.DockProperty, Dock.Right);
        check.SetValue(TextBlock.TextProperty, "✓");
        check.SetValue(TextBlock.ForegroundProperty, p.Fg);
        check.SetValue(FrameworkElement.MarginProperty, new Thickness(10, 0, 0, 0));
        check.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        check.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        dock.AppendChild(check);

        // 本文
        var header = new FrameworkElementFactory(typeof(ContentPresenter));
        header.SetValue(ContentPresenter.ContentSourceProperty, "Header");
        header.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        dock.AppendChild(header);

        // サブメニュー Popup
        var popup = new FrameworkElementFactory(typeof(Popup));
        popup.Name = "PART_Popup";
        popup.SetValue(Popup.AllowsTransparencyProperty, true);
        popup.SetValue(Popup.PlacementProperty, PlacementMode.Right);
        popup.SetValue(Popup.HorizontalOffsetProperty, -2.0);
        popup.SetBinding(Popup.IsOpenProperty, new Binding(nameof(MenuItem.IsSubmenuOpen))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent),
        });

        var subBorder = new FrameworkElementFactory(typeof(Border));
        subBorder.SetValue(Border.BackgroundProperty, p.Bg);
        subBorder.SetValue(Border.BorderBrushProperty, p.Border);
        subBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        subBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        subBorder.SetValue(Border.PaddingProperty, new Thickness(4));
        subBorder.SetValue(FrameworkElement.MarginProperty, new Thickness(4));
        var subItems = new FrameworkElementFactory(typeof(StackPanel));
        subItems.SetValue(Panel.IsItemsHostProperty, true);
        subBorder.AppendChild(subItems);
        popup.AppendChild(subBorder);

        var container = new FrameworkElementFactory(typeof(Grid));
        container.AppendChild(root);
        root.AppendChild(dock);
        container.AppendChild(popup);

        var tpl = new ControlTemplate(typeof(MenuItem)) { VisualTree = container };

        var hoverTrigger = new Trigger { Property = MenuItem.IsHighlightedProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, p.Hover, "Bd"));
        tpl.Triggers.Add(hoverTrigger);

        var noIconTrigger = new Trigger { Property = MenuItem.IconProperty, Value = null };
        noIconTrigger.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Collapsed, "IconHost"));
        tpl.Triggers.Add(noIconTrigger);

        var hasItemsTrigger = new Trigger { Property = ItemsControl.HasItemsProperty, Value = true };
        hasItemsTrigger.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "SubArrow"));
        tpl.Triggers.Add(hasItemsTrigger);

        var checkedTrigger = new Trigger { Property = MenuItem.IsCheckedProperty, Value = true };
        checkedTrigger.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "CheckMark"));
        tpl.Triggers.Add(checkedTrigger);

        return tpl;
    }

    private static Separator CreateSeparator(MenuPalette p)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(FrameworkElement.HeightProperty, 1.0);
        border.SetValue(Border.BackgroundProperty, p.Separator);
        border.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 4, 8, 4));
        return new Separator
        {
            Template = new ControlTemplate(typeof(Separator)) { VisualTree = border },
        };
    }

    private static MenuItem BuildTagsSubmenu(
        List<string> paths,
        Action<IReadOnlyList<string>, int, bool> applyTag,
        MenuPalette palette)
    {
        var sub = new MenuItem { Header = "タグ (Rustyfiles)", Style = palette.ItemStyle };
        var store = RustyfilesBridge.LoadTags();
        var currentTags = store.GetTagsForPath(paths[0]).Select(t => t.Id).ToHashSet();

        // タグが 1 件も無いのが正常な状態（Rustyfiles にまだタグを作っていない）。空のメニューにしない
        if (store.Defs.Count == 0)
        {
            sub.Items.Add(new MenuItem
            {
                Header = RustyfilesBridge.TagsUnreadable
                    ? "tags.json を読み取れません"
                    : "タグがありません（フェンスの「タグ」から作成できます）",
                IsEnabled = false,
                Style = palette.ItemStyle,
            });
            return sub;
        }

        foreach (var def in store.Defs)
        {
            bool assigned = currentTags.Contains(def.Id);
            var dot = new Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = ParseBrush(def.Color),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var tagId = def.Id;
            var mi = new MenuItem
            {
                Header = def.Name,
                Icon = dot,
                IsChecked = assigned,
                Style = palette.ItemStyle,
            };
            mi.Click += (_, _) =>
            {
                // 書き込みは呼び出し側（フェンス）が UI スレッド外で行う。
                // ここで同期に書くと、tags.json の Flush と再試行待ちの間メニューが固まる。
                applyTag(paths, tagId, !assigned);
            };
            sub.Items.Add(mi);
        }
        return sub;
    }

    private static MenuItem AddMenuItem(ContextMenu menu, string header, string? shortcut, Action action, MenuPalette palette)
    {
        var mi = new MenuItem
        {
            Header = header,
            InputGestureText = shortcut ?? "",
            Style = palette.ItemStyle,
        };
        mi.Click += (_, _) => action();
        menu.Items.Add(mi);
        return mi;
    }

    private static Brush ParseBrush(string color)
    {
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(color);
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
        catch
        {
            return Brushes.Gray;
        }
    }

    private static void SetFileClipboard(List<string> paths, bool cut)
    {
        try
        {
            var data = new DataObject();
            var list = new StringCollection();
            foreach (var p in paths) list.Add(p);
            data.SetFileDropList(list);
            var effect = new MemoryStream(BitConverter.GetBytes(cut ? 2 : 5));
            data.SetData("Preferred DropEffect", effect);
            Clipboard.SetDataObject(data, true);
        }
        catch (Exception ex)
        {
            Log.Error("クリップボード操作に失敗", ex);
        }
    }

    private static void CompressToZip(List<string> paths, Action refreshAfterChange)
    {
        var first = paths[0].TrimEnd('\\');
        var parent = System.IO.Path.GetDirectoryName(first);
        if (string.IsNullOrEmpty(parent)) return;

        var baseName = paths.Count == 1
            ? System.IO.Path.GetFileNameWithoutExtension(first)
            : System.IO.Path.GetFileName(parent);
        if (string.IsNullOrEmpty(baseName)) baseName = "archive";

        var zipPath = System.IO.Path.Combine(parent, baseName + ".zip");
        int n = 2;
        while (File.Exists(zipPath))
            zipPath = System.IO.Path.Combine(parent, $"{baseName} ({n++}).zip");

        _ = Task.Run(() =>
        {
            try
            {
                using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
                foreach (var p in paths)
                {
                    if (File.Exists(p))
                    {
                        archive.CreateEntryFromFile(p, System.IO.Path.GetFileName(p), CompressionLevel.Optimal);
                    }
                    else if (Directory.Exists(p))
                    {
                        var rootName = System.IO.Path.GetFileName(p.TrimEnd('\\'));
                        foreach (var f in Directory.EnumerateFiles(p, "*", System.IO.SearchOption.AllDirectories))
                        {
                            var rel = System.IO.Path.Combine(rootName, System.IO.Path.GetRelativePath(p, f)).Replace('\\', '/');
                            archive.CreateEntryFromFile(f, rel, CompressionLevel.Optimal);
                        }
                    }
                }
                Application.Current?.Dispatcher.BeginInvoke(refreshAfterChange);
            }
            catch (Exception ex)
            {
                Log.Error($"ZIP 圧縮に失敗: {zipPath}", ex);
            }
        });
    }

    private static void DeleteToRecycleBin(List<string> paths, Action refreshAfterChange)
    {
        try
        {
            foreach (var p in paths)
            {
                if (Directory.Exists(p))
                    FileSystem.DeleteDirectory(p, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                else if (File.Exists(p))
                    FileSystem.DeleteFile(p, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            }
            ShellIcons.Invalidate(paths);
            refreshAfterChange();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error("ごみ箱への移動に失敗", ex);
        }
    }
}
