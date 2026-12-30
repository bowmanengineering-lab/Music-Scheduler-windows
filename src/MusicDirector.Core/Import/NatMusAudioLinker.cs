using System.Text.RegularExpressions;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Import;

/// <summary>Finds the audio files of songs that have none (the songs a Natural Music import creates): by cut id (the file's name, a token of it, or the
/// cut id inside a WAV's CART chunk), else by an exact "Artist - Title" file name once case and punctuation are ignored. Only a file that belongs to exactly one
/// song, and a song that has exactly one candidate file, is linked; a song that already has a path is never touched.</summary>
public sealed class NatMusAudioLinker
{
    public const int MaxFiles = 500_000;
    public const int MaxCartReads = 20_000;

    private readonly Db _db;
    public NatMusAudioLinker(Db db) => _db = db;

    public sealed record Match(string SongId, string Title, string Artist, string CutId, string File, string How);
    public sealed record Unlinked(string SongId, string Title, string Artist, string CutId, string Reason);

    public sealed class LinkPlan
    {
        /// <summary>The station whose library the plan was made for: Apply writes to that one, whatever is selected by then.</summary>
        public Tenant Tenant { get; init; } = null!;
        public int FilesScanned { get; set; }
        /// <summary>Matches made only because a short or all-digit cut id appears as a word in a file name: too weak to link without a person looking (<see cref="NatMusAudioLinker.Apply"/> links them only when asked).</summary>
        public List<Match> NeedsReview { get; } = new();
        public List<string> Warnings { get; } = new();
        public int SongsWithoutFile { get; set; }
        public List<Match> Matches { get; } = new();
        public List<Unlinked> Missing { get; } = new();
        public List<Unlinked> Ambiguous { get; } = new();
        public string Summary => $"{FilesScanned} files scanned; {SongsWithoutFile} songs without a file: {Matches.Count} matched, {NeedsReview.Count} need review, {Ambiguous.Count} ambiguous (skipped), {Missing.Count} with no file found.";
    }

    private static string Key(string s) => new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static readonly Regex TokenSplit = new("[^A-Za-z0-9]+", RegexOptions.Compiled);

    public LinkPlan Preview(Tenant t, string folder, CancellationToken ct = default, string? musicFolder = null)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) throw new DomainException("That folder does not exist.");
        var plan = new LinkPlan { Tenant = t };
        List<Song> songs;
        Dictionary<string, string> artistNames;
        HashSet<string> held;
        using (var c = _db.Open())
        {
            songs = Db.Query<Song>(c, "SELECT * FROM songs WHERE group_id = @g AND (file_path IS NULL OR trim(file_path) = '')", new { g = t.GroupId });
            artistNames = Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(a => a.Id, a => a.Name);
            held = Db.Rows(c, "SELECT file_path FROM songs WHERE trim(file_path) <> ''").Select(r => AudioPaths.NormalizePathKey(r[0]?.ToString())).ToHashSet();
        }
        plan.SongsWithoutFile = songs.Count;

        var files = new List<string>();
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReparsePoint };   // symlinks and junctions are not followed
        foreach (var f in Directory.EnumerateFiles(folder, "*.*", opts))
        {
            if (!AudioFormats.IsSupported(f)) continue;
            files.Add(f);
            if (files.Count >= MaxFiles) break;
        }
        plan.FilesScanned = files.Count;
        var byStem = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var byToken = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void Add(Dictionary<string, List<string>> d, string k, string f) { if (k.Length == 0) return; if (!d.TryGetValue(k, out var l)) d[k] = l = new List<string>(); if (!l.Contains(f)) l.Add(f); }
        foreach (var f in files)
        {
            var stem = Path.GetFileNameWithoutExtension(f);
            Add(byStem, stem.Trim(), f);
            foreach (var tok in TokenSplit.Split(stem)) if (tok.Length >= 3) Add(byToken, tok, f);
            Add(byName, Key(stem), f);
        }

        // the cut ids inside WAV files are read only for the files nothing else claimed and only when some song is still unmatched
        Dictionary<string, List<string>>? byCart = null;
        Dictionary<string, List<string>> CartIndex()
        {
            if (byCart is not null) return byCart;
            byCart = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var wanted = songs.Select(s => s.CutId.Trim()).Where(x => x.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int reads = 0;
            foreach (var f in files.Where(AudioFormats.IsWav))
            {
                ct.ThrowIfCancellationRequested();
                var stem = Path.GetFileNameWithoutExtension(f);
                if (byStem.ContainsKey(stem) && wanted.Contains(stem)) continue;
                if (++reads > MaxCartReads) break;
                try
                {
                    var cut = RiffParser.ParseFile(f).CutId?.Trim() ?? "";
                    if (cut.Length > 0 && wanted.Contains(cut)) Add(byCart, cut, f);
                }
                catch { /* an unreadable file is simply not a match */ }
            }
            return byCart;
        }

        var claims = new Dictionary<string, List<(Song Song, string How)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var song in songs)
        {
            ct.ThrowIfCancellationRequested();
            var cut = song.CutId.Trim();
            var artist = artistNames.GetValueOrDefault(song.ArtistId, "");
            List<string>? cands = null; string how = "";
            if (cut.Length >= 3)
            {
                if (byStem.TryGetValue(cut, out var l1)) { cands = l1; how = "cut id = file name"; }
                else if (byToken.TryGetValue(cut, out var l2)) { cands = l2; how = "cut id in the file name"; }
            }
            if (cands is null && cut.Length >= 3 && CartIndex().TryGetValue(cut, out var l3)) { cands = l3; how = "cut id in the file's CART data"; }
            if (cands is null && song.Title.Length > 0 && artist.Length > 0 && byName.TryGetValue(Key(artist + " " + song.Title), out var l4)) { cands = l4; how = "Artist - Title file name"; }
            if (cands is null) { plan.Missing.Add(new Unlinked(song.Id, song.Title, artist, cut, "no file found")); continue; }
            if (cands.Count > 1) { plan.Ambiguous.Add(new Unlinked(song.Id, song.Title, artist, cut, $"{cands.Count} files fit ({how})")); continue; }
            if (!claims.TryGetValue(cands[0], out var list)) claims[cands[0]] = list = new List<(Song, string)>();
            list.Add((song, how));
        }
        foreach (var (file, list) in claims)
        {
            var artistOf = (Song s) => artistNames.GetValueOrDefault(s.ArtistId, "");
            if (list.Count > 1)
            {
                foreach (var (s, _) in list) plan.Ambiguous.Add(new Unlinked(s.Id, s.Title, artistOf(s), s.CutId, "the same file also fits another song"));
                continue;
            }
            var (song, how) = list[0];
            if (held.Contains(AudioPaths.NormalizePathKey(file))) { plan.Ambiguous.Add(new Unlinked(song.Id, song.Title, artistOf(song), song.CutId, "that file is already used by another song")); continue; }
            var match = new Match(song.Id, song.Title, artistOf(song), song.CutId, file, how);
            var cut = song.CutId.Trim();
            if (how == "cut id in the file name" && (cut.Length < 5 || cut.All(char.IsAsciiDigit))) plan.NeedsReview.Add(match);   // "123" in "Track 123 live.mp3" proves little
            else plan.Matches.Add(match);
        }
        var outside = (musicFolder ?? "").Trim().Length > 0 ? plan.Matches.Concat(plan.NeedsReview).Count(m => !AudioPaths.IsUnder(m.File, musicFolder!)) : 0;
        if (outside > 0) plan.Warnings.Add($"{outside} of the files are outside the music folder set in Settings ({musicFolder}); the app may refuse to read or write them until the music folder covers them.");
        return plan;
    }

    /// <summary>Writes file_path for the planned matches (and, for the song ids given, the ones that needed review), only where the song still has none and the file is
    /// still unused. Writes to the station the plan was made for. Returns how many were written.</summary>
    public int Apply(LinkPlan plan, IEnumerable<string>? includeReviewSongIds = null)
    {
        var t = plan.Tenant ?? throw new DomainException("This plan has no station.");
        var review = (includeReviewSongIds ?? Array.Empty<string>()).ToHashSet();
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        int n = 0;
        foreach (var m in plan.Matches.Concat(plan.NeedsReview.Where(r => review.Contains(r.SongId))))
        {
            if (Db.Scalar(c, "SELECT 1 FROM songs WHERE lower(replace(file_path, char(92), '/')) = @p", new { p = AudioPaths.NormalizePathKey(m.File) }, tx) is not null) continue;
            n += Db.Execute(c, "UPDATE songs SET file_path = @p, updated_at = @now WHERE id = @id AND group_id = @g AND (file_path IS NULL OR trim(file_path) = '')",
                new { p = m.File, now = DateTime.UtcNow, id = m.SongId, g = t.GroupId }, tx);
        }
        tx.Commit();
        return n;
    }
}
