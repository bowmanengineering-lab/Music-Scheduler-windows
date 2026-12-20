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
    public static (long Offset, long Size)? FindCartChunk(string path) => FindChunk(path, "cart");

    /// <summary>The file's CART chunk read by walking its chunks (the head/tail scan of <see cref="ParseFile"/> can miss one behind a large trailing tag), or null.</summary>
    public static CartChunk? ReadCartChunk(string path)
    {
        var ch = FindCartChunk(path);
        if (ch is null) return null;
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        f.Seek(ch.Value.Offset, SeekOrigin.Begin);
        var buf = new byte[Math.Min(ch.Value.Size, 8192)]; ReadFully(f, buf);
        return ParseCart(buf).Cart;
    }

    /// <summary>(data offset, chunk size) of the first chunk with this id (any letter case: the reader accepts CART and cart alike), or null.</summary>
    public static (long Offset, long Size)? FindChunk(string path, string id)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var hdr = new byte[12];
        if (ReadFully(f, hdr) < 12 || Encoding.ASCII.GetString(hdr, 0, 4) != "RIFF" || Encoding.ASCII.GetString(hdr, 8, 4) != "WAVE") return null;
        var ch = new byte[8];
        while (ReadFully(f, ch) == 8)
        {
            long size = BinaryPrimitives.ReadUInt32LittleEndian(ch.AsSpan(4));
            if (string.Equals(Encoding.ASCII.GetString(ch, 0, 4), id, StringComparison.OrdinalIgnoreCase)) return (f.Position, size);
            f.Seek(size + (size % 2), SeekOrigin.Current);
        }
        return null;
    }

    // ── SCOT timers (Scott Studios): intro = two text digits of whole seconds at 335, EOM = int32 tenths of a second at 84 ──

    private const int ScotEomOffset = 84, ScotIntroOffset = 335;

    /// <summary>The SCOT chunk's value for "INT" (ms, whole seconds) or "SEG" (ms, tenths), 0 when empty; null when there is no usable SCOT chunk.</summary>
    public static int? ScotTimerMs(string path, string prefix)
    {
        var ch = FindChunk(path, "scot");
        if (ch is null) return null;
        var (off, size) = ch.Value;
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (prefix == "INT")
        {
            if (size < 337) return null;
            f.Seek(off + ScotIntroOffset, SeekOrigin.Begin);
            var b = new byte[2]; ReadFully(f, b);
            var t = Encoding.ASCII.GetString(b).Trim();
            return Regex.IsMatch(t, "^[0-9]{1,2}$") ? int.Parse(t) * 1000 : 0;
        }
        if (size < 90) return null;
        f.Seek(off + ScotEomOffset, SeekOrigin.Begin);
        var e = new byte[4]; ReadFully(f, e);
        if (e.All(x => x == (byte)' ')) return 0;
        var v = BinaryPrimitives.ReadInt32LittleEndian(e);
        return v > 0 ? v * 100 : 0;
    }

    /// <summary>Write the intro ("INT") or EOM ("SEG") into the file's SCOT chunk. A file with no SCOT chunk is left alone (false, "no SCOT chunk"): that format is never created here.</summary>
    public static (bool Ok, string Detail) WriteScotTimerMs(string path, string prefix, int ms, bool onlyIfEmpty = false)
    {
        try
        {
            var ch = FindChunk(path, "scot");
            if (ch is null) return (false, "no SCOT chunk");
            var (off, size) = ch.Value;
            using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            if (prefix == "INT")
            {
                if (size < 337) return (false, "the SCOT chunk is too small to hold an intro");
                int secs = (int)Math.Round(ms / 1000.0, MidpointRounding.AwayFromZero);
                if (secs < 1 || secs > 99) return (false, "the intro does not fit the SCOT chunk (whole seconds, 1 to 99)");
                f.Seek(off + ScotIntroOffset, SeekOrigin.Begin);
                var cur = new byte[2]; ReadFully(f, cur);
                var curText = Encoding.ASCII.GetString(cur).Trim('\0', ' ');
                bool curEmpty = curText.Length == 0 || curText.All(ch => ch == '0');
                if (!curEmpty && !Regex.IsMatch(curText, "^[0-9]{1,2}$")) return (false, "the SCOT intro field holds something other than digits, so it was left alone");
                if (onlyIfEmpty && !curEmpty) return (false, TimerAlreadySet);
                var text = secs.ToString("00");   // Scott's own files hold two zero-padded digits ("08", "31")
                f.Seek(off + ScotIntroOffset, SeekOrigin.Begin);
                f.Write(Encoding.ASCII.GetBytes(text), 0, 2);
            }
            else
            {
                if (size < 90) return (false, "the SCOT chunk is too small to hold an EOM");
                int tenths = (int)Math.Round(ms / 100.0, MidpointRounding.AwayFromZero);
                if (tenths < 1) return (false, "EOM out of range for the SCOT chunk");
                f.Seek(off + ScotEomOffset, SeekOrigin.Begin);
                var cur = new byte[4]; ReadFully(f, cur);
                bool blank = cur.All(x => x == (byte)' ');
                if (onlyIfEmpty && !blank && BinaryPrimitives.ReadInt32LittleEndian(cur) > 0) return (false, TimerAlreadySet);
                var v = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(v, tenths);
                f.Seek(off + ScotEomOffset, SeekOrigin.Begin);
                f.Write(v, 0, 4);
                var lenShort = new byte[2]; ReadFully(f, lenShort);   // bytes 88..89: Scott files hold zeros here once an EOM is set
                if (lenShort[0] == (byte)' ' && lenShort[1] == (byte)' ') { f.Seek(off + ScotEomOffset + 4, SeekOrigin.Begin); f.Write(new byte[2], 0, 2); }
            }
            f.Flush(true);
            return (true, "SCOT updated");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, "the file is in use or read-only (" + e.Message + ")"); }
    }

    /// <summary>
    /// Put the song's title, artist, cut id and year into the chunks the file already has: CART (title, artist and cut id, NUL padded as CartTool does) and
    /// SCOT (title, cut id of up to 4 characters, artist and year, space padded as Scott's own files are). A blank value, or one that does not fit, is left as it is.
    /// No chunk is created here. Returns what was done, or why nothing was.
    /// </summary>
    public static (bool Ok, string Detail) WriteTextFields(string path, string? title, string? artist, string? cutId, int year = 0, bool onlyIfEmpty = false)
    {
        try
        {
            var done = new List<string>();
            var cart = FindChunk(path, "cart"); var scot = FindChunk(path, "scot");
            if (cart is null && scot is null) return (false, "the file has no CART or SCOT chunk");
            using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            if (cart is { } c && c.Size >= 196 && c.Offset + 196 <= f.Length)
            {
                var body = new byte[192];
                f.Seek(c.Offset + 4, SeekOrigin.Begin); ReadFully(f, body);
                PutText(body, 0, 64, onlyIfEmpty && body[0] != 0 ? null : title); PutText(body, 64, 64, onlyIfEmpty && body[64] != 0 ? null : artist); PutText(body, 128, 64, onlyIfEmpty && body[128] != 0 ? null : cutId);
                f.Seek(c.Offset + 4, SeekOrigin.Begin); f.Write(body, 0, body.Length);
                done.Add("CART");
            }
            if (scot is { } s && s.Size >= 51)
            {
                var cartDone = done.Contains("CART");
                void Put(int offset, int length, string? text, bool digits = false, bool cutShort = false)
                {
                    if (string.IsNullOrWhiteSpace(text) || s.Size < offset + length) return;
                    if (onlyIfEmpty)
                    {
                        var held = new byte[length]; f.Seek(s.Offset + offset, SeekOrigin.Begin); ReadFully(f, held);
                        if (held.Any(b => b != 0 && b != (byte)' ')) return;   // the file's own value stays
                    }
                    var raw = text.Trim();
                    if (digits && (raw.Length != length || !raw.All(char.IsAsciiDigit))) return;
                    // a value that does not fit whole (too long, or letters Latin-1 cannot hold) is not written cut short: the field is blanked instead, so the old
                    // text does not outlive the change and the reader, which prefers SCOT when it has a value, falls back to the CART chunk's full one
                    // with no CART chunk to fall back on, SCOT is the only place the text lives: a title or artist is then cut to fit (letters Latin-1 lacks become '?') rather than lost
                    var fits = raw.Length <= length && raw.All(ch => ch <= 0xFF);
                    var bytes = fits || (cutShort && !cartDone) ? Encoding.Latin1.GetBytes(raw.Length > length ? raw[..length] : raw) : Array.Empty<byte>();
                    var buf = Enumerable.Repeat((byte)' ', length).ToArray();
                    Array.Copy(bytes, buf, bytes.Length);
                    f.Seek(s.Offset + offset, SeekOrigin.Begin); f.Write(buf, 0, length);
                }
                Put(4, 43, title, cutShort: true); Put(47, 4, cutId); Put(267, 34, artist, cutShort: true);
                if (year is >= 1000 and <= 9999) Put(338, 4, year.ToString(), digits: true);
                done.Add("SCOT");
            }
            f.Flush(true);
            return done.Count > 0 ? (true, string.Join(" and ", done) + " updated") : (false, "the chunks are too small to hold the text");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, "the file is in use or read-only (" + e.Message + ")"); }
        catch (Exception e) { return (false, e.Message); }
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

    /// <summary>What a new CART chunk is filled with, so the automation system sees the song's own title, artist and cut.</summary>
    public sealed record CartSeed(string Title, string Artist, string CutId, int Year = 0, int DurationMs = 0, int IntroMs = 0, int EomMs = 0);

    private const int CartChunkSize = 2048;   // AES46-2002 fixed part: header, 8 post timers, reserved bytes, URL

    /// <summary>UTF-8, cut on a character boundary at the field length, like CartTool's _encode.</summary>
    private static void PutText(byte[] body, int offset, int length, string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > length)
        {
            var cut = length;
            while (cut > 0 && (bytes[cut] & 0xC0) == 0x80) cut--;   // never split a multi-byte character
            bytes = bytes[..cut];
        }
        for (int i = 0; i < length; i++) body[offset + i] = i < bytes.Length ? bytes[i] : (byte)0;
    }

    /// <summary>
    /// Add a full CART chunk to the end of a WAV, as CartTool does (cart.py write_cart): "cart" + 2048 bytes, version 0101, the song's title, artist and cut id,
    /// start date today and start time 00:00:00, producer MusicDirectorTool 1.0, eight empty timers. A smaller CART chunk that is already there is renamed JUNK
    /// once the new one is in place (its text fields are carried over). The audio is not moved. A file that is not a plain RIFF WAVE, whose chunks do not end
    /// exactly at the end of the file (an ID3v1 trailer, say) or that is too large is refused untouched.
    /// </summary>
    public static (bool Ok, string Detail) AppendCartChunk(string path, CartSeed? seed, long? retireChunkIdOffset = null, long oldDataOffset = 0, long oldDataSize = 0)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var hdr = new byte[12];
            if (ReadFully(f, hdr) < 12 || Encoding.ASCII.GetString(hdr, 0, 4) != "RIFF" || Encoding.ASCII.GetString(hdr, 8, 4) != "WAVE") return (false, "not a plain RIFF/WAVE file");
            long riff = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4));
            long len = f.Length;
            // every chunk must be walked and land exactly on the end of the file (allowing a missing final pad byte)
            long pos = 12; var ch = new byte[8]; int walked = 0;
            while (pos + 8 <= len && walked++ < 1000)
            {
                f.Seek(pos, SeekOrigin.Begin);
                if (ReadFully(f, ch) < 8) break;
                long csz = BinaryPrimitives.ReadUInt32LittleEndian(ch.AsSpan(4));
                pos += 8 + csz + (csz % 2);
            }
            if (walked >= 1000) return (false, "too many WAV chunks");
            if (pos > len + 1) return (false, "a WAV chunk runs past the end of the file");
            if (pos < len) return (false, "the file has extra data after the end of the WAV");
            if (riff + 8 != len && riff + 8 != len - 1 && riff + 8 != len + 1) return (false, "the file's size does not match its header");
            if (len + 8 + CartChunkSize + 1 > uint.MaxValue) return (false, "the file is too large for a RIFF WAV");
            var body = new byte[CartChunkSize];
            if (retireChunkIdOffset is not null && oldDataSize > 0)
            {
                f.Seek(oldDataOffset, SeekOrigin.Begin);
                var old = new byte[Math.Min(oldDataSize, CartChunkSize)]; ReadFully(f, old);
                old.CopyTo(body, 0);   // the old chunk's own fields (title, artist, cut, timers if it had room for them) are kept
            }
            if (body[0] == 0) PutText(body, 0, 4, "0101");
            if (seed is not null)
            {
                if (body[4] == 0) PutText(body, 4, 64, seed.Title);
                if (body[68] == 0) PutText(body, 68, 64, seed.Artist);
                if (body[132] == 0) PutText(body, 132, 64, seed.CutId);
            }
            if (body[452] == 0) PutText(body, 452, 10, DateTime.Today.ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture));   // a carried-over start date/time is kept, as CartTool keeps it
            if (body[462] == 0) PutText(body, 462, 8, "00:00:00");
            PutText(body, 488, 64, "MusicDirectorTool");
            PutText(body, 552, 64, "1.0");
            var chunk = new byte[8 + CartChunkSize];
            Encoding.ASCII.GetBytes("cart").CopyTo(chunk, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), CartChunkSize);
            body.CopyTo(chunk, 8);
            try
            {
                f.Seek(0, SeekOrigin.End);
                if (f.Length % 2 != 0) f.WriteByte(0);   // RIFF chunks start on even offsets
                f.Write(chunk, 0, chunk.Length);
                f.Flush(true);
                var size = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)(f.Length - 8));
                f.Seek(4, SeekOrigin.Begin);
                f.Write(size, 0, 4);   // the new size goes in last: until then the file reads as before
                f.Flush(true);
            }
            catch
            {
                try { f.SetLength(len); } catch { }   // a failed append must not leave bytes after the end of the RIFF
                throw;
            }
            if (retireChunkIdOffset is long idAt)
            {
                f.Seek(idAt, SeekOrigin.Begin);
                f.Write(Encoding.ASCII.GetBytes("JUNK"), 0, 4);   // only once the new chunk is in place
                f.Flush(true);
            }
            return (true, "CART chunk added");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, "the file is in use or read-only (" + e.Message + ")"); }
    }

    private const int ScotChunkSize = 424;   // the size of Scott's own SCOT chunks

    /// <summary>Make sure the file carries both a CART and a SCOT chunk, adding whichever is missing (filled from the seed). Existing chunks are not touched.
    /// Returns what was added, or why something could not be.</summary>
    public static (bool CartAdded, bool ScotAdded, string? Problem) EnsureChunks(string path, CartSeed seed)
    {
        bool cartAdded = false, scotAdded = false; string? problem = null;
        try
        {
            if (FindChunk(path, "cart") is null)
            {
                var r = AppendCartChunk(path, seed);
                if (r.Ok) cartAdded = true; else problem = "no CART chunk added: " + r.Detail;
            }
            if (FindChunk(path, "scot") is null)
            {
                // the new SCOT chunk must agree with the CART chunk: the reader prefers SCOT, and a SCOT with a length but no EOM reads as an EOM at the very end
                int intro = seed.IntroMs, eom = seed.EomMs;
                try
                {
                    var cartNow = ReadCartChunk(path); var sr = ReadSampleRate(path) ?? 44100;
                    if (cartNow?.IntroMs(sr) is > 0 and var ci) intro = ci;
                    if (cartNow?.SegueMs(sr) is > 0 and var cs) eom = cs;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                var r = AppendScotChunk(path, seed with { IntroMs = intro, EomMs = eom });
                if (r.Ok) scotAdded = true; else problem = (problem is null ? "" : problem + "; ") + "no SCOT chunk added: " + r.Detail;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problem = "the file is in use or read-only (" + e.Message + ")"; }
        return (cartAdded, scotAdded, problem);
    }

    /// <summary>Add a SCOT chunk to the end of a WAV, laid out as Scott's own: 424 bytes, space filled, with the title, cut id (4 characters), length, artist and year.
    /// Intro and EOM are written afterwards by the timer writers. The same safety checks as the CART append: only a plain WAV whose chunks end exactly at the end of the file.</summary>
    public static (bool Ok, string Detail) AppendScotChunk(string path, CartSeed seed)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var hdr = new byte[12];
            if (ReadFully(f, hdr) < 12 || Encoding.ASCII.GetString(hdr, 0, 4) != "RIFF" || Encoding.ASCII.GetString(hdr, 8, 4) != "WAVE") return (false, "not a plain RIFF/WAVE file");
            long riff = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4));
            long len = f.Length;
            long pos = 12; var ch = new byte[8]; int walked = 0;
            while (pos + 8 <= len && walked++ < 1000)
            {
                f.Seek(pos, SeekOrigin.Begin);
                if (ReadFully(f, ch) < 8) break;
                long csz = BinaryPrimitives.ReadUInt32LittleEndian(ch.AsSpan(4));
                pos += 8 + csz + (csz % 2);
            }
            if (walked >= 1000) return (false, "too many WAV chunks");
            if (pos > len + 1) return (false, "a WAV chunk runs past the end of the file");
            if (pos < len) return (false, "the file has extra data after the end of the WAV");
            if (riff + 8 != len && riff + 8 != len - 1 && riff + 8 != len + 1) return (false, "the file's size does not match its header");
            if (len + 8 + ScotChunkSize + 1 > uint.MaxValue) return (false, "the file is too large for a RIFF WAV");
            var body = Enumerable.Repeat((byte)' ', ScotChunkSize).ToArray();
            body[0] = 0; body[1] = 0;
            void Text(int offset, int length, string? text)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                var raw = text.Trim();
                var bytes = Encoding.Latin1.GetBytes(raw.Length > length ? raw[..length] : raw);
                Array.Copy(bytes, 0, body, offset, bytes.Length);
            }
            Text(4, 43, seed.Title); Text(267, 34, seed.Artist);
            if ((seed.CutId ?? "").Trim().Length is > 0 and <= 4) Text(47, 4, seed.CutId);
            if (seed.Year is >= 1000 and <= 9999) Text(338, 4, seed.Year.ToString());
            // 57..65: start and end times (seconds and hundredths, little-endian shorts); the length text sits just before them
            for (int i = 57; i < 65; i++) body[i] = 0;
            // the length is only written when an EOM goes in beside it: a reader that finds a length and no EOM takes the length for the EOM
            if (seed.DurationMs > 0 && seed.EomMs >= 50 && seed.DurationMs / 60000 < 100)
            {
                int secs = seed.DurationMs / 1000, hund = seed.DurationMs % 1000 / 10;
                var asclen = Encoding.ASCII.GetBytes($"{secs / 60}:{secs % 60:00}".PadLeft(5));   // right aligned, as Scott's own files hold it
                Array.Copy(asclen, 0, body, 52, 5);
                if (secs <= short.MaxValue) { BinaryPrimitives.WriteInt16LittleEndian(body.AsSpan(61), (short)secs); BinaryPrimitives.WriteInt16LittleEndian(body.AsSpan(63), (short)hund); }
            }
            if (seed.EomMs >= 50) { BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(84), (int)Math.Round(seed.EomMs / 100.0, MidpointRounding.AwayFromZero)); body[88] = 0; body[89] = 0; }
            if (seed.IntroMs >= 500 && seed.IntroMs < 99500) Text(335, 2, ((int)Math.Round(seed.IntroMs / 1000.0, MidpointRounding.AwayFromZero)).ToString("00"));
            var chunk = new byte[8 + ScotChunkSize];
            Encoding.ASCII.GetBytes("scot").CopyTo(chunk, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), ScotChunkSize);
            body.CopyTo(chunk, 8);
            try
            {
                f.Seek(0, SeekOrigin.End);
                if (f.Length % 2 != 0) f.WriteByte(0);
                f.Write(chunk, 0, chunk.Length);
                f.Flush(true);
                var size = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)(f.Length - 8));
                f.Seek(4, SeekOrigin.Begin);
                f.Write(size, 0, 4);   // the new size goes in last: until then the file reads as before
                f.Flush(true);
            }
            catch
            {
                try { f.SetLength(len); } catch { }
                throw;
            }
            return (true, "SCOT chunk added");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, "the file is in use or read-only (" + e.Message + ")"); }
    }

    /// <summary>Write one CART timer. prefix is "INT" or "SEG"; preferred is the suffix to reuse
    /// first ('e' for INTe, 's' for SEGs), then the bare prefix, else the first empty slot. A slot
    /// holding another timer is never overwritten. Returns (ok, detail).</summary>
    public const string TimerAlreadySet = "timer already set";

    /// <param name="onlyIfEmpty">Refuse (Detail = TimerAlreadySet) instead of replacing a value that is already in the slot.</param>
    public static (bool Ok, string Detail) WriteCartTimer(string path, string prefix, char preferred, uint samples, bool onlyIfEmpty = false, CartSeed? seed = null)
    {
        try { return WriteCartTimerCore(path, prefix, preferred, samples, onlyIfEmpty, seed); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, "the file is in use or read-only (" + e.Message + ")"); }
    }

    private static (bool Ok, string Detail) WriteCartTimerCore(string path, string prefix, char preferred, uint samples, bool onlyIfEmpty, CartSeed? seed)
    {
        if (prefix.Length != 3) return (false, "bad timer prefix");
        var cart = FindCartChunk(path);
        if (cart is null || cart.Value.Size < CartPostTimerOffset + NumTimers * TimerSize)
        {
            // a WAV without a CART chunk, or with one too small to hold the timers, gets a full one (the small one is retired as JUNK): the automation system reads its timers from there
            var retire = cart is null ? (long?)null : cart.Value.Offset - 8;
            var add = AppendCartChunk(path, seed, retire, cart?.Offset ?? 0, cart?.Size ?? 0);
            if (!add.Ok) return (false, "the CART chunk could not be added: " + add.Detail);
            cart = FindCartChunk(path);
            if (cart is null || cart.Value.Size < CartPostTimerOffset + NumTimers * TimerSize) return (false, "no CART chunk");
        }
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
        // the timers of this kind, best first, as CartTool ranks them: <prefix><suffix> (INTe, SEGs) 0, the bare code ("INT ") 1, numbered (INT1...) 2+n.
        // Other suffixes (INTs = intro start) are not this marker.
        var ranked = new List<(int Rank, int Slot)>();
        for (int i = 0; i < timers.Count; i++)
        {
            var usage = Encoding.Latin1.GetString(timers[i].Usage).TrimEnd('\0');
            if (!usage.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rest = usage[prefix.Length..].Trim('\0', ' ');
            int rank = rest == preferred.ToString() ? 0 : rest.Length == 0 ? 1 : rest.All(char.IsAsciiDigit) ? 2 + int.Parse(rest) : -1;
            if (rank >= 0) ranked.Add((rank, i));
        }
        ranked.Sort((x, y) => x.Rank != y.Rank ? x.Rank.CompareTo(y.Rank) : x.Slot.CompareTo(y.Slot));
        bool IsSet(int slot) => timers[slot].Value != 0 && timers[slot].Value != 0xFFFFFFFF;
        if (onlyIfEmpty && ranked.Any(r => IsSet(r.Slot))) return (false, TimerAlreadySet);   // any timer of this kind holding a value counts
        // set every preferred and bare timer, so readers of either agree; failing those, the numbered one that is shown; failing that, the first empty slot
        var targets = ranked.Where(r => r.Rank <= 1).Select(r => r.Slot).ToList();
        byte[]? newCode = null;
        if (targets.Count == 0)
        {
            var shown = ranked.FirstOrDefault(r => IsSet(r.Slot));
            if (shown != default) targets.Add(shown.Slot);
        }
        if (targets.Count == 0)
        {
            int free = timers.FindIndex(t => t.Usage.All(b => b == 0 || b == (byte)' '));
            if (free < 0) return (false, "no free CART timer slot");
            targets.Add(free);
            newCode = Encoding.ASCII.GetBytes(prefix == "INT" ? "INT " : prefix + preferred);   // a new intro is "INT " like CartTool always wrote; a new EOM is SEGs
        }
        using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            var v = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(v, samples);
            foreach (var slot in targets)
            {
                f.Seek(cartOffset + CartPostTimerOffset + slot * TimerSize, SeekOrigin.Begin);
                if (newCode is not null) f.Write(newCode, 0, 4); else f.Seek(4, SeekOrigin.Current);
                f.Write(v, 0, 4);
            }
            f.Flush(true);
        }
        return (true, "timer[" + string.Join(",", targets) + "]");
    }

    public static (bool Ok, string Detail) WriteCartIntroMs(string path, int introMs, CartSeed? seed = null) => WriteCartTimerMs(path, "INT", 'e', introMs, seed: seed);

    /// <summary>EOM / segue start: the SEGs timer.</summary>
    public static (bool Ok, string Detail) WriteCartSegueMs(string path, int segueMs, bool onlyIfEmpty = false, CartSeed? seed = null) => WriteCartTimerMs(path, "SEG", 's', segueMs, onlyIfEmpty, seed);

    /// <summary>Write an intro ("INT") or EOM ("SEG") into the file's chunks: the CART chunk (added when the WAV has none) and, when the file has one, the SCOT chunk too.
    /// With <paramref name="onlyIfEmpty"/> a value already in either chunk is kept (Detail = TimerAlreadySet).</summary>
    public static (bool Ok, string Detail) WriteCartTimerMs(string path, string prefix, char preferred, int ms, bool onlyIfEmpty = false, CartSeed? seed = null, bool cartOnly = false)
    {
        if (!cartOnly && seed is not null) EnsureChunks(path, seed);   // a file without a CART or SCOT chunk gets one first
        int? sr;
        try { sr = ReadSampleRate(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, "the file is in use or unreadable (" + e.Message + ")"); }
        if (sr is null) return (false, "no fmt chunk / sample rate");
        var samples = Math.Round(ms / 1000.0 * sr.Value);
        if (!(samples > 0 && samples < 0xFFFFFFFF)) return (false, "time out of range");
        bool hasScot;
        try
        {
            hasScot = !cartOnly && FindChunk(path, "scot") is not null;
            if (onlyIfEmpty && hasScot && ScotTimerMs(path, prefix) is > 0) return (false, TimerAlreadySet);   // the file's own value stays
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, "the file is in use or unreadable (" + e.Message + ")"); }
        var cart = WriteCartTimer(path, prefix, preferred, (uint)samples, onlyIfEmpty, seed);
        if (!cart.Ok && cart.Detail == TimerAlreadySet) return cart;
        if (!hasScot) return cart;
        var scot = WriteScotTimerMs(path, prefix, ms, onlyIfEmpty);
        if (scot.Ok) return (true, cart.Ok ? cart.Detail + " + SCOT" : "SCOT only (" + cart.Detail + ")");
        if (scot.Detail == TimerAlreadySet) return cart;
        // the SCOT chunk could not take the value: the file is not "done" unless the CART chunk is, and the reason is passed on
        // the reader prefers SCOT: if the SCOT chunk holds a different value that could not be replaced, that is not a success
        var stale = ScotTimerMs(path, prefix) is > 0 and var held && Math.Abs(held - ms) > (prefix == "INT" ? 500 : 50);
        if (stale) return (false, (cart.Ok ? cart.Detail + "; " : "") + "SCOT not updated and still holds its old value: " + scot.Detail);
        return cart.Ok ? (true, cart.Detail + "; SCOT not written: " + scot.Detail) : (false, cart.Detail + "; SCOT: " + scot.Detail);
    }
}
