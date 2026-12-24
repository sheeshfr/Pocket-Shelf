using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;

namespace PocketShelf.Controls;

public readonly record struct VirtualRange(
    int Columns,
    int TotalRows,
    int FirstRow,
    int LastRow,
    int FirstIndex,
    int LastIndex,
    double TotalHeight
);

public sealed class VirtualizedCardGrid : UserControl
{
    private readonly ScrollViewer _scroll;
    private readonly Canvas _canvas;
    private readonly Dictionary<int, Control> _realized = new();

    private IReadOnlyList<object> _items = Array.Empty<object>();
    private Func<object, Control>? _factory;
    private Control? _header;
    private bool _refreshQueued;

    public double CardWidth { get; set; } = 170;
    public double CardHeight { get; set; } = 255;
    public double GapX { get; set; } = 14;
    public double GapY { get; set; } = 16;
    public Thickness GridPadding { get; set; } = new Thickness(20, 10, 20, 24);
    public int OverscanRows { get; set; } = 2;
    public double HeaderSpacing { get; set; } = 18;

    public int RealizedCount => _realized.Count;

    public Control? Header
    {
        get => _header;
        set
        {
            if (ReferenceEquals(_header, value)) return;

            if (_header is not null)
            {
                _header.SizeChanged -= OnHeaderSizeChanged;
                _canvas.Children.Remove(_header);
            }

            _header = value;

            if (_header is not null)
            {
                _header.SizeChanged += OnHeaderSizeChanged;
                _canvas.Children.Insert(0, _header);
            }

            RefreshViewport();
        }
    }

    public VirtualizedCardGrid()
    {
        _canvas = new Canvas
        {
            ClipToBounds = false,
            Background = Brushes.Transparent
        };

        _scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _canvas
        };

        Content = _scroll;

        _scroll.ScrollChanged += (_, _) => RefreshViewport();
        _scroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ViewportProperty)
                RefreshViewport();
        };
        SizeChanged += (_, _) => RefreshViewport();
        AttachedToVisualTree += (_, _) => QueueViewportRefresh();
    }

    public void SetItems<T>(IReadOnlyList<T> items, Func<T, Control> cardFactory, bool resetScroll = false)
    {
        RemoveAllRealizedCards();

        if (items.Count == 0)
        {
            _items = Array.Empty<object>();
            _factory = null;
        }
        else
        {
            var boxed = new object[items.Count];
            for (int i = 0; i < items.Count; i++)
                boxed[i] = items[i]!;
            _items = boxed;
            _factory = obj => cardFactory((T)obj);
        }

        if (resetScroll)
            _scroll.Offset = Vector.Zero;

        RefreshViewport();
        QueueViewportRefresh();
    }

    public void Clear()
    {
        RemoveAllRealizedCards();
        _items = Array.Empty<object>();
        _factory = null;
        RefreshViewport();
    }

    public static VirtualRange ComputeVisibleRange(
        int itemCount,
        double viewportW,
        double viewportH,
        double scrollY,
        double gridOriginY,
        double cardW,
        double cardH,
        double gapX,
        double gapY,
        Thickness padding,
        int overscanRows)
    {
        double safeCardW = Math.Max(1, cardW);
        double safeCardH = Math.Max(1, cardH);
        double usableW = Math.Max(safeCardW, viewportW - padding.Left - padding.Right);
        int cols = Math.Max(1, (int)Math.Floor((usableW + gapX) / (safeCardW + gapX)));
        int totalRows = itemCount <= 0 ? 0 : (itemCount + cols - 1) / cols;
        double rowStride = safeCardH + gapY;
        double totalHeight = gridOriginY + (totalRows > 0 ? totalRows * rowStride - gapY : 0) + padding.Bottom;

        if (itemCount <= 0)
            return new VirtualRange(cols, 0, 0, -1, 0, -1, totalHeight);

        double relTop = scrollY - gridOriginY;
        double relBottom = scrollY + Math.Max(1, viewportH) - gridOriginY;
        int firstRow = Math.Max(0, (int)Math.Floor(relTop / rowStride) - Math.Max(0, overscanRows));
        int lastRow = Math.Min(totalRows - 1, (int)Math.Ceiling(relBottom / rowStride) + Math.Max(0, overscanRows));

        if (lastRow < firstRow)
            return new VirtualRange(cols, totalRows, 0, -1, 0, -1, totalHeight);

        int firstIdx = firstRow * cols;
        int lastIdx = Math.Min(itemCount - 1, (lastRow + 1) * cols - 1);
        return new VirtualRange(cols, totalRows, firstRow, lastRow, firstIdx, lastIdx, totalHeight);
    }

    public void RefreshViewport()
    {
        double viewportW = _scroll.Viewport.Width > 0
            ? _scroll.Viewport.Width
            : (_scroll.Bounds.Width > 0 ? _scroll.Bounds.Width : Bounds.Width);
        double viewportH = _scroll.Viewport.Height > 0
            ? _scroll.Viewport.Height
            : (_scroll.Bounds.Height > 0 ? _scroll.Bounds.Height : Bounds.Height);

        if (viewportW <= 1) viewportW = CardWidth + GridPadding.Left + GridPadding.Right;
        if (viewportH <= 1) viewportH = CardHeight * 2 + GapY + GridPadding.Top + GridPadding.Bottom;

        double usableW = Math.Max(CardWidth, viewportW - GridPadding.Left - GridPadding.Right);
        double gridOriginY = GridPadding.Top;

        if (_header is not null)
        {
            _header.Width = usableW;
            _header.Measure(new Size(usableW, double.PositiveInfinity));
            double headerH = _header.Bounds.Height > 0 ? _header.Bounds.Height : _header.DesiredSize.Height;
            Canvas.SetLeft(_header, GridPadding.Left);
            Canvas.SetTop(_header, GridPadding.Top);
            if (headerH > 0)
                gridOriginY = GridPadding.Top + Math.Ceiling(headerH) + HeaderSpacing;
        }

        double scrollY = Math.Max(0, _scroll.Offset.Y);
        VirtualRange range = ComputeVisibleRange(
            _items.Count,
            viewportW,
            viewportH,
            scrollY,
            gridOriginY,
            CardWidth,
            CardHeight,
            GapX,
            GapY,
            GridPadding,
            OverscanRows
        );

        _canvas.Width = Math.Max(1, viewportW);
        _canvas.Height = Math.Max(viewportH, range.TotalHeight);

        if (_factory is null || _items.Count == 0 || range.LastIndex < range.FirstIndex)
        {
            RemoveAllRealizedCards();
            return;
        }

        List<int>? toRemove = null;
        foreach (int idx in _realized.Keys)
        {
            if (idx < range.FirstIndex || idx > range.LastIndex)
            {
                toRemove ??= new List<int>();
                toRemove.Add(idx);
            }
        }
        if (toRemove is not null)
        {
            foreach (int idx in toRemove)
            {
                if (_realized.TryGetValue(idx, out Control? oldCtrl))
                {
                    _canvas.Children.Remove(oldCtrl);
                    _realized.Remove(idx);
                }
            }
        }

        double colStride = CardWidth + GapX;
        double rowStride = CardHeight + GapY;

        for (int idx = range.FirstIndex; idx <= range.LastIndex; idx++)
        {
            int row = idx / range.Columns;
            int col = idx % range.Columns;
            double x = GridPadding.Left + col * colStride;
            double y = gridOriginY + row * rowStride;

            if (_realized.TryGetValue(idx, out Control? existing))
            {
                Canvas.SetLeft(existing, x);
                Canvas.SetTop(existing, y);
            }
            else
            {
                Control ctrl = _factory(_items[idx]);
                ctrl.Width = CardWidth;
                ctrl.Height = CardHeight;
                Canvas.SetLeft(ctrl, x);
                Canvas.SetTop(ctrl, y);
                _canvas.Children.Add(ctrl);
                _realized[idx] = ctrl;
            }
        }
    }

    private void RemoveAllRealizedCards()
    {
        if (_realized.Count == 0) return;
        foreach (Control ctrl in _realized.Values)
            _canvas.Children.Remove(ctrl);
        _realized.Clear();
    }

    private void OnHeaderSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Height - e.PreviousSize.Height) > 0.5)
            RefreshViewport();
    }

    private void QueueViewportRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            RefreshViewport();
        }, DispatcherPriority.Render);
    }
}
