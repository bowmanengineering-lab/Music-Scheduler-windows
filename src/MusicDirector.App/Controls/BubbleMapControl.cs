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
    /// <summary>Plays of the same artist's other songs: drawn as rings so a clash with the song's own plays is obvious.</summary>
    public static readonly StyledProperty<IReadOnlyList<BubblePlay>?> ArtistPlaysProperty = AvaloniaProperty.Register<BubbleMapControl, IReadOnlyList<BubblePlay>?>(nameof(ArtistPlays));
    public static readonly StyledProperty<double> ScaleProperty = AvaloniaProperty.Register<BubbleMapControl, double>(nameof(Scale), 1.0);
    public IReadOnlyList<BubblePlay>? Plays { get => GetValue(PlaysProperty); set => SetValue(PlaysProperty, value); }
    public IReadOnlyList<BubblePlay>? ArtistPlays { get => GetValue(ArtistPlaysProperty); set => SetValue(ArtistPlaysProperty, value); }
    /// <summary>1 = compact; the large overlay uses about 1.9.</summary>
    public double Scale { get => GetValue(ScaleProperty); set => SetValue(ScaleProperty, value); }

    private double LabelW => 64 * Scale; private double RowH => 16 * Scale; private double ColW => 12 * Scale; private double HeaderH => 14 * Scale;

    public BubbleMapControl() { ThemeWatch.Attach(this); }

    static BubbleMapControl()
    {
        AffectsRender<BubbleMapControl>(PlaysProperty, ArtistPlaysProperty, ScaleProperty);
        AffectsMeasure<BubbleMapControl>(PlaysProperty, ArtistPlaysProperty, ScaleProperty);
    }

    private IEnumerable<BubblePlay> All => (Plays ?? Array.Empty<BubblePlay>()).Concat(ArtistPlays ?? Array.Empty<BubblePlay>());

    protected override Size MeasureOverride(Size availableSize)
    {
        var rows = All.Select(p => p.Date).Distinct().Count();
        return new Size(LabelW + 24 * ColW, HeaderH + Math.Max(1, rows) * RowH + 18 * Scale);
    }

    public override void Render(DrawingContext ctx)
    {
        var tf = new Typeface("Segoe UI, Inter, sans-serif");
        var muted = ThemeColors.Brush(this, "MdTextMuted", "#6B675E");
        var plays = Plays ?? Array.Empty<BubblePlay>();
        var artist = ArtistPlays ?? Array.Empty<BubblePlay>();
        var dates = All.Select(p => p.Date).Distinct().OrderBy(d => d).ToList();
        var today = DateOnly.FromDateTime(DateTime.Today);
        foreach (var h in new[] { 0, 6, 12, 18 })
        {
            var t = new FormattedText($"{h:00}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 8 * Scale, muted);
            ctx.DrawText(t, new Point(LabelW + h * ColW, 0));
        }
        if (dates.Count == 0)
        {
            ctx.DrawText(new FormattedText(Plays is null ? "Loading…" : "No scheduled plays", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 11 * Scale, muted), new Point(0, HeaderH + 2));
            return;
        }
        var set = plays.Select(p => (p.Date, p.Hour)).ToHashSet();
        var artistSet = artist.Select(p => (p.Date, p.Hour)).ToHashSet();
        var grid = ThemeColors.Brush(this, "MdBorder", "#CFC9BC");
        for (int r = 0; r < dates.Count; r++)
        {
            var d = dates[r];
            var y = HeaderH + r * RowH;
            var label = new FormattedText(d.ToString("MM-dd ddd", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 9 * Scale, muted);
            ctx.DrawText(label, new Point(0, y + (RowH - label.Height) / 2));
            var color = d < today ? ThemeColors.Get(this, "MdTextMuted", "#6B675E") : d == today ? ThemeColors.Get(this, "MdAccent", "#D23A1E") : ThemeColors.Get(this, "MdBlue", "#2D5C9A");
            for (int h = 0; h < 24; h++)
            {
                var cx = LabelW + h * ColW + ColW / 2; var cy = y + RowH / 2;
                bool song = set.Contains((d, h)), other = artistSet.Contains((d, h));
                if (song) ctx.DrawEllipse(new SolidColorBrush(color), null, new Point(cx, cy), 4 * Scale, 4 * Scale);
                if (other) ctx.DrawEllipse(null, new Pen(ThemeColors.Brush(this, "MdPurple", "#8A4FB8"), 1.5 * Scale), new Point(cx, cy), (song ? 5.5 : 4) * Scale, (song ? 5.5 : 4) * Scale);
                if (!song && !other) ctx.DrawEllipse(grid, null, new Point(cx, cy), 1.2 * Scale, 1.2 * Scale);
            }
        }
        var legend = new FormattedText("● this song (grey past · red today · blue upcoming)   ○ same artist, other songs", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 9 * Scale, muted);
        ctx.DrawText(legend, new Point(0, HeaderH + dates.Count * RowH + 4 * Scale));
    }
}
