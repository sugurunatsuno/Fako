using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Fako;

/// <summary>
/// 更新後に初めて起動したとき、埋め込みリソースの CHANGELOG.md を表示する「What's New」ウィンドウ。
/// </summary>
public partial class ChangelogWindow : Window
{
    private const string ResourceName = "Fako.CHANGELOG.md";

    public ChangelogWindow()
    {
        InitializeComponent();
        // ドキュメントタイトル（CHANGELOG.md 先頭の "# " 行）はパーサーでスキップするため、
        // ここにバージョンを含めて表示すれば二重表示にならない
        HeaderText.Text = $"Fako {UpdateService.CurrentVersion} の新機能";
        Loaded += (_, _) => LoadChangelog();
    }

    private void LoadChangelog()
    {
        string? markdown = ReadChangelog();
        if (markdown is null)
        {
            ContentPanel.Children.Add(new TextBlock
            {
                Text = "変更履歴を読み込めませんでした。",
                Opacity = 0.7,
                Margin = new Thickness(0, 8, 0, 0),
            });
            return;
        }
        foreach (var row in ChangelogParser.Parse(markdown)) ContentPanel.Children.Add(ToElement(row));
    }

    /// <summary>パース結果の 1 行を WPF 要素に変換する。</summary>
    private static UIElement ToElement(ChangelogRow row) => row.Kind switch
    {
        ChangelogRowKind.Heading1 => Heading(row.Text, 18, 4),
        ChangelogRowKind.Heading2 => Heading(row.Text, 15, 14),
        ChangelogRowKind.Heading3 => Heading(row.Text, 13, 6),
        ChangelogRowKind.Bullet => Bullet(row.Text),
        ChangelogRowKind.Paragraph => Paragraph(row.Text),
        _ => Spacer(4),
    };

    private static string? ReadChangelog()
    {
        try
        {
            using var stream = typeof(ChangelogWindow).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null) return null;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            Log.Error("変更履歴の読み込みに失敗", ex);
            return null;
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private static TextBlock Heading(string text, double size, int top) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, top, 0, 2),
        TextWrapping = TextWrapping.Wrap,
    };

    /// <summary>
    /// 箇条書き。記号用の固定幅列と本文用の可変幅列の 2 列 Grid にすることで、
    /// 折り返し 2 行目が "•" の真下ではなく本文の左端に揃う（ぶら下げインデント）。
    /// </summary>
    private static FrameworkElement Bullet(string text)
    {
        var body = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(body, 1);
        var grid = new Grid
        {
            Margin = new Thickness(14, 1, 0, 1),
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = new GridLength(14) },
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
            },
        };
        grid.Children.Add(new TextBlock { Text = "•", VerticalAlignment = VerticalAlignment.Top });
        grid.Children.Add(body);
        return grid;
    }

    private static FrameworkElement Paragraph(string text) => new TextBlock
    {
        Text = text,
        Margin = new Thickness(0, 2, 0, 2),
        TextWrapping = TextWrapping.Wrap,
    };

    private static FrameworkElement Spacer(double height) => new Border
    {
        Height = height,
        Margin = new Thickness(0),
    };
}
