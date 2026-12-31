using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Ai;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

/// <summary>One line of the result list shown after an intro / EOM run: what happened to one song.</summary>
public sealed record BgResultRow(string Title, string Artist, string Kind, string Detail)
{
    public string Mark => Kind == "saved" ? "✓" : Kind == "kept" ? "=" : "–";
}

public sealed partial class HintRow : ObservableObject
{
    public Song Song { get; }
    [ObservableProperty] private bool _ticked;
    [ObservableProperty] private Category? _target;
    public HintRow(Song s) => Song = s;
    public string Title => Song.Title;
    public string Artist => Song.Artist?.Name ?? "";
    public string CurrentCode => Song.Category is null || Song.Category.IsUncategorized ? "??" : Song.Category.ShortCode;
    public string CurrentColor => Song.Category?.Color ?? "#555566";
    public bool HasTarget => Target is not null;
    public string TargetCode => Target?.ShortCode ?? "";
    public string TargetColor => Target?.Color ?? "#555566";
    partial void OnTargetChanged(Category? value) { OnPropertyChanged(nameof(HasTarget)); OnPropertyChanged(nameof(TargetCode)); OnPropertyChanged(nameof(TargetColor)); }
}

public sealed partial class ReviewRow : ObservableObject
{
    public Song Song { get; }
    [ObservableProperty] private bool _ticked;
    [ObservableProperty] private CategoryChoice? _override;
    [ObservableProperty] private int? _bpm;
    [ObservableProperty] private string? _key;
    [ObservableProperty] private string? _gender;   // the AI's suggestion: male | female | group
    [ObservableProperty] private string _newTitle = "";
    [ObservableProperty] private string _newArtist = "";
    public string Confidence { get; set; } = "";
    public string Reason { get; set; } = "";
    public string? SuggestedCode { get; set; }
    public string? SuggestedCategoryId { get; set; }
    public bool Anomaly { get; set; }
    public bool TitleChanged { get; set; }
    public bool ArtistChanged { get; set; }
    public string ArtistId { get; set; } = "";
    public bool BpmArrived { get; set; }
    public ReviewRow(Song s) => Song = s;
    public string Title => Song.Title;
    public string Artist => Song.Artist?.Name ?? "";
    public string BpmText => Bpm is int b && b > 0 ? b.ToString() : "—";
    public string KeyText => Key is { Length: > 0 } ? Key : "—";
    public string GenderText => Gender is { Length: > 0 } g ? char.ToUpperInvariant(g[0]) + g[1..] : "—";
    public string GenderNow => string.IsNullOrEmpty(Song.Gender) ? "—" : char.ToUpperInvariant(Song.Gender[0]) + Song.Gender[1..];
    public string TitleOld => TitleChanged ? Song.Title : "";
    public string ArtistOld => ArtistChanged ? Artist : "";
    public string ConfColor => Confidence switch { "high" => "#3dbf7d", "medium" => "#e0a43c", "low" => "#e05c5c", "user" => "#4f8ef7", _ => "#7f8c8d" };
    public bool NoMatch => string.IsNullOrEmpty(SuggestedCode) || SuggestedCode == "??";
    partial void OnOverrideChanged(CategoryChoice? oldValue, CategoryChoice? newValue) { if (newValue is null && oldValue is not null) Override = oldValue; }
    partial void OnBpmChanged(int? value) => OnPropertyChanged(nameof(BpmText));
    partial void OnKeyChanged(string? value) => OnPropertyChanged(nameof(KeyText));
    partial void OnGenderChanged(string? value) => OnPropertyChanged(nameof(GenderText));
    public bool ShowTitleFix => TitleChanged; public bool ShowArtistFix => ArtistChanged;
    public void NotifyFixes() { foreach (var p in new[] { nameof(ShowTitleFix), nameof(ShowArtistFix), nameof(TitleOld), nameof(ArtistOld) }) OnPropertyChanged(p); }
}

public sealed partial class AiAnalysisViewModel : ViewModelBase
{
    public sealed record Scope(List<string> SelectedIds, List<string>? FilteredIds = null);

    private readonly MainViewModel _main;
    private readonly Scope? _scope;
    private List<Song> _songs = new();
    private List<Category> _allCats = new();
    private List<Category> _musicCats = new();   // all music except ??
    private CancellationTokenSource? _cts;
    private BpmJob? _bpmJob;
    private IntroJob? _introJob;
    private EomJob? _eomJob;
    private int _runGen;                    // changes with every Analyze: a late result from an older run is ignored
    private int _bgPending;                    // background jobs (intros, EOM) started and not yet finished or applied
    private string? _introSummary, _eomSummary, _bgFailure;

    public AiAnalysisViewModel(MainViewModel main, Scope? scope) { _main = main; _scope = scope; }

    public ObservableCollection<HintRow> HintRows { get; } = new();
    public ObservableCollection<CategoryChoice> TargetChoices { get; } = new();
    public ObservableCollection<CategoryChoice> HintTargets { get; } = new();
    public ObservableCollection<CategoryChoice> OverrideChoices { get; } = new();
    public ObservableCollection<ReviewRow> Rows { get; } = new();
    public ObservableCollection<ReviewRow> Visible { get; } = new();
    public ObservableCollection<string> Notes { get; } = new();

    [ObservableProperty] private string _phase = "setup";   // setup | loading | review | done
    [ObservableProperty] private string _scopeKind = "all_uncat";
    [ObservableProperty] private bool _optCategory;
    [ObservableProperty] private bool _optKey;
    [ObservableProperty] private bool _optBpm;
    [ObservableProperty] private bool _optTitles;
    [ObservableProperty] private bool _optIntros;
    [ObservableProperty] private bool _optEom;
    [ObservableProperty] private bool _optGender;
    /// <summary>Off: only songs missing the value are analysed. On: every selected song is, and what it already has is replaced.</summary>
    [ObservableProperty] private bool _optRedo;
    public bool ShowRedo => OptBpm || OptIntros || OptEom || OptGender;
    public ObservableCollection<BgResultRow> BgResults { get; } = new();
    public bool HasBgResults => BgResults.Count > 0;
    private readonly List<BgResultRow> _bgRows = new();
    private static string Mmss(int ms) => $"{ms / 60000}:{ms / 1000 % 60:00}.{ms % 1000 / 100}";
    [ObservableProperty] private string _eomStatus = "";
    [ObservableProperty] private int _eomDone;
    [ObservableProperty] private int _eomTotal;
    [ObservableProperty] private bool _bpmAbyssmedia;
    [ObservableProperty] private bool _abyssmediaConfigured;
    [ObservableProperty] private bool _anthropicConfigured;
    [ObservableProperty] private string _introModel = "small";
    [ObservableProperty] private CategoryChoice? _moveTarget;
    [ObservableProperty] private bool _hintsExpanded;
    [ObservableProperty] private string _hintSort = "category";
    [ObservableProperty] private CategoryChoice? _hintTarget;
    [ObservableProperty] private string _loadingMessage = "";
    [ObservableProperty] private int _loadDone;
    [ObservableProperty] private int _loadTotal;
    [ObservableProperty] private string _tab = "all";
    [ObservableProperty] private string? _partialError;
    [ObservableProperty] private string? _applyError;
    [ObservableProperty] private bool _applying;
    [ObservableProperty] private string _bpmStatus = "";
    [ObservableProperty] private int _bpmDone;
    [ObservableProperty] private int _bpmTotal;
    [ObservableProperty] private string? _bpmError;
    [ObservableProperty] private string _introStatus = "";
    [ObservableProperty] private int _introDone;
    [ObservableProperty] private int _introTotal;
    [ObservableProperty] private string _doneText = "";
    [ObservableProperty] private bool _showNewCat;
    [ObservableProperty] private string _newCatName = "";
    [ObservableProperty] private string _newCatCode = "";
    [ObservableProperty] private string _newCatColor = "#4f8ef7";
    [ObservableProperty] private string _newCatMessage = "";
    [ObservableProperty] private bool _collision;
    [ObservableProperty] private List<AiApplyService.Collision> _collisions = new();

    // ── scope ──
    private bool IsUncat(Song s) => s.Category is null || s.Category.IsUncategorized || s.CategoryId.Length == 0;
    private List<Song> AllUncat => _songs.Where(IsUncat).ToList();
    private List<Song> FilteredUncat => _scope?.FilteredIds is { } f ? _songs.Where(s => f.Contains(s.Id) && IsUncat(s)).ToList() : AllUncat;
    private List<Song> SelectedUncat => _scope is null ? new() : _songs.Where(s => _scope.SelectedIds.Contains(s.Id) && IsUncat(s)).ToList();
    private List<Song> SelectedAll => _scope is null ? new() : _songs.Where(s => _scope.SelectedIds.Contains(s.Id)).ToList();
    public List<Song> ScopeSongs => ScopeKind switch { "filtered_uncat" => FilteredUncat, "selected_uncat" => SelectedUncat, "selected_all" => SelectedAll, _ => AllUncat };
    public string ScopeLabel => ScopeKind switch { "filtered_uncat" => "filtered uncategorized songs", "selected_uncat" => "selected uncategorized songs", "selected_all" => "selected songs", _ => "all uncategorized songs in the library" };
    public string AllUncatLabel => $"All uncategorized ({AllUncat.Count} songs)";
    public string FilteredUncatLabel => $"Filtered uncategorized ({FilteredUncat.Count} songs)";
    public string SelectedUncatLabel => $"Selected uncategorized ({SelectedUncat.Count} songs)";
    public string SelectedAllLabel => $"Selected — all ({SelectedAll.Count} songs)";
    public bool ShowFilteredUncat => _scope?.FilteredIds is not null && FilteredUncat.Count != AllUncat.Count;
    public bool ShowSelectedUncat => SelectedUncat.Count > 0;
    public bool ShowSelectedAll => SelectedAll.Count > 0;
    public bool ScopeIsAll { get => ScopeKind == "all_uncat"; set { if (value) ScopeKind = "all_uncat"; } }
    public bool ScopeIsFiltered { get => ScopeKind == "filtered_uncat"; set { if (value) ScopeKind = "filtered_uncat"; } }
    public bool ScopeIsSelUncat { get => ScopeKind == "selected_uncat"; set { if (value) ScopeKind = "selected_uncat"; } }
    public bool ScopeIsSelAll { get => ScopeKind == "selected_all"; set { if (value) ScopeKind = "selected_all"; } }
    public bool BpmBuiltIn { get => !BpmAbyssmedia; set { if (value) BpmAbyssmedia = false; } }
    public bool IntroTiny { get => IntroModel == "tiny"; set { if (value) IntroModel = "tiny"; } }
    public bool IntroBase { get => IntroModel == "base"; set { if (value) IntroModel = "base"; } }
    public bool IntroSmall { get => IntroModel == "small"; set { if (value) IntroModel = "small"; } }
    public bool IsSetup => Phase == "setup"; public bool IsLoading => Phase == "loading"; public bool IsReview => Phase == "review"; public bool IsDone => Phase == "done";
    public bool AnyOption => OptCategory || OptKey || OptBpm || OptTitles || OptGender || OptIntros || OptEom;
    public bool ScopeEmpty => ScopeSongs.Count == 0;
    /// <summary>Songs the gender pass sends: those with no gender yet, or every song when re-analysing; an instrumental is never sent.</summary>
    private List<Song> GenderCandidates(IEnumerable<Song> songs) => songs
        .Where(x => !string.Equals(x.Gender, "instrumental", StringComparison.OrdinalIgnoreCase) && (OptRedo || string.IsNullOrWhiteSpace(x.Gender))).ToList();

    public bool CanAnalyze => !ScopeEmpty && AnyOption;
    public string AnalyzeLabel => $"Analyze {ScopeSongs.Count} songs →";
    public bool ShowHints => OptCategory && !ScopeEmpty;
    public int HintCount => HintRows.Count(h => h.HasTarget);
    public string HintBadge => $"{HintCount} set";
    public string HintChevron => HintsExpanded ? "▲" : "▼";
    public string SetHintLabel => $"Set hint ({HintRows.Count(h => h.Ticked)})";
    public bool CanSetHint => HintTarget?.Id is not null && HintRows.Any(h => h.Ticked);
    public double LoadPct => LoadTotal == 0 ? 0 : LoadDone * 100.0 / LoadTotal;
    public string LoadText => $"AI analysis: {LoadDone} of {LoadTotal} songs";
    /// <summary>Only intro and/or EOM detection is ticked: nothing to review, the page waits for the jobs and returns to the Songs list.</summary>
    public bool BackgroundOnly => (OptIntros || OptEom) && !OptCategory && !OptKey && !OptBpm && !OptTitles && !OptGender;
    /// <summary>The AI analysis bar belongs to the category, key and title steps only; every other step has its own bar, shown while it runs.</summary>
    public bool ShowAiBar => OptCategory || OptKey || OptTitles || OptGender;
    public string EomLevelText => $"Marks the last point louder than {Core.Scanner.EomDetector.ClampLevel(_main.State.Preferences.EomThresholdDb):0.#} dB and saves it to the library and to the file's CART chunk, only for songs that have no EOM yet. Change the level in Settings.";
    public bool ShowEomBar => EomTotal > 0 && EomStatus.Length > 0;
    public bool EomRunning => EomStatus == "running";
    public string EomBarText => $"EOM detection: {EomDone} of {EomTotal} songs · {EomPct:0}%" + EomStatus switch { "running" => " — reading the end of each song", "done" => " ✓ complete", "cancelled" => " cancelled", "failed" => " ✗ failed", _ => "" };
    public double EomPct => EomTotal == 0 ? 0 : EomDone * 100.0 / EomTotal;
    private int _analyzedCount;
    public bool NothingToChange => Rows.Count == 0 && string.IsNullOrEmpty(PartialError);
    public string NothingToChangeText => $"{_analyzedCount} song{(_analyzedCount == 1 ? "" : "s")} analysed: nothing to change.";
    public string StatsText => $"{Rows.Count} analyzed" + (OptCategory ? $"   ● {Rows.Count(r => r.Confidence == "high")} high  ● {Rows.Count(r => r.Confidence == "medium")} medium  ● {Rows.Count(r => r.Confidence == "low")} low" : "") + $"   |  {ApplyCount} selected to apply";
    public bool ShowBpmBar => BpmTotal > 0 && BpmStatus.Length > 0;
    public bool BpmRunning => BpmStatus == "running";
    public string BpmBarText => $"BPM detection: {BpmDone} of {BpmTotal} songs · {BpmPct:0}%" + BpmStatus switch { "running" => " — detecting…", "done" => " ✓ complete", "cancelled" => " cancelled", "failed" => " ✗ failed", _ => "" };
    public double BpmPct => BpmTotal == 0 ? 0 : BpmDone * 100.0 / BpmTotal;
    public bool ShowIntroBar => IntroTotal > 0 && IntroStatus.Length > 0;
    public bool IntroRunning => IntroStatus == "running";
    public string IntroBarText => $"Intro detection: {IntroDone} of {IntroTotal} songs · {IntroPct:0}%" + IntroStatus switch { "running" => " — listening to the audio, this takes a while", "done" => " ✓ complete", "cancelled" => " cancelled", "failed" => " ✗ failed", _ => "" };
    [ObservableProperty] private double _introFraction;   // how far through the song being listened to
    partial void OnIntroFractionChanged(double value) { OnPropertyChanged(nameof(IntroPct)); OnPropertyChanged(nameof(IntroBarText)); }
    public double IntroPct => IntroTotal == 0 ? 0 : Math.Min(100.0, (IntroDone + IntroFraction) * 100.0 / IntroTotal);
    public string TabAll => $"All ({Rows.Count})"; public string TabHigh => $"High ({Rows.Count(r => r.Confidence == "high")})"; public string TabMedium => $"Medium ({Rows.Count(r => r.Confidence == "medium")})";
    public string TabLow => $"Low ({Rows.Count(r => r.Confidence == "low")})"; public string TabNone => $"No Match ({Rows.Count(r => r.NoMatch)})";
    public bool TabIsAll => Tab == "all"; public bool TabIsHigh => Tab == "high"; public bool TabIsMedium => Tab == "medium"; public bool TabIsLow => Tab == "low"; public bool TabIsNone => Tab == "none";
    public int ApplyCount => Rows.Count(r => r.Ticked && HasChange(r));
    public string ApplyLabel => Applying ? "Applying…" : BpmRunning ? "Processing…" : $"Apply {ApplyCount} changes";
    public bool CanApply => ApplyCount > 0 && !Applying && !BpmRunning;
    public bool CanCreateCat => NewCatName.Trim().Length > 0 && NewCatCode.Trim().Length > 0;
    public string NewCatToggleLabel => ShowNewCat ? "✕ Cancel" : "+ New Category";
    public bool ShowBpmCol => OptCategory || OptBpm; public bool ShowKeyCol => OptCategory || OptKey; public bool ShowGenderCol => OptGender;
    public bool HasNotes => Notes.Count > 0;

    private bool HasChange(ReviewRow r) => (OptCategory && r.Override?.Id is not null) || (OptKey && !string.IsNullOrEmpty(r.Key)) || (OptBpm && r.Bpm > 0) || (OptGender && !string.IsNullOrEmpty(r.Gender) && !string.Equals(r.Gender, r.Song.Gender, StringComparison.OrdinalIgnoreCase)) || (OptTitles && (r.TitleChanged || r.ArtistChanged));

    partial void OnScopeKindChanged(string value) { RefreshScope(); RebuildHints(); }
    partial void OnOptCategoryChanged(bool value) { RefreshScope(); RebuildHints(); RefreshTargets(); }
    partial void OnOptKeyChanged(bool value) => RefreshScope();
    partial void OnOptGenderChanged(bool value) => RefreshScope();
    partial void OnOptBpmChanged(bool value) => RefreshScope();
    partial void OnOptTitlesChanged(bool value) => RefreshScope();
    partial void OnOptIntrosChanged(bool value) => RefreshScope();
    partial void OnOptEomChanged(bool value) { RefreshScope(); OnPropertyChanged(nameof(EomLevelText)); }
    partial void OnEomStatusChanged(string value) { OnPropertyChanged(nameof(ShowEomBar)); OnPropertyChanged(nameof(EomRunning)); OnPropertyChanged(nameof(EomBarText)); }
    partial void OnEomDoneChanged(int value) { OnPropertyChanged(nameof(EomBarText)); OnPropertyChanged(nameof(EomPct)); }
    partial void OnEomTotalChanged(int value) { OnPropertyChanged(nameof(ShowEomBar)); OnPropertyChanged(nameof(EomBarText)); OnPropertyChanged(nameof(EomPct)); }
    partial void OnBpmAbyssmediaChanged(bool value) => OnPropertyChanged(nameof(BpmBuiltIn));
    partial void OnIntroModelChanged(string value) { OnPropertyChanged(nameof(IntroTiny)); OnPropertyChanged(nameof(IntroBase)); OnPropertyChanged(nameof(IntroSmall)); }
    partial void OnPhaseChanged(string value) { foreach (var p in new[] { nameof(IsSetup), nameof(IsLoading), nameof(IsReview), nameof(IsDone) }) OnPropertyChanged(p); }
    partial void OnHintsExpandedChanged(bool value) => OnPropertyChanged(nameof(HintChevron));
    partial void OnHintTargetChanged(CategoryChoice? value) => OnPropertyChanged(nameof(CanSetHint));
    partial void OnHintSortChanged(string value) => RebuildHints();
    partial void OnLoadDoneChanged(int value) { OnPropertyChanged(nameof(LoadPct)); OnPropertyChanged(nameof(LoadText)); }
    partial void OnLoadTotalChanged(int value) { OnPropertyChanged(nameof(LoadPct)); OnPropertyChanged(nameof(LoadText)); }
    partial void OnTabChanged(string value) { foreach (var p in new[] { nameof(TabIsAll), nameof(TabIsHigh), nameof(TabIsMedium), nameof(TabIsLow), nameof(TabIsNone) }) OnPropertyChanged(p); ApplyTab(); }
    partial void OnApplyingChanged(bool value) { OnPropertyChanged(nameof(ApplyLabel)); OnPropertyChanged(nameof(CanApply)); }
    partial void OnBpmStatusChanged(string value) { foreach (var p in new[] { nameof(ShowBpmBar), nameof(BpmRunning), nameof(BpmBarText), nameof(ApplyLabel), nameof(CanApply) }) OnPropertyChanged(p); }
    partial void OnBpmDoneChanged(int value) { OnPropertyChanged(nameof(BpmBarText)); OnPropertyChanged(nameof(BpmPct)); }
    partial void OnBpmTotalChanged(int value) { OnPropertyChanged(nameof(ShowBpmBar)); OnPropertyChanged(nameof(BpmBarText)); OnPropertyChanged(nameof(BpmPct)); }
    partial void OnIntroStatusChanged(string value) { OnPropertyChanged(nameof(ShowIntroBar)); OnPropertyChanged(nameof(IntroRunning)); OnPropertyChanged(nameof(IntroBarText)); }
    partial void OnIntroDoneChanged(int value) { OnPropertyChanged(nameof(IntroBarText)); OnPropertyChanged(nameof(IntroPct)); }
    partial void OnIntroTotalChanged(int value) { OnPropertyChanged(nameof(ShowIntroBar)); OnPropertyChanged(nameof(IntroBarText)); OnPropertyChanged(nameof(IntroPct)); }
    partial void OnShowNewCatChanged(bool value) => OnPropertyChanged(nameof(NewCatToggleLabel));
    partial void OnNewCatNameChanged(string value) => OnPropertyChanged(nameof(CanCreateCat));
    partial void OnNewCatCodeChanged(string value) => OnPropertyChanged(nameof(CanCreateCat));

    private void RefreshScope() { foreach (var p in new[] { nameof(ScopeSongs), nameof(ScopeEmpty), nameof(CanAnalyze), nameof(AnalyzeLabel), nameof(ShowHints), nameof(AnyOption), nameof(ScopeIsAll), nameof(ScopeIsFiltered), nameof(ScopeIsSelUncat), nameof(ScopeIsSelAll), nameof(BackgroundOnly), nameof(ShowAiBar), nameof(ShowRedo), nameof(ShowGenderCol) }) OnPropertyChanged(p); }
    private void RowsChanged() { foreach (var p in new[] { nameof(StatsText), nameof(TabAll), nameof(TabHigh), nameof(TabMedium), nameof(TabLow), nameof(TabNone), nameof(ApplyCount), nameof(ApplyLabel), nameof(CanApply) }) OnPropertyChanged(p); }

    public override Task OnActivatedAsync() => RunAsync(() =>
    {
        var t = _main.Tenant;
        var songs = _main.State.Library.ListSongs(t);
        var cats = _main.State.Library.ListCategories(t);
        var abyss = AbyssmediaLocator.Find(_main.State.Settings.Get().AbyssmediaBpmPath) is not null;
        var anth = _main.State.Settings.AnthropicApiKey().Length > 0;
        OnUi(() =>
        {
            _songs = songs; _allCats = cats; _musicCats = cats.Where(c => c.IsMusic && !c.IsUncategorized).ToList();
            AbyssmediaConfigured = abyss; AnthropicConfigured = anth;
            if (!anth) { OptCategory = false; OptGender = false; OptTitles = false; }   // these three need the customer's own API key
            if (!abyss) BpmAbyssmedia = false;
            if (Phase == "setup")
            {
                ScopeKind = SelectedAll.Count > 0 ? "selected_all" : "all_uncat";
                OverrideChoices.Clear(); OverrideChoices.Add(new CategoryChoice(null, "— skip —"));
                HintTargets.Clear(); HintTargets.Add(new CategoryChoice(null, "— pick target category —"));
                foreach (var c in _musicCats) { OverrideChoices.Add(new CategoryChoice(c.Id, $"{c.ShortCode} — {c.Name}")); HintTargets.Add(new CategoryChoice(c.Id, $"{c.ShortCode} — {c.Name}")); }
                HintTarget = HintTargets[0];
                RefreshTargets(); RebuildHints(); RefreshScope();
                OnPropertyChanged(nameof(AllUncatLabel)); OnPropertyChanged(nameof(FilteredUncatLabel)); OnPropertyChanged(nameof(SelectedUncatLabel)); OnPropertyChanged(nameof(SelectedAllLabel));
                OnPropertyChanged(nameof(ShowFilteredUncat)); OnPropertyChanged(nameof(ShowSelectedUncat)); OnPropertyChanged(nameof(ShowSelectedAll));
            }
        });
    });

    private void RefreshTargets()
    {
        var used = ScopeSongs.Select(s => s.CategoryId).ToHashSet();
        var keep = MoveTarget?.Id;
        TargetChoices.Clear(); TargetChoices.Add(new CategoryChoice(null, "— none —"));
        foreach (var c in _musicCats.Where(c => !used.Contains(c.Id))) TargetChoices.Add(new CategoryChoice(c.Id, $"{c.ShortCode} — {c.Name}"));
        MoveTarget = TargetChoices.FirstOrDefault(c => c.Id == keep) ?? TargetChoices[0];
    }

    private void RebuildHints()
    {
        var hints = HintRows.Where(h => h.HasTarget).ToDictionary(h => h.Song.Id, h => h.Target!);
        var ticked = HintRows.Where(h => h.Ticked).Select(h => h.Song.Id).ToHashSet();
        IEnumerable<Song> list = ScopeSongs;
        list = HintSort switch
        {
            "title" => list.OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase),
            "artist" => list.OrderBy(s => s.Artist?.Name ?? "", StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Title),
            _ => list.OrderBy(s => s.Category is null || s.Category.IsUncategorized ? "??" : s.Category.ShortCode).ThenBy(s => s.Title),
        };
        HintRows.Clear();
        foreach (var s in list)
        {
            var h = new HintRow(s) { Ticked = ticked.Contains(s.Id), Target = hints.GetValueOrDefault(s.Id) };
            h.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(HintRow.Ticked) or nameof(HintRow.Target)) HintsChanged(); };
            HintRows.Add(h);
        }
        HintsChanged();
    }

    private void HintsChanged() { OnPropertyChanged(nameof(HintCount)); OnPropertyChanged(nameof(HintBadge)); OnPropertyChanged(nameof(SetHintLabel)); OnPropertyChanged(nameof(CanSetHint)); }

    [RelayCommand] private Task OpenIntroReview() => _main.Navigate("intros");
    [RelayCommand] private void ToggleHints() => HintsExpanded = !HintsExpanded;
    [RelayCommand] private void SortHints(string by) => HintSort = by;
    [RelayCommand] private void ClearHints() { foreach (var h in HintRows) h.Target = null; }
    [RelayCommand] private void ClearHint(HintRow h) => h.Target = null;
    [RelayCommand] private void ToggleHintRow(HintRow h) => h.Ticked = !h.Ticked;
    [RelayCommand]
    private void SetHint()
    {
        var cat = _musicCats.FirstOrDefault(c => c.Id == HintTarget?.Id); if (cat is null) return;
        foreach (var h in HintRows.Where(h => h.Ticked)) { h.Target = cat; h.Ticked = false; }
    }

    // ── Analyze ───────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task Analyze()
    {
        if (!CanAnalyze) return;
        if (OptIntros && !await IntroPreflight.EnsureReadyAsync(_main.State, IntroModel)) return;
        var scope = ScopeSongs;
        var genderNeed = OptGender ? GenderCandidates(scope) : new List<Song>();
        if (OptGender && !OptCategory && !OptTitles && genderNeed.Count == 0 && !OptKey && !OptBpm && !OptIntros && !OptEom)
        {
            Error = $"All {scope.Count} selected songs already have a gender (or are instrumentals), so nothing was sent. Tick \"Re-analyse all songs\" to check them again.";
            return;
        }
        if (OptCategory || OptTitles || (OptGender && genderNeed.Count > 0))
        {
            if (!AnthropicConfigured) { Error = "Anthropic API key not configured. Add it in Settings → AI Assistant, or set the ANTHROPIC_API_KEY environment variable."; return; }
        }
        Error = null; PartialError = null; ApplyError = null; Notes.Clear(); OnPropertyChanged(nameof(HasNotes));
        Rows.Clear(); Visible.Clear();
        var gen = ++_runGen; _introJob?.Cancel(); _eomJob?.Cancel(); _introJob = null; _eomJob = null; _bgPending = 0;   // nothing from an earlier run may linger
        EomStatus = ""; EomTotal = 0; EomDone = 0; IntroStatus = ""; IntroTotal = 0; IntroDone = 0;
        _bgRows.Clear(); BgResults.Clear(); OnPropertyChanged(nameof(HasBgResults));
        _cts = new CancellationTokenSource(); var ct = _cts.Token;
        Phase = "loading";
        int passes = (OptCategory ? 1 : 0) + (OptTitles ? 1 : 0) + (OptKey ? 1 : 0) + (OptGender ? 1 : 0);
        LoadTotal = scope.Count * Math.Max(1, passes); LoadDone = 0;
        var rows = scope.ToDictionary(s => s.Id, s => new ReviewRow(s) { Confidence = "high" });
        var hints = HintRows.Where(h => h.HasTarget).ToDictionary(h => h.Song.Id, h => h.Target!.ShortCode);
        var analyzed = scope.ToList();
        try
        {
            if (OptCategory)
            {
                LoadingMessage = "Categorizing songs…";
                var claude = new ClaudeService(_main.State.Settings.AnthropicApiKey());
                var batches = scope.Chunk(ClaudeService.BatchSize).ToList();
                var done = new List<Song>();
                for (int b = 0; b < batches.Count; b++)
                {
                    try
                    {
                        var outcome = await claude.CategorizeAsync(batches[b].ToList(), _musicCats, hints, null, ct);
                        var anomaly = outcome.MissingIds.Count > 0 || outcome.DuplicateIds.Count > 0;
                        foreach (var s in outcome.Suggestions)
                        {
                            if (!rows.TryGetValue(s.SongId, out var r)) continue;
                            r.Confidence = s.Confidence; r.Reason = s.Reason; r.SuggestedCode = s.SuggestedCode; r.SuggestedCategoryId = s.SuggestedCategoryId; r.Anomaly = anomaly;
                        }
                        if (anomaly)
                        {
                            var parts = new List<string>();
                            if (outcome.MissingIds.Count > 0) parts.Add($"{outcome.MissingIds.Count} song(s) got no usable AI answer");
                            if (outcome.DuplicateIds.Count > 0) parts.Add($"{outcome.DuplicateIds.Count} got conflicting answers");
                            Notes.Add($"Batch {b + 1}: {string.Join(", ", parts)} — rows from this batch were not pre-selected.");
                        }
                        done.AddRange(batches[b]);
                        LoadDone += batches[b].Length;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e)
                    {
                        if (done.Count == 0) { Error = e.Message; Phase = "setup"; return; }
                        var remaining = scope.Count - done.Count;
                        PartialError = $"Batch {b + 1} of {batches.Count} failed: {e.Message}. Showing results for the {done.Count / ClaudeService.BatchSize + (done.Count % ClaudeService.BatchSize > 0 ? 1 : 0)} completed batch(es); {remaining} song(s) were not analyzed.";
                        analyzed = done; break;
                    }
                }
            }
            // build review rows
            var target = _musicCats.FirstOrDefault(c => c.Id == MoveTarget?.Id);
            foreach (var s in analyzed)
            {
                var r = rows[s.Id];
                r.Override = OverrideChoices.FirstOrDefault(c => c.Id == r.SuggestedCategoryId) ?? OverrideChoices[0];
                if (OptCategory) r.Ticked = !r.Anomaly && (r.Confidence == "user" || (r.Confidence != "low" && r.SuggestedCategoryId is not null));
                if (target is not null && r.Confidence != "user" && r.SuggestedCategoryId is not null && r.SuggestedCategoryId != s.CategoryId && !r.NoMatch)
                { r.Override = OverrideChoices.First(c => c.Id == target.Id); r.Ticked = !r.Anomaly; }
                r.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ReviewRow.Override) && r.Override is not null && r.Override.Id is null) r.Ticked = false; RowsChanged(); };
                Rows.Add(r);
            }
            if (OptKey)
            {
                LoadingMessage = "Analyzing musical keys…";
                var folder = _main.State.Settings.MusicFolder;
                await Parallel.ForEachAsync(analyzed, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, (s, token) =>
                {
                    var path = AudioPaths.ResolveAudioFile(s.FilePath, folder);
                    string? key = null;
                    if (path is not null) { try { key = KeyDetector.Detect(path); } catch { } }
                    OnUi(() => { var r = rows[s.Id]; r.Key = key; if (!OptCategory && key is not null && !r.Anomaly) r.Ticked = true; LoadDone++; });
                    return ValueTask.CompletedTask;
                });
            }
            if (OptGender)
            {
                LoadingMessage = "Setting gender…";
                // without Re-analyse only songs with no gender yet are sent, so nothing is paid for twice
                var need = GenderCandidates(analyzed);
                var sentIds = new HashSet<string>();
                LoadDone += analyzed.Count - need.Count;
                var claude = new ClaudeService(_main.State.Settings.AnthropicApiKey());
                var batches = need.Chunk(ClaudeService.BatchSize).ToList();
                for (int b = 0; b < batches.Count; b++)
                {
                    try
                    {
                        var outcome = await claude.SuggestGenderAsync(batches[b].ToList(), null, ct);
                        foreach (var g in outcome.Suggestions)
                        {
                            if (!rows.TryGetValue(g.SongId, out var r)) continue;
                            r.Gender = g.Gender;
                            // like the key pass: when categories are suggested too, the user ticks rows in the review
                            if (!OptCategory && !r.Anomaly && !string.Equals(r.Song.Gender, g.Gender, StringComparison.OrdinalIgnoreCase)) r.Ticked = true;
                        }
                        if (outcome.MissingIds.Count > 0) Notes.Add($"Gender batch {b + 1}: {outcome.MissingIds.Count} song(s) got no usable AI answer.");
                        foreach (var sg in batches[b]) sentIds.Add(sg.Id);
                        LoadDone += batches[b].Length;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e)
                    {
                        if (!OptCategory && !OptTitles && !OptKey && b == 0) { Error = e.Message.Length > 0 ? e.Message : "Gender analysis failed"; Phase = "setup"; return; }
                        PartialError = (PartialError is null ? "" : PartialError + " ") + $"Gender batch {b + 1} of {batches.Count} failed: {e.Message}. Genders are shown for the completed batches only.";
                        break;
                    }
                }
                if (need.Count < analyzed.Count) Notes.Add($"Gender: {analyzed.Count - need.Count} songs already have a gender (or are instrumentals) and were skipped. Tick \"Re-analyse all songs\" to check them again.");
                if (analyzed.Count(x => sentIds.Contains(x.Id) && rows[x.Id].Gender is null) is var unk and > 0) Notes.Add($"Gender: {unk} song(s) were left as they are because the AI could not tell (unknown artist, or an instrumental).");
            }
            if (OptTitles)
            {
                LoadingMessage = "Fixing titles & artist names…";
                var claude = new ClaudeService(_main.State.Settings.AnthropicApiKey());
                var batches = analyzed.Chunk(ClaudeService.BatchSize).ToList();
                for (int b = 0; b < batches.Count; b++)
                {
                    try
                    {
                        var outcome = await claude.NormalizeTitleArtistAsync(batches[b].ToList(), null, ct);
                        foreach (var s in outcome.Suggestions)
                        {
                            if (!rows.TryGetValue(s.SongId, out var r)) continue;
                            r.TitleChanged = s.TitleChanged; r.ArtistChanged = s.ArtistChanged; r.NewTitle = s.SuggestedTitle; r.NewArtist = s.SuggestedArtist; r.ArtistId = s.ArtistId;
                            if (r.Reason.Length == 0) r.Reason = s.Reason;
                            if ((s.TitleChanged || s.ArtistChanged) && !r.Anomaly) r.Ticked = true;
                            r.NotifyFixes();
                        }
                        if (outcome.MissingIds.Count > 0) Notes.Add($"Title batch {b + 1}: {outcome.MissingIds.Count} song(s) got no usable AI answer.");
                        LoadDone += batches[b].Length;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e)
                    {
                        if (!OptCategory && !OptGender && b == 0) { Error = e.Message.Length > 0 ? e.Message : "Title analysis failed"; Phase = "setup"; return; }
                        PartialError = (PartialError is null ? "" : PartialError + " ") + $"Title/artist batch {b + 1} of {batches.Count} failed: {e.Message}. Title suggestions are shown for the completed batches only.";
                        break;
                    }
                }
            }
            ct.ThrowIfCancellationRequested();   // cancelled while the AI batches were finishing: start nothing
            if (OptBpm) StartBpm(scope);
            _introSummary = _eomSummary = _bgFailure = null;
            if (OptIntros) StartIntros(scope);
            if (OptEom) StartEom(scope);
            OnPropertyChanged(nameof(HasNotes));
            // without categories, the list holds the songs that have a change (every one ticked; unticking leaves it out of Apply);
            // with BPM the rows must stay, the detection fills them in as it goes
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);   // let the queued per-song updates land first
            ct.ThrowIfCancellationRequested();
            if (gen != _runGen) return;   // cancelled or restarted while the updates were landing
            _analyzedCount = analyzed.Count;
            if (!OptCategory && !OptBpm && !BackgroundOnly)
                foreach (var quiet in Rows.Where(r => !HasChange(r)).ToList()) Rows.Remove(quiet);
            Tab = "all"; ApplyTab(); RowsChanged(); OnPropertyChanged(nameof(NothingToChange)); OnPropertyChanged(nameof(NothingToChangeText));   // ApplyTab itself: the tab is "all" already, so setting it again fills nothing
            Phase = BackgroundOnly ? "loading" : "review";
            if (BackgroundOnly)
            {
                LoadingMessage = OptIntros && OptEom ? "Detecting intros and EOM…" : OptEom ? "Detecting EOM…" : "Detecting intros…";
                if (_bgPending == 0) { Phase = "setup"; Error = string.Join(" ", Notes); }   // nothing to do (no files, or EOM already set)
            }
        }
        catch (OperationCanceledException) when (gen == _runGen) { Phase = "setup"; }
    }

    private void StartBpm(List<Song> scope)
    {
        var folder = _main.State.Settings.MusicFolder;
        var work = scope.Where(s => (OptRedo || s.Bpm <= 0) && s.FilePath.Length > 0).Select(s => (s.Id, AudioPaths.ResolveAudioFile(s.FilePath, folder) ?? s.FilePath)).ToList();
        if (work.Count == 0) { BpmError = "No songs without BPM found — all selected songs already have a BPM value."; return; }
        var exe = AbyssmediaLocator.Find(_main.State.Settings.Get().AbyssmediaBpmPath) ?? "";
        if (BpmAbyssmedia && exe.Length == 0) { BpmError = "Abyssmedia BPM Counter was not found. Install it, or point Settings → Abyssmedia BPM Executable at consolebpm.exe."; return; }
        var job = new BpmJob(_main.State.Db, _main.Tenant, work, BpmAbyssmedia, exe);
        _bpmJob = job; _main.State.ActiveBpmJob = job;
        BpmTotal = job.Total; BpmDone = 0; BpmStatus = "running"; BpmError = null;
        job.Changed += () => OnUi(() =>
        {
            if (job != _bpmJob) return;
            BpmDone = job.Completed; BpmStatus = job.Status; if (job.Error is not null) BpmError = "BPM error: " + job.Error;
            foreach (var (id, bpm) in job.Results)
            {
                var r = Rows.FirstOrDefault(x => x.Song.Id == id); if (r is null) continue;
                if (bpm is int b && r.Bpm != b) { r.Bpm = b; if (!r.BpmArrived && !r.Anomaly && job.Status != "cancelled") { r.Ticked = true; } r.BpmArrived = true; }
            }
            RowsChanged();
        });
        _ = job.Run();
    }

    private void StartIntros(List<Song> scope)
    {
        var withFile = scope.Where(s => s.FilePath.Length > 0).ToList();
        var work = withFile.Where(s => OptRedo || s.IntroDurationMs is null or <= 0).Select(s => (s.Id, s.Title, s.FilePath)).ToList();
        var byId = scope.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
        if (withFile.Count == 0) { Notes.Add("Intro detection: no songs with file paths."); return; }
        if (work.Count == 0) { Notes.Add($"Intro detection: all {withFile.Count} selected songs already have an intro. Tick \"Re-analyse all songs\" to detect them again."); return; }
        if (work.Count < withFile.Count) Notes.Add($"Intro detection: {withFile.Count - work.Count} songs already have an intro and were skipped.");
        if (IntroJob.Busy) { Notes.Add("Intro error: The intro detector is busy. Try again in a few minutes."); return; }
        // Detected intros are saved to the library and written into each WAV's CART chunk straight away, with no prompt.
        var job = new IntroJob(_main.State.Intros, work, IntroModel, writeCart: true, _main.State.Settings.MusicFolder);
        _introJob = job; _main.State.ActiveIntroJob = job; _bgPending++; var gen = _runGen;
        IntroTotal = job.Total; IntroDone = 0; IntroStatus = "running";
        job.Changed += () => OnUi(() =>
        {
            if (job != _introJob) return;
            IntroDone = job.Completed; IntroStatus = job.Status; IntroFraction = job.IsRunning ? job.Fraction : 0;
            if (job.IsRunning) return;
            _introJob = null;   // the first finished notification handles the job; later ones for it are ignored
            if (job.Status == "done")
            {
                List<IntroJob.ItemResult> ok; lock (job.Results) ok = job.Results.Where(r => r.Status == "ok" && r.IntroMs is int).ToList();
                _ = Task.Run(() =>
                {
                    AiApplyService.IntroApplyResult? applied = null;
                    try { applied = _main.State.AiApply.ApplyIntros(_main.Tenant, ok.Select(r => new AiApplyService.IntroEntry(r.SongId, r.IntroMs!.Value)).ToList(), true, _main.State.Settings.MusicFolder, keepLibraryValueWhenCartFails: true); }
                    catch (Exception e) { OnUi(() => Notes.Add("Intro error: " + e.Message)); }
                    OnUi(() =>
                    {
                        if (gen != _runGen) return;   // a newer run started meanwhile
                        var saved = applied?.Applied ?? 0;
                        if (applied is null) _bgFailure = "intro save failed: " + string.Join(" ", Notes.Where(n => n.StartsWith("Intro error")));
                        _introSummary = $"{saved} intro{(saved == 1 ? "" : "s")} saved" + (applied is { CartWrites: > 0 } ? $", {applied.CartWrites} written to CART" : "")
                            + (applied is { Errors.Count: > 0 } ? $" ({applied.Errors.Count} not fully saved: {applied.Errors[0]})" : "");
                        List<IntroJob.ItemResult> all; lock (job.Results) all = job.Results.ToList();
                        foreach (var r in all)
                        {
                            byId.TryGetValue(r.SongId, out var sg);
                            // the save failed as a whole (applied is null) or this song had a detected intro: only a whole failure is certain per song
                            var kind = r.Status == "ok" && r.IntroMs is int ? (applied is null ? "refused" : "saved") : "silent";
                            var detail = kind == "saved" ? $"Intro {Mmss(r.IntroMs!.Value)} · saved to the library" + (sg is not null && AudioFormats.IsWav(sg.FilePath) ? " and the CART chunk" : "")
                                : kind == "refused" ? "not saved: the save failed" : (r.Reason.Length > 0 ? r.Reason : "no intro found");
                            _bgRows.Add(new BgResultRow(sg?.Title ?? r.Title, sg?.Artist?.Name ?? "", kind, detail));
                        }
                        if (!BackgroundOnly) { Notes.Add(_introSummary + "."); OnPropertyChanged(nameof(HasNotes)); }
                        _bgPending--; TryFinishBackground();
                    });
                });
            }
            else { _bgFailure = job.Error is not null ? "Intro error: " + job.Error : "Intro detection " + job.Status; _bgPending--; TryFinishBackground(); }
        });
        _ = job.Run();
    }

    private void StartEom(List<Song> scope)
    {
        var folder = _main.State.Settings.MusicFolder;
        var withFile = scope.Where(s => s.FilePath.Length > 0).ToList();
        var work = withFile.Where(s => OptRedo || s.SeguePointMs <= 0).Select(s => (s.Id, AudioPaths.ResolveAudioFile(s.FilePath, folder) ?? s.FilePath))
            .GroupBy(w => w.Item2.Replace('/', (char)92).ToLowerInvariant()).Select(g => g.First()).ToList();   // songs that share one file are done once, not in parallel
        if (withFile.Count == 0) { Notes.Add("EOM detection: no songs with file paths."); return; }
        if (work.Count == 0) { Notes.Add($"EOM detection: all {withFile.Count} selected songs already have an EOM, so none were changed. Tick \"Re-analyse all songs\" to detect them again."); return; }
        if (work.Count < withFile.Count) Notes.Add($"EOM detection: {withFile.Count - work.Count} songs already have an EOM and are left as they are.");
        var songsById = scope.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
        var job = new EomJob(_main.State.Db, _main.Tenant, work, _main.State.Preferences.EomThresholdDb, folder, OptRedo);
        _eomJob = job; _bgPending++;
        EomTotal = job.Total; EomDone = 0; EomStatus = "running";
        job.Changed += () => OnUi(() =>
        {
            if (job != _eomJob) return;
            EomDone = job.Completed; EomStatus = job.Status;
            if (job.IsRunning) return;
            _eomJob = null;
            if (job.Status == "done")
            {
                int set = job.Results.Count(r => r.Value is not null), missed = job.Results.Count - set - job.Kept - job.Refused;
                var notes = job.CartNotes.ToList();
                var text = $"EOM set on {set} song{(set == 1 ? "" : "s")}" + (job.CartWritten > 0 ? $", {job.CartWritten} written to CART" : "")
                    + (job.Kept > 0 ? $"; {job.Kept} already had an EOM and were left alone" : "")
                    + (job.Refused > 0 ? $"; {job.Refused} not saved (the EOM fell outside the song length in the library, or the save failed)" : "")
                    + (missed > 0 ? $"; {missed} had no audio louder than {job.LevelDb:0} dB or could not be read" : "")
                    + (notes.Count > 0 ? $"; {notes.Count} CART not written (library only), e.g. {notes[0]}" : "");
                _eomSummary = text;
                foreach (var (id, o) in job.Outcomes)
                {
                    songsById.TryGetValue(id, out var sg);
                    var detail = o.Kind switch
                    {
                        "saved" => $"EOM {Mmss(o.Ms ?? 0)}" + (o.PreviousMs > 0 ? $" (was {Mmss(o.PreviousMs)})" : "") + (o.Note is null ? " · saved to the library" + (sg is not null && AudioFormats.IsWav(sg.FilePath) ? " and the CART chunk" : "") : $" · saved to the library; CART not written: {o.Note}"),
                        "kept" => "already had an EOM, left alone",
                        "refused" => "not saved: " + (o.Note ?? "the save failed"),
                        _ => $"no audio louder than {job.LevelDb:0} dB, or the file could not be read",
                    };
                    _bgRows.Add(new BgResultRow(sg?.Title ?? id, sg?.Artist?.Name ?? "", o.Kind, detail));
                }
                if (!BackgroundOnly) Notes.Add(text + ".");
                OnPropertyChanged(nameof(HasNotes));
            }
            else _bgFailure = job.Error is not null ? "EOM error: " + job.Error : "EOM detection " + job.Status;
            _bgPending--; TryFinishBackground();
        });
        _ = job.Run();
    }

    /// <summary>When only background jobs were ticked and all are finished: report and return to the Songs list, or say what went wrong.</summary>
    private void TryFinishBackground()
    {
        if (!BackgroundOnly || Phase != "loading" || _bgPending > 0) return;
        var parts = new[] { _introSummary, _eomSummary }.Where(x => !string.IsNullOrEmpty(x)).ToList();
        if (parts.Count > 0)
        {
            // stay on this page: the result list is how the user sees that the values were really saved
            foreach (var r in _bgRows.OrderBy(r => r.Kind == "saved" ? 0 : 1).ThenBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase)) BgResults.Add(r);
            OnPropertyChanged(nameof(HasBgResults));
            DoneText = "✓ " + string.Join(" · ", parts) + (_bgFailure is null ? "" : " · " + _bgFailure)
                + (Notes.Count > 0 ? "\n" + string.Join(" ", Notes) : "");   // e.g. how many songs were skipped because they already had a value
            Phase = "done";
            return;
        }
        Phase = "setup"; Error = _bgFailure ?? string.Join(" ", Notes);
    }

    [RelayCommand] private void CancelLoading() { Phase = "setup"; _cts?.Cancel(); _introJob?.Cancel(); _eomJob?.Cancel(); _bpmJob?.Cancel(); }
    [RelayCommand] private void CancelEom() { _eomJob?.Cancel(); EomStatus = "cancelled"; }
    [RelayCommand] private void CancelBpm() { _bpmJob?.Cancel(); BpmStatus = "cancelled"; BpmTotal = 0; }
    [RelayCommand] private void CancelIntros() { _introJob?.Cancel(); IntroStatus = "cancelled"; }

    // ── Review ────────────────────────────────────────────────────────────────

    [RelayCommand] private void ShowTab(string tab) => Tab = tab;

    private void ApplyTab()
    {
        Visible.Clear();
        IEnumerable<ReviewRow> q = Rows;
        q = Tab switch { "high" => q.Where(r => r.Confidence == "high"), "medium" => q.Where(r => r.Confidence == "medium"), "low" => q.Where(r => r.Confidence == "low"), "none" => q.Where(r => r.NoMatch), _ => q };
        foreach (var r in q) Visible.Add(r);
    }

    [RelayCommand] private void TickHigh() { foreach (var r in Rows) r.Ticked = r.Confidence == "high" && r.Override?.Id is not null; }
    [RelayCommand] private void TickHighMed() { foreach (var r in Rows) r.Ticked = r.Confidence is "high" or "medium" && r.Override?.Id is not null; }
    [RelayCommand] private void TickAll() { foreach (var r in Rows) r.Ticked = true; }
    [RelayCommand] private void TickNone() { foreach (var r in Rows) r.Ticked = false; }
    [RelayCommand] private void ToggleVisible(bool on) { foreach (var r in Visible) r.Ticked = on; }
    [RelayCommand] private void ToggleNewCat() { ShowNewCat = !ShowNewCat; NewCatMessage = ""; }

    [RelayCommand]
    private async Task CreateCat()
    {
        if (!CanCreateCat) return;
        try
        {
            var cat = new Category { Name = NewCatName.Trim(), ShortCode = NewCatCode.Trim().ToUpperInvariant(), Color = NewCatColor, CategoryTypeValue = CategoryType.Music, IsActive = true, RestPeriodMinutes = 240, SchedulingOrder = 0 };
            await Task.Run(() => _main.State.Library.CreateCategory(_main.Tenant, cat));
            _musicCats.Add(cat); _allCats.Add(cat);
            OverrideChoices.Add(new CategoryChoice(cat.Id, $"{cat.ShortCode} — {cat.Name}"));
            NewCatMessage = $"✓ Created \"{cat.ShortCode}\""; NewCatName = ""; NewCatCode = "";
        }
        catch (Exception e) { NewCatMessage = "Error: " + e.Message; }
    }

    [RelayCommand] private void Rerun() { Phase = "setup"; Error = null; }

    [RelayCommand]
    private Task Close() => _main.Navigate("library");

    [RelayCommand]
    private async Task SaveList()
    {
        var path = await Dialogs.SaveFileAsync("Save List", $"ai-song-analyzer-{DateTime.Now:yyyy-MM-dd}.csv", new[] { Dialogs.CsvType });
        if (path is null) return;
        var sb = new StringBuilder();
        string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
        var head = new List<string> { "Title", "Artist" };
        if (OptCategory) head.AddRange(new[] { "AI Suggestion", "Override", "Confidence", "Reason" });
        if (OptBpm) head.Add("BPM"); if (OptIntros) head.Add("Intro"); head.Add("Accept");
        sb.AppendLine(string.Join(",", head));
        foreach (var r in Rows)
        {
            var cells = new List<string> { Q(r.Title), Q(r.Artist) };
            if (OptCategory) cells.AddRange(new[] { r.SuggestedCode ?? "", _musicCats.FirstOrDefault(c => c.Id == r.Override?.Id)?.ShortCode ?? "", r.Confidence, Q(r.Reason) });
            if (OptBpm) cells.Add(r.Bpm?.ToString() ?? ""); if (OptIntros) cells.Add(r.Song.IntroDurationMs?.ToString() ?? ""); cells.Add(r.Ticked ? "yes" : "no");
            sb.AppendLine(string.Join(",", cells));
        }
        try { await File.WriteAllTextAsync(path, sb.ToString()); Flash("List saved."); } catch (Exception e) { ApplyError = e.Message; }
    }

    [RelayCommand]
    private async Task Apply()
    {
        if (!CanApply) return;
        Applying = true; ApplyError = null;
        try
        {
            var t = _main.Tenant;
            var changes = Rows.Where(r => r.Ticked).Select(r => new AiApplyService.Change(r.Song.Id,
                OptCategory && r.Override?.Id is not null ? r.Override.Id : null, OptBpm && r.Bpm > 0 ? r.Bpm : null, ShowKeyCol && !string.IsNullOrEmpty(r.Key) ? r.Key : null,
                OptGender && !string.IsNullOrEmpty(r.Gender) ? r.Gender : null))
                .Where(c => c.CategoryId is not null || c.Bpm is not null || c.Key is not null || c.Gender is not null).ToList();
            int updated = 0;
            if (changes.Count > 0) updated = await Task.Run(() => _main.State.AiApply.Apply(t, changes));
            if (!OptTitles) { await Finished($"✓ Applied {ApplyCount} update(s)"); return; }
            var songChanges = Rows.Where(r => r.Ticked && r.TitleChanged).Select(r => new AiApplyService.SongChange(r.Song.Id, r.NewTitle)).ToList();
            var artistChanges = Rows.Where(r => r.Ticked && r.ArtistChanged && r.ArtistId.Length > 0).GroupBy(r => r.ArtistId).Select(g => new AiApplyService.ArtistChange(g.Key, g.Last().NewArtist)).ToList();
            if (artistChanges.Count > 0)
            {
                var collisions = await Task.Run(() => _main.State.AiApply.Preflight(t, artistChanges));
                if (collisions.Count > 0) { Collisions = collisions; Collision = true; _pendingSong = songChanges; _pendingArtist = artistChanges; return; }
            }
            await FinishNormalize(songChanges, artistChanges);
        }
        catch (Exception e) { ApplyError = e.Message; }
        finally { Applying = false; }
    }

    private List<AiApplyService.SongChange> _pendingSong = new();
    private List<AiApplyService.ArtistChange> _pendingArtist = new();

    private async Task FinishNormalize(List<AiApplyService.SongChange> songChanges, List<AiApplyService.ArtistChange> artistChanges)
    {
        var res = await Task.Run(() => _main.State.AiApply.ApplyNormalization(_main.Tenant, songChanges, artistChanges));
        var extra = res.MergedArtists > 0 || res.OrphansRemoved > 0 ? $" ({res.MergedArtists} merged, {res.OrphansRemoved} orphans removed)" : "";
        // the library now has the new titles and artist names: the audio files' chunks follow
        if (res.SongIdsToSync is { Count: > 0 } sync) await ChunkSyncUi.RunAsync(_main, sync);
        await Finished($"✓ Applied {ApplyCount} update(s){extra}");
    }

    /// <summary>Applied: go back to the Songs list and report there, so nothing has to be closed by hand.</summary>
    private async Task Finished(string text)
    {
        DoneText = text;
        _main.ShowTransient(text);                                   // first, so the result is shown even if the page change fails
        if (_main.Page == "ai")
        {
            try { await _main.Navigate("library"); }   // straight back to the Songs list: nothing to click
            catch (Exception e) { _main.AddNotice("Could not open the Songs list: " + e.Message); }
        }
        if (_main.Page != "ai") { Phase = "setup"; Rows.Clear(); Visible.Clear(); Notes.Clear(); OnPropertyChanged(nameof(HasNotes)); RowsChanged(); return; }   // left the page: it starts clean next time
        Phase = "done";   // only when the page could not be left does the finished panel (with its Back to Songs button) show
    }

    [RelayCommand] private void CancelMerge() { Collision = false; }

    [RelayCommand]
    private async Task MergeAndApply()
    {
        Collision = false; Applying = true;
        try
        {
            var merged = _pendingArtist.Select(a => { var col = Collisions.FirstOrDefault(c => c.SourceArtistId == a.ArtistId); return col?.TargetArtistId is not null ? a with { MergeInto = col.TargetArtistId } : a; }).ToList();
            await FinishNormalize(_pendingSong, merged);
        }
        catch (Exception e) { ApplyError = e.Message; }
        finally { Applying = false; }
    }

    public string CollisionText => string.Join("\n", Collisions.Select(c => $"{c.SourceName} → {c.TargetName} ({c.SongsToMerge} song(s) will merge)"));
    partial void OnCollisionsChanged(List<AiApplyService.Collision> value) => OnPropertyChanged(nameof(CollisionText));
}
