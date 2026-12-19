using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace MusicDirector.Core.Scanner;

/// <summary>RIFF/WAV metadata parser for broadcast audio: CART chunk (AES46-2002) and SCOT
/// chunk (Scott Studios). Reads the first 64 KB, then the tail if CART/SCOT were not found
/// (WideOrbit, NexGen and others write them after the audio data).</summary>
public static class RiffParser
{
    public const int HeadBytes = 65_536;
    public const int TailBytes = 65_536;

    public sealed record CartTimer(string Usage, uint ValueSamples)
    {
        public bool IsSet => ValueSamples != 0xFFFFFFFF;
    }

    public sealed class CartChunk
    {
        public string Version = "", Title = "", Artist = "", CutId = "", ClientId = "", Category = "", Classification = "", OutCue = "",
            StartDate = "", EndDate = "", ProducerAppId = "", UserDef = "", Url = "", TagText = "";
        public int LevelReference;
        public List<CartTimer> Timers = new();

        private int? TimerMs(string prefix, string preferred, int sampleRate)
        {
            if (sampleRate <= 0) return null;
            var ranked = new List<(int Rank, int Pos, CartTimer T)>();
            for (int pos = 0; pos < Timers.Count; pos++)
            {
                var t = Timers[pos];
                if (!t.IsSet || !t.Usage.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var suffix = t.Usage[prefix.Length..].Trim('\0', ' ');
                int rank;
                if (suffix == preferred) rank = 0;
                else if (suffix.Length == 0) rank = 1;
                else if (suffix.All(char.IsAsciiDigit)) rank = 2 + int.Parse(suffix);
                else continue;
                ranked.Add((rank, pos, t));
            }
            if (ranked.Count == 0) return null;
            var best = ranked.OrderBy(x => x.Rank).ThenBy(x => x.Pos).First().T;
            return (int)(best.ValueSamples / (double)sampleRate * 1000);
        }

        /// <summary>INTe = end of intro (talk-up length); INTs is the intro start and never used.</summary>
        public int? IntroMs(int sampleRate) => TimerMs("INT", "e", sampleRate);
        /// <summary>SEGs = segue start; SEGe is ignored.</summary>
        public int? SegueMs(int sampleRate) => TimerMs("SEG", "s", sampleRate);
    }

    public sealed class ScotChunk
    {
        public string CutId = "", Title = "", Artist = "", Year = "", Asclen = "";
        public int AsclenMs, StartSeconds, StartHundredths, EndSeconds, EndHundredths, EomStrt, EomLen, IntroSeconds;
        public int IntroMs => IntroSeconds * 1000;
        public int DurationMs => EndSeconds > 0 ? EndSeconds * 1000 + EndHundredths * 10 : 0;
        public int SegueMs => EomStrt > 0 ? EomStrt * 100 : AsclenMs;
    }

    public sealed class FmtChunk
    {
        public int AudioFormat = 1, NumChannels = 2, SampleRate = 44100, ByteRate, BlockAlign, BitsPerSample = 16;
    }

    public sealed class ParsedAudioFile
    {
        public string FileName = "";
        public long FileSize;
        public FmtChunk? Fmt;
        public int DurationMs;
        public CartChunk? Cart;
        public ScotChunk? Scot;
        public string Title = "", Artist = "", CutId = "", CategoryHint = "", OutCue = "";
        public int IntroMs, SegueMs, ReleaseYear;
        public List<string> ParseErrors = new();
        public List<string> ChunksFound = new();
    }

    private static readonly Encoding Cp1252 = Cp1252Enc();
    private static Encoding Cp1252Enc()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); return Encoding.GetEncoding(1252); }
        catch { return Encoding.Latin1; }
    }

    /// <summary>Decode a fixed-width text field: cut at the first NUL, then UTF-8, then CP1252, then Latin-1.</summary>
    public static string Decode(ReadOnlySpan<byte> raw)
    {
        int nul = raw.IndexOf((byte)0);
        bool full = nul < 0;
        if (!full) raw = raw[..nul];
        var strict = new UTF8Encoding(false, true);
        try { return strict.GetString(raw).Trim(); }
        catch (DecoderFallbackException)
        {
            if (full)
            {
                // A UTF-8 character cut in half by the field width: drop the tail, if the rest really is multi-byte UTF-8
                for (int cut = 1; cut <= 3 && cut < raw.Length; cut++)
                {
                    try
                    {
                        var text = strict.GetString(raw[..^cut]);
                        if (text.Any(ch => ch > 127)) return text.Trim();
                        break;
                    }
                    catch (DecoderFallbackException) { }
                }
            }
        }
        try { return Cp1252.GetString(raw).Trim(); }
        catch { return Encoding.Latin1.GetString(raw).Trim(); }
    }

    private static readonly HashSet<string> KnownIds = new()
    {
        "fmt ", "data", "cart", "scot", "list", "bext", "junk", "fact", "cue ", "id3 ", "plst", "smpl", "inst", "ds64", "levl", "umid", "axml", "ixml", "pad ", "fllr", "afsp", "mext",
    };

    private static bool IsPrintableId(ReadOnlySpan<byte> raw) => raw.Length == 4 && raw.ToArray().All(b => b >= 0x20 && b <= 0x7E);
    private static string ChunkId(ReadOnlySpan<byte> raw) => Encoding.Latin1.GetString(raw).ToLowerInvariant();

    private static readonly Regex AsclenMss = new(@"^\s*([0-9]{1,2}):([0-9]{2})$", RegexOptions.Compiled);
    private static readonly Regex AsclenHmmss = new(@"^[0-9]{5}$", RegexOptions.Compiled);

    private static int ScotShort(ReadOnlySpan<byte> data, int off, int lo = 0, int hi = 0x7FFF)
    {
        if (data.Length < off + 2) return 0;
        var raw = data.Slice(off, 2);
        if (raw[0] == (byte)' ' && raw[1] == (byte)' ') return 0;
        int v = BinaryPrimitives.ReadInt16LittleEndian(raw);
        return v >= lo && v <= hi ? v : 0;
    }

    public static FmtChunk ParseFmt(ReadOnlySpan<byte> data)
    {
        var fmt = new FmtChunk();
        if (data.Length < 16) return fmt;
        fmt.AudioFormat = BinaryPrimitives.ReadUInt16LittleEndian(data[0..]);
        fmt.NumChannels = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        fmt.SampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        fmt.ByteRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        fmt.BlockAlign = BinaryPrimitives.ReadUInt16LittleEndian(data[12..]);
        fmt.BitsPerSample = BinaryPrimitives.ReadInt16LittleEndian(data[14..]);
        return fmt;
    }

    private static string Field(ReadOnlySpan<byte> data, int a, int b) => data.Length > b ? Decode(data[a..b]) : "";

    public static (CartChunk Cart, List<string> Errors) ParseCart(ReadOnlySpan<byte> data)
    {
        var errors = new List<string>();
        var cart = new CartChunk();
        if (data.Length < 4) { errors.Add($"CART chunk too small: {data.Length} bytes"); return (cart, errors); }
        try
        {
            cart.Version = Decode(data[0..4]);
            cart.Title = Field(data, 4, 68); cart.Artist = Field(data, 68, 132); cart.CutId = Field(data, 132, 196); cart.ClientId = Field(data, 196, 260);
            cart.Category = Field(data, 260, 324); cart.Classification = Field(data, 324, 388); cart.OutCue = Field(data, 388, 452);
            cart.StartDate = Field(data, 452, 462); cart.EndDate = Field(data, 470, 480); cart.ProducerAppId = Field(data, 488, 552); cart.UserDef = Field(data, 616, 680);
            if (data.Length >= 684) cart.LevelReference = BinaryPrimitives.ReadInt32LittleEndian(data[680..]);
            if (data.Length >= 748)
            {
                for (int i = 0; i < 8; i++)
                {
                    int off = 684 + i * 8;
                    var usageRaw = data.Slice(off, 4).ToArray();
                    int end = usageRaw.Length;
                    while (end > 0 && usageRaw[end - 1] == 0) end--;
                    var usage = Encoding.ASCII.GetString(usageRaw, 0, end);
                    var value = BinaryPrimitives.ReadUInt32LittleEndian(data[(off + 4)..]);
                    if (usage.Length > 0) cart.Timers.Add(new CartTimer(usage, value));
                }
            }
            bool v101OrLater = cart.Version is not ("0100" or "");
            if (v101OrLater)
            {
                if (data.Length >= 2048) cart.Url = Decode(data[1024..2048]);
                if (data.Length > 2048) cart.TagText = Decode(data[2048..]);
            }
            else if (data.Length > 1024) cart.TagText = Decode(data[1024..]);
        }
        catch (Exception e) { errors.Add($"CART parse error: {e.GetType().Name}: {e.Message}"); }
        return (cart, errors);
    }

    public static (ScotChunk Scot, List<string> Errors) ParseScot(ReadOnlySpan<byte> data)
    {
        var errors = new List<string>();
        var scot = new ScotChunk();
        if (data.Length < 51) { errors.Add($"SCOT chunk too small: {data.Length} bytes (need ≥51)"); return (scot, errors); }
        try
        {
            scot.Title = Decode(data[4..47]).Trim();
            scot.CutId = Decode(data[47..51]).Trim();
            if (data.Length >= 57)
            {
                var raw = Decode(data[52..57]).Trim();
                scot.Asclen = raw;
                if (raw.Length > 0)
                {
                    int attrib = data.Length > 1 ? data[1] : 0;
                    bool hmmss = ((attrib >> 2) & 1) == 1;
                    var mss = AsclenMss.Match(raw);
                    if (hmmss && AsclenHmmss.IsMatch(raw))
                    {
                        int h = raw[0] - '0', m = int.Parse(raw[1..3]), s = int.Parse(raw[3..5]);
                        if (m < 60 && s < 60) scot.AsclenMs = (h * 3600 + m * 60 + s) * 1000;
                    }
                    else if (mss.Success && int.Parse(mss.Groups[2].Value) < 60)
                        scot.AsclenMs = (int.Parse(mss.Groups[1].Value) * 60 + int.Parse(mss.Groups[2].Value)) * 1000;
                    if (scot.AsclenMs == 0) errors.Add($"SCOT asclen not a valid time: '{raw}'");
                }
            }
            if (data.Length >= 65)
            {
                scot.StartSeconds = ScotShort(data, 57); scot.StartHundredths = ScotShort(data, 59, 0, 99);
                scot.EndSeconds = ScotShort(data, 61); scot.EndHundredths = ScotShort(data, 63, 0, 99);
            }
            if (data.Length >= 90)
            {
                var eomRaw = data.Slice(84, 4);
                int eom = BinaryPrimitives.ReadInt32LittleEndian(eomRaw);
                bool spaces = eomRaw.ToArray().All(b => b == (byte)' ');
                scot.EomStrt = spaces || eom < 0 ? 0 : eom;
                scot.EomLen = ScotShort(data, 88);
            }
            if (data.Length >= 301) scot.Artist = Decode(data[267..301]).Trim();
            if (data.Length >= 337)
            {
                var intro = Decode(data[335..337]).Trim();
                if (Regex.IsMatch(intro, "^[0-9]{1,2}$")) scot.IntroSeconds = int.Parse(intro);
            }
            if (data.Length >= 342)
            {
                var year = Decode(data[338..342]).Trim();
                scot.Year = Regex.IsMatch(year, "^[0-9]{4}$") ? year : "";
            }
        }
        catch (Exception e) { errors.Add($"SCOT parse error: {e.GetType().Name}: {e.Message}"); }
        return (scot, errors);
    }

    /// <summary>Walk the chunk list from offset 12. Returns the offset just after the data body, if seen.</summary>
    private static long? WalkChunks(byte[] buf, ParsedAudioFile result, long fileSize)
    {
        int offset = 12;
        long? dataEnd = null;
        bool prevOdd = false;
        while (offset + 8 <= buf.Length)
        {
            var idRaw = buf.AsSpan(offset, 4);
            if (prevOdd && offset >= 1)
            {
                var here = ChunkId(idRaw);
                var before = ChunkId(buf.AsSpan(offset - 1, 4));
                if (!KnownIds.Contains(here) && (KnownIds.Contains(before) || (!IsPrintableId(idRaw) && IsPrintableId(buf.AsSpan(offset - 1, 4)))))
                {
                    offset -= 1;
                    idRaw = buf.AsSpan(offset, 4);
                    result.ParseErrors.Add($"Unpadded odd-sized chunk before offset {offset} — resynced");
                }
            }
            if (offset + 8 > buf.Length) { result.ParseErrors.Add($"Truncated chunk header at offset {offset} — file may be cut off"); break; }
            long chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(offset + 4, 4));
            var chunkId = ChunkId(idRaw);
            int dataStart = offset + 8;
            long dataEndOff = dataStart + chunkSize;
            ReadOnlySpan<byte> Body() => buf.AsSpan(dataStart, (int)Math.Max(0, Math.Min(chunkSize, buf.Length - dataStart)));

            switch (chunkId)
            {
                case "fmt ":
                    if (!result.ChunksFound.Contains("fmt")) { result.Fmt = ParseFmt(Body()); result.ChunksFound.Add("fmt"); }
                    break;
                case "data":
                    if (!result.ChunksFound.Contains("data"))
                    {
                        result.ChunksFound.Add("data");
                        if (fileSize > 0 && dataEndOff > fileSize)
                        {
                            var clamped = Math.Max(0, fileSize - dataStart);
                            result.ParseErrors.Add($"data chunk size {chunkSize} exceeds the file — clamped to {clamped}");
                            chunkSize = clamped;
                            dataEndOff = dataStart + chunkSize;
                        }
                        if (result.Fmt is not null && result.Fmt.ByteRate > 0) result.DurationMs = (int)(chunkSize / (double)result.Fmt.ByteRate * 1000);
                        dataEnd = dataEndOff + (chunkSize % 2);
                    }
                    break;
                case "cart":
                    if (!result.ChunksFound.Contains("cart"))
                    {
                        var (cart, errs) = ParseCart(Body());
                        result.Cart = cart; result.ChunksFound.Add("cart"); result.ParseErrors.AddRange(errs);
                    }
                    break;
                case "scot":
                    if (!result.ChunksFound.Contains("scot"))
                    {
                        var (scot, errs) = ParseScot(Body());
                        result.Scot = scot; result.ChunksFound.Add("scot"); result.ParseErrors.AddRange(errs);
                    }
                    break;
                case "bext": case "junk": case "id3 ": case "fact": case "cue ": case "plst": case "list":
                {
                    var name = chunkId.Trim();
                    if (!result.ChunksFound.Contains(name)) result.ChunksFound.Add(name);
                    break;
                }
            }
            long advance = 8 + chunkSize + (chunkSize % 2);
            prevOdd = chunkSize % 2 == 1;
            if (advance <= 0 || offset + advance > int.MaxValue) break;
            offset += (int)Math.Min(advance, int.MaxValue - offset);
        }
        return dataEnd;
    }

    private static void ScanTailForChunks(byte[] tail, ParsedAudioFile result)
    {
        foreach (var (marker, key) in new[] { ("cart", "cart"), ("CART", "cart"), ("scot", "scot"), ("SCOT", "scot") })
        {
            if (result.ChunksFound.Contains(key)) continue;
            var m = Encoding.ASCII.GetBytes(marker);
            int idx = tail.AsSpan().IndexOf(m);
            int searchFrom = 0;
            while (idx >= 0)
            {
                int abs = searchFrom + idx;
                if (abs + 8 <= tail.Length)
                {
                    long chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(abs + 4, 4));
                    long end = abs + 8 + chunkSize;
                    if (end <= tail.Length + 4096)
                    {
                        var body = tail.AsSpan(abs + 8, (int)Math.Max(0, Math.Min(chunkSize, tail.Length - abs - 8)));
                        if (key == "cart") { var (cart, errs) = ParseCart(body); result.Cart = cart; result.ParseErrors.AddRange(errs); }
                        else { var (scot, errs) = ParseScot(body); result.Scot = scot; result.ParseErrors.AddRange(errs); }
                        result.ChunksFound.Add(key);
                        break;
                    }
                }
                searchFrom = abs + 1;
                if (searchFrom >= tail.Length) break;
                idx = tail.AsSpan(searchFrom).IndexOf(m);
            }
        }
    }

    private static void ResolveMetadata(ParsedAudioFile r)
    {
        int sr = r.Fmt is not null && r.Fmt.SampleRate > 0 ? r.Fmt.SampleRate : 44100;
        int audioMs = r.DurationMs;
        if (r.Scot is not null)
        {
            r.Title = r.Scot.Title; r.Artist = r.Scot.Artist;
            if (r.Scot.CutId.Length > 0) r.CutId = r.Scot.CutId;
            if (r.Scot.IntroMs > 0) r.IntroMs = r.Scot.IntroMs;
            if (r.Scot.DurationMs > 0)
            {
                if (audioMs > 0 && r.Scot.DurationMs > audioMs + 1000) r.ParseErrors.Add($"SCOT length {r.Scot.DurationMs} ms exceeds the audio ({audioMs} ms) — ignored");
                else r.DurationMs = r.Scot.DurationMs;
            }
            if (r.Scot.SegueMs > 0) r.SegueMs = r.Scot.SegueMs;
            if (r.Scot.Year.Length == 4 && int.TryParse(r.Scot.Year, out var y)) r.ReleaseYear = y;
        }
        if (r.Cart is not null)
        {
            if (r.Title.Length == 0) r.Title = r.Cart.Title;
            if (r.Artist.Length == 0) r.Artist = r.Cart.Artist;
            if (r.CutId.Length == 0) r.CutId = r.Cart.CutId;
            if (r.CategoryHint.Length == 0) r.CategoryHint = r.Cart.Category.Length > 0 ? r.Cart.Category : r.Cart.Classification;
            if (r.OutCue.Length == 0) r.OutCue = r.Cart.OutCue;
            if (r.IntroMs == 0 && r.Cart.IntroMs(sr) is int intro) r.IntroMs = intro;
            if (r.SegueMs == 0 && r.Cart.SegueMs(sr) is int seg) r.SegueMs = seg;
        }
        if (r.DurationMs > 0 && r.IntroMs > r.DurationMs) { r.ParseErrors.Add($"Intro {r.IntroMs} ms is longer than the song ({r.DurationMs} ms) — ignored"); r.IntroMs = 0; }
        if (r.DurationMs > 0 && r.SegueMs >= r.DurationMs) { r.ParseErrors.Add($"Segue {r.SegueMs} ms is past the end of the song ({r.DurationMs} ms) — ignored"); r.SegueMs = 0; }
        if (r.Title.Length == 0 && r.FileName.Length > 0)
        {
            var dot = r.FileName.LastIndexOf('.');
            r.Title = dot > 0 ? r.FileName[..dot] : r.FileName;
        }
    }

    /// <summary>Parse a seekable stream: head, then tail when CART/SCOT were not in the head.</summary>
    public static ParsedAudioFile ParseStream(Stream stream, string fileName = "", long fileSize = 0)
    {
        var result = new ParsedAudioFile { FileName = fileName, FileSize = fileSize };
        stream.Seek(0, SeekOrigin.Begin);
        var head = new byte[HeadBytes];
        int n = ReadFully(stream, head);
        if (n < 12) { result.ParseErrors.Add($"File too small ({n} bytes) to be a valid WAV"); return result; }
        if (n < head.Length) Array.Resize(ref head, n);
        if (Encoding.ASCII.GetString(head, 0, 4) != "RIFF") { result.ParseErrors.Add($"Not a RIFF file — first 4 bytes: {Encoding.Latin1.GetString(head, 0, 4)}"); return result; }
        if (Encoding.ASCII.GetString(head, 8, 4) != "WAVE") { result.ParseErrors.Add($"Not a WAVE file — bytes 8-12: {Encoding.Latin1.GetString(head, 8, 4)}"); return result; }
        var dataEnd = WalkChunks(head, result, fileSize);
        bool needsTail = !result.ChunksFound.Contains("cart") && !result.ChunksFound.Contains("scot");
        if (needsTail && fileSize > HeadBytes)
        {
            long seekTo = dataEnd is not null && dataEnd < fileSize ? dataEnd.Value : Math.Max(12, fileSize - TailBytes);
            try
            {
                stream.Seek(seekTo, SeekOrigin.Begin);
                var tail = new byte[TailBytes];
                int tn = ReadFully(stream, tail);
                if (tn > 0)
                {
                    if (tn < tail.Length) Array.Resize(ref tail, tn);
                    ScanTailForChunks(tail, result);
                }
            }
            catch (Exception e) { result.ParseErrors.Add($"Tail-read error: {e.GetType().Name}: {e.Message}"); }
        }
        ResolveMetadata(result);
        return result;
    }

    public static ParsedAudioFile ParseFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return ParseStream(fs, Path.GetFileName(path), fs.Length);
    }

    public static ParsedAudioFile ParseBytes(byte[] data, string fileName = "") => ParseStream(new MemoryStream(data), fileName, data.Length);

    private static int ReadFully(Stream s, byte[] buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = s.Read(buf, total, buf.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    // ── CART timer writing (intro detection) ─────────────────────────────────

    public const int CartPostTimerOffset = 684;
    public const int NumTimers = 8;
    public const int TimerSize = 8;

    /// <summary>(data offset, chunk size) of the CART chunk, or null.</summary>
    public static (long Offset, long Size)? FindCartChunk(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var hdr = new byte[12];
        if (ReadFully(f, hdr) < 12 || Encoding.ASCII.GetString(hdr, 0, 4) != "RIFF" || Encoding.ASCII.GetString(hdr, 8, 4) != "WAVE") return null;
        var ch = new byte[8];
        while (ReadFully(f, ch) == 8)
        {
            long size = BinaryPrimitives.ReadUInt32LittleEndian(ch.AsSpan(4));
            if (Encoding.ASCII.GetString(ch, 0, 4) == "cart") return (f.Position, size);
            f.Seek(size + (size % 2), SeekOrigin.Current);
        }
        return null;
    }

    public static int? ReadSampleRate(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var hdr = new byte[12];
        if (ReadFully(f, hdr) < 12 || Encoding.ASCII.GetString(hdr, 0, 4) != "RIFF" || Encoding.ASCII.GetString(hdr, 8, 4) != "WAVE") return null;
        var ch = new byte[8];
        while (ReadFully(f, ch) == 8)
        {
            long size = BinaryPrimitives.ReadUInt32LittleEndian(ch.AsSpan(4));
            if (Encoding.ASCII.GetString(ch, 0, 4) == "fmt ")
            {
                var body = new byte[16];
                if (ReadFully(f, body) < 8) return null;
                int sr = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4));
                return sr > 0 ? sr : null;
            }
            f.Seek(size + (size % 2), SeekOrigin.Current);
        }
        return null;
    }

    /// <summary>Write the intro into the CART intro timer: reuse INTe, then "INT ", else the first
    /// empty slot. A slot holding another timer is never overwritten. Returns (ok, detail).</summary>
    public static (bool Ok, string Detail) WriteCartIntro(string path, uint introSamples) => WriteCartTimer(path, "INT", 'e', introSamples);

    /// <summary>Write one CART timer. prefix is "INT" or "SEG"; preferred is the suffix to reuse
    /// first ('e' for INTe, 's' for SEGs), then the bare prefix, else the first empty slot. A slot
    /// holding another timer is never overwritten. Returns (ok, detail).</summary>
    public const string TimerAlreadySet = "timer already set";

    /// <param name="onlyIfEmpty">Refuse (Detail = TimerAlreadySet) instead of replacing a value that is already in the slot.</param>
    public static (bool Ok, string Detail) WriteCartTimer(string path, string prefix, char preferred, uint samples, bool onlyIfEmpty = false)
    {
        try { return WriteCartTimerCore(path, prefix, preferred, samples, onlyIfEmpty); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, "the file is in use or read-only (" + e.Message + ")"); }
    }

    private static (bool Ok, string Detail) WriteCartTimerCore(string path, string prefix, char preferred, uint samples, bool onlyIfEmpty)
    {
        if (prefix.Length != 3) return (false, "bad timer prefix");
        var cart = FindCartChunk(path);
        if (cart is null) return (false, "no CART chunk");
        var (cartOffset, cartSize) = cart.Value;
        if (cartSize < CartPostTimerOffset + NumTimers * TimerSize) return (false, "CART chunk too small");
        var timers = new List<(byte[] Usage, uint Value)>();
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            f.Seek(cartOffset + CartPostTimerOffset, SeekOrigin.Begin);
            var buf = new byte[8];
            for (int i = 0; i < NumTimers; i++)
            {
                ReadFully(f, buf);
                timers.Add((buf[..4], BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(4))));
            }
        }
        if (onlyIfEmpty)
        {
            // any timer of this kind that holds a value counts, whichever slot the reader would pick ('SEGs', 'SEG ', SEG1...)
            var other = preferred == 's' ? 'e' : 's';
            foreach (var (usage, value) in timers)
            {
                var u = Encoding.Latin1.GetString(usage);
                if (value != 0 && u.StartsWith(prefix, StringComparison.Ordinal) && u != prefix + other) return (false, TimerAlreadySet);
            }
        }
        int? idx = null;
        var full = prefix + preferred;
        byte[] code = Encoding.ASCII.GetBytes(full);
        foreach (var wanted in new[] { full, prefix + " ", prefix + "\0" })
        {
            var wb = Encoding.Latin1.GetBytes(wanted);
            for (int i = 0; i < timers.Count; i++)
            {
                if (timers[i].Usage.AsSpan().SequenceEqual(wb))
                {
                    idx = i;
                    code = Encoding.ASCII.GetBytes(wanted == full ? full : prefix + " ");
                    break;
                }
            }
            if (idx is not null) break;
        }
        if (idx is null)
        {
            for (int i = 0; i < timers.Count; i++)
                if (timers[i].Usage.All(b => b == 0 || b == (byte)' ')) { idx = i; break; }
        }
        if (idx is null) return (false, "no free CART timer slot");
        if (onlyIfEmpty && timers[idx.Value].Value != 0) return (false, TimerAlreadySet);
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            f.Seek(cartOffset + CartPostTimerOffset + idx.Value * TimerSize, SeekOrigin.Begin);
            f.Write(code, 0, 4);
            var v = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(v, samples);
            f.Write(v, 0, 4);
            f.Flush(true);
        }
        return (true, $"timer[{idx}]");
    }

    public static (bool Ok, string Detail) WriteCartIntroMs(string path, int introMs) => WriteCartTimerMs(path, "INT", 'e', introMs);

    /// <summary>EOM / segue start: the SEGs timer.</summary>
    public static (bool Ok, string Detail) WriteCartSegueMs(string path, int segueMs, bool onlyIfEmpty = false) => WriteCartTimerMs(path, "SEG", 's', segueMs, onlyIfEmpty);

    public static (bool Ok, string Detail) WriteCartTimerMs(string path, string prefix, char preferred, int ms, bool onlyIfEmpty = false)
    {
        int? sr;
        try { sr = ReadSampleRate(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, "the file is in use or unreadable (" + e.Message + ")"); }
        if (sr is null) return (false, "no fmt chunk / sample rate");
        var samples = Math.Round(ms / 1000.0 * sr.Value);
        if (!(samples > 0 && samples < 0xFFFFFFFF)) return (false, "time out of range");
        return WriteCartTimer(path, prefix, preferred, (uint)samples, onlyIfEmpty);
    }
}
