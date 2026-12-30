using System.ComponentModel;
using System.Drawing;
using System.Drawing.Printing;
using System.Runtime.Versioning;
using MusicDirector.Core.Export;

namespace MusicDirector.App;

/// <summary>Prints logs on an installed Windows printer with System.Drawing.Printing (GDI+): the page is laid out by the pure
/// <see cref="PrintLayout"/> and this class only measures text and draws what the layout says. Every failure comes back as a PrintResult.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPrintService : IPrintService
{
    private const double MarginUnits = 10 / 25.4 * 100;   // 10 mm in 1/100 inch, the unit a printer page is drawn in

    public IReadOnlyList<PrinterInfo> ListPrinters()
    {
        try
        {
            var names = PrinterSettings.InstalledPrinters.Cast<string>().ToList();
            string? def = null;
            try { var ps = new PrinterSettings(); if (ps.IsValid) def = ps.PrinterName; } catch { }
            return PrinterChoice.Order(names, def);
        }
        catch { return Array.Empty<PrinterInfo>(); }   // the spooler is not running or access is denied: the dialog says no printers
    }

    public Task<PrintResult> PrintAsync(PrintRequest request, CancellationToken ct = default) => Task.Run(() => Print(request, ct));   // not given the token: a cancelled one must come back as a result, never a thrown TaskCanceledException

    private static PrintResult Print(PrintRequest r, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (r.Job.Logs.Count == 0) return new PrintResult(false, "There is nothing to print.");
            var settings = new PrinterSettings { PrinterName = r.PrinterName, Copies = (short)PrinterChoice.ClampCopies(r.Copies) };
            if (!settings.IsValid) return new PrintResult(false, $"The printer \"{r.PrinterName}\" was not found. Choose another printer.");
            settings.DefaultPageSettings.Landscape = r.Landscape;
            settings.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);
            using var doc = new PrintDocument { PrinterSettings = settings, DocumentName = "Music Director log", PrintController = new StandardPrintController() };
            doc.OriginAtMargins = false;
            PrintLayoutResult? layout = null; int pageIndex = 0; string? drawError = null;
            using var normal = new Font("Arial", 9f, FontStyle.Regular, GraphicsUnit.Point);
            using var italic = new Font("Arial", 9f, FontStyle.Italic, GraphicsUnit.Point);
            using var bold = new Font("Arial", 9f, FontStyle.Bold, GraphicsUnit.Point);
            using var title = new Font("Arial", 14f, FontStyle.Bold, GraphicsUnit.Point);
            using var fmt = (StringFormat)StringFormat.GenericTypographic.Clone();   // one format for the whole job, measuring and drawing
            doc.PrintPage += (_, e) =>
            {
                try
                {
                    var g = e.Graphics!;
                    var m = new GdiMeasurer(g, fmt, normal, italic, bold, title);
                    // the printer cannot print on its edge: the foot margin is at least the unprintable strip plus 3 mm, so the footer is never clipped
                    var hardBottom = Math.Max(0, e.PageBounds.Height - e.PageSettings.HardMarginY - g.VisibleClipBounds.Height);
                    layout ??= PrintLayout.Layout(r.Job, new PrintPageSpec(e.PageBounds.Width, e.PageBounds.Height, MarginUnits, 100.0 / 96, Math.Max(MarginUnits, hardBottom + 3 / 25.4 * 100)), m);
                    g.TranslateTransform(-e.PageSettings.HardMarginX, -e.PageSettings.HardMarginY);   // the layout works from the paper's corner, GDI from the printable area's
                    Draw(g, layout.Pages[pageIndex], layout, r.Job, m, fmt, normal, italic, bold, title);
                    pageIndex++;
                    e.HasMorePages = pageIndex < layout.Pages.Count;
                }
                catch (Exception ex) { drawError = ex.Message; e.Cancel = true; e.HasMorePages = false; }
            };
            doc.Print();
            return drawError is null ? new PrintResult(true, "") : new PrintResult(false, "Could not prepare the page: " + drawError);
        }
        catch (OperationCanceledException) { return new PrintResult(false, "Printing was cancelled."); }
        catch (InvalidPrinterException) { return new PrintResult(false, $"The printer \"{r.PrinterName}\" is not available. Check that it is installed and turned on, or choose another printer."); }
        catch (Win32Exception ex) { return new PrintResult(false, "Windows could not print to " + r.PrinterName + ": " + ex.Message); }
        catch (Exception ex) { return new PrintResult(false, "Printing failed: " + (ex.Message.Length > 0 ? ex.Message : ex.GetType().Name)); }
    }

    private static void Draw(Graphics g, PrintPage pg, PrintLayoutResult layout, PrintJob job, GdiMeasurer m, StringFormat fmt, Font normal, Font italic, Font bold, Font titleFont)
    {
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
        var left = (float)layout.ColumnX[0];
        var right = (float)(layout.ColumnX[^1] + layout.ColumnWidth[^1]);
        var lh = m.LineHeight(PrintTextStyle.Normal);
        var pad = (float)(lh * 0.25);
        var top = (float)(pg.HeaderRowY - m.LineHeight(PrintTextStyle.Title) - lh - lh * 0.6);
        var lineW = right - left;
        g.DrawString(PrintLayout.Wrap(pg.Title, lineW, m, PrintTextStyle.Title, 1)[0], titleFont, Brushes.Black, left, top, fmt);   // a long header is cut with an ellipsis, not run off the paper
        g.DrawString(PrintLayout.Wrap(pg.Subtitle, lineW, m, PrintTextStyle.Normal, 1)[0], normal, Brushes.DimGray, left, top + (float)m.LineHeight(PrintTextStyle.Title), fmt);

        g.FillRectangle(Brushes.Black, left, (float)pg.HeaderRowY, right - left, (float)pg.HeaderRowHeight);
        for (int i = 0; i < layout.Columns.Count; i++)
            g.DrawString(layout.Columns[i].Label, bold, Brushes.White, (float)(layout.ColumnX[i] + layout.CellPadding), (float)(pg.HeaderRowY + pad), fmt);

        using var rule = new Pen(Color.Silver, 0.5f);
        using var grey = new SolidBrush(Color.FromArgb(236, 236, 236));
        using var textGrey = new SolidBrush(Color.FromArgb(85, 85, 85));
        foreach (var row in pg.Rows)
        {
            var y = (float)row.Y;
            if (row.Kind == PrintRowKind.Hour)
            {
                g.DrawString(row.Cells[0][0], bold, Brushes.Black, left + (float)layout.CellPadding, y + pad + (float)(lh * 0.4), fmt);
                g.DrawLine(Pens.Black, left, y + (float)row.Height, right, y + (float)row.Height);
                continue;
            }
            var song = row.Entry?.IsSong ?? true;
            if (!song) g.FillRectangle(grey, left, y, right - left, (float)row.Height);
            var font = song ? normal : italic;
            var brush = song ? Brushes.Black : textGrey;
            for (int i = 0; i < row.Cells.Count; i++)
                for (int l = 0; l < row.Cells[i].Count; l++)
                    g.DrawString(row.Cells[i][l], font, brush, (float)(layout.ColumnX[i] + layout.CellPadding), y + pad + l * (float)m.LineHeight(row.Style), fmt);
            g.DrawLine(rule, left, y + (float)row.Height, right, y + (float)row.Height);
        }
        g.DrawString("Generated by Music Director", normal, Brushes.Gray, left, (float)pg.FooterY, fmt);
        if (job.PageNumbers)
        {
            var label = $"Page {pg.PageInLog} of {pg.PagesInLog}";
            g.DrawString(label, normal, Brushes.Gray, right - (float)m.TextWidth(label, PrintTextStyle.Normal), (float)pg.FooterY, fmt);
        }
    }

    private sealed class GdiMeasurer : IPrintMeasurer
    {
        private readonly Graphics _g; private readonly StringFormat _fmt; private readonly Font _normal, _italic, _bold, _title;
        public GdiMeasurer(Graphics g, StringFormat fmt, Font normal, Font italic, Font bold, Font title) { _g = g; _fmt = fmt; _normal = normal; _italic = italic; _bold = bold; _title = title; }
        private Font Of(PrintTextStyle s) => s switch { PrintTextStyle.Italic => _italic, PrintTextStyle.Bold => _bold, PrintTextStyle.Title => _title, _ => _normal };
        public double TextWidth(string text, PrintTextStyle style) => _g.MeasureString(text, Of(style), PointF.Empty, _fmt).Width;
        public double LineHeight(PrintTextStyle style) => Of(style).GetHeight(_g);
    }
}
