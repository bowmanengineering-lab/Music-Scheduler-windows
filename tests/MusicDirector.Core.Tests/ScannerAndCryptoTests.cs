using System.Text.Json.Nodes;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Security;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Tests;

public class ScannerAndCryptoTests
{
    private static string Fix(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public void Riff_parser_matches_python_on_fixture_files()
    {
        var expected = JsonNode.Parse(File.ReadAllText(Fix("riff.json")))!.AsArray();
        foreach (var exp in expected.OfType<JsonObject>())
        {
            var r = RiffParser.ParseFile(Fix(exp["file"]!.GetValue<string>()));
            Assert.Equal(exp["title"]!.GetValue<string>(), r.Title);
            Assert.Equal(exp["artist"]!.GetValue<string>(), r.Artist);
            Assert.Equal(exp["cut_id"]!.GetValue<string>(), r.CutId);
            Assert.Equal(exp["category_hint"]!.GetValue<string>(), r.CategoryHint);
            Assert.Equal(exp["intro_ms"]!.GetValue<int>(), r.IntroMs);
            Assert.Equal(exp["segue_ms"]!.GetValue<int>(), r.SegueMs);
            Assert.Equal(exp["duration_ms"]!.GetValue<int>(), r.DurationMs);
            Assert.Equal(exp["release_year"]!.GetValue<int>(), r.ReleaseYear);
            Assert.Equal(exp["out_cue"]!.GetValue<string>(), r.OutCue);
            Assert.Equal(exp["chunks_found"]!.AsArray().Select(x => x!.GetValue<string>()).ToList(), r.ChunksFound);
            Assert.Equal(exp["parse_errors"]!.AsArray().Select(x => x!.GetValue<string>()).ToList(), r.ParseErrors);
            Assert.Equal(exp["sample_rate"]!.GetValue<int>(), r.Fmt!.SampleRate);
        }
    }

    [Fact]
    public void Cart_intro_timer_write_reuses_intro_slot_and_round_trips()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "md-cart-" + Guid.NewGuid().ToString("N") + ".wav");
        File.Copy(Fix("cart_head.wav"), tmp);
        try
        {
            var before = RiffParser.ParseFile(tmp);
            Assert.Equal(12000, before.Cart!.IntroMs(44100));
            var (ok, detail) = RiffParser.WriteCartIntroMs(tmp, 2500);
            Assert.True(ok, detail);
            Assert.Equal("timer[0]", detail);           // the existing INTe slot, not a new one
            var after = RiffParser.ParseFile(tmp);
            Assert.Equal(2500, after.Cart!.IntroMs(44100));
            Assert.Equal(2500, after.IntroMs);           // short enough to be kept this time
            Assert.Equal(before.Cart.SegueMs(44100), after.Cart.SegueMs(44100));  // other timers untouched
            Assert.Equal(before.Title, after.Title);
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void Cart_write_adds_a_cart_chunk_to_a_wav_that_has_none()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "nocart-" + Guid.NewGuid().ToString("N") + ".wav");
        File.Copy(Fix("scot_tail.wav"), tmp);
        try
        {
            Assert.Null(RiffParser.FindCartChunk(tmp));
            var lenBefore = new FileInfo(tmp).Length;
            var (ok, detail) = RiffParser.WriteCartIntroMs(tmp, 5000, new RiffParser.CartSeed("A Title", "An Artist", "CUT42"));
            Assert.True(ok, detail);
            Assert.True(RiffParser.WriteCartSegueMs(tmp, 9000).Ok);
            var parsed = RiffParser.ParseFile(tmp);
            Assert.NotNull(parsed.Cart);
            Assert.Equal(5000, parsed.Cart!.IntroMs(parsed.Fmt!.SampleRate));
            Assert.Equal(9000, parsed.Cart!.SegueMs(parsed.Fmt!.SampleRate));
            // the file is still a well-formed RIFF whose declared size matches, the audio is where it was, and the new chunk carries the song's own fields
            var bytes = File.ReadAllBytes(tmp);
            Assert.Equal(lenBefore + 8 + 2048, bytes.Length);
            Assert.Equal((uint)(bytes.Length - 8), BitConverter.ToUInt32(bytes, 4));
            var (off, size) = RiffParser.FindCartChunk(tmp)!.Value;
            Assert.Equal(2048, size);
            Assert.Equal("0101", System.Text.Encoding.ASCII.GetString(bytes, (int)off, 4));
            Assert.Equal("A Title", System.Text.Encoding.ASCII.GetString(bytes, (int)off + 4, 7));
            Assert.Equal("An Artist", System.Text.Encoding.ASCII.GetString(bytes, (int)off + 68, 9));
            Assert.Equal("CUT42", System.Text.Encoding.ASCII.GetString(bytes, (int)off + 132, 5));
            using (var r = new NAudio.Wave.WaveFileReader(tmp)) Assert.True(r.TotalTime > TimeSpan.Zero);
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void Intro_and_EOM_go_into_both_the_CART_chunk_and_the_SCOT_chunk_the_way_CartTool_writes_CART()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "both-" + Guid.NewGuid().ToString("N") + ".wav");
        File.Copy(Fix("scot_tail.wav"), tmp);
        try
        {
            Assert.True(RiffParser.WriteCartIntroMs(tmp, 1000).Ok);
            Assert.True(RiffParser.WriteCartSegueMs(tmp, 2000).Ok);
            var parsed = RiffParser.ParseFile(tmp);
            Assert.Equal(1000, parsed.Cart!.IntroMs(parsed.Fmt!.SampleRate));
            Assert.Equal(2000, parsed.Cart!.SegueMs(parsed.Fmt!.SampleRate));
            Assert.Equal(1000, parsed.Scot!.IntroMs);      // the reader prefers SCOT, so it has to hold the value too
            Assert.Equal(2000, parsed.Scot!.SegueMs);
            Assert.Equal(1000, parsed.IntroMs); Assert.Equal(2000, parsed.SegueMs);
            // a value already in either chunk is never replaced by an "only if empty" write
            Assert.Equal(RiffParser.TimerAlreadySet, RiffParser.WriteCartSegueMs(tmp, 1500, onlyIfEmpty: true).Detail);
            Assert.Equal(2000, RiffParser.ParseFile(tmp).Scot!.SegueMs);
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void A_new_intro_timer_is_INT_with_a_trailing_space_and_both_INTe_and_bare_INT_are_kept_in_step()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "intcode-" + Guid.NewGuid().ToString("N") + ".wav");
        File.Copy(Fix("scot_tail.wav"), tmp);
        try
        {
            Assert.True(RiffParser.WriteCartIntroMs(tmp, 3000).Ok);
            var (off, _) = RiffParser.FindCartChunk(tmp)!.Value;
            var bytes = File.ReadAllBytes(tmp);
            Assert.Equal("INT ", System.Text.Encoding.ASCII.GetString(bytes, (int)off + 684, 4));   // a new intro is "INT " like CartTool always wrote
            // now give the chunk an INTe slot as well: one write must update both so readers of either agree
            var sr = RiffParser.ReadSampleRate(tmp)!.Value;
            System.Text.Encoding.ASCII.GetBytes("INTe").CopyTo(bytes, (int)off + 684 + 8);
            File.WriteAllBytes(tmp, bytes);
            Assert.True(RiffParser.WriteCartIntroMs(tmp, 4000).Ok);
            bytes = File.ReadAllBytes(tmp);
            Assert.Equal((uint)Math.Round(4.0 * sr), BitConverter.ToUInt32(bytes, (int)off + 684 + 4));
            Assert.Equal((uint)Math.Round(4.0 * sr), BitConverter.ToUInt32(bytes, (int)off + 684 + 8 + 4));
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void Cart_write_adds_no_chunk_to_a_wav_whose_chunks_do_not_end_at_the_end_of_the_file_but_still_fills_its_SCOT_chunk()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "odd-" + Guid.NewGuid().ToString("N") + ".wav");
        File.Copy(Fix("scot_tail.wav"), tmp);
        File.AppendAllText(tmp, "xx");   // bytes after the end of the RIFF
        try
        {
            var len = new FileInfo(tmp).Length;
            Assert.False(RiffParser.AppendCartChunk(tmp, null).Ok);
            var (ok, detail) = RiffParser.WriteCartIntroMs(tmp, 5000);
            Assert.True(ok, detail); Assert.StartsWith("SCOT only", detail);   // no CART chunk could be added, the SCOT chunk took the value
            Assert.Null(RiffParser.FindCartChunk(tmp));
            Assert.Equal(len, new FileInfo(tmp).Length);
            Assert.Equal(5000, RiffParser.ScotTimerMs(tmp, "INT"));
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void Fernet_decrypts_python_token_and_round_trips()
    {
        var fx = JsonNode.Parse(File.ReadAllText(Fix("fernet.json")))!.AsObject();
        var f = new Fernet(fx["key"]!.GetValue<string>());
        Assert.Equal(fx["plaintext"]!.GetValue<string>(), f.Decrypt(fx["token"]!.GetValue<string>()));
        var tok = f.Encrypt("hello world");
        Assert.Equal("hello world", f.Decrypt(tok));
        Assert.Null(new Fernet(Fernet.GenerateKey()).Decrypt(tok));   // wrong key
        Assert.Null(f.Decrypt("not-a-token"));
    }

    [Fact]
    public void Secret_store_creates_key_file_next_to_db()
    {
        var dir = Path.Combine(Path.GetTempPath(), "md-secret-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new SecretStore(Path.Combine(dir, "musicdirector.db"));
        var enc = store.Encrypt("sk-ant-abc");
        Assert.True(File.Exists(Path.Combine(dir, ".secret_key")));
        Assert.Equal("sk-ant-abc", new SecretStore(Path.Combine(dir, "musicdirector.db")).Decrypt(enc));
        Assert.Equal("sk-ant-abc****", SecretStore.Mask("sk-ant-abcdef"));
        Directory.Delete(dir, true);
    }

    [Theory]
    [InlineData("BPM: 128", "", 128)]
    [InlineData(@"C:\Music\70 Hits\x.wav 132.4 BPM", @"C:\Music\70 Hits\x.wav", 132)]
    [InlineData(@"\70 Hits\song.wav", @"\70 Hits\song.wav", null)]
    [InlineData("Tempo 95", "", 95)]
    public void Abyssmedia_output_parsing(string output, string path, int? expected)
    {
        Assert.Equal(expected, BpmDetector.ParseAbyssmediaOutput(output, path));
    }

    [Fact]
    public void Key_from_chroma_prefers_the_matching_profile()
    {
        // A pure C major triad: C, E, G
        var chroma = new double[12];
        chroma[0] = 1; chroma[4] = 0.8; chroma[7] = 0.9;
        Assert.Equal("C", KeyDetector.KeyFromChroma(chroma));
        var am = new double[12];
        am[9] = 1; am[0] = 0.8; am[4] = 0.9;
        Assert.Equal("Am", KeyDetector.KeyFromChroma(am));
        Assert.Null(KeyDetector.KeyFromChroma(new double[12]));
    }

    [Fact]
    public void Bpm_estimate_finds_a_click_track_tempo()
    {
        int sr = 22050; double bpm = 120;
        var samples = new float[sr * 20];
        int period = (int)(sr * 60 / bpm);
        for (int i = 0; i < samples.Length; i += period)
            for (int k = 0; k < 200 && i + k < samples.Length; k++) samples[i + k] = (float)(Math.Sin(2 * Math.PI * 1000 * k / sr) * Math.Exp(-k / 40.0));
        var est = BpmDetector.Estimate(samples, sr);
        Assert.NotNull(est);
        Assert.InRange(est!.Value, 118, 122);
    }

    [Fact]
    public void Import_naming_rules()
    {
        var (auto, cut) = ImportService.ApplyNamingRules("SP1179.WAV", @"D:\Audio\Fox\303\SP1179.WAV", "", "");
        Assert.Equal("303", auto);
        Assert.Equal("DA1179", cut);
        (auto, cut) = ImportService.ApplyNamingRules("Spice Girls.wav", @"D:\Audio\Pop\Spice Girls.wav", "POP", "");
        Assert.Equal("Pop", auto);   // the 3-character folder wins over the CART hint
        (auto, _) = ImportService.ApplyNamingRules("Spice Girls.wav", @"D:\Audio\Oldies\Spice Girls.wav", "POP", "");
        Assert.Equal("POP", auto);
        Assert.Equal("", cut);
        (_, cut) = ImportService.ApplyNamingRules("SP0900.wav", "", "", "DA0900");
        Assert.Equal("DA0900", cut);
        (_, cut) = ImportService.ApplyNamingRules("SP0900.wav", "", "", "3009");
        Assert.Equal("DA3009", cut);
    }

    [Fact]
    public void Path_helpers()
    {
        Assert.Equal("sp0900.wav", AudioPaths.Basename(@"D:\Audio\Fox\303\sp0900.wav"));
        Assert.Equal("d:/audio/fox/303/sp0900.wav", AudioPaths.NormalizePathKey(@"D:\Audio\Fox\303\SP0900.wav "));
        Assert.True(AudioPaths.IsUnderFolder(@"D:\Music\a.wav", @"D:\Music"));
        Assert.False(AudioPaths.IsUnderFolder(@"D:\Music2\a.wav", @"D:\Music"));
        Assert.Equal(@"E:\New\sub\a.wav", AudioPaths.RelocatePath(@"D:\Music\sub\a.wav", @"D:\Music", @"E:\New"));
    }
}
