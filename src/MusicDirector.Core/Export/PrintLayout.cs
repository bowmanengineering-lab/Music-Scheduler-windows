using System.Globalization;
using System.Text;

namespace MusicDirector.Core.Export;

public enum PrintTextStyle { Normal, Italic, Bold, Title }

/// <summary>What the layout needs to know about the font: the width of a text and the height of a line, in the page's own unit
/// (the Windows printer works in 1/100 inch). A test supplies a fixed-width one, so the layout stays a pure function.</summary>
public interface IPrintMeasurer
{
    double TextWidth(string text, PrintTextStyle style);
    double LineHeight(PrintTextStyle style);
}

/// <summary>One day's log to print.</summary>
public sealed record PrintLog(DateOnly Date, string Station, IReadOnlyList<ExportEntry> Entries);

/// <summary>Everything a print needs apart from the printer: the logs and how the Settings say they look.</summary>
public sealed record PrintJob(string Header, IReadOnlyList<ExportEngines.FieldSpec> Columns, bool PageNumbers, int EntriesPerPage, IReadOnlyList<PrintLog> Logs);

/// <summary>The paper: size and margin in the page unit (BottomMargin, when given, replaces the margin at the foot: a printer's unprintable edge can be wider), and how many page units a CSS pixel (the width in the column settings) is.</summary>
public sealed record PrintPageSpec(double Width, double Height, double Margin, double UnitsPerPixel = 1, double? BottomMargin = null);

public enum PrintRowKind { Data, Hour }

public sealed class PrintRow
{
    public PrintRowKind Kind { get; init; }
    /// <summary>The log line (null for an hour separator).</summary>
    public ExportEntry? Entry { get; init; }
    public PrintTextStyle Style { get; init; }
    /// <summary>The wrapped text of each column (Data), or the single hour label (Hour).</summary>
    public IReadOnlyList<IReadOnlyList<string>> Cells { get; init; } = Array.Empty<IReadOnlyList<string>>();
    public double Y { get; set; }
    public double Height { get; init; }
}

public sealed class PrintPage
{
    public int LogIndex { get; init; }
    public int PageInLog { get; init; }
    public int PagesInLog { get; set; }
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public double HeaderRowY { get; init; }
    public double HeaderRowHeight { get; init; }
    public double FooterY { get; init; }
    public List<PrintRow> Rows { get; } = new();
}

public sealed class PrintLayoutResult
{
    public IReadOnlyList<ExportEngines.FieldSpec> Columns { get; init; } = Array.Empty<ExportEngines.FieldSpec>();
    /// <summary>Left edge and width of each column, from the left margin.</summary>
    public double[] ColumnX { get; init; } = Array.Empty<double>();
    public double[] ColumnWidth { get; init; } = Array.Empty<double>();
    public double CellPadding { get; init; }
    public List<PrintPage> Pages { get; } = new();
}

/// <summary>Pure pagination of printed logs: column widths, wrapped rows, page breaks, a repeated header row on every page,
/// "Page X of Y" per log and a new page for each day. Knows nothing about printers or fonts beyond <see cref="IPrintMeasurer"/>.</summary>
public static class PrintLayout
{
    public const int MaxCellLines = 3;

    public static PrintLayoutResult Layout(PrintJob job, PrintPageSpec page, IPrintMeasurer m)
    {
        var cols = job.Columns.Count > 0 ? job.Columns : ExportEngines.DefaultPrintColumns;
        var allEntries = job.Logs.SelectMany(l => l.Entries).ToList();
        var lh = m.LineHeight(PrintTextStyle.Normal);
        var pad = lh * 0.25;
        var cellPad = lh * 0.4;
        double left = page.Margin, usable = Math.Max(1, page.Width - 2 * page.Margin);
        var widths = ColumnWidths(cols, allEntries, usable, m, cellPad, page.UnitsPerPixel);
        var xs = new double[cols.Count];
        double x = left;
        for (int i = 0; i < cols.Count; i++) { xs[i] = x; x += widths[i]; }
        var result = new PrintLayoutResult { Columns = cols, ColumnX = xs, ColumnWidth = widths, CellPadding = cellPad };

        var titleH = m.LineHeight(PrintTextStyle.Title);
        var subH = lh;
        var headH = m.LineHeight(PrintTextStyle.Bold) + 2 * pad;
        var top = page.Margin;
        var tableTop = top + titleH + subH + lh * 0.6;
        var footerY = page.Height - (page.BottomMargin ?? page.Margin) - lh;
        var bottom = footerY - lh * 0.3;   // the table ends above the footer line

        for (int li = 0; li < job.Logs.Count; li++)
        {
            var log = job.Logs[li];
            var title = string.IsNullOrEmpty(job.Header) ? $"{log.Station} — Music Log" : job.Header;
            var sub = log.Date.ToString("dddd, MMMM dd, yyyy", CultureInfo.InvariantCulture) + " · " + ExportEngines.CountsText(log.Entries);
            var first = result.Pages.Count;
            PrintPage? cur = null; double y = 0; int onPage = 0;
            PrintPage NewPage()
            {
                var pg = new PrintPage { LogIndex = li, PageInLog = result.Pages.Count - first + 1, Title = title, Subtitle = sub, HeaderRowY = tableTop, HeaderRowHeight = headH, FooterY = footerY };
                result.Pages.Add(pg); y = tableTop + headH; onPage = 0;
                return pg;
            }
            cur = NewPage();
            int? lastHour = null;
            foreach (var e in log.Entries)
            {
                PrintRow? sep = null;
                PrintRow Heading(int hr, bool continued) => new()
                {
                    Kind = PrintRowKind.Hour, Style = PrintTextStyle.Bold, Height = m.LineHeight(PrintTextStyle.Bold) + 2 * pad + lh * 0.4,
                    Cells = new[] { (IReadOnlyList<string>)new[] { $"{hr:00}:00" + (continued ? " (continued)" : "") } },
                };
                if (e.Hour is { } hr && hr != lastHour) { lastHour = hr; sep = Heading(hr, false); }
                var row = DataRow(e, cols, widths, cellPad, pad, m);
                var need = row.Height + (sep?.Height ?? 0);
                bool full = job.EntriesPerPage > 0 && onPage >= job.EntriesPerPage;
                if (cur.Rows.Count > 0 && (sep is not null || full || y + need > bottom))   // one hour per page (a new hour starts a new page); an hour heading never ends a page on its own
                {
                    cur = NewPage();
                    if (sep is null && e.Hour is { } ch) sep = Heading(ch, true);   // the hour carries on over the page: say which one at the top
                }
                if (sep is not null) { sep.Y = y; cur.Rows.Add(sep); y += sep.Height; }
                row.Y = y; cur.Rows.Add(row); y += row.Height; onPage++;
            }
            for (int i = first; i < result.Pages.Count; i++) result.Pages[i].PagesInLog = result.Pages.Count - first;
        }
        return result;
    }

    private static PrintRow DataRow(ExportEntry e, IReadOnlyList<ExportEngines.FieldSpec> cols, double[] widths, double cellPad, double pad, IPrintMeasurer m)
    {
        var style = e.IsSong ? PrintTextStyle.Normal : PrintTextStyle.Italic;
        var cells = new List<IReadOnlyList<string>>();
        int maxLines = 1;
        for (int i = 0; i < cols.Count; i++)
        {
            var lines = Wrap(e.Field(cols[i].Field), widths[i] - 2 * cellPad, m, style, MaxCellLines);
            cells.Add(lines); maxLines = Math.Max(maxLines, lines.Count);
        }
        return new PrintRow { Kind = PrintRowKind.Data, Entry = e, Style = style, Cells = cells, Height = maxLines * m.LineHeight(style) + 2 * pad };
    }

    /// <summary>Column widths that fill the line: a width given in the settings (px, % or em) is kept, short fields (time, duration...)
    /// take what their widest value needs, and the text columns share the rest (title and artist get the most). If that is too wide, all shrink alike.</summary>
    public static double[] ColumnWidths(IReadOnlyList<ExportEngines.FieldSpec> cols, IReadOnlyList<ExportEntry> entries, double total, IPrintMeasurer m, double cellPad, double unitsPerPixel)
    {
        var w = new double[cols.Count];
        var weight = new double[cols.Count];
        var lh = m.LineHeight(PrintTextStyle.Normal);
        for (int i = 0; i < cols.Count; i++)
        {
            var c = cols[i];
            var css = c.Width.Trim();
            if (css.EndsWith('%') && double.TryParse(css[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct)) w[i] = total * pct / 100;
            else if (css.EndsWith("px", StringComparison.Ordinal) && double.TryParse(css[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var px)) w[i] = px * unitsPerPixel;
            else if (css.EndsWith("em", StringComparison.Ordinal) && double.TryParse(css[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var em)) w[i] = em * lh;
            else if (css.Length > 0 && double.TryParse(css, NumberStyles.Float, CultureInfo.InvariantCulture, out var bare)) w[i] = bare * unitsPerPixel;
            else if (IsTextField(c.Field)) { weight[i] = c.Field == "title" ? 3 : c.Field is "artist" or "file_path" ? 2 : 1.5; }
            else
            {
                double widest = m.TextWidth(c.Label, PrintTextStyle.Bold);
                foreach (var e in entries) { var v = e.Field(c.Field); if (v.Length > 0) widest = Math.Max(widest, m.TextWidth(v, e.IsSong ? PrintTextStyle.Normal : PrintTextStyle.Italic)); }
                w[i] = Math.Min(widest + 2 * cellPad, total * 0.25);
            }
            if (weight[i] == 0) w[i] = Math.Max(w[i], lh * 2);
        }
        var fixedSum = w.Sum();
        var weights = weight.Sum();
        if (weights > 0)
        {
            var rest = Math.Max(total * 0.3, total - fixedSum);   // fixed columns never squeeze the text columns below ~30% of the line
            for (int i = 0; i < cols.Count; i++) if (weight[i] > 0) w[i] = Math.Max(lh * 4, rest * weight[i] / weights);
        }
        var sum = w.Sum();
        if (sum > 0 && Math.Abs(sum - total) > 0.001 && sum > total)   // too wide: shrink alike (no text column and too narrow: leave it, the table is just narrower than the paper)
            for (int i = 0; i < w.Length; i++) w[i] *= total / sum;
        return w;
    }

    private static bool IsTextField(string f) => f is "title" or "artist" or "file_path" or "category_name";

    /// <summary>Greedy word wrap to a width; a word wider than the cell is cut; more than maxLines ends in an ellipsis.</summary>
    public static IReadOnlyList<string> Wrap(string text, double width, IPrintMeasurer m, PrintTextStyle style, int maxLines)
    {
        text = ExportEngines.Clean(text);
        if (text.Length == 0) return new[] { "" };
        if (width < 1) width = 1;
        var lines = new List<string>();
        var cur = new StringBuilder();
        bool Fits(string s) => m.TextWidth(s, style) <= width;
        void Flush() { lines.Add(cur.ToString()); cur.Clear(); }
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var w = word;
            while (true)
            {
                var tryText = cur.Length == 0 ? w : cur + " " + w;
                if (Fits(tryText)) { cur.Clear(); cur.Append(tryText); break; }
                if (cur.Length > 0) { Flush(); continue; }
                int n = 1;   // a single word that does not fit: take as many characters as do
                while (n < w.Length && Fits(w[..(n + 1)])) n++;
                lines.Add(w[..n]); w = w[n..];
                if (w.Length == 0) break;
            }
        }
        if (cur.Length > 0) Flush();
        if (lines.Count > maxLines)
        {
            lines.RemoveRange(maxLines, lines.Count - maxLines);
            var last = lines[maxLines - 1];
            while (last.Length > 0 && !Fits(last + "…")) last = last[..^1];
            lines[maxLines - 1] = last.TrimEnd() + "…";
        }
        return lines;
    }
}
