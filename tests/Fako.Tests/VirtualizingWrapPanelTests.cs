using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Fako.Controls;
using Xunit;

namespace Fako.Tests;

public class VirtualizingWrapPanelTests
{
    [Theory]
    [InlineData(Orientation.Horizontal)]
    [InlineData(Orientation.Vertical)]
    public void ScrollIntoViewRealizesAndRecyclesOnlyViewport(Orientation orientation) => OnSta(() =>
    {
        bool rows = orientation == Orientation.Horizontal;
        var items = Enumerable.Range(0, 10_000).Select(i => i.ToString()).ToArray();
        var list = CreateList(orientation, items);
        Layout(list);
        var panel = FindPanel(list)!;
        Assert.NotNull(panel);
        Assert.NotNull(panel.ScrollOwner); // ScrollViewer delegates rather than measuring the entire canvas.
        int perLine = Math.Max(1, (int)(rows ? panel.ViewportWidth / 50 : panel.ViewportHeight / 25));
        double line = rows ? 25 : 50;
        int maxChildren = perLine * ((int)Math.Ceiling((rows ? panel.ViewportHeight : panel.ViewportWidth) / line) + 3);
        Assert.Equal(Math.Ceiling(items.Length / (double)perLine) * line, rows ? panel.ExtentHeight : panel.ExtentWidth);
        Assert.Equal(0, panel.FirstRealizedIndex);
        var before = Children(panel);
        Assert.InRange(before.Length, 1, maxChildren);
        Assert.Null(list.ItemContainerGenerator.ContainerFromIndex(items.Length - 1));

        list.SelectedIndex = items.Length - 1;
        list.ScrollIntoView(items[^1]);
        Layout(list);
        Assert.Equal(items.Length - 1, panel.LastRealizedIndex);
        Assert.Null(list.ItemContainerGenerator.ContainerFromIndex(0));
        var last = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(items.Length - 1));
        Assert.True(last.IsSelected);
        Assert.InRange(Children(panel).Length, 1, maxChildren);
        Assert.NotEmpty(before.Intersect(Children(panel))); // not merely discarding old containers
        var bounds = last.TransformToAncestor(panel).TransformBounds(new Rect(last.RenderSize));
        Assert.InRange(rows ? bounds.Bottom : bounds.Right, line, (rows ? panel.ViewportHeight : panel.ViewportWidth) + 0.01);

        if (rows) panel.SetVerticalOffset(double.NegativeInfinity); else panel.SetHorizontalOffset(double.NegativeInfinity);
        Layout(list);
        Assert.Equal(0, panel.FirstRealizedIndex);
        Assert.False(((ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0)).IsSelected);
        Assert.Equal(items[^1], list.SelectedItem);
    });

    [Fact]
    public void ResizeAndCollectionChangesReflowAndClampOffset() => OnSta(() =>
    {
        var items = new ObservableCollection<string>(Enumerable.Range(0, 2000).Select(i => $"Item {i}"));
        var list = CreateList(Orientation.Horizontal, items);
        Layout(list);
        var panel = FindPanel(list)!;
        double oldHeight = panel.ExtentHeight;
        Layout(list, 640);
        Assert.True(panel.ExtentHeight < oldHeight);
        panel.SetVerticalOffset(double.PositiveInfinity);
        Layout(list, 640);
        Assert.Equal(items.Count - 1, panel.LastRealizedIndex);
        items.RemoveAt(items.Count - 1);
        items.Move(items.Count - 1, 0);
        items.Insert(0, "New");
        Layout(list, 640);
        var container = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(items.Count - 1));
        Assert.Equal(items[^1], container.Content);
        list.Items.Filter = it => it.Equals("New");
        Layout(list, 640);
        Assert.Equal(0, panel.VerticalOffset);
        Assert.Equal(0, panel.LastRealizedIndex);
        Assert.Single(Children(panel));
        items.Clear();
        Layout(list, 640);
        Assert.Equal(-1, panel.FirstRealizedIndex);
        Assert.Empty(Children(panel));
    });

    private static ListBox CreateList(Orientation orientation, System.Collections.IEnumerable source)
    {
        var host = new FrameworkElementFactory(typeof(VirtualizingWrapPanel));
        host.SetValue(VirtualizingWrapPanel.OrientationProperty, orientation);
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(FrameworkElement.WidthProperty, 50d));
        style.Setters.Add(new Setter(FrameworkElement.HeightProperty, 25d));
        var list = new ListBox
        {
            ItemsPanel = new ItemsPanelTemplate(host),
            ItemContainerStyle = style,
            ItemsSource = source,
            // テーマの ListBox テンプレートは Application の無いテストホストで解決されないため、
            // ScrollViewer + ItemsPresenter だけを持つ最小のテンプレートを明示する。
            Template = new ControlTemplate(typeof(ListBox))
            {
                VisualTree = CreateScrollHost(),
            },
        };
        ScrollViewer.SetCanContentScroll(list, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, orientation == Orientation.Vertical ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, orientation == Orientation.Horizontal ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        return list;
    }

    private static FrameworkElementFactory CreateScrollHost()
    {
        var scroll = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ScrollViewer");
        scroll.SetValue(ScrollViewer.CanContentScrollProperty, true);
        scroll.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        scroll.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        scroll.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        return scroll;
    }

    private static void Layout(ListBox list, int width = 320)
    {
        var size = new Size(width, 160);
        list.Measure(size);
        list.Arrange(new Rect(size));
        list.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        list.UpdateLayout();
    }

    private static VirtualizingWrapPanel? FindPanel(DependencyObject root)
    {
        if (root is VirtualizingWrapPanel found) return found;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindPanel(VisualTreeHelper.GetChild(root, i)) is { } panel) return panel;
        return null;
    }

    private static DependencyObject[] Children(DependencyObject panel) => Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(panel))
        .Select(i => VisualTreeHelper.GetChild(panel, i)).ToArray();

    private static void OnSta(Action test)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        error?.Throw();
    }
}
