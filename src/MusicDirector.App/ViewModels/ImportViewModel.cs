using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.App.Views;
using MusicDirector.Core.Ai;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

public sealed partial class ImportRow : ObservableObject
{
    public ImportService.ScannedRow Row { get; }
    public string RelativePath { get; }
    /// <summary>Where the scanned file really is on this machine (Row.FilePath may be rewritten under a base folder).</summary>
    public string SourcePath { get; }
    private readonly ImportViewModel _owner;
    [ObservableProperty] private bool _selected = true;
    [ObservableProperty] private CategoryChoice? _category;
    [ObservableProperty] private string _automationCategory;
    /// <summary>Why the last import attempt rejected this row (it stays in the list until fixed or removed).</summary>
    [ObservableProperty] private string? _importError;
    public bool HasImportError => ImportError is not null;
    /// <summary>The file is already a song in the library; it can be updated from the file's tags.</summary>
    [ObservableProperty] private bool _alreadyInLibrary;
    public string BadgeText => AlreadyInLibrary ? "IN LIBRARY" : "NOT IMPORTED";
    partial void OnAlreadyInLibraryChanged(bool value) { OnPropertyChanged(nameof(BadgeText)); _owner.ExistingChanged(); }
    partial void OnImportErrorChanged(string? value) => OnPropertyChanged(nameof(HasImportError));

    public ImportRow(ImportViewModel owner, ImportService.ScannedRow row, string relativePath, string sourcePath)
    {
        _owner = owner; Row = row; RelativePath = relativePath; SourcePath = sourcePath; _automationCategory = row.AutomationCategory;
        _selected = row.DurationMs > 0;   // an unreadable file is listed but not ticked
        _category = owner.CategoryChoices.FirstOrDefault();
    }

    public string FileName => Row.FileName;
    public string Title => Row.Title.Length > 0 ? Row.Title : "—";
    public string Artist => Row.ArtistName.Length > 0 ? Row.ArtistName : "—";
    public string Duration => Converters.Fmt.MsDash(Row.DurationMs) == "—" ? "0:00" : Converters.Fmt.Ms(Row.DurationMs);
    public string Intro => Row.IntroMs > 0 ? Converters.Fmt.Ms(Row.IntroMs) : "—";
    public string Chunks => string.Join(" ", Row.ChunksFound.Select(c => c.ToUpperInvariant()));
    public bool HasError => Row.HasError;
    public string ErrorText => string.Join("\n", Row.ParseErrors);
    public IEnumerable<CategoryChoice> CategoryChoices => _owner.CategoryChoices;
    // Sort keys for the grid's column headers
    public int DurationMs => Row.DurationMs;
    public int IntroMs => Row.IntroMs;
    public string CategoryName => Category?.Id is null ? "" : Category.Label;
    public string ChunksSort => (HasError ? "0" : "1") + Chunks;
    partial void OnCategoryChanged(CategoryChoice? oldValue, CategoryChoice? newValue)
    {
        // A recycled grid row's ComboBox pushes null before its items are set; never let that clear the choice
        if (newValue is null) { if (oldValue is not null) Category = oldValue; return; }
        Row.CategoryId = newValue.Id; OnPropertyChanged(nameof(CategoryName));
    }
    partial void OnAutomationCategoryChanged(string value) => Row.AutomationCategory = value;
    public void Notify(string property) => OnPropertyChanged(property);
    public void Refresh() { foreach (var p in new[] { nameof(Title), nameof(Artist), nameof(Duration), nameof(Intro), nameof(Chunks), nameof(HasError), nameof(ErrorText), nameof(DurationMs), nameof(IntroMs), nameof(ChunksSort) }) OnPropertyChanged(p); AutomationCategory = Row.AutomationCategory; }
}

public sealed record ImportResultRow(string File, string Status, bool Ok, string Note);

public sealed partial class ImportViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public ImportViewModel(MainViewModel main)
    {
        _main = main;
        BaseFolder = main.State.Preferences.ImportBaseFolder ?? "";
        _filenamePattern = PatternChoices.First(c => c.Pattern == FilenameParser.FromKey(main.State.Preferences.FilenamePattern));
    }

    public ObservableCollection<ImportRow> Rows { get; } = new();
    public ObservableCollection<CategoryChoice> CategoryChoices { get; } = new();
    public ObservableCollection<CategoryChoice> BulkChoices { get; } = new();
    public ObservableCollection<ImportResultRow> Results { get; } = new();
    public string[] ModelChoices { get; } = { "tiny (fastest)", "base", "small" };
    private List<Category> _categories = new();
    private int _scanning;

    [ObservableProperty] private string _baseFolder = "";
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private int _scanDone;
    [ObservableProperty] private int _scanTotal;
    [ObservableProperty] private CategoryChoice? _bulkCategory;
    [ObservableProperty] private bool _showNewCategory;
    [ObservableProperty] private string _newCatName = "";
    [ObservableProperty] private string _newCatCode = "";
    [ObservableProperty] private string _newCatColor = "#888888";
    [ObservableProperty] private bool _importing;
    [ObservableProperty] private bool _hasResults;
    [ObservableProperty] private int _importedWithFiles;
    [ObservableProperty] private string _introModel = "small";
    [ObservableProperty] private string _introStatus = "idle";
    [ObservableProperty] private int _introDone;
    [ObservableProperty] private int _introTotal;
    [ObservableProperty] private string _introResult = "";
    private List<string> _importedIds = new();
    private IntroJob? _introJob;

    public bool HasRows => Rows.Count > 0;
    public string ScannedLabel => $"{Rows.Count} file{(Rows.Count == 1 ? "" : "s")} scanned";
    public string ScanLabel => $"Scanning {ScanDone} / {ScanTotal} files…";
    public int SelectedCount => Rows.Count(r => r.Selected);
    public string ApplyLabel => $"Apply to selected ({SelectedCount})";
    public string DeleteLabel => $"Delete selected ({SelectedCount})";
    public bool CanApplyBulk => BulkCategory?.Id is not null && SelectedCount > 0;
    public bool CanDeleteSelected => SelectedCount > 0;
    public string ImportLabel => Importing ? "Importing…" : $"Import all ({Rows.Count})";
    public bool CanImport => !Importing && !IsScanning && Rows.Count > 0;
    public string ImportSelectedLabel => Importing ? "Importing…" : $"Import selected ({SelectedCount})";
    public bool CanImportSelected => !Importing && !IsScanning && SelectedCount > 0;
    public bool CanCreateCat => NewCatName.Trim().Length > 0 && NewCatCode.Trim().Length > 0;
    public bool ShowIntroBar => HasResults && ImportedWithFiles > 0;
    public int ExistingCount => Rows.Count(r => r.AlreadyInLibrary);
    public bool HasExisting => ExistingCount > 0;
    public bool CanUpdateExisting => !Importing && !IsScanning && HasExisting;
    public string UpdateExistingLabel => Importing ? "Updating…" : $"Update {ExistingCount} song{(ExistingCount == 1 ? "" : "s")} already in the library from these files";
    internal void ExistingChanged() { OnPropertyChanged(nameof(ExistingCount)); OnPropertyChanged(nameof(CanUpdateExisting)); OnPropertyChanged(nameof(HasExisting)); OnPropertyChanged(nameof(UpdateExistingLabel)); }
    public string IntroCountLabel => $"{ImportedWithFiles} song{(ImportedWithFiles == 1 ? "" : "s")} imported with file paths";
    public bool IntroIdle => IntroStatus == "idle";
    public bool IntroRunning => IntroStatus == "running";
    public bool IntroFinished => IntroStatus is "done" or "cancelled" or "failed";
    public string IntroProgress => $"{IntroDone}/{IntroTotal}";
    [ObservableProperty] private double _introFraction;   // how far through the song being listened to
    partial void OnIntroFractionChanged(double value) => OnPropertyChanged(nameof(IntroPct));
    public double IntroPct => IntroTotal == 0 ? 0 : Math.Min(100.0, (IntroDone + IntroFraction) * 100.0 / IntroTotal);

    // ── File-name reading for MP3s without ID3 tags ───────────────────────────
    public sealed record PatternChoice(FilenamePattern Pattern, string Label);
    public List<PatternChoice> PatternChoices { get; } = FilenameParser.Choices.Select(c => new PatternChoice(c.Pattern, c.Label)).ToList();
    [ObservableProperty] private PatternChoice? _filenamePattern;
    public FilenamePattern FilenamePatternValue => FilenamePattern?.Pattern ?? Core.Scanner.FilenamePattern.ArtistTitle;
    partial void OnFilenamePatternChanged(PatternChoice? oldValue, PatternChoice? newValue)
    {
        if (newValue is null) { if (oldValue is not null) FilenamePattern = oldValue; return; }   // a recycled ComboBox pushes null
        _main.State.Preferences.FilenamePattern = FilenameParser.KeyOf(newValue.Pattern); _main.State.SavePrefs();
        // re-read the file names of the rows already listed; values the files' own data supplies are never touched
        foreach (var r in Rows.Where(r => r.Row.UsesFilenamePattern))
        {
            ImportService.ApplyFilenamePattern(r.Row, newValue.Pattern);
            r.Refresh();
        }
        RowsChanged();
    }

    partial void OnBaseFolderChanged(string value) { _main.State.Preferences.ImportBaseFolder = value; _main.State.SavePrefs(); }
    partial void OnBulkCategoryChanged(CategoryChoice? value)
    {
        OnPropertyChanged(nameof(CanApplyBulk));
        if (value?.Id == "__new__") { ShowNewCategory = true; BulkCategory = BulkChoices[0]; }
    }
    partial void OnImportingChanged(bool value) { foreach (var p in new[] { nameof(ImportLabel), nameof(CanImport), nameof(ImportSelectedLabel), nameof(CanImportSelected), nameof(CanUpdateExisting) }) OnPropertyChanged(p); ExistingChanged(); }
    partial void OnIsScanningChanged(bool value) { OnPropertyChanged(nameof(CanImport)); OnPropertyChanged(nameof(CanImportSelected)); }
    partial void OnScanDoneChanged(int value) => OnPropertyChanged(nameof(ScanLabel));
    partial void OnScanTotalChanged(int value) => OnPropertyChanged(nameof(ScanLabel));
    partial void OnNewCatNameChanged(string value) => OnPropertyChanged(nameof(CanCreateCat));
    partial void OnNewCatCodeChanged(string value) => OnPropertyChanged(nameof(CanCreateCat));
    partial void OnHasResultsChanged(bool value) => OnPropertyChanged(nameof(ShowIntroBar));
    partial void OnImportedWithFilesChanged(int value) { OnPropertyChanged(nameof(ShowIntroBar)); OnPropertyChanged(nameof(IntroCountLabel)); }
    partial void OnIntroStatusChanged(string value) { OnPropertyChanged(nameof(IntroIdle)); OnPropertyChanged(nameof(IntroRunning)); OnPropertyChanged(nameof(IntroFinished)); }
    partial void OnIntroDoneChanged(int value) { OnPropertyChanged(nameof(IntroProgress)); OnPropertyChanged(nameof(IntroPct)); }
    partial void OnIntroTotalChanged(int value) { OnPropertyChanged(nameof(IntroProgress)); OnPropertyChanged(nameof(IntroPct)); }

    private void RowsChanged()
    {
        foreach (var p in new[] { nameof(HasRows), nameof(ScannedLabel), nameof(SelectedCount), nameof(ApplyLabel), nameof(DeleteLabel), nameof(CanApplyBulk), nameof(CanDeleteSelected), nameof(ImportLabel), nameof(CanImport), nameof(ImportSelectedLabel), nameof(CanImportSelected) }) OnPropertyChanged(p);
        ExistingChanged();
    }

    public override Task OnActivatedAsync() => RunAsync(() =>
    {
        var cats = _main.State.Library.ListCategories(_main.Tenant);
        OnUi(() => ApplyCategories(cats));
    });

    /// <summary>Rebuild the category choices; every row takes the choice matching its Row.CategoryId. Runs on the UI thread.</summary>
    private void ApplyCategories(List<Category> cats)
    {
        {
            _categories = cats;
            // Clearing the choice list makes the grid's drop-downs push "nothing selected", which the row guard
            // answers by restoring a stale choice: read every row's category first.
            var wanted = Rows.ToDictionary(r => r, r => r.Row.CategoryId);
            var keep = BulkCategory?.Id;
            CategoryChoices.Clear(); CategoryChoices.Add(new CategoryChoice(null, "— uncategorized —"));
            BulkChoices.Clear(); BulkChoices.Add(new CategoryChoice(null, "Set category for selected…")); BulkChoices.Add(new CategoryChoice("__new__", "+ New category…"));
            foreach (var c in cats.Where(c => !c.IsUncategorized)) { var ch = new CategoryChoice(c.Id, $"{c.ShortCode} — {c.Name}"); CategoryChoices.Add(ch); BulkChoices.Add(ch); }
            BulkCategory = BulkChoices.FirstOrDefault(b => b.Id == keep && keep != "__new__") ?? BulkChoices[0];
            foreach (var r in Rows) { var cur = wanted.GetValueOrDefault(r); r.Category = CategoryChoices.FirstOrDefault(c => c.Id == cur) ?? CategoryChoices[0]; r.Notify(nameof(ImportRow.CategoryChoices)); }
        }
    }

    // ── Files in ──────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task BrowseBase() { var p = await Dialogs.PickFolderAsync("Select Audio Folder", BaseFolder); if (p is not null) { BaseFolder = p; ApplyBaseFolder(); } }

    public void ApplyBaseFolder()
    {
        foreach (var r in Rows)
        {
            r.Row.FilePath = BuildFilePath(r.FileName, r.RelativePath);
            if (r.AlreadyInLibrary || r.HasImportError) { r.AlreadyInLibrary = false; r.ImportError = null; }   // the path changed: try again from scratch
            var auto = ImportService.ExtractAutoCat(r.Row.FilePath);
            if (auto.Length == 0) auto = ImportService.ExtractAutoCat(r.RelativePath);
            if (auto.Length > 0) r.AutomationCategory = auto;
        }
    }

    /// <summary>Where the song's file_path will point: the scanned path itself, or the base folder plus the relative path when a base folder is set.</summary>
    private string BuildFilePath(string fileName, string relOrFull)
    {
        var baseF = BaseFolder.Trim();
        if (baseF.Length == 0) return relOrFull;
        var sep = baseF.Contains('/') ? '/' : '\\';
        baseF = baseF.TrimEnd('/', '\\');
        var rel = Path.IsPathRooted(relOrFull) ? Path.GetFileName(relOrFull) : relOrFull;
        var parts = rel.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        var baseLast = baseF.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        if (parts.Count > 1 && string.Equals(parts[0], baseLast, StringComparison.OrdinalIgnoreCase)) parts.RemoveAt(0);
        return baseF + sep + string.Join(sep, parts.Count > 0 ? parts : new List<string> { fileName });
    }

    [RelayCommand]
    private async Task BrowseFiles()
    {
        var files = await Dialogs.PickFilesAsync("Select audio files (WAV, MP3)", new[] { Dialogs.ImportAudioType }, _main.State.Settings.MusicFolder);
        await AddFiles(files.Select(f => (f, Path.GetFileName(f))).ToList());
    }

    [RelayCommand]
    private async Task BrowseFolder()
    {
        var folder = await Dialogs.PickFolderAsync("Select a folder of audio files (WAV, MP3)", _main.State.Settings.MusicFolder);
        if (folder is null) return;
        await AddFolder(folder);
    }

    /// <summary>Pick a folder and import everything in it (all WAVs, recursively) in one step.</summary>
    [RelayCommand]
    private async Task ImportFolder()
    {
        var folder = await Dialogs.PickFolderAsync("Select a folder to import (all WAV and MP3 files in it and its subfolders)", _main.State.Settings.MusicFolder);
        if (folder is null) return;
        var before = Rows.ToHashSet();
        await AddFolder(folder);
        var added = Rows.Where(r => !before.Contains(r)).ToList();
        if (added.Count == 0) { Error = "No WAV or MP3 files were found in that folder."; return; }
        var errors = added.Count(r => r.HasError);
        var ok = await Dialogs.ConfirmAsync($"Import {added.Count} file{(added.Count == 1 ? "" : "s")} from\n{folder}\n\n{(errors > 0 ? $"{errors} could not be fully read (they import with what was found). " : "")}Songs without a category go to \"??\" inactive; you can set categories on the review list first instead.",
            "Import folder", "Import now", "Review first");
        if (!ok) return;
        await ImportRows(added);
    }

    public async Task AddFolder(string folder)
    {
        var root = Path.GetFileName(folder.TrimEnd('/', '\\'));
        List<string> files;
        try { files = await Task.Run(() => AudioFormats.EnumerateIn(folder).ToList()); }
        catch (Exception e) { Error = e.Message; return; }
        await AddFiles(files.Select(f => (f, root + "/" + Path.GetRelativePath(folder, f).Replace('\\', '/'))).ToList());
    }

    public async Task AddDropped(IEnumerable<string> paths)
    {
        var list = new List<(string, string)>();
        foreach (var p in paths)
        {
            if (Directory.Exists(p)) { await AddFolder(p); continue; }
            if (AudioFormats.IsSupported(p)) list.Add((p, Path.GetFileName(p)));
        }
        if (list.Count > 0) await AddFiles(list);
    }

    private async Task AddFiles(List<(string Path, string Rel)> files)
    {
        files = files.Where(f => AudioFormats.IsSupported(f.Path)).ToList();
        if (files.Count == 0) return;
        _scanning++; IsScanning = true; ScanTotal += files.Count;
        try
        {
            foreach (var chunk in files.Chunk(20))
            {
                var scanned = await Task.Run(() => chunk.Select(f => (f, Row: _main.State.Import.Scan(f.Path, FilenamePatternValue))).ToList());
                foreach (var (f, row) in scanned)
                {
                    row.FilePath = f.Path;   // the file's real path on this machine; never rewritten
                    if (row.AutomationCategory.Length == 0)
                    {
                        var auto = ImportService.ExtractAutoCat(f.Rel);
                        if (auto.Length == 0) auto = ImportService.ExtractAutoCat(f.Path);
                        if (auto.Length > 0) row.AutomationCategory = auto;
                    }
                    var ir = new ImportRow(this, row, f.Rel, f.Path);
                    ir.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ImportRow.Selected)) RowsChanged(); };
                    Rows.Add(ir);
                }
                ScanDone += chunk.Length;
                RowsChanged();
            }
        }
        finally
        {
            if (--_scanning == 0) { IsScanning = false; ScanDone = 0; ScanTotal = 0; }
        }
    }

    // ── Toolbar ───────────────────────────────────────────────────────────────

    [RelayCommand] private void SelectAll(bool on) { foreach (var r in Rows) r.Selected = on; RowsChanged(); }

    [RelayCommand]
    private void ApplyBulk()
    {
        if (BulkCategory?.Id is not string cid || cid == "__new__") return;
        var choice = CategoryChoices.FirstOrDefault(c => c.Id == cid);
        foreach (var r in Rows.Where(r => r.Selected)) r.Category = choice;
        BulkCategory = BulkChoices[0];
    }

    [RelayCommand] private void CancelNewCategory() { ShowNewCategory = false; NewCatName = ""; NewCatCode = ""; NewCatColor = "#888888"; }

    [RelayCommand]
    private async Task CreateAndApply()
    {
        if (!CanCreateCat) return;
        try
        {
            var code = NewCatCode.Trim().ToUpperInvariant();
            if (code.Length > 3) code = code[..3];   // the library keeps three characters
            var name = NewCatName.Trim();
            var cat = new Category { Name = name, ShortCode = code, Color = NewCatColor };
            var tenant = _main.Tenant;
            if (code == "??") { await Dialogs.AlertAsync("?? is the code of the uncategorized category. Choose another code."); return; }
            var existing = await Task.Run(() => _main.State.Library.ListCategories(tenant));
            if (existing.FirstOrDefault(c => string.Equals(c.ShortCode, code, StringComparison.OrdinalIgnoreCase) || string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) is { } dup)
            {
                await Dialogs.AlertAsync($"A category \"{dup.Name}\" ({dup.ShortCode}) already exists. Choose it from the list, or use a different name and code.");
                return;
            }
            await Task.Run(() => _main.State.Library.CreateCategory(tenant, cat));
            // the selected rows get the new category first, then the choice list is rebuilt from the rows (no waiting on a posted refresh)
            foreach (var r in Rows.Where(r => r.Selected)) r.Row.CategoryId = cat.Id;
            List<Category> cats;
            try { cats = await Task.Run(() => _main.State.Library.ListCategories(tenant)); }
            catch { cats = existing.Append(cat).ToList(); }   // the category exists: still show it and apply it
            ApplyCategories(cats);
            CancelNewCategory();
        }
        catch (Exception e) { await Dialogs.AlertAsync("Failed to create category: " + e.Message); }
    }

    [RelayCommand]
    private async Task DeleteSelected()
    {
        var n = SelectedCount; if (n == 0) return;
        var (ok, deleteFiles) = await Dialogs.ConfirmWithOptionAsync($"Remove {n} selected song{(n == 1 ? "" : "s")} from the list?",
            $"Also move the {(n == 1 ? "file" : $"{n} files")} to the Recycle Bin", "Remove from list", "Remove");
        if (!ok) return;
        await RemoveRows(Rows.Where(r => r.Selected).ToList(), deleteFiles);
    }

    [RelayCommand]
    private async Task RemoveRow(ImportRow r)
    {
        var (ok, deleteFile) = await Dialogs.ConfirmWithOptionAsync($"Remove \"{(r.Row.Title.Length > 0 ? r.Row.Title : r.FileName)}\" from the list?",
            "Also move the file to the Recycle Bin", "Remove from list", "Remove");
        if (!ok) return;
        await RemoveRows(new List<ImportRow> { r }, deleteFile);
    }

    /// <summary>Take rows off the list; optionally recycle their files. Rows whose file could not be
    /// recycled stay in the list so nothing is lost silently.</summary>
    private async Task RemoveRows(List<ImportRow> rows, bool deleteFiles)
    {
        var failures = new List<string>();
        if (deleteFiles)
        {
            failures = await Task.Run(() => RecycleBin.Delete(rows.Select(r => r.SourcePath)));
            var failedPaths = failures.Select(f => f.Split(": ")[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            rows = rows.Where(r => !failedPaths.Contains(Path.GetFullPath(r.SourcePath)) && !failedPaths.Contains(r.SourcePath)).ToList();
        }
        foreach (var r in rows) Rows.Remove(r);
        RowsChanged();
        if (failures.Count > 0) await Dialogs.AlertAsync($"{failures.Count} file(s) were not moved to the Recycle Bin and stay in the list:\n\n{string.Join("\n", failures.Take(15))}");
    }

    [RelayCommand]
    private void Clear() { Rows.Clear(); Results.Clear(); HasResults = false; RowsChanged(); }

    public async Task OpenDetails(ImportRow r)
    {
        var owner = MainWindow; if (owner is null) return;
        var win = new ImportDetailsWindow(r, _main);
        await win.ShowDialog(owner);
        r.Refresh();
    }

    // ── Import ────────────────────────────────────────────────────────────────

    [RelayCommand]
    private Task Import() => CanImport ? ImportRows(Rows.ToList()) : Task.CompletedTask;

    [RelayCommand]
    private Task ImportSelected() => CanImportSelected ? ImportRows(Rows.Where(r => r.Selected).ToList()) : Task.CompletedTask;

    internal async Task ImportRows(List<ImportRow> rows)
    {
        if (rows.Count == 0) return;
        Importing = true; Error = null;
        try
        {
            var t = _main.Tenant;
            var results = await Task.Run(() => _main.State.Import.Confirm(t, rows.Select(r => r.Row)));
            Results.Clear();
            var okIds = new List<(string Id, string Path, string Title, bool HasBpm)>();
            for (int i = 0; i < results.Count && i < rows.Count; i++)
            {
                var res = results[i];
                var ok = res.SongId is not null && res.Error is null;
                Results.Add(new ImportResultRow(res.FileName, ok ? "✓ Imported" : "✗ " + res.Error, ok, res.ArtistCreated ? "+ artist created" : ""));
                if (ok) { Rows.Remove(rows[i]); if (rows[i].Row.FilePath.Length > 0) okIds.Add((res.SongId!, rows[i].Row.FilePath, rows[i].Row.Title, rows[i].Row.Bpm > 0)); }
                else { rows[i].ImportError = res.Error ?? "not imported"; rows[i].AlreadyInLibrary = res.ExistingSongId is not null; }
            }
            HasResults = true; RowsChanged();
            _importedIds = okIds.Select(x => x.Id).ToList();
            ImportedWithFiles = okIds.Count; IntroStatus = "idle"; IntroResult = ""; _introJob = null;
            if (okIds.Any(x => !x.HasBpm) && _main.State.ActiveBpmJob?.IsRunning != true)
            {
                var job = new BpmJob(_main.State.Db, t, okIds.Where(x => !x.HasBpm).Select(x => (x.Id, Core.Scanner.AudioPaths.ResolveAudioFile(x.Path, _main.State.Settings.MusicFolder) ?? x.Path)).ToList(), false, "");
                _main.State.ActiveBpmJob = job;
                _ = job.Run();
            }
        }
        catch (Exception e) { await Dialogs.AlertAsync("Import failed: " + e.Message); }
        finally { Importing = false; }
    }

    /// <summary>Rows refused because the file is already a song: refresh those songs from the file's tags instead.</summary>
    [RelayCommand]
    private async Task UpdateExisting()
    {
        var rows = Rows.Where(r => r.AlreadyInLibrary).ToList();
        if (rows.Count == 0 || Importing) return;
        if (!await Dialogs.ConfirmAsync($"Update {rows.Count} song{(rows.Count == 1 ? "" : "s")} in the library from these files?\n\nTitle, artist, album and year are replaced with what the file itself says (its tags or CART/SCOT data). Category, markers and play history are kept. Values guessed from a file name are never used.", "Update songs", "Update")) return;
        Importing = true; Error = null;
        try
        {
            var t = _main.Tenant;
            var results = await Task.Run(() => _main.State.Import.UpdateExisting(t, rows.Select(r => r.Row)));
            Results.Clear();
            for (int i = 0; i < results.Count && i < rows.Count; i++)
            {
                var res = results[i]; var ok = res.SongId is not null && res.Error is null;
                Results.Add(new ImportResultRow(res.FileName, ok ? "✓ Updated from the file" : "✗ " + res.Error, ok, res.ArtistCreated ? "+ artist created" : ""));
                if (ok) Rows.Remove(rows[i]); else { rows[i].ImportError = res.Error; rows[i].AlreadyInLibrary = false; }
            }
            HasResults = true; RowsChanged(); ExistingChanged();
        }
        catch (Exception e) { await Dialogs.AlertAsync("Update failed: " + e.Message); }
        finally { Importing = false; ExistingChanged(); }
    }

    // ── Post-import intro detection ───────────────────────────────────────────

    [RelayCommand]
    private async Task DetectIntros()
    {
        if (_importedIds.Count == 0) return;
        try
        {
            if (!await IntroPreflight.EnsureReadyAsync(_main.State, IntroModel)) return;
            var t = _main.Tenant;
            var songs = await Task.Run(() => _main.State.Library.ListSongs(t));
            var work = songs.Where(s => _importedIds.Contains(s.Id) && s.FilePath.Length > 0).Select(s => (s.Id, s.Title, s.FilePath)).ToList();
            if (work.Count == 0) throw new DomainException("No songs found matching the given filters.");
            if (IntroJob.Busy) throw new DomainException("The intro detector is busy. Try again in a few minutes.");
            var model = IntroModel.Split(' ')[0];
            // saved to the library and written into each WAV's CART chunk as soon as they are found
            var job = new IntroJob(_main.State.Intros, work, model, writeCart: true, _main.State.Settings.MusicFolder);
            _introJob = job; _main.State.ActiveIntroJob = job;
            IntroTotal = job.Total; IntroDone = 0; IntroStatus = "running";
            job.Changed += () => OnUi(() => OnIntroChanged(job));
            _ = job.Run();
        }
        catch (Exception e) { await Dialogs.AlertAsync("Failed to start intro detection: " + e.Message); }
    }

    private void OnIntroChanged(IntroJob job)
    {
        if (job != _introJob) return;
        IntroDone = job.Completed; IntroFraction = job.IsRunning ? job.Fraction : 0;
        if (job.IsRunning) return;
        IntroStatus = job.Status;
        if (job.Status == "done")
        {
            List<IntroJob.ItemResult> ok; lock (job.Results) ok = job.Results.Where(r => r.Status == "ok" && r.IntroMs is int).ToList();
            _ = Task.Run(() =>
            {
                try
                {
                    var res = _main.State.AiApply.ApplyIntros(_main.Tenant, ok.Select(r => new AiApplyService.IntroEntry(r.SongId, r.IntroMs!.Value)).ToList(), job.WriteCart, _main.State.Settings.MusicFolder, keepLibraryValueWhenCartFails: true);
                    OnUi(() => IntroResult = $"✓ {ok.Count} intros detected, {res.Applied} saved, {res.CartWrites} written to CART" + (res.Errors.Count > 0 ? $"; {res.Errors.Count} not fully saved ({res.Errors[0]})" : ""));
                }
                catch (Exception e) { OnUi(() => IntroResult = $"✓ {ok.Count} intros detected — apply failed: {e.Message}"); }
            });
        }
        else IntroResult = job.Status + (job.Error is not null ? $": {job.Error}" : "");
    }

    [RelayCommand] private void CancelIntros() { _introJob?.Cancel(); IntroStatus = "cancelled"; IntroResult = "cancelled"; }
}
