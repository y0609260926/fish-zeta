using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace FishZeta.Views;

/// <summary>
/// Virtualizing wrap panel implementing IScrollInfo for fixed-cell icon grids,
/// realizing only containers within the visible viewport (plus 1 overscan row).
/// </summary>
public sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(
        nameof(ItemWidth),
        typeof(double),
        typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(80.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight),
        typeof(double),
        typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(102.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty CenterHorizontallyProperty = DependencyProperty.Register(
        nameof(CenterHorizontally),
        typeof(bool),
        typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsArrange));

    private const int DefaultOverscanRows = 2;

    private System.Windows.Size _extent;
    private System.Windows.Size _viewport;
    private System.Windows.Point _offset;
    private int _lastItemsPerRow = 1;
    private int _lastTotalRows;
    private int _realizedFirstRow = -1;
    private int _realizedLastRow = -1;
    private int _effectiveOverscanRows = DefaultOverscanRows;
    private int _overscanWidenGeneration;

    /// <summary>
    /// Temporarily narrows overscan to 0 rows for the first arrival frame (e.g. expanding from rolled-up),
    /// then widens back to <see cref="DefaultOverscanRows"/> once rendering settles, preventing off-screen container builds
    /// from competing with opening frames.
    /// </summary>
    public void BeginArrivalOverscan()
    {
        _effectiveOverscanRows = 0;
        var generation = ++_overscanWidenGeneration;
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, () =>
        {
            if (_overscanWidenGeneration != generation)
                return;

            _effectiveOverscanRows = DefaultOverscanRows;
            InvalidateMeasure();
        });
    }

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    public bool CenterHorizontally
    {
        get => (bool)GetValue(CenterHorizontallyProperty);
        set => SetValue(CenterHorizontallyProperty, value);
    }

    internal int RealizedChildrenCount => InternalChildren.Count;
    internal int MeasurePassCount { get; private set; }

    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => _offset.X;
    public double VerticalOffset => _offset.Y;
    public ScrollViewer? ScrollOwner { get; set; }

    protected override System.Windows.Size MeasureOverride(System.Windows.Size availableSize)
    {
        MeasurePassCount++;
        // Accessing InternalChildren first is required by WPF to ensure ItemContainerGenerator is initialized.
        var children = InternalChildren;
        var itemsControl = ItemsControl.GetItemsOwner(this);
        var itemCount = itemsControl?.HasItems == true ? itemsControl.Items.Count : 0;

        var cellWidth = Math.Max(1.0, ItemWidth);
        var cellHeight = Math.Max(1.0, ItemHeight);
        var availWidth = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? Math.Max(cellWidth, _viewport.Width > 0 ? _viewport.Width : cellWidth)
            : availableSize.Width;
        var availHeight = double.IsInfinity(availableSize.Height)
            ? (_viewport.Height > 0 ? _viewport.Height : 400.0)
            : availableSize.Height;

        var itemsPerRow = Math.Max(1, (int)Math.Floor(availWidth / cellWidth));
        _lastItemsPerRow = itemsPerRow;
        var totalRows = itemCount == 0 ? 0 : (itemCount + itemsPerRow - 1) / itemsPerRow;
        _lastTotalRows = totalRows;
        var extentHeight = totalRows * cellHeight;
        var extentWidth = itemsPerRow * cellWidth;

        UpdateScrollInfo(new System.Windows.Size(extentWidth, extentHeight), new System.Windows.Size(availWidth, availHeight));

        if (itemCount == 0)
        {
            _realizedFirstRow = -1;
            _realizedLastRow = -1;
            CleanupAllChildren(itemsControl);
            return new System.Windows.Size(availWidth, 0);
        }

        var overscan = _effectiveOverscanRows;
        var firstRow = Math.Max(0, (int)Math.Floor(_offset.Y / cellHeight) - overscan);
        var lastRow = Math.Min(totalRows - 1, (int)Math.Floor((_offset.Y + availHeight) / cellHeight) + overscan);
        _realizedFirstRow = firstRow;
        _realizedLastRow = lastRow;
        var firstIndex = firstRow * itemsPerRow;
        var lastIndex = Math.Min(itemCount - 1, (lastRow + 1) * itemsPerRow - 1);

        var generator = ItemContainerGenerator;
        if (generator is null)
            return new System.Windows.Size(availWidth, Math.Min(availHeight, extentHeight));

        CleanUpOutsideRange(itemsControl, generator, children, firstIndex, lastIndex);

        var startPos = generator.GeneratorPositionFromIndex(firstIndex);
        var childIndex = startPos.Offset == 0 ? startPos.Index : startPos.Index + 1;
        var cellConstraint = new System.Windows.Size(cellWidth, cellHeight);

        using (generator.StartAt(startPos, GeneratorDirection.Forward, allowStartAtRealizedItem: true))
        {
            for (var itemIndex = firstIndex; itemIndex <= lastIndex; itemIndex++)
            {
                var child = generator.GenerateNext(out var newlyRealized) as UIElement;
                if (child is null)
                    continue;

                if (newlyRealized || VisualTreeHelper.GetParent(child) is null)
                {
                    if (childIndex >= InternalChildren.Count)
                        AddInternalChild(child);
                    else
                        InsertInternalChild(childIndex, child);

                    generator.PrepareItemContainer(child);
                }

                childIndex++;
                child.Measure(cellConstraint);
            }
        }

        return new System.Windows.Size(
            double.IsInfinity(availableSize.Width) ? extentWidth : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? extentHeight : availableSize.Height);
    }

    protected override System.Windows.Size ArrangeOverride(System.Windows.Size finalSize)
    {
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        if (generator is null || children.Count == 0)
            return finalSize;

        var cellWidth = Math.Max(1.0, ItemWidth);
        var cellHeight = Math.Max(1.0, ItemHeight);
        var itemsPerRow = Math.Max(1, _lastItemsPerRow);
        var horizontalOffset = CenterHorizontally
            ? Math.Max(0.0, (finalSize.Width - itemsPerRow * cellWidth) / 2.0)
            : 0.0;

        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            var itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (itemIndex < 0)
                continue;

            var row = itemIndex / itemsPerRow;
            var col = itemIndex % itemsPerRow;
            var x = horizontalOffset + col * cellWidth - _offset.X;
            var y = row * cellHeight - _offset.Y;
            child.Arrange(new Rect(x, y, cellWidth, cellHeight));
        }

        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
                RemoveRange(args.Position, args.ItemUICount);
                break;
            case NotifyCollectionChangedAction.Move:
                MoveRange(args.OldPosition, args.Position, args.ItemUICount);
                break;
            case NotifyCollectionChangedAction.Reset:
                _offset.X = 0;
                _offset.Y = 0;
                ScrollOwner?.InvalidateScrollInfo();
                break;
        }

        _realizedFirstRow = -1;
        _realizedLastRow = -1;
        InvalidateMeasure();
    }

    private void MoveRange(GeneratorPosition oldPosition, GeneratorPosition newPosition, int itemUICount)
    {
        if (itemUICount <= 0 || oldPosition.Offset != 0 || oldPosition.Index < 0
            || oldPosition.Index + itemUICount > InternalChildren.Count)
        {
            return;
        }

        var moved = new UIElement[itemUICount];
        for (var i = 0; i < itemUICount; i++)
            moved[i] = InternalChildren[oldPosition.Index + i];

        RemoveInternalChildRange(oldPosition.Index, itemUICount);

        if (newPosition.Offset == 0 && newPosition.Index >= 0)
        {
            var insertAt = Math.Min(newPosition.Index, InternalChildren.Count);
            for (var i = 0; i < moved.Length; i++)
                InsertInternalChild(insertAt + i, moved[i]);
        }
    }

    private void RemoveRange(GeneratorPosition position, int itemUICount)
    {
        if (itemUICount > 0 && position.Offset == 0 && position.Index >= 0 && position.Index + itemUICount <= InternalChildren.Count)
            RemoveInternalChildRange(position.Index, itemUICount);
    }

    private void CleanupAllChildren(ItemsControl? itemsControl)
    {
        if (InternalChildren.Count == 0)
            return;

        var generator = ItemContainerGenerator;
        if (generator is not null)
        {
            CleanUpOutsideRange(itemsControl, generator, InternalChildren, int.MaxValue, int.MinValue);
        }
        else
        {
            RemoveInternalChildRange(0, InternalChildren.Count);
        }
    }

    private void CleanUpOutsideRange(
        ItemsControl? itemsControl,
        IItemContainerGenerator generator,
        UIElementCollection children,
        int firstIndex,
        int lastIndex)
    {
        var isRecycling = itemsControl is not null
                          && GetVirtualizationMode(itemsControl) == VirtualizationMode.Recycling
                          && generator is IRecyclingItemContainerGenerator;
        var recyclingGen = isRecycling ? (IRecyclingItemContainerGenerator)generator : null;

        for (var i = children.Count - 1; i >= 0; i--)
        {
            var pos = new GeneratorPosition(i, 0);
            var itemIndex = generator.IndexFromGeneratorPosition(pos);
            if (itemIndex < firstIndex || itemIndex > lastIndex)
            {
                if (itemIndex >= 0)
                {
                    if (recyclingGen is not null)
                        recyclingGen.Recycle(pos, 1);
                    else
                        generator.Remove(pos, 1);
                }

                RemoveInternalChildRange(i, 1);
            }
        }
    }

    private void UpdateScrollInfo(System.Windows.Size extent, System.Windows.Size viewport)
    {
        var changed = _extent != extent || _viewport != viewport;
        _extent = extent;
        _viewport = viewport;

        var maxX = Math.Max(0, _extent.Width - _viewport.Width);
        if (_offset.X > maxX)
        {
            _offset.X = maxX;
            changed = true;
        }

        var maxY = Math.Max(0, _extent.Height - _viewport.Height);
        if (_offset.Y > maxY)
        {
            _offset.Y = maxY;
            changed = true;
        }

        if (changed)
            ScrollOwner?.InvalidateScrollInfo();
    }

    public void LineUp() => SetVerticalOffset(_offset.Y - 24);
    public void LineDown() => SetVerticalOffset(_offset.Y + 24);
    public void LineLeft() => SetHorizontalOffset(_offset.X - 24);
    public void LineRight() => SetHorizontalOffset(_offset.X + 24);
    public void PageUp() => SetVerticalOffset(_offset.Y - Math.Max(1, _viewport.Height));
    public void PageDown() => SetVerticalOffset(_offset.Y + Math.Max(1, _viewport.Height));
    public void PageLeft() => SetHorizontalOffset(_offset.X - Math.Max(1, _viewport.Width));
    public void PageRight() => SetHorizontalOffset(_offset.X + Math.Max(1, _viewport.Width));
    public void MouseWheelUp() => SetVerticalOffset(_offset.Y - 48);
    public void MouseWheelDown() => SetVerticalOffset(_offset.Y + 48);
    public void MouseWheelLeft() => SetHorizontalOffset(_offset.X - 48);
    public void MouseWheelRight() => SetHorizontalOffset(_offset.X + 48);

    public void SetHorizontalOffset(double offset)
    {
        var maxOffset = Math.Max(0, _extent.Width - _viewport.Width);
        var clamped = Math.Clamp(offset, 0, maxOffset);
        if (Math.Abs(clamped - _offset.X) < 0.01)
            return;

        _offset.X = clamped;
        InvalidateArrange();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public void SetVerticalOffset(double offset)
    {
        var maxOffset = Math.Max(0, _extent.Height - _viewport.Height);
        var clamped = Math.Clamp(offset, 0, maxOffset);
        if (Math.Abs(clamped - _offset.Y) < 0.01)
            return;

        _offset.Y = clamped;
        if (NeedsMeasureForVerticalOffset(clamped))
            InvalidateMeasure();
        else
            InvalidateArrange();
        ScrollOwner?.InvalidateScrollInfo();
    }

    private bool NeedsMeasureForVerticalOffset(double offsetY)
    {
        if (_lastTotalRows <= 0 || _realizedFirstRow < 0 || _realizedLastRow < 0 || _viewport.Height <= 0)
            return true;

        var cellHeight = Math.Max(1.0, ItemHeight);
        var overscan = _effectiveOverscanRows;
        var firstRow = Math.Max(0, (int)Math.Floor(offsetY / cellHeight) - overscan);
        var lastRow = Math.Min(_lastTotalRows - 1, (int)Math.Floor((offsetY + _viewport.Height) / cellHeight) + overscan);
        return firstRow != _realizedFirstRow || lastRow != _realizedLastRow;
    }

    public void ScrollToIndex(int index)
    {
        if (index >= 0)
            ScrollItemIndexIntoView(index);
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0)
            return;

        ScrollItemIndexIntoView(index);
    }

    private void ScrollItemIndexIntoView(int itemIndex)
    {
        var cellHeight = Math.Max(1.0, ItemHeight);
        var itemsPerRow = Math.Max(1, _lastItemsPerRow);
        var row = itemIndex / itemsPerRow;
        var top = row * cellHeight;
        var bottom = top + cellHeight;

        if (top < _offset.Y)
            SetVerticalOffset(top);
        else if (bottom > _offset.Y + _viewport.Height)
            SetVerticalOffset(bottom - _viewport.Height);
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        DependencyObject? current = visual;
        while (current is not null && !ReferenceEquals(VisualTreeHelper.GetParent(current), this))
            current = VisualTreeHelper.GetParent(current);

        if (current is UIElement element)
        {
            var index = InternalChildren.IndexOf(element);
            if (index >= 0 && ItemContainerGenerator is { } gen)
            {
                var itemIndex = gen.IndexFromGeneratorPosition(new GeneratorPosition(index, 0));
                if (itemIndex >= 0)
                    ScrollItemIndexIntoView(itemIndex);
            }
        }

        return rectangle;
    }
}
