using System.Text.Json;
using System.Text.Json.Nodes;
using MusicDirector.Core.Models;

namespace MusicDirector.Core.Scheduler;

/// <summary>One scheduling rule as stored in the JSON rule lists (station, clock or per-category).
/// Types: run_limit, min_run, bpm_change, keyword_sep, title_sep, artist_sep, daypart,
/// yesterday_hour, same_hour_diff_day, mood_avg, key_mix. Per-value kinds (the Natural Music rules; the web app does not know them and ignores them):
/// value_run (attr, value, max: at most max songs in a row whose attr is value), no_segue (attr, value, to: a song with value is never directly followed by one
/// with "to"), value_sep (attr, value, min: at least min other songs between two songs with value), value_per_hour (attr, value, max: at most max such songs in one
/// clock hour), yesterday_window / artist_yesterday (minutes: the song / one of its artists is not within that many minutes of the same time on the day before or after).
/// attr is a song field name, or "keyword" (the song has the keyword).</summary>
public sealed class Rule
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "run_limit";
    public string Label { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool IsHard { get; set; }
    public int? Priority { get; set; }
    public string Attr { get; set; } = "";
    /// <summary>The attribute value a per-value rule is about, and (no_segue) the value that must not follow it.</summary>
    public string Value { get; set; } = "";
    public string To { get; set; } = "";
    public int Max { get; set; }
    public int Min { get; set; }
    public int MaxPct { get; set; }
    public int Minutes { get; set; }
    public int Window { get; set; }
    public string Mood { get; set; } = "neutral";
    public string Mode { get; set; } = "same";
    public string Color { get; set; } = "";
    /// <summary>Everything else from the JSON, kept so a save round-trips unknown fields.</summary>
    public JsonObject Raw { get; set; } = new();

    public static Rule FromJson(JsonObject o)
    {
        var r = new Rule
        {
            Id = Str(o, "id"), Type = Str(o, "type", "run_limit"), Label = Str(o, "label"),
            Enabled = Bool(o, "enabled", true), IsHard = Bool(o, "is_hard", false), Priority = IntOrNull(o, "priority"),
            Attr = Str(o, "attr"), Value = Str(o, "value"), To = Str(o, "to"), Max = Int(o, "max"), Min = Int(o, "min"), MaxPct = Int(o, "max_pct"), Minutes = Int(o, "minutes"),
            Window = Int(o, "window"), Mood = Str(o, "mood", "neutral"), Mode = Str(o, "mode", "same"), Color = Str(o, "color"),
            Raw = (JsonObject)o.DeepClone(),
        };
        return r;
    }

    public static List<Rule> ListFromJson(JsonNode? node)
    {
        var list = new List<Rule>();
        if (node is JsonArray arr)
            foreach (var item in arr) if (item is JsonObject o) list.Add(FromJson(o));
        return list;
    }

    public JsonObject ToJson()
    {
        var o = (JsonObject)Raw.DeepClone();
        o["id"] = Id; o["type"] = Type; o["label"] = Label; o["enabled"] = Enabled; o["is_hard"] = IsHard;
        if (Priority is not null) o["priority"] = Priority;
        if (Type is "run_limit" or "min_run" or "value_run" or "value_sep" or "value_per_hour" or "no_segue") o["attr"] = Attr;
        if (Type is "value_run" or "value_sep" or "value_per_hour" or "no_segue") o["value"] = Value;
        if (Type == "no_segue") o["to"] = To;
        switch (Type)
        {
            case "run_limit": case "value_run": case "value_per_hour": o["max"] = Max; break;
            case "value_sep": o["min"] = Min; break;
            case "min_run": o["min"] = Min; break;
            case "bpm_change": o["max_pct"] = MaxPct; break;
            case "keyword_sep": case "title_sep": case "artist_sep": case "yesterday_window": case "artist_yesterday": o["minutes"] = Minutes; break;
            case "mood_avg": o["mood"] = Mood; o["window"] = Window; break;
            case "key_mix": o["mode"] = Mode; break;
            case "same_hour_diff_day": o["window"] = Window; break;
        }
        if (Color.Length > 0) o["color"] = Color;
        return o;
    }

    public Rule Clone() => FromJson(ToJson());

    public int PriorityOr(int fallback) => Priority ?? fallback;

    public static string Str(JsonObject o, string key, string fallback = "")
    {
        var n = o[key];
        if (n is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
            if (v.TryGetValue<int>(out var i)) return i.ToString();
            if (v.TryGetValue<double>(out var d)) return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return fallback;
    }

    public static bool Bool(JsonObject o, string key, bool fallback)
    {
        var n = o[key];
        if (n is null && o.ContainsKey(key)) return false;   // explicit null is falsy in Python
        if (n is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<int>(out var i)) return i != 0;
            if (v.TryGetValue<string>(out var s)) return s is "1" or "true" or "True";
        }
        return fallback;
    }

    public static int Int(JsonObject o, string key, int fallback = 0) => IntOrNull(o, key) ?? fallback;

    public static int? IntOrNull(JsonObject o, string key)
    {
        var n = o[key];
        if (n is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return (int)l;
            if (v.TryGetValue<double>(out var d)) return (int)d;
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) return p;
        }
        return null;
    }
}

/// <summary>A rule the chosen song breaks (or the reason a slot stayed empty). Stored on the
/// entry as JSON; the keys match the web app so logs read the same in both programs.</summary>
public sealed class Violation
{
    public string RuleName { get; set; } = "";
    public string Label { get; set; } = "";
    public string Severity { get; set; } = "soft";   // hard | soft | unscheduled
    public string Color { get; set; } = "#dc3545";
    public Dictionary<string, object?> Extra { get; } = new();
    /// <summary>Relaxation priority of the rule that produced it (selection only, not stored).</summary>
    public int? RelaxPriority { get; set; }

    public bool IsHard => Severity == "hard";

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["rule"] = RuleName, ["label"] = Label, ["severity"] = Severity, ["color"] = Color };
        foreach (var (k, v) in Extra) o[k] = v is null ? null : JsonValue.Create(v);
        return o;
    }

    public static Violation Of(Rule rule, string name, string defaultLabel, bool isHard)
        => new()
        {
            RuleName = name,
            Label = rule.Label.Length > 0 ? rule.Label : defaultLabel,
            Severity = isHard ? "hard" : "soft",
            Color = rule.Color.Length > 0 ? rule.Color : "#dc3545",
        };

    public Violation With(string key, object? value) { Extra[key] = value; return this; }

    public static Violation Unscheduled(string reason) => new() { RuleName = "no_candidate", Severity = "unscheduled", Extra = { ["reason"] = reason } };

    public static JsonArray ToJsonArray(IEnumerable<Violation> list)
    {
        var arr = new JsonArray();
        foreach (var v in list)
        {
            if (v.Severity == "unscheduled")
                arr.Add(new JsonObject { ["rule"] = "no_candidate", ["severity"] = "unscheduled", ["reason"] = v.Extra.GetValueOrDefault("reason")?.ToString() });
            else arr.Add(v.ToJson());
        }
        return arr;
    }

    public static string? Reason(JsonArray? violations)
    {
        if (violations is null || violations.Count == 0) return null;
        var first = violations[0] as JsonObject;
        if (first is null) return null;
        if (Rule.Str(first, "rule") == "no_candidate") return Rule.Str(first, "reason", "No candidates available");
        return string.Join(", ", violations.OfType<JsonObject>().Select(v => Rule.Str(v, "label").Length > 0 ? Rule.Str(v, "label") : Rule.Str(v, "rule")));
    }
}

public static class RuleLists
{
    /// <summary>Convert the legacy integer columns of StationRules to the list format.</summary>
    public static List<Rule> LegacyToList(StationRules sr)
    {
        var legacy = new (int Value, string Type, string? Attr, string Label, string ValKey, int Priority)[]
        {
            (sr.MaxKeyRow, "run_limit", "key", "Key Run", "max", 1),
            (sr.MaxGenderRow, "run_limit", "gender", "Gender Run", "max", 2),
            (sr.MaxTempoRow, "run_limit", "tempo", "Tempo Run", "max", 3),
            (sr.MaxMoodRow, "run_limit", "mood", "Mood Run", "max", 4),
            (sr.MaxEnergyRow, "run_limit", "energy", "Energy Run", "max", 5),
            (sr.MaxBpmChangePct, "bpm_change", null, "BPM Change", "max_pct", 6),
            (sr.KeywordSeparationMinutes, "keyword_sep", null, "Keyword Sep", "minutes", 7),
        };
        var rules = new List<Rule>();
        for (int i = 0; i < legacy.Length; i++)
        {
            var (value, type, attr, label, valKey, priority) = legacy[i];
            if (value <= 0) continue;
            var r = new Rule { Id = $"legacy_{i}", Type = type, Label = label, Enabled = true, IsHard = false, Priority = priority, Attr = attr ?? "" };
            switch (valKey) { case "max": r.Max = value; break; case "max_pct": r.MaxPct = value; break; case "minutes": r.Minutes = value; break; }
            rules.Add(r);
        }
        return rules;
    }

    /// <summary>The effective rule list: per-category clock rules, else clock-wide rules, else
    /// station rules (JSON or legacy). Title/artist separation and daypart defaults are always merged in.</summary>
    public static List<Rule> Build(StationRules? stationRules, JsonArray? clockRules, JsonObject? categoryRules, string? categoryId)
    {
        if (categoryRules is not null && categoryId is not null && categoryRules[categoryId] is JsonArray catRules && catRules.Count > 0)
            return EnsureSeparationDefaults(Rule.ListFromJson(catRules));
        // An empty list is "nothing set" (falsy in Python), so it falls through like null does
        if (clockRules is { Count: > 0 }) return EnsureSeparationDefaults(Rule.ListFromJson(clockRules));
        if (stationRules is not null)
        {
            if (stationRules.Rules is JsonArray { Count: > 0 } arr) return EnsureSeparationDefaults(Rule.ListFromJson(arr));
            return EnsureSeparationDefaults(LegacyToList(stationRules));
        }
        return EnsureSeparationDefaults(new List<Rule>());
    }

    public static readonly HashSet<string> ValuelessTypes = new() { "daypart", "yesterday_hour", "key_mix", "title_sep", "artist_sep", "no_segue" };
    public static readonly Dictionary<string, int> MoodScore = new() { ["melancholy"] = 1, ["neutral"] = 2, ["romantic"] = 3, ["upbeat"] = 4, ["intense"] = 5 };

    public static List<Rule> EnsureSeparationDefaults(List<Rule> rules)
    {
        var types = rules.Select(r => r.Type).ToHashSet();
        var outList = new List<Rule>(rules);
        if (!types.Contains("title_sep")) outList.Add(new Rule { Id = "title_sep", Type = "title_sep", Label = "Title Separation", Enabled = true, IsHard = true, Priority = 1000, Minutes = 0 });
        if (!types.Contains("artist_sep")) outList.Add(new Rule { Id = "artist_sep", Type = "artist_sep", Label = "Artist Separation", Enabled = true, IsHard = true, Priority = 1001, Minutes = 0 });
        if (!types.Contains("daypart")) outList.Add(new Rule { Id = "daypart", Type = "daypart", Label = "Daypart Restrictions", Enabled = true, IsHard = true, Priority = 1002 });
        return outList;
    }

    /// <summary>The rules of a first-pass category. The log is empty, so there is nothing to keep apart from; what remains is Yesterday's Song (the same song is
    /// not played in the same hour as yesterday: the configured rule, honouring its hard/soft setting, or a hard one when none is configured; a configured one that
    /// is switched off stays off) and the song's own daypart restrictions. Max plays per day is applied to the pool by the caller.</summary>
    public static List<Rule> FirstPass(List<Rule> rules)
    {
        var outList = new List<Rule>();
        var configured = rules.Where(r => r.Type == "yesterday_hour").ToList();
        if (configured.Count > 0) outList.AddRange(configured.Where(r => r.Enabled));
        else outList.Add(new Rule { Id = "yesterday_hour", Type = "yesterday_hour", Label = "Yesterday's Song", Enabled = true, IsHard = true, Priority = 1003 });
        outList.AddRange(rules.Where(r => r.Type == "daypart" && r.Enabled));
        return outList;
    }

    /// <summary>Sorted priorities of active, non-hard rules (ascending = relaxed first).</summary>
    public static List<int> ActiveSoftPriorities(List<Rule> rules)
    {
        var seen = new SortedSet<int>();
        foreach (var r in rules)
        {
            if (!r.Enabled || r.IsHard || r.Priority is null) continue;
            if (ValuelessTypes.Contains(r.Type)) { seen.Add(r.Priority.Value); continue; }
            bool hasValue = r.Max > 0 || r.Min > 0 || r.MaxPct > 0 || r.Minutes > 0 || r.Window > 0;
            if (hasValue) seen.Add(r.Priority.Value);
        }
        return seen.ToList();
    }
}
