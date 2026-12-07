using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Fako.Interop;
using Fako.Models;

namespace Fako;

/// <summary>
/// 詳細表示の動的カラム管理（Rustyfiles の [columns] をベースに、列の表示/非表示・順序・幅を自由に設定可能）。
/// ヘッダーと行セルは同一の LiveColumnWidth にバインドするため、リサイズ中もビジュアツリーを破棄せず
/// 1px のズレもなく滑らかに追従する。
/// </summary>
public partial class FenceWindow
{
    private sealed class LiveColumnWidth : INotifyPropertyChanged
    {
        private double _width;
        public DetailColumnId Id { get; init; }

        public double Width
        {
            get => _width;
            set
            {
                double clamped = Math.Clamp(value, 50, 600);
                if (Math.Abs(_width - clamped) < 0.01) return;
                _width = clamped;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Width)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly Dictionary<DetailColumnId, LiveColumnWidth> _liveColWidths = new();
    private bool _resizingDetailColumn;
    /// <summary>最後にヘッダー／行テンプレートへ反映した列構成。幅だけの変化では作り直さない。</summary>
    private string? _appliedDetailLayout;

    private List<DetailColumnConfig> EffectiveDetailColumns()
    {
        var source = Config.DetailColumns ?? App.Current.Config.DefaultDetailColumns;
        return DetailColumnConfig.Normalize(source, RustyfilesBridge.LoadSettings().Columns);
    }

    private bool NeedsGitMetadata()
    {
        if (Config.View != FenceView.Details) return false;
        return EffectiveDetailColumns().Any(c => c.Visible && c.Id is
            DetailColumnId.Git or DetailColumnId.GitMessage or DetailColumnId.GitAuthor or DetailColumnId.GitDate or DetailColumnId.GitHash);
    }

    private bool NeedsGitCommitMetadata()
    {
        if (Config.View != FenceView.Details) return false;
        return EffectiveDetailColumns().Any(c => c.Visible && c.Id is
            DetailColumnId.GitMessage or DetailColumnId.GitAuthor or DetailColumnId.GitDate or DetailColumnId.GitHash);
    }

    /// <summary>詳細表示のヘッダーと行テンプレートを現在の列設定に合わせて再構築する。</summary>
    private void RebuildDetailsLayout()
    {
        if (Config.View != FenceView.Details || _resizingDetailColumn) return;

        var cols = EffectiveDetailColumns();
        var visibleExtras = cols.Where(c => c.Id != DetailColumnId.Name && c.Visible).ToList();

        // ListBox の内側幅（左 10px + 右 16px(スクロールバー込み) = 26px）を基準に収まる列を配置
        double avail = Math.Max(0, (ActualWidth > 0 ? ActualWidth : Width) - 26);
        double minName = 110;
        var fitted = new List<LiveColumnWidth>();
        double used = minName;
        foreach (var col in visibleExtras)
        {
            if (used + 50 > avail && fitted.Count > 0) break;
            double w = col.Width;
            if (used + w > avail && avail - used >= 50)
                w = Math.Max(50, avail - used);

            if (!_liveColWidths.TryGetValue(col.Id, out var live))
            {
                live = new LiveColumnWidth { Id = col.Id };
                _liveColWidths[col.Id] = live;
            }
            live.Width = w;
            fitted.Add(live);
            used += w;
        }

        // 幅は LiveColumnWidth がヘッダーと行セルの両方へ直接バインドしているため、
        // 表示する列の構成と並べ替えが変わっていなければ作り直す必要はない。
        // ウィンドウのリサイズ中は SizeChanged ごとにここへ来るので、これで毎回の
        // ヘッダー再生成・全行のテンプレート差し替えを避ける。
        var signature = string.Join(',', fitted.Select(c => (int)c.Id))
            + "|" + (int)EffectiveSortKey
            + "|" + (Config.SortDescending ? 1 : 0);
        if (signature == _appliedDetailLayout) return;

        BuildDetailsHeader(fitted);
        ItemsList.ItemTemplate = BuildDetailsRowTemplate(fitted);
        // 両方を作り終えてから記録する（途中で失敗したときは次回やり直せるように）。
        _appliedDetailLayout = signature;
    }

    private void BuildDetailsHeader(List<LiveColumnWidth> visibleExtras)
    {
        DetailsHeaderPanel.Children.Clear();
        var key = EffectiveSortKey;
        string Label(SortKey? k, string text) =>
            k.HasValue && key == k.Value ? $"{text} {(Config.SortDescending ? "▼" : "▲")}" : text;

        var headerStyle = (Style)FindResource("HeaderButton");

        // DockPanel の右側へ逆順に追加すると左から右へ visibleExtras の順に並ぶ
        for (int i = visibleExtras.Count - 1; i >= 0; i--)
        {
            var live = visibleExtras[i];
            var sortKey = ColumnToSortKey(live.Id);

            // Grid にしてリサイズ用 Thumb を左端オーバーレイ配置（レイアウト幅 0px → 行セルと完全一致）
            var cell = new Grid();
            cell.SetBinding(FrameworkElement.WidthProperty, new Binding(nameof(LiveColumnWidth.Width)) { Source = live });
            DockPanel.SetDock(cell, Dock.Right);

            var btn = new Button
            {
                Style = headerStyle,
                Content = Label(sortKey, DetailColumnConfig.DisplayName(live.Id)),
                HorizontalContentAlignment = DetailColumnConfig.IsRightAligned(live.Id)
                    ? HorizontalAlignment.Right
                    : HorizontalAlignment.Left,
                Tag = sortKey?.ToString() ?? "",
            };
            if (sortKey.HasValue) btn.Click += OnHeaderClick;
            cell.Children.Add(btn);

            // 左境界のドラッグリサイズハンドル（幅を消費しないオーバーレイ）
            var thumb = new Thumb
            {
                Width = 8,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(-4, 0, 0, 0),
                Cursor = Cursors.SizeWE,
                Opacity = 0.01,
                Background = Brushes.Transparent,
            };
            Panel.SetZIndex(thumb, 2);

            var targetLive = live;
            thumb.DragStarted += (_, _) => _resizingDetailColumn = true;
            thumb.DragDelta += (_, e) =>
            {
                // 左端ハンドルを左へ動かすと幅が増え、右へ動かすと幅が減る
                targetLive.Width -= e.HorizontalChange;
            };
            thumb.DragCompleted += (_, _) =>
            {
                _resizingDetailColumn = false;
                var allCols = EffectiveDetailColumns();
                var cfg = allCols.FirstOrDefault(c => c.Id == targetLive.Id);
                if (cfg is not null)
                {
                    cfg.Width = Math.Round(targetLive.Width);
                    Config.DetailColumns = allCols;
                    App.Current.SaveSoon();
                }
            };
            cell.Children.Add(thumb);

            DetailsHeaderPanel.Children.Add(cell);
        }

        // 名前列（残り幅すべてを使用）
        var nameBtn = new Button
        {
            Style = headerStyle,
            Content = Label(SortKey.Name, DetailColumnConfig.DisplayName(DetailColumnId.Name)),
            Tag = SortKey.Name.ToString(),
        };
        nameBtn.Click += OnHeaderClick;
        DetailsHeaderPanel.Children.Add(nameBtn);
    }

    private DataTemplate BuildDetailsRowTemplate(List<LiveColumnWidth> visibleExtras)
    {
        var detailCellStyle = (Style)FindResource("DetailCell");
        var nameStyle = (Style)FindResource("NameText");

        var root = new FrameworkElementFactory(typeof(DockPanel));
        root.SetBinding(UIElement.OpacityProperty, new Binding(nameof(FenceItem.Opacity)));

        for (int i = visibleExtras.Count - 1; i >= 0; i--)
        {
            var live = visibleExtras[i];
            FrameworkElementFactory cell;
            if (live.Id == DetailColumnId.Tags)
            {
                cell = BuildTagsCellFactory(live, detailCellStyle);
            }
            else
            {
                cell = new FrameworkElementFactory(typeof(TextBlock));
                cell.SetValue(FrameworkElement.StyleProperty, detailCellStyle);
                cell.SetBinding(FrameworkElement.WidthProperty, new Binding(nameof(LiveColumnWidth.Width)) { Source = live });
                cell.SetBinding(TextBlock.TextProperty, new Binding(ColumnBindingPath(live.Id)));
                if (DetailColumnConfig.IsRightAligned(live.Id))
                    cell.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Right);
            }
            cell.SetValue(DockPanel.DockProperty, Dock.Right);
            root.AppendChild(cell);
        }

        var icon = new FrameworkElementFactory(typeof(Image));
        icon.SetValue(DockPanel.DockProperty, Dock.Left);
        icon.SetBinding(Image.SourceProperty, new Binding(nameof(FenceItem.Icon)));
        icon.SetValue(FrameworkElement.WidthProperty, 16.0);
        icon.SetValue(FrameworkElement.HeightProperty, 16.0);
        icon.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        icon.SetValue(RenderOptions.BitmapScalingModeProperty, BitmapScalingMode.HighQuality);
        root.AppendChild(icon);

        var nameText = new FrameworkElementFactory(typeof(TextBlock));
        nameText.SetValue(FrameworkElement.StyleProperty, nameStyle);
        nameText.SetBinding(TextBlock.TextProperty, new Binding(nameof(FenceItem.Name)));
        root.AppendChild(nameText);

        return new DataTemplate(typeof(FenceItem)) { VisualTree = root };
    }

    private static FrameworkElementFactory BuildTagsCellFactory(LiveColumnWidth live, Style detailCellStyle)
    {
        // Border に Width をバインドし Padding="8,0,4,0" を内側に入れることでヘッダーと完全一致させる
        var wrapper = new FrameworkElementFactory(typeof(Border));
        wrapper.SetBinding(FrameworkElement.WidthProperty, new Binding(nameof(LiveColumnWidth.Width)) { Source = live });
        wrapper.SetValue(Border.PaddingProperty, new Thickness(8, 0, 4, 0));

        var panel = new FrameworkElementFactory(typeof(DockPanel));

        var dots = new FrameworkElementFactory(typeof(ItemsControl));
        dots.SetValue(DockPanel.DockProperty, Dock.Left);
        dots.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(FenceItem.Tags)));
        dots.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

        var itemsPanel = new FrameworkElementFactory(typeof(StackPanel));
        itemsPanel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        dots.SetValue(ItemsControl.ItemsPanelProperty, new ItemsPanelTemplate(itemsPanel));

        var dotTemplate = new FrameworkElementFactory(typeof(Ellipse));
        dotTemplate.SetValue(FrameworkElement.WidthProperty, 8.0);
        dotTemplate.SetValue(FrameworkElement.HeightProperty, 8.0);
        dotTemplate.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 3, 0));
        dotTemplate.SetBinding(Shape.FillProperty, new Binding(nameof(RustyfilesTagDef.Color)));
        dotTemplate.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(RustyfilesTagDef.Name)));
        dots.SetValue(ItemsControl.ItemTemplateProperty, new DataTemplate(typeof(RustyfilesTagDef)) { VisualTree = dotTemplate });
        panel.AppendChild(dots);

        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetValue(FrameworkElement.StyleProperty, detailCellStyle);
        text.SetValue(TextBlock.PaddingProperty, new Thickness(2, 0, 0, 0));
        text.SetBinding(TextBlock.TextProperty, new Binding(nameof(FenceItem.TagsText)));
        panel.AppendChild(text);

        wrapper.AppendChild(panel);
        return wrapper;
    }

    private void ToggleDetailColumn(DetailColumnId id)
    {
        if (id == DetailColumnId.Name) return;
        var cols = EffectiveDetailColumns();
        var col = cols.FirstOrDefault(c => c.Id == id);
        if (col is null) return;
        col.Visible = !col.Visible;
        Config.DetailColumns = cols;
        bool needGit = NeedsGitMetadata();
        // タグ列を出した時点で、隠れていた間のタグ変更を反映する
        bool needTags = id == DetailColumnId.Tags;
        RebuildDetailsLayout();
        // タグ列の表示切り替えで tags.json を見る必要が変わる。
        SetupWatchers();
        if (needGit || needTags) Reload();
        App.Current.SaveSoon();
    }

    private void OpenDetailColumnsDialog()
    {
        var dlg = new DetailColumnsWindow(EffectiveDetailColumns()) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        Config.DetailColumns = dlg.Result;
        RebuildDetailsLayout();
        SetupWatchers();
        Reload();
        App.Current.SaveSoon();
    }

    private void ImportRustyfilesColumns()
    {
        RustyfilesBridge.InvalidateSettingsCache();
        Config.DetailColumns = DetailColumnConfig.FromRustyfiles(RustyfilesBridge.LoadSettings().Columns);
        RebuildDetailsLayout();
        SetupWatchers();
        Reload();
        App.Current.SaveSoon();
    }

    private ContextMenu BuildDetailsHeaderMenu()
    {
        var m = new ContextMenu();
        var cols = EffectiveDetailColumns();
        foreach (var col in cols)
        {
            if (col.Id == DetailColumnId.Name) continue;
            var id = col.Id;
            var mi = new MenuItem
            {
                Header = DetailColumnConfig.DisplayName(id),
                IsChecked = col.Visible,
            };
            mi.Click += (_, _) => ToggleDetailColumn(id);
            m.Items.Add(mi);
        }
        m.Items.Add(new Separator());
        AddItem(m, "列の並び順・幅を設定…", OpenDetailColumnsDialog);
        AddItem(m, "Rustyfiles の列設定を取り込む", ImportRustyfilesColumns);
        return m;
    }

    private void OnDetailsHeaderRightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenWpfMenu(BuildDetailsHeaderMenu());
    }

    private static SortKey? ColumnToSortKey(DetailColumnId id) => id switch
    {
        DetailColumnId.Name => SortKey.Name,
        DetailColumnId.Modified => SortKey.Modified,
        DetailColumnId.Created => SortKey.Created,
        DetailColumnId.Kind => SortKey.Type,
        DetailColumnId.Size => SortKey.Size,
        DetailColumnId.Tags => SortKey.Tags,
        DetailColumnId.Sync => SortKey.Sync,
        DetailColumnId.Git => SortKey.Git,
        _ => null,
    };

    private static string ColumnBindingPath(DetailColumnId id) => id switch
    {
        DetailColumnId.Modified => nameof(FenceItem.ModifiedText),
        DetailColumnId.Created => nameof(FenceItem.CreatedText),
        DetailColumnId.Kind => nameof(FenceItem.TypeName),
        DetailColumnId.Size => nameof(FenceItem.SizeText),
        DetailColumnId.Tags => nameof(FenceItem.TagsText),
        DetailColumnId.Sync => nameof(FenceItem.SyncStatus),
        DetailColumnId.Git => nameof(FenceItem.GitStatus),
        DetailColumnId.GitMessage => nameof(FenceItem.GitMessage),
        DetailColumnId.GitAuthor => nameof(FenceItem.GitAuthor),
        DetailColumnId.GitDate => nameof(FenceItem.GitDate),
        DetailColumnId.GitHash => nameof(FenceItem.GitHash),
        _ => nameof(FenceItem.Name),
    };
}
