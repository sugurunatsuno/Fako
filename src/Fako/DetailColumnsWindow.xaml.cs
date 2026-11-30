using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Fako.Interop;
using Fako.Models;

namespace Fako;

public partial class DetailColumnsWindow : Window
{
    public sealed class ColumnRow : INotifyPropertyChanged
    {
        private bool _visible;
        private double _width;

        public DetailColumnId Id { get; init; }
        public string Label => DetailColumnConfig.DisplayName(Id);
        public bool CanToggle => Id != DetailColumnId.Name;

        public bool Visible
        {
            get => _visible;
            set
            {
                if (_visible == value) return;
                _visible = Id == DetailColumnId.Name || value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Visible)));
            }
        }

        public double Width
        {
            get => _width;
            set
            {
                if (Math.Abs(_width - value) < 0.01) return;
                _width = Math.Clamp(double.IsFinite(value) ? value : DetailColumnConfig.DefaultWidth(Id), 40, 800);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Width)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public DetailColumnConfig ToConfig() => new() { Id = Id, Visible = Visible, Width = Width };
    }

    private readonly ObservableCollection<ColumnRow> _rows = new();
    public List<DetailColumnConfig> Result { get; private set; } = new();

    public DetailColumnsWindow(List<DetailColumnConfig> current)
    {
        InitializeComponent();
        LoadRows(current);
        ColumnList.ItemsSource = _rows;
        UpdateMoveButtons();
    }

    private void LoadRows(List<DetailColumnConfig> cols)
    {
        _rows.Clear();
        var normalized = DetailColumnConfig.Normalize(cols, RustyfilesBridge.LoadSettings().Columns);
        foreach (var c in normalized)
        {
            _rows.Add(new ColumnRow { Id = c.Id, Visible = c.Visible, Width = c.Width });
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateMoveButtons();

    private void UpdateMoveButtons()
    {
        int idx = ColumnList.SelectedIndex;
        // 0 番目（名前列）は常に先頭固定
        UpButton.IsEnabled = idx > 1;
        DownButton.IsEnabled = idx >= 1 && idx < _rows.Count - 1;
    }

    private void OnMoveUp(object sender, RoutedEventArgs e)
    {
        int idx = ColumnList.SelectedIndex;
        if (idx <= 1) return;
        _rows.Move(idx, idx - 1);
        ColumnList.SelectedIndex = idx - 1;
        UpdateMoveButtons();
    }

    private void OnMoveDown(object sender, RoutedEventArgs e)
    {
        int idx = ColumnList.SelectedIndex;
        if (idx < 1 || idx >= _rows.Count - 1) return;
        _rows.Move(idx, idx + 1);
        ColumnList.SelectedIndex = idx + 1;
        UpdateMoveButtons();
    }

    private void OnImportRustyfiles(object sender, RoutedEventArgs e)
    {
        RustyfilesBridge.InvalidateSettingsCache();
        var rf = RustyfilesBridge.LoadSettings().Columns;
        LoadRows(DetailColumnConfig.FromRustyfiles(rf));
        UpdateMoveButtons();
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        Result = _rows.Select(r => r.ToConfig()).ToList();
        DialogResult = true;
    }
}
