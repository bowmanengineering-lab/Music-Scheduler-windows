using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Models;

namespace MusicDirector.App.ViewModels;

public sealed class EventRow
{
    public Event Event { get; }
    public EventRow(Event e) => Event = e;
    public string Dur => Converters.Fmt.MsDash(Event.DurationMs);
    public string StartsAt => Event.StartsAtSeconds is int s ? Converters.Fmt.MmSs(s) : "—";
    public string On => Event.IsActive ? "✓" : "—";
    public string TypeColor => Event.EventType switch
    {
        "liner" => "#4f8ef7", "jingle" => "#d35400", "sweeper" => "#16a085", "faai" => "#2c7be5", "spot" => "#e0a43c", "news" => "#3dbf7d", "promo" => "#9b59b6", "spot_break" => "#c0392b", _ => "#7f8c8d",
    };
}

public sealed partial class EventsViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public ObservableCollection<EventRow> Events { get; } = new();
    public string[] EventTypes { get; } = Core.Models.EventTypes.All;
    [ObservableProperty] private string _formSync = "";
    [ObservableProperty] private string _formEnd = "";
    public List<NamedChoice> SyncChoices { get; } = new() { new("", "(none)"), new("soft", "Soft  *"), new("hard", "Hard  #"), new("reset", "Reset  .") };
    public List<NamedChoice> FilterChoices { get; } = new[] { new NamedChoice("", "All Types") }.Concat(Core.Models.EventTypes.All.Select(t => new NamedChoice(t, t))).ToList();
    private NamedChoice? _filterChoice;
    public List<NamedChoice> FilterChoicesShown => FaaiConfigured ? FilterChoices : FilterChoices.Where(c => c.Id != "faai").ToList();
    public NamedChoice? FilterChoice { get => _filterChoice ??= FilterChoices[0]; set { if (value is null) return; _filterChoice = value; OnPropertyChanged(); FilterType = value.Id; } }

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _filterType = "";
    [ObservableProperty] private bool _showInactive;
    [ObservableProperty] private bool _showForm;
    [ObservableProperty] private string? _editingId;
    [ObservableProperty] private string _formEventId = "";
    [ObservableProperty] private string _formType = "liner";
    [ObservableProperty] private string _formTitle = "";
    [ObservableProperty] private string _formDuration = "";
    [ObservableProperty] private string _formStartsAt = "";
    [ObservableProperty] private bool _formActive = true;
    [ObservableProperty] private string _formContent = "";
    [ObservableProperty] private string _formNotes = "";
    [ObservableProperty] private bool _idConflict;

    public string FormHeading => EditingId is null ? "New Event" : "Edit Event";
    public string SaveLabel => EditingId is null ? "Create" : "Save";
    public bool FormIsSpotBreak => FormType == "spot_break";
    public string CountLabel => $"{Events.Count} event{(Events.Count == 1 ? "" : "s")}";

    private List<Event> _all = new();

    public EventsViewModel(MainViewModel main) => _main = main;

    // ── FAAI (AudioAI) breaknotes ──
    [ObservableProperty] private string _faaiUrl = "";
    [ObservableProperty] private string _faaiNewKey = "";
    [ObservableProperty] private string _faaiIdentifier = "";
    [ObservableProperty] private bool _faaiHasKey;
    [ObservableProperty] private string _faaiStatus = "";
    [ObservableProperty] private bool _faaiBusy;
    /// <summary>This station has its FAAI address and key: only then are FAAI events and the Pull button shown (FAAI is set up per station, Settings).</summary>
    [ObservableProperty] private bool _faaiConfigured;
    public string FaaiKeyHint => FaaiHasKey ? "Key saved. Type a new one only to replace it." : "API key for this station";

    private void LoadFaai()
    {
        var sid = _main.Tenant.StationId; if (sid is null) return;
        var cfg = _main.State.Faai.GetConfig(sid);
        OnUi(() =>
        {
            FaaiUrl = cfg.Url; FaaiIdentifier = cfg.StationIdentifier; FaaiHasKey = cfg.HasKey; FaaiNewKey = ""; OnPropertyChanged(nameof(FaaiKeyHint));
            FaaiConfigured = cfg.Url.Length > 0 && cfg.HasKey;
            OnPropertyChanged(nameof(FilterChoicesShown));
            if (!FaaiConfigured && FilterType == "faai") { FilterType = ""; _filterChoice = null; OnPropertyChanged(nameof(FilterChoice)); }
            Apply();
        });
    }

    [RelayCommand]
    private async Task SaveFaai()
    {
        if (_main.Tenant.StationId is not { } sid) return;
        var url = FaaiUrl; var key = FaaiNewKey; var ident = FaaiIdentifier;
        try { await Task.Run(() => _main.State.Faai.SetConfig(sid, url, key, ident)); FaaiStatus = "FAAI settings saved."; await Task.Run(LoadFaai); }
        catch (Core.Services.DomainException e) { FaaiStatus = e.Message; }
    }

    [RelayCommand]
    private async Task SyncFaai()
    {
        if (_main.Tenant.StationId is not { } sid) return;
        var url = FaaiUrl; var key = FaaiNewKey; var ident = FaaiIdentifier; var tenant = _main.Tenant;
        FaaiBusy = true; FaaiStatus = "Pulling breaknotes from FAAI…";
        try
        {
            // the address and key are tried first and kept only when the pull works
            var r = await Task.Run(() => _main.State.Faai.SyncAsync(tenant, default, url, key, ident));
            await Task.Run(() => _main.State.Faai.SetConfig(sid, url, key, ident));
            FaaiStatus = $"{r.Total} breaknote{(r.Total == 1 ? "" : "s")} in FAAI: {r.Added} added, {r.Updated} updated, {r.Deactivated} no longer there (switched off, not deleted)."
                + (r.Conflicts > 0 ? $" {r.Conflicts} left out because an event with the same id already exists." : "");
            await Task.Run(() => { LoadFaai(); Load(); });
        }
        catch (Core.Services.DomainException e) { FaaiStatus = e.Message; }
        catch (Exception e) { FaaiStatus = "FAAI sync failed: " + e.Message; }
        finally { FaaiBusy = false; }
    }

    public override Task OnActivatedAsync() => RunAsync(() => { LoadFaai(); Load(); });

    private void Load()
    {
        _all = _main.State.Library.ListEvents(_main.Tenant);
        Apply();
    }

    private void Apply()
    {
        var q = Search.Trim().ToLowerInvariant();
        var list = _all.Where(e => ShowInactive || e.IsActive)
            .Where(e => e.EventType != "faai" || FaaiConfigured)   // the group shares its events, but FAAI belongs to one station
            .Where(e => FilterType.Length == 0 || e.EventType == FilterType)
            .Where(e => q.Length == 0 || e.EventId.ToLowerInvariant().Contains(q) || e.Title.ToLowerInvariant().Contains(q) || (e.Content ?? "").ToLowerInvariant().Contains(q))
            .ToList();
        OnUi(() =>
        {
            Events.Clear();
            foreach (var e in list) Events.Add(new EventRow(e));
            OnPropertyChanged(nameof(CountLabel));
        });
    }

    partial void OnSearchChanged(string value) => Apply();
    partial void OnFilterTypeChanged(string value) => Apply();
    partial void OnShowInactiveChanged(bool value) => Apply();
    partial void OnFormTypeChanged(string value) => OnPropertyChanged(nameof(FormIsSpotBreak));
    partial void OnEditingIdChanged(string? value) { OnPropertyChanged(nameof(FormHeading)); OnPropertyChanged(nameof(SaveLabel)); }
    partial void OnFormEventIdChanged(string value)
    {
        var v = value.Trim();
        IdConflict = v.Length > 0 && _all.Any(e => e.EventId == v && e.Id != EditingId);
    }

    [RelayCommand]
    private void New()
    {
        EditingId = null; FormEventId = ""; FormType = FilterType.Length > 0 ? FilterType : "liner"; FormTitle = ""; FormDuration = ""; FormStartsAt = "";
        FormActive = true; FormSync = ""; FormEnd = ""; FormContent = ""; FormNotes = ""; Error = null; ShowForm = true;
    }

    [RelayCommand]
    private void Edit(EventRow row)
    {
        var e = row.Event;
        EditingId = e.Id; FormEventId = e.EventId; FormType = e.EventType; FormTitle = e.Title; FormDuration = Converters.Fmt.Ms(e.DurationMs);
        FormStartsAt = e.StartsAtSeconds is int s ? Converters.Fmt.MmSs(s) : ""; FormActive = e.IsActive; FormSync = e.SyncStyle ?? ""; FormEnd = e.EndStyle ?? ""; FormContent = e.Content; FormNotes = e.Notes; Error = null; ShowForm = true;
    }

    private static int ParseDur(string text)
    {
        var parts = text.Trim().Split(':');
        if (parts.Length == 2 && int.TryParse(parts[0], out var m) && int.TryParse(parts[1], out var s)) return (m * 60 + s) * 1000;
        if (parts.Length == 1 && int.TryParse(parts[0], out var only)) return only * 1000;
        return 0;
    }

    private static int? ParseStartsAt(string text)
    {
        var raw = text.Trim();
        if (raw.Length == 0) return null;
        var parts = raw.Split(':');
        if (parts.Length == 2) return (int.TryParse(parts[0], out var m) ? m : 0) * 60 + (int.TryParse(parts[1], out var s) ? s : 0);
        return int.TryParse(raw, out var n) ? n : null;
    }

    [RelayCommand]
    private Task Save() => RunAsync(() =>
    {
        if (IdConflict) throw new Core.Services.DomainException("ID already in use");
        if (string.IsNullOrWhiteSpace(FormTitle)) throw new Core.Services.DomainException("Title is required.");
        var ev = new Event
        {
            Id = EditingId ?? Guid.NewGuid().ToString(), EventId = FormEventId.Trim(), EventType = FormType, Title = FormTitle.Trim(), Content = FormContent,
            DurationMs = ParseDur(FormDuration), StartsAtSeconds = FormIsSpotBreak ? ParseStartsAt(FormStartsAt) : ParseStartsAt(FormStartsAt), IsActive = FormActive, SyncStyle = FormSync ?? "", EndStyle = (FormEnd ?? "").Trim(), Notes = FormNotes,
        };
        if (EditingId is null) _main.State.Library.CreateEvent(_main.Tenant, ev);
        else _main.State.Library.UpdateEvent(_main.Tenant, ev);
        OnUi(() => ShowForm = false);
        Load();
    });

    [RelayCommand]
    private void Cancel() => ShowForm = false;

    [RelayCommand]
    private async Task Delete(EventRow row)
    {
        if (!await Dialogs.ConfirmAsync("Delete this event?", "Delete event", "Delete")) return;
        await RunAsync(() => { _main.State.Library.DeleteEvent(_main.Tenant, row.Event.Id); Load(); });
    }
}
