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
        /// <summary>Print / Send: the printer last chosen (falls back to the system default when it is gone), landscape, and whether the browser preview was chosen (null: preview only when no printer is installed).</summary>
        public string? PrintPrinter { get; set; }
        public bool PrintLandscape { get; set; }
        public bool? PrintPreview { get; set; }
        public string? ImportBaseFolder { get; set; }
        public string? FilenamePattern { get; set; }
        public string? Theme { get; set; }   // "system" (default), "light", "dark"
        public int LibraryPageSize { get; set; } = 50;
        /// <summary>Song Library: hovering a song shows its play history and projected rotation map.</summary>
        public bool LibraryHoverMap { get; set; }
        /// <summary>AI analysis, Detect EOM: the end of message is the last point louder than this level (dBFS).</summary>
        public double EomThresholdDb { get; set; } = MusicDirector.Core.Scanner.EomDetector.DefaultLevelDb;
        // Licensing: the id this install registered under, and the last answer from the server
        public string? InstallId { get; set; }
        public string? InstallMachineId { get; set; }   // the machine the id was made on
        public string? LicenseStatus { get; set; }
        public DateTime? LicenseCheckedAt { get; set; }
        // Cloud backup (a licensed feature): whether the licensing server switched it on for this install, the secret token it issued
        // for it, the user's own on/off for the daily automatic backup, and when the last one went up
        public bool CloudBackupEnabled { get; set; }
        /// <summary>This install's own backup secret. The licensing server only ever sees its SHA-256; every backup call presents the secret itself.</summary>
        public string? CloudBackupSecret { get; set; }
        /// <summary>What the server said about the secret at the last check: ok, none, or mismatch (it holds a different one: an admin must reset it).</summary>
        public string? CloudBackupState { get; set; }
        public long? CloudBackupMaxBytes { get; set; }
        public bool CloudBackupAuto { get; set; } = true;
        public DateTime? LastCloudBackupUtc { get; set; }
        /// <summary>Watched folders are looked at while the program is open unless this is on.</summary>
        public bool FolderWatchPaused { get; set; }
        /// <summary>Where the main window was left (device pixels for the position, device-independent for the size).</summary>
        public int? WindowX { get; set; }
        public int? WindowY { get; set; }
        public int? WindowW { get; set; }
        public int? WindowH { get; set; }
        public bool WindowMaximized { get; set; }
        // Automatic scheduling: at AutoScheduleTime, the next AutoScheduleDays days (from tomorrow) that have no log are scheduled; days that have one are left alone.
        public bool AutoScheduleEnabled { get; set; }
        public string AutoScheduleTime { get; set; } = "02:00";
        public int AutoScheduleDays { get; set; } = 1;
        /// <summary>The days of the week it runs (and exports): bit n is set for DayOfWeek n (Sunday = bit 0). All seven by default.</summary>
        public int AutoScheduleWeekdays { get; set; } = 127;
        /// <summary>When the program was not open at the time, still run once when it starts (the same rule: days that have a log are skipped).</summary>
        public bool AutoScheduleCatchUp { get; set; } = true;
        public string AutoScheduleLastRun { get; set; } = "";      // yyyy-MM-dd of the day it last ran (or was skipped)
        public string AutoScheduleLastResult { get; set; } = "";
    }

    /// <summary>Smoke/probe runs never phone home.</summary>
    public bool LicensingDisabled => _noPrefs;

    /// <summary>The backup secret is made once, here, and kept in prefs; the licensing server is only ever told its hash.</summary>
    public string? EnsureBackupSecret()
    {
        if (string.IsNullOrWhiteSpace(Preferences.CloudBackupSecret))
        {
            // another copy of the program may have made one a moment ago: use that rather than a second
            try { if (File.Exists(PrefsPath) && JsonSerializer.Deserialize<Prefs>(File.ReadAllText(PrefsPath))?.CloudBackupSecret is { Length: > 0 } onDisk) { Preferences.CloudBackupSecret = onDisk; return onDisk; } } catch { }
            Preferences.CloudBackupSecret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            // the secret is only usable if it survives a restart: when it cannot be saved it is not used (and no hash is sent) rather than lost after the server has seen it
            if (!TrySavePrefs()) { Preferences.CloudBackupSecret = null; return null; }
        }
        return Preferences.CloudBackupSecret;
    }

    /// <summary>The install id is made once and kept in prefs; it is what the licensing server knows us by.</summary>
    public string EnsureInstallId()
    {
        var machine = LicenseClient.MachineId();
        if (string.IsNullOrWhiteSpace(Preferences.InstallId) || (Preferences.InstallMachineId is { Length: > 0 } m && m != machine))
        {
            // first run, or this prefs file was copied from another machine (moving the data folder to a
            // new PC): become a separate install rather than taking over, or demoting, the original
            Preferences.InstallId = Guid.NewGuid().ToString("N");
            Preferences.LicenseStatus = null; Preferences.LicenseCheckedAt = null;
        }
        if (Preferences.InstallMachineId != machine) Preferences.InstallMachineId = machine;
        SavePrefs();
        return Preferences.InstallId!;
    }

    public Prefs Preferences { get; }
    public Db Db { get; private set; } = null!;
    public SettingsService Settings { get; private set; } = null!;
    public LibraryService Library { get; private set; } = null!;
    public ClockService Clocks { get; private set; } = null!;
    public ScheduleService Schedule { get; private set; } = null!;
    public PlayMapService PlayMap { get; private set; } = null!;
    public StationService Stations { get; private set; } = null!;
    public ImportService Import { get; private set; } = null!;
    public EnrichService Enrich { get; private set; } = null!;
    public AiApplyService AiApply { get; private set; } = null!;
    public FaaiService Faai { get; private set; } = null!;
    public ChunkSyncService ChunkSync { get; private set; } = null!;
    public AsPlayedService AsPlayed { get; private set; } = null!;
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
        var restoreNote = MusicDirector.Core.CloudBackup.PendingRestore.TryApply(wanted);   // a backup restored last time takes effect now, before anything opens the file
        try { state.OpenDatabase(wanted); }
        catch (Exception e) when (!string.Equals(wanted, Path.Combine(DataDir, "musicdirector.db"), StringComparison.OrdinalIgnoreCase))
        {
            // The remembered file is gone or unreadable: fall back to the default so the app still starts
            state.OpenDatabase(Path.Combine(DataDir, "musicdirector.db"));
            state.StartupNotes.Insert(0, $"Could not open {wanted} ({e.Message}); opened the default database instead. Choose another file in Settings.");
        }
        if (restoreNote is not null) state.StartupNotes.Insert(0, restoreNote);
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

    private readonly object _prefsLock = new();
    public void SavePrefs() => TrySavePrefs();

    /// <summary>Save the preferences; false when they could not be written (the caller may depend on the save having happened).</summary>
    public bool TrySavePrefs()
    {
        if (_noPrefs) return true;
        try
        {
            // write-then-rename so a crash mid-write cannot leave a truncated file (it holds the install id)
            lock (_prefsLock)   // timers and the window can save at the same moment
            {
                var tmp = PrefsPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Preferences, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, PrefsPath, overwrite: true);
            }
            return true;
        }
        catch { return false; }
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
        PlayMap = new PlayMapService(db, Schedule);
        Stations = new StationService(db);
        Import = new ImportService(db);
        Enrich = new EnrichService(db, settings);
        AiApply = new AiApplyService(db);
        Faai = new FaaiService(db, settings);
        ChunkSync = new ChunkSyncService(db);
        AsPlayed = new AsPlayedService(db, settings);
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
