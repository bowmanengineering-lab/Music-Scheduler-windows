using Avalonia.Controls.Documents;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace MusicDirector.App.Controls;

public enum TransportKind { Play, Pause, Stop }

/// <summary>A play / pause / stop symbol drawn as a shape, so it looks the same whatever fonts the machine has
/// (the text glyphs were cut off or missing in some fonts). Takes the theme's text colour unless Fill is set.</summary>
public sealed class TransportGlyph : Control
{
    public static readonly StyledProperty<TransportKind> KindProperty = AvaloniaProperty.Register<TransportGlyph, TransportKind>(nameof(Kind));
    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<TransportGlyph, double>(nameof(Size), 14);
    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<TransportGlyph, IBrush?>(nameof(Fill));
    /// <summary>Inherited from the button the glyph sits in (so hover, disabled and filled-button colours apply).</summary>
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<TransportGlyph>();
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public TransportKind Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }

    static TransportGlyph()
    {
        AffectsRender<TransportGlyph>(KindProperty, FillProperty, ForegroundProperty);
        AffectsMeasure<TransportGlyph>(SizeProperty);
    }

    public TransportGlyph() { IsHitTestVisible = false; ThemeWatch.Attach(this); }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    public override void Render(DrawingContext ctx)
    {
        var s = Math.Min(Bounds.Width, Bounds.Height);
        if (s <= 0) return;
        var brush = Fill ?? Foreground ?? ThemeColors.Brush(this, "MdText", "#1A1A18");
        var ox = (Bounds.Width - s) / 2; var oy = (Bounds.Height - s) / 2;
        Point P(double x, double y) => new(ox + x * s, oy + y * s);
        switch (Kind)
        {
            case TransportKind.Play:
            {
                var g = new StreamGeometry();
                using (var c = g.Open()) { c.BeginFigure(P(0.22, 0.06), true); c.LineTo(P(0.22, 0.94)); c.LineTo(P(0.94, 0.5)); c.EndFigure(true); }
                ctx.DrawGeometry(brush, null, g);
                break;
            }
            case TransportKind.Pause:
                ctx.DrawRectangle(brush, null, new Rect(P(0.16, 0.08), P(0.40, 0.92)));
                ctx.DrawRectangle(brush, null, new Rect(P(0.60, 0.08), P(0.84, 0.92)));
                break;
            default:
                ctx.DrawRectangle(brush, null, new Rect(P(0.14, 0.14), P(0.86, 0.86)));
                break;
        }
    }
}
