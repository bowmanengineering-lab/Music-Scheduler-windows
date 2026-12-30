using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;

namespace MusicDirector.Core.Services;

/// <summary>One bubble of the play map: a day and an hour, and how often the song (or its artist) plays in it.</summary>
/// <param name="Kind">"history" (a past log), "scheduled" (a log already made for a coming day) or "projected" (no log yet: the expected rotation).</param>
/// <param name="Problem">The song (or artist) plays more than once in that hour: drawn red.</param>
public sealed record PlayCell(DateOnly Date, int Hour, double Value, string Kind, bool Problem);

/// <summary>How often the titles or artists of a category come round, against the separation a rule asks for.</summary>
public sealed record RotationEstimate(int Songs, int Artists, double PlaysPerDay, double SongRepeatMinutes, double ArtistRepeatMinutes);

/// <summary>
/// The play map: for one song (or all the songs of its artist), a grid of days against hours. Past days and days that already have a log show what was
/// scheduled; days further ahead show the projected rotation: the music positions the clocks give the song's category in that hour, shared among the
/// category's active songs that are allowed in that hour. A song that plays twice in the same hour is flagged.
/// </summary>
public sealed class PlayMapService
{
    private readonly Db _db;
    private readonly ScheduleService _schedule;
    public PlayMapService(Db db, ScheduleService schedule) { _db = db; _schedule = schedule; }

    public List<PlayCell> Map(Tenant t, string songId, DateOnly from, DateOnly to, DateOnly today, bool byArtist)
    {
        using var c = _db.Open();
        var song = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id AND group_id = @g", new { id = songId, g = t.GroupId }) ?? throw new NotFoundException("Song not found");
        var ids = byArtist
            ? Db.Query<Song>(c, "SELECT * FROM songs WHERE artist_id = @a AND group_id = @g", new { a = song.ArtistId, g = t.GroupId })
            : new List<Song> { song };
        var idSet = ids.Select(s => s.Id).ToHashSet();

        // what the logs hold
        var rows = Db.Rows(c, @"SELECT l.schedule_date, e.hour, e.song_id FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id
                                WHERE l.station_id = @s AND l.schedule_date >= @a AND l.schedule_date <= @b AND e.song_id IS NOT NULL AND COALESCE(e.air_status, '') <> 'missed'",
            new { s = t.StationId, a = Db.FormatDate(from), b = Db.FormatDate(to) });
        var counts = new Dictionary<(DateOnly, int), int>();
        foreach (var r in rows)
        {
            if (!idSet.Contains(r[2]?.ToString() ?? "")) continue;
            var d = Db.ParseDate(r[0]); if (d is null) continue;
            var key = (d.Value, Convert.ToInt32(r[1]));
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        foreach (var r in Db.Rows(c, "SELECT song_id, played_at FROM air_extras WHERE station_id = @s AND played_at >= @a AND played_at < @b",
                     new { s = t.StationId, a = from.ToDateTime(TimeOnly.MinValue), b = to.AddDays(1).ToDateTime(TimeOnly.MinValue) }))
        {
            if (!idSet.Contains(r[0]?.ToString() ?? "") || Db.ParseDateTime(r[1]) is not { } at) continue;   // plays that aired without being scheduled
            var key = (DateOnly.FromDateTime(at), at.Hour);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        var haveLog = Db.Rows(c, "SELECT schedule_date FROM schedule_logs WHERE station_id = @s AND schedule_date >= @a AND schedule_date <= @b",
            new { s = t.StationId, a = Db.FormatDate(from), b = Db.FormatDate(to) }).Select(r => Db.ParseDate(r[0])).Where(d => d is not null).Select(d => d!.Value).ToHashSet();

        var cells = new List<PlayCell>();
        var projector = new Projector(c, _schedule, t, ids.Where(s => s.IsActive).ToList());
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (haveLog.Contains(d) || d <= today)
            {
                var kind = d <= today ? "history" : "scheduled";
                for (int h = 0; h < 24; h++)
                    if (counts.TryGetValue((d, h), out var n)) cells.Add(new PlayCell(d, h, n, kind, n >= 2));
            }
            else
            {
                for (int h = 0; h < 24; h++)
                {
                    var v = projector.Expected(d, h);
                    if (v >= 0.02) cells.Add(new PlayCell(d, h, v, "projected", false));
                }
            }
        }
        return cells;
    }

    /// <summary>Expected plays of a set of songs in a coming hour, from the clocks and the category pools.</summary>
    private sealed class Projector
    {
        private readonly Microsoft.Data.Sqlite.SqliteConnection _c; private readonly ScheduleService _schedule; private readonly Tenant _t; private readonly List<Song> _songs;
        private readonly Dictionary<string, List<(string? Cat, List<string> Alt)>> _musicPositions = new();
        private readonly Dictionary<(string Cat, int Dow, int Hour), int> _pool = new();
        private readonly Dictionary<string, List<Song>> _catSongs = new();
        public Projector(Microsoft.Data.Sqlite.SqliteConnection c, ScheduleService schedule, Tenant t, List<Song> songs) { _c = c; _schedule = schedule; _t = t; _songs = songs; }

        private List<(string? Cat, List<string> Alt)> Positions(string clockId)
        {
            if (_musicPositions.TryGetValue(clockId, out var l)) return l;
            l = Db.Query<ClockPosition>(_c, "SELECT * FROM clock_positions WHERE clock_id = @c AND position_type = 'music'", new { c = clockId }).Select(p => (p.CategoryId, p.AlternateCategoryIds)).ToList();
            return _musicPositions[clockId] = l;
        }

        private int Pool(string cat, DateOnly d, int hour)
        {
            var dow = RuleChecks.Weekday(d.ToDateTime(TimeOnly.MinValue));
            if (_pool.TryGetValue((cat, dow, hour), out var n)) return n;
            if (!_catSongs.TryGetValue(cat, out var songs))
                _catSongs[cat] = songs = Db.Query<Song>(_c, "SELECT * FROM songs WHERE category_id = @k AND group_id = @g AND is_active = 1", new { k = cat, g = _t.GroupId });
            var at = d.ToDateTime(new TimeOnly(hour, 0));
            return _pool[(cat, dow, hour)] = songs.Count(s => RuleChecks.PassesDaypart(s, at));
        }

        private readonly Dictionary<DateOnly, (string? Main, Dictionary<int, string> HourMap)> _clockMaps = new();

        public double Expected(DateOnly d, int hour)
        {
            if (!_clockMaps.TryGetValue(d, out var cm)) _clockMaps[d] = cm = ScheduleService.ClockMapForDate(_c, _t, d);   // once a day, on the open connection
            var (main, hourMap) = cm;
            var clockId = hourMap.TryGetValue(hour, out var hc) ? hc : main;
            if (clockId is null) return 0;
            var at = d.ToDateTime(new TimeOnly(hour, 0));
            double total = 0;
            foreach (var s in _songs)
            {
                if (!RuleChecks.PassesDaypart(s, at)) continue;
                int slots = Positions(clockId).Count(p => p.Cat == s.CategoryId);
                if (slots == 0) continue;
                var pool = Pool(s.CategoryId, d, hour);
                if (pool > 0) total += (double)slots / pool;
            }
            return total;
        }
    }

    /// <summary>The active songs and distinct artists in a category (the pools a rotation shares its plays among).</summary>
    public (int Songs, int Artists) Pool(Tenant t, string categoryId)
    {
        using var c = _db.Open();
        var r = Db.Rows(c, "SELECT COUNT(*), COUNT(DISTINCT CASE WHEN artist_id != '' THEN artist_id END) FROM songs WHERE category_id = @k AND group_id = @g AND is_active = 1", new { k = categoryId, g = t.GroupId }).First();
        return (Convert.ToInt32(r[0]), Convert.ToInt32(r[1]));
    }

    /// <summary>Music positions per week of each category, over a normal week of the default grid (or the first clock). One connection, each distinct clock read once.</summary>
    private Dictionary<string, double> WeekPlays(Microsoft.Data.Sqlite.SqliteConnection c, Tenant t)
    {
        var perWeek = new Dictionary<string, double>();
        var monday = DateOnly.FromDateTime(DateTime.Today); while (monday.DayOfWeek != DayOfWeek.Monday) monday = monday.AddDays(-1);
        var clockCats = new Dictionary<string, List<(string Cat, int N)>>();
        for (int i = 0; i < 7; i++)
        {
            var (main, hourMap) = ScheduleService.ClockMapForDate(c, t, monday.AddDays(i));
            for (int h = 0; h < 24; h++)
            {
                var clockId = hourMap.TryGetValue(h, out var hc) ? hc : main;
                if (clockId is null) continue;
                if (!clockCats.TryGetValue(clockId, out var list))
                    clockCats[clockId] = list = Db.Rows(c, "SELECT category_id, COUNT(*) FROM clock_positions WHERE clock_id = @c AND position_type = 'music' AND category_id IS NOT NULL GROUP BY category_id", new { c = clockId })
                        .Select(r => (r[0]!.ToString()!, Convert.ToInt32(r[1]))).ToList();
                foreach (var (cat, n) in list) perWeek[cat] = perWeek.GetValueOrDefault(cat) + n;
            }
        }
        return perWeek;
    }

    private static RotationEstimate Build(int songs, int artists, double perWeek)
    {
        if (perWeek <= 0) return new RotationEstimate(songs, artists, 0, double.PositiveInfinity, double.PositiveInfinity);
        double perDay = perWeek / 7.0;
        // every song comes round once per (songs / plays per day) days; the artists likewise, but their songs are shared out among fewer names
        return new RotationEstimate(songs, artists, perDay, songs / perDay * 24 * 60, artists / perDay * 24 * 60);
    }

    /// <summary>The estimate for every active music category, tightest first (the station-wide rules page uses the worst case).</summary>
    public List<(Category Category, RotationEstimate Estimate)> EstimateAll(Tenant t)
    {
        using var c = _db.Open();
        var cats = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g AND is_active = 1 AND category_type = 'music'", new { g = t.GroupId });
        var week = WeekPlays(c, t);
        var pools = Db.Rows(c, "SELECT category_id, COUNT(*), COUNT(DISTINCT CASE WHEN artist_id != '' THEN artist_id END) FROM songs WHERE group_id = @g AND is_active = 1 GROUP BY category_id", new { g = t.GroupId })
            .ToDictionary(r => r[0]?.ToString() ?? "", r => (Songs: Convert.ToInt32(r[1]), Artists: Convert.ToInt32(r[2])));
        var list = new List<(Category, RotationEstimate)>();
        foreach (var cat in cats)
        {
            if (!pools.TryGetValue(cat.Id, out var p) || p.Songs == 0) continue;
            var e = Build(p.Songs, p.Artists, week.GetValueOrDefault(cat.Id));
            if (e.PlaysPerDay > 0) list.Add((cat, e));
        }
        return list.OrderBy(x => x.Item2.SongRepeatMinutes).ToList();
    }

    /// <summary>How soon the titles and the artists of a category come round, from the week's clocks and the library: separation settings longer than this cannot be respected.</summary>
    public RotationEstimate? Estimate(Tenant t, string categoryId)
    {
        using var c = _db.Open();
        var (songs, artists) = Pool(t, categoryId);
        if (songs == 0) return null;
        return Build(songs, artists, WeekPlays(c, t).GetValueOrDefault(categoryId));
    }
}
