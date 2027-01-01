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

/// <summary>The short "Saved." / error line beside a section's Save button.</summary>
public sealed partial class SectionStatus : ObservableObject
{
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _isError;
    public bool ShowOk => Message.Length > 0 && !IsError;
    public bool ShowError => Message.Length > 0 && IsError;
    partial void OnMessageChanged(string value) { OnPropertyChanged(nameof(ShowOk)); OnPropertyChanged(nameof(ShowError)); }
    partial void OnIsErrorChanged(bool value) { OnPropertyChanged(nameof(ShowOk)); OnPropertyChanged(nameof(ShowError)); }
    public void Clear() { IsError = false; Message = ""; }
    public async void Ok(string text, int ms = 4000) { IsError = false; Message = text; await Task.Delay(ms); if (Message == text && !IsError) Message = ""; }
    public void Fail(string text) { IsError = true; Message = text; }
}

public sealed record FormatChoice(string Key, string Label);
public sealed record AvailableField(string Key, string Label);
public sealed record DelimiterChoice(string Value, string Label);

public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    /// <summary>Which part of Settings is on screen: general, ai, license or output.</summary>
    public string Section { get; }
    public bool ShowSecGeneral => Section == "general";
    public bool ShowSecAi => Section == "ai";
    public bool ShowSecLicense => Section == "license";
    public bool ShowSecOutput => Section == "output";

    public SettingsViewModel(MainViewModel main, string section = "general")
    {
        _main = main; Section = section;
        PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Busy)) OnPropertyChanged(nameof(CanSave)); };
        // the station list follows the license checks (a finished check, or a check that changed a station); the handlers let go of themselves once this page is gone
        var weak = new WeakReference<SettingsViewModel>(this);
        System.ComponentModel.PropertyChangedEventHandler? onProp = null; Action? onChanged = null;
        onProp = (_, e) => { if (e.PropertyName is nameof(MainViewModel.LicenseChecking) or nameof(MainViewModel.LicenseLastCheckText)) { if (weak.TryGetTarget(out var vm)) vm.RefreshLicensing(); else main.PropertyChanged -= onProp; } };
        onChanged = () => { if (weak.TryGetTarget(out var vm)) vm.RefreshLicensing(); else main.StationLicensesChanged -= onChanged; };
        main.PropertyChanged += onProp; main.StationLicensesChanged += onChanged;
    }

    // ── Licensing: install status and one row per station ──
    public ObservableCollection<StationLicenseRow> LicenseRows { get; } = new();
    [ObservableProperty] private string _licenseInstallStatus = "";
    [ObservableProperty] private string _licenseCheckedText = "";

    /// <summary>The install-level line, the last check time and the station rows; read now from the database and the preferences.</summary>
    /// <summary>The green line above the list after a station was activated.</summary>
    [ObservableProperty] private string _licenseActivationOk = "";
    public bool HasActivationOk => LicenseActivationOk.Length > 0;
    partial void OnLicenseActivationOkChanged(string value) => OnPropertyChanged(nameof(HasActivationOk));

    /// <summary>Redeems the code typed on one station: on success the answer is applied like a check-in reply (the station unlocks at once, no restart).</summary>
    private async Task ActivateAsync(StationLicenseRow row)
    {
        // a license check can rebuild the list while the request runs: every write goes to the row the user sees now as well as to this one
        void Both(Action<StationLicenseRow> a) { a(row); var cur = LicenseRows.FirstOrDefault(x => x.Row.StationId == row.Row.StationId); if (cur is not null && !ReferenceEquals(cur, row)) a(cur); }
        if (row.Busy) return;
        var code = (row.Code ?? "").Trim();
        if (code.Length == 0) { Both(x => x.Error = "Enter the activation code from your email."); return; }
        Both(x => { x.Busy = true; x.Error = ""; }); LicenseActivationOk = "";
        try
        {
            // a station the server has not heard of cannot take a code: report the stations first (a license check does that)
            if (row.Row.Kind is "group-licensed" or "group-limit")
            {
                if (!await _main.CheckLicenseOnceAsync()) { Both(x => x.Error = "Could not reach the licensing server. Check your internet connection and try again."); return; }
                if (StationLicensing.LicenseRows(_main.State.Db).FirstOrDefault(x => x.StationId == row.Row.StationId) is { Kind: "licensed" })   // the check licensed it (a subscription or an admin): no seat is spent on a code
                { Both(x => { x.Code = ""; x.Error = ""; }); LicenseActivationOk = $"{row.Name} is licensed."; return; }
            }
            var r = await LicenseClient.RedeemAsync(_main.State.EnsureInstallId(), LicenseClient.MachineId(), row.Row.StationId, code);
            if (!r.Ok) { Both(x => x.Error = r.Message); return; }
            await Task.Run(() => _main.ApplyRedeemed(r.Decisions));
            var live = StationLicensing.LicenseRows(_main.State.Db).FirstOrDefault(x => x.StationId == row.Row.StationId);
            if (live is null || live.Kind != "licensed") { Both(x => x.Error = "The code was accepted, but the licensing server did not unlock this station. Press Check license now, or contact support."); return; }
            Both(x => x.Code = "");
            LicenseActivationOk = $"{row.Name} is activated." + (r.Seats is int s && r.SeatsUsed is int u ? $" Subscription stations used: {u} of {s}." : "");
        }
        catch (Exception e) { Both(x => x.Error = "Activation failed: " + e.Message); }
        finally { Both(x => x.Busy = false); RefreshLicensing(); }
    }

    public void RefreshLicensing()
    {
        try
        {
            var prefs = _main.State.Preferences;
            var status = _main.State.LicensingDisabled ? "Licensing is off in this run."
                : _main.LicenseGate ? _main.LicenseTitle : "Authorized";
            var checkedText = prefs.LicenseCheckedAt is { } at ? $"Last checked {at.ToLocalTime():yyyy-MM-dd HH:mm}" : "Not checked yet";
            var rows = StationLicensing.LicenseRows(_main.State.Db).Select(r => new StationLicenseRow(r, StationLicensing.SourceFor(_main.StationSources, r.StationId, r.Name), ActivateAsync, !_main.State.LicensingDisabled)).ToList();
            OnUi(() =>
            {
                LicenseInstallStatus = status; LicenseCheckedText = checkedText;
                // a code being typed (or an activation under way, or its error) survives the list being rebuilt by a license check
                // an unchanged list is left alone, so a box being typed in keeps its focus
                static string Sig(StationLicenseRow r) => $"{r.Row.StationId}|{r.Name}|{r.Group}|{r.Status}|{r.Detail}|{r.CanActivate}";
                if (LicenseRows.Count == rows.Count && LicenseRows.Select(Sig).SequenceEqual(rows.Select(Sig))) return;
                var old = LicenseRows.ToDictionary(r => r.Row.StationId);
                foreach (var r in rows) if (old.TryGetValue(r.Row.StationId, out var o)) r.CarryOver(o);
                LicenseRows.Clear(); foreach (var r in rows) LicenseRows.Add(r);
            });
        }
        catch { }
    }

    public List<FormatChoice> Formats { get; } = ExportEngines.FormatTypes.Values.Select(f => new FormatChoice(f.Key, f.Label)).ToList();
    public List<AvailableField> AvailableFields { get; } = ExportEngines.CustomFields.Select(kv => new AvailableField(kv.Key, kv.Value)).ToList();
    public List<AvailableField> AvailablePrintFields { get; } = ExportEngines.PrintFields.Select(kv => new AvailableField(kv.Key, kv.Value)).ToList();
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

    public ObservableCollection<FieldChip> CustomFields { get; } = new();
    public ObservableCollection<FieldChip> PrintColumns { get; } = new();

    [ObservableProperty] private string _exportFilePattern = "";
    [ObservableProperty] private string _export2FilePattern = "";
    public bool ExportFileNameVisible => ExportFormat is { } f && ExportEngines.SupportsFilePattern(f.Key);
    public string ExportFileNameDefault => ExportFormat is { } f && ExportEngines.SupportsFilePattern(f.Key) ? ExportEngines.DefaultFilePattern(f.Key) : "";
    public bool Export2FileNameVisible => Export2Format is { } f && ExportEngines.SupportsFilePattern(f.Key);
    public string Export2FileNameDefault => Export2Format is { } f && ExportEngines.SupportsFilePattern(f.Key) ? ExportEngines.DefaultFilePattern(f.Key) : "";
    public bool ExportIsCustom => ExportFormat?.Key == "custom";
    public bool ExportIsFaai => ExportFormat?.Key == "faai" || Export2Format?.Key == "faai";
    public string ApiKeyDisplay => ApiKeySet ? (RevealedKey.Length > 0 ? RevealedKey : ApiKeyMasked) : "Not configured";
    public string ApiKeyButton => ApiKeySet ? "Change" : "Set Key";
    public string RevealButton => RevealedKey.Length > 0 ? "Hide" : "Reveal";
    public string MailgunDisplay => MailgunKeySet ? MailgunKeyMasked : "Not configured";
    public string MailgunButton => MailgunKeyChangeMode ? "Cancel" : (MailgunKeySet ? "Change" : "Set Key");

    partial void OnExportFormatChanged(FormatChoice? value) { OnPropertyChanged(nameof(ExportIsCustom)); OnPropertyChanged(nameof(ExportIsFaai)); OnPropertyChanged(nameof(ExportFileNameVisible)); OnPropertyChanged(nameof(ExportFileNameDefault)); }
    partial void OnExport2FormatChanged(FormatChoice? value) { OnPropertyChanged(nameof(ExportIsFaai)); OnPropertyChanged(nameof(Export2FileNameVisible)); OnPropertyChanged(nameof(Export2FileNameDefault)); }
    partial void OnApiKeySetChanged(bool value) { OnPropertyChanged(nameof(ApiKeyDisplay)); OnPropertyChanged(nameof(ApiKeyButton)); }
    partial void OnRevealedKeyChanged(string value) { OnPropertyChanged(nameof(ApiKeyDisplay)); OnPropertyChanged(nameof(RevealButton)); }
    partial void OnApiKeyMaskedChanged(string value) => OnPropertyChanged(nameof(ApiKeyDisplay));
    partial void OnMailgunKeySetChanged(bool value) { OnPropertyChanged(nameof(MailgunDisplay)); OnPropertyChanged(nameof(MailgunButton)); }
    partial void OnMailgunKeyChangeModeChanged(bool value) => OnPropertyChanged(nameof(MailgunButton));
    partial void OnMailgunKeyMaskedChanged(string value) => OnPropertyChanged(nameof(MailgunDisplay));

    // ── one Activation code box for the whole PC: the code goes to every station here that is not licensed, and the server takes the ones it was made for ──
    [ObservableProperty] private string _activationCode = "";
    [ObservableProperty] private string _activationStatus = "";
    [ObservableProperty] private bool _activationBusy;

    [RelayCommand]
    private async Task ActivateAll()
    {
        var code = (ActivationCode ?? "").Trim();
        if (code.Length == 0) { ActivationStatus = "Enter the activation code from your email."; return; }
        ActivationBusy = true; ActivationStatus = "Activating…";
        try
        {
            // the stations must be known to the server first (a license check reports them)
            if (!await _main.CheckLicenseOnceAsync()) { ActivationStatus = "Could not reach the licensing server. Check your internet connection and try again."; return; }
            // a fresh PC does not hold the stations yet (they arrive with a restore): the code adds the stations it was made for to this PC, so their backups can be listed
            var localKeys = StationLicensing.LicenseRows(_main.State.Db).Select(x => x.StationId).ToHashSet();
            var tickedNow = LicenseRows.Where(r => r.Selected).Select(r => r.Row.StationId).ToHashSet();
            var wantsLocal = StationLicensing.LicenseRows(_main.State.Db).Any(r => r.Kind != "licensed" && tickedNow.Contains(r.StationId));   // stations ticked here take the code as before; only a PC with none ticked claims
            var claim = wantsLocal ? new RedeemResult(false, "") : await LicenseClient.RedeemAsync(_main.State.EnsureInstallId(), LicenseClient.MachineId(), "", code);
            string claimNote = "";
            if (claim.Ok && claim.Decisions is { } claimed)
            {
                await Task.Run(() => _main.ApplyRedeemed(claimed));
                var fresh = claimed.Where(d => d.Id is not null && !localKeys.Contains(d.Id)).Select(d => d.Name).ToList();
                if (fresh.Count > 0) claimNote = $" The code covers {string.Join(", ", fresh)}, which {(fresh.Count == 1 ? "is" : "are")} not on this PC yet: open Utils and restore the cloud backup to bring {(fresh.Count == 1 ? "it" : "them")} here.";
            }
            var ticked = LicenseRows.Where(r => r.Selected).Select(r => r.Row.StationId).ToHashSet();
            var unlicensed = StationLicensing.LicenseRows(_main.State.Db).Where(r => r.Kind != "licensed").ToList();
            if (unlicensed.Count == 0) { ActivationStatus = claimNote.Length > 0 ? "Code accepted." + claimNote : "Every station on this PC is already licensed. If you added a station on another PC, enter the code there."; return; }
            var targets = unlicensed.Where(r => LicenseRows.Count == 0 || ticked.Contains(r.StationId)).ToList();   // only the stations ticked below take the code (and its seat)
            if (targets.Count == 0) { ActivationStatus = claimNote.Length > 0 ? "Code accepted." + claimNote : "Tick the station(s) this code is for in the list below, then press Activate."; return; }
            var done = new List<string>(); var refused = new List<string>(); string? last = null;
            foreach (var t in targets)
            {
                var r = await LicenseClient.RedeemAsync(_main.State.EnsureInstallId(), LicenseClient.MachineId(), t.StationId, code);
                if (r.Ok) { await Task.Run(() => _main.ApplyRedeemed(r.Decisions)); done.Add(t.Name); if (r.Seats is int s && r.SeatsUsed is int u) last = $" Subscription stations used: {u} of {s}."; }
                else { if (r.Message.StartsWith("Could not reach", StringComparison.Ordinal) || targets.Count == 1) { ActivationStatus = r.Message; return; } refused.Add(t.Name); last ??= ""; }
            }
            var live = StationLicensing.LicenseRows(_main.State.Db).Where(x => x.Kind == "licensed").Select(x => x.Name).ToHashSet();
            done = done.Where(live.Contains).ToList();
            ActivationStatus = (done.Count > 0 ? $"Activated: {string.Join(", ", done)}." : "No station was activated.")
                + (refused.Count > 0 ? $" Not accepted: {string.Join(", ", refused)} (the code does not cover them, or it is wrong or expired)." : "") + (last ?? "") + claimNote;
            if (done.Count > 0) ActivationCode = "";
        }
        catch (Exception e) { ActivationStatus = "Activation failed: " + e.Message; }
        finally { ActivationBusy = false; RefreshLicensing(); }
    }

    // ── "Send new code": the code authorizes only the stations ticked ──
    [ObservableProperty] private string _sendCodeEmail = "";
    [ObservableProperty] private string _sendCodeStatus = "";
    [ObservableProperty] private bool _sendCodeBusy;

    [RelayCommand]
    private async Task SendCode()
    {
        var picked = LicenseRows.Where(r => r.Selected).Select(r => r.Row.StationId).ToList();
        if (LicenseRows.Count > 0 && picked.Count == 0) { SendCodeStatus = "Tick at least one station: the new code authorizes only the stations you tick."; return; }
        SendCodeBusy = true; SendCodeStatus = "Sending…";
        try
        {
            if (!await _main.CheckLicenseOnceAsync()) { SendCodeStatus = "Could not reach the licensing server. Check your internet connection and try again."; return; }   // a station added since the last check is reported first, so the server knows the ones ticked
            var (_, message) = await LicenseClient.SendCodeAsync(_main.State.EnsureInstallId(), LicenseClient.MachineId(), SendCodeEmail, picked);
            SendCodeStatus = message;
        }
        finally { SendCodeBusy = false; }
    }

    // ── FAAI (AudioAI): set up per station ──
    [ObservableProperty] private string _faaiUrl = "";
    [ObservableProperty] private string _faaiIdentifier = "";
    [ObservableProperty] private string _faaiNewKey = "";
    [ObservableProperty] private bool _faaiHasKey;
    [ObservableProperty] private string _faaiStatus = "";
    public string FaaiKeyHint => FaaiHasKey ? "Key saved. Type a new one only to replace it." : "API key";
    public string FaaiStationName => _main.State.Tenant?.StationName ?? "";

    private void LoadFaai()
    {
        if (_main.Tenant.StationId is not { } sid) return;
        var cfg = _main.State.Faai.GetConfig(sid);
        OnUi(() => { FaaiUrl = cfg.Url; FaaiIdentifier = cfg.StationIdentifier; FaaiHasKey = cfg.HasKey; FaaiNewKey = ""; OnPropertyChanged(nameof(FaaiKeyHint)); OnPropertyChanged(nameof(FaaiStationName)); });
    }

    [RelayCommand]
    private async Task SaveFaai()
    {
        if (_main.Tenant.StationId is not { } sid) return;
        var url = FaaiUrl; var key = FaaiNewKey; var ident = FaaiIdentifier;
        try { await Task.Run(() => _main.State.Faai.SetConfig(sid, url, key, ident)); FaaiStatus = "Saved."; await Task.Run(LoadFaai); }
        catch (Core.Services.DomainException e) { FaaiStatus = e.Message; }
    }

    public override Task OnActivatedAsync()
    {
        _ = Task.Run(LoadFaai);
        RefreshLicensing();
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
            Export2OutputPath = s.Export2OutputPath; ExportFilePattern = s.ExportFilePattern ?? ""; Export2FilePattern = s.Export2FilePattern ?? "";
            PrintHeader = s.PrintHeader; PrintPageNumbers = s.PrintPageNumbersBool; PrintEntriesPerPage = s.PrintEntriesPerPageInt;
            CustomFields.Clear();
            string delim = ",";
            JsonNode? fields = s.ExportCustomFields;
            if (fields is JsonObject o) { fields = o["fields"]; delim = o["delimiter"]?.GetValue<string>() ?? ","; }
            foreach (var f in ExportEngines.NormalizeFieldList(fields)) CustomFields.Add(new FieldChip(f.Field, f.Label));
            CustomDelimiter = Delimiters.FirstOrDefault(d => d.Value == delim) ?? Delimiters[0];
            PrintColumns.Clear();
            foreach (var f in ExportEngines.NormalizeFieldList(s.PrintColumns, keepWidth: true, print: true)) PrintColumns.Add(new FieldChip(f.Field, f.Label, f.Width));
            ApiKeySet = key.Length > 0; ApiKeyMasked = Core.Security.SecretStore.Mask(key); ApiKeyChangeMode = false; NewApiKey = ""; RevealedKey = "";
            MailgunKeySet = mg.Length > 0; MailgunKeyMasked = mg.Length > 4 ? new string('•', 8) + mg[^4..] : new string('•', mg.Length);
            MailgunKeyChangeMode = false; NewMailgunKey = ""; MailgunDomain = s.MailgunDomain; AppBaseUrl = s.AppBaseUrl;
            DatabasePath = _main.State.Db.Path; SecretKeyPath = secrets.KeyFilePath;
            if (secrets.WarnedBadKey) Error = "A stored API key could not be decrypted (the .secret_key file next to the database changed). Re-enter the key.";
        });
    }

    // ── Each section saves on its own: only its values are written, and the other sections' unsaved edits stay as they are ──
    public SectionStatus AudioStatus { get; } = new();
    public SectionStatus ScanStatus { get; } = new();
    public SectionStatus AiStatus { get; } = new();
    public SectionStatus EmailStatus { get; } = new();
    public SectionStatus Export1Status { get; } = new();
    public SectionStatus Export2Status { get; } = new();
    public SectionStatus PrintStatus { get; } = new();

    private SettingsService.Update BuildUpdate() => new()
    {
        MusicFolder = MusicFolder, ScanErrorCsvPath = ScanErrorCsvPath, AbyssmediaBpmPath = AbyssmediaBpmPath,
        ExportFormat = ExportFormat?.Key ?? "csv", ExportOutputPath = ExportOutputPath, ExportAudioId = ExportAudioByPath ? "path" : "cart",
        // The web Settings page expects a plain list here (its API model is `list`), so write that shape
        ExportCustomFields = new JsonArray(CustomFields.Select(f => (JsonNode)new JsonObject { ["field"] = f.Field, ["label"] = f.Label }).ToArray()),
        Export2Format = Export2Format?.Key ?? "print_html", Export2OutputPath = Export2OutputPath,
        ExportFilePattern = ExportFilePattern, Export2FilePattern = Export2FilePattern,
        PrintHeader = PrintHeader, PrintPageNumbers = PrintPageNumbers, PrintEntriesPerPage = PrintEntriesPerPage,
        PrintColumns = new JsonArray(PrintColumns.Select(f => (JsonNode)new JsonObject { ["field"] = f.Field, ["label"] = f.Label, ["width"] = f.Width }).ToArray()),
        AnthropicApiKey = ApiKeyChangeMode ? NewApiKey : "", MailgunApiKey = MailgunKeyChangeMode ? NewMailgunKey : "",
        MailgunDomain = MailgunDomain, AppBaseUrl = AppBaseUrl,
    };

    private async Task<bool> SaveSectionAsync(SettingsService.Section section, SectionStatus status, string okText)
    {
        status.Clear();
        try
        {
            var u = BuildUpdate();
            await Task.Run(() => _main.State.Settings.SaveSection(section, u));
            status.Ok(okText);
            return true;
        }
        catch (Exception e) { status.Fail(e.Message); return false; }
    }

    /// <summary>The Anthropic key's state after the AI section saved (that section's key boxes only).</summary>
    private void RefreshAiKey()
    {
        var key = _main.State.Settings.Secrets.Decrypt(_main.State.Settings.Get().AnthropicApiKey ?? "");
        OnUi(() => { ApiKeySet = key.Length > 0; ApiKeyMasked = Core.Security.SecretStore.Mask(key); ApiKeyChangeMode = false; NewApiKey = ""; RevealedKey = ""; });
    }

    /// <summary>The Mailgun key, domain and URL after the Email section saved (that section's boxes only).</summary>
    private void RefreshEmail()
    {
        var s = _main.State.Settings.Get();
        var mg = _main.State.Settings.Secrets.Decrypt(s.MailgunApiKey ?? "");
        OnUi(() =>
        {
            MailgunKeySet = mg.Length > 0; MailgunKeyMasked = mg.Length > 4 ? new string('•', 8) + mg[^4..] : new string('•', mg.Length);
            MailgunKeyChangeMode = false; NewMailgunKey = ""; MailgunDomain = s.MailgunDomain; AppBaseUrl = s.AppBaseUrl;
        });
    }

    /// <summary>Saving a key here encrypts it with this computer's key file; when the stored keys came from another key file, say so first.</summary>
    private async Task<bool> ConfirmKeyFileAsync(bool changingKey)
    {
        if (!changingKey || !_main.State.Settings.Secrets.WarnedBadKey) return true;
        return await Dialogs.ConfirmAsync("The keys already stored in this database were encrypted with a different .secret_key file (probably the web server's). Saving a new key here encrypts it with this computer's key file, and the web version will not be able to read it unless it gets a copy of this file.\n\nIf you share this database with the web version, click Cancel and use \"Use key file…\" to copy the server's .secret_key first.", "Key file mismatch", "Save anyway");
    }

    [RelayCommand] private Task SaveAudio() => SaveSectionAsync(SettingsService.Section.MusicFolder, AudioStatus, "Saved.");
    [RelayCommand] private Task SaveScan() => SaveSectionAsync(SettingsService.Section.ScanErrors, ScanStatus, "Saved.");
    [RelayCommand] private Task SaveExport1() => SaveSectionAsync(SettingsService.Section.Export1, Export1Status, "Saved.");
    [RelayCommand] private Task SaveExport2() => SaveSectionAsync(SettingsService.Section.Export2, Export2Status, "Saved.");
    [RelayCommand] private Task SavePrint() => SaveSectionAsync(SettingsService.Section.Print, PrintStatus, "Saved.");

    /// <summary>The BPM program path and the Anthropic key; a new key is tested with Anthropic before it is stored.</summary>
    [RelayCommand]
    private async Task SaveAi()
    {
        if (CheckingKey) return;
        AiStatus.Clear();
        if (!await ConfirmKeyFileAsync(ApiKeyChangeMode && NewApiKey.Trim().Length > 0)) return;
        bool verified = false;
        if (ApiKeyChangeMode && NewApiKey.Trim().Length > 0)
        {
            NewApiKey = NewApiKey.Trim();
            CheckingKey = true;
            (Core.Ai.ClaudeService.KeyCheck Result, string Message) check;
            try { check = await Core.Ai.ClaudeService.CheckKeyAsync(NewApiKey); }
            finally { CheckingKey = false; }
            if (check.Result == Core.Ai.ClaudeService.KeyCheck.Rejected) { AiStatus.Fail(check.Message + " Nothing was saved."); return; }
            if (check.Result == Core.Ai.ClaudeService.KeyCheck.Unknown
                && !await Dialogs.ConfirmAsync(check.Message + "\n\nSave the key anyway?", "Anthropic API key", "Save anyway")) return;
            verified = check.Result == Core.Ai.ClaudeService.KeyCheck.Valid;
        }
        var changing = ApiKeyChangeMode;
        if (await SaveSectionAsync(SettingsService.Section.Ai, AiStatus, verified ? "Saved. The API key was checked with Anthropic and works." : "Saved."))
            if (changing) { _main.State.Settings.Secrets.ClearWarning(); await Task.Run(RefreshAiKey); }   // the new key is stored with this computer's key file: the mismatch warning is over
    }

    [RelayCommand]
    private async Task SaveEmail()
    {
        EmailStatus.Clear();
        var changing = MailgunKeyChangeMode && NewMailgunKey.Trim().Length > 0;
        if (!await ConfirmKeyFileAsync(changing)) return;
        if (await SaveSectionAsync(SettingsService.Section.Email, EmailStatus, "Saved."))
        {
            if (changing) _main.State.Settings.Secrets.ClearWarning();
            await Task.Run(RefreshEmail);
        }
    }

    [ObservableProperty] private bool _checkingKey;
    public bool CanSave => !Busy && !CheckingKey;
    public string AiSaveLabel => CheckingKey ? "Checking the API key…" : "Save";
    partial void OnCheckingKeyChanged(bool value) { OnPropertyChanged(nameof(AiSaveLabel)); OnPropertyChanged(nameof(CanSave)); }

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

/// <summary>One station in the Licensing section of Settings; a pending or revoked one carries the "Activate with code" box.</summary>
public sealed partial class StationLicenseRow : ObservableObject
{
    public StationLicensing.LicenseRow Row { get; }
    private readonly string? _source;
    private readonly bool _licensingOn;
    public StationLicenseRow(StationLicensing.LicenseRow row, string? source = null, Func<StationLicenseRow, Task>? activate = null, bool licensingOn = true)
    {
        Row = row; _source = source; _licensingOn = licensingOn;
        ActivateCommand = new AsyncRelayCommand(() => activate is null ? Task.CompletedTask : activate(this), () => !Busy);
    }
    [ObservableProperty] private string _code = "";
    /// <summary>Ticked: the next "Send new code" authorizes this station.</summary>
    [ObservableProperty] private bool _selected = true;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _error = "";
    public IAsyncRelayCommand ActivateCommand { get; }
    partial void OnBusyChanged(bool value) { ActivateCommand.NotifyCanExecuteChanged(); OnPropertyChanged(nameof(ActivateText)); }
    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));
    public bool HasError => Error.Length > 0;
    public string ActivateText => Busy ? "Activating…" : "Activate";
    /// <summary>Any station the server has not licensed takes a code: one it holds back (pending or revoked), one over its group's limit, and a new station the server has not heard of yet
    /// (it reads "Licensed (group)" or "Not licensed (group limit)" until the first check reports it; activating it reports it first).</summary>
    public bool CanActivate => _licensingOn && Row.Kind != "licensed";
    public void CarryOver(StationLicenseRow old) { Selected = old.Selected; Code = old.Code; Busy = old.Busy; Error = CanActivate ? old.Error : ""; }
    public string Name => Row.Code.Length > 0 ? $"{Row.Name} ({Row.Code})" : Row.Name;
    public string Group => Row.Group;
    public string Status => Row.Status;
    public string Detail => Row.Kind == "licensed" && _source is not null ? $"Licensed: {_source}." : Row.Detail;
    public string Color => Row.Kind switch { "licensed" or "group-licensed" => "#3dbf7d", "pending" => "#e0a43c", _ => "#e5484d" };
}
