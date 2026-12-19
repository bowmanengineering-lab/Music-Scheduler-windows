using MusicDirector.Core.Ai;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;
using NAudio.Wave;
using Xunit;

namespace MusicDirector.Core.Tests;

public class FolderWatchTests
{
    private sealed class FakeAnalyzer : IWatchAnalyzer
    {
        public readonly List<(string Title, WatchOptions Options)> Calls = new();
        public Func<Song, WatchAnalysisResult> Reply = _ => new("did things");
        public Task<WatchAnalysisResult> AnalyzeAsync(Tenant t, Song song, string path, WatchOptions options, CancellationToken ct)
        { Calls.Add((song.Title, options)); return Task.FromResult(Reply(song)); }
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static (Category Cat, string Folder) WatchedCategory(TestEnv env, string name, WatchOptions? opts = null, bool active = true, bool subfolders = false, DateTime? since = null)
    {
        var cat = env.Cat(name, active: active);
        var folder = Path.Combine(env.Dir, "watch-" + name); Directory.CreateDirectory(folder);
        cat.WatchEnabled = true; cat.WatchFolder = folder; cat.WatchSubfolders = subfolders; cat.WatchSince = since;
        cat.WatchOptionsJson = (opts ?? new WatchOptions()).ToJson();
        using var c = env.Db.Open(); Db.Update(c, cat);
        return (cat, folder);
    }

    private static FolderWatchService Service(TestEnv env, IWatchAnalyzer? analyzer = null) =>
        new(env.Db, new ImportService(env.Db), new SettingsService(env.Db), analyzer) { StableAfter = TimeSpan.Zero };

    private static List<Song> Songs(TestEnv env) { using var c = env.Db.Open(); return Db.Query<Song>(c, "SELECT * FROM songs"); }

    /// <summary>A short mono tone: tone for toneSec, then silence.</summary>
    private static string Wav(string dir, string name, double toneSec, double silenceSec)
    {
        var path = Path.Combine(dir, name);
        const int sr = 44100;
        using var w = new WaveFileWriter(path, new WaveFormat(sr, 16, 1));
        for (int i = 0; i < (int)(toneSec * sr); i++) w.WriteSample((float)(0.7 * Math.Sin(2 * Math.PI * 440 * i / sr)));
        for (int i = 0; i < (int)(silenceSec * sr); i++) w.WriteSample(0f);
        return path;
    }

    [Fact]
    public async Task NewFilesInAWatchedFolderAreImportedIntoItsCategory_WithTheirChunkData_AndOnlyOnce()
    {
        using var env = new TestEnv();
        var (cat, folder) = WatchedCategory(env, "Gold");
        File.Copy(Fixture("tagged.mp3"), Path.Combine(folder, "tagged.mp3"));
        Wav(folder, "tone.wav", 3, 1);
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "not audio");
        var svc = Service(env);
        var r = await svc.ScanAsync(env.T);
        Assert.Equal(2, r.Imported);
        var songs = Songs(env);
        Assert.Equal(2, songs.Count);
        Assert.All(songs, s => { Assert.Equal(cat.Id, s.CategoryId); Assert.True(s.IsActive); Assert.True(s.DurationMs > 0); });
        Assert.Contains(songs, s => s.Title.Length > 0 && s.Title != "tagged");   // the title comes from the file's own tags
        Assert.Equal(2, svc.RecentEvents(env.T).Count(e => e.Kind == "imported"));
        var again = await svc.ScanAsync(env.T);
        Assert.Equal(0, again.Imported); Assert.Equal(2, Songs(env).Count);   // nothing is imported twice
    }

    [Fact]
    public async Task ASongDeletedFromTheLibraryIsNotImportedAgainWhileItsFileIsStillInTheFolder()
    {
        using var env = new TestEnv();
        var (cat, folder) = WatchedCategory(env, "Gold", subfolders: true);
        File.Copy(Fixture("tagged.mp3"), Path.Combine(folder, "tagged.mp3"));
        var svc = Service(env);
        Assert.Equal(1, (await svc.ScanAsync(env.T)).Imported);
        using (var c = env.Db.Open()) Db.Execute(c, "DELETE FROM songs");
        var again = Service(env);   // a fresh service, as after a restart
        Assert.Equal(0, (await again.ScanAsync(env.T)).Imported);
        Assert.Empty(Songs(env));
        // the file put in the folder again (a new copy has a new time) is a new arrival
        var f = Path.Combine(folder, "tagged.mp3"); File.Delete(f); await Task.Delay(1100);
        File.Copy(Fixture("tagged.mp3"), f); File.SetCreationTimeUtc(f, DateTime.UtcNow);   // (NTFS can give a just-recreated file its old creation time)
        var rr = await Service(env).ScanAsync(env.T);
        { using var cx = env.Db.Open(); Assert.True(rr.Imported == 1, string.Join(" | ", Db.Rows(cx, "SELECT kind || ': ' || message FROM watch_events ORDER BY id DESC LIMIT 3").Select(r => r[0]?.ToString()))); }
    }

    [Fact]
    public async Task ANonMusicCategoryCanWatchAFolderToo()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Imaging", type: "non_music");
        var folder = Path.Combine(env.Dir, "watch-imaging"); Directory.CreateDirectory(folder);
        cat.WatchEnabled = true; cat.WatchFolder = folder; cat.WatchOptionsJson = new WatchOptions().ToJson();
        using (var c = env.Db.Open()) Db.Update(c, cat);
        Wav(folder, "Station - Sweeper.wav", 2, 0);
        Assert.Equal(1, (await Service(env).ScanAsync(env.T)).Imported);
        Assert.Equal(cat.Id, Songs(env).Single().CategoryId);
    }

    [Fact]
    public async Task FilesThatWereThereBeforeTheWatchStartedAreLeftAlone_WhenAsked()
    {
        using var env = new TestEnv();
        var (_, folder) = WatchedCategory(env, "Gold", since: DateTime.UtcNow.AddHours(1));
        File.Copy(Fixture("tagged.mp3"), Path.Combine(folder, "old.mp3"));
        Assert.Equal(0, (await Service(env).ScanAsync(env.T)).Imported);
        Assert.Empty(Songs(env));
    }

    [Fact]
    public async Task AFileStillBeingCopiedIsNotReadUntilItHasSettled()
    {
        using var env = new TestEnv();
        var (_, folder) = WatchedCategory(env, "Gold");
        var path = Path.Combine(folder, "arriving.mp3"); File.Copy(Fixture("tagged.mp3"), path);
        var slow = new FolderWatchService(env.Db, new ImportService(env.Db), new SettingsService(env.Db), null) { StableAfter = TimeSpan.FromHours(1) };
        Assert.Equal(0, (await slow.ScanAsync(env.T)).Imported);              // too new
        var svc = Service(env);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))   // the copier still holds it
            Assert.Equal(0, (await svc.ScanAsync(env.T)).Imported);
        Assert.Equal(1, (await svc.ScanAsync(env.T)).Imported);               // let go: now it is imported
    }

    [Fact]
    public async Task AnUnusableFileIsReportedOnceAndNotTriedAgainUntilItChanges()
    {
        using var env = new TestEnv();
        var (_, folder) = WatchedCategory(env, "Gold");
        var junk = Path.Combine(folder, "junk.wav"); File.WriteAllBytes(junk, new byte[200]);
        var svc = Service(env);
        Assert.Equal(1, (await svc.ScanAsync(env.T)).Problems);
        Assert.Equal(0, (await svc.ScanAsync(env.T)).Problems);               // not again
        Assert.Single(svc.RecentEvents(env.T), e => e.Kind == "problem");
        File.Delete(junk); Wav(folder, "junk.wav", 2, 1);                      // fixed: it is a file again
        Assert.Equal(1, (await svc.ScanAsync(env.T)).Imported);
    }

    [Fact]
    public async Task ACategoryThatIsNotEnabledForSchedulingImportsInactive_AndSubfoldersOnlyWhenAsked()
    {
        using var env = new TestEnv();
        var (_, folder) = WatchedCategory(env, "Off", active: false);
        File.Copy(Fixture("tagged.mp3"), Path.Combine(folder, "a.mp3"));
        await Service(env).ScanAsync(env.T);
        Assert.False(Assert.Single(Songs(env)).IsActive);

        using var env2 = new TestEnv();
        var (_, f2) = WatchedCategory(env2, "Deep");
        Directory.CreateDirectory(Path.Combine(f2, "sub")); File.Copy(Fixture("tagged.mp3"), Path.Combine(f2, "sub", "b.mp3"));
        Assert.Equal(0, (await Service(env2).ScanAsync(env2.T)).Imported);
        using var env3 = new TestEnv();
        var (_, f3) = WatchedCategory(env3, "Deep", subfolders: true);
        Directory.CreateDirectory(Path.Combine(f3, "sub")); File.Copy(Fixture("tagged.mp3"), Path.Combine(f3, "sub", "b.mp3"));
        Assert.Equal(1, (await Service(env3).ScanAsync(env3.T)).Imported);
    }

    [Fact]
    public async Task ASongWithAnalysisIsHeldOutOfTheSchedulerUntilItsAnalysisIsDone()
    {
        using var env = new TestEnv();
        var (_, folder) = WatchedCategory(env, "Gold", new WatchOptions { Eom = true, Key = true });
        File.Copy(Fixture("tagged.mp3"), Path.Combine(folder, "a.mp3"));
        var fake = new FakeAnalyzer { Reply = _ => new("busy", RetryLater: true) };
        var svc = Service(env, fake);
        var first = await svc.ScanAsync(env.T);
        Assert.Equal(1, first.Imported); Assert.Equal(0, first.Analysed);
        Assert.False(Assert.Single(Songs(env)).IsActive);                       // waiting
        Assert.Equal(1, svc.PendingCount(env.T));
        fake.Reply = _ => new("key C; EOM 3.0s");
        var second = await svc.ScanAsync(env.T);
        Assert.Equal(1, second.Analysed);
        Assert.True(Assert.Single(Songs(env)).IsActive);                        // done: scheduled from now on
        Assert.Equal(0, svc.PendingCount(env.T));
        Assert.Equal(2, fake.Calls.Count);
        Assert.True(fake.Calls[0].Options.Eom && fake.Calls[0].Options.Key && !fake.Calls[0].Options.Gender);
        Assert.Contains(svc.RecentEvents(env.T), e => e.Kind == "analysed" && e.Message.Contains("EOM 3.0s"));
    }

    [Fact]
    public async Task APendingAnalysisSurvivesARestart_AndALostFileDoesNotActivateItsSong()
    {
        using var env = new TestEnv();
        var (_, folder) = WatchedCategory(env, "Gold", new WatchOptions { Key = true });
        var f1 = Path.Combine(folder, "a.mp3"); File.Copy(Fixture("tagged.mp3"), f1);
        var f2 = Wav(folder, "b.wav", 3, 1);
        var busy = new FakeAnalyzer { Reply = _ => new("busy", RetryLater: true) };
        await Service(env, busy).ScanAsync(env.T);
        Assert.Equal(2, Songs(env).Count(s => !s.IsActive));
        File.Delete(f2);                                                        // one file disappears meanwhile
        var fresh = Service(env, new FakeAnalyzer());                           // "the program was restarted": a new service, same database
        await fresh.ScanAsync(env.T);
        var songs = Songs(env);
        Assert.Single(songs, s => s.IsActive);                                   // the one that still exists was analysed and activated
        Assert.Single(songs, s => !s.IsActive);                                  // the lost one is not activated
        Assert.Equal(0, fresh.PendingCount(env.T));
        Assert.Contains(fresh.RecentEvents(env.T), e => e.Kind == "problem" && e.Message.Contains("no longer there"));
    }

    [Fact]
    public async Task AMissingWatchedFolderIsReportedOnceAnHour_AndNothingIsTouched()
    {
        using var env = new TestEnv();
        var (cat, folder) = WatchedCategory(env, "Gold");
        var cat2 = env.Cat("Existing"); var art = env.Artist("A");
        var song = env.Song(cat2, art, "Keep me", s => s.FilePath = Path.Combine(folder, "old.wav"));
        Directory.Delete(folder);
        var svc = Service(env);
        await svc.ScanAsync(env.T); await svc.ScanAsync(env.T);
        Assert.Single(svc.RecentEvents(env.T), e => e.Kind == "folder-missing");
        Assert.Single(Songs(env));                                                // nothing was marked, changed or removed
        Assert.True(Songs(env)[0].IsActive);
    }

    [Fact]
    public async Task TheAnalyzerFillsOnlyWhatIsMissing_EomFromTheAudio_AndLeavesAnExistingEomAlone()
    {
        using var env = new TestEnv();
        var (_, folder) = WatchedCategory(env, "Gold", new WatchOptions { Eom = true });
        var wav = Wav(folder, "tone.wav", 3, 2);
        var analyzer = new WatchAnalyzer(env.Db, new SettingsService(env.Db), new AiApplyService(env.Db), null, () => -11);
        var svc = Service(env, analyzer);
        var r = await svc.ScanAsync(env.T);
        Assert.Equal(1, r.Imported); Assert.Equal(1, r.Analysed);
        var s = Assert.Single(Songs(env));
        Assert.InRange(s.SeguePointMs, 2900, 3150);                              // where the tone stops
        Assert.True(s.IsActive);

        // a second song that already has an EOM keeps it
        using var env2 = new TestEnv();
        var (cat2, folder2) = WatchedCategory(env2, "Gold", new WatchOptions { Eom = true });
        var wav2 = Wav(folder2, "tone2.wav", 3, 2);
        var art = env2.Artist("A");
        var pre = env2.Song(cat2, art, "already", s2 => { s2.FilePath = wav2; s2.SeguePointMs = 1234; s2.DurationMs = 5000; s2.IsActive = false; });
        using (var c = env2.Db.Open()) Db.Insert(c, new WatchPending { GroupId = env2.T.GroupId, CategoryId = cat2.Id, SongId = pre.Id });
        var svc2 = Service(env2, new WatchAnalyzer(env2.Db, new SettingsService(env2.Db), new AiApplyService(env2.Db), null, () => -11));
        await svc2.ScanAsync(env2.T);
        using var c2 = env2.Db.Open();
        var after = Db.Query<Song>(c2, "SELECT * FROM songs WHERE id = @i", new { i = pre.Id }).Single();
        Assert.Equal(1234, after.SeguePointMs);                                   // never replaced
        Assert.True(after.IsActive);
    }

    [Fact]
    public void WatchOptionsRoundTripAndTolerateJunk()
    {
        var o = new WatchOptions { Key = true, Gender = true, IntroModel = "small" };
        var back = WatchOptions.Parse(o.ToJson());
        Assert.True(back.Key && back.Gender && !back.Bpm && back.AnyAnalysis); Assert.Equal("small", back.IntroModel);
        Assert.False(WatchOptions.Parse("{not json").AnyAnalysis); Assert.False(WatchOptions.Parse(null).AnyAnalysis);
    }
}
