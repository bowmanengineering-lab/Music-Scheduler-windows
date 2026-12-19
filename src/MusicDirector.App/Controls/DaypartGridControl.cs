using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using MusicDirector.Core.Models;

namespace MusicDirector.App.Controls;

/// <summary>7 rows (Mon..Sun) × 24 hours. Click a cell to block/allow that hour for the song.</summary>
public sealed class DaypartGridControl : Control
{
    public static readonly StyledProperty<List<DaypartRestriction>?> RestrictionsProperty = AvaloniaProperty.Register<DaypartGridControl, List<DaypartRestriction>?>(nameof(Restrictions));
    public List<DaypartRestriction>? Restrictions { get => GetValue(RestrictionsProperty); set => SetValue(RestrictionsProperty, value); }
    public event Action? Changed;

    private static readonly string[] Days = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
    private const double LabelW = 34, HeaderH = 16, Cell = 18;

    static DaypartGridControl() { AffectsRender<DaypartGridControl>(RestrictionsProperty); }

    public DaypartGridControl() { ThemeWatch.Attach(this); Cursor = new Cursor(StandardCursorType.Hand); Width = LabelW + 24 * Cell; Height = HeaderH + 7 * Cell; }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var p = e.GetPosition(this);
        if (p.X < LabelW || p.Y < HeaderH) return;
        int h = (int)((p.X - LabelW) / Cell), d = (int)((p.Y - HeaderH) / Cell);
        if (h is < 0 or > 23 || d is < 0 or > 6) return;
        var list = Restrictions ??= new();
        var hit = list.FirstOrDefault(r => r.Day == d && r.Hour == h);
        if (hit is not null) list.Remove(hit); else list.Add(new DaypartRestriction { Day = d, Hour = h });
        Changed?.Invoke();
        InvalidateVisual();
        ToolTip.SetTip(this, $"{Days[d]} {h}:00");
    }

    public override void Render(DrawingContext ctx)
    {
        var tf = new Typeface("Segoe UI, Inter, sans-serif");
        var muted = ThemeColors.Brush(this, "MdTextMuted", "#6B675E");
        var empty = ThemeColors.Brush(this, "MdSurface3", "#E3DED2");
        var blocked = ThemeColors.Brush(this, "MdAccent", "#D23A1E");
        var set = (Restrictions ?? new()).Where(r => r.Day is int && r.Hour is int).Select(r => (r.Day!.Value, r.Hour!.Value)).ToHashSet();
        for (int h = 0; h < 24; h++)
        {
            var t = new FormattedText(h.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 8, muted);
            ctx.DrawText(t, new Point(LabelW + h * Cell + (Cell - t.Width) / 2, 0));
        }
        for (int d = 0; d < 7; d++)
        {
            var t = new FormattedText(Days[d], CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 9, muted);
            ctx.DrawText(t, new Point(0, HeaderH + d * Cell + (Cell - t.Height) / 2));
            for (int h = 0; h < 24; h++)
                ctx.FillRectangle(set.Contains((d, h)) ? blocked : empty, new Rect(LabelW + h * Cell + 1, HeaderH + d * Cell + 1, Cell - 2, Cell - 2), 2);
        }
    }
}
