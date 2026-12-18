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
    public void Cart_write_refuses_file_without_cart_chunk()
    {
        var (ok, detail) = RiffParser.WriteCartIntroMs(Fix("scot_tail.wav"), 5000);
        Assert.False(ok);
        Assert.Equal("no CART chunk", detail);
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
