using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Fako.Controls;

/// <summary>A pixel-scrolling items host for uniformly sized fence tiles. Horizontal wraps
/// into rows (scroll down); Vertical wraps into columns (scroll right).</summary>
public sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty OrientationProperty = WrapPanel.OrientationProperty.AddOwner(
        typeof(VirtualizingWrapPanel), new FrameworkPropertyMetadata(Orientation.Horizontal, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public Orientation Orientation { get => (Orientation)GetValue(OrientationProperty); set => SetValue(OrientationProperty, value); }
    private bool Rows => Orientation == Orientation.Horizontal;
    private Size _cell = new(1, 1), _extent, _viewport;
    private double _offset;
    private int _perLine = 1, _pendingIndex = -1;

    public int FirstRealizedIndex { get; private set; } = -1;
    public int LastRealizedIndex { get; private set; } = -1;

    protected override Size MeasureOverride(Size availableSize)
    {
        // Accessing InternalChildren connects the panel to its generator.
        var children = InternalChildren;
        int count = ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;
        if (count > 0)
        {
            // The template sets the width and reserves the label height. Measure an actual
            // tile (including style padding/margins) so font, view and DPI changes reflow it.
            if (children.Count == 0) Realize(0, 0);
            children[0].Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var desired = children[0].DesiredSize;
            _cell = new Size(Math.Max(1, desired.Width), Math.Max(1, desired.Height));
        }
        var viewport = new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : _cell.Width,
                                double.IsFinite(availableSize.Height) ? availableSize.Height : _cell.Height);
        double breadth = Rows ? viewport.Width / _cell.Width : viewport.Height / _cell.Height;
        _perLine = (int)Math.Clamp(Math.Floor(breadth), 1, Math.Max(1, count));
        int lines = count == 0 ? 0 : 1 + (count - 1) / _perLine;
        var extent = Rows ? new Size(_perLine * _cell.Width, lines * _cell.Height)
                          : new Size(lines * _cell.Width, _perLine * _cell.Height);
        if (count == 0) extent = new Size();
        bool changed = viewport != _viewport || extent != _extent;
        _viewport = viewport;
        _extent = extent;
        double offset = Math.Clamp(_offset, 0, MaxOffset);
        if (_pendingIndex >= 0 && _pendingIndex < count && ViewLength > 0)
            offset = OffsetForIndex(_pendingIndex, offset);
        if (ViewLength > 0) _pendingIndex = -1;
        changed |= _offset != offset;
        _offset = offset;
        if (changed) ScrollOwner?.InvalidateScrollInfo();

        int first = -1, last = -1;
        if (count > 0 && viewport.Width > 0 && viewport.Height > 0)
        {
            int firstLine = Math.Max(0, (int)Math.Floor(offset / LineSize) - 1);
            long endLine = Math.Min(lines, (long)Math.Ceiling((offset + ViewLength) / LineSize) + 1);
            first = firstLine * _perLine;
            last = (int)Math.Min(count - 1L, endLine * _perLine - 1);
        }
        RecycleOutside(first, last);
        if (first >= 0) Realize(first, last);
        FirstRealizedIndex = first;
        LastRealizedIndex = last;
        foreach (UIElement child in children) child.Measure(_cell);
        return viewport;
    }

    private void RecycleOutside(int first, int last)
    {
        var generator = ItemContainerGenerator;
        for (int i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var pos = new GeneratorPosition(i, 0);
            int index = generator.IndexFromGeneratorPosition(pos);
            if (first >= 0 && index >= first && index <= last) continue;
            if (generator is IRecyclingItemContainerGenerator recycling) recycling.Recycle(pos, 1);
            else generator.Remove(pos, 1);
            RemoveInternalChildRange(i, 1);
        }
    }

    private void Realize(int first, int last)
    {
        var generator = ItemContainerGenerator;
        var start = generator.GeneratorPositionFromIndex(first);
        int slot = start.Offset == 0 ? start.Index : start.Index + 1;
        using (generator.StartAt(start, GeneratorDirection.Forward, true))
        {
            for (int index = first; index <= last; index++, slot++)
            {
                var child = (UIElement)generator.GenerateNext(out bool isNew);
                // GenerateNext can return an unparented recycled container as well
                // as one already at this position; only the latter is prepared.
                if (!isNew && slot < InternalChildren.Count && ReferenceEquals(InternalChildren[slot], child)) continue;
                InsertInternalChild(slot, child);
                generator.PrepareItemContainer(child);
            }
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int index = FirstRealizedIndex + i;
            int line = index / _perLine, slot = index % _perLine;
            var point = Rows ? new Point(slot * _cell.Width, line * _cell.Height - _offset)
                             : new Point(line * _cell.Width - _offset, slot * _cell.Height);
            InternalChildren[i].Arrange(new Rect(point, _cell));
        }
        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        // The generator already unlinked these containers. Keep its positions aligned
        // with our visual children before the next measure (including filtered views).
        if (args.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Move
            && args.ItemUICount > 0)
        {
            int start = args.Action == NotifyCollectionChangedAction.Move ? args.OldPosition.Index : args.Position.Index;
            RemoveInternalChildRange(start, args.ItemUICount);
        }
        FirstRealizedIndex = LastRealizedIndex = -1;
        InvalidateMeasure();
    }

    private double LineSize => Rows ? _cell.Height : _cell.Width;
    private double ViewLength => Rows ? ViewportHeight : ViewportWidth;
    private double MaxOffset => Math.Max(0, (Rows ? ExtentHeight : ExtentWidth) - ViewLength);

    private double Reveal(double start, double length, double current)
    {
        // Align the nearest edge; an oversized cell covering the viewport is already visible.
        double end = start + length, viewEnd = current + ViewLength;
        if (start < current && end < viewEnd) return Math.Clamp(start, 0, MaxOffset);
        if (end > viewEnd && start > current) return Math.Clamp(length > ViewLength ? start : end - ViewLength, 0, MaxOffset);
        return current;
    }

    private double OffsetForIndex(int index, double current) => Reveal(index / _perLine * LineSize, LineSize, current);

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0 || index >= (ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0)) return;
        _pendingIndex = index;
        InvalidateMeasure();
        UpdateLayout(); // ListBox navigation may request the container immediately afterwards.
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (rectangle.IsEmpty || visual == null || !IsAncestorOf(visual)) return Rect.Empty;
        var bounds = visual.TransformToAncestor(this).TransformBounds(rectangle);
        double old = _offset;
        SetOffset(Reveal((Rows ? bounds.Y : bounds.X) + old, Rows ? bounds.Height : bounds.Width, old));
        bounds.Offset(Rows ? 0 : old - _offset, Rows ? old - _offset : 0);
        bounds.Intersect(new Rect(_viewport));
        return bounds;
    }

    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public ScrollViewer? ScrollOwner { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => Rows ? 0 : _offset;
    public double VerticalOffset => Rows ? _offset : 0;

    private void SetOffset(double value)
    {
        if (double.IsNaN(value)) return;
        value = Math.Clamp(value, 0, MaxOffset);
        if (value == _offset) return;
        _offset = value;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public void SetHorizontalOffset(double offset) { if (!Rows) SetOffset(offset); }
    public void SetVerticalOffset(double offset) { if (Rows) SetOffset(offset); }
    public void LineLeft() => SetHorizontalOffset(HorizontalOffset - 16);
    public void LineRight() => SetHorizontalOffset(HorizontalOffset + 16);
    public void LineUp() => SetVerticalOffset(VerticalOffset - 16);
    public void LineDown() => SetVerticalOffset(VerticalOffset + 16);
    public void PageLeft() => SetHorizontalOffset(HorizontalOffset - ViewportWidth);
    public void PageRight() => SetHorizontalOffset(HorizontalOffset + ViewportWidth);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    private double WheelStep => SystemParameters.WheelScrollLines < 0 ? ViewLength : 16d * SystemParameters.WheelScrollLines;
    public void MouseWheelLeft() => SetHorizontalOffset(HorizontalOffset - WheelStep);
    public void MouseWheelRight() => SetHorizontalOffset(HorizontalOffset + WheelStep);
    public void MouseWheelUp() => SetOffset(_offset - WheelStep);
    public void MouseWheelDown() => SetOffset(_offset + WheelStep);
}
