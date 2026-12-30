using MusicDirector.Core.Models;

namespace MusicDirector.Core.Scheduler;

/// <summary>Rotation scoring and the configurable rule checks. Port of the engine's core checks.</summary>
public static class RuleChecks
{
    public static DateTime? LastPlay(Song song, History? hist)
    {
        if (hist?.StationLast is not null) return hist.StationLast.TryGetValue(song.Id, out var v) ? v : null;
        return song.LastScheduledAt;
    }

    public static double RotationScore(Song song, DateTime now, History? hist)
    {
        var last = LastPlay(song, hist);
        if (hist is not null)
        {
            var h = hist.LastPlayBefore(song.Id, now);
            if (h is not null && (last is null || last > now || h > last)) last = h;
        }
        if (last is null) return double.PositiveInfinity;
        var minutesSince = (now - last.Value).TotalSeconds / 60.0;
        var rawRest = song.MinRestMinutes > 0 ? song.MinRestMinutes : (song.Category?.RestPeriodMinutes ?? 240);
        return minutesSince / Math.Max(rawRest, 60);
    }

    public static string ScoreString(double score) =>
        double.IsPositiveInfinity(score) ? "inf" : score.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    public static int DefaultTitleSep(Song song)
    {
        var rawSep = song.MinRestMinutes > 0 ? song.MinRestMinutes : (song.Category?.RestPeriodMinutes ?? 240);
        return Math.Max(rawSep, 60);
    }

    /// <summary>Python weekday(): Monday = 0.</summary>
    public static int Weekday(DateTime dt) => ((int)dt.DayOfWeek + 6) % 7;

    public static bool PassesDaypart(Song song, DateTime contextDt)
    {
        if (song.DaypartRestrictions.Count == 0) return true;
        var dow = Weekday(contextDt);
        var hour = contextDt.Hour;
        return !song.DaypartRestrictions.Any(r => r.Day == dow && r.Hour == hour);
    }

    public static bool AtDailyLimit(Song song, History hist, DateTime contextDt)
    {
        var limit = song.MaxPlaysPerDay;
        return limit > 0 && hist.PlaysOn(song.Id, DateOnly.FromDateTime(contextDt)) >= limit;
    }

    /// <summary>The name a per-value rule's violations carry: unique to the rule's kind, attribute, value, limit and hard/soft, so one rule's break is never taken for another's
    /// (the audit merges and the neighbour baselines compare by name). The label shown to people stays the rule's own.</summary>
    public static string Name(Rule r)
    {
        var sev = r.IsHard ? "hard" : "soft";
        return r.Type switch
        {
            "value_run" or "value_per_hour" => $"{r.Type}:{r.Attr}={r.Value}:{r.Max}:{sev}",
            "value_sep" => $"{r.Type}:{r.Attr}={r.Value}:{r.Min}:{sev}",
            "no_segue" => $"{r.Type}:{r.Attr}={r.Value}>{r.To}:{sev}",
            "yesterday_window" or "artist_yesterday" => $"{r.Type}:{r.Minutes}:{sev}",
            _ => r.Type,
        };
    }

    private static bool Empty(object? v) => v is null || (v is string s && s.Length == 0);

    private static bool AttrEquals(object? a, object? b) => a is not null && b is not null && string.Equals(a.ToString(), b.ToString(), StringComparison.Ordinal);

    /// <summary>
    /// Evaluate the configurable rules for song at (contextDt, seq) against the placed history.
    /// skipPriorityLte: skip soft rules with priority &lt;= this (progressive relaxation).
    /// withPriority tags each violation with its rule's relaxation priority; firstOnly stops at the first.
    /// </summary>
    public static List<Violation> CheckConfigurableRules(
        Song song, History hist, DateTime contextDt, List<Rule> ruleList,
        int? skipPriorityLte = null, Dictionary<int, HashSet<(string SongId, int Hour)>>? sameHourByDate = null,
        int? seq = null, bool withPriority = false, bool firstOnly = false)
    {
        int sq = seq ?? History.SeqEnd;
        var violations = new List<Violation>();
        int tagged = 0, prevPriority = 99;

        foreach (var rule in ruleList)
        {
            if (firstOnly && violations.Count > 0) return violations;
            if (withPriority)
            {
                for (int i = tagged; i < violations.Count; i++) violations[i].RelaxPriority = prevPriority;
                tagged = violations.Count;
            }
            if (!rule.Enabled) continue;
            bool isHard = rule.IsHard;
            int priority = rule.Priority ?? 99;
            prevPriority = priority;
            var rtype = rule.Type;
            if (!isHard && skipPriorityLte is not null && priority <= skipPriorityLte) continue;

            switch (rtype)
            {
                case "run_limit":
                {
                    var attr = rule.Attr; var maxCount = rule.Max;
                    if (attr.Length == 0 || maxCount == 0) break;
                    var cur = song.AttributeValue(attr);
                    if (Empty(cur)) break;
                    int run = 0;
                    foreach (var side in new[] { hist.Before(contextDt, sq), hist.After(contextDt, sq) })
                    {
                        foreach (var e in side)
                        {
                            var v = e.Song.AttributeValue(attr);
                            if (Empty(v) || !AttrEquals(v, cur)) break;
                            run++;
                            if (run >= maxCount) break;
                        }
                        if (run >= maxCount) break;
                    }
                    if (run >= maxCount) violations.Add(Violation.Of(rule, $"{attr}_run", $"{attr} run", isHard).With("value", cur));
                    break;
                }
                case "value_run":
                {
                    int maxCount = rule.Max;
                    if (rule.Attr.Length == 0 || rule.Value.Length == 0 || maxCount <= 0 || !song.HasAttributeValue(rule.Attr, rule.Value)) break;
                    if (hist.ValueRun(contextDt, sq, rule.Attr, rule.Value, maxCount) >= maxCount)
                        violations.Add(Violation.Of(rule, Name(rule), $"{rule.Attr} run", isHard).With("value", rule.Value).With("limit", maxCount));
                    break;
                }
                case "no_segue":
                {
                    if (rule.Attr.Length == 0 || rule.Value.Length == 0 || rule.To.Length == 0) break;
                    var prev = hist.Before(contextDt, sq).FirstOrDefault();
                    var next = hist.After(contextDt, sq).FirstOrDefault();
                    if (prev is not null && prev.Song.HasAttributeValue(rule.Attr, rule.Value) && song.HasAttributeValue(rule.Attr, rule.To))
                        violations.Add(Violation.Of(rule, Name(rule), "No Segue", isHard).With("value", rule.Value).With("to", rule.To).With("prev", prev.Song.Title));
                    else if (next is not null && song.HasAttributeValue(rule.Attr, rule.Value) && next.Song.HasAttributeValue(rule.Attr, rule.To))
                        violations.Add(Violation.Of(rule, Name(rule), "No Segue", isHard).With("value", rule.Value).With("to", rule.To).With("next", next.Song.Title));
                    break;
                }
                case "value_sep":
                {
                    int n = rule.Min;
                    if (rule.Attr.Length == 0 || rule.Value.Length == 0 || n <= 0 || !song.HasAttributeValue(rule.Attr, rule.Value)) break;
                    // "at least n other songs between", counted in music slots whether filled yet or not (see History.ValueWithinSlots)
                    if (hist.ValueWithinSlots(contextDt, sq, n, rule.Attr, rule.Value))
                        violations.Add(Violation.Of(rule, Name(rule), $"{rule.Attr} separation", isHard).With("value", rule.Value).With("limit", n));
                    break;
                }
                case "value_per_hour":
                {
                    int max = rule.Max;
                    if (rule.Attr.Length == 0 || rule.Value.Length == 0 || max <= 0 || !song.HasAttributeValue(rule.Attr, rule.Value)) break;
                    var hourStart = new DateTime(contextDt.Year, contextDt.Month, contextDt.Day, contextDt.Hour, 0, 0);
                    if (hist.CountValueBetween(hourStart, hourStart.AddHours(1), rule.Attr, rule.Value) >= max)
                        violations.Add(Violation.Of(rule, Name(rule), $"{rule.Attr} per hour", isHard).With("value", rule.Value).With("limit", max));
                    break;
                }
                case "yesterday_window":
                case "artist_yesterday":
                {
                    int minutes = rule.Minutes;
                    if (minutes <= 0) break;
                    // within the window of the same clock time on the day before, or on the day after (a neighbouring day already scheduled looks back at this one)
                    double? a, b;
                    if (rtype == "yesterday_window") { a = hist.NearestSong(song.Id, contextDt.AddDays(-1), minutes); b = hist.NearestSong(song.Id, contextDt.AddDays(1), minutes); }
                    else { a = hist.NearestArtistAny(song, contextDt.AddDays(-1), minutes); b = hist.NearestArtistAny(song, contextDt.AddDays(1), minutes); }
                    double? m = a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);
                    if (m is not null && m < minutes)
                        violations.Add(Violation.Of(rule, Name(rule), rtype == "yesterday_window" ? "Prior Day Separation" : "Artist Prior Day", isHard).With("minutes_ago", Math.Round(m.Value, 1)).With("limit", minutes));
                    break;
                }
                case "min_run":
                {
                    var attr = rule.Attr; var minCount = rule.Min;
                    if (attr.Length == 0 || minCount < 2) break;
                    var prevVals = new List<object>();
                    foreach (var e in hist.Before(contextDt, sq))
                    {
                        var v = e.Song.AttributeValue(attr);
                        if (!Empty(v) && !(v is int iv && iv == 0)) prevVals.Add(v!);
                        if (prevVals.Count >= minCount) break;
                    }
                    if (prevVals.Count == 0) break;
                    var runVal = prevVals[0];
                    int runLen = 0;
                    foreach (var v in prevVals) { if (AttrEquals(v, runVal)) runLen++; else break; }
                    var cur = song.AttributeValue(attr);
                    if (runLen > 0 && runLen < minCount && !AttrEquals(cur, runVal))
                        violations.Add(Violation.Of(rule, $"{attr}_min_run", $"{attr} min/row", isHard).With("value", runVal).With("run_len", runLen).With("min", minCount));
                    break;
                }
                case "bpm_change":
                {
                    var maxPct = rule.MaxPct;
                    if (maxPct == 0 || song.Bpm <= 0) break;
                    double? worst = null;
                    foreach (var nb in new[] { hist.Before(contextDt, sq).FirstOrDefault(), hist.After(contextDt, sq).FirstOrDefault() })
                    {
                        if (nb is null || nb.Song.Bpm <= 0) continue;
                        var pct = Math.Abs(song.Bpm - nb.Song.Bpm) / (double)Math.Min(song.Bpm, nb.Song.Bpm) * 100;
                        if (pct > maxPct && (worst is null || pct > worst)) worst = pct;
                    }
                    if (worst is not null) violations.Add(Violation.Of(rule, "bpm_change", "BPM Change", isHard).With("pct", Math.Round(worst.Value, 1)).With("limit", maxPct));
                    break;
                }
                case "keyword_sep":
                {
                    var minutes = rule.Minutes;
                    if (minutes == 0) break;
                    var shared = new List<string>(); double? nearest = null;
                    foreach (var kw in song.Keywords.Distinct())
                    {
                        var m = hist.NearestKeyword(kw, contextDt, minutes);
                        if (m is not null && m <= minutes) { shared.Add(kw); nearest = nearest is null ? m : Math.Min(nearest.Value, m.Value); }
                    }
                    if (shared.Count > 0)
                    {
                        shared.Sort(string.CompareOrdinal);
                        violations.Add(Violation.Of(rule, "keyword_separation", "Keyword Sep", isHard).With("keywords", shared).With("minutes_ago", Math.Round(nearest!.Value, 1)));
                    }
                    break;
                }
                case "title_sep":
                {
                    var titleSep = rule.Minutes > 0 ? rule.Minutes : DefaultTitleSep(song);
                    var m = hist.NearestSong(song.Id, contextDt, titleSep);
                    if (m is not null && m < titleSep) violations.Add(Violation.Of(rule, "title_separation", "Title Separation", isHard).With("minutes_ago", Math.Round(m.Value, 1)));
                    break;
                }
                case "artist_sep":
                {
                    var artistSep = rule.Minutes > 0 ? rule.Minutes : Math.Max((int)(DefaultTitleSep(song) * 0.75), 30);
                    if (song.AllArtistIds().Any())
                    {
                        var m = hist.NearestArtistOf(song, contextDt, artistSep);
                        if (m is not null && m < artistSep) violations.Add(Violation.Of(rule, "artist_separation", "Artist Separation", isHard).With("minutes_ago", Math.Round(m.Value, 1)));
                    }
                    break;
                }
                case "mood_avg":
                {
                    var targetMood = rule.Mood.Length > 0 ? rule.Mood : "neutral";
                    var window = rule.Raw.ContainsKey("window") ? rule.Window : 5;
                    if (window == 0 || string.IsNullOrEmpty(song.Mood)) break;
                    var targetScore = RuleLists.MoodScore.GetValueOrDefault(targetMood, 2);
                    var prevSongs = new List<Song>();
                    if (window > 1)
                        foreach (var e in hist.Before(contextDt, sq))
                        {
                            if (!string.IsNullOrEmpty(e.Song.Mood)) { prevSongs.Add(e.Song); if (prevSongs.Count >= window - 1) break; }
                        }
                    var scores = prevSongs.Append(song).Select(s => RuleLists.MoodScore.GetValueOrDefault(s.Mood, 2)).ToList();
                    var avg = scores.Average();
                    if (Math.Abs(avg - targetScore) > 1.0) violations.Add(Violation.Of(rule, "mood_avg", "Mood Average", isHard).With("mood", targetMood).With("avg", Math.Round(avg, 1)));
                    break;
                }
                case "daypart":
                    if (!PassesDaypart(song, contextDt)) violations.Add(Violation.Of(rule, "daypart", "Daypart Restrictions", isHard));
                    break;
                case "yesterday_hour":
                {
                    if (sameHourByDate is not null && sameHourByDate.TryGetValue(1, out var yest) && yest.Contains((song.Id, contextDt.Hour)))
                        violations.Add(Violation.Of(rule, "yesterday_hour", "Yesterday's Song", isHard));
                    break;
                }
                case "same_hour_diff_day":
                {
                    var window = Math.Max(1, rule.Raw.ContainsKey("window") ? rule.Window : 7);
                    if (sameHourByDate is not null)
                    {
                        bool hit = false;
                        for (int d = 1; d <= window && !hit; d++)
                            if (sameHourByDate.TryGetValue(d, out var set) && set.Contains((song.Id, contextDt.Hour))) hit = true;
                        if (hit) violations.Add(Violation.Of(rule, "same_hour_diff_day", "Same Hour Diff Day", isHard));
                    }
                    break;
                }
                // key_mix is handled by the cascade in Selection, not here
            }
        }
        if (withPriority) for (int i = tagged; i < violations.Count; i++) violations[i].RelaxPriority = prevPriority;
        return violations;
    }

    /// <summary>Soft note when the previous song's key is not even an overtone match.</summary>
    public static Violation? KeyMixViolation(Song song, History hist, DateTime contextDt, int? seq, List<Rule> ruleList)
    {
        var rule = ruleList.FirstOrDefault(r => r.Type == "key_mix" && r.Enabled);
        if (rule is null || string.IsNullOrEmpty(song.Key)) return null;
        var prev = hist.Before(contextDt, seq ?? History.SeqEnd).FirstOrDefault();
        if (prev is null || string.IsNullOrEmpty(prev.Song.Key)) return null;
        if (KeyMixing.RelationshipOk(song.Key, prev.Song.Key, "overtone")) return null;
        return Violation.Of(rule, "key_mix", "Key Mixing", rule.IsHard).With("value", song.Key).With("prev", prev.Song.Key);
    }
}
