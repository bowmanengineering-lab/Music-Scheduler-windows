using System.Diagnostics;
using System.Net.Http;
using Avalonia.Controls.ApplicationLifetimes;
using MusicDirector.Core.CloudBackup;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;

namespace MusicDirector.App;

/// <summary>The cloud backup feature of this install: whether the licence allows it, backing up, listing, restoring. A backup is a zip of a
/// consistent copy of the database, kept on the licensing server for this install (its newest ones; the server prunes the rest).</summary>
public sealed class CloudBackupManager
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };   // uploads and restores are big, the server is far away
    private static readonly TimeSpan Every = TimeSpan.FromHours(23);

    private readonly AppState _state;
    private readonly Func<bool> _licenceCurrent;
    private readonly SemaphoreSlim _one = new(1, 1);

    public CloudBackupManager(AppState state, Func<bool> licenceCurrent) { _state = state; _licenceCurrent = licenceCurrent; }

    /// <summary>The licensing server switched the feature on for this install (and gave it its token), and the licence is current.</summary>
    public bool Available => !_state.LicensingDisabled && _state.Preferences.CloudBackupEnabled && !Mismatch && !string.IsNullOrEmpty(_state.Preferences.CloudBackupSecret) && _licenceCurrent();

    /// <summary>The server holds a different backup secret for this install (the preferences were lost or copied): an administrator has to reset it.</summary>
    public bool Mismatch => _state.Preferences.CloudBackupEnabled && _state.Preferences.CloudBackupState == "mismatch";

    public void NotifyChanged() => Changed?.Invoke();

    public bool Auto { get => _state.Preferences.CloudBackupAuto; set { _state.Preferences.CloudBackupAuto = value; _state.SavePrefs(); Changed?.Invoke(); } }
    public DateTime? LastBackupUtc => _state.Preferences.LastCloudBackupUtc;
    public bool Running { get; private set; }
    public string? LastError { get; private set; }
    public event Action? Changed;

    private CloudBackupClient Client() =>
        new(Http, LicenseClient.BaseUrl, LicenseClient.Product, _state.Preferences.InstallId ?? "", _state.Preferences.CloudBackupSecret ?? "");

    private static string WorkDir => Path.Combine(AppState.DataDir, "backup-temp");

    private void Sweep()
    {
        try { if (Directory.Exists(WorkDir)) foreach (var f in Directory.GetFiles(WorkDir)) if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromHours(1)) File.Delete(f); } catch { }
    }

    private void Require() { if (!Available) throw new CloudBackupException("Cloud backup is not enabled for this installation."); }

    /// <summary>Back the database up now. One at a time: a second call while one is running waits and then runs.</summary>
    public Task<CloudBackupInfo> BackUpNowAsync(CancellationToken ct = default) => BackUpAsync(auto: false, ct);

    private async Task<CloudBackupInfo> BackUpAsync(bool auto, CancellationToken ct)
    {
        Require();
        await _one.WaitAsync(ct);
        string? zip = null;
        try
        {
            // an automatic backup that waited behind a manual one finds the day already covered
            if (auto && (!Auto || (LastBackupUtc is { } last && last <= DateTime.UtcNow.AddMinutes(5) && DateTime.UtcNow - last < Every))) return null!;
            Running = true; Changed?.Invoke();
            Sweep();
            var names = _state.Stations.ListStations().Select(s => s.Station.Name).ToList();
            var label = $"{LicenseClient.AppVersion()} · {string.Join(", ", names)}";
            zip = await Task.Run(() => BackupPackage.CreateZip(_state.Db.Path, WorkDir, LicenseClient.AppVersion(), names), ct);
            if (_state.Preferences.CloudBackupMaxBytes is long max && new FileInfo(zip).Length > max)
                throw new CloudBackupException($"The backup is {new FileInfo(zip).Length / 1048576} MB; the licensing server accepts at most {max / 1048576} MB. Ask for the limit to be raised.");
            var info = await Client().UploadAsync(zip, label, ct);
            _state.Preferences.LastCloudBackupUtc = DateTime.UtcNow; _state.SavePrefs();
            LastError = null;
            return info;
        }
        catch (CloudBackupException e) { LastError = e.Message; throw; }
        catch (Exception e) when (e is not OperationCanceledException) { LastError = "The backup failed: " + e.Message; throw new CloudBackupException(LastError, null, e); }
        finally
        {
            if (zip is not null) { try { File.Delete(zip); } catch { } }
            Running = false; _one.Release(); Changed?.Invoke();
        }
    }

    // ── rules-audit reports ────────────────────────────────────────────────
    // Sent over the same connection and proof as the backups, when this install may use cloud backup. Never part of a backup's state:
    // a failed audit upload does not touch LastError, which the Utils backup page shows.

    private readonly SemaphoreSlim _auditOne = new(1, 1);

    /// <summary>The last audit upload's failure, or null (kept apart from the backup status).</summary>
    public string? LastAuditError { get; private set; }

    /// <summary>Build the audit of one day and send it to the licensing server. Throws <see cref="CloudBackupException"/> with a message fit to show.</summary>
    public async Task<AuditReportInfo> SendAuditAsync(Tenant t, string logId, CancellationToken ct = default)
    {
        if (!Available) throw new CloudBackupException("Sending audits to support needs Cloud backup to be switched on for this installation (ask for it on the licensing server).");
        await _auditOne.WaitAsync(ct);
        try
        {
            var (rep, text) = await Task.Run(() => { var r = _state.Schedule.AuditLog(t, logId); return (r, Audit.Render(r)); }, ct);
            var sm = Audit.Summarize(rep);
            var info = await Client().UploadAuditReportAsync(text, rep.Station, rep.Date, sm.Level, sm.Headline, ct);
            LastAuditError = null;
            return info;
        }
        catch (CloudBackupException e) { LastAuditError = e.Message; throw; }
        catch (Exception e) when (e is not OperationCanceledException) { LastAuditError = "The audit could not be sent: " + e.Message; throw new CloudBackupException(LastAuditError, null, e); }
        finally { _auditOne.Release(); }
    }

    private static bool Retryable(Exception e) => e is CloudBackupException { StatusCode: null or 429 or >= 500 };

    /// <summary>After Generate: send the day's audit in the background when the feature is available. Never blocks, never throws, never
    /// touches the UI; one retry five minutes later when the server could not be reached or was busy (it is dropped if the program closes first).</summary>
    public void QueueAuditUpload(Tenant t, string logId)
    {
        if (!Available) return;
        _ = Task.Run(async () =>
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try { await SendAuditAsync(t, logId); return; }
                catch (Exception e)
                {
                    System.Diagnostics.Trace.TraceWarning("Audit upload for " + logId + " failed: " + e.Message);
                    if (attempt == 0 && Retryable(e)) { try { await Task.Delay(TimeSpan.FromMinutes(5)); } catch { return; } }
                    else return;
                }
            }
        });
    }

    /// <summary>The once-a-day backup: when the feature is on, the user has not turned it off and the last backup is a day old. Never throws;
    /// returns a message to show only when something went wrong.</summary>
    public async Task<string?> MaybeAutoBackUpAsync()
    {
        if (!Available || !Auto || Running) return null;
        // a last-backup time in the future (a clock that was once set wrong) must not switch automatic backups off until the clock catches up
        if (LastBackupUtc is { } last && last <= DateTime.UtcNow.AddMinutes(5) && DateTime.UtcNow - last < Every) return null;
        try { await BackUpAsync(auto: true, default); return null; }
        catch (Exception e) { return "The automatic cloud backup did not complete: " + e.Message; }
    }

    public async Task<(IReadOnlyList<CloudBackupInfo> Backups, int Keep)> ListAsync(CancellationToken ct = default)
    {
        Require();
        return await Client().ListAsync(ct);
    }

    public async Task DeleteAsync(CloudBackupInfo info, CancellationToken ct = default)
    {
        Require();
        await Client().DeleteAsync(info.Id, ct);
    }

    /// <summary>Download a backup, check it, and stage it: the database is swapped in the next time the program starts. Nothing in use is touched here.</summary>
    public async Task StageRestoreAsync(CloudBackupInfo info, CancellationToken ct = default)
    {
        Require();
        await _one.WaitAsync(ct);
        Running = true; Changed?.Invoke();
        string? zip = null, extracted = null;
        try
        {
            Sweep(); Directory.CreateDirectory(WorkDir);
            zip = Path.Combine(WorkDir, $"restore-{info.Id}-{Guid.NewGuid():N}.zip");
            extracted = Path.Combine(WorkDir, $"restore-{info.Id}-{Guid.NewGuid():N}.db");
            await Client().DownloadAsync(info, zip, ct);
            var madeBy = BackupPackage.ReadManifestVersion(zip);
            if (BackupPackage.IsNewerThan(madeBy, LicenseClient.AppVersion()))
                throw new CloudBackupException($"That backup was made by Music Director {madeBy}, which is newer than this program ({LicenseClient.AppVersion()}). Update the program first, then restore it.");
            await Task.Run(() => BackupPackage.ExtractDatabase(zip, extracted), ct);   // refuses anything that is not a sound Music Director database
            PendingRestore.Stage(_state.Db.Path, extracted);
        }
        finally
        {
            foreach (var f in new[] { zip, extracted }) if (f is not null) { try { File.Delete(f); } catch { } }
            Running = false; _one.Release(); Changed?.Invoke();
        }
    }
}

/// <summary>Start a fresh copy of the program and close this one (a restored database is swapped in at start-up). The new copy is told this
/// process's id and waits for it to finish closing before it touches the database file.</summary>
public static class AppRestart
{
    /// <summary>Returns false (and starts nothing) when the new copy could not be started; the caller must then forget the staged restore.</summary>
    public static bool Now()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return false;
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { "--wait-pid", Environment.ProcessId.ToString(), Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks.ToString() } }); }
        catch { return false; }
        (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        return true;
    }
}
