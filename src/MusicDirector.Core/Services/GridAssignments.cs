using System.Globalization;
using MusicDirector.Core.Models;

namespace MusicDirector.Core.Services;

/// <summary>Which week grid a date uses: the pure rules behind date assignments (nothing here reads the database).
/// A one-time range covers exactly its dates. A yearly range recurs on the same month and day every year from its start on, also across the year end (Dec 30 - Jan 2);
/// a Feb 29 bound falls on Feb 28 in a year that has none; a range of a year or longer covers every day. When several cover a date the SHORTEST range wins
/// (a single day beats a week), a tie goes to the one made last; none covering means the station's default grid.</summary>
public static class GridAssignments
{
    /// <summary>Days in the range as entered (start and end both counted).</summary>
    public static int SpanDays(GridAssignment a) => Math.Max(1, a.EndDate.DayNumber - a.StartDate.DayNumber + 1);

    private static DateOnly Make(int year, int month, int day) => new(year, month, Math.Min(day, DateTime.DaysInMonth(year, month)));

    /// <summary>The stretches of dates the assignment covers in the given year (a yearly range that crosses the year end starts in that year and ends in the next, so up to two
    /// stretches of an earlier year can reach into it: ask for the year before as well). One-time: its one range, whatever the year.</summary>
    public static IEnumerable<(DateOnly Start, DateOnly End)> Occurrences(GridAssignment a, int year)
    {
        if (!a.RepeatYearly)
        {
            if (a.StartDate.Year <= year && year <= a.EndDate.Year) yield return (a.StartDate, a.EndDate);
            yield break;
        }
        if (year < a.StartDate.Year) yield break;
        if (SpanDays(a) >= 365) { yield return (year == a.StartDate.Year ? a.StartDate : new DateOnly(year, 1, 1), new DateOnly(year, 12, 31)); yield break; }
        bool crossing = (a.StartDate.Month * 100 + a.StartDate.Day) > (a.EndDate.Month * 100 + a.EndDate.Day);
        var s = Make(year, a.StartDate.Month, a.StartDate.Day);
        var e = Make(crossing ? year + 1 : year, a.EndDate.Month, a.EndDate.Day);
        if (s < a.StartDate) s = a.StartDate;
        if (e >= s) yield return (s, e);
    }

    public static bool Covers(GridAssignment a, DateOnly d)
    {
        if (!a.RepeatYearly) return d >= a.StartDate && d <= a.EndDate;
        if (d < a.StartDate) return false;
        foreach (var y in new[] { d.Year - 1, d.Year })
            foreach (var (s, e) in Occurrences(a, y))
                if (d >= s && d <= e) return true;
        return false;
    }

    /// <summary>The assignment that decides the date, or null (use the default grid). Shortest range wins, then the most recently created.</summary>
    public static GridAssignment? Resolve(IEnumerable<GridAssignment> assignments, DateOnly d) =>
        assignments.Where(a => Covers(a, d))
            .OrderBy(SpanDays).ThenByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id, StringComparer.Ordinal)
            .FirstOrDefault();

    /// <summary>"Dec 24-26", "Dec 24", "Dec 30 - Jan 2"; a one-time range also carries its year ("Dec 24-26, 2026"), a yearly one says "every year".</summary>
    public static string Label(GridAssignment a)
    {
        var ci = CultureInfo.InvariantCulture;
        string Md(DateOnly d) => d.ToString("MMM d", ci);
        string text;
        if (a.StartDate == a.EndDate) text = Md(a.StartDate);
        else if (a.StartDate.Month == a.EndDate.Month && a.StartDate.Year == a.EndDate.Year) text = $"{Md(a.StartDate)}-{a.EndDate.Day}";
        else text = $"{Md(a.StartDate)} - {Md(a.EndDate)}";
        if (a.RepeatYearly) return text + " every year";
        if (a.StartDate.Year == a.EndDate.Year) return text + ", " + a.StartDate.Year.ToString(ci);
        return $"{a.StartDate.ToString("MMM d, yyyy", ci)} - {a.EndDate.ToString("MMM d, yyyy", ci)}";
    }

    /// <summary>The next date on or after the reference on which the assignment applies (null if it never does again): what the "All assignments" list sorts by.</summary>
    public static DateOnly? NextOccurrence(GridAssignment a, DateOnly from)
    {
        DateOnly? best = null;
        for (int y = from.Year - 1; y <= from.Year + 1; y++)
            foreach (var (s, e) in Occurrences(a, y))
            {
                if (e < from) continue;
                var cand = s < from ? from : s;
                if (best is null || cand < best) best = cand;
            }
        return best;
    }

    /// <summary>Where two assignments cover a common date (the first such stretch), or null. Yearly ones are compared over the years they have stretches in, up to a year past the reference.</summary>
    private static (DateOnly Start, DateOnly End)? Overlap(GridAssignment a, GridAssignment b, int lastYear)
    {
        int first = Math.Min(a.StartDate.Year, b.StartDate.Year) - 1;
        int last = Math.Min(Math.Max(Math.Max(a.EndDate.Year, b.EndDate.Year), lastYear), first + 80);
        for (int y = first; y <= last; y++)
            foreach (var (s1, e1) in Occurrences(a, y))
                foreach (var (s2, e2) in Occurrences(b, y))
                {
                    var s = s1 > s2 ? s1 : s2; var e = e1 < e2 ? e1 : e2;
                    if (s <= e) return (s, e);
                }
        return null;
    }

    /// <summary>One warning per assignment that shares dates with another of the same station: which grid, which dates, and that the shorter range wins (the one made last on a tie).
    /// Keyed by assignment id. gridName maps a grid id to its name.</summary>
    public static Dictionary<string, List<string>> OverlapWarnings(IReadOnlyList<GridAssignment> assignments, Func<string, string> gridName, DateOnly today)
    {
        var res = new Dictionary<string, List<string>>();
        var ci = CultureInfo.InvariantCulture;
        assignments = assignments.Where(a => a.RepeatYearly || a.EndDate >= today).ToList();   // a range that is over (an imported one, say) is history, not a conflict
        foreach (var a in assignments)
            foreach (var b in assignments)
            {
                if (a.Id == b.Id || a.StationId != b.StationId) continue;
                if (Overlap(a, b, today.Year + 1) is not { } o) continue;
                var shared = o.Start == o.End ? o.Start.ToString("MMM d", ci) : o.Start.Month == o.End.Month ? $"{o.Start.ToString("MMM d", ci)}-{o.End.Day}" : $"{o.Start.ToString("MMM d", ci)} - {o.End.ToString("MMM d", ci)}";
                int sa = SpanDays(a), sb = SpanDays(b);
                var who = sa == sb ? "they are the same length: the one added last wins" : "the shorter range wins";
                if (!res.TryGetValue(a.Id, out var l)) res[a.Id] = l = new List<string>();
                l.Add($"overlaps '{gridName(b.GridId)}' {shared}: {who}");
            }
        return res;
    }
}

/// <summary>The grid chosen for one date and why.</summary>
public sealed record GridChoice(WeekGrid? Grid, GridAssignment? Assignment, bool IsOverride, string? FellBackFrom = null)
{
    /// <summary>"" when the default grid was used the ordinary way, otherwise a sentence for the generate result.</summary>
    public string Note
    {
        get
        {
            if (Grid is null) return "";
            if (Grid.IsDefault && !Grid.IsHoliday && !IsOverride && FellBackFrom is null) return "";   // the ordinary case: nothing to say
            if (FellBackFrom is not null) return $"Grid '{FellBackFrom}' has no usable clocks; used the default grid '{Grid.Name}'.";
            if (IsOverride) return $"Used grid '{Grid.Name}' (chosen for this run).";
            if (Assignment is not null) return $"Used grid '{Grid.Name}' (assigned {GridAssignments.Label(Assignment)}).";
            return "";
        }
    }
}
