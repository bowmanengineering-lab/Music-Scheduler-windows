using System.Numerics;
using Whisper.net;
using Whisper.net.Ggml;

namespace MusicDirector.Core.Scanner;

/// <summary>Whisper-based first-vocal detection with mid/side vocal isolation, as in the web
/// app's intro_detector.py. Models (tiny, base, small) are downloaded once into the app's
/// data folder.</summary>
public sealed class IntroDetector : IDisposable
{
    public static readonly string[] AllowedModels = { "tiny", "base", "small" };
    public const int MaxSeconds = 60;

    private static readonly HashSet<string> Hallucinations = new()
    {
        "music", "thank you", "thanks", "you", "bye", "applause", "silence", "playing", "guitar", "drums", "solo", "instrumental", "hmm", "yeah",
    };

    private readonly string _modelDir;
    private WhisperFactory? _factory;
    private string? _loadedModel;
    private readonly object _lock = new();

    public IntroDetector(string modelDir)
    {
        _modelDir = modelDir;
        Directory.CreateDirectory(modelDir);
    }

    public static string DefaultModelDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusicDirector", "models");

    public string ModelPath(string modelSize) => Path.Combine(_modelDir, $"ggml-{modelSize}.bin");

    public bool IsModelDownloaded(string modelSize) => File.Exists(ModelPath(modelSize));

    /// <summary>Sizes of the published ggml models, to recognise an incomplete download.</summary>
    public static readonly IReadOnlyDictionary<string, long> ExpectedModelBytes = new Dictionary<string, long> { ["tiny"] = 77_691_713, ["base"] = 147_951_465, ["small"] = 487_601_967 };

    /// <summary>"missing" or "incomplete" when the model file cannot be used, else null.</summary>
    public string? ModelProblem(string modelSize)
    {
        var path = ModelPath(modelSize);
        if (!File.Exists(path)) return "missing";
        if (ExpectedModelBytes.TryGetValue(modelSize, out var expected) && new FileInfo(path).Length < expected * 0.98) return "incomplete";
        return null;
    }

    /// <summary>Download the ggml model from Hugging Face if it isn't present yet.</summary>
    public async Task EnsureModelAsync(string modelSize, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!AllowedModels.Contains(modelSize)) throw new ArgumentException($"Unsupported Whisper model: {modelSize}");
        var path = ModelPath(modelSize);
        if (File.Exists(path)) return;
        progress?.Report($"Downloading Whisper '{modelSize}' model…");
        var type = modelSize switch { "tiny" => GgmlType.Tiny, "base" => GgmlType.Base, _ => GgmlType.Small };
        var tmp = path + ".part";
        await using (var src = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(type, cancellationToken: ct))
        await using (var dst = File.Create(tmp))
            await src.CopyToAsync(dst, ct);
        File.Move(tmp, path, overwrite: true);
        progress?.Report("Model ready.");
    }

    private WhisperFactory Factory(string modelSize)
    {
        lock (_lock)
        {
            if (_factory is not null && _loadedModel == modelSize) return _factory;
            _factory?.Dispose();
            _factory = WhisperFactory.FromPath(ModelPath(modelSize));
            _loadedModel = modelSize;
            return _factory;
        }
    }

    public sealed record Result(double? IntroSeconds, string FirstWords, string? Error);

    /// <summary>Detect the first vocal. IntroSeconds null with no error means no vocal was found in
    /// the first maxSeconds: unknown, not an intro of 0.</summary>
    public async Task<Result> DetectAsync(string filePath, string modelSize = "small", int maxSeconds = MaxSeconds, CancellationToken ct = default, IProgress<double>? progress = null)
    {
        if (!AllowedModels.Contains(modelSize)) return new Result(null, "", $"Unsupported Whisper model: {modelSize}");
        if (!IsModelDownloaded(modelSize)) return new Result(null, "", $"Whisper model '{modelSize}' is not downloaded");
        DecodedAudio audio;
        try { audio = AudioDecoder.Decode(filePath, 0, maxSeconds); }
        catch (Exception e) { return new Result(null, "", e.Message); }
        if (audio.Length == 0) return new Result(null, "", "no audio frames");

        const int sr = 16000;
        float[] full;
        if (audio.Channels.Length >= 2)
        {
            var l = audio.Channels[0]; var r = audio.Channels[1];
            var mid = new float[l.Length]; var side = new float[l.Length];
            for (int i = 0; i < l.Length; i++) { mid[i] = (l[i] + r[i]) / 2f; side[i] = (l[i] - r[i]) / 2f; }
            var mid16 = AudioDecoder.Resample(mid, audio.SampleRate, sr);
            var side16 = AudioDecoder.Resample(side, audio.SampleRate, sr);
            int n = Math.Min(mid16.Length, side16.Length);
            Array.Resize(ref mid16, n); Array.Resize(ref side16, n);
            int nFft = 2048, hop = 512;
            var midMag = Stft.Magnitude(mid16, nFft, hop, out var midCx, keepComplex: true);
            var sideMag = Stft.Magnitude(side16, nFft, hop, out _);
            int frames = Math.Min(midMag.Length, sideMag.Length);
            var vocal = new Complex[frames][];
            for (int f = 0; f < frames; f++)
            {
                var frame = new Complex[nFft];
                for (int b = 0; b < nFft; b++)
                {
                    int bb = b <= nFft / 2 ? b : nFft - b;
                    double mag = Math.Max(midMag[f][bb] - sideMag[f][bb], 0.0);
                    var phase = midCx![f][b].Phase;
                    frame[b] = Complex.FromPolarCoordinates(mag, phase);
                }
                vocal[f] = frame;
            }
            full = Stft.Inverse(vocal, nFft, hop, n);
        }
        else full = AudioDecoder.Resample(audio.Channels[0], audio.SampleRate, sr);

        if (full.Length > maxSeconds * sr) Array.Resize(ref full, maxSeconds * sr);
        int chunkLen = 30 * sr;
        var offsets = new List<int>();
        for (int o = 0; o < Math.Max(1, full.Length - chunkLen + 1); o += 15 * sr) offsets.Add(o);
        if (offsets.Count == 0) offsets.Add(0);

        WhisperFactory factory;
        try { factory = Factory(modelSize); }
        catch (Exception e) { return new Result(null, "", "Whisper not available: " + e.Message); }

        double? bestTime = null;
        var bestWords = new List<string>();
        progress?.Report(0.05);   // the audio is decoded and prepared; the listening starts
        int chunkNo = 0;
        foreach (var offset in offsets)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(0.05 + 0.95 * chunkNo++ / offsets.Count);
            var chunk = new float[chunkLen];
            Array.Copy(full, offset, chunk, 0, Math.Min(chunkLen, full.Length - offset));
            var words = new List<(double Time, string Word)>();
            try
            {
                var chunkIndex = chunkNo - 1;
                var builder = factory.CreateBuilder().WithLanguage("en").WithTokenTimestamps().WithNoContext();
                if (progress is not null) builder = builder.WithProgressHandler(pct => progress.Report(0.05 + 0.95 * (chunkIndex + Math.Clamp(pct, 0, 100) / 100.0) / offsets.Count));   // a slow processor spends minutes inside one chunk
                await using var processor = builder.Build();
                await foreach (var seg in processor.ProcessAsync(chunk, ct))
                {
                    if (seg.NoSpeechProbability > 0.85) continue;
                    bool any = false;
                    if (seg.Tokens is not null)
                    {
                        foreach (var tok in seg.Tokens)
                        {
                            var w = (tok.Text ?? "").Trim();
                            if (w.Length == 0 || w.StartsWith('[') || w.StartsWith('<')) continue;
                            double t = tok.Start > 0 ? tok.Start / 100.0 : seg.Start.TotalSeconds;
                            words.Add((t + offset / (double)sr, w));
                            any = true;
                        }
                    }
                    if (!any)
                        foreach (var w in seg.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                            words.Add((seg.Start.TotalSeconds + offset / (double)sr, w.Trim()));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { continue; }

            for (int i = 0; i < words.Count; i++)
            {
                var w = words[i];
                if (Hallucinations.Contains(Normalize(w.Word))) continue;
                bool hasNeighbor = false;
                for (int j = i + 1; j < Math.Min(i + 5, words.Count); j++)
                    if (words[j].Time - w.Time < 3.0 && !Hallucinations.Contains(Normalize(words[j].Word))) { hasNeighbor = true; break; }
                if (hasNeighbor)
                {
                    if (bestTime is null || w.Time < bestTime) { bestTime = w.Time; bestWords = words.Skip(i).Take(5).Select(x => x.Word).ToList(); }
                    break;
                }
            }
            if (bestTime is not null) break;
        }
        if (bestTime is null || bestTime >= maxSeconds) return new Result(null, "", null);
        return new Result(Math.Round(bestTime.Value, 2), string.Join(" ", bestWords.Take(5)), null);
    }

    private static string Normalize(string w) => w.ToLowerInvariant().Trim('.', ',', '!', '?');

    public void Dispose()
    {
        lock (_lock) { _factory?.Dispose(); _factory = null; }
    }
}
