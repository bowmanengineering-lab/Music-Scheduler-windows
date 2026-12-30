using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using MusicDirector.Core.Services;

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
    /// <summary>With the Select tool, a clock was grabbed and dragged over other hours: (day0, day1, hour0, hour1) inclusive and the grabbed clock's id.</summary>
    public event Action<int, int, int, int, string>? RangeCopied;
    /// <summary>The pick-a-clock menu was asked for (right click on an hour, the menu key, Shift+F10): the selected range and where to open it: the pointer for a right click (fromKeyboard false), just below the range's first hour for the menu key.</summary>
    public event Action<int, int, int, int, Point, bool>? CellMenuRequested;
    public event Action<int>? DayClicked;
    public event Action<int>? HourClicked;
    /// <summary>The pointer is above (negative) or below (positive) the control while painting: the host scrolls.</summary>
    public event Action<double>? AutoScrollRequested;

    private const double LabelW = 44, HeaderH = 24;
    private static readonly string[] Days = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
    private (int Day, int Hour)? _anchor, _corner;
    private bool _painting;
    private (int D0, int D1, int H0, int H1)? _selected;
    /// <summary>The clock grabbed by pressing (Select tool) on an hour that has one: dragging copies it. Null for an empty hour (rubber-band selection) and for the brush tools.</summary>
    private string? _grabId;
    /// <summary>The cell last selected by a plain click or drag: Shift+click extends from it.</summary>
    private (int Day, int Hour)? _lastCell;
    private bool _extending;
    /// <summary>For a Shift press: the cell a plain Shift+click extends from (the last selected one).</summary>
    private (int Day, int Hour)? _extendFrom;
    private Point _lastPoint;
    private IPointer? _pointer;
    /// <summary>A copy that was dragged: the hours it would paint (the source not counted).</summary>
    private int CopyCount => _grabId is not null && _anchor is { } a && _corner is { } c ? (Math.Abs(a.Day - c.Day) + 1) * (Math.Abs(a.Hour - c.Hour) + 1) - 1 : 0;

    /// <summary>Stop a drag in progress with no change at all (Escape, or capture lost during a copy).</summary>
    private void CancelDrag()
    {
        _painting = false; _grabId = null; _extending = false; _anchor = _corner = null;
        InvalidateVisual();
    }
    public void ClearSelection() { _selected = null; _lastCell = null; InvalidateVisual(); }
    /// <summary>The selected hours (day0, day1, hour0, hour1), or null.</summary>
    public (int D0, int D1, int H0, int H1)? Selection => _selected;
    private string? SlotAt((int Day, int Hour) c) => Slots is { Count: WeekGridEdit.SlotCount } sl ? sl[c.Day * 24 + c.Hour] : null;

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
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsRightButtonPressed)
        {
            // right click on an hour: select it (unless it is in the selection already) and ask for the clock menu; day headers and hour labels ignore it; nothing is painted
            if (_painting || HitCell(p) is not { } rc) return;
            if (_selected is not { } cur || !WeekGridEdit.Inside(cur, rc.Day, rc.Hour)) { _selected = (rc.Day, rc.Day, rc.Hour, rc.Hour); _lastCell = rc; }
            Focus(); InvalidateVisual();
            var sel = _selected!.Value;
            CellMenuRequested?.Invoke(sel.D0, sel.D1, sel.H0, sel.H1, p, false);
            e.Handled = true;
            return;
        }
        if (!props.IsLeftButtonPressed) return;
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
        _anchor = _corner = cell; _painting = true; _grabId = null; _extending = false; _extendFrom = null; _lastPoint = p; _pointer = e.Pointer;
        if (SelectMode)
        {
            // Shift: a click extends the selection from the last selected hour, a drag (also from a filled hour) rubber-bands from the pressed one
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) { _extending = true; _extendFrom = _lastCell; }
            else if (SlotAt(cell.Value) is { } grab) _grabId = grab;   // pressing a clock: dragging copies it
        }
        Focus();
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (!_painting) { ToolTip.SetTip(this, NameAt(e.GetPosition(this))); return; }
        var p = e.GetPosition(this);
        _lastPoint = p;
        var c = ClampCell(p);
        if (_corner != c) { _corner = c; InvalidateVisual(); }
        else if (_grabId is not null) InvalidateVisual();   // the badge follows the pointer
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

    /// <summary>Capture can drop when the pointer leaves the window (or the window is deactivated). A brush paint keeps what was painted so far; a pending copy is cancelled, never committed by accident.</summary>
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (!_painting) return;
        if (_grabId is not null) CancelDrag(); else Commit();
    }

    private void Commit()
    {
        _painting = false;
        if (_anchor is { } a && _corner is { } c)
        {
            bool extendClick = _extending && a == c && _extendFrom is not null;
            var r = WeekGridEdit.Rect(extendClick ? _extendFrom!.Value : a, c);
            _selected = r;   // the hours just painted or selected are the selection the Delete key acts on
            if (_grabId is { } grab)
            {
                if (a != c) RangeCopied?.Invoke(r.D0, r.D1, r.H0, r.H1, grab);   // a drag from a clock copies it; no drag is a plain click that selects the hour
            }
            else if (!SelectMode) RangePainted?.Invoke(r.D0, r.D1, r.H0, r.H1);
            if (SelectMode && !extendClick) _lastCell = a;
        }
        _grabId = null; _extending = false; _extendFrom = null;
        _anchor = _corner = null;
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _painting) { CancelDrag(); _pointer?.Capture(null); e.Handled = true; return; }   // a drag in progress is cancelled with no change
        if (e.Key is Key.Delete or Key.Back && _selected is { } s && IsFocused && ReferenceEquals(e.Source, this))   // only when this control itself has the keyboard
        {
            RangeErased?.Invoke(s.D0, s.D1, s.H0, s.H1);
            e.Handled = true;
        }
        else if ((e.Key == Key.Apps || (e.Key == Key.F10 && e.KeyModifiers.HasFlag(KeyModifiers.Shift))) && _selected is { } m)
        {
            CellMenuRequested?.Invoke(m.D0, m.D1, m.H0, m.H1, new Point(LabelW + m.D0 * CellW, HeaderH + (m.H0 + 1) * CellH), true);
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
        if (_painting && _anchor is { } a && _corner is { } c) sel = WeekGridEdit.Rect(a, c);
        var brushClock = BrushClockId is not null ? clocks.GetValueOrDefault(BrushClockId) : null;
        var grabClock = _grabId is not null ? clocks.GetValueOrDefault(_grabId) : null;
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
                    if (_grabId is not null)
                    {
                        // the grabbed clock shown dashed on every hour it would be copied to; the hour it came from stays as it is
                        if (_anchor != (d, h))
                        {
                            var col = grabClock is not null ? ParseColor(grabClock.Color) : Color.Parse("#555555");
                            ctx.FillRectangle(new SolidColorBrush(col, 0.75), rect, 2);
                            ctx.DrawRectangle(new Pen(new SolidColorBrush(Colors.White, 0.6), 1, new DashStyle(new double[] { 2, 2 }, 0)), rect, 2);
                            label = Fit(grabClock?.Name ?? _grabId, cw);
                        }
                    }
                    else if (SelectMode)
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

        if (_painting && CopyCount > 0)
        {
            var text = new FormattedText($"copy {grabClock?.Name ?? _grabId} to {CopyCount} hours — Esc cancels", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tfBold, 11, Brushes.White);
            double bx = Math.Clamp(_lastPoint.X + 14, 0, Math.Max(0, Bounds.Width - text.Width - 12)), by = Math.Clamp(_lastPoint.Y + 16, 0, Math.Max(0, Bounds.Height - text.Height - 8));
            ctx.DrawRectangle(new SolidColorBrush(Color.FromArgb(220, 30, 30, 30)), null, new Rect(bx, by, text.Width + 12, text.Height + 6), 4);
            ctx.DrawText(text, new Point(bx + 6, by + 3));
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
