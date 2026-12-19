using System.Net;
using System.Security.Cryptography;
using System.Text;
using MusicDirector.Core.CloudBackup;
using MusicDirector.Core.Data;
using Xunit;

namespace MusicDirector.Core.Tests;

public class CloudBackupTests
{
    private sealed class Fake : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Seen = new();
        public readonly List<byte[]> Bodies = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Reply = _ => new(HttpStatusCode.OK);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Seen.Add(r); Bodies.Add(r.Content is null ? Array.Empty<byte>() : await r.Content.ReadAsByteArrayAsync(ct));
            return Reply(r);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static CloudBackupClient Client(Fake f) => new(new HttpClient(f), "https://lic.example/", "musicdirector", "install-1234", "tok-" + new string('a', 60));

    private static string Hex(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    [Fact]
    public void AZipHoldsAConsistentCopyOfTheDatabase_AndComesBackOutValidated()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA"); env.Song(cat, env.Artist("Someone"), "A song");
        var zip = BackupPackage.CreateZip(env.Db.Path, Path.Combine(env.Dir, "work"), "9.9.9", new[] { "Classic Rock" });
        Assert.True(File.Exists(zip));
        var back = Path.Combine(env.Dir, "extracted.db");
        BackupPackage.ExtractDatabase(zip, back);
        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={back};Mode=ReadOnly;Pooling=False"); c.Open();
        using var q = c.CreateCommand(); q.CommandText = "SELECT title FROM songs"; Assert.Equal("A song", q.ExecuteScalar());
        using var za = System.IO.Compression.ZipFile.OpenRead(zip);
        Assert.NotNull(za.GetEntry(BackupPackage.ManifestEntry));
        Assert.Empty(Directory.GetFiles(Path.Combine(env.Dir, "work"), "snapshot-*"));   // the temporary copy is gone
    }

    [Fact]
    public void ANonDatabaseOrAnEmptyZipIsRefusedBeforeAnythingIsReplaced()
    {
        using var env = new TestEnv();
        var junk = Path.Combine(env.Dir, "junk.db"); File.WriteAllBytes(junk, new byte[8192]);
        Assert.Throws<CloudBackupException>(() => BackupPackage.Validate(junk));
        var zip = Path.Combine(env.Dir, "bad.zip");
        using (var za = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create)) za.CreateEntry("readme.txt");
        Assert.Throws<CloudBackupException>(() => BackupPackage.ExtractDatabase(zip, Path.Combine(env.Dir, "x.db")));
    }

    private static int Songs(string db)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Mode=ReadOnly;Pooling=False"); c.Open();
        using var q = c.CreateCommand(); q.CommandText = "SELECT COUNT(*) FROM songs"; return Convert.ToInt32(q.ExecuteScalar());
    }

    [Fact]
    public void ARestoreIsStagedAndSwappedInAtTheNextStart_KeepingTheOldDatabase()
    {
        using var env = new TestEnv();
        var dir = Path.Combine(env.Dir, "data"); Directory.CreateDirectory(dir);
        var cat = env.Cat("AAA"); var art = env.Artist("A");
        env.Song(cat, art, "One");
        var live = Path.Combine(dir, "musicdirector.db");
        BackupPackage.ExtractDatabase(BackupPackage.CreateZip(env.Db.Path, Path.Combine(env.Dir, "w1"), "1", Array.Empty<string>()), live);   // the database in use: 1 song
        env.Song(cat, art, "Two");
        var restored = Path.Combine(env.Dir, "restored.db");
        BackupPackage.ExtractDatabase(BackupPackage.CreateZip(env.Db.Path, Path.Combine(env.Dir, "w2"), "1", Array.Empty<string>()), restored);   // the backup: 2 songs
        Assert.Null(PendingRestore.TryApply(live));                      // nothing staged: nothing happens
        PendingRestore.Stage(live, restored);
        Assert.True(File.Exists(PendingRestore.StagedPath(live)));
        var msg = PendingRestore.TryApply(live);
        Assert.Contains("restored backup is now in use", msg);
        Assert.False(File.Exists(PendingRestore.StagedPath(live)));
        Assert.Equal(2, Songs(live));                                    // the backup is the database now
        var kept = Assert.Single(Directory.GetFiles(dir, "musicdirector.db" + PendingRestore.KeepPrefix + "*"));
        Assert.Equal(1, Songs(kept));                                    // and the database it replaced is kept
    }

    [Fact]
    public void AStagedFileThatIsNotADatabaseIsDiscarded_AndTheCurrentDatabaseStays()
    {
        using var env = new TestEnv();
        var dir = Path.Combine(env.Dir, "data2"); Directory.CreateDirectory(dir);
        var live = Path.Combine(dir, "musicdirector.db"); File.Copy(env.Db.Path, live);
        var before = File.ReadAllBytes(live);
        File.WriteAllBytes(PendingRestore.StagedPath(live), new byte[9000]);
        var msg = PendingRestore.TryApply(live);
        Assert.Contains("discarded", msg);
        Assert.Equal(before, File.ReadAllBytes(live));
        Assert.False(File.Exists(PendingRestore.StagedPath(live)));
        Assert.Empty(Directory.GetFiles(dir, "*" + PendingRestore.KeepPrefix + "*"));
    }

    private static (string Live, string Restored) TwoDatabases(TestEnv env, string folder)
    {
        var dir = Path.Combine(env.Dir, folder); Directory.CreateDirectory(dir);
        var cat = env.Cat("AAA"); var art = env.Artist("A");
        env.Song(cat, art, "One");
        var live = Path.Combine(dir, "musicdirector.db");
        BackupPackage.ExtractDatabase(BackupPackage.CreateZip(env.Db.Path, Path.Combine(env.Dir, folder + "-w1"), "1", Array.Empty<string>()), live);
        env.Song(cat, art, "Two");
        var restored = Path.Combine(env.Dir, folder + "-restored.db");
        BackupPackage.ExtractDatabase(BackupPackage.CreateZip(env.Db.Path, Path.Combine(env.Dir, folder + "-w2"), "1", Array.Empty<string>()), restored);
        return (live, restored);
    }

    [Fact]
    public void AStagedRestoreOlderThanTwoHoursOrMadeForAnotherFileIsDiscardedNotApplied()
    {
        using var env = new TestEnv();
        var (live, restored) = TwoDatabases(env, "stale");
        PendingRestore.Stage(live, restored);
        File.WriteAllText(live + ".restore-pending.json", System.Text.Json.JsonSerializer.Serialize(new { target = Path.GetFullPath(live), stagedUtc = DateTime.UtcNow.AddHours(-3) }));
        Assert.Contains("two hours", PendingRestore.TryApply(live));
        Assert.Equal(1, Songs(live));                                         // the current database was not touched
        Assert.False(File.Exists(PendingRestore.StagedPath(live)));
        // staged for a different file in the same folder: it is not applied to this one
        var other = Path.Combine(Path.GetDirectoryName(live)!, "other.db"); File.Copy(live, other);
        PendingRestore.Stage(other, restored);
        File.Copy(PendingRestore.StagedPath(other), PendingRestore.StagedPath(live), overwrite: true);
        File.WriteAllText(live + ".restore-pending.json", System.Text.Json.JsonSerializer.Serialize(new { target = Path.GetFullPath(other), stagedUtc = DateTime.UtcNow }));
        Assert.Contains("different database", PendingRestore.TryApply(live));
        Assert.Equal(1, Songs(live));
    }

    [Fact]
    public void TheReplacedDatabaseIsKeptTogetherWithItsWriteAheadLog()
    {
        using var env = new TestEnv();
        var (live, restored) = TwoDatabases(env, "walkeep");
        File.WriteAllBytes(live + "-wal", new byte[] { 1, 2, 3 });   // work a crashed run had not checkpointed yet
        PendingRestore.Stage(live, restored);
        Assert.Contains("now in use", PendingRestore.TryApply(live));
        var kept = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(live)!, "musicdirector.db" + PendingRestore.KeepPrefix + "*").Where(f => !f.EndsWith("-wal") && !f.EndsWith("-shm")));
        Assert.True(File.Exists(kept + "-wal"));                          // moved with it, not deleted
        Assert.False(File.Exists(live + "-wal"));                         // and the restored database starts without it
        Assert.Equal(2, Songs(live));
    }

    [Fact]
    public void ABusyDatabaseFile_IsWaitedForThenTheRestoreIsDroppedAndNothingIsChanged()
    {
        using var env = new TestEnv();
        var (live, restored) = TwoDatabases(env, "busy");
        PendingRestore.Stage(live, restored);
        string? msg;
        using (new FileStream(live, FileMode.Open, FileAccess.Read, FileShare.None))   // the previous copy of the program still has the file
            msg = PendingRestore.TryApply(live);
        Assert.Contains("still in use", msg);
        Assert.False(File.Exists(PendingRestore.StagedPath(live)));        // dropped: it cannot be applied by surprise over later work
        Assert.Equal(1, Songs(live));                                      // the database is exactly as it was
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(live)!, "*" + PendingRestore.KeepPrefix + "*"));
    }

    [Fact]
    public void AFileThatIsBusyOnlyBrieflyIsWaitedFor()
    {
        using var env = new TestEnv();
        var (live, restored) = TwoDatabases(env, "brief");
        PendingRestore.Stage(live, restored);
        var hold = new FileStream(live, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = Task.Run(async () => { await Task.Delay(1500); hold.Dispose(); });
        var msg = PendingRestore.TryApply(live);
        release.Wait();
        Assert.Contains("now in use", msg);
        Assert.Equal(2, Songs(live));
    }

    [Fact]
    public void ABackupFromANewerProgramVersionIsRecognised_AndAFailedZipLeavesNothingBehind()
    {
        using var env = new TestEnv();
        var work = Path.Combine(env.Dir, "w");
        var zip = BackupPackage.CreateZip(env.Db.Path, work, "2.5.0", Array.Empty<string>());
        Assert.Equal("2.5.0", BackupPackage.ReadManifestVersion(zip));
        Assert.True(BackupPackage.IsNewerThan("2.5.0", "1.0.41")); Assert.False(BackupPackage.IsNewerThan("1.0.41", "1.0.41")); Assert.False(BackupPackage.IsNewerThan(null, "1.0.41"));
        Assert.ThrowsAny<Exception>(() => BackupPackage.CreateZip(Path.Combine(env.Dir, "missing.db"), Path.Combine(env.Dir, "w2"), "1", Array.Empty<string>()));
        Assert.Empty(Directory.GetFiles(Path.Combine(env.Dir, "w2")));    // no snapshot, no half-written zip
    }

    [Fact]
    public async Task TheClientSendsTheInstallIdAndTokenOnEveryCall_AndParsesTheList()
    {
        var f = new Fake { Reply = _ => Json("{\"keep\":30,\"backups\":[{\"id\":7,\"createdAt\":\"2026-12-19T10:00:00Z\",\"sizeBytes\":1234,\"sha256\":\"ab\",\"label\":\"1.0.41\"}]}") };
        var (list, keep) = await Client(f).ListAsync();
        Assert.Equal(30, keep); var b = Assert.Single(list);
        Assert.Equal(7, b.Id); Assert.Equal(1234, b.SizeBytes); Assert.Equal("1.0.41", b.Label); Assert.Equal(DateTimeKind.Utc, b.CreatedAt.Kind);
        var r = f.Seen[0];
        Assert.Equal("https://lic.example/api/install/backups", r.RequestUri!.ToString());
        Assert.Equal("musicdirector", r.Headers.GetValues("X-Product").Single());
        Assert.Equal("install-1234", r.Headers.GetValues("X-Install-Id").Single());
        Assert.StartsWith("tok-", r.Headers.GetValues("X-Backup-Token").Single());
    }

    [Fact]
    public async Task AnUploadCarriesTheFilesChecksum_AndIsRefusedIfTheServerStoredSomethingElse()
    {
        using var env = new TestEnv();
        var zip = Path.Combine(env.Dir, "b.zip"); var bytes = new byte[5000]; new Random(1).NextBytes(bytes); File.WriteAllBytes(zip, bytes);
        var sha = Hex(bytes);
        var f = new Fake { Reply = _ => Json($"{{\"id\":3,\"createdAt\":\"2026-12-19T10:00:00Z\",\"sizeBytes\":5000,\"sha256\":\"{sha}\",\"label\":\"x\"}}") };
        var info = await Client(f).UploadAsync(zip, "1.0.41 · Classic Rock ✓");
        Assert.Equal(3, info.Id);
        Assert.Equal(sha, f.Seen[0].Headers.GetValues("X-Backup-Sha256").Single());
        Assert.Equal(bytes, f.Bodies[0]);
        Assert.DoesNotContain('✓', f.Seen[0].Headers.GetValues("X-Backup-Label").Single());   // header text stays plain ASCII
        var bad = new Fake { Reply = _ => Json("{\"id\":3,\"createdAt\":\"2026-12-19T10:00:00Z\",\"sizeBytes\":5000,\"sha256\":\"" + new string('0', 64) + "\"}") };
        await Assert.ThrowsAsync<CloudBackupException>(() => Client(bad).UploadAsync(zip, null));
    }

    [Fact]
    public async Task ADownloadWithTheWrongChecksumIsDeleted_AndAGoodOneIsKept()
    {
        using var env = new TestEnv();
        var bytes = Encoding.UTF8.GetBytes(new string('z', 3000));
        var f = new Fake { Reply = _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) } };
        var dest = Path.Combine(env.Dir, "dl.zip");
        await Client(f).DownloadAsync(new CloudBackupInfo(1, DateTime.UtcNow, bytes.Length, Hex(bytes), null), dest);
        Assert.Equal(bytes, File.ReadAllBytes(dest));
        var dest2 = Path.Combine(env.Dir, "dl2.zip");
        var ex = await Assert.ThrowsAsync<CloudBackupException>(() => Client(f).DownloadAsync(new CloudBackupInfo(1, DateTime.UtcNow, bytes.Length, new string('1', 64), null), dest2));
        Assert.Contains("damaged", ex.Message);
        Assert.False(File.Exists(dest2));
    }

    [Theory]
    [InlineData(401, "did not accept")]
    [InlineData(403, "not enabled")]
    [InlineData(413, "too large")]
    [InlineData(429, "Too many")]
    [InlineData(500, "500")]
    public async Task ServerRefusalsComeBackAsPlainMessages(int code, string expected)
    {
        var f = new Fake { Reply = _ => Json(code == 403 ? "{\"error\":\"Cloud backup is not enabled for this installation.\"}" : "{}", (HttpStatusCode)code) };
        var ex = await Assert.ThrowsAsync<CloudBackupException>(() => Client(f).ListAsync());
        Assert.Equal(code, ex.StatusCode);
        Assert.Contains(expected, ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
