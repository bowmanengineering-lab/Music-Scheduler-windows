using System.Security.Cryptography;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>An MP3's ID3 tags follow the library: title, artist, album, genre, year and BPM, as ID3v2.3, with every other frame and the audio untouched.</summary>
public class Id3WriteTests
{
    private static readonly DateTime Past = new(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static string Fx(string n) => Path.Combine(AppContext.BaseDirectory, "Fixtures", n);

    private static string Copy(string fixture, string? dir = null, string? name = null)
    {
        var path = Path.Combine(dir ?? Path.GetTempPath(), name ?? $"md-id3-{Guid.NewGuid():N}.mp3");
        File.Copy(Fx(fixture), path);
        File.SetLastWriteTimeUtc(path, Past);
        return path;
    }

    private static string AudioHash(string path)
    {
        using var f = TagLib.File.Create(path);
        var start = f.InvariantStartPosition; var end = f.InvariantEndPosition;
        using var s = File.OpenRead(path);
        s.Seek(start, SeekOrigin.Begin);
        var buf = new byte[end - start];
        s.ReadExactly(buf);
        return Convert.ToHexString(SHA256.HashData(buf));
    }

    [Fact]
    public void AllSixFieldsAreWrittenAsId3v23_ReadBackAndTheFileIsTouched()
    {
        var path = Copy("tagged.mp3");
        try
        {
            var r = AudioTags.WriteTags(path, "A New Title", "The Commodores", "A New Album", "Soul", 1978, 96);
            Assert.True(r.Ok, r.Detail); Assert.True(r.Changed); Assert.Contains("ID3v2.3", r.Detail);
            var t = AudioTags.Read(path);
            Assert.Equal("A New Title", t.Title); Assert.Equal("The Commodores", t.Artist); Assert.Equal("A New Album", t.Album);
            Assert.Equal("Soul", t.Genre); Assert.Equal(1978, t.Year); Assert.Equal(96, t.Bpm);
            using var f = TagLib.File.Create(path);
            Assert.Equal(3, ((TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2, false)).Version);
            Assert.True(File.GetLastWriteTimeUtc(path) > Past.AddYears(1), "modified time did not move");
            // a second identical call finds nothing to do
            var bytes = File.ReadAllBytes(path);
            Assert.False(AudioTags.WriteTags(path, "A New Title", "The Commodores", "A New Album", "Soul", 1978, 96).Changed);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void EveryOtherFrameAndTheAudioSurvive()
    {
        var path = Copy("tagged.mp3");
        try
        {
            var cover = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 0xFF, 0xD9 };
            using (var f = TagLib.File.Create(path))
            {
                var v2 = (TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2, true);
                v2.Pictures = new TagLib.IPicture[] { new TagLib.Picture(new TagLib.ByteVector(cover)) { Type = TagLib.PictureType.FrontCover, MimeType = "image/jpeg", Description = "cover" } };
                TagLib.Id3v2.UserTextInformationFrame.Get(v2, "REPLAYGAIN_TRACK_GAIN", true).Text = new[] { "-6.50 dB" };
                v2.Comment = "keep this comment";
                f.Save();
            }
            File.SetLastWriteTimeUtc(path, Past);
            var audioBefore = AudioHash(path);
            var decodedBefore = AudioDecoder.Decode(path, 0, 5);

            var r = AudioTags.WriteTags(path, "Changed Title", "Changed Artist", "Changed Album", "Funk", 1981, 111);
            Assert.True(r.Ok && r.Changed, r.Detail);

            using var g = TagLib.File.Create(path);
            var after = (TagLib.Id3v2.Tag)g.GetTag(TagLib.TagTypes.Id3v2, false);
            Assert.Equal("Changed Title", after.Title);
            Assert.Single(after.Pictures); Assert.Equal(cover, after.Pictures[0].Data.Data); Assert.Equal("image/jpeg", after.Pictures[0].MimeType);
            Assert.Equal("-6.50 dB", TagLib.Id3v2.UserTextInformationFrame.Get(after, "REPLAYGAIN_TRACK_GAIN", false)?.Text.FirstOrDefault());
            Assert.Equal("keep this comment", after.Comment);
            Assert.Equal(audioBefore, AudioHash(path));      // the MPEG audio bytes are exactly as they were
            // and it still decodes, to the same samples
            var decodedAfter = AudioDecoder.Decode(path, 0, 5);
            Assert.Equal(decodedBefore.SampleRate, decodedAfter.SampleRate); Assert.True(decodedAfter.Length > 44100 * 2);
            Assert.Equal(decodedBefore.Length, decodedAfter.Length);
            Assert.Equal(decodedBefore.Channels[0], decodedAfter.Channels[0]);
            Assert.InRange(AudioDecoder.Duration(path)!.Value.TotalMilliseconds, 2900, 3200);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AnExistingId3v1TagIsUpdatedToo_AndNoneIsAdded()
    {
        var withV1 = Copy("untagged.mp3");
        var onlyV2 = Copy("untagged.mp3");
        try
        {
            using (var f = TagLib.File.Create(withV1))
            {
                var v1 = f.GetTag(TagLib.TagTypes.Id3v1, true); v1.Title = "Old v1"; v1.Performers = new[] { "Old v1 artist" }; v1.Album = "Old v1 album"; v1.Year = 1970;
                var v2 = f.GetTag(TagLib.TagTypes.Id3v2, true); v2.Title = "Old v2"; v2.Performers = new[] { "Old v2 artist" };
                f.Save();
            }
            Assert.True(AudioTags.WriteTags(withV1, "Brand New", "New Artist", "New Album", "Rock", 1999, 100).Changed);
            using (var f = TagLib.File.Create(withV1))
            {
                Assert.True(f.TagTypesOnDisk.HasFlag(TagLib.TagTypes.Id3v1) && f.TagTypesOnDisk.HasFlag(TagLib.TagTypes.Id3v2));
                var v1 = f.GetTag(TagLib.TagTypes.Id3v1, false);
                Assert.Equal("Brand New", v1.Title); Assert.Equal("New Artist", v1.FirstPerformer); Assert.Equal("New Album", v1.Album); Assert.Equal(1999u, v1.Year);
                Assert.Equal("Brand New", f.GetTag(TagLib.TagTypes.Id3v2, false).Title);
            }
            Assert.True(AudioTags.WriteTags(onlyV2, "Plain", "Artist", "Album", "Rock", 2001, 90).Changed);
            using var g = TagLib.File.Create(onlyV2);
            Assert.True(g.TagTypesOnDisk.HasFlag(TagLib.TagTypes.Id3v2)); Assert.False(g.TagTypesOnDisk.HasFlag(TagLib.TagTypes.Id3v1));   // TagTypes always lists a virtual v1; only what is on disk counts
        }
        finally { File.Delete(withV1); File.Delete(onlyV2); }
    }

    [Fact]
    public void AnAgreeingFileIsNotTouched_AndAnEmptyLibraryValueNeverBlanksATag()
    {
        var path = Copy("tagged.mp3");
        try
        {
            var before = AudioTags.Read(path); var bytes = File.ReadAllBytes(path);
            var same = AudioTags.WriteTags(path, before.Title, before.Artist, before.Album, before.Genre, before.Year, before.Bpm);
            Assert.True(same.Ok); Assert.False(same.Changed);
            Assert.Equal(bytes, File.ReadAllBytes(path)); Assert.Equal(Past, File.GetLastWriteTimeUtc(path));
            // the library knows only a title: album, genre, year and BPM stay as the file has them
            var r = AudioTags.WriteTags(path, "Only The Title Changed", before.Artist, "", "", 0, 0);
            Assert.True(r.Changed);
            var after = AudioTags.Read(path);
            Assert.Equal("Only The Title Changed", after.Title);
            Assert.Equal(before.Album, after.Album); Assert.Equal(before.Genre, after.Genre); Assert.Equal(before.Year, after.Year); Assert.Equal(before.Bpm, after.Bpm);
            // fill-only mode (the Utils sync without 'every song'): a value the file has stays, an empty one is filled
            Assert.False(AudioTags.WriteTags(path, "Different", "Different", "Different", "Jazz", 1960, 70, onlyIfEmpty: true).Changed);
            var bare = Copy("untagged.mp3");
            try
            {
                var fill = AudioTags.WriteTags(bare, "Filled", "Filler", "Fill Album", "Pop", 2005, 120, onlyIfEmpty: true);
                Assert.True(fill.Changed, fill.Detail);
                var t = AudioTags.Read(bare);
                Assert.Equal("Filled", t.Title); Assert.Equal("Filler", t.Artist); Assert.Equal(2005, t.Year); Assert.Equal(120, t.Bpm);
                var dry = Copy("untagged.mp3");
                var d = AudioTags.WriteTags(dry, "X", "Y", "", "", 0, 0, dryRun: true);
                Assert.True(d.Changed); Assert.Equal(Past, File.GetLastWriteTimeUtc(dry)); File.Delete(dry);   // a dry run writes nothing
            }
            finally { File.Delete(bare); }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void BulkEditAndArtistRename_UpdateMp3sAndWavsTogether_ALockedMp3IsReported()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Gold", 0, 60); var art = env.Artist("Commorores");
        var mp3 = Copy("tagged.mp3", env.Dir, "song.mp3");
        var mp3b = Copy("untagged.mp3", env.Dir, "second.mp3");
        var wav = Path.Combine(env.Dir, "song.wav");
        using (var w = new NAudio.Wave.WaveFileWriter(wav, new NAudio.Wave.WaveFormat(44100, 16, 1))) for (int i = 0; i < 3 * 44100; i++) w.WriteSample(0.1f);
        Assert.True(RiffParser.EnsureChunks(wav, new RiffParser.CartSeed("Old Wav", "Commorores", "5001", 1979, 3000)).CartAdded);
        File.SetLastWriteTimeUtc(wav, Past);
        var sMp3 = env.Song(cat, art, "Old Mp3", s => { s.FilePath = mp3; s.Album = "Album"; s.Genre = "Soul"; s.ReleaseYear = 1979; s.Bpm = 100; });
        var sMp3b = env.Song(cat, art, "Old Second", s => { s.FilePath = mp3b; });
        var sWav = env.Song(cat, art, "Old Wav", s => { s.FilePath = wav; s.CutId = "5001"; s.ReleaseYear = 1979; });
        var ids = new[] { sMp3.Id, sMp3b.Id, sWav.Id };
        var lib = new LibraryService(env.Db); var sync = new ChunkSyncService(env.Db);

        lib.BulkApplyFields(env.T, ids, new LibraryService.BulkFields { TitleFind = "Old", TitleReplace = "New", Genre = "Funk", Album = "Greatest" });
        var r = sync.SyncSongs(env.T, ids, env.Dir);
        Assert.Equal(0, r.Failed); Assert.Equal(3, r.Written);
        var t = AudioTags.Read(mp3);
        Assert.Equal("New Mp3", t.Title); Assert.Equal("Funk", t.Genre); Assert.Equal("Greatest", t.Album); Assert.Equal(1979, t.Year); Assert.Equal(100, t.Bpm);
        Assert.Equal("New Second", AudioTags.Read(mp3b).Title);
        Assert.Equal("New Wav", RiffParser.ParseFile(wav).Cart!.Title);
        Assert.Equal((1, 2), (sync.CountAudioFiles(env.T, ids).Wav, sync.CountAudioFiles(env.T, ids).Mp3));
        Assert.Contains("3 audio files (1 WAV chunk / 2 MP3 tags)", ChunkSyncService.DescribeFiles(sync.CountAudioFiles(env.T, ids)));

        // artist rename: both formats follow
        var artist = lib.ListArtists(env.T).First(a => a.Id == art.Id); artist.Name = "The Commodores"; lib.UpdateArtist(env.T, artist);
        ChunkSyncResult rr;
        using (new FileStream(mp3b, FileMode.Open, FileAccess.Read, FileShare.None))   // a player holding one MP3
            rr = sync.SyncSongs(env.T, sync.SongIdsOfArtist(env.T, art.Id), env.Dir);
        Assert.Equal(1, rr.Failed); Assert.Equal(2, rr.Written);
        Assert.Equal("The Commodores", AudioTags.Read(mp3).Artist); Assert.Equal("The Commodores", RiffParser.ParseFile(wav).Cart!.Artist);
        Assert.NotEqual("The Commodores", AudioTags.Read(mp3b).Artist);               // still disagrees, and the library has the new name
        Assert.Contains(rr.Problems, p => p.Contains("in use") || p.Contains("read-only"));
        Assert.Equal(1, sync.SyncSongs(env.T, ids, env.Dir).Written);                 // the next run repairs it
        // the Utils sync with 'every song' finds everything in agreement
        var utils = sync.Run(env.T, null, false, env.Dir, true, replaceAll: true);
        Assert.Equal(0, utils.Written); Assert.Equal(0, utils.Failed);
    }

    [Fact]
    public void AnMp3ThatIsNotAudio_IsReported_NeverSilentlySkipped()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Gold", 0, 60); var art = env.Artist("A");
        var bad = Path.Combine(env.Dir, "bad.mp3"); File.WriteAllText(bad, "this is not an mp3 at all");
        var s = env.Song(cat, art, "Broken", x => x.FilePath = bad);
        var r = new ChunkSyncService(env.Db).SyncSongs(env.T, new[] { s.Id }, env.Dir);
        Assert.Equal(1, r.Failed); Assert.Equal(0, r.Written);
        Assert.Contains(r.Problems, p => p.StartsWith("Broken"));
        Assert.Contains("could not be written", ChunkSyncService.Summarize(r));
        Assert.Equal("this is not an mp3 at all", File.ReadAllText(bad));   // and the file is left as it was
    }
}
