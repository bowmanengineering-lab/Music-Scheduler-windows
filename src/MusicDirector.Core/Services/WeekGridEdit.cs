namespace MusicDirector.Core.Services;

/// <summary>The pure parts of editing a week grid on the Log Grid page (kept out of the control so they can be tested): rectangles of hours and what is done to a grid's 168 slots.</summary>
public static class WeekGridEdit
{
    public const int SlotCount = 168;

    /// <summary>The rectangle between two cells, either way round: (day0, day1, hour0, hour1) inclusive.</summary>
    public static (int D0, int D1, int H0, int H1) Rect((int Day, int Hour) a, (int Day, int Hour) b) =>
        (Math.Min(a.Day, b.Day), Math.Max(a.Day, b.Day), Math.Min(a.Hour, b.Hour), Math.Max(a.Hour, b.Hour));

    public static bool Inside((int D0, int D1, int H0, int H1) r, int day, int hour) => day >= r.D0 && day <= r.D1 && hour >= r.H0 && hour <= r.H1;

    /// <summary>Set the clock (null clears) on every hour of the rectangle. Returns how many hours changed; slots that are not a 168-hour week are left alone.</summary>
    public static int Apply(IList<string?> slots, (int D0, int D1, int H0, int H1) r, string? clockId)
    {
        if (slots.Count != SlotCount) return 0;
        int changed = 0;
        for (int d = Math.Max(0, r.D0); d <= Math.Min(6, r.D1); d++)
            for (int h = Math.Max(0, r.H0); h <= Math.Min(23, r.H1); h++)
                if (slots[d * 24 + h] != clockId) { slots[d * 24 + h] = clockId; changed++; }
        return changed;
    }

    /// <summary>The Grid dropdown's order: the default (non-holiday) grid first, the other regular grids alphabetically, then the holiday grids alphabetically (a default holiday grid stays among them).</summary>
    public static List<T> OrderGrids<T>(IEnumerable<T> grids, Func<T, string> name, Func<T, bool> isDefault, Func<T, bool> isHoliday)
    {
        var list = grids.ToList();
        var top = list.Where(g => !isHoliday(g) && isDefault(g)).OrderBy(name, StringComparer.OrdinalIgnoreCase).Take(1).ToList();
        var regular = list.Where(g => !isHoliday(g) && !top.Contains(g)).OrderBy(name, StringComparer.OrdinalIgnoreCase);
        var holidays = list.Where(isHoliday).OrderBy(name, StringComparer.OrdinalIgnoreCase);
        return top.Concat(regular).Concat(holidays).ToList();
    }

    /// <summary>Clocks by name, any case.</summary>
    public static List<T> OrderClocks<T>(IEnumerable<T> clocks, Func<T, string> name) => clocks.OrderBy(name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The clocks whose name contains the filter text (any case, whitespace trimmed); all of them when it is empty. Order is kept.</summary>
    public static List<T> FilterClocks<T>(IEnumerable<T> clocks, Func<T, string> name, string? filter)
    {
        var f = (filter ?? "").Trim();
        return f.Length == 0 ? clocks.ToList() : clocks.Where(c => name(c).Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}
