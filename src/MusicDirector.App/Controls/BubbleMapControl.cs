using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace MusicDirector.App.Controls;

public sealed record BubblePlay(DateOnly Date, int Hour);
/// <summary>Expected plays of a song in an hour of a coming day that has no log yet (the projected rotation).</summary>
public sealed record BubbleProjection(DateOnly Date, int Hour, double Value);

/// <summary>A song's schedule as bubbles: one row per date, 24 hour columns. Grey = past, red/accent =
/// today, blue = upcoming. A song that plays more than once in the same hour is a bigger RED bubble with the count (that is a problem).
/// Hollow amber bubbles are the projected rotation for days that have no log yet (the Log Editor's hover "bubble map").</summary>
public sealed class BubbleMapControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<BubblePlay>?> PlaysProperty = AvaloniaProperty.Register<BubbleMapControl, IReadOnlyList<BubblePlay>?>(nameof(Plays));
    /// <summary>Plays of the same artist's other songs: drawn as rings so a clash with the song's own plays is obvious.</summary>
    public static readonly StyledProperty<IReadOnlyList<BubblePlay>?> ArtistPlaysProperty = AvaloniaProperty.Register<BubbleMapControl, IReadOnlyList<BubblePlay>?>(nameof(ArtistPlays));
    public static readonly StyledProperty<double> ScaleProperty = AvaloniaProperty.Register<BubbleMapControl, double>(nameof(Scale), 1.0);
    public static readonly StyledProperty<IReadOnlyList<BubbleProjection>?> ProjectedPlaysProperty = AvaloniaProperty.Register<BubbleMapControl, IReadOnlyList<BubbleProjection>?>(nameof(ProjectedPlays));
    public IReadOnlyList<BubbleProjection>? ProjectedPlays { get => GetValue(ProjectedPlaysProperty); set => SetValue(ProjectedPlaysProperty, value); }
    public IReadOnlyList<BubblePlay>? Plays { get => GetValue(PlaysProperty); set => SetValue(PlaysProperty, value); }
    public IReadOnlyList<BubblePlay>? ArtistPlays { get => GetValue(ArtistPlaysProperty); set => SetValue(ArtistPlaysProperty, value); }
    /// <summary>1 = compact; the large overlay uses about 1.9.</summary>
    public double Scale { get => GetValue(ScaleProperty); set => SetValue(ScaleProperty, value); }

    private double LabelW => 64 * Scale; private double RowH => 16 * Scale; private double ColW => 12 * Scale; private double HeaderH => 14 * Scale;

    public BubbleMapControl() { ThemeWatch.Attach(this); }

    static BubbleMapControl()
    {
        AffectsRender<BubbleMapControl>(PlaysProperty, ArtistPlaysProperty, ScaleProperty, ProjectedPlaysProperty);
        AffectsMeasure<BubbleMapControl>(PlaysProperty, ArtistPlaysProperty, ScaleProperty, ProjectedPlaysProperty);
    }

    private IEnumerable<BubblePlay> All => (Plays ?? Array.Empty<BubblePlay>()).Concat(ArtistPlays ?? Array.Empty<BubblePlay>())
        .Concat((ProjectedPlays ?? Array.Empty<BubbleProjection>()).Select(p => new BubblePlay(p.Date, p.Hour)));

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
        var counts = plays.GroupBy(p => (p.Date, p.Hour)).ToDictionary(g => g.Key, g => g.Count());   // plays of the song in each hour: two or more is a problem
        var set = counts.Keys.ToHashSet();
        var artistSet = artist.Select(p => (p.Date, p.Hour)).ToHashSet();
        var projected = (ProjectedPlays ?? Array.Empty<BubbleProjection>()).GroupBy(p => (p.Date, p.Hour)).ToDictionary(g => g.Key, g => g.Sum(x => x.Value));
        var problem = ThemeColors.Get(this, "MdDanger", "#D23A1E");
        var amber = Color.Parse("#e0a43c");
        var grid = ThemeColors.Brush(this, "MdBorder", "#CFC9BC");
        for (int r = 0; r < dates.Count; r++)
        {
            var d = dates[r];
            var y = HeaderH + r * RowH;
            var label = new FormattedText(d.ToString("MM-dd ddd", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 9 * Scale, muted);
            ctx.DrawText(label, new Point(0, y + (RowH - label.Height) / 2));
            var color = d < today ? ThemeColors.Get(this, "MdTextMuted", "#6B675E") : d == today ? Color.Parse("#16a085") : ThemeColors.Get(this, "MdBlue", "#2D5C9A");   // today is teal: red is kept for a song twice in one hour
            for (int h = 0; h < 24; h++)
            {
                var cx = LabelW + h * ColW + ColW / 2; var cy = y + RowH / 2;
                bool song = set.Contains((d, h)), other = artistSet.Contains((d, h));
                int n = song ? counts[(d, h)] : 0;
                bool twice = n >= 2;
                double rad = (twice ? Math.Min(6.2, 4.0 + 1.1 * (n - 1)) : 4.0) * Scale;   // more plays, a bigger bubble
                if (song) ctx.DrawEllipse(new SolidColorBrush(twice ? problem : color), null, new Point(cx, cy), rad, rad);
                if (twice && Scale >= 1.3)
                {
                    var num = new FormattedText(n.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI, Inter, sans-serif", FontStyle.Normal, FontWeight.Bold), 8 * Scale, Brushes.White);
                    ctx.DrawText(num, new Point(cx - num.Width / 2, cy - num.Height / 2));
                }
                if (other) ctx.DrawEllipse(null, new Pen(ThemeColors.Brush(this, "MdPurple", "#8A4FB8"), 1.5 * Scale), new Point(cx, cy), (song ? rad + 1.5 * Scale : 4 * Scale), (song ? rad + 1.5 * Scale : 4 * Scale));
                if (!song && projected.TryGetValue((d, h), out var pv))
                {
                    double pr = Math.Max(2.2, 5.2 * Math.Sqrt(Math.Min(pv, 2.0) / 2.0)) * Scale;   // hollow: expected, not scheduled
                    ctx.DrawEllipse(new SolidColorBrush(amber, 0.15), new Pen(new SolidColorBrush(amber), 1.2 * Scale), new Point(cx, cy), pr, pr);
                }
                else if (!song && !other) ctx.DrawEllipse(grid, null, new Point(cx, cy), 1.2 * Scale, 1.2 * Scale);
            }
        }
        var legend = new FormattedText("● this song (grey past · teal today · blue upcoming)   ● RED = twice or more in one hour   ○ amber = projected rotation   ◯ purple = same artist, other songs", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 9 * Scale, muted);
        ctx.DrawText(legend, new Point(0, HeaderH + dates.Count * RowH + 4 * Scale));
    }
}
