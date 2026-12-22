using System.Text.Json.Nodes;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Tests;

/// <summary>Adjacency rules (key mixing, BPM change, runs, mood) compare neighbouring SLOTS. An empty slot is a gap, not a neighbour, and a later pass
/// that fills a slot must not break the hard rules of the song placed in the next slot. Mirrors the web app's tests.</summary>
public class SlotAdjacencyTests
{
    private static ScheduleService Svc(TestEnv env) => new(env.Db, new SettingsService(env.Db));

    private static JsonObject Bpm(bool hard, int pct = 10) => new() { ["id"] = "bpm", ["type"] = "bpm_change", ["label"] = "BPM Change", ["enabled"] = true, ["is_hard"] = hard, ["priority"] = 3, ["max_pct"] = pct };
    private static JsonObject KeyMix() => new() { ["id"] = "km", ["type"] = "key_mix", ["label"] = "Key Mixing", ["enabled"] = true, ["is_hard"] = true, ["priority"] = 3 };

    [Fact]
    public void History_walks_slots_and_an_empty_slot_is_a_gap()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        var songs = Enumerable.Range(0, 5).Select(i => env.Song(a, env.Artist($"h{i}"))).ToList();
        var h = new History(new Dictionary<string, DateTime>());
        var t0 = new DateTime(2026, 12, 14, 8, 0, 0);
        var keys = Enumerable.Range(0, 5).Select(i => (T: t0.AddMinutes(10 * i), Seq: i)).ToList();
        foreach (var k in keys) h.RegisterSlot(k.T, k.Seq);
        foreach (var i in new[] { 0, 1, 3, 4 }) h.Add(keys[i].T, keys[i].Seq, songs[i], null);       // slot 2 stays empty
        Assert.Equal(new[] { songs[3].Id }, h.Before(keys[4].T, keys[4].Seq).Select(p => p.Song.Id));   // stops at the empty slot
        Assert.Empty(h.After(keys[1].T, keys[1].Seq));                                                  // the next slot is empty
        Assert.Equal(new[] { songs[0].Id }, h.Before(keys[1].T, keys[1].Seq).Select(p => p.Song.Id));
        Assert.Equal(new[] { songs[4].Id }, h.After(keys[3].T, keys[3].Seq).Select(p => p.Song.Id));
        h.Add(keys[2].T, keys[2].Seq, songs[2], null);                                                  // once filled, the walk goes through
        Assert.Equal(new[] { songs[3].Id, songs[2].Id, songs[1].Id, songs[0].Id }, h.Before(keys[4].T, keys[4].Seq).Select(p => p.Song.Id));
    }

    [Fact]
    public void A_finished_log_is_judged_as_before()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        var songs = Enumerable.Range(0, 8).Select(i => env.Song(a, env.Artist($"f{i}"))).ToList();
        var h = new History(new Dictionary<string, DateTime>());
        var t0 = new DateTime(2026, 12, 14, 8, 0, 0);
        for (int i = 0; i < songs.Count; i++) h.Add(t0.AddMinutes(7 * i), i, songs[i], null);
        for (int i = 0; i < songs.Count; i++)
        {
            var t = t0.AddMinutes(7 * i);
            Assert.Equal(songs.Take(i).Reverse().Select(s => s.Id), h.Before(t, i).Select(p => p.Song.Id));
            Assert.Equal(songs.Skip(i + 1).Select(s => s.Id), h.After(t, i).Select(p => p.Song.Id));
        }
    }

    [Fact]
    public void First_pass_anchors_in_non_adjacent_slots_do_not_block_each_other()
    {
        // during pass 1 the log holds only anchors: two anchors with an empty slot between them are not neighbours, so a hard BPM rule must not compare them
        using var env = new TestEnv();
        var zero = env.Cat("ZER", 1, 60);
        for (int i = 0; i < 20; i++) env.Song(zero, env.Artist($"z{i}"));
        var one = env.Cat("ONE", 2, 90); var two = env.Cat("TWO", 3, 90);
        env.Song(one, env.Artist("slow"), setup: s => s.Bpm = 100);
        env.Song(one, env.Artist("fast"), setup: s => s.Bpm = 200);
        env.Song(two, env.Artist("mid"), setup: s => s.Bpm = 150);
        var clk = env.Clock(new[] { ("music", (Category?)zero, 3000), ("music", (Category?)one, 0), ("music", two, 300), ("music", one, 1800) }, rules: new JsonArray(Bpm(true)));
        var log = env.Gen(clk).Log!;
        var es = env.MusicEntries(log.Id);
        var firstHour = es.Where(e => e.CategoryId == one.Id && e.ScheduledTime!.Value.Hour == 0).ToList();
        Assert.Equal(2, firstHour.Count);
        Assert.All(firstHour, e => Assert.NotNull(e.SongId));                                           // 100 bpm and 200 bpm anchors both placed
        var mids = es.Where(e => e.CategoryId == two.Id && e.ScheduledTime!.Value.Hour == 0).ToList();
        Assert.NotEmpty(mids);
        Assert.All(mids, e => Assert.Null(e.SongId));                                                   // 150 bpm cannot sit between 100 and 200 (hard, 10%)
    }

    [Fact]
    public void A_later_pass_cannot_break_the_hard_bpm_rule_of_the_anchor_after_it()
    {
        // the anchor's BPM rule is hard, the later pass's is soft (it may relax it for itself), but it may not break the anchor's
        using var env = new TestEnv();
        var zero = env.Cat("ZER", 1, 60);
        for (int i = 0; i < 20; i++) env.Song(zero, env.Artist($"z{i}"));
        var one = env.Cat("ONE", 2, 90); var two = env.Cat("TWO", 3, 60);
        env.Song(one, env.Artist("slow"), setup: s => s.Bpm = 100);
        env.Song(one, env.Artist("fast"), setup: s => s.Bpm = 200);
        for (int i = 0; i < 6; i++) env.Song(two, env.Artist($"low{i}"), setup: s => s.Bpm = 102);
        env.Song(two, env.Artist("high"), setup: s => s.Bpm = 195);
        var rules = new JsonObject { [one.Id] = new JsonArray(Bpm(true)), [two.Id] = new JsonArray(Bpm(false)) };
        var clk = env.Clock(new[] { ("music", (Category?)zero, 3000), ("music", (Category?)one, 0), ("music", two, 300), ("music", one, 1800) }, categoryRules: rules);
        var log = env.Gen(clk).Log!;
        var es = env.MusicEntries(log.Id);
        int checkedPairs = 0;
        using var c = env.Db.Open();
        int BpmOf(string id) => Data.Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id", new { id })!.Bpm;
        for (int i = 0; i + 1 < es.Count; i++)
        {
            var a = es[i]; var b = es[i + 1];
            if (a.CategoryId != two.Id || b.CategoryId != one.Id || a.SongId is null || b.SongId is null) continue;
            int ba = BpmOf(a.SongId), bb = BpmOf(b.SongId);
            Assert.True(Math.Abs(ba - bb) * 100.0 / Math.Min(ba, bb) <= 10, $"{ba} then {bb}");        // the anchor after it is not broken
            checkedPairs++;
        }
        Assert.True(checkedPairs >= 1);
        Assert.Equal(0, Svc(env).AuditLog(env.T, log.Id).Count("HARD-VIOLATION"));
    }

    [Fact]
    public void A_later_pass_never_breaks_the_key_rule_of_the_song_after_it()
    {
        using var env = new TestEnv();
        var zero = env.Cat("ZER", 1, 60);
        for (int i = 0; i < 20; i++) env.Song(zero, env.Artist($"z{i}"));
        var one = env.Cat("ONE", 2, 60); var two = env.Cat("TWO", 3, 60);
        for (int i = 0; i < 30; i++) env.Song(one, env.Artist($"c{i}"), setup: s => s.Key = "C");
        for (int i = 0; i < 30; i++) env.Song(two, env.Artist($"f{i}"), setup: s => s.Key = "F#");
        var clk = env.Clock(new[] { ("music", (Category?)zero, 3000), ("music", (Category?)two, 0), ("music", one, 600) }, rules: new JsonArray(KeyMix()));
        var log = env.Gen(clk).Log!;
        var es = env.MusicEntries(log.Id);
        Assert.DoesNotContain(es, e => e.CategoryId == two.Id && e.ScheduledTime!.Value.Hour == 0 && e.SongId is not null);   // nothing may sit in front of the 00:10 anchor
        var rep = Svc(env).AuditLog(env.T, log.Id);
        Assert.Equal(0, rep.Count("HARD-VIOLATION"));
        Assert.Empty(rep.Disagreements);
        using var c = env.Db.Open();
        string? KeyOf(string? id) => id is null ? null : Data.Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id", new { id })!.Key;
        for (int i = 0; i + 1 < es.Count; i++)
        {
            var kp = KeyOf(es[i].SongId); var kn = KeyOf(es[i + 1].SongId);
            if (kp is null || kn is null) continue;
            Assert.True(KeyMixing.RelationshipOk(kn, kp, "overtone"), $"{kp} then {kn}");
        }
    }

    [Fact]
    public void A_later_pass_never_breaks_the_min_run_of_the_song_after_it()
    {
        using var env = new TestEnv();
        var zero = env.Cat("ZER", 1, 60);
        for (int i = 0; i < 20; i++) env.Song(zero, env.Artist($"z{i}"));
        var one = env.Cat("ONE", 2, 60); var two = env.Cat("TWO", 3, 60);
        for (int i = 0; i < 30; i++) env.Song(one, env.Artist($"m{i}"), setup: s => s.Gender = "male");
        for (int i = 0; i < 30; i++) env.Song(two, env.Artist($"w{i}"), setup: s => s.Gender = "female");
        var rule = new JsonObject { ["id"] = "mr", ["type"] = "min_run", ["attr"] = "gender", ["min"] = 2, ["label"] = "Gender min/row", ["enabled"] = true, ["is_hard"] = true, ["priority"] = 3 };
        // only the anchors carry the rule: the later pass is free to place a female song, but not in front of a male anchor
        var clk = env.Clock(new[] { ("music", (Category?)zero, 3000), ("music", (Category?)two, 0), ("music", one, 600) }, categoryRules: new JsonObject { [one.Id] = new JsonArray(rule) });
        var log = env.Gen(clk).Log!;
        var rep = Svc(env).AuditLog(env.T, log.Id);
        Assert.Equal(0, rep.Count("HARD-VIOLATION"));
        Assert.Empty(rep.Disagreements);
    }

    [Fact]
    public void A_later_pass_never_breaks_the_mood_average_of_the_song_after_it()
    {
        using var env = new TestEnv();
        var zero = env.Cat("ZER", 1, 60);
        for (int i = 0; i < 20; i++) env.Song(zero, env.Artist($"z{i}"));
        var one = env.Cat("ONE", 2, 60); var two = env.Cat("TWO", 3, 60);
        for (int i = 0; i < 30; i++) env.Song(one, env.Artist($"n{i}"), setup: s => s.Mood = "neutral");
        for (int i = 0; i < 30; i++) env.Song(two, env.Artist($"i{i}"), setup: s => s.Mood = "intense");
        var rule = new JsonObject { ["id"] = "ma", ["type"] = "mood_avg", ["mood"] = "neutral", ["window"] = 2, ["label"] = "Mood Average", ["enabled"] = true, ["is_hard"] = true, ["priority"] = 3 };
        var clk = env.Clock(new[] { ("music", (Category?)zero, 3000), ("music", (Category?)two, 0), ("music", one, 600) }, categoryRules: new JsonObject { [one.Id] = new JsonArray(rule) });
        var log = env.Gen(clk).Log!;
        var rep = Svc(env).AuditLog(env.T, log.Id);
        Assert.Equal(0, rep.Count("HARD-VIOLATION"));
        Assert.Empty(rep.Disagreements);
    }

    [Fact]
    public void The_candidate_list_shows_a_break_of_the_song_after_the_slot()
    {
        using var env = new TestEnv();
        var zero = env.Cat("ZER", 1, 60);
        for (int i = 0; i < 20; i++) env.Song(zero, env.Artist($"z{i}"));
        var one = env.Cat("ONE", 2, 60); var two = env.Cat("TWO", 3, 60);
        for (int i = 0; i < 30; i++) env.Song(one, env.Artist($"c{i}"), setup: s => s.Key = "C");
        for (int i = 0; i < 5; i++) env.Song(two, env.Artist($"f{i}"), setup: s => s.Key = "F#");
        for (int i = 0; i < 5; i++) env.Song(two, env.Artist($"g{i}"), setup: s => s.Key = "C");
        var clk = env.Clock(new[] { ("music", (Category?)zero, 3000), ("music", (Category?)two, 0), ("music", one, 600) }, rules: new JsonArray(KeyMix()));
        var log = env.Gen(clk).Log!;
        var target = env.MusicEntries(log.Id).First(e => e.CategoryId == two.Id && e.ScheduledTime!.Value.Hour == 3);
        var rows = Svc(env).Candidates(env.T, log.Id, target.Id);
        var bad = rows.Where(r => r.Song.Key == "F#").ToList();
        Assert.NotEmpty(bad);
        Assert.All(bad, r => Assert.False(r.PassesHard));
        Assert.Contains(bad.SelectMany(r => r.Violations), v => v.RuleName == "key_mix_next");
    }

    private static bool BpmOk(int a, int b, int pct = 10) => Math.Abs(a - b) * 100.0 / Math.Min(a, b) <= pct;

    [Fact]
    public void A_later_pass_cannot_break_the_hard_bpm_rule_of_the_anchor_before_it()
    {
        // the two-sided rules of the song BEFORE the slot count too: a 195 bpm song right after a 100 bpm anchor breaks that anchor's hard 10% rule
        using var env = new TestEnv();
        var zero = env.Cat("ZER", 1, 60);
        for (int i = 0; i < 20; i++) env.Song(zero, env.Artist($"z{i}"));
        var one = env.Cat("ONE", 2, 90); var two = env.Cat("TWO", 3, 60);
        env.Song(one, env.Artist("slow"), setup: s => s.Bpm = 100);
        env.Song(one, env.Artist("fast"), setup: s => s.Bpm = 200);
        for (int i = 0; i < 6; i++) env.Song(two, env.Artist($"high{i}"), setup: s => s.Bpm = 195);
        var rules = new JsonObject { [one.Id] = new JsonArray(Bpm(true)), [two.Id] = new JsonArray(Bpm(false)) };
        var clk = env.Clock(new[] { ("music", (Category?)zero, 3000), ("music", (Category?)one, 0), ("music", two, 300), ("music", one, 1800) }, categoryRules: rules);
        var log = env.Gen(clk).Log!;
        var es = env.MusicEntries(log.Id);
        using var c = env.Db.Open();
        int BpmOf(string id) => Data.Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id", new { id })!.Bpm;
        for (int i = 0; i < es.Count; i++)
        {
            if (es[i].CategoryId != two.Id || es[i].SongId is null) continue;
            foreach (var nb in new[] { i > 0 ? es[i - 1] : null, i + 1 < es.Count ? es[i + 1] : null })
                if (nb is not null && nb.CategoryId == one.Id && nb.SongId is not null)
                    Assert.True(BpmOk(BpmOf(nb.SongId), BpmOf(es[i].SongId!)), "the anchor next to it is broken");
        }
        Assert.Equal(0, Svc(env).AuditLog(env.T, log.Id).Count("HARD-VIOLATION"));
    }

    [Fact]
    public void The_audit_reports_a_hard_bpm_break_in_the_finished_log()
    {
        using var env = new TestEnv();
        var zero = env.Cat("ZER", 1, 60);
        for (int i = 0; i < 20; i++) env.Song(zero, env.Artist($"z{i}"));
        var one = env.Cat("ONE", 2, 90); var two = env.Cat("TWO", 3, 60);
        var slow = env.Song(one, env.Artist("slow"), setup: s => s.Bpm = 100);
        env.Song(one, env.Artist("fast"), setup: s => s.Bpm = 200);
        for (int i = 0; i < 3; i++) env.Song(two, env.Artist($"h{i}"), setup: s => s.Bpm = 195);
        var rules = new JsonObject { [one.Id] = new JsonArray(Bpm(true)), [two.Id] = new JsonArray(Bpm(false)) };
        var log = env.Gen(env.Clock(new[] { ("music", (Category?)zero, 3000), ("music", (Category?)one, 0), ("music", two, 300), ("music", one, 1800) }, categoryRules: rules)).Log!;
        using (var c = env.Db.Open())
        {
            var es = env.MusicEntries(log.Id);
            int i = Enumerable.Range(1, es.Count - 1).First(k => es[k].CategoryId == two.Id && es[k - 1].CategoryId == one.Id);
            es[i - 1].SongId = slow.Id;                                                       // a 100 bpm anchor ...
            es[i].SongId = Data.Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE category_id = @k LIMIT 1", new { k = two.Id })!.Id;   // ... with a 195 bpm song right after it (hand edits)
            Data.Db.Update(c, es[i - 1]); Data.Db.Update(c, es[i]);
        }
        var rep = Svc(env).AuditLog(env.T, log.Id);
        Assert.Contains(rep.Slots, x => x.Violations.Any(v => v.RuleName == "bpm_change" && v.IsHard));
        Assert.Equal("error", Scheduler.Audit.Summarize(rep).Level);
    }

    // The slot at the day boundary has an EMPTY slot (not an anchor) on its other side, so only the neighbouring day can protect the anchor.
    private static (Category One, Category Two, Clock Clk) BoundaryEnv(TestEnv env, bool anchorsFirst)
    {
        var zero = env.Cat("ZER", 1, 60); for (int i = 0; i < 20; i++) env.Song(zero, env.Artist($"z{i}"));
        var one = env.Cat("ONE", 2, 60); var two = env.Cat("TWO", 3, 60);
        for (int i = 0; i < 12; i++) env.Song(two, env.Artist($"high{i}"), setup: s => s.Bpm = 195);   // first in the pool: they win every tie unless a hard rule blocks them
        for (int i = 0; i < 12; i++) env.Song(two, env.Artist($"low{i}"), setup: s => s.Bpm = 100);
        for (int i = 0; i < 12; i++) env.Song(one, env.Artist($"anc{i}"), setup: s => s.Bpm = 100);
        var noop = new JsonObject { ["id"] = "ks", ["type"] = "keyword_sep", ["label"] = "Keyword Sep", ["enabled"] = true, ["is_hard"] = false, ["priority"] = 9, ["minutes"] = 0 };
        var rules = new JsonObject { [one.Id] = new JsonArray(Bpm(true)), [two.Id] = new JsonArray(noop) };   // the later pass has no BPM rule of its own
        var pos = anchorsFirst ? new[] { ("music", (Category?)one, 0), ("music", two, 900), ("music", two, 1800) }
                               : new[] { ("music", (Category?)two, 0), ("music", two, 900), ("music", one, 1800) };
        pos = pos.Append(("music", (Category?)zero, 100)).ToArray();   // at :01, so the day's first and last songs stay the ones under test
        return (one, two, env.Clock(pos, categoryRules: rules));
    }

    [Fact]
    public void The_previous_days_last_anchor_protects_the_next_days_first_song()
    {
        using var env = new TestEnv();
        var (one, two, clk) = BoundaryEnv(env, anchorsFirst: false);
        var d0 = env.Gen(clk, TestEnv.Day).Log!;
        var d1 = env.Gen(clk, TestEnv.Day.AddDays(1)).Log!;
        var last = env.MusicEntries(d0.Id).Last(e => e.SongId is not null);
        var first = env.MusicEntries(d1.Id).First();
        Assert.True(last.CategoryId == one.Id && first.CategoryId == two.Id && first.SongId is not null);
        using var c = env.Db.Open();
        int BpmOf(string id) => Data.Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id", new { id })!.Bpm;
        Assert.True(BpmOk(BpmOf(last.SongId!), BpmOf(first.SongId!)));
    }

    [Fact]
    public void The_next_days_first_anchor_protects_the_previous_days_last_song()
    {
        // regenerating D while D+1 exists: D's last later-pass song sits in front of D+1's first anchor (hard 10%)
        using var env = new TestEnv();
        var (one, two, clk) = BoundaryEnv(env, anchorsFirst: true);
        var d1 = env.Gen(clk, TestEnv.Day.AddDays(1)).Log!;
        var d0 = env.Gen(clk, TestEnv.Day).Log!;
        var first = env.MusicEntries(d1.Id).First();
        var last = env.MusicEntries(d0.Id).Last();
        Assert.True(first.CategoryId == one.Id && first.SongId is not null && last.CategoryId == two.Id && last.SongId is not null);
        using var c = env.Db.Open();
        int BpmOf(string id) => Data.Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id", new { id })!.Bpm;
        Assert.True(BpmOk(BpmOf(last.SongId!), BpmOf(first.SongId!)));
    }

    [Fact]
    public void A_music_position_without_a_category_is_a_gap_at_generation_too()
    {
        using var env = new TestEnv();
        var zero = env.Cat("ZER", 1, 60);
        for (int i = 0; i < 20; i++) env.Song(zero, env.Artist($"z{i}"));
        var one = env.Cat("ONE", 2, 90);
        env.Song(one, env.Artist("slow"), setup: s => s.Bpm = 100);
        env.Song(one, env.Artist("fast"), setup: s => s.Bpm = 200);
        var clk = env.Clock(new[] { ("music", (Category?)zero, 3000), ("music", (Category?)one, 0), ("music", (Category?)null, 300), ("music", one, 1800) }, rules: new JsonArray(Bpm(true)));
        var log = env.Gen(clk).Log!;
        var firstHour = env.MusicEntries(log.Id).Where(e => e.CategoryId == one.Id && e.ScheduledTime!.Value.Hour == 0).ToList();
        Assert.Equal(2, firstHour.Count);
        Assert.All(firstHour, e => Assert.NotNull(e.SongId));                       // 100 and 200 bpm anchors: the category-less slot between them is a gap
        using var c = env.Db.Open();
        var ctx = Engine.BuildLogContext(c, env.T, log);
        Assert.Empty(ctx.Hist.After(firstHour[0].ScheduledTime!.Value, firstHour[0].Position));   // afterwards the same gap
    }

    [Fact]
    public void First_pass_slots_apply_no_rules_even_next_to_placed_later_pass_songs()
    {
        // Filling a log whose later-pass songs already sit next to EMPTY first-pass slots: the later pass's hard BPM rule must not keep the first pass out.
        using var env = new TestEnv();
        var zero = env.Cat("ZER", 1, 60); var two = env.Cat("TWO", 2, 60);
        for (int i = 0; i < 20; i++) env.Song(zero, env.Artist($"z{i}"), setup: s => s.Bpm = 100);
        for (int i = 0; i < 20; i++) env.Song(two, env.Artist($"t{i}"), setup: s => s.Bpm = 100);
        var clk = env.Clock(new[] { ("music", (Category?)two, 0), ("music", zero, 300), ("music", two, 600) }, categoryRules: new JsonObject { [two.Id] = new JsonArray(Bpm(true)) });
        var log = env.Gen(clk).Log!;
        using (var c = env.Db.Open())
        {
            Data.Db.Execute(c, "UPDATE songs SET bpm = 150 WHERE category_id = @k", new { k = zero.Id });          // 150 next to a 100 bpm song breaks a hard 10%
            Data.Db.Execute(c, "UPDATE schedule_entries SET song_id = NULL WHERE log_id = @l AND category_id = @k", new { l = log.Id, k = zero.Id });
        }
        Engine.FillMusicSlots(env.Db, env.T, log);
        var zs = env.MusicEntries(log.Id).Where(e => e.CategoryId == zero.Id).ToList();
        Assert.NotEmpty(zs);
        Assert.All(zs, e => Assert.NotNull(e.SongId));
        using var c2 = env.Db.Open();
        var rows = Engine.EvaluateEntry(Engine.BuildLogContext(c2, env.T, log), zs[3]);
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.DoesNotContain(r.Violations, v => v.IsHard));                                 // the candidate list shows no rule either
    }
}
