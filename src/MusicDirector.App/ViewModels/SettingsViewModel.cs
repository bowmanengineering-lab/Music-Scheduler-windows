using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Export;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

public sealed partial class FieldChip : ObservableObject
{
    public string Field { get; }
    [ObservableProperty] private string _label;
    public string Width { get; set; }
    public FieldChip(string field, string label, string width = "") { Field = field; _label = label; Width = width; }
}

public sealed record FormatChoice(string Key, string Label);
public sealed record AvailableField(string Key, string Label);
public sealed record DelimiterChoice(string Value, string Label);

public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Busy)) OnPropertyChanged(nameof(CanSave)); };
        _main.AsPlayedAuto.Changed += () => OnUi(() => AsPlayedAutoStatus = AsPlayedStatusText());
    }

    public List<FormatChoice> Formats { get; } = ExportEngines.FormatTypes.Values.Select(f => new FormatChoice(f.Key, f.Label)).ToList();
    public List<AvailableField> AvailableFields { get; } = ExportEngines.CustomFields.Select(kv => new AvailableField(kv.Key, kv.Value)).ToList();
    public List<DelimiterChoice> Delimiters { get; } = new() { new(",", ", comma"), new("\t", "⇥ tab"), new("|", "| pipe"), new(";", "; semicolon") };

    [ObservableProperty] private string _musicFolder = "";
    [ObservableProperty] private string _scanErrorCsvPath = "";
    [ObservableProperty] private string _abyssmediaBpmPath = "";
    [ObservableProperty] private FormatChoice? _exportFormat;
    [ObservableProperty] private string _exportOutputPath = "";
    [ObservableProperty] private bool _exportAudioByPath;   // FAAI/PlayIt log: Track ID is the audio file path instead of the cart id
    [ObservableProperty] private FormatChoice? _export2Format;
    [ObservableProperty] private string _export2OutputPath = "";
    [ObservableProperty] private string _printHeader = "";
    [ObservableProperty] private bool _printPageNumbers = true;
    [ObservableProperty] private int _printEntriesPerPage;
    [ObservableProperty] private DelimiterChoice? _customDelimiter;
    [ObservableProperty] private bool _apiKeySet;
    [ObservableProperty] private string _apiKeyMasked = "";
    [ObservableProperty] private bool _apiKeyChangeMode;
    [ObservableProperty] private string _newApiKey = "";
    [ObservableProperty] private bool _showNewKey;
    [ObservableProperty] private string _revealedKey = "";
    [ObservableProperty] private bool _mailgunKeySet;
    [ObservableProperty] private string _mailgunKeyMasked = "";
    [ObservableProperty] private bool _mailgunKeyChangeMode;
    [ObservableProperty] private string _newMailgunKey = "";
    [ObservableProperty] private string _mailgunDomain = "";
    [ObservableProperty] private string _appBaseUrl = "";
    [ObservableProperty] private string _databasePath = "";
    [ObservableProperty] private string _secretKeyPath = "";

    // ── As-played log (reconcile with what aired) ──
    public sealed record AsPlayedSystemChoice(string Key, string Label);
    public List<AsPlayedSystemChoice> AsPlayedSystems { get; } = new() { new("futuri", "Futuri Automation"), new("playit", "PlayIt"), new("custom", "Custom") };
    [ObservableProperty] private AsPlayedSystemChoice? _asPlayedSystem;
    [ObservableProperty] private string _asPlayedFolder = "";
    [ObservableProperty] private string _asPlayedFile = "";
    [ObservableProperty] private bool _asPlayedAuto;
    [ObservableProperty] private string _asPlayedTime = "02:00";
    [ObservableProperty] private bool _asPlayedSeveralStations;
    [ObservableProperty] private DelimiterChoice? _asPlayedDelimiter;
    [ObservableProperty] private bool _asPlayedHasHeader = true;
    [ObservableProperty] private string _asPlayedTimeColumn = "";
    [ObservableProperty] private string _asPlayedArtistColumn = "";
    [ObservableProperty] private string _asPlayedTitleColumn = "";
    [ObservableProperty] private string _asPlayedTimeFormats = "";
    [ObservableProperty] private string _asPlayedResolves = "";
    [ObservableProperty] private string _asPlayedAutoStatus = "";
    private bool _loadingAsPlayed;
    private int _asPlayedVersion;
    public bool AsPlayedIsCustom => AsPlayedSystem?.Key == "custom";
    private static AsPlayedProfile AsPlayedPreset(string? key) => AsPlayedProfile.Preset(key) ?? AsPlayedProfile.Futuri;
    public string AsPlayedFolderDefault => AsPlayedPreset(AsPlayedSystem?.Key).FolderTemplate;
    public string AsPlayedFileDefault => AsPlayedPreset(AsPlayedSystem?.Key).FileTemplate;
    public string AsPlayedTimeFormatsDefault => string.Join("; ", AsPlayedProfile.DefaultTimeFormats);
    partial void OnAsPlayedSystemChanged(AsPlayedSystemChoice? value)
    {
        OnPropertyChanged(nameof(AsPlayedIsCustom)); OnPropertyChanged(nameof(AsPlayedFolderDefault)); OnPropertyChanged(nameof(AsPlayedFileDefault));
        RefreshAsPlayedResolves();
    }
    partial void OnAsPlayedFolderChanged(string value) { OnPropertyChanged(nameof(AsPlayedStationNote)); RefreshAsPlayedResolves(); }
    partial void OnAsPlayedFileChanged(string value) { OnPropertyChanged(nameof(AsPlayedStationNote)); RefreshAsPlayedResolves(); }
    partial void OnAsPlayedSeveralStationsChanged(bool value) => OnPropertyChanged(nameof(AsPlayedStationNote));
    /// <summary>With several stations, one shared file path would make every station read the same file.</summary>
    public string AsPlayedStationNote =>
        AsPlayedSeveralStations && !((string.IsNullOrWhiteSpace(AsPlayedFolder) ? AsPlayedFolderDefault : AsPlayedFolder) + (string.IsNullOrWhiteSpace(AsPlayedFile) ? AsPlayedFileDefault : AsPlayedFile)).Contains("{station}", StringComparison.OrdinalIgnoreCase)
            ? "With several stations, include {station} in the folder or file name so each station reads its own file." : "";
    partial void OnExportOutputPathChanged(string value) => RefreshAsPlayedResolves();   // {export}

    /// <summary>The settings the as-played fields describe (for the sample path, and to save).</summary>
    private Core.Models.AppSettings AsPlayedSettings() => new()
    {
        AsPlayedSystem = AsPlayedSystem?.Key ?? "futuri", AsPlayedFolder = AsPlayedFolder, AsPlayedFile = AsPlayedFile, ExportOutputPath = ExportOutputPath,
        AsPlayedFormat = new JsonObject
        {
            ["delimiter"] = AsPlayedDelimiter?.Value ?? ",", ["hasHeader"] = AsPlayedHasHeader,
            ["timeColumn"] = AsPlayedTimeColumn.Trim(), ["artistColumn"] = AsPlayedArtistColumn.Trim(), ["titleColumn"] = AsPlayedTitleColumn.Trim(),
            ["timeFormats"] = new JsonArray(AsPlayedTimeFormats.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
        },
    };

    /// <summary>"Resolves to: ..." for today, with a note when the file is there. The existence check can be slow on a network share, so it runs off the UI thread.</summary>
    private void RefreshAsPlayedResolves()
    {
        if (_loadingAsPlayed) return;
        var version = ++_asPlayedVersion;
        var t = _main.State.Tenant;
        if (t is null) { AsPlayedResolves = ""; return; }
        var s = AsPlayedSettings();
        var svc = _main.State.AsPlayed;
        var dbPath = _main.State.Db.Path;
        _ = Task.Run(() =>
        {
            string text;
            try
            {
                var r = AsPlayedService.ResolvePath(s, svc.StationCode(t), DateOnly.FromDateTime(DateTime.Today), dbPath);
                text = r.Path is null ? "Problem: " + r.Problem : r.Path + (File.Exists(r.Path) ? "   (today's file is there)" : "   (no file for today yet)");
            }
            catch (Exception e) { text = "Problem: " + e.Message; }
            OnUi(() => { if (version == _asPlayedVersion) AsPlayedResolves = text; });
        });
    }

    private string AsPlayedStatusText()
    {
        var a = _main.AsPlayedAuto;
        var ran = a.LastRun is { } r ? $"Last reconciled {r:yyyy-MM-dd HH:mm}: {a.LastSummary}" : "";
        if (a.LastError is { Length: > 0 } err) return "Last problem: " + err + (ran.Length > 0 ? "   " + ran : "");
        return ran.Length > 0 ? ran : AsPlayedAuto ? "Not reconciled yet." : "Off.";
    }

    public ObservableCollection<FieldChip> CustomFields { get; } = new();
    public ObservableCollection<FieldChip> PrintColumns { get; } = new();

    public bool ExportIsCustom => ExportFormat?.Key == "custom";
    public bool ExportIsFaai => ExportFormat?.Key == "faai" || Export2Format?.Key == "faai";
    public string ApiKeyDisplay => ApiKeySet ? (RevealedKey.Length > 0 ? RevealedKey : ApiKeyMasked) : "Not configured";
    public string ApiKeyButton => ApiKeySet ? "Change" : "Set Key";
    public string RevealButton => RevealedKey.Length > 0 ? "Hide" : "Reveal";
    public string MailgunDisplay => MailgunKeySet ? MailgunKeyMasked : "Not configured";
    public string MailgunButton => MailgunKeyChangeMode ? "Cancel" : (MailgunKeySet ? "Change" : "Set Key");

    partial void OnExportFormatChanged(FormatChoice? value) { OnPropertyChanged(nameof(ExportIsCustom)); OnPropertyChanged(nameof(ExportIsFaai)); }
    partial void OnExport2FormatChanged(FormatChoice? value) => OnPropertyChanged(nameof(ExportIsFaai));
    partial void OnApiKeySetChanged(bool value) { OnPropertyChanged(nameof(ApiKeyDisplay)); OnPropertyChanged(nameof(ApiKeyButton)); }
    partial void OnRevealedKeyChanged(string value) { OnPropertyChanged(nameof(ApiKeyDisplay)); OnPropertyChanged(nameof(RevealButton)); }
    partial void OnApiKeyMaskedChanged(string value) => OnPropertyChanged(nameof(ApiKeyDisplay));
    partial void OnMailgunKeySetChanged(bool value) { OnPropertyChanged(nameof(MailgunDisplay)); OnPropertyChanged(nameof(MailgunButton)); }
    partial void OnMailgunKeyChangeModeChanged(bool value) => OnPropertyChanged(nameof(MailgunButton));
    partial void OnMailgunKeyMaskedChanged(string value) => OnPropertyChanged(nameof(MailgunDisplay));

    public override Task OnActivatedAsync()
    {
        // the start-up check may already have found a newer build
        if (_main.AvailableUpdate is { } u && AvailableUpdate is null) { AvailableUpdate = u; UpdateStatus = $"Version {u.VersionText} is available; you have {CurrentVersion}."; }
        else if (AvailableUpdate is null && _main.UpdateCheckMessage is { } msg && UpdateStatus == "Not checked yet.") UpdateStatus = msg;
        return RunAsync(Load);
    }

    // ── Appearance ────────────────────────────────────────────────────────────
    /// <summary>The level (dBFS) below which audio counts as the end of a song when AI analysis detects the EOM.</summary>
    public decimal? EomLevel
    {
        get => (decimal)Core.Scanner.EomDetector.ClampLevel(_main.State.Preferences.EomThresholdDb);
        set
        {
            if (value is null) { OnPropertyChanged(); return; }   // a cleared box keeps the saved level and shows it again
            var v = Core.Scanner.EomDetector.ClampLevel((double)value.Value);
            if (v == _main.State.Preferences.EomThresholdDb) return;
            _main.State.Preferences.EomThresholdDb = v; _main.State.SavePrefs();
            OnPropertyChanged();
        }
    }
    public decimal EomMin => (decimal)Core.Scanner.EomDetector.MinLevelDb;
    public decimal EomMax => (decimal)Core.Scanner.EomDetector.MaxLevelDb;

    public sealed record ThemeChoice(string Key, string Label);
    public List<ThemeChoice> ThemeChoices { get; } = ThemeService.Choices.Select(c => new ThemeChoice(c.Key, c.Label)).ToList();
    private ThemeChoice? _theme;
    public ThemeChoice? Theme
    {
        get => _theme ??= ThemeChoices.FirstOrDefault(c => c.Key == (_main.State.Preferences.Theme ?? "system")) ?? ThemeChoices[0];
        set
        {
            if (value is null || ReferenceEquals(value, _theme)) return;   // a recycled ComboBox pushes null
            _theme = value; OnPropertyChanged();
            ThemeService.Apply(value.Key);
            _main.State.Preferences.Theme = value.Key == "system" ? null : value.Key;
            try { _main.State.SavePrefs(); } catch { /* the choice still applies for this session */ }
        }
    }

    // ── Updates ───────────────────────────────────────────────────────────────
    public string CurrentVersion => UpdateService.Current.ToString(3);
    [ObservableProperty] private string _updateStatus = "Not checked yet.";
    [ObservableProperty] private UpdateInfo? _availableUpdate;
    [ObservableProperty] private bool _updateBusy;
    [ObservableProperty] private bool _updateDownloading;
    [ObservableProperty] private double _updateProgress;
    public bool UpdateAvailable => AvailableUpdate is not null;
    private CancellationTokenSource? _updateCts;

    /// <summary>Leaving the page mid-download would orphan it (station switch rebuilds pages).</summary>
    public override bool HoldsWork => true;   // its colours are all theme resources; rebuilding would drop unsaved fields
    public override bool CanDeactivate()
    {
        if (!UpdateDownloading) return true;
        UpdateStatus = "Finish or cancel the download before leaving Settings.";
        return false;
    }

    [RelayCommand]
    private void CancelUpdate() => _updateCts?.Cancel();
    public string UpdateLabel => AvailableUpdate is null ? "" : $"Music Director {AvailableUpdate.VersionText} ({AvailableUpdate.SizeText})";
    partial void OnAvailableUpdateChanged(UpdateInfo? value) { OnPropertyChanged(nameof(UpdateAvailable)); OnPropertyChanged(nameof(UpdateLabel)); }

    [RelayCommand]
    private async Task CheckForUpdates()
    {
        if (UpdateBusy) return;
        UpdateBusy = true; UpdateStatus = "Checking…";
        try
        {
            var (u, msg) = await UpdateService.CheckAsync();
            AvailableUpdate = u; _main.AvailableUpdate = u; UpdateStatus = msg;
        }
        finally { UpdateBusy = false; }
    }

    [RelayCommand]
    private async Task InstallUpdate()
    {
        if (UpdateBusy || AvailableUpdate is not { } u) return;
        var st = _main.State;
        // only work that would really be lost: a job still running, or Detect Intros results waiting to be applied (jobs from AI Tools and Import save as they go)
        if (st.ActiveBpmJob?.IsRunning == true || st.ActiveIntroJob is { HoldsWork: true })
        {
            UpdateStatus = st.ActiveIntroJob is { IsRunning: false } ? "Detect Intros has results that have not been applied yet. Apply them (or Reset the page) first; the installer would close Music Director and lose them."
                : "A BPM or intro detection job is still running. Let it finish first; the installer would close Music Director and lose that work.";
            return;
        }
        if (!await Dialogs.ConfirmAsync($"Download Music Director {u.VersionText} ({u.SizeText}) and start its installer?\n\nThe installer closes Music Director when you click Install; your library and settings are kept.", "Update", "Download and install")) return;
        UpdateBusy = true; UpdateDownloading = true; UpdateProgress = 0; UpdateStatus = $"Downloading {u.VersionText}…";
        try
        {
            _updateCts = new CancellationTokenSource();
            var progress = new Progress<double>(pct => { UpdateProgress = pct; UpdateStatus = $"Downloading {u.VersionText}… {pct:0}%"; });
            var path = await UpdateService.DownloadAsync(u, progress, _updateCts.Token);
            // The installer closes this program itself when Install is clicked (and restarts it after),
            // so a cancelled wizard or a refused UAC prompt leaves Music Director running.
            UpdateService.LaunchInstaller(path);
            UpdateStatus = "The installer has started. Click Install there; it closes Music Director and opens the new version.";
        }
        catch (OperationCanceledException) { UpdateStatus = "Download cancelled."; }
        catch (Exception e)
        {
            UpdateStatus = "Update failed: " + e.Message;
        }
        finally { UpdateBusy = false; UpdateDownloading = false; _updateCts?.Dispose(); _updateCts = null; }
    }

    private void Load()
    {
        var s = _main.State.Settings.Get();
        var secrets = _main.State.Settings.Secrets;
        var key = secrets.Decrypt(s.AnthropicApiKey ?? "");
        var mg = secrets.Decrypt(s.MailgunApiKey ?? "");
        OnUi(() =>
        {
            MusicFolder = s.MusicFolder; ScanErrorCsvPath = s.ScanErrorCsvPath; AbyssmediaBpmPath = s.AbyssmediaBpmPath;
            ExportFormat = Formats.FirstOrDefault(f => f.Key == (s.ExportFormat ?? "csv")) ?? Formats[0];
            ExportOutputPath = s.ExportOutputPath; ExportAudioByPath = s.ExportAudioId == "path";
            Export2Format = Formats.FirstOrDefault(f => f.Key == (s.Export2Format ?? "print_html")) ?? Formats[^1];
            Export2OutputPath = s.Export2OutputPath;
            PrintHeader = s.PrintHeader; PrintPageNumbers = s.PrintPageNumbersBool; PrintEntriesPerPage = s.PrintEntriesPerPageInt;
            CustomFields.Clear();
            string delim = ",";
            JsonNode? fields = s.ExportCustomFields;
            if (fields is JsonObject o) { fields = o["fields"]; delim = o["delimiter"]?.GetValue<string>() ?? ","; }
            foreach (var f in ExportEngines.NormalizeFieldList(fields)) CustomFields.Add(new FieldChip(f.Field, f.Label));
            CustomDelimiter = Delimiters.FirstOrDefault(d => d.Value == delim) ?? Delimiters[0];
            PrintColumns.Clear();
            foreach (var f in ExportEngines.NormalizeFieldList(s.PrintColumns, keepWidth: true)) PrintColumns.Add(new FieldChip(f.Field, f.Label, f.Width));
            ApiKeySet = key.Length > 0; ApiKeyMasked = Core.Security.SecretStore.Mask(key); ApiKeyChangeMode = false; NewApiKey = ""; RevealedKey = "";
            MailgunKeySet = mg.Length > 0; MailgunKeyMasked = mg.Length > 4 ? new string('•', 8) + mg[^4..] : new string('•', mg.Length);
            MailgunKeyChangeMode = false; NewMailgunKey = ""; MailgunDomain = s.MailgunDomain; AppBaseUrl = s.AppBaseUrl;
            DatabasePath = _main.State.Db.Path; SecretKeyPath = secrets.KeyFilePath;
            _loadingAsPlayed = true;
            AsPlayedSystem = AsPlayedSystems.FirstOrDefault(x => x.Key == (s.AsPlayedSystem ?? "futuri")) ?? AsPlayedSystems[0];
            AsPlayedFolder = s.AsPlayedFolder ?? ""; AsPlayedFile = s.AsPlayedFile ?? ""; AsPlayedAuto = s.AsPlayedAuto; AsPlayedTime = string.IsNullOrWhiteSpace(s.AsPlayedTime) ? "02:00" : s.AsPlayedTime;
            AsPlayedSeveralStations = _main.State.Stations.ListStations().Count(x => x.Station.IsActive) > 1;
            var fmt = s.AsPlayedFormat as JsonObject; var def = AsPlayedProfile.Futuri;
            string F(string k, string d) => fmt?[k] is JsonValue v && v.ToString() is { Length: > 0 } x ? x : d;
            AsPlayedDelimiter = Delimiters.FirstOrDefault(d => d.Value == F("delimiter", ",")) ?? Delimiters[0];
            AsPlayedHasHeader = fmt?["hasHeader"] is JsonValue hv && hv.TryGetValue<bool>(out var hh) ? hh : true;
            AsPlayedTimeColumn = F("timeColumn", def.TimeColumn); AsPlayedArtistColumn = F("artistColumn", def.ArtistColumn); AsPlayedTitleColumn = F("titleColumn", def.TitleColumn);
            AsPlayedTimeFormats = fmt?["timeFormats"] is JsonArray fa ? string.Join("; ", fa.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0)) : "";
            _loadingAsPlayed = false;
            AsPlayedAutoStatus = AsPlayedStatusText();
            RefreshAsPlayedResolves();
            if (secrets.WarnedBadKey) Error = "A stored API key could not be decrypted (the .secret_key file next to the database changed). Re-enter the key.";
        });
    }

    [RelayCommand]
    private async Task Save()
    {
        if (CheckingKey) return;
        _keyVerified = false;
        if (_main.State.Settings.Secrets.WarnedBadKey && ((ApiKeyChangeMode && NewApiKey.Length > 0) || (MailgunKeyChangeMode && NewMailgunKey.Length > 0)))
        {
            var ok = await Dialogs.ConfirmAsync("The keys already stored in this database were encrypted with a different .secret_key file (probably the web server's). Saving a new key here encrypts it with this computer's key file, and the web version will not be able to read it unless it gets a copy of this file.\n\nIf you share this database with the web version, click Cancel and use \"Use key file…\" to copy the server's .secret_key first.", "Key file mismatch", "Save anyway");
            if (!ok) return;
            _main.State.Settings.Secrets.ClearWarning();
        }
        // a new Anthropic key is tested before it is stored
        if (ApiKeyChangeMode && NewApiKey.Trim().Length > 0)
        {
            NewApiKey = NewApiKey.Trim();
            Error = null; CheckingKey = true;
            (Core.Ai.ClaudeService.KeyCheck Result, string Message) check;
            try { check = await Core.Ai.ClaudeService.CheckKeyAsync(NewApiKey); }
            finally { CheckingKey = false; }
            if (check.Result == Core.Ai.ClaudeService.KeyCheck.Rejected) { Error = check.Message + " Nothing was saved."; return; }
            if (check.Result == Core.Ai.ClaudeService.KeyCheck.Unknown
                && !await Dialogs.ConfirmAsync(check.Message + "\n\nSave the key anyway?", "Anthropic API key", "Save anyway")) return;
            _keyVerified = check.Result == Core.Ai.ClaudeService.KeyCheck.Valid;
        }
        try { await SaveCore(); }
        finally { _keyVerified = false; }
    }

    [ObservableProperty] private bool _checkingKey;
    private bool _keyVerified;
    public bool CanSave => !Busy && !CheckingKey;
    public string SaveLabel => CheckingKey ? "Checking the API key…" : "Save Settings";
    partial void OnCheckingKeyChanged(bool value) { OnPropertyChanged(nameof(SaveLabel)); OnPropertyChanged(nameof(CanSave)); }

    [RelayCommand]
    private async Task UseKeyFile()
    {
        var p = await Dialogs.PickFileAsync("Choose the .secret_key file that goes with this database", new[] { new Avalonia.Platform.Storage.FilePickerFileType("Key file") { Patterns = new[] { ".secret_key", "*.key", "*" } } }, Path.GetDirectoryName(_main.State.Db.Path));
        if (p is null) return;
        if (!await Dialogs.ConfirmAsync($"Replace this database's key file with a copy of\n{p}?\n\nKeys stored with the old key file will no longer decrypt.", "Replace key file", "Replace")) return;
        await RunAsync(() =>
        {
            _main.State.Settings.Secrets.ImportKeyFile(p);
            Load();
            OnUi(() => Flash("Key file replaced."));
        });
    }

    private Task SaveCore() => RunAsync(() =>
    {
        var u = new SettingsService.Update
        {
            MusicFolder = MusicFolder, ScanErrorCsvPath = ScanErrorCsvPath, AbyssmediaBpmPath = AbyssmediaBpmPath,
            ExportFormat = ExportFormat?.Key ?? "csv", ExportOutputPath = ExportOutputPath, ExportAudioId = ExportAudioByPath ? "path" : "cart",
            // The web Settings page expects a plain list here (its API model is `list`), so write that shape
            ExportCustomFields = new JsonArray(CustomFields.Select(f => (JsonNode)new JsonObject { ["field"] = f.Field, ["label"] = f.Label }).ToArray()),
            Export2Format = Export2Format?.Key ?? "print_html", Export2OutputPath = Export2OutputPath,
            PrintHeader = PrintHeader, PrintPageNumbers = PrintPageNumbers, PrintEntriesPerPage = PrintEntriesPerPage,
            PrintColumns = new JsonArray(PrintColumns.Select(f => (JsonNode)new JsonObject { ["field"] = f.Field, ["label"] = f.Label, ["width"] = f.Width }).ToArray()),
            AnthropicApiKey = ApiKeyChangeMode ? NewApiKey : "", MailgunApiKey = MailgunKeyChangeMode ? NewMailgunKey : "",
            MailgunDomain = MailgunDomain, AppBaseUrl = AppBaseUrl,
            AsPlayedSystem = AsPlayedSystem?.Key ?? "futuri", AsPlayedFolder = AsPlayedFolder, AsPlayedFile = AsPlayedFile, AsPlayedAuto = AsPlayedAuto, AsPlayedTime = AsPlayedTime,
            AsPlayedFormat = AsPlayedSettings().AsPlayedFormat,
        };
        _main.State.Settings.Save(u);
        _main.AsPlayedAuto.Forget();   // the settings changed: read today's and yesterday's file again
        Load();
        var verified = _keyVerified; _keyVerified = false;
        OnUi(() => Flash(verified ? "Settings saved. The API key was checked with Anthropic and works." : "Settings saved successfully.", 4000));
    });

    [RelayCommand] private void StartChange() { ApiKeyChangeMode = true; ShowNewKey = false; NewApiKey = ""; }
    [RelayCommand] private void CancelChange() { ApiKeyChangeMode = false; NewApiKey = ""; ShowNewKey = false; }
    [RelayCommand] private void ToggleShowKey() => ShowNewKey = !ShowNewKey;
    [RelayCommand] private void ToggleMailgunChange() { MailgunKeyChangeMode = !MailgunKeyChangeMode; NewMailgunKey = ""; }

    [RelayCommand]
    private async Task Reveal()
    {
        if (RevealedKey.Length > 0) { RevealedKey = ""; return; }
        RevealedKey = _main.State.Settings.AnthropicApiKey();
        await Task.Delay(15000);
        RevealedKey = "";
    }

    [RelayCommand]
    private void AddCustomField(AvailableField f)
    {
        if (CustomFields.Any(x => x.Field == f.Key)) return;
        CustomFields.Add(new FieldChip(f.Key, f.Label));
    }

    [RelayCommand] private void RemoveCustomField(FieldChip f) => CustomFields.Remove(f);

    [RelayCommand]
    private void AddPrintColumn(AvailableField f)
    {
        if (PrintColumns.Any(x => x.Field == f.Key)) return;
        PrintColumns.Add(new FieldChip(f.Key, f.Label));
    }

    [RelayCommand] private void RemovePrintColumn(FieldChip f) => PrintColumns.Remove(f);

    [RelayCommand]
    private async Task BrowseMusicFolder() { var p = await Dialogs.PickFolderAsync("Select Music Folder", MusicFolder); if (p is not null) MusicFolder = p; }

    [RelayCommand]
    private async Task BrowseCsv() { var p = await Dialogs.SaveFileAsync("Select CSV File Path", "scan_errors.csv", new[] { Dialogs.CsvType }); if (p is not null) ScanErrorCsvPath = p; }

    [RelayCommand]
    private async Task BrowseBpmExe() { var p = await Dialogs.PickFileAsync("Select BPM Executable", new[] { Dialogs.ExeType }, AbyssmediaBpmPath); if (p is not null) AbyssmediaBpmPath = p; }

    [RelayCommand]
    private async Task BrowseExport1() { var p = await Dialogs.PickFolderAsync("Select Export Folder", ExportOutputPath); if (p is not null) ExportOutputPath = p + Path.DirectorySeparatorChar; }

    [RelayCommand]
    private async Task BrowseExport2() { var p = await Dialogs.PickFolderAsync("Select Export Folder", Export2OutputPath); if (p is not null) Export2OutputPath = p + Path.DirectorySeparatorChar; }

    [RelayCommand]
    private async Task OpenDatabase()
    {
        var p = await Dialogs.PickFileAsync("Open a Music Director database", new[] { Dialogs.DbType }, DatabasePath);
        if (p is null) return;
        if (!await Dialogs.ConfirmAsync($"Switch to this database?\n\n{p}\n\nThe app will work on it from now on (the current one is left as it is).", "Open database", "Switch")) return;
        await RunAsync(() =>
        {
            _main.State.OpenDatabase(p);
            OnUi(() => { _main.RefreshStations(); Load(); Flash("Database opened."); });
        });
    }

    [RelayCommand]
    private async Task NewDatabase()
    {
        var p = await Dialogs.SaveFileAsync("Create a new Music Director database", "musicdirector.db", new[] { Dialogs.DbType });
        if (p is null) return;
        await RunAsync(() =>
        {
            if (File.Exists(p)) throw new DomainException("That file already exists. Use Open to switch to it.");
            _main.State.OpenDatabase(p);
            OnUi(() => { _main.RefreshStations(); Load(); Flash("New database created."); });
        });
    }
}
