using System.Numerics;
using MathNet.Numerics.IntegralTransforms;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MusicDirector.Core.Scanner;

/// <summary>Decoded PCM: one float array per channel at the file's own sample rate.</summary>
public sealed class DecodedAudio
{
    public int SampleRate { get; init; }
    public float[][] Channels { get; init; } = Array.Empty<float[]>();
    public int Length => Channels.Length == 0 ? 0 : Channels[0].Length;

    public float[] Mono()
    {
        if (Channels.Length == 1) return Channels[0];
        var n = Length;
        var mono = new float[n];
        for (int i = 0; i < n; i++)
        {
            float s = 0;
            for (int c = 0; c < Channels.Length; c++) s += Channels[c][i];
            mono[i] = s / Channels.Length;
        }
        return mono;
    }
}

public static class AudioDecoder
{
    /// <summary>Decode up to durationSeconds (starting at offsetSeconds) of any file NAudio can open.</summary>
    public static DecodedAudio Decode(string path, double offsetSeconds = 0, double durationSeconds = 60)
    {
        using WaveStream reader = OpenReader(path);
        var sp = reader.ToSampleProvider();
        int sr = sp.WaveFormat.SampleRate;
        int ch = sp.WaveFormat.Channels;
        if (offsetSeconds > 0)
        {
            var skip = TimeSpan.FromSeconds(offsetSeconds);
            if (reader.TotalTime > skip) reader.CurrentTime = skip; else return new DecodedAudio { SampleRate = sr, Channels = Enumerable.Range(0, ch).Select(_ => Array.Empty<float>()).ToArray() };
        }
        long frames = (long)(durationSeconds * sr);
        if (frames <= 0 || frames > int.MaxValue / Math.Max(ch, 1)) frames = int.MaxValue / Math.Max(ch, 1);
        var buf = new float[frames * ch];
        int total = 0;
        while (total < buf.Length)
        {
            int n = sp.Read(buf, total, buf.Length - total);
            if (n <= 0) break;
            total += n;
        }
        int frameCount = total / ch;
        var channels = new float[ch][];
        for (int c = 0; c < ch; c++) channels[c] = new float[frameCount];
        for (int i = 0; i < frameCount; i++)
            for (int c = 0; c < ch; c++) channels[c][i] = buf[i * ch + c];
        return new DecodedAudio { SampleRate = sr, Channels = channels };
    }

    public static WaveStream OpenReader(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".wav")
        {
            try { return new WaveFileReader(path); }
            catch (FormatException) { /* odd header: let MediaFoundation try */ }
        }
        // MP3: the same reader the player uses, so length, waveform and markers agree with what is heard
        if (ext == ".mp3" && OperatingSystem.IsWindows())
        {
            try { return new Mp3FileReader(path); }
            catch (Exception) { /* odd stream: let MediaFoundation try */ }
        }
        if (OperatingSystem.IsWindows()) return new MediaFoundationReader(path);
        return new AudioFileReader(path);
    }

    public static TimeSpan? Duration(string path)
    {
        try { using var r = OpenReader(path); return r.TotalTime; }
        catch { return null; }
    }

    /// <summary>Resample a mono signal with a windowed-sinc polyphase filter via NAudio.</summary>
    public static float[] Resample(float[] mono, int fromRate, int toRate)
    {
        if (fromRate == toRate || mono.Length == 0) return mono;
        var src = new RawSampleProvider(mono, fromRate);
        var rs = new WdlResamplingSampleProvider(src, toRate);
        var outLen = (int)Math.Ceiling(mono.Length * (double)toRate / fromRate) + 64;
        var buf = new float[outLen];
        int total = 0;
        while (total < buf.Length)
        {
            int n = rs.Read(buf, total, buf.Length - total);
            if (n <= 0) break;
            total += n;
        }
        Array.Resize(ref buf, total);
        return buf;
    }

    private sealed class RawSampleProvider : ISampleProvider
    {
        private readonly float[] _data;
        private int _pos;
        public WaveFormat WaveFormat { get; }
        public RawSampleProvider(float[] data, int rate) { _data = data; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1); }
        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count, _data.Length - _pos);
            if (n <= 0) return 0;
            Array.Copy(_data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
    }
}

/// <summary>Short-time Fourier transform (Hann window, zero-padded frames).</summary>
public static class Stft
{
    public static double[] Hann(int n)
    {
        var w = new double[n];
        for (int i = 0; i < n; i++) w[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n);
        return w;
    }

    /// <summary>Magnitude spectrogram [frame][bin] with bins = nFft/2 + 1, frames centred (reflect padded) like librosa.</summary>
    public static float[][] Magnitude(float[] x, int nFft, int hop, out Complex[][]? complex, bool keepComplex = false)
    {
        var window = Hann(nFft);
        int half = nFft / 2;
        // Reflect-pad by nFft/2 on both sides
        var padded = new float[x.Length + nFft];
        for (int i = 0; i < x.Length; i++) padded[half + i] = x[i];
        for (int i = 0; i < half && i < x.Length; i++) { padded[half - 1 - i] = x[Math.Min(i + 1, x.Length - 1)]; padded[half + x.Length + i] = x[Math.Max(x.Length - 2 - i, 0)]; }
        int frames = 1 + (padded.Length - nFft) / hop;
        var mags = new float[frames][];
        complex = keepComplex ? new Complex[frames][] : null;
        var buf = new Complex[nFft];
        for (int f = 0; f < frames; f++)
        {
            int start = f * hop;
            for (int i = 0; i < nFft; i++) buf[i] = new Complex(padded[start + i] * window[i], 0);
            Fourier.Forward(buf, FourierOptions.NoScaling);
            var m = new float[half + 1];
            for (int i = 0; i <= half; i++) m[i] = (float)buf[i].Magnitude;
            mags[f] = m;
            if (keepComplex) complex![f] = (Complex[])buf.Clone();
        }
        return mags;
    }

    /// <summary>Inverse STFT (overlap-add) for frames produced with Magnitude(keepComplex: true).</summary>
    public static float[] Inverse(Complex[][] frames, int nFft, int hop, int length)
    {
        var window = Hann(nFft);
        int half = nFft / 2;
        var outBuf = new double[(frames.Length - 1) * hop + nFft];
        var norm = new double[outBuf.Length];
        var buf = new Complex[nFft];
        for (int f = 0; f < frames.Length; f++)
        {
            Array.Copy(frames[f], buf, nFft);
            Fourier.Inverse(buf, FourierOptions.NoScaling);
            int start = f * hop;
            for (int i = 0; i < nFft; i++)
            {
                outBuf[start + i] += buf[i].Real / nFft * window[i];
                norm[start + i] += window[i] * window[i];
            }
        }
        var result = new float[length];
        for (int i = 0; i < length; i++)
        {
            int j = i + half;
            if (j < outBuf.Length) result[i] = (float)(norm[j] > 1e-8 ? outBuf[j] / norm[j] : outBuf[j]);
        }
        return result;
    }
}

/// <summary>Tempo estimation from an onset-strength envelope (spectral flux) and its
/// autocorrelation, with a log-normal prior around 120 BPM, as librosa's beat tracker does.</summary>
public static class BpmDetector
{
    public const int BpmMin = 40, BpmMax = 240;

    /// <summary>BPM of the first durationSeconds of the file (after offsetSeconds), or null.</summary>
    public static int? Detect(string path, double offsetSeconds = 0, double durationSeconds = 60)
    {
        try
        {
            var audio = AudioDecoder.Decode(path, offsetSeconds, durationSeconds);
            if (audio.Length < 2048) return null;
            var bpm = Estimate(audio.Mono(), audio.SampleRate);
            return bpm is >= BpmMin and <= BpmMax ? bpm : null;
        }
        catch { return null; }
    }

    public static int? Estimate(float[] mono, int sampleRate)
    {
        // Work at ~22 kHz to keep the STFT cheap
        if (sampleRate > 24000) { mono = AudioDecoder.Resample(mono, sampleRate, 22050); sampleRate = 22050; }
        int nFft = 2048, hop = 512;
        var mags = Stft.Magnitude(mono, nFft, hop, out _);
        if (mags.Length < 16) return null;
        // Log-power mel-ish onset strength: positive spectral flux summed over bins
        var onset = new double[mags.Length];
        var prev = new double[mags[0].Length];
        for (int f = 0; f < mags.Length; f++)
        {
            double sum = 0;
            for (int b = 1; b < mags[f].Length; b++)
            {
                double cur = Math.Log(1 + 1000 * mags[f][b]);
                double d = cur - prev[b];
                if (d > 0) sum += d;
                prev[b] = cur;
            }
            onset[f] = sum;
        }
        // Remove the local mean so sustained energy doesn't dominate
        double mean = onset.Average();
        for (int i = 0; i < onset.Length; i++) onset[i] -= mean;
        double fps = sampleRate / (double)hop;
        int minLag = (int)Math.Floor(60.0 * fps / BpmMax);
        int maxLag = (int)Math.Ceiling(60.0 * fps / BpmMin);
        maxLag = Math.Min(maxLag, onset.Length - 1);
        if (minLag < 1 || maxLag <= minLag) return null;
        double bestScore = double.NegativeInfinity; int bestLag = -1;
        for (int lag = minLag; lag <= maxLag; lag++)
        {
            double acf = 0;
            for (int i = lag; i < onset.Length; i++) acf += onset[i] * onset[i - lag];
            acf /= (onset.Length - lag);
            double bpm = 60.0 * fps / lag;
            // log-normal prior centred on 120 BPM, one octave standard deviation (librosa default)
            double prior = Math.Exp(-0.5 * Math.Pow(Math.Log2(bpm / 120.0) / 1.0, 2));
            double score = acf * prior;
            if (score > bestScore) { bestScore = score; bestLag = lag; }
        }
        if (bestLag < 0 || bestScore <= 0) return null;
        // Parabolic interpolation around the peak for a finer lag
        double refined = bestLag;
        if (bestLag > minLag && bestLag < maxLag)
        {
            double Acf(int lag) { double a = 0; for (int i = lag; i < onset.Length; i++) a += onset[i] * onset[i - lag]; return a / (onset.Length - lag); }
            double ym = Acf(bestLag - 1), y0 = Acf(bestLag), yp = Acf(bestLag + 1);
            double denom = ym - 2 * y0 + yp;
            if (Math.Abs(denom) > 1e-12) refined = bestLag + 0.5 * (ym - yp) / denom;
        }
        return (int)Math.Round(60.0 * fps / refined);
    }

    public static string TempoLabel(int bpm) => bpm <= 80 ? "slow" : bpm <= 120 ? "medium" : "fast";

    /// <summary>Pull the BPM out of the Abyssmedia BPM tool's console output. The echoed path is
    /// removed first so a folder like "\70 Hits\" never reads as the tempo.</summary>
    public static int? ParseAbyssmediaOutput(string output, string audioPath = "")
    {
        var text = output ?? "";
        foreach (var p in new[] { audioPath ?? "", AudioPaths.Basename(audioPath) }.Distinct().OrderByDescending(x => x.Length))
            if (p.Length > 0) text = text.Replace(p, " ");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\S*[\\/]\S*", " ");
        int? Ok(string v)
        {
            if (!double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) return null;
            return d is >= 30 and <= 300 ? (int)Math.Round(d) : null;
        }
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"\bBPM\b\s*[:=]?\s*([0-9]{2,3}(?:\.[0-9]+)?)|([0-9]{2,3}(?:\.[0-9]+)?)\s*BPM\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            var bpm = Ok(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
            if (bpm is not null) return bpm;
        }
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"(?<![\w.])([0-9]{2,3}(?:\.[0-9]+)?)(?![\w.])"))
        {
            var bpm = Ok(m.Groups[1].Value);
            if (bpm is not null) return bpm;
        }
        return null;
    }

    /// <summary>Run the Abyssmedia console BPM tool on one file (30 s timeout, no window).</summary>
    public static int? DetectAbyssmedia(string exePath, string audioPath)
    {
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath) || string.IsNullOrEmpty(audioPath) || !File.Exists(audioPath)) return null;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exePath)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            };
            psi.ArgumentList.Add(audioPath);
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return null;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30_000)) { try { p.Kill(true); } catch { } return null; }
            return ParseAbyssmediaOutput((stdout.Result + stderr.Result).Trim(), audioPath);
        }
        catch { return null; }
    }
}

/// <summary>Musical key from a chroma vector with Krumhansl-Schmuckler profiles.</summary>
public static class KeyDetector
{
    private static readonly double[] Major = { 6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88 };
    private static readonly double[] Minor = { 6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17 };
    private static readonly string[] MajorNames = { "C", "Db", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B" };
    private static readonly string[] MinorNames = { "Cm", "C#m", "Dm", "Ebm", "Em", "Fm", "F#m", "Gm", "Abm", "Am", "Bbm", "Bm" };

    public static string? KeyFromChroma(double[] chromaMean)
    {
        if (chromaMean.Length != 12 || chromaMean.Any(v => !double.IsFinite(v))) return null;
        double mean = chromaMean.Average();
        double std = Math.Sqrt(chromaMean.Select(v => (v - mean) * (v - mean)).Average());
        if (std < 1e-9) return null;
        var cDev = chromaMean.Select(v => v - mean).ToArray();
        string? bestKey = null; double bestCorr = -2;
        for (int i = 0; i < 12; i++)
        {
            foreach (var (profile, names) in new[] { (Roll(Major, i), MajorNames), (Roll(Minor, i), MinorNames) })
            {
                double pm = profile.Average();
                double pstd = Math.Sqrt(profile.Select(v => (v - pm) * (v - pm)).Average());
                double dot = 0;
                for (int k = 0; k < 12; k++) dot += cDev[k] * (profile[k] - pm);
                double corr = dot / (std * pstd * 12);
                if (corr > bestCorr) { bestCorr = corr; bestKey = names[i]; }
            }
        }
        return bestKey;
    }

    private static double[] Roll(double[] a, int shift)
    {
        var r = new double[a.Length];
        for (int i = 0; i < a.Length; i++) r[(i + shift) % a.Length] = a[i];
        return r;
    }

    /// <summary>12-bin mean chroma (index 0 = C) from the STFT magnitude spectrum.</summary>
    public static double[] Chroma(float[] mono, int sampleRate)
    {
        if (sampleRate > 24000) { mono = AudioDecoder.Resample(mono, sampleRate, 22050); sampleRate = 22050; }
        int nFft = 4096, hop = 1024;
        var mags = Stft.Magnitude(mono, nFft, hop, out _);
        var chroma = new double[12];
        if (mags.Length == 0) return chroma;
        int bins = mags[0].Length;
        var binClass = new int[bins];
        for (int b = 0; b < bins; b++)
        {
            double f = b * sampleRate / (double)nFft;
            if (f < 55 || f > 4200) { binClass[b] = -1; continue; }
            double midi = 69 + 12 * Math.Log2(f / 440.0);
            binClass[b] = ((int)Math.Round(midi) % 12 + 12) % 12;
        }
        foreach (var frame in mags)
        {
            for (int b = 0; b < bins; b++)
            {
                if (binClass[b] < 0) continue;
                chroma[binClass[b]] += frame[b] * frame[b];
            }
        }
        for (int i = 0; i < 12; i++) chroma[i] /= mags.Length;
        return chroma;
    }

    public static string? DetectFromAudio(float[] mono, int sampleRate)
    {
        try { return KeyFromChroma(Chroma(mono, sampleRate)); }
        catch { return null; }
    }

    public static string? Detect(string path, double durationSeconds = 60)
    {
        try
        {
            var audio = AudioDecoder.Decode(path, 0, durationSeconds);
            if (audio.Length < 4096) return null;
            return DetectFromAudio(audio.Mono(), audio.SampleRate);
        }
        catch { return null; }
    }
}
