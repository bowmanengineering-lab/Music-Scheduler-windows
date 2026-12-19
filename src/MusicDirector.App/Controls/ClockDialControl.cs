using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace MusicDirector.App.Controls;

/// <summary>One slice of the 60-minute dial.</summary>
public sealed record DialSlice(double StartMs, double DurationMs, string Color, string Label, bool IsGap);

/// <summary>Port of the SVG clock dial: 60-minute pie starting at 12 o'clock, minute ring, ticks, hub total.</summary>
public sealed class ClockDialControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<DialSlice>?> SlicesProperty = AvaloniaProperty.Register<ClockDialControl, IReadOnlyList<DialSlice>?>(nameof(Slices));
    public static readonly StyledProperty<string> HubTextProperty = AvaloniaProperty.Register<ClockDialControl, string>(nameof(HubText), "0:00");
    public IReadOnlyList<DialSlice>? Slices { get => GetValue(SlicesProperty); set => SetValue(SlicesProperty, value); }
    public string HubText { get => GetValue(HubTextProperty); set => SetValue(HubTextProperty, value); }

    private const double Hour = 3_600_000;

    static ClockDialControl() { AffectsRender<ClockDialControl>(SlicesProperty, HubTextProperty); }

    private static Point Polar(Point c, double r, double angleDeg)
    {
        var a = (angleDeg - 90) * Math.PI / 180;
        return new Point(c.X + r * Math.Cos(a), c.Y + r * Math.Sin(a));
    }

    private Color Parse(string hex) => hex is "#ffffff" or "#FFFFFF" ? ThemeColors.Get(this, "MdText", "#1A1A18") : MusicDirector.App.Converters.Ink.Parse(hex, "#aaaaaa");

    public ClockDialControl() { ThemeWatch.Attach(this); }

    public override void Render(DrawingContext ctx)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size < 40) return;
        var scale = size / 280.0;
        var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
        double R(double r) => r * scale;
        var surface2 = ThemeColors.Brush(this, "MdSurface2", "#ECE7DC");
        var surface = ThemeColors.Brush(this, "MdSurface", "#F4F1EA");
        var border = ThemeColors.Brush(this, "MdBorder", "#CFC9BC");
        var muted = ThemeColors.Brush(this, "MdTextMuted", "#6B675E");
        var gapFill = ThemeColors.Brush(this, "MdSurface3", "#E3DED2");
        var onInk = ThemeColors.Brush(this, "MdBadgeText", "#FFFFFF");
        var textColor = ThemeColors.Brush(this, "MdText", "#1A1A18");
        var tf = new Typeface("Segoe UI, Inter, sans-serif", FontStyle.Normal, FontWeight.SemiBold);

        ctx.DrawEllipse(surface2, new Pen(border, 1), c, R(120), R(120));

        foreach (var s in Slices ?? Array.Empty<DialSlice>())
        {
            if (s.DurationMs <= 0) continue;
            double a0 = s.StartMs / Hour * 360, a1 = Math.Min(360, (s.StartMs + s.DurationMs) / Hour * 360);
            if (a1 <= a0) continue;
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(c, true);
                g.LineTo(Polar(c, R(118), a0));
                g.ArcTo(Polar(c, R(118), a1), new Size(R(118), R(118)), 0, a1 - a0 > 180, SweepDirection.Clockwise);
                g.EndFigure(true);
            }
            var fill = s.IsGap ? gapFill : new SolidColorBrush(Parse(s.Color));
            ctx.DrawGeometry(fill, new Pen(surface, 1), geo);
            if (!s.IsGap && a1 - a0 > 8 && s.Label.Length > 0)
            {
                var t = new FormattedText(s.Label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 9 * scale, onInk);
                var p = Polar(c, R(70), (a0 + a1) / 2);
                ctx.DrawText(t, new Point(p.X - t.Width / 2, p.Y - t.Height / 2));
            }
        }

        ctx.DrawEllipse(null, new Pen(ThemeColors.Brush(this, "MdTextMuted", "#6B675E", 0.5), 1), c, R(120), R(120));
        for (int m = 0; m < 60; m++)
        {
            bool major = m % 5 == 0;
            ctx.DrawLine(new Pen(muted, major ? 1.5 : 0.8), Polar(c, R(major ? 109 : 113), m * 6), Polar(c, R(120), m * 6));
            if (major)
            {
                var t = new FormattedText(m.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 8.5 * scale, muted);
                var p = Polar(c, R(101), m * 6);
                ctx.DrawText(t, new Point(p.X - t.Width / 2, p.Y - t.Height / 2));
            }
        }
        ctx.DrawEllipse(surface, null, c, R(16), R(16));
        var hub = new FormattedText(HubText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 8 * scale, textColor);
        ctx.DrawText(hub, new Point(c.X - hub.Width / 2, c.Y - hub.Height / 2));
    }
}
