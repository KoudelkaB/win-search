using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;

namespace HexEditor;

/// <summary>One scrolling surface for both panes. Layout uses aligned cells, selection
/// and editing use real file offsets. Only visible bytes are read and drawn.</summary>
public sealed class HexView : Control
{
    const int Row = 23, Header = 29;
    static readonly Typeface Mono = new("Consolas, DejaVu Sans Mono, Liberation Mono, monospace");
    sealed record Palette(IBrush Text, IBrush Muted, IBrush Ascii, IBrush Stripe, IBrush Line,
        IBrush Selected, IBrush Match, IBrush MatchText, IBrush Added, IBrush Modified);

    static readonly Palette Light = new(
        Brush.Parse("#192F43"), Brush.Parse("#526A80"), Brush.Parse("#196165"), Brush.Parse("#F5F8FB"),
        Brush.Parse("#CDD9E4"), Brush.Parse("#A6D8F7"), Brush.Parse("#FFE492"), Brush.Parse("#583F00"),
        Brush.Parse("#C2EED9"), Brush.Parse("#FFD6B5"));
    static readonly Palette Dark = new(
        Brush.Parse("#D9E4F0"), Brush.Parse("#8296B0"), Brush.Parse("#90BFC1"), Brush.Parse("#121925"),
        Brush.Parse("#2B3748"), Brush.Parse("#265E91"), Brush.Parse("#71591F"), Brushes.Khaki,
        Brush.Parse("#1C553E"), Brush.Parse("#733F29"));

    static readonly Pen LightCursor = new(Brush.Parse("#0052A3"), 2);
    static readonly Pen DarkCursor = new(Brush.Parse("#87DFFF"), 2);

    public HexView() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    readonly Dictionary<(string, IBrush), FormattedText> glyphs = [];
    readonly Page left = new(), right = new();
    ScrollBar? scroll;
    bool dragging;
    long anchor, cursor;
    internal bool Second { get; private set; }
    internal bool IsAscii { get; private set; }
    internal long Start => Math.Min(anchor, cursor);
    internal long Count => Active?.Length > 0 ? Math.Abs(anchor - cursor) + 1 : 0;
    internal Version? Active => Second ? right.Data : left.Data;
    internal Alignment Map { get; private set; } = Alignment.ByOffset(0, 0);
    internal event Action? SelectionChanged;
    internal event Action<string>? Error;
    double PaneWidth => Bounds.Width / (right.Data == null ? 1 : 2);
    int Digits => Math.Max(8, Math.Max(left.Data?.Length ?? 0, right.Data?.Length ?? 0).ToString("X").Length);
    int HexX => 30 + Digits * 8;
    int Columns => ColumnsFor(PaneWidth);
    int ColumnsFor(double width) => width >= HexX + 32 * 34 + 22 ? 32 : width >= HexX + 16 * 34 + 22 ? 16 : 8;
    double HexStep => Math.Clamp((PaneWidth - HexX - 20) / Columns - 10, 18, 30);
    double AsciiX => HexX + Columns * HexStep + 10;
    int Rows => Math.Max(1, (int)((Bounds.Height - Header) / Row));
    long First => (long)(scroll?.Value ?? 0) * Columns;

    sealed class Page
    {
        public Version? Data;
        public Hits? Hits;
        readonly byte[] buffer = new byte[8192];
        long start;
        int length;
        public void Set(Version? version)
        {
            Data = version;
            Hits = null;
            length = 0;
        }

        public byte At(long offset)
        {
            if (offset < start || offset >= start + length)
            {
                start = offset / buffer.Length * buffer.Length;
                length = Data!.Read(start, buffer);
            }
            return buffer[(int)(offset - start)];
        }
    }

    internal void Attach(ScrollBar bar)
    {
        scroll = bar;
        bar.ValueChanged += (_, _) => InvalidateVisual();
        SizeChanged += (_, e) =>
        {
            double previousWidth = e.PreviousSize.Width / (right.Data == null ? 1 : 2);
            long first = (long)bar.Value * ColumnsFor(previousWidth);
            UpdateScroll();
            bar.Value = first / Columns;
        };
    }

    internal void SetData(Version? a, Version? b)
    {
        left.Set(a);
        right.Set(b);
        Map = Alignment.ByOffset(a?.Length ?? 0, b?.Length ?? 0);
        UpdateScroll();
        InvalidateVisual();
    }

    internal void SetAlignment(Alignment map)
    {
        long offset = Map.Offset(First, false);
        Map = map;
        UpdateScroll();
        if (offset >= 0) scroll!.Value = Map.Cell(offset, false) / Columns;
        InvalidateVisual();
    }

    internal void SetHits(Hits? a, Hits? b)
    {
        left.Hits = a;
        right.Hits = b;
        InvalidateVisual();
    }

    void UpdateScroll()
    {
        if (scroll == null) return;
        scroll.Maximum = Math.Max(0, (Map.Length + Columns - 1) / Columns - Rows);
        scroll.ViewportSize = Rows;
        scroll.SmallChange = 1;
        scroll.LargeChange = Rows;
        InvalidateVisual();
    }

    internal void SelectBytes(bool second, long offset, long count = 1, bool reveal = true)
    {
        Second = second && right.Data != null;
        long last = Math.Max(0, (Active?.Length ?? 0) - 1);
        anchor = Math.Clamp(offset, 0, last);
        cursor = anchor + Math.Min(last - anchor, Math.Max(0, count - 1));
        Changed(reveal ? anchor : null);
    }

    void Changed(long? reveal)
    {
        if (reveal is long offset && scroll != null)
        {
            long cell = Map.Cell(offset, Second);
            if (cell < First || cell >= First + Columns * Rows)
                scroll.Value = Math.Max(0, cell / Columns - Rows / 3);
        }
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (left.Data == null) return;
        try
        {
            var colors = ActualThemeVariant == ThemeVariant.Dark ? Dark : Light;
            DrawPane(context, false, left, right, colors);
            if (right.Data != null)
            {
                context.FillRectangle(colors.Line, new Rect(PaneWidth, 0, 1, Bounds.Height));
                DrawPane(context, true, right, left, colors);
            }
        }
        catch (IOException e) { Error?.Invoke(e.Message); }
    }

    void DrawPane(DrawingContext dc, bool second, Page page, Page other, Palette colors)
    {
        double origin = second ? PaneWidth : 0;
        long focusCell = Count == 1 && other.Data != null ? Map.Cell(Start, Second) : -1;
        var outline = colors == Dark ? DarkCursor : LightCursor;
        void Write(string text, double x, double y, IBrush brush, bool cache = true)
        {
            if (!glyphs.TryGetValue((text, brush), out var glyph))
            {
                glyph = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Mono, 13, brush);
                if (cache) glyphs.Add((text, brush), glyph);
            }
            dc.DrawText(glyph, new Point(origin + x, y));
        }
        Write("Offset", 14, 6, colors.Muted);
        Write("ASCII", AsciiX, 6, colors.Muted);
        for (int i = 0; i < Columns; i++) Write(i.ToString("X2"), HexX + HexStep * i, 6, colors.Muted);
        dc.FillRectangle(colors.Line, new Rect(origin, Header - 1, PaneWidth, 1));
        for (int row = 0; row <= Rows; row++)
        {
            long first = First + row * Columns;
            if (first >= Map.Length) break;
            int y = Header + row * Row;
            if (row % 2 == 1) dc.FillRectangle(colors.Stripe, new Rect(origin + 1, y, PaneWidth - 1, Row));
            bool address = false;
            for (int i = 0; i < Columns && first + i < Map.Length; i++)
            {
                long offset = Map.Offset(first + i, second);
                double x = HexX + HexStep * i, ascii = AsciiX + 10 * i;
                bool focused = first + i == focusCell;
                if (offset < 0)
                {
                    if (focused) dc.DrawRectangle(null, outline, new Rect(origin + x - 2, y + 1, HexStep - 1, Row - 2));
                    Write("··", x, y + 3, colors.Muted);
                    continue;
                }
                if (!address)
                {
                    Write(offset.ToString("X" + Digits), 14, y + 3, colors.Muted, false);
                    address = true;
                }
                byte value = page.At(offset);
                long peer = Map.Offset(first + i, !second);
                IBrush? diff = other.Data == null ? null : peer < 0 ? colors.Added : other.At(peer) != value ? colors.Modified : null;
                bool selected = Second == second && offset >= Start && offset - Start < Count;
                bool hit = page.Hits?.Contains(offset) == true;
                var background = selected ? colors.Selected : hit ? colors.Match : diff;
                if (background != null)
                {
                    dc.FillRectangle(background, new Rect(origin + x - 2, y, HexStep - 1, Row));
                    dc.FillRectangle(background, new Rect(origin + ascii - 1, y, 10, Row));
                    if (diff != null && background != diff)
                        dc.FillRectangle(diff, new Rect(origin + x - 2, y + Row - 3, HexStep - 1, 3));
                }
                // Keep the corresponding byte easy to find even in a screen full of differences.
                if (focused)
                {
                    dc.DrawRectangle(null, outline, new Rect(origin + x - 2, y + 1, HexStep - 1, Row - 2));
                    dc.DrawRectangle(null, outline, new Rect(origin + ascii - 1, y + 1, 10, Row - 2));
                }
                Write(value.ToString("X2"), x, y + 3, hit ? colors.MatchText : colors.Text);
                Write(value is >= 32 and <= 126 ? ((char)value).ToString() : ".", ascii, y + 3, selected ? colors.Text : colors.Ascii);
            }
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (scroll != null) scroll.Value = Math.Clamp(scroll.Value - e.Delta.Y * 3, 0, scroll.Maximum);
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var point = e.GetPosition(this);
        if (point.Y < Header || left.Data == null) return;
        Focus();
        bool second = point.X >= PaneWidth && right.Data != null;
        bool extend = second == Second && e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        double x = point.X - (second ? PaneWidth : 0);
        IsAscii = x >= AsciiX - 3;
        if (!Pick(point, second, extend)) return;
        dragging = true;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    bool Pick(Point point, bool second, bool extend)
    {
        double x = point.X - (second ? PaneWidth : 0);
        int column = IsAscii ? (int)((x - AsciiX + 1) / 10) : (int)((x - HexX + 2) / HexStep);
        long cell = First + Math.Max(0, (int)((point.Y - Header) / Row)) * Columns + Math.Clamp(column, 0, Columns - 1);
        long offset = Map.Offset(Math.Min(cell, Map.Length - 1), second);
        if (offset < 0) return false;
        Second = second;
        if (!extend) anchor = offset;
        cursor = offset;
        Changed(offset);
        return true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (dragging) Pick(e.GetPosition(this), Second, true);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        dragging = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) => dragging = false;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Active == null || Active.Length == 0) return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (ctrl && e.Key == Key.A)
        {
            SelectBytes(Second, 0, Active.Length);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key is Key.Up or Key.Down) return;
        long? move = e.Key switch
        {
            Key.Left => cursor - 1, Key.Right => cursor + 1,
            Key.Down => cursor + Columns, Key.Up => cursor - Columns,
            Key.PageDown => cursor + Rows * Columns, Key.PageUp => cursor - Rows * Columns,
            Key.Home => 0, Key.End => Active.Length - 1,
            _ => null
        };
        if (move == null) return;
        cursor = Math.Clamp(move.Value, 0, Active.Length - 1);
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift)) anchor = cursor;
        Changed(cursor);
        e.Handled = true;
    }
}
