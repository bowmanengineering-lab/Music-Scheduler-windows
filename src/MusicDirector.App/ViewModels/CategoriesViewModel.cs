using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Models;

namespace MusicDirector.App.ViewModels;

public sealed partial class CategoryRow : ObservableObject
{
    public Category Category { get; }
    public int Songs { get; }
    public string Repeat { get; }
    public CategoryRow(Category c, int songs, string repeat) { Category = c; Songs = songs; Repeat = repeat; }
    public string Order => Category.SchedulingOrder > 0 ? Category.SchedulingOrder.ToString() : "—";
    public string On => Category.IsActive ? "✓" : "—";
    public string NonMusicType => Category.NonMusicType.Length > 0 ? Category.NonMusicType : "other";
}

public sealed partial class CategoriesViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public ObservableCollection<CategoryRow> MusicCats { get; } = new();
    public ObservableCollection<CategoryRow> NonMusicCats { get; } = new();
    public string[] NonMusicTypes { get; } = CategoryType.NonMusicTypes;

    [ObservableProperty] private bool _showForm;
    [ObservableProperty] private string? _editingId;
    [ObservableProperty] private string _formType = CategoryType.Music;
    [ObservableProperty] private string _formName = "";
    [ObservableProperty] private string _formCode = "";
    [ObservableProperty] private string _formColor = "#4f8ef7";
    [ObservableProperty] private int _formOrder;
    [ObservableProperty] private int _formRest = 240;
    [ObservableProperty] private string _formNonMusicType = "spot";
    [ObservableProperty] private bool _formActive = true;
    [ObservableProperty] private string _formNotes = "";
    [ObservableProperty] private string _position = "";

    // Watch a folder (music categories): new files that appear in it are imported into this category
    [ObservableProperty] private bool _formWatchEnabled;
    [ObservableProperty] private string _formWatchFolder = "";
    [ObservableProperty] private bool _formWatchSubfolders;
    [ObservableProperty] private bool _formWatchExisting;   // also import what is in the folder now (off: only files that arrive from now on)
    [ObservableProperty] private bool _formWatchKey;
    [ObservableProperty] private bool _formWatchBpm;
    [ObservableProperty] private bool _formWatchTitles;
    [ObservableProperty] private bool _formWatchGender;
    [ObservableProperty] private bool _formWatchIntros;
    [ObservableProperty] private bool _formWatchEom;
    private string _watchIntroModel = "base";

    [RelayCommand]
    private async Task BrowseWatchFolder()
    {
        var p = await Dialogs.PickFolderAsync("Select the folder this category watches", string.IsNullOrWhiteSpace(FormWatchFolder) ? _main.State.Settings.MusicFolder : FormWatchFolder);
        if (p is not null) FormWatchFolder = p;
    }

    /// <summary>A folder path without a trailing separator (but a drive or share root keeps its own).</summary>
    private static string TidyFolder(string f)
    {
        f = (f ?? "").Trim();
        var root = f.Length > 0 && Path.IsPathRooted(f) ? Path.GetPathRoot(f) ?? "" : "";
        while (f.Length > root.Length && (f.EndsWith('\\') || f.EndsWith('/'))) f = f[..^1];
        return f;
    }

    private void LoadWatch(Category? c)
    {
        var o = WatchOptions.Parse(c?.WatchOptionsJson);
        FormWatchEnabled = c?.WatchEnabled ?? false; FormWatchFolder = c?.WatchFolder ?? ""; FormWatchSubfolders = c?.WatchSubfolders ?? false;
        FormWatchExisting = c is { WatchEnabled: true, WatchSince: null };
        FormWatchKey = o.Key; FormWatchBpm = o.Bpm; FormWatchTitles = o.Titles; FormWatchGender = o.Gender; FormWatchIntros = o.Intros; FormWatchEom = o.Eom; _watchIntroModel = o.IntroModel;
    }

    public bool FormIsMusic => FormType == CategoryType.Music;
    public string FormTitle => (EditingId is null ? "New " : "Edit ") + (FormIsMusic ? "Music" : "Non-Music") + " Category";
    public string SaveLabel => EditingId is null ? "Create" : "Save";
    public bool IsEditing => EditingId is not null;

    private List<Category> _all = new();

    public CategoriesViewModel(MainViewModel main) => _main = main;

    public override Task OnActivatedAsync() => RunAsync(Load);

    partial void OnFormTypeChanged(string value) { OnPropertyChanged(nameof(FormIsMusic)); OnPropertyChanged(nameof(FormTitle)); }
    partial void OnEditingIdChanged(string? value) { OnPropertyChanged(nameof(FormTitle)); OnPropertyChanged(nameof(SaveLabel)); OnPropertyChanged(nameof(IsEditing)); UpdatePosition(); }

    private void Load()
    {
        var t = _main.Tenant;
        _all = _main.State.Library.ListCategories(t);
        var counts = _main.State.Library.CategoryCounts(t);
        var clocks = _main.State.Clocks.ListClocks(t).Where(c => c.IsActive).ToList();
        // Average plays per clock hour per category, as the web page computes it
        var pph = new Dictionary<string, double>();
        if (clocks.Count > 0)
        {
            var totals = new Dictionary<string, int>();
            foreach (var cl in clocks)
                foreach (var g in cl.Positions.Where(p => p.CategoryId is not null).GroupBy(p => p.CategoryId!))
                    totals[g.Key] = totals.GetValueOrDefault(g.Key) + g.Count();
            foreach (var (id, n) in totals) pph[id] = n / (double)clocks.Count;
        }
        string Repeat(string id)
        {
            var songs = counts.GetValueOrDefault(id);
            var p = pph.GetValueOrDefault(id);
            if (songs == 0 || p == 0) return "—";
            var totalMin = (int)Math.Round(songs / p * 60);
            int h = totalMin / 60, m = totalMin % 60;
            var time = h == 0 ? $"{m}m" : m == 0 ? $"{h}h" : $"{h}h {m}m";
            var perDay = Math.Round(p * 60 / songs * 10) / 10;
            return $"{time}  (~{perDay}x/day per song)";
        }
        OnUi(() =>
        {
            MusicCats.Clear(); NonMusicCats.Clear();
            foreach (var c in _all.Where(c => c.IsMusic && !c.IsUncategorized)) MusicCats.Add(new CategoryRow(c, counts.GetValueOrDefault(c.Id), Repeat(c.Id)));
            foreach (var c in _all.Where(c => !c.IsMusic)) NonMusicCats.Add(new CategoryRow(c, counts.GetValueOrDefault(c.Id), Repeat(c.Id)));
            UpdatePosition();
        });
    }

    private List<CategoryRow> CurrentList => FormIsMusic ? MusicCats.ToList() : NonMusicCats.ToList();
    private int CurrentIndex => CurrentList.FindIndex(r => r.Category.Id == EditingId);
    public bool CanPrev => IsEditing && CurrentIndex > 0;
    public bool CanNext => IsEditing && CurrentIndex >= 0 && CurrentIndex < CurrentList.Count - 1;

    private void UpdatePosition()
    {
        Position = IsEditing && CurrentIndex >= 0 ? $"{CurrentIndex + 1} / {CurrentList.Count}" : "";
        OnPropertyChanged(nameof(CanPrev)); OnPropertyChanged(nameof(CanNext));
    }

    [RelayCommand]
    private void NewMusic() => OpenNew(CategoryType.Music);

    [RelayCommand]
    private void NewNonMusic() => OpenNew(CategoryType.NonMusic);

    private void OpenNew(string type)
    {
        EditingId = null; FormType = type; FormName = ""; FormCode = ""; FormColor = type == CategoryType.Music ? "#4f8ef7" : "#7b5ea7";
        FormOrder = 0; FormRest = 240; FormNonMusicType = "spot"; FormActive = true; FormNotes = ""; Error = null; LoadWatch(null); ShowForm = true;
    }

    [RelayCommand]
    private void Edit(CategoryRow row)
    {
        var c = row.Category;
        EditingId = c.Id; FormType = c.CategoryTypeValue; FormName = c.Name; FormCode = c.ShortCode; FormColor = c.Color;
        FormOrder = c.SchedulingOrder; FormRest = c.RestPeriodMinutes; FormNonMusicType = c.NonMusicType.Length > 0 ? c.NonMusicType : "spot";
        FormActive = c.IsActive; FormNotes = c.Notes; Error = null; LoadWatch(c); ShowForm = true;
        UpdatePosition();
    }

    private bool SaveCore()
    {
        var cat = new Category
        {
            Id = EditingId ?? Guid.NewGuid().ToString(), Name = FormName.Trim(), ShortCode = FormCode.Trim().ToUpperInvariant(), Color = FormColor,
            CategoryTypeValue = FormType, NonMusicType = FormIsMusic ? "" : FormNonMusicType, RestPeriodMinutes = FormRest, SchedulingOrder = FormOrder,
            IsActive = FormActive, Notes = FormNotes,
        };
        if (cat.Name.Length == 0 || cat.ShortCode.Length == 0) throw new Core.Services.DomainException("Name and code are required.");
        // watched folder (music categories only)
        var cur0 = EditingId is null ? null : _all.FirstOrDefault(x => x.Id == EditingId);
        cat.WatchFolder = FormIsMusic ? TidyFolder(FormWatchFolder) : "";
        cat.WatchEnabled = FormIsMusic && FormWatchEnabled && cat.WatchFolder.Length > 0;
        cat.WatchSubfolders = FormWatchSubfolders;
        cat.WatchOptionsJson = new WatchOptions { Key = FormWatchKey, Bpm = FormWatchBpm, Titles = FormWatchTitles, Gender = FormWatchGender, Intros = FormWatchIntros, IntroModel = _watchIntroModel, Eom = FormWatchEom }.ToJson();
        if (FormIsMusic && FormWatchEnabled)
        {
            if (cat.WatchFolder.Length == 0) throw new Core.Services.DomainException("Choose the folder to watch, or untick Watch this folder.");
            var resolved = Path.IsPathRooted(cat.WatchFolder) ? cat.WatchFolder : Path.Combine(_main.State.Settings.MusicFolder, cat.WatchFolder);
            if (!Directory.Exists(resolved)) throw new Core.Services.DomainException($"The folder {resolved} does not exist (or cannot be reached right now).");
            var clash = _all.FirstOrDefault(x => x.Id != EditingId && x.WatchEnabled && string.Equals(TidyFolder(x.WatchFolder), cat.WatchFolder, StringComparison.OrdinalIgnoreCase));
            if (clash is not null) throw new Core.Services.DomainException($"That folder is already watched by the category \"{clash.Name}\". A folder belongs to one category.");
            // files already in the folder are imported only when asked; otherwise only what arrives from the moment the watch starts
            var newlyWatched = cur0 is null || !cur0.WatchEnabled || !string.Equals(cur0.WatchFolder, cat.WatchFolder, StringComparison.OrdinalIgnoreCase);
            cat.WatchSince = FormWatchExisting ? null : (newlyWatched ? DateTime.UtcNow : cur0!.WatchSince ?? DateTime.UtcNow);
        }
        else cat.WatchSince = cur0?.WatchSince;
        if (EditingId is null) _main.State.Library.CreateCategory(_main.Tenant, cat);
        else { var cur = _all.First(x => x.Id == EditingId); cat.Priority = cur.Priority; _main.State.Library.UpdateCategory(_main.Tenant, cat); }
        _main.FolderWatch.Refresh();   // watch the new folder, look at it now
        return true;
    }

    [RelayCommand]
    private Task Save() => RunAsync(() => { SaveCore(); OnUi(() => ShowForm = false); Load(); });

    [RelayCommand]
    private Task Prev() => Step(-1);

    [RelayCommand]
    private Task Next() => Step(1);

    private Task Step(int delta) => RunAsync(() =>
    {
        var list = CurrentList; var idx = CurrentIndex;
        if (idx < 0 || idx + delta < 0 || idx + delta >= list.Count) return;
        var target = list[idx + delta].Category.Id;
        SaveCore();
        Load();
        OnUi(() =>
        {
            var row = (FormIsMusic ? MusicCats : NonMusicCats).FirstOrDefault(r => r.Category.Id == target);
            if (row is not null) Edit(row);
        });
    });

    [RelayCommand]
    private void Cancel() => ShowForm = false;

    [RelayCommand]
    private async Task Delete(CategoryRow row)
    {
        if (!await Dialogs.ConfirmAsync("Delete this category?", "Delete category", "Delete")) return;
        await RunAsync(() =>
        {
            try { _main.State.Library.DeleteCategory(_main.Tenant, row.Category.Id); }
            catch (Core.Services.DomainException e) { OnUi(async () => await Dialogs.AlertAsync(e.Message)); }
            Load();
        });
    }
}
