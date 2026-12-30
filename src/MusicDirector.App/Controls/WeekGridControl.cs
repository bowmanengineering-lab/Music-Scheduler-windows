using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace MusicDirector.App.Controls;

public sealed record ClockSwatch(string Id, string Name, string Color);

/// <summary>The 7×24 week grid: paint a rectangle of cells with the selected clock (or erase),
/// click a day header to fill the day, click an hour label to fill the row. The pressed cell is
/// painted at once and the rectangle is committed on release, or if capture is lost mid-drag, so
/// a paint is never thrown away.</summary>
public sealed class WeekGridControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<string?>?> SlotsProperty = AvaloniaProperty.Register<WeekGridControl, IReadOnlyList<string?>?>(nameof(Slots));
    public static readonly StyledProperty<IReadOnlyList<ClockSwatch>?> ClocksProperty = AvaloniaProperty.Register<WeekGridControl, IReadOnlyList<ClockSwatch>?>(nameof(Clocks));
    public static readonly StyledProperty<string?> BrushClockIdProperty = AvaloniaProperty.Register<WeekGridControl, string?>(nameof(BrushClockId));
    public static readonly StyledProperty<IBrush?> EmptyBrushProperty = AvaloniaProperty.Register<WeekGridControl, IBrush?>(nameof(EmptyBrush));
    public static readonly StyledProperty<bool> SelectModeProperty = AvaloniaProperty.Register<WeekGridControl, bool>(nameof(SelectMode));
    public static readonly StyledProperty<IBrush?> LabelBrushProperty = AvaloniaProperty.Register<WeekGridControl, IBrush?>(nameof(LabelBrush));

    public IReadOnlyList<string?>? Slots { get => GetValue(SlotsProperty); set => SetValue(SlotsProperty, value); }
    public IReadOnlyList<ClockSwatch>? Clocks { get => GetValue(ClocksProperty); set => SetValue(ClocksProperty, value); }
    /// <summary>Clock to paint with; null paints "erase".</summary>
    public string? BrushClockId { get => GetValue(BrushClockIdProperty); set => SetValue(BrushClockIdProperty, value); }
    public IBrush? EmptyBrush { get => GetValue(EmptyBrushProperty); set => SetValue(EmptyBrushProperty, value); }
    /// <summary>The Select tool: pressing or dragging selects hours and paints nothing; Delete or Backspace then clears the selected hours.</summary>
    public bool SelectMode { get => GetValue(SelectModeProperty); set => SetValue(SelectModeProperty, value); }
    public IBrush? LabelBrush { get => GetValue(LabelBrushProperty); set => SetValue(LabelBrushProperty, value); }

    /// <summary>(day0, day1, hour0, hour1) inclusive, already normalised.</summary>
    public event Action<int, int, int, int>? RangePainted;
    /// <summary>The Delete key was pressed over a selection: (day0, day1, hour0, hour1) inclusive.</summary>
    public event Action<int, int, int, int>? RangeErased;
    public event Action<int>? DayClicked;
    public event Action<int>? HourClicked;
    /// <summary>The pointer is above (negative) or below (positive) the control while painting: the host scrolls.</summary>
    public event Action<double>? AutoScrollRequested;

    private const double LabelW = 44, HeaderH = 24;
    private static readonly string[] Days = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
    private (int Day, int Hour)? _anchor, _corner;
    private bool _painting;
    private (int D0, int D1, int H0, int H1)? _selected;
    public void ClearSelection() { _selected = null; InvalidateVisual(); }

    static WeekGridControl()
    {
        AffectsRender<WeekGridControl>(SelectModeProperty, SlotsProperty, ClocksProperty, BrushClockIdProperty, EmptyBrushProperty, LabelBrushProperty);
    }

    public WeekGridControl() { ThemeWatch.Attach(this); Cursor = new Cursor(StandardCursorType.Cross); ClipToBounds = true; Focusable = true; }

    public void Refresh() => InvalidateVisual();

    private double CellW => Math.Max(10, (Bounds.Width - LabelW) / 7);
    private double CellH => Math.Max(10, (Bounds.Height - HeaderH) / 24);

    private static string HourLabel(int h) => h == 0 ? "12AM" : h < 12 ? $"{h}AM" : h == 12 ? "12PM" : $"{h - 12}PM";

    private (int Day, int Hour)? HitCell(Point p)
    {
        if (p.X < LabelW || p.Y < HeaderH) return null;
        int d = (int)((p.X - LabelW) / CellW), h = (int)((p.Y - HeaderH) / CellH);
        if (d < 0 || d > 6 || h < 0 || h > 23) return null;
        return (d, h);
    }

    private (int Day, int Hour) ClampCell(Point p) =>
        (Math.Clamp((int)((p.X - LabelW) / CellW), 0, 6), Math.Clamp((int)((p.Y - HeaderH) / CellH), 0, 23));

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var p = e.GetPosition(this);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (p.Y < HeaderH && p.X >= LabelW)
        {
            int d = (int)((p.X - LabelW) / CellW);
            if (d is >= 0 and <= 6) DayClicked?.Invoke(d);
            return;
        }
        if (p.X < LabelW && p.Y >= HeaderH)
        {
            int h = (int)((p.Y - HeaderH) / CellH);
            if (h is >= 0 and <= 23) HourClicked?.Invoke(h);
            return;
        }
        var cell = HitCell(p);
        if (cell is null) return;
        _anchor = _corner = cell; _painting = true;
        Focus();
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (!_painting) { ToolTip.SetTip(this, NameAt(e.GetPosition(this))); return; }
        var p = e.GetPosition(this);
        var c = ClampCell(p);
        if (_corner != c) { _corner = c; InvalidateVisual(); }
        if (p.Y < 0) AutoScrollRequested?.Invoke(p.Y);
        else if (p.Y > Bounds.Height) AutoScrollRequested?.Invoke(p.Y - Bounds.Height);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (!_painting) return;
        _corner = ClampCell(e.GetPosition(this));
        Commit();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    /// <summary>Capture can drop when the pointer leaves the window; keep what was painted so far.</summary>
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { if (_painting) Commit(); }

    private void Commit()
    {
        _painting = false;
        if (_anchor is { } a && _corner is { } c)
        {
            var r = (Math.Min(a.Day, c.Day), Math.Max(a.Day, c.Day), Math.Min(a.Hour, c.Hour), Math.Max(a.Hour, c.Hour));
            _selected = r;   // the hours just painted or selected are the selection the Delete key acts on
            if (!SelectMode) RangePainted?.Invoke(r.Item1, r.Item2, r.Item3, r.Item4);
        }
        _anchor = _corner = null;
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Delete or Key.Back && _selected is { } s)
        {
            RangeErased?.Invoke(s.D0, s.D1, s.H0, s.H1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _selected is not null) { ClearSelection(); e.Handled = true; }
        else base.OnKeyDown(e);
    }

    private static Color ParseColor(string hex) => MusicDirector.App.Converters.Ink.Parse(hex, "#555555");

    public override void Render(DrawingContext ctx)
    {
        var labelBrush = LabelBrush ?? ThemeColors.Brush(this, "MdTextMuted", "#6B675E");
        var emptyBrush = EmptyBrush ?? ThemeColors.Brush(this, "MdSurface3", "#E3DED2");
        var tf = new Typeface("Segoe UI, Inter, sans-serif");
        var tfBold = new Typeface("Segoe UI, Inter, sans-serif", FontStyle.Normal, FontWeight.Bold);
        double cw = CellW, ch = CellH;
        var clocks = (Clocks ?? Array.Empty<ClockSwatch>()).ToDictionary(c => c.Id);
        var slots = Slots;

        for (int d = 0; d < 7; d++)
        {
            var t = new FormattedText(Days[d], CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tfBold, 11, labelBrush);
            ctx.DrawText(t, new Point(LabelW + d * cw + (cw - t.Width) / 2, (HeaderH - t.Height) / 2));
        }
        for (int h = 0; h < 24; h++)
        {
            var t = new FormattedText(HourLabel(h), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 10, labelBrush);
            ctx.DrawText(t, new Point(LabelW - 6 - t.Width, HeaderH + h * ch + (ch - t.Height) / 2));
        }

        (int d0, int d1, int h0, int h1)? sel = null;
        if (_painting && _anchor is { } a && _corner is { } c) sel = (Math.Min(a.Day, c.Day), Math.Max(a.Day, c.Day), Math.Min(a.Hour, c.Hour), Math.Max(a.Hour, c.Hour));
        var brushClock = BrushClockId is not null ? clocks.GetValueOrDefault(BrushClockId) : null;
        var accent = ThemeColors.Brush(this, "MdAccent", "#F26B4B");
        var white = ThemeColors.Brush(this, "MdBadgeText", "#FFFFFF");

        for (int d = 0; d < 7; d++)
            for (int h = 0; h < 24; h++)
            {
                var rect = new Rect(LabelW + d * cw + 1, HeaderH + h * ch + 1, cw - 2, ch - 2);
                var id = slots is not null && slots.Count == 168 ? slots[d * 24 + h] : null;
                string? label = null;
                IBrush fill = emptyBrush;
                if (id is not null)
                {
                    if (clocks.TryGetValue(id, out var cl)) { fill = new SolidColorBrush(ParseColor(cl.Color)); label = Fit(cl.Name, cw); }
                    else { fill = new SolidColorBrush(ParseColor("#555555")); label = Fit(id, cw); }
                }
                ctx.FillRectangle(fill, rect, 2);
                bool inSel = sel is { } s && d >= s.d0 && d <= s.d1 && h >= s.h0 && h <= s.h1;
                if (_selected is { } cs && d >= cs.D0 && d <= cs.D1 && h >= cs.H0 && h <= cs.H1 && !_painting)
                    ctx.DrawRectangle(new Pen(accent, 2), rect.Deflate(1), 2);
                if (inSel)
                {
                    if (SelectMode)
                    {
                        ctx.DrawRectangle(new Pen(accent, 2, new DashStyle(new double[] { 2, 2 }, 0)), rect.Deflate(1), 2);
                        label = "";
                    }
                    else if (BrushClockId is not null)
                    {
                        var col = brushClock is not null ? ParseColor(brushClock.Color) : Color.Parse("#555555");
                        ctx.FillRectangle(new SolidColorBrush(col, 0.75), rect, 2);
                        ctx.DrawRectangle(new Pen(new SolidColorBrush(Colors.White, 0.6), 1, new DashStyle(new double[] { 2, 2 }, 0)), rect, 2);
                        label = brushClock is not null ? Fit(brushClock.Name, cw) : "";
                    }
                    else
                    {
                        ctx.FillRectangle(new SolidColorBrush(Color.FromArgb(64, 120, 120, 120)), rect, 2);
                        ctx.DrawRectangle(new Pen(labelBrush, 1, new DashStyle(new double[] { 2, 2 }, 0)), rect, 2);
                        label = "";
                    }
                }
                if (!string.IsNullOrEmpty(label) && cw > 30)
                {
                    var t = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tfBold, 9, white);
                    ctx.DrawText(t, new Point(rect.X + (rect.Width - t.Width) / 2, rect.Y + (rect.Height - t.Height) / 2));
                }
            }
    }

    /// <summary>The clock's name cut to what the cell can show (about 5.5 px a character at 9 pt bold). When it will not fit, the code in the name's last
    /// brackets ("Weekday Morning 1 (A1)" shows as "A1") says which clock it is, instead of a cut-off name every weekday clock shares.</summary>
    private static string Fit(string s, double cellWidth)
    {
        int max = (int)Math.Max(3, (cellWidth - 8) / 5.5);
        if (s.Length <= max) return s;
        int open = s.LastIndexOf('(');
        if (open >= 0 && s.EndsWith(')') && s.Length - open - 2 > 0)
        {
            var code = s.Substring(open + 1, s.Length - open - 2);
            var head = s[..open].TrimEnd();
            var tail = " (" + code + ")";
            if (head.Length + tail.Length > max) head = head[..Math.Max(1, max - tail.Length - 1)].TrimEnd() + "…";
            var combined = head + tail;
            return combined.Length <= max ? combined : code;
        }
        return s[..(max - 1)] + "…";
    }

    /// <summary>Full name of the clock in a cell, for the tooltip.</summary>
    private string? NameAt(Point p)
    {
        var cell = HitCell(p);
        if (cell is not { } c || Slots is null || Slots.Count != 168) return null;
        var id = Slots[c.Day * 24 + c.Hour];
        if (id is null) return null;
        var cl = (Clocks ?? Array.Empty<ClockSwatch>()).FirstOrDefault(x => x.Id == id);
        return cl?.Name ?? id;
    }
}
