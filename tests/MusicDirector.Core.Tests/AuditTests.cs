using System.Text.Json.Nodes;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Tests;

/// <summary>The rules audit and why-this-song (port of the web app's tests for scheduler/audit.py).</summary>
public class AuditTests
{
    private static AuditReport Build(TestEnv env, ScheduleLog log, (DateTime, DateTime)? window = null, bool detail = true)
    {
        using var c = env.Db.Open();
        return Audit.Build(c, env.T, env.GetLog(log.Id), window, detail);
    }

    private static void Save(TestEnv env, ScheduleEntry e)
    {
        using var c = env.Db.Open();
        Db.Update(c, e);
    }

    private static (TestEnv env, ScheduleLog log, List<ScheduleEntry> music) Day(int songs = 8, Action<TestEnv, Category>? setup = null)
    {
        var env = new TestEnv();
        var a = env.Cat("AAA", 0, 240);
        for (int i = 0; i < songs; i++) env.Song(a, env.Artist($"u{i}"));
        setup?.Invoke(env, a);
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var (log, _) = env.Gen(clk);
        return (env, log!, env.MusicEntries(log!.Id).Where(e => e.SongId is not null).ToList());
    }

    [Fact]
    public void History_Remove_is_the_inverse_of_Add_including_secondary_artists_and_keywords()
    {
        var a = new Song { Id = "a", ArtistId = "A1", SecondaryArtistIds = new() { "A2" }, Keywords = new() { "love", "rain" } };
        var b = new Song { Id = "b", ArtistId = "A2" };
        var t0 = new DateTime(2026, 12, 14, 10, 0, 0);
        var h = new History(null);
        h.Add(t0, 1, a, null); h.Add(t0.AddMinutes(5), 2, b, null); h.Add(t0.AddMinutes(9), 3, a, null);
        Assert.Equal(3, h.Items.Count);
        Assert.True(h.Remove(t0.AddMinutes(9), 3, a));
        Assert.False(h.Remove(t0.AddMinutes(9), 3, a));
        Assert.Equal(2, h.Items.Count);
        Assert.Equal(9, h.NearestSong("a", t0.AddMinutes(9), 60));
        Assert.Equal(1, h.PlaysOn("a", DateOnly.FromDateTime(t0)));
        Assert.Equal(9, h.NearestKeyword("love", t0.AddMinutes(9), 60));   // only the 10:00 play of "a" is left
        Assert.True(h.Remove(t0, 1, a));
        Assert.Null(h.NearestSong("a", t0, 60));
        Assert.Null(h.NearestKeyword("love", t0, 60));
        Assert.Equal(0, h.PlaysOn("a", DateOnly.FromDateTime(t0)));
        Assert.Null(h.NearestArtistOf(b, t0.AddMinutes(5), 60));   // a's plays (main A1, secondary A2) are all gone
        Assert.Single(h.Items);
    }

    [Fact]
    public void A_scheduler_generated_day_passes_the_audit_with_no_disagreements()
    {
        var (env, log, _) = Day();
        using var _e = env;
        var rep = Build(env, log);
        Assert.Equal(rep.MusicSlots, rep.Filled + rep.Count("UNSCHEDULED"));
        Assert.Equal(0, rep.Count("HARD-VIOLATION"));
        Assert.Empty(rep.Disagreements);
        Assert.Equal(24, rep.Slots.Count);
        var text = Audit.Render(rep);
        Assert.Contains("# Music Director rules audit", text);
        Assert.Contains("Pool capacity", text);
        var sm = Audit.Summarize(rep);
        Assert.NotEqual("error", sm.Level);
        Assert.Equal("rules-audit-" + rep.Station.Replace(' ', '_') + "-2026-12-14.txt", Audit.SuggestedFileName(rep));
    }

    [Fact]
    public void A_hand_break_is_attributed_to_the_edit_not_the_scheduler()
    {
        var env = new TestEnv(); using var _e = env;
        var a = env.Cat("AAA", 0, 240);
        var same = env.Artist("same");
        var sa = env.Song(a, same); var sb = env.Song(a, same);
        for (int i = 0; i < 8; i++) env.Song(a, env.Artist($"f{i}"));
        var (log, _) = env.Gen(env.Clock(new[] { ("music", (Category?)a, 0) }));
        var es = env.MusicEntries(log!.Id).Where(e => e.SongId is not null).ToList();
        foreach (var e in es.Where(e => e.SongId == sa.Id || e.SongId == sb.Id)) { e.SongId = null; Save(env, e); }
        es[0].SongId = sa.Id; es[0].WasManual = false; Save(env, es[0]);
        es[1].SongId = sb.Id; es[1].WasManual = true; Save(env, es[1]);

        var rep = Build(env, log);
        var by = rep.Slots.ToDictionary(s => s.EntryId, s => s.Status);
        Assert.Equal("MANUAL-BREAKS", by[es[1].Id]);
        Assert.Equal("OK", by[es[0].Id]);                        // the scheduler's own slot never saw the hand pick
        Assert.Equal(0, Audit.Summarize(rep).Hard);
        Assert.Contains(rep.RuleSummary, r => r.Rule == "Artist Separation" && r.Manual);

        // the same break without the manual flag is the scheduler's fault
        es[1].WasManual = false; Save(env, es[1]);
        rep = Build(env, log);
        Assert.True(rep.Count("HARD-VIOLATION") >= 1);
        Assert.Empty(rep.Disagreements);
        var sm = Audit.Summarize(rep);
        Assert.Equal("error", sm.Level); Assert.Contains("hard-rule", sm.Headline);
        Assert.Contains("needs", Audit.Render(rep));
    }

    [Fact]
    public void A_best_fit_fill_that_recorded_its_hard_break_is_not_a_scheduler_error()
    {
        var env = new TestEnv(); using var _e = env;
        var a = env.Cat("AAA", 0, 240);
        var same = env.Artist("same");
        var sa = env.Song(a, same); var sb = env.Song(a, same);
        for (int i = 0; i < 8; i++) env.Song(a, env.Artist($"f{i}"));
        var (log, _) = env.Gen(env.Clock(new[] { ("music", (Category?)a, 0) }));
        var es = env.MusicEntries(log!.Id).Where(e => e.SongId is not null).ToList();
        foreach (var e in es.Where(e => e.SongId == sa.Id || e.SongId == sb.Id)) { e.SongId = null; Save(env, e); }
        es[0].SongId = sa.Id; Save(env, es[0]);
        es[1].SongId = sb.Id;
        es[1].RuleViolations = new JsonArray(new JsonObject { ["rule"] = "artist_separation", ["label"] = "Artist Separation", ["severity"] = "hard" });
        Save(env, es[1]);
        var rep = Build(env, log);
        var by = rep.Slots.ToDictionary(s => s.EntryId, s => s.Status);
        Assert.Equal("BEST-FIT-BREAKS", by[es[1].Id]);
        Assert.Equal("OK", by[es[0].Id]);
        var sm = Audit.Summarize(rep);
        Assert.Equal(0, sm.Hard);
        Assert.Equal("warn", sm.Level);                                  // intentional, but a broken hard rule must never read "Rules followed"
        Assert.Contains("best-fit", sm.Headline);
    }

    [Fact]
    public async Task Generated_days_carry_the_audit_verdict_and_a_failing_audit_cannot_fail_the_day()
    {
        using var env = new TestEnv();
        var a = env.Cat("MUS", 0, 240);
        for (int i = 0; i < 30; i++) env.Song(a, env.Artist("art" + i));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var svc = new ScheduleService(env.Db, new SettingsService(env.Db));
        var res = (await svc.GenerateAsync(env.T, new ScheduleService.GenerateRequest { ScheduleDate = TestEnv.Day, ClockId = clk.Id }, null, null, CancellationToken.None)).Single();
        Assert.Equal("created", res.Status);
        Assert.NotNull(res.Audit);
        Assert.NotEqual("error", res.Audit!.Level);
        Assert.NotEqual("", res.Audit.Headline);
        // the service-level helpers used by the editor: scoped to the station, never throwing
        Assert.NotNull(svc.AuditSummaryOf(env.T, res.LogId!));
        Assert.Null(svc.AuditSummaryOf(env.T, "no-such-log"));
        Assert.Throws<NotFoundException>(() => svc.AuditLog(env.T, "no-such-log"));
        var other = env.OtherStation("Other", "OTH");
        Assert.Null(svc.AuditSummaryOf(other, res.LogId!));              // another station's log is refused
        Assert.Throws<NotFoundException>(() => svc.ExplainEntry(other, res.LogId!, env.Entries(res.LogId!).First().Id));
        var text = Audit.Render(svc.AuditLog(env.T, res.LogId!));
        Assert.StartsWith("# Music Director rules audit", text);
    }

    [Fact]
    public void Only_empty_slots_inside_the_generated_window_count_as_unscheduled()
    {
        var (env, log, es) = Day(4);
        using var _e = env;
        foreach (var e in es) { e.SongId = null; Save(env, e); }
        var noon = log.ScheduleDate.ToDateTime(TimeOnly.MinValue).AddHours(12);
        var rep = Build(env, log, (noon, noon.AddHours(1)));
        Assert.Equal(1, rep.Count("UNSCHEDULED"));
        Assert.Equal(es.Count - 1, rep.Count("OUTSIDE-RANGE"));
        var sm = Audit.Summarize(rep);
        Assert.Equal(1, sm.Unscheduled);
        Assert.Single(rep.Unscheduled);                                 // the blocking analysis is only for the slots that count
        Assert.Empty(Build(env, log, (noon, noon.AddHours(1)), detail: false).Unscheduled);
    }

    [Fact]
    public void Explain_gives_the_rotation_score_as_of_the_slot_and_a_reason_for_every_alternative()
    {
        var (env, log, es) = Day(6);
        using var _e = env;
        var entry = es.First(e => e.SongId is not null);
        using var c = env.Db.Open();
        var res = Audit.Explain(c, env.T, env.GetLog(log.Id), entry, _ => null);
        Assert.Equal(entry.SongId, res.Chosen!.Id);
        Assert.True(res.ChosenScore > 0);                               // the song's own play (and later ones) must not count as its last play
        Assert.Equal(6, res.PoolSize);
        Assert.NotEmpty(res.Alternatives);
        Assert.DoesNotContain(res.Alternatives, x => x.Song.Id == entry.SongId);
        Assert.All(res.Alternatives, x => Assert.NotEqual("", x.WhyNot));

        entry.SongId = null; Save(env, entry);                          // an empty slot explains itself too
        var empty = Audit.Explain(c, env.T, env.GetLog(log.Id), env.Entries(log.Id).Single(x => x.Id == entry.Id), _ => null);
        Assert.Null(empty.Chosen); Assert.NotEmpty(empty.Notes);
    }

    [Fact]
    public void Candidates_context_measures_rotation_as_of_the_slot()
    {
        var (env, log, es) = Day(6);
        using var _e = env;
        var entry = es.First(e => e.SongId is not null);
        using var c = env.Db.Open();
        var ctx = Engine.BuildLogContext(c, env.T, env.GetLog(log.Id), entry.Id);
        var own = ctx.StationLast.GetValueOrDefault(entry.SongId!);
        Assert.True(own == default || own < entry.ScheduledTime);       // never the entry's own or a later play
    }

    [Fact]
    public void Artist_links_and_secondary_artists_do_not_cause_checker_disagreements()
    {
        var env = new TestEnv(); using var _e = env;
        var a = env.Cat("AAA", 0, 240);
        var beatles = env.Artist("The Beatles"); var paul = env.Artist("Paul McCartney"); var duet = env.Artist("Duet Partner");
        new LibraryService(env.Db).SetArtistLinks(env.T, beatles.Id, new[] { paul.Id });
        for (int i = 0; i < 3; i++) { env.Song(a, beatles); env.Song(a, paul); }
        for (int i = 0; i < 3; i++) env.Song(a, env.Artist($"x{i}"), setup: s => s.SecondaryArtistIds = new() { duet.Id });
        for (int i = 0; i < 12; i++) env.Song(a, env.Artist($"f{i}"));
        var (log, _) = env.Gen(env.Clock(new[] { ("music", (Category?)a, 0) }));
        var rep = Build(env, log!);
        Assert.Empty(rep.Disagreements);
        Assert.Equal(0, rep.Count("HARD-VIOLATION"));

        // break the link on purpose in the audit's inputs: a Beatles song and a Paul song one slot apart must be seen as an artist-separation break by BOTH checks
        var es = env.MusicEntries(log!.Id).Where(e => e.SongId is not null).ToList();
        var bSong = env.GetSong(es.Select(e => e.SongId!).First(id => env.GetSong(id).ArtistId == beatles.Id));
        var pSong = env.GetSong(es.Select(e => e.SongId!).First(id => env.GetSong(id).ArtistId == paul.Id));
        foreach (var e in es.Where(e => e.SongId == bSong.Id || e.SongId == pSong.Id)) { e.SongId = null; Save(env, e); }
        es[0].SongId = bSong.Id; es[0].WasManual = true; Save(env, es[0]);
        es[1].SongId = pSong.Id; es[1].WasManual = true; Save(env, es[1]);
        rep = Build(env, log!);
        Assert.Empty(rep.Disagreements);
        Assert.Equal("MANUAL-BREAKS", rep.Slots.Single(s => s.EntryId == es[1].Id).Status);
        Assert.Contains(rep.Slots.Single(s => s.EntryId == es[1].Id).ViolationText, x => x.StartsWith("Artist Separation") && x.Contains("needs"));
    }

    [Fact]
    public void The_summary_never_throws_and_slots_with_no_category_or_a_deleted_song_are_reported()
    {
        var (env, log, es) = Day(5);
        using var _e = env;
        using (var c = env.Db.Open())
        {
            var summary = Audit.TrySummary(c, env.T, new ScheduleLog { Id = "no-such-log", StationId = env.T.StationId, ScheduleDate = TestEnv.Day }, null, null);
            Assert.NotNull(summary);                                    // an empty log is just an empty audit
            Assert.Null(Audit.TrySummary(c, new Tenant("x", "x", "x"), env.GetLog(log.Id), null, null));   // another station's log: refused, never thrown
        }
        var e0 = es[0];
        using (var c = env.Db.Open()) Db.Execute(c, "DELETE FROM songs WHERE id = @id", new { id = e0.SongId });
        var rep = Build(env, log);
        Assert.Equal("MISSING-SONG", rep.Slots.Single(s => s.EntryId == e0.Id).Status);
        var sm = Audit.Summarize(rep);
        Assert.Equal(es.Count(x => x.SongId == e0.SongId), sm.Missing);   // every slot that played the deleted song
        Assert.NotEqual("ok", sm.Level);
    }
}
