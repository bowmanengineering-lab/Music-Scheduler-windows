using System.Collections.Concurrent;
using MusicDirector.Core.Scanner;
using NAudio.Wave;

namespace MusicDirector.App.Controls;

/// <summary>Min/max peaks per time bucket (100 per second, like CartTool), computed once per file.</summary>
public sealed class WaveformPeaks
{
    public const int PerSecond = 100;
    public float[] Max { get; }
    public float[] Min { get; }
    public double DurationSeconds { get; }
    public int SampleRate { get; }

    private WaveformPeaks(float[] max, float[] min, double duration, int sampleRate) { Max = max; Min = min; DurationSeconds = duration; SampleRate = sampleRate; }

    private static readonly ConcurrentDictionary<string, WaveformPeaks> Cache = new();

    private static string Key(string path)
    {
        var fi = new FileInfo(path);
        return $"{fi.FullName.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
    }

    public static Task<WaveformPeaks> LoadAsync(string path, CancellationToken ct = default) => Task.Run(() =>
    {
        var key = Key(path);
        if (Cache.TryGetValue(key, out var hit)) return hit;
        var peaks = Compute(path, ct);
        Cache[key] = peaks;
        return peaks;
    }, ct);

    private static WaveformPeaks Compute(string path, CancellationToken ct)
    {
        using var reader = AudioDecoder.OpenReader(path);
        var sp = reader.ToSampleProvider();
        int sr = sp.WaveFormat.SampleRate, ch = sp.WaveFormat.Channels;
        int framesPerBucket = Math.Max(1, sr / PerSecond);
        var max = new List<float>(); var min = new List<float>();
        var buf = new float[framesPerBucket * ch * 64];
        float bMax = -1, bMin = 1; int inBucket = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n = sp.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            for (int i = 0; i + ch <= n; i += ch)
            {
                float v = 0;
                for (int c = 0; c < ch; c++) v += buf[i + c];
                v /= ch;
                if (v > bMax) bMax = v; if (v < bMin) bMin = v;
                if (++inBucket == framesPerBucket) { max.Add(bMax); min.Add(bMin); bMax = -1; bMin = 1; inBucket = 0; }
            }
        }
        if (inBucket > 0) { max.Add(bMax); min.Add(bMin); }
        var duration = reader.TotalTime.TotalSeconds > 0 ? reader.TotalTime.TotalSeconds : max.Count / (double)PerSecond;
        return new WaveformPeaks(max.ToArray(), min.ToArray(), duration, sr);
    }
}
