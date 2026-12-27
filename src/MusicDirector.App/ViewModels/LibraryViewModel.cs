using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.App.Views;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

public sealed partial class SongRow : ObservableObject
{
    public Song Song { get; private set; }
    [ObservableProperty] private bool _isPlaying;
    public SongRow(Song s) => Song = s;
    public string Id => Song.Id;
    public string CutId => Song.CutId.Length > 0 ? Song.CutId : "—";
    public string Title => Song.Title;
    public string ArtistName => Song.Artist?.Name ?? "—";
    public string CatCode => Song.Category is null || Song.Category.IsUncategorized ? "??" : Song.Category.ShortCode;
    public string CatColor => Song.Category is null || Song.Category.IsUncategorized ? "#555566" : Song.Category.Color;
    public bool IsUncategorized => Song.Category is null || Song.Category.IsUncategorized;
    public string CatSortKey => IsUncategorized ? "zzzz" : Song.Category!.ShortCode;
    public string Dur => Converters.Fmt.MsDash(Song.DurationMs);
    public string Intro => Converters.Fmt.Intro(Song.IntroDurationMs);
    public int IntroSort => Song.IntroDurationMs ?? -1;
    public string Tempo => Song.Tempo;
    public int TempoSort => Song.Tempo switch { "slow" => 1, "medium_slow" => 2, "medium" => 3, "medium_fast" => 4, "fast" => 5, _ => 3 };
    public string Bpm => Song.Bpm > 0 ? Song.Bpm.ToString() : "—";
    public string Key => Song.Key.Length > 0 ? Song.Key : "—";
    public int Energy => Song.Energy;
    public string Year => Song.ReleaseYear > 0 ? Song.ReleaseYear.ToString() : "—";
    public string Active => Song.IsActive ? "✓" : "—";
    public int ActiveSort => Song.IsActive ? 1 : 0;
    public bool HasFile => Song.FilePath.Length > 0;
    public string FileDot => HasFile ? "●" : "○";
    public string FileTip => HasFile ? "Audio file path set" : "No audio file path";
    public string PlayGlyph => IsPlaying ? "⏹" : "▶";
    public double Opacity => Song.IsActive ? 1 : 0.55;
    partial void OnIsPlayingChanged(bool value) => OnPropertyChanged(nameof(PlayGlyph));
}

public sealed record CategoryChoice(string? Id, string Label);
public sealed record PageSizeChoice(int Size, string Label);

public sealed partial class LibraryViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public LibraryViewModel(MainViewModel main)
    {
        _main = main;
        AudioPlayer.Instance.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AudioPlayer.NowPlayingId)) foreach (var r in Rows) r.IsPlaying = AudioPlayer.Instance.NowPlayingId == r.Id; };
    }

    public static AudioPlayer PlayerInstance => AudioPlayer.Instance;

    private List<Song> _all = new();
    private List<SongRow> _filtered = new();
    private readonly Stack<HashSet<string>> _history = new();
    public HashSet<string> SelectedIds { get; } = new();
    public ObservableCollection<SongRow> Rows { get; } = new();
    public ObservableCollection<CategoryChoice> CategoryFilters { get; } = new();
    public ObservableCollection<CategoryChoice> AssignChoices { get; } = new();
    public List<PageSizeChoice> PageSizes { get; } = new() { new(25, "25 / page"), new(50, "50 / page"), new(100, "100 / page"), new(250, "250 / page"), new(500, "500 / page"), new(0, "All") };
    public List<Category> Categories { get; private set; } = new();
    public List<Artist> Artists { get; private set; } = new();

    // ── Hover play history (the bubble map of the song under the pointer, when the box is ticked) ──
    public bool HoverMapEnabled
    {
        get => _main.State.Preferences.LibraryHoverMap;
        set { if (_main.State.Preferences.LibraryHoverMap == value) return; _main.State.Preferences.LibraryHoverMap = value; _main.State.SavePrefs(); OnPropertyChanged(); if (!value) HideHover(); }
    }
    [ObservableProperty] private bool _showHover;
    [ObservableProperty] private string _hoverTitle = "";
    [ObservableProperty] private string _hoverArtist = "";
    [ObservableProperty] private IReadOnlyList<MusicDirector.App.Controls.BubblePlay> _hoverPlays = Array.Empty<MusicDirector.App.Controls.BubblePlay>();
    [ObservableProperty] private IReadOnlyList<MusicDirector.App.Controls.BubblePlay> _hoverArtistPlays = Array.Empty<MusicDirector.App.Controls.BubblePlay>();
    [ObservableProperty] private IReadOnlyList<MusicDirector.App.Controls.BubbleProjection> _hoverProjected = Array.Empty<MusicDirector.App.Controls.BubbleProjection>();
    private int _hoverTicket;

    /// <summary>The pointer rests on a song: load its map and show it (a later hover or leaving cancels an earlier load).</summary>
    public async Task HoverSong(SongRow row)
    {
        if (!HoverMapEnabled) return;
        var ticket = ++_hoverTicket;
        var (plays, artist, projected) = await SongMaps.LoadAsync(_main, row.Song);
        if (ticket != _hoverTicket || !HoverMapEnabled) return;
        HoverTitle = row.Title; HoverArtist = row.ArtistName;
        HoverPlays = plays; HoverArtistPlays = artist; HoverProjected = projected;
        ShowHover = true;
    }

    public void HideHover() { _hoverTicket++; ShowHover = false; }

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private CategoryChoice? _categoryFilter;
    [ObservableProperty] private bool _showInactive = true;
    [ObservableProperty] private PageSizeChoice? _pageSize;
    [ObservableProperty] private int _page = 1;
    [ObservableProperty] private string _sortBy = "Title";
    [ObservableProperty] private bool _sortDesc;
    [ObservableProperty] private CategoryChoice? _assignChoice;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private int _hiddenSelected;
    [ObservableProperty] private int _uncategorizedCount;
    [ObservableProperty] private int _filteredCount;
    [ObservableProperty] private bool _bpmRunning;
    [ObservableProperty] private string _bpmText = "";
    [ObservableProperty] private double _bpmPct;
    [ObservableProperty] private bool _showBpmBanner;

    public event Action? SelectionSync;

    public string CountLabel => $"{FilteredCount} song{(FilteredCount == 1 ? "" : "s")}";
    public bool HasUncategorized => UncategorizedCount > 0;
    public bool HasSelection => SelectedCount > 0;
    public bool CanUndo => _history.Count > 0;
    public bool ShowBulkBar => SelectedCount > 0 || _history.Count > 0;
    public bool CanAssign => AssignChoice?.Id is not null && SelectedCount > 0;
    public int PageCount => PageSize is null || PageSize.Size == 0 ? 1 : Math.Max(1, (int)Math.Ceiling(_filtered.Count / (double)PageSize.Size));
    public bool HasPages => PageCount > 1;
    public string PageLabel => $"Page {Page} / {PageCount}";
    public bool CanPrev => Page > 1;
    public bool CanNext => Page < PageCount;
    public bool ShowCap => PageSize?.Size == 0 && _filtered.Count > 500;
    public string CapText => $"Showing the first 500 of {_filtered.Count} songs. Choose a page size to see the rest, or narrow the search.";
    public string AiToolsLabel => BpmRunning ? "⏳ BPM Processing…" : "🤖 AI Tools";

    partial void OnSearchChanged(string value) { Page = 1; Apply(); }
    partial void OnCategoryFilterChanged(CategoryChoice? value) { Page = 1; Apply(); }
    partial void OnShowInactiveChanged(bool value) { Page = 1; Apply(); }
    partial void OnPageSizeChanged(PageSizeChoice? value) { if (value is not null) { _main.State.Preferences.LibraryPageSize = value.Size; _main.State.SavePrefs(); } Page = 1; Apply(); }
    partial void OnPageChanged(int value) => Apply();
    partial void OnAssignChoiceChanged(CategoryChoice? value) => OnPropertyChanged(nameof(CanAssign));
    partial void OnBpmRunningChanged(bool value) => OnPropertyChanged(nameof(AiToolsLabel));

    public override Task OnActivatedAsync()
    {
        HookBpm();
        return RunAsync(Load);
    }

    private void Load()
    {
        var t = _main.Tenant;
        var songs = _main.State.Library.ListSongs(t);
        var artists = _main.State.Library.ListArtists(t);
        var cats = _main.State.Library.ListCategories(t);
        OnUi(() =>
        {
            _all = songs; Artists = artists; Categories = cats;
            var keepFilter = CategoryFilter?.Id;
            CategoryFilters.Clear(); CategoryFilters.Add(new CategoryChoice(null, "All Categories"));
            foreach (var c in cats) CategoryFilters.Add(new CategoryChoice(c.Id, $"{c.ShortCode} — {c.Name}"));
            CategoryFilter = CategoryFilters.FirstOrDefault(c => c.Id == keepFilter) ?? CategoryFilters[0];
            AssignChoices.Clear(); AssignChoices.Add(new CategoryChoice(null, "Assign category…"));
            foreach (var c in cats.Where(c => !c.IsUncategorized)) AssignChoices.Add(new CategoryChoice(c.Id, $"{c.ShortCode} — {c.Name}"));
            AssignChoice = AssignChoices[0];
            if (PageSize is null) PageSize = PageSizes.FirstOrDefault(p => p.Size == _main.State.Preferences.LibraryPageSize) ?? PageSizes[1];
            UncategorizedCount = songs.Count(s => s.Category is null || s.Category.IsUncategorized);
            OnPropertyChanged(nameof(HasUncategorized));
            var ids = songs.Select(s => s.Id).ToHashSet();
            SelectedIds.RemoveWhere(id => !ids.Contains(id));
            Apply();
        });
    }

    private void Apply()
    {
        var q = Search.Trim().ToLowerInvariant();
        IEnumerable<Song> list = _all;
        if (q.Length > 0) list = list.Where(s => s.Title.ToLowerInvariant().Contains(q) || (s.Artist?.Name ?? "").ToLowerInvariant().Contains(q));
        if (CategoryFilter?.Id is string cid) list = list.Where(s => s.CategoryId == cid);
        if (!ShowInactive) list = list.Where(s => s.IsActive);
        var rows = list.Select(s => new SongRow(s));
        Func<SongRow, object> key = SortBy switch
        {
            "CutId" => r => r.Song.CutId, "ArtistName" => r => r.ArtistName, "CatSortKey" => r => r.CatSortKey, "Dur" => r => r.Song.DurationMs,
            "IntroSort" => r => r.IntroSort, "TempoSort" => r => r.TempoSort, "Bpm" => r => r.Song.Bpm, "Key" => r => r.Song.Key, "Energy" => r => r.Energy,
            "Year" => r => r.Song.ReleaseYear, "ActiveSort" => r => r.ActiveSort, _ => r => r.Title,
        };
        var cmp = Comparer<object>.Create((a, b) => a is string sa && b is string sb ? string.Compare(sa, sb, StringComparison.CurrentCultureIgnoreCase) : Comparer<object>.Default.Compare(a, b));
        _filtered = (SortDesc ? rows.OrderByDescending(key, cmp) : rows.OrderBy(key, cmp)).ToList();
        if (SortBy == "CatSortKey" && SortDesc)
        {   // uncategorized first when descending, as the web page does
            _filtered = _filtered.OrderBy(r => r.IsUncategorized ? 0 : 1).ThenByDescending(r => r.CatSortKey, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        FilteredCount = _filtered.Count;
        if (Page > PageCount) { Page = PageCount; return; }
        IEnumerable<SongRow> page = _filtered;
        if (PageSize is { Size: > 0 } ps) page = _filtered.Skip((Page - 1) * ps.Size).Take(ps.Size);
        else page = _filtered.Take(500);
        Rows.Clear();
        var playing = AudioPlayer.Instance.NowPlayingId;
        foreach (var r in page) { r.IsPlaying = r.Id == playing; Rows.Add(r); }
        foreach (var p in new[] { nameof(SelectAllLabel), nameof(CanSelectAll), nameof(CountLabel), nameof(PageCount), nameof(HasPages), nameof(PageLabel), nameof(CanPrev), nameof(CanNext), nameof(ShowCap), nameof(CapText) }) OnPropertyChanged(p);
        RecountSelection();
        SelectionSync?.Invoke();
    }

    public void Sort(string member)
    {
        if (SortBy == member) SortDesc = !SortDesc; else { SortBy = member; SortDesc = false; }
        Page = 1; Apply();
    }

    [RelayCommand] private void SortByCat() => Sort("CatSortKey");
    [RelayCommand] private void PrevPage() { if (CanPrev) Page--; }
    [RelayCommand] private void NextPage() { if (CanNext) Page++; }

    // ── Selection ─────────────────────────────────────────────────────────────

    private void PushHistory() { _history.Push(new HashSet<string>(SelectedIds)); while (_history.Count > 50) { var arr = _history.ToArray(); _history.Clear(); foreach (var h in arr.Take(50).Reverse()) _history.Push(h); } }

    private void RecountSelection()
    {
        SelectedCount = SelectedIds.Count;
        var visible = _filtered.Select(r => r.Id).ToHashSet();
        HiddenSelected = SelectedIds.Count(id => !visible.Contains(id));
        foreach (var p in new[] { nameof(HasSelection), nameof(CanUndo), nameof(ShowBulkBar), nameof(CanAssign), nameof(CanSelectAll) }) OnPropertyChanged(p);
    }

    /// <summary>Called by the view when the grid's selection changes by user action.</summary>
    public void GridSelectionChanged(IEnumerable<SongRow> added, IEnumerable<SongRow> removed)
    {
        var before = new HashSet<string>(SelectedIds);
        foreach (var r in added) SelectedIds.Add(r.Id);
        foreach (var r in removed) SelectedIds.Remove(r.Id);
        if (!before.SetEquals(SelectedIds)) { _history.Push(before); RecountSelection(); }
    }

    /// <summary>Tag every song the current search and filters show, on all pages.</summary>
    public string SelectAllLabel => $"Select all {FilteredCount}";
    public bool CanSelectAll => _filtered.Any(r => !SelectedIds.Contains(r.Id));

    [RelayCommand]
    private void SelectAllShown()
    {
        PushHistory();
        foreach (var r in _filtered) SelectedIds.Add(r.Id);
        RecountSelection(); SelectionSync?.Invoke();
    }

    [RelayCommand]
    private void SelectAllUncategorized()
    {
        PushHistory();
        foreach (var s in _all.Where(s => s.Category is null || s.Category.IsUncategorized)) SelectedIds.Add(s.Id);
        RecountSelection(); SelectionSync?.Invoke();
    }

    [RelayCommand]
    private void UndoSelection()
    {
        if (_history.Count == 0) return;
        var prev = _history.Pop();
        SelectedIds.Clear(); foreach (var id in prev) SelectedIds.Add(id);
        RecountSelection(); SelectionSync?.Invoke();
    }

    [RelayCommand]
    private void ClearSelection()
    {
        if (SelectedIds.Count > 0) PushHistory();
        SelectedIds.Clear(); AssignChoice = AssignChoices.FirstOrDefault();
        RecountSelection(); SelectionSync?.Invoke();
    }

    private async Task<bool> ConfirmHidden(string verb)
    {
        if (HiddenSelected == 0) return true;
        return await Dialogs.ConfirmAsync($"{HiddenSelected} of the {SelectedCount} selected songs are hidden by the current search or filter.\n\n{verb} all {SelectedCount} songs, including the hidden ones?", "Hidden songs", "Continue");
    }

    // ── Bulk actions ──────────────────────────────────────────────────────────

    [RelayCommand] private Task MakeActive() => BulkActive(true);
    [RelayCommand] private Task MakeInactive() => BulkActive(false);

    private async Task BulkActive(bool active)
    {
        if (!await ConfirmHidden(active ? "Make active" : "Make inactive")) return;
        var ids = SelectedIds.ToList();
        try { await Task.Run(() => _main.State.Library.BulkSetActive(_main.Tenant, ids, active)); }
        catch (Exception e) { await Dialogs.AlertAsync("Bulk change failed: " + e.Message); }
        ClearSelection(); await RunAsync(Load);
    }

    [RelayCommand]
    private Task Assign() => AssignTo(AssignChoice?.Id);

    /// <summary>Right-click on a selection: the clicked row becomes the whole selection unless it already belongs to it.</summary>
    public void EnsureSelected(SongRow row)
    {
        if (SelectedIds.Contains(row.Id)) return;
        PushHistory(); SelectedIds.Clear(); SelectedIds.Add(row.Id);
        RecountSelection(); SelectionSync?.Invoke();
    }

    /// <summary>Right-click → Assign category → New category…: ask, make the category, then put the selected songs in it. Nothing is created
    /// unless the assignment is going ahead (the hidden-songs question comes first).</summary>
    public async Task AssignToNewCategory()
    {
        var owner = MainWindow; if (owner is null || SelectedIds.Count == 0) return;
        string name = "", code = "";
        while (true)
        {
            var win = new NewCategoryWindow(SelectedCount, Categories, name, code);
            var cat = await win.ShowDialog<Category?>(owner);
            if (cat is null) return;
            if (!await ConfirmHidden("Assign the new category to")) return;
            try { await Task.Run(() => _main.State.Library.CreateCategory(_main.Tenant, cat)); }
            catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 19)
            {
                // the database keeps names and codes unique across every library, not only this one
                await Dialogs.AlertAsync("That name or code is already used by a category (it may belong to another library). Choose a different one.");
                name = cat.Name; code = cat.ShortCode; continue;
            }
            catch (Exception e) { await Dialogs.AlertAsync("The category could not be created: " + e.Message); return; }
            await RunAsync(Load);   // the new category is in the lists from now on
            await AssignTo(cat.Id, confirm: false);
            return;
        }
    }

    public async Task AssignTo(string? cid, bool confirm = true)
    {
        if (cid is null) return;
        if (confirm && !await ConfirmHidden("Assign the category to")) return;
        var ids = SelectedIds.ToList();
        try { await Task.Run(() => _main.State.Library.BulkAssignCategory(_main.Tenant, ids, cid)); }
        catch (Exception e) { await Dialogs.AlertAsync("Assign failed: " + e.Message); }
        ClearSelection(); await RunAsync(Load);
    }

    [RelayCommand]
    private async Task EditFields()
    {
        var owner = MainWindow; if (owner is null) return;
        var picked = SelectedIds.ToHashSet();
        var win = new BulkEditWindow(SelectedCount, Categories, Artists.Select(a => a.Name),
                                     _all.Where(s => picked.Contains(s.Id)).ToList(),
                                     Artists.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First().Name));
        var result = await win.ShowDialog<Core.Services.LibraryService.BulkFields?>(owner);
        if (result is null) return;
        if (!await ConfirmHidden("Edit")) return;
        var ids = SelectedIds.ToList();
        // a title, artist or year in the library is also in the audio file's CART and SCOT chunks: those files are rewritten too
        bool chunkVisible = result.TitleFind is not null || result.ArtistName is not null || result.ReleaseYear is not null || result.Album is not null || result.Genre is not null || result.Bpm is not null;
        if (chunkVisible)
        {
            var n = await Task.Run(() => _main.State.ChunkSync.CountAudioFiles(_main.Tenant, ids));
            ChunkPreview? pre = null;
            if (n.Wav + n.Mp3 > 0) { _main.ShowTransient("Checking the audio files first…", 4000); pre = await Task.Run(() => _main.State.ChunkSync.PreviewDifferences(_main.Tenant, _main.State.Settings.MusicFolder, ids)); }
            if (n.Wav + n.Mp3 > 0 && !await PreviewDialogs.ConfirmAsync($"This changes the library and also rewrites the text stored inside up to {Core.Services.ChunkSyncService.DescribeFiles(n)}, so other software sees the change: a WAV's title, artist and year (CART and SCOT chunks), an MP3's title, artist, album, genre, year and BPM (ID3 tag). A file that already holds the new values is not touched.\n\nContinue?", "Edit songs and audio files", "Continue", pre, n.Wav + n.Mp3)) return;
        }
        try
        {
            await Task.Run(() => _main.State.Library.BulkApplyFields(_main.Tenant, ids, result));
            ClearSelection(); await RunAsync(Load);
        }
        catch (Exception e) { await Dialogs.AlertAsync(e.Message.Length > 0 ? e.Message : "Save failed."); return; }
        if (chunkVisible) await ChunkSyncUi.RunAsync(_main, ids);
    }

    private bool _deleting;

    [RelayCommand]
    public async Task DeleteSelected()
    {
        if (_deleting || SelectedIds.Count == 0) return;
        var n = SelectedIds.Count;
        var msg = $"Delete {n} selected song{(n == 1 ? "" : "s")}?" + (HiddenSelected > 0 ? $"\n\n{HiddenSelected} of them are hidden by the current search or filter." : "");
        if (!await Dialogs.ConfirmAsync(msg, "Delete songs", "Delete")) return;
        _deleting = true;
        var ids = SelectedIds.ToList();
        var titles = _all.ToDictionary(s => s.Id, s => s.Title);
        var failures = new List<string>();
        await Task.Run(() =>
        {
            foreach (var id in ids)
            {
                try { _main.State.Library.DeleteSong(_main.Tenant, id); }
                catch (Exception e) { failures.Add($"{titles.GetValueOrDefault(id, id)}: {e.Message}"); }
            }
        });
        _deleting = false;
        ClearSelection(); await RunAsync(Load);
        if (failures.Count > 0)
        {
            var list = string.Join("\n", failures.Take(15)) + (failures.Count > 15 ? $"\n…and {failures.Count - 15} more" : "");
            await Dialogs.AlertAsync($"Deleted {n - failures.Count} of {n} songs. {failures.Count} could not be deleted:\n\n{list}");
        }
    }

    [RelayCommand]
    private async Task DeleteOne(SongRow row)
    {
        if (!await Dialogs.ConfirmAsync("Delete this song?", "Delete song", "Delete")) return;
        await RunAsync(() => { _main.State.Library.DeleteSong(_main.Tenant, row.Id); Load(); });
    }

    // ── Row actions ───────────────────────────────────────────────────────────

    [RelayCommand]
    private void TogglePlay(SongRow row)
    {
        var path = AudioPaths.ResolveAudioFile(row.Song.FilePath, _main.State.Settings.MusicFolder);
        if (path is null) { Error = $"Audio file not found: {row.Song.FilePath}"; return; }
        AudioPlayer.Instance.Toggle(path, row.Id, $"{row.Title} — {row.ArtistName}");
        if (AudioPlayer.Instance.Error is string err) Error = err;
    }

    public async Task EditSong(SongRow row)
    {
        var owner = MainWindow; if (owner is null) return;
        var win = new SongEditWindow(new SongEditViewModel(_main, row.Song.Id, _filtered.Select(r => r.Id).ToList()));
        var saved = await win.ShowDialog<bool>(owner);
        if (saved || win.SavedAny) await RunAsync(Load);
    }

    [RelayCommand]
    private async Task AddSong()
    {
        var owner = MainWindow; if (owner is null) return;
        var win = new SongEditWindow(new SongEditViewModel(_main, null));
        var saved = await win.ShowDialog<bool>(owner);
        if (saved) await RunAsync(Load);
    }

    [RelayCommand]
    private Task OpenAiTools() => _main.Navigate("ai", new AiAnalysisViewModel.Scope(SelectedIds.ToList(), _filtered.Select(r => r.Id).ToList()));

    [RelayCommand]
    private async Task Relocate()
    {
        var owner = MainWindow; if (owner is null) return;
        var win = new RelocateWindow(new RelocateViewModel(_main, _all));
        await win.ShowDialog(owner);
        await RunAsync(Load);
    }

    // ── BPM job banner ────────────────────────────────────────────────────────

    private BpmJob? _hooked;

    private void HookBpm()
    {
        var job = _main.State.ActiveBpmJob;
        if (!ReferenceEquals(job, _hooked))
        {
            if (_hooked is not null) _hooked.Changed -= OnBpmChanged;
            _hooked = job;
            if (job is not null) job.Changed += OnBpmChanged;
        }
        OnBpmChanged();
    }

    private void OnBpmChanged() => OnUi(() =>
    {
        var job = _main.State.ActiveBpmJob;
        if (job is null) { ShowBpmBanner = false; BpmRunning = false; return; }
        BpmRunning = job.IsRunning;
        var pct = job.Total == 0 ? 100 : job.Completed * 100.0 / job.Total;
        BpmPct = pct; BpmText = $"{job.Completed} / {job.Total} songs ({pct:0}%)";
        ShowBpmBanner = job.Status != "done";
        if (job.Status == "done") _ = Task.Delay(3000).ContinueWith(_ => OnUi(() => { if (_main.State.ActiveBpmJob == job) ShowBpmBanner = false; }));
        if (!job.IsRunning) _ = RunAsync(Load, clearError: false);
    });

    [RelayCommand]
    private void CancelBpm() { _main.State.ActiveBpmJob?.Cancel(); ShowBpmBanner = false; }
}
