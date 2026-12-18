using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace MusicDirector.App.Controls;

public sealed record BubblePlay(DateOnly Date, int Hour);

/// <summary>A song's schedule as dots: one row per date, 24 hour columns. Grey = past, amber =
/// today, blue = upcoming (the Log Editor's hover "bubble map").</summary>
public sealed class BubbleMapControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<BubblePlay>?> PlaysProperty = AvaloniaProperty.Register<BubbleMapControl, IReadOnlyList<BubblePlay>?>(nameof(Plays));
    public IReadOnlyList<BubblePlay>? Plays { get => GetValue(PlaysProperty); set => SetValue(PlaysProperty, value); }

    private const double LabelW = 64, RowH = 16, ColW = 12, HeaderH = 14;

    static BubbleMapControl() { AffectsRender<BubbleMapControl>(PlaysProperty); AffectsMeasure<BubbleMapControl>(PlaysProperty); }

    protected override Size MeasureOverride(Size availableSize)
    {
        var rows = (Plays ?? Array.Empty<BubblePlay>()).Select(p => p.Date).Distinct().Count();
        return new Size(LabelW + 24 * ColW, HeaderH + Math.Max(1, rows) * RowH + 18);
    }

    public override void Render(DrawingContext ctx)
    {
        var tf = new Typeface("Segoe UI, Inter, sans-serif");
        var muted = new SolidColorBrush(Color.Parse("#9aa1ad"));
        var plays = Plays ?? Array.Empty<BubblePlay>();
        var dates = plays.Select(p => p.Date).Distinct().OrderBy(d => d).ToList();
        var today = DateOnly.FromDateTime(DateTime.Today);
        foreach (var h in new[] { 0, 6, 12, 18 })
        {
            var t = new FormattedText($"{h:00}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 8, muted);
            ctx.DrawText(t, new Point(LabelW + h * ColW, 0));
        }
        if (dates.Count == 0)
        {
            ctx.DrawText(new FormattedText("No scheduled plays", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 11, muted), new Point(0, HeaderH + 2));
            return;
        }
        var set = plays.Select(p => (p.Date, p.Hour)).ToHashSet();
        var grid = new SolidColorBrush(Color.Parse("#2c3039"));
        for (int r = 0; r < dates.Count; r++)
        {
            var d = dates[r];
            var y = HeaderH + r * RowH;
            var label = new FormattedText(d.ToString("MM-dd ddd", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 9, muted);
            ctx.DrawText(label, new Point(0, y + (RowH - label.Height) / 2));
            var color = d < today ? Color.Parse("#7f8c8d") : d == today ? Color.Parse("#f59e0b") : Color.Parse("#4f8ef7");
            for (int h = 0; h < 24; h++)
            {
                var cx = LabelW + h * ColW + ColW / 2; var cy = y + RowH / 2;
                if (set.Contains((d, h))) ctx.DrawEllipse(new SolidColorBrush(color), null, new Point(cx, cy), 4, 4);
                else ctx.DrawEllipse(grid, null, new Point(cx, cy), 1.2, 1.2);
            }
        }
        var legend = new FormattedText("▪ past   ▪ today   ▪ upcoming", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 9, muted);
        ctx.DrawText(legend, new Point(0, HeaderH + dates.Count * RowH + 4));
    }
}
