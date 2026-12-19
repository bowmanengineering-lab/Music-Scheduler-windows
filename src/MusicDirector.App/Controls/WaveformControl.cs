using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace MusicDirector.App.Controls;

/// <summary>The waveform with draggable Intro (INT) and EOM (SEGs) markers and a playhead. Scroll
/// to zoom around the cursor, Shift+scroll to pan, click to seek, drag a marker line to move it.
/// Port of CartTool's canvas editor.</summary>
public sealed class WaveformControl : Control
{
    public static readonly StyledProperty<WaveformPeaks?> PeaksProperty = AvaloniaProperty.Register<WaveformControl, WaveformPeaks?>(nameof(Peaks));
    public static readonly StyledProperty<int?> IntroMsProperty = AvaloniaProperty.Register<WaveformControl, int?>(nameof(IntroMs), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<int?> EomMsProperty = AvaloniaProperty.Register<WaveformControl, int?>(nameof(EomMs), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<double> PlayheadSecondsProperty = AvaloniaProperty.Register<WaveformControl, double>(nameof(PlayheadSeconds), -1);
    public static readonly StyledProperty<string?> MessageProperty = AvaloniaProperty.Register<WaveformControl, string?>(nameof(Message));

    public WaveformPeaks? Peaks { get => GetValue(PeaksProperty); set => SetValue(PeaksProperty, value); }
    public int? IntroMs { get => GetValue(IntroMsProperty); set => SetValue(IntroMsProperty, value); }
    public int? EomMs { get => GetValue(EomMsProperty); set => SetValue(EomMsProperty, value); }
    public double PlayheadSeconds { get => GetValue(PlayheadSecondsProperty); set => SetValue(PlayheadSecondsProperty, value); }
    public string? Message { get => GetValue(MessageProperty); set => SetValue(MessageProperty, value); }

    /// <summary>The user clicked at a time (seconds) and wants playback there.</summary>
    public event Action<double>? SeekRequested;

    private double _viewStart;          // seconds
    private double _viewDur;            // seconds (0 = whole file)
    private string? _dragging;          // "intro" | "eom"
    private const double RulerH = 16, LabelH = 16;
    public static readonly Color IntroColor = Color.Parse("#e0b020"), EomColor = Color.Parse("#e0564f");

    static WaveformControl()
    {
        AffectsRender<WaveformControl>(PeaksProperty, IntroMsProperty, EomMsProperty, PlayheadSecondsProperty, MessageProperty);
    }

    public WaveformControl() { ThemeWatch.Attach(this); ClipToBounds = true; Cursor = new Cursor(StandardCursorType.Hand); Focusable = true; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PeaksProperty) { _viewStart = 0; _viewDur = 0; ViewChanged?.Invoke(); }
    }

    private double Duration => Peaks?.DurationSeconds ?? 0;
    private double ViewDur => _viewDur > 0 ? Math.Min(_viewDur, Duration) : Duration;
    private double ViewStart => Math.Clamp(_viewStart, 0, Math.Max(0, Duration - ViewDur));
    private double XToSec(double x) => ViewStart + x / Math.Max(1, Bounds.Width) * ViewDur;
    private double SecToX(double s) => (s - ViewStart) / Math.Max(1e-6, ViewDur) * Bounds.Width;

    public void ZoomToFit() { _viewStart = 0; _viewDur = 0; InvalidateVisual(); ViewChanged?.Invoke(); }

    /// <summary>Raised when the visible part of the file changes (zoom, pan, fit, a new file): the scroll bar follows it.</summary>
    public event Action? ViewChanged;
    public double TotalSeconds => Duration;
    public double ViewSpanSeconds => ViewDur;
    /// <summary>Where the visible part starts, in seconds; set by the scroll bar.</summary>
    public double ViewStartSeconds
    {
        get => ViewStart;
        set { _viewStart = Math.Clamp(value, 0, Math.Max(0, Duration - ViewDur)); InvalidateVisual(); }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (Duration <= 0) return;
        var p = e.GetPosition(this);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            _viewStart = ViewStart - e.Delta.Y * ViewDur * 0.1;
        }
        else
        {
            var anchor = XToSec(p.X);
            var factor = e.Delta.Y > 0 ? 0.8 : 1.25;
            var newDur = Math.Clamp(ViewDur * factor, Math.Min(2, Duration), Duration);
            _viewDur = newDur;
            _viewStart = anchor - p.X / Math.Max(1, Bounds.Width) * newDur;
        }
        _viewStart = Math.Clamp(_viewStart, 0, Math.Max(0, Duration - ViewDur));
        e.Handled = true;
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (Duration <= 0 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        var p = e.GetPosition(this);
        _dragging = HitMarker(p.X);
        if (_dragging is null) { SeekRequested?.Invoke(Math.Clamp(XToSec(p.X), 0, Duration)); return; }
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private string? HitMarker(double x)
    {
        double best = 7; string? hit = null;
        if (IntroMs is int im) { var d = Math.Abs(SecToX(im / 1000.0) - x); if (d < best) { best = d; hit = "intro"; } }
        if (EomMs is int em) { var d = Math.Abs(SecToX(em / 1000.0) - x); if (d < best) { best = d; hit = "eom"; } }
        return hit;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_dragging is null) { Cursor = new Cursor(HitMarker(p.X) is null ? StandardCursorType.Hand : StandardCursorType.SizeWestEast); return; }
        var ms = (int)Math.Round(Math.Clamp(XToSec(p.X), 0, Duration) * 1000);
        if (_dragging == "intro") IntroMs = ms; else EomMs = ms;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_dragging is null) return;
        _dragging = null; e.Pointer.Capture(null);
    }

    public override void Render(DrawingContext ctx)
    {
        var w = Bounds.Width; var h = Bounds.Height;
        var bg = ThemeColors.Brush(this, "MdSurface2", "#ECE7DC");
        ctx.FillRectangle(bg, new Rect(0, 0, w, h), 4);
        var tf = new Typeface("Segoe UI, Inter, sans-serif");
        var muted = ThemeColors.Brush(this, "MdTextMuted", "#6B675E");
        if (Peaks is null || Duration <= 0)
        {
            var t = new FormattedText(Message ?? "No audio loaded", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 12, muted);
            ctx.DrawText(t, new Point((w - t.Width) / 2, (h - t.Height) / 2));
            return;
        }
        var peaks = Peaks;
        double top = LabelH, bottom = h - RulerH, mid = (top + bottom) / 2, half = (bottom - top) / 2 - 2;
        // waveform: one column per pixel, min/max over the buckets it covers
        var wave = ThemeColors.Brush(this, "MdBlue", "#2D5C9A");
        var waveDim = ThemeColors.Brush(this, "MdBlue", "#2D5C9A", 0.4);
        double bucketsPerPx = ViewDur * WaveformPeaks.PerSecond / Math.Max(1, w);
        int startBucket = (int)(ViewStart * WaveformPeaks.PerSecond);
        for (int x = 0; x < (int)w; x++)
        {
            int b0 = startBucket + (int)(x * bucketsPerPx), b1 = startBucket + (int)((x + 1) * bucketsPerPx);
            if (b1 <= b0) b1 = b0 + 1;
            float mx = -1, mn = 1;
            for (int b = b0; b < b1 && b < peaks.Max.Length; b++) { if (peaks.Max[b] > mx) mx = peaks.Max[b]; if (peaks.Min[b] < mn) mn = peaks.Min[b]; }
            if (mx < mn) continue;
            double y0 = mid - mx * half, y1 = mid - mn * half;
            if (y1 - y0 < 1) y1 = y0 + 1;
            var sec = XToSec(x);
            var brush = IntroMs is int im && sec * 1000 < im ? waveDim : wave;
            ctx.DrawLine(new Pen(brush, 1), new Point(x + 0.5, y0), new Point(x + 0.5, y1));
        }
        // intro and EOM shading
        if (EomMs is int eom && eom / 1000.0 < ViewStart + ViewDur)
        {
            var x = Math.Max(0, SecToX(eom / 1000.0));
            ctx.FillRectangle(new SolidColorBrush(EomColor, 0.12), new Rect(x, top, Math.Max(0, w - x), bottom - top));
        }
        // ruler
        double step = ViewDur > 240 ? 60 : ViewDur > 90 ? 30 : ViewDur > 30 ? 10 : ViewDur > 10 ? 5 : 1;
        for (double s = Math.Ceiling(ViewStart / step) * step; s <= ViewStart + ViewDur; s += step)
        {
            var x = SecToX(s);
            ctx.DrawLine(new Pen(ThemeColors.Brush(this, "MdBorder", "#CFC9BC"), 1), new Point(x, bottom), new Point(x, h));
            var t = new FormattedText($"{(int)s / 60}:{(int)s % 60:00}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 9, muted);
            ctx.DrawText(t, new Point(x + 2, bottom + 1));
        }
        // markers
        DrawMarker(ctx, IntroMs, "INTRO", IntroColor, tf, top, h);
        DrawMarker(ctx, EomMs, "EOM", EomColor, tf, top, h);
        // playhead
        if (PlayheadSeconds >= ViewStart && PlayheadSeconds <= ViewStart + ViewDur)
        {
            var x = SecToX(PlayheadSeconds);
            ctx.DrawLine(new Pen(ThemeColors.Brush(this, "MdText", "#1A1A18"), 1.5), new Point(x, top), new Point(x, bottom));
        }
    }

    private void DrawMarker(DrawingContext ctx, int? ms, string label, Color color, Typeface tf, double top, double h)
    {
        if (ms is not int m) return;
        var sec = m / 1000.0;
        if (sec < ViewStart || sec > ViewStart + ViewDur) return;
        var x = SecToX(sec);
        var brush = new SolidColorBrush(color);
        ctx.DrawLine(new Pen(brush, 2), new Point(x, 0), new Point(x, h - RulerH));
        var t = new FormattedText($"{label} {sec / 60:0}:{sec % 60:00.0}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 10, Brushes.White);
        var rect = new Rect(x + 2, 0, t.Width + 8, LabelH - 2);
        ctx.FillRectangle(brush, rect, 3);
        ctx.DrawText(t, new Point(x + 6, 0));
    }
}
