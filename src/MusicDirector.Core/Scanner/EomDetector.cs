namespace MusicDirector.Core.Scanner;

/// <summary>Finds a song's EOM (end of message): the last point where the audio is still louder than a chosen level.
/// What follows is fade tail, room noise or silence, so the next event can start there. Works for WAV and MP3.</summary>
public static class EomDetector
{
    public const double DefaultLevelDb = -11;
    public const double MinLevelDb = -90, MaxLevelDb = -6;
    /// <summary>Only the end of the file is examined: a song never has more than this much quiet tail.</summary>
    public const double TailSeconds = 30;
    private const int WindowMs = 50;

    public static double ClampLevel(double db) => double.IsNaN(db) ? DefaultLevelDb : Math.Clamp(db, MinLevelDb, MaxLevelDb);

    /// <summary>EOM in milliseconds from the start of the file, or null when nothing in the last 30 seconds is louder than
    /// the level (silent file, or a very long quiet tail) or the file cannot be read.</summary>
    public static int? DetectMs(string path, double levelDb)
    {
        try
        {
            levelDb = ClampLevel(levelDb);
            var total = AudioDecoder.Duration(path);
            if (total is null || total.Value.TotalSeconds < 0.5) return null;
            double offset = Math.Max(0, total.Value.TotalSeconds - TailSeconds);
            var audio = AudioDecoder.Decode(path, offset, TailSeconds + 1);
            return FromSamples(audio, offset, levelDb, (int)Math.Round(total.Value.TotalMilliseconds));
        }
        catch { return null; }
    }

    /// <summary>The decision itself, on decoded audio that starts offsetSeconds into the file.</summary>
    public static int? FromSamples(DecodedAudio audio, double offsetSeconds, double levelDb, int durationMs)
    {
        int len = audio.Length;
        if (len == 0 || audio.Channels.Length == 0) return null;
        int win = Math.Max(1, audio.SampleRate * WindowMs / 1000);
        double threshold = Math.Pow(10, levelDb / 10.0);   // mean square, so no square root per window
        int windows = len / win;
        for (int w = windows - 1; w >= 0; w--)
        {
            double sum = 0;
            int from = w * win;
            for (int c = 0; c < audio.Channels.Length; c++)
            {
                var ch = audio.Channels[c];
                for (int i = from; i < from + win; i++) sum += (double)ch[i] * ch[i];
            }
            double meanSquare = sum / (win * audio.Channels.Length);
            if (meanSquare >= threshold)
            {
                long ms = (long)Math.Round(offsetSeconds * 1000) + (long)(w + 1) * WindowMs;
                if (durationMs > 0 && ms > durationMs) ms = durationMs;
                return (int)ms;
            }
        }
        return null;
    }
}
