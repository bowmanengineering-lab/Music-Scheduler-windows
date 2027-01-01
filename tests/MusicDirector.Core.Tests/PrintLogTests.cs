using System.Text.Json.Nodes;
using MusicDirector.Core.Export;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Tests;

/// <summary>The printed log: every position of the log, how it renders, and the pure pagination the printer uses. No printer is touched.</summary>
public class PrintLogTests
{
    private static readonly DateOnly D = new(2026, 12, 30);

    private static ScheduleService.EntryView Pos(int position, int hour, string type, string title = "", int breakMs = 0, string notes = "", int offset = 0, bool hard = false, Song? song = null, Category? cat = null)
        => new()
        {
            Entry = new ScheduleEntry { Position = position, Hour = hour, ScheduledTime = new DateTime(2026, 12, 30, hour, position % 60, 0), Song = song, Category = cat },
            PositionType = type, EventTitle = title, BreakDurationMs = breakMs, Notes = notes, OffsetSeconds = offset, HardSync = hard,
        };

    private static ScheduleService.LogView SyntheticLog()
    {
        var mus = new Category { Name = "Music", ShortCode = "MUS" };
        var song = new Song { Title = "Hello", CutId = "C1", DurationMs = 200000, Artist = new Artist { Name = "Adele" }, Category = mus };
        return new ScheduleService.LogView
        {
            Log = new ScheduleLog { ScheduleDate = D, StationName = "KFOX" },
            Entries =
            {
                // deliberately out of position order: the printout sorts them
                Pos(9, 7, "music"),
                Pos(1, 6, "music", song: song, cat: mus),
                Pos(2, 6, "spot_break", "Top of Hour Spots", 180000),
                Pos(3, 6, "news", "", 120000),
                Pos(4, 6, "liner", "Station ID", 8000),
                Pos(5, 6, "jingle", "", 5000),
                Pos(6, 6, "sweeper", "Sweep A", 4000),
                Pos(7, 6, "promo", "Morning Show", 30000),
                Pos(8, 6, "faai", "Weather Break", 45000),
                Pos(10, 7, "timesync", offset: 1800, hard: false),
                Pos(11, 7, "timesync", offset: 3605, hard: true),
                Pos(12, 7, "note", notes: "Live read here"),
            },
        };
    }

    [Fact]
    public void BuildPrintEntries_has_every_kind_in_position_order()
    {
        var list = ScheduleService.BuildPrintEntries(SyntheticLog());
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, list.Select(e => e.Position));
        Assert.Equal(new[] { "song", "spot_break", "news", "liner", "jingle", "sweeper", "promo", "faai", "empty", "timesync", "timesync", "note" }, list.Select(e => e.Kind));
        Assert.Equal("Hello", list[0].Title); Assert.Equal("Adele", list[0].Artist); Assert.Equal("MUS", list[0].CategoryCode);
        Assert.Equal("Spot Break — Top of Hour Spots", list[1].Title); Assert.Equal(180, list[1].DurationSec);
        Assert.Equal("News", list[2].Title); Assert.Equal(120, list[2].DurationSec);
        Assert.Equal("Station ID", list[3].Title);
        Assert.Equal("Jingle", list[4].Title);
        Assert.Equal("Sweep A", list[5].Title);
        Assert.Equal("Morning Show", list[6].Title);
        Assert.Equal("Weather Break", list[7].Title); Assert.Equal(45, list[7].DurationSec);
        Assert.Equal("— unscheduled —", list[8].Title);
        Assert.Equal("Time sync :30:00 (soft)", list[9].Title);
        Assert.Equal("Time sync :60:05 (hard)", list[10].Title);
        Assert.Equal("Live read here", list[11].Title);
        Assert.All(list.Skip(1), e => Assert.Equal("", e.Artist));
        Assert.Equal("06:01:00", list[0].ScheduledTime);
    }

    [Fact]
    public void A_spot_break_that_follows_its_element_starts_at_the_elements_time_and_keeps_its_whole_title()
    {
        var longTitle = "20:00 STOPSET 10:30 " + new string('x', 50);
        var a = Pos(2, 6, "spot_break"); var b = Pos(3, 6, "spot_break"); var c = Pos(4, 6, "spot_break");
        var view = new ScheduleService.LogView
        {
            Log = new ScheduleLog { ScheduleDate = D, StationName = "KFOX" },
            Entries =
            {
                new ScheduleService.EntryView { Entry = a.Entry, PositionType = "spot_break", EventTitle = longTitle, BreakDurationMs = 630000, OffsetSeconds = 0, EventStartsAtSeconds = 1200 },   // follows the element: offset 0, the element says :20:00
                new ScheduleService.EntryView { Entry = b.Entry, PositionType = "spot_break", EventTitle = "Own offset wins", BreakDurationMs = 60000, OffsetSeconds = 2700, EventStartsAtSeconds = 1200 },
                new ScheduleService.EntryView { Entry = c.Entry, PositionType = "spot_break", EventTitle = "Floating", BreakDurationMs = 60000 },
            },
        };
        var list = ScheduleService.BuildExportEntries(view, includeSpotBreaks: true);
        Assert.Equal(new[] { "06:20:00", "06:45:00", "06:00:00" }, list.Select(e => e.ScheduledTime));
        var lines = ExportEngines.Generate(list, D, "KFOX", "scott").Content.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("06:20:00,.,COM,DALIVE,\"" + longTitle + "\",,10:30,,L,", lines[0]);   // the title is never shortened
    }

    [Fact]
    public void A_spot_break_and_a_breaknote_carry_the_Ending_typed_in_their_setup_into_the_exports_and_the_printed_log()
    {
        var spot = Pos(2, 6, "spot_break", "Break", breakMs: 630000, offset: 1200);
        var brk = Pos(3, 6, "faai", "[GPT]Weather", breakMs: 20000);
        var view = new ScheduleService.LogView
        {
            Log = new ScheduleLog { ScheduleDate = D, StationName = "KFOX" },
            Entries =
            {
                new ScheduleService.EntryView { Entry = spot.Entry, PositionType = "spot_break", EventTitle = "20:00 STOPSET 10:30", BreakDurationMs = 630000, OffsetSeconds = 1200, EventEnd = "X" },
                new ScheduleService.EntryView { Entry = brk.Entry, PositionType = "faai", EventTitle = "[GPT]Weather", BreakDurationMs = 20000, EventEnd = "M" },
            },
        };
        Assert.Empty(ScheduleService.BuildExportEntries(view, includeBreaknotes: true, namelessBreaknotes: true).Where(e => e.SpotBreak));   // spot breaks only when asked for
        var list = ScheduleService.BuildExportEntries(view, includeBreaknotes: true, namelessBreaknotes: true, includeSpotBreaks: true);
        var s = list.Single(e => e.SpotBreak);
        Assert.Equal((1200, 630, "X"), (s.StartSeconds, s.DurationSec, s.Ending));
        Assert.Equal("M", list.Single(e => e.Breaknote).Ending);
        Assert.Equal(new[] { "X", "M" }, ScheduleService.BuildPrintEntries(view).Select(e => e.Field("ending")));
        var lines = ExportEngines.Generate(list, D, "KFOX", "scott").Content.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("06:20:00,.,COM,DALIVE,\"20:00 STOPSET 10:30\",,10:30,,X,", lines[0]);   // at its start in the hour (the clock offset), not the position's place in the log
        Assert.Equal("06:03:00,,,..,\"[GPT]Weather\",\"\",00:20,,M,", lines[1]);
    }

    [Fact]
    public void A_song_or_element_can_carry_its_own_sync_and_a_hard_one_beats_a_soft_time_sync()
    {
        var mus = new Category { Name = "Music", ShortCode = "MUS" };
        Song S(string t, string sync) => new() { Title = t, CutId = "DA1", DurationMs = 60000, SyncStyle = sync, Artist = new Artist { Name = "A" }, Category = mus };
        var brk = Pos(5, 6, "faai", "Hard Break");
        var view = new ScheduleService.LogView
        {
            Log = new ScheduleLog { ScheduleDate = D, StationName = "KFOX" },
            Entries =
            {
                Pos(1, 6, "music", song: S("Plain", ""), cat: mus),
                Pos(2, 6, "music", song: S("Soft", "soft"), cat: mus),
                Pos(3, 6, "timesync", offset: 1800, hard: false),
                Pos(4, 6, "music", song: S("HardOwn", "hard"), cat: mus),
                new ScheduleService.EntryView { Entry = brk.Entry, PositionType = "faai", EventTitle = "Hard Break", EventSync = "hard" },
                Pos(6, 6, "timesync", offset: 3000, hard: true),
                Pos(7, 6, "music", song: S("AfterHardSync", "soft"), cat: mus),
                Pos(8, 6, "music", song: S("Anchor", "reset"), cat: mus),
            },
        };
        Assert.Equal(new[] { "", "*", "#", "#", "*", "." },ScheduleService.BuildExportEntries(view, includeBreaknotes: true, namelessBreaknotes: true).Where(e => !e.TimeMarker).Select(e => e.SyncMark));
    }

    [Fact]
    public void WideOrbit_log_has_the_ending_and_the_breaknotes_and_time_syncs_as_lines()
    {
        var mus = new Category { Name = "Music", ShortCode = "MUS" };
        Song S(string t, string cart, string end) => new() { Title = t, CutId = cart, DurationMs = 180000, EndStyle = end, Artist = new Artist { Name = "A" }, Category = mus };
        var view = new ScheduleService.LogView
        {
            Log = new ScheduleLog { ScheduleDate = D, StationName = "KFOX" },
            Entries =
            {
                Pos(1, 6, "music", song: S("One", "DA0001", "F"), cat: mus),
                Pos(2, 6, "timesync", offset: 1800, hard: true),
                Pos(3, 6, "faai", "Weather Break", 20000),
                Pos(4, 6, "faai"),
                Pos(5, 6, "music", song: S("Two", "DA0002", "C"), cat: mus),
            },
        };
        var list = ScheduleService.BuildExportEntries(view, includeBreaknotes: true, namelessBreaknotes: true);
        var lines = ExportEngines.Generate(list, D, "KFOX", "wideorbit_log").Content.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5, lines.Length);   // the time sync is a line of its own
        Assert.Equal("06:01:00,,MUS,DA0001,\"One\",\"A\",03:00,00,F,,,,,,,,", lines[0]);
        Assert.Equal("06:02:00,#,,..,\"30:00 SYNC\",\"\",00:00,00,,,,,,,,,", lines[1]);
        Assert.Equal("06:03:00,,,..,\"[GPT]Weather Break\",\"\",00:20,00,,,,,,,,,", lines[2]);   // a breaknote: no category, ".." as its cart, its own title
        Assert.Equal("06:04:00,,,..,\"Breaknote\",\"\",00:00,00,,,,,,,,,", lines[3]);
        Assert.Equal("06:05:00,,MUS,DA0002,\"Two\",\"A\",03:00,00,C,,,,,,,,", lines[4]);
        // FAAI's own log still leaves a breaknote with no event out, and the printed log carries the ending column
        Assert.DoesNotContain(ScheduleService.BuildExportEntries(view, includeBreaknotes: true), e => e.Breaknote && e.Title == "Breaknote");
        Assert.Equal("F", ScheduleService.BuildPrintEntries(view).First(e => e.IsSong).Field("ending"));
        Assert.Contains(ExportEngines.DefaultPrintColumns, c => c.Field == "ending");
    }

    [Fact]
    public void A_time_sync_is_a_line_of_its_own_in_the_WideOrbit_log_soft_star_hard_hash()
    {
        var mus = new Category { Name = "Music", ShortCode = "MUS" };
        Song S(string t, string cart) => new() { Title = t, CutId = cart, DurationMs = 180000, IntroDurationMs = 7400, ReleaseYear = 1984, AutomationCategory = "302", Artist = new Artist { Name = "A" }, Category = mus };
        var view = new ScheduleService.LogView
        {
            Log = new ScheduleLog { ScheduleDate = D, StationName = "KFOX" },
            Entries =
            {
                Pos(1, 6, "music", song: S("One", "DA0001"), cat: mus),
                Pos(2, 6, "timesync", offset: 1800, hard: false),
                Pos(3, 6, "music", song: S("Two", "DA0002"), cat: mus),
                Pos(4, 6, "timesync", offset: 3000, hard: true),
                Pos(5, 6, "faai", "Break", 20000),
                Pos(6, 6, "music", song: S("Three", "DA0003"), cat: mus),
                Pos(7, 6, "music", song: S("Four", "DA0004"), cat: mus),
            },
        };
        var list = ScheduleService.BuildExportEntries(view, includeBreaknotes: true, namelessBreaknotes: true);
        var lines = ExportEngines.Generate(list, D, "KFOX", "wideorbit_log").Content.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(7, lines.Length);   // two time syncs and a breaknote are lines of their own
        Assert.Equal("06:01:00,,302,DA0001,\"One\",\"A\",03:00,07,,1984,,,,,,,", lines[0]);
        Assert.Equal("06:02:00,*,,..,\"30:00 SYNC\",\"\",00:00,00,,,,,,,,,", lines[1]);   // soft time sync: its own line, * in the sync field
        Assert.StartsWith("06:03:00,,302,DA0002,", lines[2]);
        Assert.Equal("06:04:00,#,,..,\"50:00 SYNC\",\"\",00:00,00,,,,,,,,,", lines[3]);   // hard: #
        Assert.Equal("06:05:00,,,..,\"[GPT]Break\",\"\",00:20,00,,,,,,,,,", lines[4]);
        Assert.StartsWith("06:06:00,,302,DA0003,", lines[5]);
        Assert.StartsWith("06:07:00,,302,DA0004,", lines[6]);
    }

    [Fact]
    public void Exports_still_carry_only_songs_even_when_the_log_has_breaks()
    {
        var view = SyntheticLog();
        var songs = ScheduleService.BuildExportEntries(view);
        Assert.Single(songs);
        Assert.All(songs, e => Assert.True(e.IsSong));
        var csv = ExportEngines.Generate(songs, D, "KFOX", "csv").Content;
        Assert.DoesNotContain("Spot Break", csv); Assert.DoesNotContain("News", csv); Assert.DoesNotContain("unscheduled", csv);
        var playit = ExportEngines.Generate(songs, D, "KFOX", "playit").Content;
        Assert.DoesNotContain("Spot Break", playit); Assert.Contains("Hello", playit);
        // FAAI still gets its breaknote and timesyncs only on request
        Assert.Equal(1 + 1 + 2, ScheduleService.BuildExportEntries(view, includeBreaknotes: true).Count);
    }

    [Fact]
    public void Print_html_renders_kinds_hour_rows_and_counts()
    {
        var entries = ScheduleService.BuildPrintEntries(SyntheticLog());
        var html = ExportEngines.EnginePrintHtml(entries, D, "KFOX", "", null, true, 0, fullLog: true);
        Assert.Contains("1 song &nbsp;·&nbsp; 1 spot break &nbsp;·&nbsp; 1 news", html);
        Assert.Contains("2 time syncs", html); Assert.Contains("1 unscheduled slot", html);
        Assert.DoesNotContain("tracks", html);
        Assert.Contains("class=\"kind kind-spot_break\"", html);
        Assert.Contains("class=\"kind kind-empty\"", html);
        Assert.Contains("Spot Break — Top of Hour Spots", html);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "class=\"hour\"").Count);   // 06:00 and 07:00
        Assert.Contains(">06:00</td>", html); Assert.Contains(">07:00</td>", html);
        // a "kind" column is allowed in the print columns
        var cols = new JsonArray(new JsonObject { ["field"] = "kind", ["label"] = "Kind" }, new JsonObject { ["field"] = "title", ["label"] = "Title" });
        var withKind = ExportEngines.EnginePrintHtml(entries, D, "KFOX", "", cols, true, 0, fullLog: true);
        Assert.Contains("<td>Spot Break</td>", withKind); Assert.Contains("<td>Song</td>", withKind);
        // but not in an export's custom fields
        Assert.DoesNotContain(ExportEngines.NormalizeFieldList(cols), c => c.Field == "kind");
    }

    [Fact]
    public void Print_html_pages_count_every_row()
    {
        var entries = ScheduleService.BuildPrintEntries(SyntheticLog());
        var html = ExportEngines.EnginePrintHtml(entries, D, "KFOX", "", null, true, 5, fullLog: true);
        Assert.Contains("Page 3 of 3", html);   // 12 rows, 5 per page
        Assert.DoesNotContain("Page 4 of", html);
    }

    // ── pagination ────────────────────────────────────────────────────────────

    /// <summary>1 unit per character, every line 10 high.</summary>
    private sealed class FixedMeasurer : IPrintMeasurer
    {
        public double TextWidth(string text, PrintTextStyle style) => text.Length;
        public double LineHeight(PrintTextStyle style) => style == PrintTextStyle.Title ? 16 : 10;
    }

    private static ExportEntry Song(int i, string title = "Song", int hour = 6) => new() { Title = title + i, Artist = "Artist", Position = i, Hour = hour, ScheduledTime = $"{hour:00}:00:00", DurationSec = 180, CategoryCode = "MUS" };

    private static PrintJob Job(int[] counts, int perPage = 0, string title = "Song")
        => new("", ExportEngines.DefaultPrintColumns, true, perPage,
            counts.Select((n, k) => new PrintLog(D.AddDays(k), "KFOX", Enumerable.Range(1, n).Select(i => Song(i, title)).ToList())).ToList());

    // page 300 x 200, margin 10: table from y=10+16+10+6=42, header 15, footer at 180, rows end at 177
    private static readonly PrintPageSpec Page = new(300, 200, 10);

    [Fact]
    public void Pagination_fills_pages_and_numbers_them()
    {
        var r = PrintLayout.Layout(Job(new[] { 40 }), Page, new FixedMeasurer());
        Assert.True(r.Pages.Count > 1);
        Assert.All(r.Pages, p => Assert.Equal(r.Pages.Count, p.PagesInLog));
        Assert.Equal(Enumerable.Range(1, r.Pages.Count), r.Pages.Select(p => p.PageInLog));
        Assert.Equal(40, r.Pages.Sum(p => p.Rows.Count(x => x.Kind == PrintRowKind.Data)));
        var rowH = r.Pages[0].Rows[1].Height;
        // the full pages hold the same number of rows and nothing runs past the footer
        Assert.True(r.Pages[1].Rows.Count >= r.Pages[0].Rows.Count - 1);   // the first page also has the hour heading
        Assert.All(r.Pages, p => Assert.All(p.Rows, x => Assert.True(x.Y + x.Height <= p.FooterY)));
        Assert.True(r.Pages[^1].Rows.Count <= r.Pages[0].Rows.Count);   // the last page takes what is left
        Assert.True(rowH > 0);
        // every page repeats the table header row and title block
        Assert.All(r.Pages, p => { Assert.Equal(r.Pages[0].HeaderRowY, p.HeaderRowY); Assert.Equal("KFOX — Music Log", p.Title); Assert.Contains("40 songs", p.Subtitle); });
        // rows are ordered top to bottom, never overlapping
        foreach (var p in r.Pages) for (int i = 1; i < p.Rows.Count; i++) Assert.True(p.Rows[i].Y >= p.Rows[i - 1].Y + p.Rows[i - 1].Height - 0.001);
    }

    [Fact]
    public void Each_log_starts_on_a_new_page_and_numbers_its_own_pages()
    {
        var r = PrintLayout.Layout(Job(new[] { 3, 3, 40 }), Page, new FixedMeasurer());
        Assert.Equal(0, r.Pages[0].LogIndex); Assert.Equal(1, r.Pages[1].LogIndex);
        Assert.Equal(1, r.Pages[0].PagesInLog); Assert.Equal(1, r.Pages[1].PagesInLog);
        var third = r.Pages.Where(p => p.LogIndex == 2).ToList();
        Assert.True(third.Count > 1);
        Assert.Equal(1, third[0].PageInLog);
        Assert.All(third, p => Assert.Equal(third.Count, p.PagesInLog));
        Assert.DoesNotContain(r.Pages, p => p.Rows.Count == 0);
    }

    [Fact]
    public void Entries_per_page_limit_applies_besides_the_height()
    {
        var r = PrintLayout.Layout(Job(new[] { 7 }, perPage: 3), Page, new FixedMeasurer());
        Assert.Equal(new[] { 3, 3, 1 }, r.Pages.Select(p => p.Rows.Count(x => x.Kind == PrintRowKind.Data)));
    }

    [Fact]
    public void Each_hour_starts_a_new_page_in_the_printer_layout_and_in_the_html()
    {
        var entries = new List<ExportEntry> { Song(1, hour: 6), Song(2, hour: 6), Song(3, hour: 7), Song(4, hour: 8), Song(5, hour: 8) };
        var job = new PrintJob("", ExportEngines.DefaultPrintColumns, true, 0, new[] { new PrintLog(D, "KFOX", entries) });
        var r = PrintLayout.Layout(job, Page, new FixedMeasurer());
        Assert.Equal(new[] { 2, 1, 2 }, r.Pages.Select(p => p.Rows.Count(x => x.Kind == PrintRowKind.Data)));
        Assert.All(r.Pages, p => Assert.Equal(PrintRowKind.Hour, p.Rows[0].Kind));
        var html = ExportEngines.EnginePrintHtml(entries, D, "KFOX", fullLog: true);
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(html, "<table").Count);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "<table class=\"page-break\"").Count);
    }

    [Fact]
    public void The_printed_log_export_format_lists_non_music_lines_too()
    {
        var entries = new List<ExportEntry> { Song(1), new() { Title = "Spot Break", Kind = ExportKind.SpotBreak, Hour = 6, ScheduledTime = "06:10:00", Position = 2 } };
        var html = ExportEngines.Generate(entries, D, "KFOX", "print_html", fullLog: true).Content;
        Assert.Contains("Spot Break", html); Assert.Contains("kind-", html);
    }

    [Fact]
    public void Empty_log_still_prints_a_page_with_its_header()
    {
        var r = PrintLayout.Layout(Job(new[] { 0 }), Page, new FixedMeasurer());
        Assert.Single(r.Pages); Assert.Empty(r.Pages[0].Rows);
    }

    [Fact]
    public void Very_long_titles_wrap_and_then_end_in_an_ellipsis()
    {
        var m = new FixedMeasurer();
        var w = PrintLayout.Wrap("one two three four five six", 9, m, PrintTextStyle.Normal, 3);
        Assert.Equal(3, w.Count);   // the last line is cut
        Assert.EndsWith("…", w[^1]);
        Assert.All(w, l => Assert.True(l.Length <= 9));
        var longWord = PrintLayout.Wrap(new string('x', 25), 10, m, PrintTextStyle.Normal, 5);
        Assert.Equal(new[] { 10, 10, 5 }, longWord.Select(l => l.Length));
        Assert.Equal(new[] { "" }, PrintLayout.Wrap("", 10, m, PrintTextStyle.Normal, 3));
        // in a layout the wrapped row is taller than a one-line row
        var r = PrintLayout.Layout(Job(new[] { 2 }, title: string.Concat(Enumerable.Repeat("long title words ", 12))), Page, m);
        var r2 = PrintLayout.Layout(Job(new[] { 2 }), Page, m);
        var tall = r.Pages[0].Rows.First(x => x.Kind == PrintRowKind.Data);
        Assert.True(tall.Height > r2.Pages[0].Rows.First(x => x.Kind == PrintRowKind.Data).Height);
        Assert.True(tall.Cells.All(c => c.Count <= PrintLayout.MaxCellLines));
    }

    [Fact]
    public void Column_widths_fill_the_line_and_keep_fixed_widths()
    {
        var m = new FixedMeasurer();
        var cols = new[] { new ExportEngines.FieldSpec("scheduled_time", "Time", "70px"), new ExportEngines.FieldSpec("title", "Title"), new ExportEngines.FieldSpec("artist", "Artist"), new ExportEngines.FieldSpec("duration_mmss", "Dur") };
        var entries = Enumerable.Range(1, 5).Select(i => Song(i)).ToList();
        var w = PrintLayout.ColumnWidths(cols, entries, 280, m, 4, 1);
        Assert.Equal(280, w.Sum(), 3);
        Assert.Equal(70, w[0], 3);
        Assert.True(w[1] > w[2]);   // the title gets more than the artist
        Assert.True(w[3] < w[1]);
        // too many fixed columns for the paper: everything shrinks to fit
        var wide = PrintLayout.ColumnWidths(new[] { new ExportEngines.FieldSpec("title", "T", "400px"), new ExportEngines.FieldSpec("artist", "A", "400px") }, entries, 280, m, 4, 1);
        Assert.Equal(280, wide.Sum(), 3);
        // percent and unit scale
        var pct = PrintLayout.ColumnWidths(new[] { new ExportEngines.FieldSpec("title", "T", "50%"), new ExportEngines.FieldSpec("artist", "A", "100px") }, entries, 400, m, 4, 2);
        Assert.Equal(200, pct[0] * 400 / pct.Sum(), 3);   // 50% of 400, before the scale-down: 200 + 200 = 400, no shrink
        Assert.Equal(200, pct[1], 3);
    }

    [Fact]
    public void Hour_headings_never_end_a_page_and_non_song_rows_are_italic()
    {
        var entries = new List<ExportEntry>();
        for (int i = 1; i <= 40; i++) entries.Add(new ExportEntry { Title = i % 9 == 0 ? "Spot Break" : "Song" + i, Kind = i % 9 == 0 ? ExportKind.SpotBreak : ExportKind.Song, Position = i, Hour = 6 + i / 4 });
        var job = new PrintJob("My Log", ExportEngines.DefaultPrintColumns, false, 0, new[] { new PrintLog(D, "KFOX", entries) });
        var r = PrintLayout.Layout(job, Page, new FixedMeasurer());
        Assert.All(r.Pages, p => Assert.NotEqual(PrintRowKind.Hour, p.Rows[^1].Kind));
        Assert.All(r.Pages, p => Assert.Equal("My Log", p.Title));
        Assert.All(r.Pages.SelectMany(p => p.Rows).Where(x => x.Kind == PrintRowKind.Data && !x.Entry!.IsSong), x => Assert.Equal(PrintTextStyle.Italic, x.Style));
    }

    [Fact]
    public void Non_song_rows_have_a_blank_duration_unless_the_length_is_known()
    {
        var list = ScheduleService.BuildPrintEntries(SyntheticLog());
        Assert.Equal("3:20", list[0].Field("duration_mmss"));
        Assert.Equal("3:00", list[1].Field("duration_mmss"));   // spot break with a planned length
        Assert.All(list.Where(e => e.Kind is "timesync" or "note" or "empty"), e => { Assert.Equal("", e.Field("duration_mmss")); Assert.Equal("", e.Field("duration_sec")); });
        Assert.Equal("", new ExportEntry { Kind = ExportKind.News }.Field("duration_mmss"));
    }

    [Fact]
    public void An_hour_that_runs_over_a_page_is_named_again_in_both_outputs()
    {
        var entries = Enumerable.Range(1, 30).Select(i => new ExportEntry { Title = "S" + i, Position = i, Hour = 6, ScheduledTime = "06:00:00" }).ToList();
        var job = new PrintJob("", ExportEngines.DefaultPrintColumns, true, 0, new[] { new PrintLog(D, "KFOX", entries) });
        var r = PrintLayout.Layout(job, Page, new FixedMeasurer());
        Assert.True(r.Pages.Count > 1);
        Assert.Equal("06:00", r.Pages[0].Rows[0].Cells[0][0]);
        Assert.All(r.Pages.Skip(1), p => { Assert.Equal(PrintRowKind.Hour, p.Rows[0].Kind); Assert.Equal("06:00 (continued)", p.Rows[0].Cells[0][0]); });
        var html = ExportEngines.EnginePrintHtml(entries, D, "KFOX", "", null, true, 12, fullLog: true);
        Assert.Contains(">06:00</td>", html);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "06:00 [(]continued[)]").Count);   // 30 rows, 12 a page: pages 2 and 3
    }

    [Fact]
    public void Stripes_count_only_songs_and_the_foot_margin_can_be_larger()
    {
        var entries = new List<ExportEntry> { Song(1), new() { Kind = ExportKind.Note, Title = "n" }, Song(2), Song(3) };
        var html = ExportEngines.EnginePrintHtml(entries, D, "KFOX", "", null, true, 0, fullLog: true);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(html, "<tr class=\"even\">").Count);   // only the second song
        var low = PrintLayout.Layout(Job(new[] { 40 }), new PrintPageSpec(300, 200, 10, 1, 40), new FixedMeasurer());
        Assert.Equal(200 - 40 - 10, low.Pages[0].FooterY, 3);
        Assert.True(low.Pages.Count > PrintLayout.Layout(Job(new[] { 40 }), Page, new FixedMeasurer()).Pages.Count);
    }

    // ── printer list ──────────────────────────────────────────────────────────

    [Fact]
    public void Printer_list_puts_the_default_first_and_resolves_the_remembered_one()
    {
        var list = PrinterChoice.Order(new[] { "Zebra", "Brother", "Office HP", "brother", " ", "" }, "office hp");
        Assert.Equal(new[] { "Office HP", "Brother", "Zebra" }, list.Select(p => p.Name));
        Assert.Equal(new[] { true, false, false }, list.Select(p => p.IsDefault));
        Assert.Equal("Office HP (default)", PrinterChoice.Display(list[0])); Assert.Equal("Zebra", PrinterChoice.Display(list[2]));
        Assert.Equal("Zebra", PrinterChoice.Resolve("zebra", list)!.Name);        // remembered and still installed
        Assert.Equal("Office HP", PrinterChoice.Resolve("Gone Printer", list)!.Name);   // gone: the default
        Assert.Equal("Office HP", PrinterChoice.Resolve(null, list)!.Name);
        var noDefault = PrinterChoice.Order(new[] { "B", "A" }, null);
        Assert.Equal("A", PrinterChoice.Resolve("nope", noDefault)!.Name);          // no default: the first
        Assert.Null(PrinterChoice.Resolve("x", PrinterChoice.Order(Array.Empty<string>(), null)));
        Assert.Equal(1, PrinterChoice.ClampCopies(0)); Assert.Equal(9, PrinterChoice.ClampCopies(50)); Assert.Equal(3, PrinterChoice.ClampCopies(3));
    }
}
