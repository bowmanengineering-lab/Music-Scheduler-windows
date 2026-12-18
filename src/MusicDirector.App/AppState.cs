using System.Text.Json;
using MusicDirector.Core.Ai;
using MusicDirector.Core.Data;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;

namespace MusicDirector.App;

/// <summary>Where the database lives, the services built on it, and the active station.
/// Settings that are per machine (database path, last station, window prefs) are kept in a
/// small JSON file under %LOCALAPPDATA%\MusicDirector.</summary>
public sealed class AppState : IDisposable
{
    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusicDirector");
    private static string PrefsPath => Path.Combine(DataDir, "prefs.json");

    public sealed class Prefs
    {
        public string? DatabasePath { get; set; }
        public string? StationId { get; set; }
        public bool PrintSendFile { get; set; } = true;
        public bool PrintDoPrint { get; set; }
        public string? ImportBaseFolder { get; set; }
        public int LibraryPageSize { get; set; } = 50;
    }

    public Prefs Preferences { get; }
    public Db Db { get; private set; } = null!;
    public SettingsService Settings { get; private set; } = null!;
    public LibraryService Library { get; private set; } = null!;
    public ClockService Clocks { get; private set; } = null!;
    public ScheduleService Schedule { get; private set; } = null!;
    public StationService Stations { get; private set; } = null!;
    public ImportService Import { get; private set; } = null!;
    public EnrichService Enrich { get; private set; } = null!;
    public AiApplyService AiApply { get; private set; } = null!;
    public IntroDetector Intros { get; } = new(IntroDetector.DefaultModelDir);
    public List<string> StartupNotes { get; private set; } = new();

    public Tenant? Tenant { get; private set; }
    public event Action? TenantChanged;

    /// <summary>Background jobs that outlive a page (the BPM banner, intro detection).</summary>
    public BpmJob? ActiveBpmJob { get; set; }
    public IntroJob? ActiveIntroJob { get; set; }

    private AppState(Prefs prefs) => Preferences = prefs;

    public static AppState Load()
    {
        Directory.CreateDirectory(DataDir);
        Prefs prefs = new();
        try { if (File.Exists(PrefsPath)) prefs = JsonSerializer.Deserialize<Prefs>(File.ReadAllText(PrefsPath)) ?? new(); } catch { }
        var state = new AppState(prefs);
        var wanted = prefs.DatabasePath ?? Path.Combine(DataDir, "musicdirector.db");
        try { state.OpenDatabase(wanted); }
        catch (Exception e) when (!string.Equals(wanted, Path.Combine(DataDir, "musicdirector.db"), StringComparison.OrdinalIgnoreCase))
        {
            // The remembered file is gone or unreadable: fall back to the default so the app still starts
            state.OpenDatabase(Path.Combine(DataDir, "musicdirector.db"));
            state.StartupNotes.Insert(0, $"Could not open {wanted} ({e.Message}); opened the default database instead. Choose another file in Settings.");
        }
        return state;
    }

    /// <summary>Open a given database without touching the saved preferences (smoke tests).</summary>
    public static AppState LoadFrom(string dbPath)
    {
        var state = new AppState(new Prefs()) { _noPrefs = true };
        state.OpenDatabase(dbPath);
        return state;
    }

    private bool _noPrefs;

    public void SavePrefs()
    {
        if (_noPrefs) return;
        try { File.WriteAllText(PrefsPath, JsonSerializer.Serialize(Preferences, new JsonSerializerOptions { WriteIndented = true })); } catch { }
    }

    /// <summary>Open (and migrate) a database. Nothing is swapped in until it has opened
    /// successfully, so a failure leaves the current database and services in place.</summary>
    public void OpenDatabase(string path)
    {
        if (ActiveBpmJob?.IsRunning == true || ActiveIntroJob?.IsRunning == true)
            throw new DomainException("A background job (BPM or intro detection) is still running. Wait for it to finish or cancel it first.");
        var db = new Db(path);
        var notes = Schema.Initialize(db).Notes;
        var settings = new SettingsService(db);
        Db = db;
        StartupNotes = notes;
        Settings = settings;
        Library = new LibraryService(db);
        Clocks = new ClockService(db);
        Schedule = new ScheduleService(db, settings);
        Stations = new StationService(db);
        Import = new ImportService(db);
        Enrich = new EnrichService(db, settings);
        AiApply = new AiApplyService(db);
        ActiveBpmJob = null; ActiveIntroJob = null;
        Preferences.DatabasePath = Db.Path;
        SavePrefs();
        // Active station: the remembered one if it still exists, else the first
        var stations = Stations.ListStations();
        var pick = stations.FirstOrDefault(s => s.Station.Id == Preferences.StationId) ?? stations.FirstOrDefault();
        SetStation(pick?.Station.Id);
    }

    public void SetStation(string? stationId)
    {
        Tenant = stationId is null ? null : Stations.TenantFor(stationId);
        Preferences.StationId = stationId;
        SavePrefs();
        TenantChanged?.Invoke();
    }

    public Tenant RequireTenant() => Tenant ?? throw new DomainException("No station is selected. Create a station in Admin first.");

    public void Dispose()
    {
        ActiveBpmJob?.Cancel();
        ActiveIntroJob?.Cancel();
        Intros.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
}
