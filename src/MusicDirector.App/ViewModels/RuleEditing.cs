using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Scheduler;

namespace MusicDirector.App.ViewModels;

public sealed record RuleTypeDef(string Type, string Label, bool HardByType);
public sealed record AttrDef(string Value, string Label);

public static class RuleDefs
{
    public static readonly RuleTypeDef[] Types =
    {
        new("title_sep", "Title Separation", true), new("artist_sep", "Artist Separation", true), new("daypart", "Daypart Restrictions", true),
        new("yesterday_hour", "Yesterday's Song", true), new("same_hour_diff_day", "Same Hour Diff Day", true), new("mood_avg", "Mood Average", false),
        new("key_mix", "Key Mixing", false), new("run_limit", "Max in a Row", false), new("min_run", "Min in a Row", false),
        new("bpm_change", "BPM Change", false), new("keyword_sep", "Keyword Separation", false),
        // per-value rules (the web app does not know them and ignores them)
        new("value_run", "Max of a Value in a Row", false), new("no_segue", "No Segue (value to value)", false), new("value_sep", "Value Separation (songs)", false),
        new("value_per_hour", "Value Max per Hour", false), new("yesterday_window", "Prior Day Separation", false), new("artist_yesterday", "Artist Prior Day", false),
    };
    public static readonly AttrDef[] Attrs =
    {
        new("tempo", "Tempo"), new("gender", "Gender"), new("mood", "Mood"), new("key", "Musical Key"), new("energy", "Energy"),
        new("decade", "Decade"), new("genre", "Genre"), new("language", "Language"), new("automation_category", "Automation Category"),
    };
    /// <summary>The attributes the per-value rules can be about: the ordinary ones, plus a keyword the song carries. Only those rules offer "Keyword" (the run rules read one value per song).</summary>
    public static readonly AttrDef[] ValueAttrs = Attrs.Append(new AttrDef("keyword", "Keyword")).ToArray();
    /// <summary>The types that are about one value of an attribute (a Gender of "duet", a Tempo of "slow").</summary>
    public static bool IsValueType(string type) => type is "value_run" or "no_segue" or "value_sep" or "value_per_hour";
    public static readonly string[] Moods = { "upbeat", "neutral", "melancholy", "intense", "romantic" };
    public static readonly string[] HardTypes = { "title_sep", "artist_sep", "daypart", "yesterday_hour", "same_hour_diff_day" };
    public static readonly string[] ValuelessTypes = { "daypart", "yesterday_hour", "key_mix", "same_hour_diff_day", "no_segue" };

    public static string AttrLabel(string attr) => ValueAttrs.FirstOrDefault(a => a.Value == attr)?.Label ?? attr;

    public static string DefaultLabel(string type, string attr) => type switch
    {
        "run_limit" => $"{AttrLabel(attr)} Max/Row",
        "min_run" => $"{AttrLabel(attr)} Min/Row",
        "keyword_sep" => "Keyword Sep",
        "value_run" or "no_segue" or "value_sep" or "value_per_hour" => $"{AttrLabel(attr)} " + Types.First(t => t.Type == type).Label,
        _ => Types.FirstOrDefault(t => t.Type == type)?.Label ?? type,
    };

    public static bool IsHardByType(string type) => HardTypes.Contains(type);

    public static string ValueLabel(string type) => type switch
    {
        "run_limit" or "value_run" => "Max in a row", "min_run" => "Min in a row", "bpm_change" => "Max % jump", "mood_avg" => "Window (songs)",
        "value_sep" => "Min songs apart", "value_per_hour" => "Max per hour", "yesterday_window" or "artist_yesterday" => "Within minutes of the same time", _ => "Min minutes (0=auto)",
    };

    /// <summary>The three separation defaults the web page injects at the top of the list.</summary>
    public static List<Rule> SepDefaults() => new()
    {
        new Rule { Id = "daypart", Type = "daypart", Label = "Daypart Restrictions", Enabled = true, IsHard = true, Color = "#dc3545", Priority = 1002 },
        new Rule { Id = "artist_sep", Type = "artist_sep", Label = "Artist Separation", Enabled = true, IsHard = true, Color = "#dc3545", Priority = 1001, Minutes = 0 },
        new Rule { Id = "title_sep", Type = "title_sep", Label = "Title Separation", Enabled = true, IsHard = true, Color = "#dc3545", Priority = 1000, Minutes = 0 },
    };

    /// <summary>Convert the stored rules JSON (list, legacy dict, or nothing) to a rule list as the Rules page does.</summary>
    public static List<Rule> FromStored(JsonNode? node)
    {
        if (node is JsonArray) return Rule.ListFromJson(node);
        if (node is JsonObject dict)
        {
            var list = new List<(int prio, Rule rule)>();
            foreach (var (key, val) in dict)
            {
                if (val is not JsonObject o || !Rule.Bool(o, "enabled", false)) continue;
                var r = Rule.FromJson(o);
                r.Id = key; r.Label = key.Replace('_', ' ');
                r.Type = key == "bpm_change" ? "bpm_change" : key == "keyword_sep" ? "keyword_sep" : "run_limit";
                list.Add((Rule.IntOrNull(o, "priority") ?? 99, r));
            }
            return list.OrderBy(x => x.prio).Select(x => x.rule).ToList();
        }
        return new();
    }
}

/// <summary>The values a song attribute takes in the library, for the pickers of the per-value rules.</summary>
public static class RuleValueChoices
{
    public static List<string> For(IEnumerable<MusicDirector.Core.Models.Song> songs, string attr)
    {
        var values = attr == "keyword"
            ? songs.SelectMany(s => s.Keywords)
            : songs.Select(s => s.AttributeValue(attr)?.ToString() ?? "");
        return values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>How often the titles or artists of the rotation come round, set against what a separation rule asks for. Red when the rule cannot be kept.</summary>
public sealed record RuleEstimate(string Text, bool Red)
{
    public static string Span(double minutes)
    {
        if (double.IsInfinity(minutes)) return "never";
        var m = (int)Math.Round(minutes);   // whole minutes first, so 179.6 reads 3h 0m and not 2h 60m
        return m >= 120 ? $"{m / 60}h {m % 60}m" : $"{m} min";
    }

    /// <summary>The line under a title or artist separation rule. <paramref name="pool"/> is the number of songs (or artists) the plays are shared among.</summary>
    public static RuleEstimate? For(RuleCard card, string scope, int pool, double playsPerHour)
    {
        if (card.Type is not ("title_sep" or "artist_sep")) return null;
        bool title = card.Type == "title_sep";
        var what = title ? "song" : "artist";
        if (pool <= 0) return new($"{scope}: no active {what}s to rotate yet.", false);
        if (playsPerHour <= 0) return new($"{scope}: no music positions use it yet, so nothing repeats.", false);
        double interval = pool / playsPerHour * 60.0;
        int asked = card.Value;
        bool red = asked > 0 && asked > interval;
        var text = $"{scope}: each {what} comes round about every {Span(interval)} ({pool} {what}s, {playsPerHour:0.#} plays an hour)."
                   + (asked == 0 ? " The scheduler picks the separation itself." : red ? $" {asked} min cannot always be kept." : $" {asked} min can be kept.");
        return new(text, red);
    }
}

/// <summary>One rule in the editor.</summary>
public sealed partial class RuleCard : ObservableObject
{
    public Rule Rule { get; }
    private readonly Action _changed;
    [ObservableProperty] private int _priority;
    [ObservableProperty] private string _estimateText = "";
    [ObservableProperty] private bool _estimateRed;
    public bool HasEstimate => EstimateText.Length > 0;
    partial void OnEstimateTextChanged(string value) => OnPropertyChanged(nameof(HasEstimate));
    public void SetEstimate(RuleEstimate? e) { EstimateText = e?.Text ?? ""; EstimateRed = e?.Red ?? false; }

    /// <summary>The values the library has for an attribute (the page that knows the library supplies it); the pickers also accept a typed value.</summary>
    public Func<string, IReadOnlyList<string>>? ValueProvider { get; set; }
    private IReadOnlyList<string>? _valueChoices;
    /// <summary>The library's values for this card's attribute: asked for once, and only by a card that shows a value picker.</summary>
    public IReadOnlyList<string> ValueChoices => !ShowValueText ? Array.Empty<string>() : _valueChoices ??= ValueProvider?.Invoke(Rule.Attr) ?? Array.Empty<string>();
    public void RefreshValueChoices() { _valueChoices = null; OnPropertyChanged(nameof(ValueChoices)); }
    // A picker whose list is replaced hands back a null or the same text: neither is an edit, so neither changes the rule or marks the page changed
    public string RuleValue { get => Rule.Value; set { if (value is null) return; var v = value.Trim(); if (v == Rule.Value) return; Rule.Value = v; OnPropertyChanged(); OnPropertyChanged(nameof(Tag)); _changed(); } }
    public string RuleTo { get => Rule.To; set { if (value is null) return; var v = value.Trim(); if (v == Rule.To) return; Rule.To = v; OnPropertyChanged(); OnPropertyChanged(nameof(Tag)); _changed(); } }
    public bool ShowValueText => RuleDefs.IsValueType(Type);
    public bool ShowTo => Type == "no_segue";

    public RuleCard(Rule rule, Action changed) { Rule = rule; _changed = changed; }

    public string Type => Rule.Type;
    public bool Enabled { get => Rule.Enabled; set { Rule.Enabled = value; OnPropertyChanged(); OnPropertyChanged(nameof(Opacity)); _changed(); } }
    public string Label { get => Rule.Label; set { Rule.Label = value; OnPropertyChanged(); _changed(); } }
    public bool IsHard { get => Rule.IsHard; set { Rule.IsHard = value; OnPropertyChanged(); OnPropertyChanged(nameof(HardLabel)); OnPropertyChanged(nameof(EffectiveColor)); _changed(); } }
    public string Color { get => Rule.Color.Length > 0 ? Rule.Color : (Rule.IsHard ? "#dc3545" : "#f6ad55"); set { Rule.Color = value; OnPropertyChanged(); OnPropertyChanged(nameof(EffectiveColor)); _changed(); } }
    public string EffectiveColor => Color;
    public string HardLabel => IsHard ? "🔒 Hard" : "Soft";
    public double Opacity => Enabled ? 1 : 0.45;
    public string Attr { get => Rule.Attr; set { Rule.Attr = value ?? ""; OnPropertyChanged(); OnPropertyChanged(nameof(Tag)); OnPropertyChanged(nameof(AttrChoice)); RefreshValueChoices(); _changed(); } }
    public AttrDef? AttrChoice
    {
        get => Attrs.FirstOrDefault(a => a.Value == Attr) ?? (Attr.Length == 0 ? null : new AttrDef(Attr, Attr));
        set { if (value is not null && value.Value != Attr) Attr = value.Value; }
    }
    public string Mood { get => Rule.Mood; set { Rule.Mood = value; OnPropertyChanged(); _changed(); } }
    public string Mode { get => Rule.Mode; set { Rule.Mode = value; OnPropertyChanged(); _changed(); } }
    public int Window { get => Rule.Window; set { Rule.Window = value; OnPropertyChanged(); OnPropertyChanged(nameof(Tag)); _changed(); } }

    /// <summary>The main numeric value: max / min / max_pct / minutes by type.</summary>
    public int Value
    {
        get => Type switch { "run_limit" or "value_run" or "value_per_hour" => Rule.Max, "min_run" or "value_sep" => Rule.Min, "bpm_change" => Rule.MaxPct, _ => Rule.Minutes };
        set
        {
            switch (Type) { case "run_limit": case "value_run": case "value_per_hour": Rule.Max = value; break; case "min_run": case "value_sep": Rule.Min = value; break; case "bpm_change": Rule.MaxPct = value; break; default: Rule.Minutes = value; break; }
            OnPropertyChanged(); _changed();
        }
    }

    public bool ShowNumber => Type is "run_limit" or "min_run" or "bpm_change" or "keyword_sep" or "title_sep" or "artist_sep" or "value_run" or "value_sep" or "value_per_hour" or "yesterday_window" or "artist_yesterday";
    public bool ShowMood => Type == "mood_avg";
    public bool ShowKeyMix => Type == "key_mix";
    public bool ShowDays => Type == "same_hour_diff_day";
    public bool ShowStatic => Type is "daypart" or "yesterday_hour";
    public string StaticText => Type == "daypart" ? "grid set per-song" : "no same hour as yesterday";
    public string Unit => Type switch { "run_limit" or "min_run" or "value_run" => "in a row", "bpm_change" => "% max", "value_sep" => "songs apart", "value_per_hour" => "per hour", _ => "min" };
    public string NumberWatermark => Type is "title_sep" or "artist_sep" ? "auto" : "";
    public bool ShowAttr => Type is "run_limit" or "min_run" or "value_run" or "no_segue" or "value_sep" or "value_per_hour";
    public string Tag => Type switch
    {
        "title_sep" => "title sep", "artist_sep" => "artist sep", "daypart" => "daypart", "yesterday_hour" => "yesterday",
        "same_hour_diff_day" => $"same hour {(Window > 0 ? Window : 7)}d", "mood_avg" => "mood avg", "key_mix" => "key mix",
        "run_limit" => $"{RuleDefs.AttrLabel(Attr)} max/row", "min_run" => $"{RuleDefs.AttrLabel(Attr)} min/row", "bpm_change" => "BPM change", "keyword_sep" => "keyword sep",
        "value_run" => $"{Rule.Value} max/row", "no_segue" => $"{Rule.Value} not before {Rule.To}", "value_sep" => $"{Rule.Value} sep (songs)", "value_per_hour" => $"{Rule.Value} per hour",
        "yesterday_window" => "prior day", "artist_yesterday" => "artist prior day", _ => Type,
    };
    public string[] Moods => RuleDefs.Moods;
    public AttrDef[] Attrs => RuleDefs.IsValueType(Type) ? RuleDefs.ValueAttrs : RuleDefs.Attrs;
    public string[] Modes { get; } = { "same", "harmonic", "overtone" };
}

/// <summary>The rule list editor shared by the Rules page and the clock "Rules Override" tab.</summary>
public sealed partial class RuleListViewModel : ObservableObject
{
    public ObservableCollection<RuleCard> Rules { get; } = new();
    public bool ShowColor { get; }
    public bool OfferAutomationCategory { get; }
    public event Action? Changed;
    public RuleTypeDef[] TypeChoices { get; } = RuleDefs.Types;
    public AttrDef[] AttrChoices { get; }
    public AttrDef[] ValueAttrChoices { get; }
    /// <summary>The attributes the Add form offers for the chosen type: Keyword only for the per-value types.</summary>
    public AttrDef[] FormAttrChoices => RuleDefs.IsValueType(FormType.Type) ? ValueAttrChoices : AttrChoices;
    /// <summary>The library's values arrived (they are read in the background): the pickers pick them up.</summary>
    public void RefreshValueChoices() { foreach (var c in Rules) c.RefreshValueChoices(); OnPropertyChanged(nameof(FormValueChoices)); }
    public string[] MoodChoices => RuleDefs.Moods;

    [ObservableProperty] private bool _showAddForm;
    [ObservableProperty] private RuleTypeDef _formType = RuleDefs.Types[0];
    [ObservableProperty] private AttrDef _formAttr = RuleDefs.Attrs[0];
    [ObservableProperty] private string _formMood = "neutral";
    [ObservableProperty] private int _formLookBack = 7;
    [ObservableProperty] private string _formLabel = "";
    [ObservableProperty] private int _formValue;
    private bool _labelTouched;

    public RuleListViewModel(bool showColor, bool offerAutomationCategory)
    {
        ShowColor = showColor; OfferAutomationCategory = offerAutomationCategory;
        AttrChoices = offerAutomationCategory ? RuleDefs.Attrs : RuleDefs.Attrs.Where(a => a.Value != "automation_category").ToArray();
        ValueAttrChoices = offerAutomationCategory ? RuleDefs.ValueAttrs : RuleDefs.ValueAttrs.Where(a => a.Value != "automation_category").ToArray();
    }

    /// <summary>Supplies the library's values of an attribute for the per-value rules' pickers (null: none offered; a value can still be typed).</summary>
    public Func<string, IReadOnlyList<string>>? ValueProvider { get; set; }
    [ObservableProperty] private string _formValueText = "";
    [ObservableProperty] private string _formTo = "";
    public bool FormShowAttr => FormType.Type is "run_limit" or "min_run" || RuleDefs.IsValueType(FormType.Type);
    public bool FormShowValueText => RuleDefs.IsValueType(FormType.Type);
    public bool FormShowTo => FormType.Type == "no_segue";
    public IReadOnlyList<string> FormValueChoices => FormShowValueText ? ValueProvider?.Invoke(FormAttr.Value) ?? Array.Empty<string>() : Array.Empty<string>();
    public bool FormShowMood => FormType.Type == "mood_avg";
    public bool FormShowKeyMix => FormType.Type == "key_mix";
    public bool FormShowLookBack => FormType.Type == "same_hour_diff_day";
    public bool FormShowValue => !RuleDefs.ValuelessTypes.Contains(FormType.Type);
    public bool FormShowNote => FormType.Type is "daypart" or "yesterday_hour";
    public string FormNote => FormType.Type == "daypart" ? "grid set per-song" : "no same hour as yesterday";
    public string FormValueLabel => RuleDefs.ValueLabel(FormType.Type);
    public int FormValueMin => FormType.Type == "min_run" ? 2 : 0;
    public string FormValueWatermark => FormType.Type is "title_sep" or "artist_sep" ? "auto" : "";
    public bool CanAdd => !(FormValue <= 0 && FormType.Type is "bpm_change" or "keyword_sep" or "value_run" or "value_sep" or "value_per_hour" or "yesterday_window" or "artist_yesterday")
        && !(RuleDefs.IsValueType(FormType.Type) && (FormValueText.Trim().Length == 0 || (FormType.Type == "no_segue" && FormTo.Trim().Length == 0)));
    public bool IsEmpty => Rules.Count == 0;

    partial void OnFormTypeChanged(RuleTypeDef value)
    {
        foreach (var p in new[] { nameof(FormShowAttr), nameof(FormShowMood), nameof(FormShowKeyMix), nameof(FormShowLookBack), nameof(FormShowValue), nameof(FormShowNote), nameof(FormNote), nameof(FormValueLabel), nameof(FormValueMin), nameof(FormValueWatermark), nameof(CanAdd), nameof(FormShowValueText), nameof(FormShowTo), nameof(FormValueChoices), nameof(FormAttrChoices) }) OnPropertyChanged(p);
        if (!FormAttrChoices.Any(a => a.Value == FormAttr.Value)) FormAttr = FormAttrChoices[0];   // "Keyword" is not offered to the run rules
        if (!_labelTouched) { FormLabel = RuleDefs.DefaultLabel(value.Type, FormAttr.Value); _labelTouched = false; }
    }
    partial void OnFormValueTextChanged(string value) => OnPropertyChanged(nameof(CanAdd));
    partial void OnFormToChanged(string value) => OnPropertyChanged(nameof(CanAdd));
    partial void OnFormAttrChanged(AttrDef value) { OnPropertyChanged(nameof(FormValueChoices)); OnPropertyChanged(nameof(CanAdd)); if (!_labelTouched) { FormLabel = RuleDefs.DefaultLabel(FormType.Type, value.Value); _labelTouched = false; } }
    partial void OnFormValueChanged(int value) => OnPropertyChanged(nameof(CanAdd));
    public void LabelEdited() => _labelTouched = true;

    /// <summary>Supplies the estimate line of a separation rule (null: none). Set by the page that knows the category and the plays.</summary>
    public Func<RuleCard, RuleEstimate?>? EstimateProvider { get; set; }
    public void RefreshEstimates() { foreach (var c in Rules) c.SetEstimate(EstimateProvider?.Invoke(c)); }
    private void CardChanged() { RefreshEstimates(); Changed?.Invoke(); }

    public void Load(IEnumerable<Rule> rules)
    {
        Rules.Clear();
        foreach (var r in rules) Rules.Add(new RuleCard(r, CardChanged) { ValueProvider = ValueProvider });
        Renumber();
        OnPropertyChanged(nameof(IsEmpty));
        RefreshEstimates();
    }

    private void Renumber() { for (int i = 0; i < Rules.Count; i++) Rules[i].Priority = i + 1; }

    /// <summary>Rules with priority = index + 1, ready to save.</summary>
    public List<Rule> ToRules()
    {
        var list = new List<Rule>();
        for (int i = 0; i < Rules.Count; i++) { var r = Rules[i].Rule; r.Priority = i + 1; list.Add(r); }
        return list;
    }

    public JsonArray ToJson() => new(ToRules().Select(r => (JsonNode)r.ToJson()).ToArray());

    [RelayCommand]
    private void OpenAdd()
    {
        _labelTouched = false;
        FormType = RuleDefs.Types[0]; FormAttr = AttrChoices[0]; FormMood = "neutral"; FormLookBack = 7; FormValue = 0; FormValueText = ""; FormTo = "";
        FormLabel = RuleDefs.DefaultLabel(FormType.Type, FormAttr.Value);
        ShowAddForm = true;
    }

    [RelayCommand] private void CancelAdd() => ShowAddForm = false;

    [RelayCommand]
    private void Add()
    {
        if (!CanAdd) return;
        var type = FormType.Type;
        var hard = RuleDefs.IsHardByType(type);
        var r = new Rule
        {
            Id = $"rule_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}", Type = type, Enabled = true, IsHard = hard,
            Label = FormLabel.Trim().Length > 0 ? FormLabel.Trim() : RuleDefs.DefaultLabel(type, FormAttr.Value),
            Color = ShowColor ? (hard ? "#dc3545" : "#f6ad55") : "", Priority = Rules.Count + 1,
        };
        switch (type)
        {
            case "run_limit": r.Attr = FormAttr.Value; r.Max = FormValue; break;
            case "value_run": case "value_per_hour": r.Attr = FormAttr.Value; r.Value = FormValueText.Trim(); r.Max = FormValue; break;
            case "value_sep": r.Attr = FormAttr.Value; r.Value = FormValueText.Trim(); r.Min = FormValue; break;
            case "no_segue": r.Attr = FormAttr.Value; r.Value = FormValueText.Trim(); r.To = FormTo.Trim(); break;
            case "yesterday_window": case "artist_yesterday": r.Minutes = FormValue; break;
            case "min_run": r.Attr = FormAttr.Value; r.Min = FormValue; break;
            case "bpm_change": r.MaxPct = FormValue; break;
            case "keyword_sep": case "title_sep": case "artist_sep": r.Minutes = FormValue; break;
            case "mood_avg": r.Mood = FormMood; r.Window = FormValue > 0 ? FormValue : 5; break;
            case "same_hour_diff_day": r.Window = FormLookBack > 0 ? FormLookBack : 7; break;
            case "key_mix": r.Mode = "same"; break;
        }
        Rules.Add(new RuleCard(r, CardChanged) { ValueProvider = ValueProvider });
        Renumber(); ShowAddForm = false; OnPropertyChanged(nameof(IsEmpty)); RefreshEstimates(); Changed?.Invoke();
    }

    [RelayCommand] private void Remove(RuleCard c) { Rules.Remove(c); Renumber(); OnPropertyChanged(nameof(IsEmpty)); Changed?.Invoke(); }
    [RelayCommand] private void ToggleHard(RuleCard c) => c.IsHard = !c.IsHard;
    [RelayCommand] private void MoveUp(RuleCard c) { var i = Rules.IndexOf(c); if (i > 0) { Rules.Move(i, i - 1); Renumber(); Changed?.Invoke(); } }
    [RelayCommand] private void MoveDown(RuleCard c) { var i = Rules.IndexOf(c); if (i >= 0 && i < Rules.Count - 1) { Rules.Move(i, i + 1); Renumber(); Changed?.Invoke(); } }
}
