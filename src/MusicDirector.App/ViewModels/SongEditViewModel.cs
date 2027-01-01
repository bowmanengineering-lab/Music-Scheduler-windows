using MusicDirector.Core.Ai;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

public sealed record NamedChoice(string Id, string Label);

/// <summary>The song editor (SongEditModal) and the "New Song" form.</summary>
public sealed partial class SongEditViewModel : ViewModelBase
{
    public static readonly string[] Tempos = { "slow", "medium_slow", "medium", "medium_fast", "fast" };
    public static readonly string[] Moods = { "upbeat", "neutral", "melancholy", "intense", "romantic" };
    public static readonly string[] Genders = { "", "male", "female", "group", "duet", "instrumental" };
    public static readonly string[] Keys = { "", "C", "C#", "Db", "D", "D#", "Eb", "E", "F", "F#", "Gb", "G", "G#", "Ab", "A", "A#", "Bb", "B",
        "Cm", "C#m", "Dbm", "Dm", "D#m", "Ebm", "Em", "Fm", "F#m", "Gbm", "Gm", "G#m", "Abm", "Am", "A#m", "Bbm", "Bm" };

    private readonly MainViewModel _main;
    private readonly string? _songId;
    private Song? _original;
    private string _origDurationText = "", _origIntroText = "";

    private readonly IReadOnlyList<string> _nav;
    public MainViewModel Main => _main;
    public IReadOnlyList<string> NavIds => _nav;

    /// <summary>navIds: the songs Back and Next walk through (the Songs list as filtered and sorted, or a log's songs).</summary>
    public SongEditViewModel(MainViewModel main, string? songId, IReadOnlyList<string>? navIds = null)
    {
        _main = main; _songId = songId; _nav = navIds ?? Array.Empty<string>();
        _navIndex = songId is null ? -1 : _nav.ToList().IndexOf(songId);
    }

    // ── Back / Next: save this song, then open the neighbour in the same window ──
    private readonly int _navIndex;
    public bool HasNav => _navIndex >= 0 && _nav.Count > 1;
    public bool CanBack => _navIndex > 0;
    public bool CanNext => _navIndex >= 0 && _navIndex < _nav.Count - 1;
    public string NavLabel => HasNav ? $"{_navIndex + 1} of {_nav.Count}" : "";
    /// <summary>Raised with the id of the song to show next, after this one has been saved.</summary>
    public event Action<string>? NavigateRequested;
    /// <summary>True once any song was saved through Back / Next (the list behind the window must refresh).</summary>
    public bool SavedWhileNavigating { get; private set; }

    [RelayCommand]
    private Task Back() => GoAsync(_navIndex - 1);
    [RelayCommand]
    private Task Next() => GoAsync(_navIndex + 1);

    private async Task GoAsync(int index)
    {
        if (!HasNav || index < 0 || index >= _nav.Count || Saving) return;
        // Save only what was edited; a song that failed to load (deleted meanwhile) has nothing to save.
        // A problem in the form stays on screen and nothing moves.
        if (_original is not null && HasUnsavedChanges)
        {
            if (!await SaveAsync()) return;
            SavedWhileNavigating = true;
        }
        NavigateRequested?.Invoke(_nav[index]);
    }

    public bool IsNew => _songId is null;
    public string Heading => IsNew ? "New Song" : (Title.Length > 0 ? Title : "Edit Song");
    public string SaveLabel => Saving ? "Saving…" : IsNew ? "Create" : "Save";
    public AudioPlayer Player => AudioPlayer.Instance;

    public ObservableCollection<NamedChoice> ArtistChoices { get; } = new();
    /// <summary>Other artists on this song (duets, features). Separation protects each of them like the main artist.</summary>
    public ObservableCollection<NamedChoice> SecondaryArtists { get; } = new();
    public bool HasSecondaryArtists => SecondaryArtists.Count > 0;
    /// <summary>The artists the secondary-artist search box offers (everyone, without the empty "-- select --" entry).</summary>
    public ObservableCollection<NamedChoice> SecondaryChoices { get; } = new();
    /// <summary>What the Artist box holds. A name that is not in the library yet is created when the song is saved.</summary>
    [ObservableProperty] private string _artistText = "";
    private bool _syncingArtist;
    [ObservableProperty] private NamedChoice? _secondaryToAdd;
    [ObservableProperty] private string _secondarySearch = "";
    /// <summary>Width every entry of the artist drop-down gets: the widest name, so the list does not resize while it is scrolled.</summary>
    [ObservableProperty] private double _secondaryDropWidth = 280;

    private static double WidestName(IEnumerable<string> names)
    {
        double widest = 0;
        foreach (var n in names)
        {
            if (n.Length == 0) continue;
            var ft = new Avalonia.Media.FormattedText(n, System.Globalization.CultureInfo.CurrentCulture, Avalonia.Media.FlowDirection.LeftToRight, Avalonia.Media.Typeface.Default, 14, Avalonia.Media.Brushes.Black);
            widest = Math.Max(widest, ft.Width);
        }
        return widest;
    }
    public ObservableCollection<NamedChoice> CategoryChoices { get; } = new();
    public ObservableCollection<string> Keywords { get; } = new();
    public List<DaypartRestriction> Dayparts { get; private set; } = new();
    // Each list includes the song's current value, so a legacy value the web wrote still shows and is kept
    public List<string> TempoChoices => WithCurrent(Tempos, Tempo); public List<string> MoodChoices => WithCurrent(Moods, Mood);
    public List<string> GenderChoices => WithCurrent(Genders, Gender); public List<string> KeyChoices => WithCurrent(Keys, Key);
    private static List<string> WithCurrent(string[] list, string cur) { var l = list.ToList(); if (cur is not null && !l.Contains(cur)) l.Add(cur); return l; }
    // A ComboBox pushes null when its item vanishes; never let that reach the model
    partial void OnTempoChanged(string? oldValue, string newValue) { if (newValue is null) Tempo = oldValue ?? "medium"; }
    partial void OnMoodChanged(string? oldValue, string newValue) { if (newValue is null) Mood = oldValue ?? "neutral"; }
    partial void OnGenderChanged(string? oldValue, string newValue) { if (newValue is null) Gender = oldValue ?? ""; }
    partial void OnKeyChanged(string? oldValue, string newValue) { if (newValue is null) Key = oldValue ?? ""; }

    [ObservableProperty] private bool _loading = true;
    [ObservableProperty] private bool _saving;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private NamedChoice? _artist;
    [ObservableProperty] private NamedChoice? _category;
    [ObservableProperty] private string _album = "";
    [ObservableProperty] private int _releaseYear;
    [ObservableProperty] private string _durationText = "";
    [ObservableProperty] private string _introText = "";
    [ObservableProperty] private string _cutId = "";
    [ObservableProperty] private string _automationCategory = "";
    [ObservableProperty] private string _filePath = "";
    [ObservableProperty] private string _tempo = "medium";
    [ObservableProperty] private int _bpm;
    [ObservableProperty] private int _energy = 5;
    [ObservableProperty] private string _mood = "neutral";
    [ObservableProperty] private string _endStyle = "";
    [ObservableProperty] private string _syncStyle = "";
    public List<NamedChoice> SyncChoices { get; } = new() { new("", "(none)"), new("soft", "Soft  *"), new("hard", "Hard  #"), new("reset", "Reset  .") };
    public List<NamedChoice> EndStyleChoices { get; } = new() { new("", "(not set)"), new("F", "F — fade"), new("C", "C — cold"), new("!", "!") };
    [ObservableProperty] private string _gender = "";
    [ObservableProperty] private string _key = "";
    [ObservableProperty] private string _newKeyword = "";
    [ObservableProperty] private string _notes = "";
    [ObservableProperty] private bool _isActive = true;
    [ObservableProperty] private bool _isHoldback;
    [ObservableProperty] private bool _hasDayparts;
    [ObservableProperty] private bool _hasFile;
    [ObservableProperty] private bool _durationInvalid;
    [ObservableProperty] private bool _introInvalid;
    // Waveform editor: the intro and EOM (segue point) in ms, kept in step with the text boxes
    [ObservableProperty] private int? _introMsValue;
    [ObservableProperty] private int? _eomMs;
    [ObservableProperty] private string? _resolvedPath;
    private bool _syncingIntro;
    public bool HasAudioFile => ResolvedPath is not null;
    /// <summary>Only WAV files carry a CART chunk; an MP3's intro and EOM live in the database alone.</summary>
    /// <summary>Write the given timers (null or 0 = leave that one) into the file's CART chunk, through the same checks as the other CART writers.</summary>
    private List<string> WriteTimers(Song song, int? introMs, int? eomMs, bool text = false)
    {
        var problems = new List<string>();
        using var c = _main.State.Db.Open();
        var (path, why) = AiApplyService.CartWriteTarget(c, song, _main.State.Settings.MusicFolder);
        if (path is null) { problems.Add(why); return problems; }
        var seed = AiApplyService.SeedFor(c, song);
        if (introMs is int im && im > 0) { var r = RiffParser.WriteCartIntroMs(path, im, seed); if (!r.Ok && !r.Detail.Contains("no CART chunk")) problems.Add("intro (INT): " + r.Detail); }
        if (eomMs is int em && em > 0) { var r = RiffParser.WriteCartSegueMs(path, em, seed: seed); if (!r.Ok && !r.Detail.Contains("no CART chunk")) problems.Add("EOM (SEG): " + r.Detail); }
        if (text)
        {
            var ens = RiffParser.EnsureChunks(path, seed);   // a file with no CART or SCOT chunk gets one
            if (ens.Problem is not null) problems.Add(ens.Problem);
            var artistName = MusicDirector.Core.Data.Db.Rows(c, "SELECT name FROM artists WHERE id = @id", new { id = song.ArtistId }).FirstOrDefault()?[0]?.ToString() ?? "";
            var r = RiffParser.WriteTextFields(path, song.Title, artistName, song.CutId, song.ReleaseYear);
            if (!r.Ok && !r.Detail.Contains("no CART or SCOT")) problems.Add("title / artist: " + r.Detail);
        }
        return problems;
    }

    /// <summary>Off only in the smoke test, which edits songs that point at real audio files.</summary>
    internal static bool CartWritesEnabled = true;

    public bool CanWriteCart => ResolvedPath is string p && Core.Scanner.AudioFormats.IsWav(p);
    partial void OnResolvedPathChanged(string? value) { OnPropertyChanged(nameof(HasAudioFile)); OnPropertyChanged(nameof(CanWriteCart)); }
    partial void OnIntroMsValueChanged(int? value)
    {
        if (_syncingIntro) return;
        _syncingIntro = true;
        try { IntroText = value is int ms ? (ms % 1000 == 0 ? DurText(ms) : $"{ms / 60000}:{ms / 1000 % 60:00}.{ms % 1000 / 100}") : ""; }
        finally { _syncingIntro = false; }
    }

    public bool HasKeywords => Keywords.Count > 0;
    public bool HasAudio => HasFile && !IsNew;
    public string PlayGlyph => Player.IsPlaying && Player.NowPlayingId == _songId ? "⏸" : "▶";
    public Controls.TransportKind PlayKind => Player.IsPlaying && Player.NowPlayingId == _songId ? Controls.TransportKind.Pause : Controls.TransportKind.Play;

    partial void OnTitleChanged(string value) => OnPropertyChanged(nameof(Heading));
    partial void OnSavingChanged(bool value) => OnPropertyChanged(nameof(SaveLabel));
    partial void OnFilePathChanged(string value)
    {
        HasFile = value.Trim().Length > 0; OnPropertyChanged(nameof(HasAudio));
        ResolvedPath = AudioPaths.ResolveAudioFile(value, _main.State.Settings.MusicFolder);
    }
    partial void OnDurationTextChanged(string value) { try { Converters.Fmt.ParseTimeMs(value); DurationInvalid = false; } catch { DurationInvalid = true; } }
    partial void OnIntroTextChanged(string value)
    {
        int? ms = null;
        try { ms = Converters.Fmt.ParseTimeMs(value); IntroInvalid = false; } catch { IntroInvalid = true; return; }
        if (_syncingIntro) return;
        _syncingIntro = true;
        try { IntroMsValue = ms; } finally { _syncingIntro = false; }
    }

    private void OnPlayerChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AudioPlayer.IsPlaying) or nameof(AudioPlayer.NowPlayingId)) { OnPropertyChanged(nameof(PlayGlyph)); OnPropertyChanged(nameof(PlayKind)); }
    }

    /// <summary>The window closed: stop following the (singleton) player so this view model can be collected.</summary>
    public void Detach() => Player.PropertyChanged -= OnPlayerChanged;

    public override Task OnActivatedAsync()
    {
        Player.PropertyChanged -= OnPlayerChanged; Player.PropertyChanged += OnPlayerChanged;
        return RunAsync(() =>
        {
            var t = _main.Tenant;
            var artists = _main.State.Library.ListArtists(t);
            var cats = _main.State.Library.ListCategories(t);
            Song? song = _songId is null ? null : _main.State.Library.GetSong(t, _songId);
            if (_songId is not null && song is null) throw new NotFoundException("Song not found");
            OnUi(() =>
            {
                ArtistChoices.Clear(); ArtistChoices.Add(new NamedChoice("", "-- select --"));
                foreach (var a in artists) ArtistChoices.Add(new NamedChoice(a.Id, a.Name));
                SecondaryChoices.Clear(); foreach (var a in artists) SecondaryChoices.Add(new NamedChoice(a.Id, a.Name));
                SecondaryDropWidth = Math.Clamp(WidestName(artists.Select(a => a.Name)) * 1.1 + 28, 280, 700);
                CategoryChoices.Clear(); CategoryChoices.Add(new NamedChoice("", "-- select --"));
                foreach (var c in cats) CategoryChoices.Add(new NamedChoice(c.Id, c.Name));
                if (song is not null) Fill(song);
                else { Artist = ArtistChoices[0]; Category = CategoryChoices[0]; }
                Loading = false;
            });
        });
    }

    private static string DurText(int ms)
    {
        var s = ms / 1000;
        return s >= 3600 ? $"{s / 3600}:{s % 3600 / 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
    }

    private void Fill(Song s)
    {
        _original = s;
        Title = s.Title; Album = s.Album; ReleaseYear = s.ReleaseYear; CutId = s.CutId; AutomationCategory = s.AutomationCategory; FilePath = s.FilePath;
        Tempo = s.Tempo ?? "medium"; Bpm = s.Bpm; Energy = s.Energy; Mood = s.Mood ?? "neutral"; EndStyle = s.EndStyle ?? ""; SyncStyle = s.SyncStyle ?? ""; Gender = s.Gender ?? ""; Key = s.Key ?? ""; Notes = s.Notes; IsActive = s.IsActive; IsHoldback = s.IsHoldback;
        foreach (var p in new[] { nameof(TempoChoices), nameof(MoodChoices), nameof(GenderChoices), nameof(KeyChoices) }) OnPropertyChanged(p);
        Artist = ArtistChoices.FirstOrDefault(a => a.Id == s.ArtistId) ?? ArtistChoices[0];
        SecondaryArtists.Clear();
        foreach (var id in s.SecondaryArtistIds) if (ArtistChoices.FirstOrDefault(a => a.Id == id) is { } sec && sec.Id != s.ArtistId) SecondaryArtists.Add(sec);
        OnPropertyChanged(nameof(HasSecondaryArtists));
        Category = CategoryChoices.FirstOrDefault(c => c.Id == s.CategoryId) ?? CategoryChoices[0];
        DurationText = _origDurationText = s.DurationMs > 0 ? DurText(s.DurationMs) : "";
        IntroText = _origIntroText = s.IntroDurationMs is int im ? DurText(im) : "";
        _syncingIntro = true; IntroMsValue = s.IntroDurationMs; _syncingIntro = false;
        EomMs = s.SeguePointMs > 0 ? s.SeguePointMs : null;
        Keywords.Clear(); foreach (var k in s.Keywords) Keywords.Add(k);
        Dayparts = s.DaypartRestrictions.Select(d => new DaypartRestriction { Day = d.Day, Hour = d.Hour }).ToList();
        HasDayparts = Dayparts.Count > 0; OnPropertyChanged(nameof(HasKeywords)); OnPropertyChanged(nameof(Dayparts));
        _baseline = FormSignature();
    }

    // What the form held when it was loaded or last saved, so Back/Next saves only when something changed.
    private string _baseline = "";
    private string FormSignature() => string.Join("\u001f", new object?[]
    {
        Title, Artist?.Id, MusicDirector.Core.Services.LibraryService.ArtistNameKey(ArtistText), string.Join("|", SecondaryArtists.Select(a => a.Id)), Category?.Id, Album, ReleaseYear, DurationText, IntroText, IntroMsValue, EomMs, CutId, AutomationCategory, FilePath,
        Tempo, Bpm, Energy, Mood, EndStyle, SyncStyle, Gender, Key, Notes, IsActive, IsHoldback, string.Join("|", Keywords),
        string.Join("|", Dayparts.Select(d => $"{d.Day}/{d.Hour}").OrderBy(x => x)),
    });
    public bool HasUnsavedChanges => _original is not null && FormSignature() != _baseline;

    public void DaypartsChanged() => HasDayparts = Dayparts.Count > 0;

    [RelayCommand] private void ClearDayparts() { Dayparts.Clear(); HasDayparts = false; OnPropertyChanged(nameof(Dayparts)); DaypartsReset?.Invoke(); }
    public event Action? DaypartsReset;

    [RelayCommand]
    private void AddKeyword()
    {
        var k = NewKeyword.Trim().ToLowerInvariant();
        if (k.Length > 0 && !Keywords.Contains(k)) Keywords.Add(k);
        NewKeyword = ""; OnPropertyChanged(nameof(HasKeywords));
    }

    [RelayCommand]
    private void AddSecondaryArtist()
    {
        var pick = SecondaryToAdd;
        if (pick is null || pick.Id.Length == 0) return;
        if (pick.Id != Artist?.Id && !SecondaryArtists.Any(a => a.Id == pick.Id)) { SecondaryArtists.Add(pick); OnPropertyChanged(nameof(HasSecondaryArtists)); }
        // ready for the next one: cleared after the box has finished committing its own pick, or its text could come back
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { SecondaryToAdd = null; SecondarySearch = ""; });
    }

    partial void OnSecondaryToAddChanged(NamedChoice? value) { if (value is not null) AddSecondaryArtist(); }   // picking an artist adds it: no extra click

    [RelayCommand] private void RemoveSecondaryArtist(NamedChoice a) { SecondaryArtists.Remove(a); OnPropertyChanged(nameof(HasSecondaryArtists)); }

    /// <summary>Choosing a secondary artist as the main one takes it out of the secondary list.</summary>
    partial void OnArtistChanged(NamedChoice? value)
    {
        if (!_syncingArtist)
        {
            _syncingArtist = true;
            ArtistText = value is null || value.Id.Length == 0 ? "" : value.Label;
            _syncingArtist = false;
        }
        if (_syncingArtist) return;   // typing in the Artist box: Save drops a main artist from the secondary list
        var dup = SecondaryArtists.FirstOrDefault(a => a.Id == value?.Id);
        if (dup is not null) { SecondaryArtists.Remove(dup); OnPropertyChanged(nameof(HasSecondaryArtists)); }
    }

    /// <summary>Typing an artist that is in the library selects it (any capitals); anything else leaves the choice empty until Save creates it.</summary>
    partial void OnArtistTextChanged(string value)
    {
        if (_syncingArtist || ArtistChoices.Count == 0) return;
        var key = MusicDirector.Core.Services.LibraryService.ArtistNameKey(value);
        var clean = MusicDirector.Core.Services.LibraryService.CleanArtistName(value);
        var match = key.Length == 0 ? null
            : ArtistChoices.Skip(1).FirstOrDefault(a => a.Label == clean)
              ?? ArtistChoices.Skip(1).FirstOrDefault(a => MusicDirector.Core.Services.LibraryService.ArtistNameKey(a.Label) == key);
        _syncingArtist = true;
        Artist = match ?? ArtistChoices[0];
        _syncingArtist = false;
    }

    [RelayCommand] private void RemoveKeyword(string k) { Keywords.Remove(k); OnPropertyChanged(nameof(HasKeywords)); }

    [RelayCommand]
    private async Task BrowseFile()
    {
        var p = await Dialogs.PickFileAsync("Select Audio File", new[] { Dialogs.AudioType }, FilePath.Length > 0 ? FilePath : _main.State.Settings.MusicFolder);
        if (p is not null) FilePath = p;
    }

    [RelayCommand]
    private void TogglePlay()
    {
        if (_songId is null) return;
        if (Player.NowPlayingId == _songId && Player.DurationSeconds > 0) { Player.Pause(); { OnPropertyChanged(nameof(PlayGlyph)); OnPropertyChanged(nameof(PlayKind)); }; return; }
        var path = AudioPaths.ResolveAudioFile(FilePath, _main.State.Settings.MusicFolder);
        if (path is null) { Error = "Audio file not found."; return; }
        Player.Play(path, _songId, Title);
        if (Player.Error is string e) Error = e;
        { OnPropertyChanged(nameof(PlayGlyph)); OnPropertyChanged(nameof(PlayKind)); };
    }

    public void StopIfOurs() { if (Player.NowPlayingId == _songId) Player.Stop(); }

    /// <summary>Validate and save; true when the dialog may close.</summary>
    public async Task<bool> SaveAsync()
    {
        if (Saving) return false;      // one save at a time (Save clicked during a Back/Next save, key repeat)
        Error = null;
        int durMs; int? introMs;
        try
        {
            durMs = DurationText.Trim() == _origDurationText && _original is not null ? _original.DurationMs : (Converters.Fmt.ParseTimeMs(DurationText) ?? 0);
            // the waveform marker and the text box are kept in step; the marker value is the truth
            introMs = IntroInvalid ? throw new FormatException() : IntroMsValue;
            if (IntroText.Trim() == _origIntroText && _original is not null && introMs == _original.IntroDurationMs) introMs = _original.IntroDurationMs;
        }
        catch (FormatException) { Error = "Times must look like 45, 3:45 or 1:02:03."; return false; }
        if (EomMs is int eomCheck && durMs > 0 && eomCheck > durMs) { Error = "The EOM must be inside the song."; return false; }
        if (durMs > 0 && introMs is int i && i >= durMs) { Error = "The intro must be shorter than the song."; return false; }
        var song = _original is null ? new Song() : Copy(_original);
        song.Title = Title.Trim(); song.ArtistId = Artist?.Id ?? ""; song.SecondaryArtistIds = SecondaryArtists.Select(a => a.Id).Where(id => id != song.ArtistId).Distinct().ToList(); song.CategoryId = Category?.Id ?? ""; song.Album = Album; song.ReleaseYear = ReleaseYear;
        song.DurationMs = durMs; song.IntroDurationMs = introMs; song.CutId = CutId.Trim(); song.AutomationCategory = AutomationCategory.Trim(); song.FilePath = FilePath.Trim();
        song.Tempo = Tempo ?? _original?.Tempo ?? "medium"; song.Bpm = Math.Max(0, Bpm); song.Energy = Energy; song.Mood = Mood ?? _original?.Mood ?? "neutral";
        song.EndStyle = EndStyle ?? ""; song.SyncStyle = SyncStyle ?? ""; song.Gender = Gender ?? _original?.Gender ?? ""; song.Key = Key ?? _original?.Key ?? ""; song.Notes = Notes;
        song.IsActive = IsActive; song.IsHoldback = IsHoldback; song.Keywords = Keywords.ToList(); song.DaypartRestrictions = Dayparts.ToList();
        song.SeguePointMs = EomMs ?? 0;
        Saving = true;
        string? createdArtistId = null;
        try
        {
            var t = _main.Tenant;
            // does the file already disagree with the library (before this edit)? Say so first: saving brings it fully in line. Nothing is asked when it already agrees.
            if (_original is not null && CartWritesEnabled && ResolvedPath is not null
                && (song.Title != _original.Title || song.ArtistId != _original.ArtistId || song.CutId != _original.CutId || song.ReleaseYear != _original.ReleaseYear
                    || song.Album != _original.Album || song.Genre != _original.Genre || song.Bpm != _original.Bpm))
            {
                var folder0 = _main.State.Settings.MusicFolder;
                var pre = await Task.Run(() => _main.State.ChunkSync.PreviewDifferences(t, folder0, new[] { song.Id }));
                if (!await PreviewDialogs.ConfirmAsync("Saving this song also writes into its audio file.\n\n" + Core.Services.ChunkSyncService.WriteScopeText, "Save song and audio file", "Save", pre, 1)) return false;
            }
            // A typed artist that is not in the library yet is created now (an existing one is found, never duplicated)
            var typedArtist = MusicDirector.Core.Services.LibraryService.CleanArtistName(ArtistText);
            if ((Artist?.Id ?? "").Length == 0 && typedArtist.Length > 0)
            {
                // a half-typed name must not quietly become an artist: say what is about to be added, and what it may be mistaken for
                var near = SecondaryChoices.Where(a => a.Label.Contains(typedArtist, StringComparison.OrdinalIgnoreCase)
                                                       || typedArtist.Contains(a.Label, StringComparison.OrdinalIgnoreCase)).Take(3).Select(a => a.Label).ToList();
                var ask = $"\"{typedArtist}\" is not in the library. Add it as a new artist?"
                          + (near.Count > 0 ? "\n\nSimilar artists already there: " + string.Join(", ", near) + "." : "");
                if (!await Dialogs.ConfirmAsync(ask, "New artist", "Add artist")) return false;
                var existed = await Task.Run(() => _main.State.Library.ListArtists(t).Any(a =>
                    MusicDirector.Core.Services.LibraryService.ArtistNameKey(a.Name) == MusicDirector.Core.Services.LibraryService.ArtistNameKey(typedArtist)));
                var made = await Task.Run(() => _main.State.Library.CreateArtist(t, typedArtist));
                if (!existed) createdArtistId = made.Id;
                var choice = ArtistChoices.FirstOrDefault(a => a.Id == made.Id) ?? new NamedChoice(made.Id, made.Name);
                if (!ArtistChoices.Any(a => a.Id == made.Id)) { ArtistChoices.Add(choice); SecondaryChoices.Add(choice); }
                Artist = choice;
                song.ArtistId = made.Id;
                song.SecondaryArtistIds = song.SecondaryArtistIds.Where(id => id != made.Id).ToList();
            }
            if (_original is null) await Task.Run(() => _main.State.Library.CreateSong(t, song));
            else await Task.Run(() => _main.State.Library.UpdateSong(t, song, _original));
            // a WAV keeps its intro and EOM in the CART chunk too: each timer that changed is written, without asking
            bool introChanged = _original is null || introMs != _original.IntroDurationMs, eomChanged = _original is null || (EomMs ?? 0) != _original.SeguePointMs;
            bool textChanged = _original is null || song.Title != _original.Title || song.ArtistId != _original.ArtistId || song.CutId != _original.CutId || song.ReleaseYear != _original.ReleaseYear;
            if (CartWritesEnabled && (introChanged || eomChanged || textChanged) && CanWriteCart && ResolvedPath is not null)
            {
                StopIfOurs();   // a file that is playing is held open by the player
                var saved = await Task.Run(() => _main.State.Library.GetSong(t, song.Id)) ?? song;
                var problems = await Task.Run(() => WriteTimers(saved, introChanged ? introMs : null, eomChanged ? EomMs : null, textChanged));
                if (problems.Count > 0) _main.ShowTransient("Saved to the library, but the file's chunks were not all written to " + Path.GetFileName(ResolvedPath) + ": " + string.Join("; ", problems), 12000);
            }
            // an MP3 has no chunks: its title, artist, album, genre, year and BPM are written into the ID3 tag (intro, EOM and cut id stay in the library only)
            bool id3Changed = _original is null || song.Title != _original.Title || song.ArtistId != _original.ArtistId || song.Album != _original.Album || song.Genre != _original.Genre
                              || song.ReleaseYear != _original.ReleaseYear || song.Bpm != _original.Bpm;
            if (CartWritesEnabled && id3Changed && ResolvedPath is string mp3Path && Core.Scanner.AudioFormats.IsMp3(mp3Path))
            {
                StopIfOurs();
                var folder = _main.State.Settings.MusicFolder;
                var tagResult = await Task.Run(() => _main.State.ChunkSync.SyncSongs(t, new[] { song.Id }, folder));
                if (tagResult.Failed > 0 || tagResult.Skipped > 0) _main.ShowTransient("Saved to the library, but the file's ID3 tags were not written to " + Path.GetFileName(mp3Path) + ": " + string.Join("; ", tagResult.Problems.Take(2)), 12000);
            }
            _baseline = FormSignature();
            return true;
        }
        catch (Exception e)
        {
            Error = e.Message.Length > 0 ? e.Message : "Save failed.";
            if (createdArtistId is not null)
            {
                // the song did not save: do not leave the artist made for it behind
                try
                {
                    var id = createdArtistId;
                    await Task.Run(() => _main.State.Library.DeleteArtist(_main.Tenant, id));
                    var gone = ArtistChoices.FirstOrDefault(a => a.Id == id);
                    _syncingArtist = true;
                    if (gone is not null) { ArtistChoices.Remove(gone); Artist = ArtistChoices[0]; }
                    _syncingArtist = false;
                    var gone2 = SecondaryChoices.FirstOrDefault(a => a.Id == id);
                    if (gone2 is not null) SecondaryChoices.Remove(gone2);
                }
                catch { /* it stays in the library: harmless, and visible under Artists */ }
            }
            return false;
        }
        finally { Saving = false; }
    }

    private static Song Copy(Song s)
    {
        var c = new Song();
        foreach (var p in typeof(Song).GetProperties().Where(p => p.CanWrite && p.CanRead))
        {
            var v = p.GetValue(s);
            if (v is List<string> ls) v = new List<string>(ls);
            else if (v is List<DaypartRestriction> ld) v = ld.Select(d => new DaypartRestriction { Day = d.Day, Hour = d.Hour }).ToList();
            p.SetValue(c, v);
        }
        return c;
    }
}
