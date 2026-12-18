using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Ai;

/// <summary>Fill blank song fields: BPM and key from the audio; album, release year and gender from
/// MusicBrainz (1 request per second). Port of the enrich router.</summary>
public sealed class EnrichService
{
    public static readonly string[] AllFields = { "bpm", "key", "gender", "release_year", "album" };
    private readonly Db _db;
    private readonly SettingsService _settings;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly SemaphoreSlim MbGate = new(1, 1);
    private static DateTime _lastMbCall = DateTime.MinValue;

    static EnrichService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("MusicDirector/1.0 (local-radio-scheduler)");
        Http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public EnrichService(Db db, SettingsService settings) { _db = db; _settings = settings; }

    public sealed record EnrichResult(string SongId, Dictionary<string, object> Updated, List<string> Skipped, List<string> Errors);

    public async Task<EnrichResult> EnrichSongAsync(Tenant t, string songId, IEnumerable<string> fields, CancellationToken ct)
    {
        Song song;
        using (var c = _db.Open())
        {
            song = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id AND group_id = @g", new { id = songId, g = t.GroupId }) ?? throw new NotFoundException("Song not found");
            song.Artist = Db.QueryOne<Artist>(c, "SELECT * FROM artists WHERE id = @id", new { id = song.ArtistId });
        }
        var wanted = fields.Where(AllFields.Contains).ToHashSet();
        var updated = new Dictionary<string, object>();
        var skipped = new List<string>();
        var errors = new List<string>();
        var audioFields = new HashSet<string>();
        var mbFields = new HashSet<string>();
        foreach (var f in wanted)
        {
            switch (f)
            {
                case "bpm": if (song.Bpm == 0) audioFields.Add(f); else skipped.Add(f); break;
                case "key": if (string.IsNullOrEmpty(song.Key)) audioFields.Add(f); else skipped.Add(f); break;
                case "gender": if (string.IsNullOrEmpty(song.Gender)) mbFields.Add(f); else skipped.Add(f); break;
                case "release_year": if (song.ReleaseYear == 0) mbFields.Add(f); else skipped.Add(f); break;
                case "album": if (string.IsNullOrEmpty(song.Album)) mbFields.Add(f); else skipped.Add(f); break;
            }
        }
        if (audioFields.Count > 0)
        {
            var path = AudioPaths.ResolveAudioFile(song.FilePath, _settings.MusicFolder);
            if (path is null) errors.Add($"No audio file at '{song.FilePath}' — skipped [{string.Join(", ", audioFields.OrderBy(x => x))}]");
            else
            {
                try
                {
                    var audio = await Task.Run(() => AudioDecoder.Decode(path, 0, 90), ct);
                    var mono = audio.Mono();
                    if (audioFields.Contains("bpm"))
                    {
                        var bpm = BpmDetector.Estimate(mono, audio.SampleRate);
                        if (bpm is not null) updated["bpm"] = bpm.Value;
                        else errors.Add("BPM could not be determined");
                    }
                    if (audioFields.Contains("key"))
                    {
                        var key = KeyDetector.DetectFromAudio(mono, audio.SampleRate);
                        if (key is not null) updated["key"] = key; else errors.Add("Key could not be determined");
                    }
                }
                catch (Exception) { errors.Add("Audio analysis failed"); }
            }
        }
        if (mbFields.Count > 0)
        {
            var artistName = song.Artist?.Name ?? "";
            if (artistName.Length > 0)
            {
                var (vals, errs) = await LookupMusicBrainzAsync(song.Title, artistName, mbFields, ct);
                foreach (var kv in vals) updated[kv.Key] = kv.Value;
                errors.AddRange(errs);
            }
            else skipped.AddRange(mbFields);
        }
        if (updated.Count > 0)
        {
            using var c = _db.Open();
            foreach (var (k, v) in updated)
            {
                var col = k switch { "bpm" => "bpm", "key" => "\"key\"", "gender" => "gender", "release_year" => "release_year", "album" => "album", _ => null };
                if (col is null) continue;
                Db.Execute(c, $"UPDATE songs SET {col} = @v WHERE id = @id", new { v, id = song.Id });
                if (k == "bpm" && v is int b) Db.Execute(c, "UPDATE songs SET tempo = @t WHERE id = @id", new { t = BpmDetector.TempoLabel(b), id = song.Id });
            }
        }
        return new EnrichResult(song.Id, updated, skipped, errors);
    }

    private static async Task<JsonNode?> MbGetAsync(string path, Dictionary<string, string> query, CancellationToken ct)
    {
        await MbGate.WaitAsync(ct);
        try
        {
            var elapsed = DateTime.UtcNow - _lastMbCall;
            if (elapsed < TimeSpan.FromSeconds(1.1)) await Task.Delay(TimeSpan.FromSeconds(1.1) - elapsed, ct);
            _lastMbCall = DateTime.UtcNow;
            query["fmt"] = "json";
            var url = "https://musicbrainz.org/ws/2/" + path + "?" + string.Join("&", query.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
            using var resp = await Http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            return JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
        finally { MbGate.Release(); }
    }

    private static bool IsGreatestHits(string title)
    {
        var low = title.ToLowerInvariant();
        return new[] { "greatest hits", "best of", "collection", "anthology", "essentials", "ultimate collection", "very best" }.Any(low.Contains);
    }

    public static async Task<(Dictionary<string, object> Values, List<string> Errors)> LookupMusicBrainzAsync(string title, string artistName, HashSet<string> fields, CancellationToken ct)
    {
        var values = new Dictionary<string, object>();
        var errors = new List<string>();
        var mbFields = fields.Intersect(new[] { "album", "release_year", "gender" }).ToHashSet();
        if (mbFields.Count == 0) return (values, errors);
        var data = await MbGetAsync("recording", new Dictionary<string, string> { ["query"] = $"recording:\"{title}\" AND artist:\"{artistName}\"", ["limit"] = "10" }, ct);
        var recordings = data?["recordings"] as JsonArray;
        if (recordings is null || recordings.Count == 0) { errors.Add($"MusicBrainz: no results for '{title}' by '{artistName}'"); return (values, errors); }
        var recording = recordings[0] as JsonObject;
        if (recording is null) return (values, errors);
        if (mbFields.Contains("album") || mbFields.Contains("release_year"))
        {
            var releases = (recording["releases"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new();
            var chosen = releases
                .OrderBy(r => IsGreatestHits(r["title"]?.GetValue<string>() ?? "") ? 1 : 0)
                .ThenBy(r => r["date"]?.GetValue<string>() ?? "9999", StringComparer.Ordinal)
                .FirstOrDefault(r => !IsGreatestHits(r["title"]?.GetValue<string>() ?? ""));
            if (chosen is not null)
            {
                if (mbFields.Contains("album")) values["album"] = chosen["title"]?.GetValue<string>() ?? "";
                if (mbFields.Contains("release_year"))
                {
                    var date = chosen["date"]?.GetValue<string>() ?? "";
                    if (date.Length >= 4 && int.TryParse(date[..4], out var y)) values["release_year"] = y;
                }
            }
        }
        if (mbFields.Contains("gender"))
        {
            string? mbid = null;
            foreach (var credit in (recording["artist-credit"] as JsonArray) ?? new JsonArray())
                if (credit is JsonObject co && co["artist"] is JsonObject ao) { mbid = ao["id"]?.GetValue<string>(); break; }
            if (mbid is not null)
            {
                var artist = await MbGetAsync("artist/" + mbid, new Dictionary<string, string>(), ct);
                if (artist is not null)
                {
                    var g = (artist["gender"]?.GetValue<string>() ?? "").ToLowerInvariant();
                    var type = (artist["type"]?.GetValue<string>() ?? "").ToLowerInvariant();
                    if (type == "group") values["gender"] = "group";
                    else if (g == "male") values["gender"] = "male";
                    else if (g == "female") values["gender"] = "female";
                    else if (type is "orchestra" or "choir") values["gender"] = "group";
                }
            }
        }
        return (values, errors);
    }
}
