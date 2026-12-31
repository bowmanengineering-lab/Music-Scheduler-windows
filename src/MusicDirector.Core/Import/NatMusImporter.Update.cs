using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Import;

public sealed class NatMusUpdateOptions
{
    /// <summary>Plays of the last n days before the newest play in the backup are added, always only those after the newest play already recorded. 0 = no window: every play after
    /// the newest one already recorded (nothing when none is recorded yet).</summary>
    public int HistoryDays { get; set; } = 90;
    /// <summary>Replace the clocks and week grids the import made, as long as they have not been changed in the app.</summary>
    public bool ReimportClocks { get; set; }
    /// <summary>Replace the imported rules with the backup's, as long as they have not been changed in the app; rules a person added are kept.</summary>
    public bool ReimportRules { get; set; }
    /// <summary>Switch off songs of this station's import that the newer backup no longer has (never deleted).</summary>
    public bool SwitchOffMissing { get; set; }
    /// <summary>The backup is from another station than the one the station was imported from, and that is meant.</summary>
    public bool AllowDifferentStation { get; set; }
}

/// <summary>What an update would do (preview) or did (update): counts, with a few examples.</summary>
public sealed class NatMusUpdatePreview
{
    public string StationName { get; set; } = "";
    public bool HasMarker { get; set; }
    public string MarkerText { get; set; } = "";
    public string BackupStationCall { get; set; } = "";
    public string BackupDate { get; set; } = "";
    public string MarkerStationCall { get; set; } = "";
    public bool OlderBackup { get; set; }
    /// <summary>No snapshots of what was imported exist for this station's songs: the first update only fills blank fields and records them.</summary>
    public bool Legacy { get; set; }
    public int SongsAdded { get; set; }
    public int SongsChanged { get; set; }
    public int SongsKeptChangedInApp { get; set; }
    public int MatchedByKey { get; set; }
    public int MatchedByCutId { get; set; }
    public int MatchedByTitle { get; set; }
    public SortedDictionary<string, int> FieldChanges { get; } = new();
    public SortedDictionary<string, int> FieldsKept { get; } = new();
    public List<string> Examples { get; } = new();
    public int SongsNotInBackup { get; set; }
    public int SongsSwitchedOff { get; set; }
    public List<string> NotInBackup { get; } = new();
    public List<string> SwitchOffSkipped { get; } = new();
    public int SongsDeletedInApp { get; set; }
    public List<string> DeletedInApp { get; } = new();
    public int ArtistsAdded { get; set; }
    public int ArtistsChanged { get; set; }
    public int ArtistLinksAdded { get; set; }
    public int CategoriesAdded { get; set; }
    public int CategoriesChanged { get; set; }
    public int PlaysToAdd { get; set; }
    public int PlaysSkipped { get; set; }
    public bool ClocksReplaced { get; set; }
    public int ClocksNew { get; set; }
    public int WeekGridsNew { get; set; }
    /// <summary>Dated assignments added for the backup's dated setups (already-present ones are not counted), and how many of those are already over.</summary>
    public int GridDatesNew { get; set; }
    public int GridDatesPast { get; set; }
    public bool ClocksSame { get; set; }
    public List<string> ClocksKept { get; } = new();
    public int LogEntriesUnlinked { get; set; }
    public bool RulesReplaced { get; set; }
    public int RulesNew { get; set; }
    public int RulesKept { get; set; }
    public bool RulesSame { get; set; }
    public List<string> RulesKeptEdited { get; } = new();
    public int KeysRecorded { get; set; }
    public List<string> Warnings { get; } = new();

    /// <summary>Whether anything of the station's data changes (the bookkeeping of import keys alone does not count).</summary>
    public bool AnyChange => SongsAdded + SongsChanged + SongsSwitchedOff + ArtistsAdded + ArtistsChanged + ArtistLinksAdded + CategoriesAdded + CategoriesChanged + PlaysToAdd > 0
                             || ClocksReplaced || RulesReplaced || GridDatesNew > 0;

    public string Summary()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Backup: station {(BackupStationCall.Length > 0 ? BackupStationCall : "?")}, dated {(BackupDate.Length > 0 ? BackupDate : "?")}");
        sb.AppendLine($"Update of \"{StationName}\"" + (HasMarker ? $"  ({MarkerText})" : "  (no import record)"));
        if (OlderBackup) sb.AppendLine("WARNING: this backup is OLDER than the one the station was last imported from or updated with.");
        if (Legacy) sb.AppendLine("This station has no record of what was imported: this first update only fills fields that are blank and records what it imported; later updates then apply changes to fields you have not touched.");
        sb.AppendLine($"Songs: {SongsAdded} added, {SongsChanged} changed, {SongsKeptChangedInApp} with fields kept (changed in the app, or already filled), {SongsNotInBackup} not in the backup any more" + (SongsSwitchedOff > 0 ? $" ({SongsSwitchedOff} switched off)" : " (kept)") + (SongsDeletedInApp > 0 ? $", {SongsDeletedInApp} deleted in the app, not restored" : ""));
        sb.AppendLine($"Matched songs by: import key {MatchedByKey}, cut id {MatchedByCutId}, artist and title {MatchedByTitle}");
        if (FieldChanges.Count > 0) sb.AppendLine("Fields changed: " + string.Join(", ", FieldChanges.Select(kv => $"{kv.Key} {kv.Value}")));
        if (FieldsKept.Count > 0) sb.AppendLine("Fields kept: " + string.Join(", ", FieldsKept.Select(kv => $"{kv.Key} {kv.Value}")));
        sb.AppendLine($"Artists: {ArtistsAdded} added, {ArtistsChanged} changed, {ArtistLinksAdded} links added. Categories: {CategoriesAdded} added, {CategoriesChanged} changed");
        sb.AppendLine($"Plays to add: {PlaysToAdd}" + (PlaysSkipped > 0 ? $" ({PlaysSkipped} already recorded, older than the newest recorded play, or for songs that are not in the library)" : ""));
        sb.AppendLine("Clocks and week grids: " + (ClocksReplaced ? $"updated ({ClocksNew} clocks, {WeekGridsNew} grids); {LogEntriesUnlinked} existing log entries lose their clock link" : ClocksSame ? "the same as the backup's" : "not touched") + (ClocksKept.Count > 0 ? $"; {ClocksKept.Count} kept as they are (see below)" : "") + (GridDatesNew > 0 ? $"; {GridDatesNew} dated assignments added ({GridDatesPast} already over)" : ""));
        sb.AppendLine("Rules: " + (RulesReplaced ? $"imported rules replaced ({RulesNew} from the backup, {RulesKept} of your own kept)" : RulesSame ? "the same as the backup's" : "not touched") + (RulesKeptEdited.Count > 0 ? $"; {RulesKeptEdited.Count} imported rules kept because they were changed in the app" : ""));
        return sb.ToString().TrimEnd();
    }
}

public sealed record NatMusMarker(string StationId, string SourceName, string SourceStationCall, string BackupDate, DateTime? ImportedAt, DateTime? LastUpdatedAt)
{
    public string Text => $"imported from {SourceName}{(SourceStationCall.Length > 0 ? $" (station {SourceStationCall})" : "")}{(BackupDate.Length > 0 ? $", backup of {BackupDate}" : "")}" + (LastUpdatedAt is { } u ? $", last updated {u.ToLocalTime():yyyy-MM-dd}" : "");
}

public sealed partial class NatMusImporter
{
    public const string Kind = "natural-music";
    private const string ImportedNotePrefix = "Imported song ";
    private const string OldImportedNotePrefix = "Natural Music song ";   // what stations imported before the wording changed carry

    // ── markers and keys ──────────────────────────────────────────────────────

    public NatMusMarker? GetMarker(string stationId)
    {
        using var c = _db.Open();
        return ReadMarker(c, null, stationId);
    }

    private static NatMusMarker? ReadMarker(SqliteConnection c, SqliteTransaction? tx, string stationId)
    {
        var r = Db.Rows(c, "SELECT source_name, source_station_call, backup_date, imported_at, last_updated_at FROM import_sources WHERE station_id = @s AND kind = @k", new { s = stationId, k = Kind }, tx).FirstOrDefault();
        return r is null ? null : new NatMusMarker(stationId, r[0]?.ToString() ?? "", r[1]?.ToString() ?? "", Db.ParseDateTime(r[2]) is { } b ? b.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "", Db.ParseDateTime(r[3]), Db.ParseDateTime(r[4]));
    }

    private static string J(object v) => JsonSerializer.Serialize(v, v.GetType(), Db.JsonOptions);

    internal static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32];

    private static readonly (string Name, Func<Song, string> Get, Action<Song, Song> Set)[] SongFields =
    {
        ("title", s => s.Title, (d, n) => d.Title = n.Title),
        ("artist", s => s.ArtistId, (d, n) => d.ArtistId = n.ArtistId),
        ("other artists", s => J(s.SecondaryArtistIds), (d, n) => d.SecondaryArtistIds = n.SecondaryArtistIds.ToList()),
        ("category", s => s.CategoryId, (d, n) => d.CategoryId = n.CategoryId),
        ("cut id", s => s.CutId, (d, n) => d.CutId = n.CutId),
        ("album", s => s.Album, (d, n) => d.Album = n.Album),
        ("length", s => s.DurationMs.ToString(CultureInfo.InvariantCulture), (d, n) => d.DurationMs = n.DurationMs),
        ("intro", s => s.IntroDurationMs?.ToString(CultureInfo.InvariantCulture) ?? "", (d, n) => d.IntroDurationMs = n.IntroDurationMs),
        ("year", s => s.ReleaseYear.ToString(CultureInfo.InvariantCulture), (d, n) => d.ReleaseYear = n.ReleaseYear),
        ("decade", s => s.Decade, (d, n) => d.Decade = n.Decade),
        ("genre", s => s.Genre, (d, n) => d.Genre = n.Genre),
        ("tempo", s => s.Tempo, (d, n) => d.Tempo = n.Tempo),
        ("mood", s => s.Mood, (d, n) => d.Mood = n.Mood),
        ("energy", s => s.Energy.ToString(CultureInfo.InvariantCulture), (d, n) => d.Energy = n.Energy),
        ("gender", s => s.Gender, (d, n) => d.Gender = n.Gender),
        ("keywords", s => J(s.Keywords), (d, n) => d.Keywords = n.Keywords.ToList()),
        ("daypart limits", s => J(s.DaypartRestrictions), (d, n) => d.DaypartRestrictions = n.DaypartRestrictions.Select(x => new DaypartRestriction { Day = x.Day, Hour = x.Hour }).ToList()),
        ("active", s => s.IsActive ? "1" : "0", (d, n) => d.IsActive = n.IsActive),
        ("notes", s => s.Notes, (d, n) => d.Notes = n.Notes),
    };   // not the entry date: a song without one gets "now" when planned, which would differ on every run

    private static readonly (string Name, Func<Category, string> Get, Action<Category, Category> Set)[] CategoryFields =
    {
        ("name", c => c.Name, (d, n) => d.Name = n.Name),
        ("pass order", c => c.SchedulingOrder.ToString(CultureInfo.InvariantCulture), (d, n) => d.SchedulingOrder = n.SchedulingOrder),
        ("rest", c => c.RestPeriodMinutes.ToString(CultureInfo.InvariantCulture), (d, n) => d.RestPeriodMinutes = n.RestPeriodMinutes),
        ("active", c => c.IsActive ? "1" : "0", (d, n) => d.IsActive = n.IsActive),
        ("notes", c => c.Notes, (d, n) => d.Notes = n.Notes),
    };

    /// <summary>Fields that something deliberately set to 0, off or empty may hold, and that a record-less update therefore never touches.</summary>
    private static readonly HashSet<string> NeverFilled = new() { "active", "pass order", "rest", "energy", "tempo", "mood", "gender", "name", "category", "artist", "title" };

    /// <summary>With no record of what an import wrote, a field is filled only if it is empty: "", "[]" or "null"; a year or length of 0 counts as empty, no other 0 and no flag does.</summary>
    private static bool LegacyMayFill(string field, string cur, string neu)
    {
        if (NeverFilled.Contains(field)) return false;
        bool Empty(string v) => v is "" or "[]" or "null" || (v == "0" && field is "year" or "length");
        return Empty(cur) && !Empty(neu);
    }

    private static string SongSnap(Song s) => J(SongFields.ToDictionary(f => f.Name, f => f.Get(s)));
    private static string CategorySnap(Category c) => J(CategoryFields.ToDictionary(f => f.Name, f => f.Get(c)));
    private static string ArtistSnap(Artist a) => J(new Dictionary<string, string> { ["notes"] = a.Notes });

    private static Dictionary<string, string>? ParseSnap(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json); } catch (JsonException) { return null; }
    }

    private static T Copy<T>(T src) where T : new()
    {
        var dst = new T();
        foreach (var p in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)) if (p.CanRead && p.CanWrite) p.SetValue(dst, p.GetValue(src));
        return dst;
    }

    internal static string ClockSig(Clock c, Func<string?, string> code)
        => c.Name + ":" + string.Join(",", c.Positions.OrderBy(p => p.OrderIndex).Select(p => $"{p.PositionType}/{code(p.CategoryId)}/{p.OffsetSeconds}" + (p.BreakDurationMs > 0 ? "/d" + p.BreakDurationMs : "")));   // a duration is part of the signature only when there is one, so the signature of a clock imported before durations existed is unchanged and still matches the record of what was imported

    private static string GridSig(WeekGrid g, Func<string?, string> clockName)
        => $"{g.Name}:{g.IsDefault}:{g.IsHoliday}:{string.Join(",", g.Slots.Select(clockName))}";

    /// <summary>A rule's identity for "was it changed since the import": its JSON with the keys sorted and without the priority (the Rules page renumbers priorities when it saves).</summary>
    private static string RuleCanon(JsonObject r)
    {
        var sb = new StringBuilder();
        foreach (var kv in r.Where(kv => kv.Key != "priority").OrderBy(kv => kv.Key, StringComparer.Ordinal)) sb.Append(kv.Key).Append('=').Append(kv.Value?.ToJsonString() ?? "null").Append(';');
        return sb.ToString();
    }

    private static string RuleSig(JsonObject r)
    {
        var o = new JsonObject();
        foreach (var k in new[] { "type", "attr", "value", "to", "is_hard" }) if (r[k] is { } v) o[k] = v.DeepClone();
        return RuleCanon(o);
    }

    /// <summary>What an import records so a later backup can be applied to the same station: where it came from, and per row the Natural Music id with a snapshot of what was imported.</summary>
    private void WriteImportMarker(SqliteConnection c, SqliteTransaction tx, string stationId, Plan plan, Dictionary<string, string> artistRemap, INatMusSource source)
    {
        var now = DateTime.UtcNow;
        Db.Execute(c, "INSERT INTO import_sources (id, station_id, kind, source_name, source_station_call, backup_date, imported_at, last_updated_at) VALUES (@id, @s, @k, @n, @call, @b, @now, NULL)",
            new { id = Guid.NewGuid().ToString(), s = stationId, k = Kind, n = source.SourceName, call = plan.StationCall, b = Date(plan.BackupDate), now }, tx);
        void Key(string entity, string ext, string local, string? snap) =>
            Db.Execute(c, "INSERT OR IGNORE INTO import_keys (id, station_id, entity, external_id, local_id, snapshot, origin) VALUES (@id, @s, @e, @x, @l, @snap, 'import')",
                new { id = Guid.NewGuid().ToString(), s = stationId, e = entity, x = ext, l = local, snap }, tx);
        foreach (var (cat, code) in plan.CategoryKey) Key("category", code, cat.Id, CategorySnap(cat));
        foreach (var (a, ids) in plan.ArtistKeys)
        {
            var remapped = artistRemap.TryGetValue(a.Id, out var existing);
            foreach (var id in ids) Key("artist", id, remapped ? existing! : a.Id, remapped ? null : ArtistSnap(a));   // an artist that was already in the shared library is not ours to edit: no snapshot
        }
        foreach (var (song, id) in plan.SongKey) Key("song", id, song.Id, SongSnap(song));
        var codeOf = plan.Categories.ToDictionary(x => x.Id, x => x.ShortCode);
        string Code(string? id) => id is not null && codeOf.TryGetValue(id, out var sc) ? sc : "";
        foreach (var (clock, id) in plan.ClockKey) Key("clock", id, clock.Id, Hash(ClockSig(clock, Code)));
        var clockNames = plan.Clocks.ToDictionary(x => x.Id, x => x.Name);
        foreach (var g in plan.Grids) Key("grid", g.Name, g.Id, Hash(GridSig(g, s => s is not null && clockNames.TryGetValue(s, out var n) ? n : "")));
        foreach (var r in plan.Rules.OfType<JsonObject>()) Key("rule", Rule.Str(r, "id"), Rule.Str(r, "id"), Hash(RuleCanon(r)));
    }

    // ── update ────────────────────────────────────────────────────────────────

    /// <summary>What applying a newer backup to <paramref name="target"/> would do. Nothing is written (the work is done in a transaction that is rolled back).</summary>
    public NatMusUpdatePreview PreviewUpdate(INatMusSource source, Tenant target, NatMusUpdateOptions options, CancellationToken ct = default)
        => RunUpdate(source, target, options, dryRun: true, null, ct);

    /// <summary>Applies a newer backup to a station that was imported from an older one, in one transaction (any failure or cancel leaves nothing changed). Songs, artists and categories
    /// are added; a field of an existing song changes only if the app's value is still what the last import wrote; songs the backup no longer has are kept (or switched off if asked).
    /// Clocks, week grids and rules are left alone unless asked for, and then only the imported ones that have not been changed in the app are replaced.</summary>
    public NatMusUpdatePreview Update(INatMusSource source, Tenant target, NatMusUpdateOptions options, IProgress<string>? progress = null, CancellationToken ct = default)
        => RunUpdate(source, target, options, dryRun: false, progress, ct);

    /// <summary>How long an update waits for another writer before it says the database is busy.</summary>
    public int BusyTimeoutMs { get; set; } = 30000;

    private sealed record KeyRow(string Id, string Local, string? Snapshot, string? Origin);

    private static string Norm(string s) => new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    private static bool JunkCut(string cut) { var c = cut.Trim(); return c.Length < 3 || c.All(ch => ch is 'x' or 'X'); }
    private static bool Similar(string a, string b) => a.Length > 0 && b.Length > 0 && (a == b || (a.Length >= 4 && b.Length >= 4 && (a.Contains(b) || b.Contains(a))));

    private NatMusUpdatePreview RunUpdate(INatMusSource source, Tenant target, NatMusUpdateOptions o, bool dryRun, IProgress<string>? progress, CancellationToken ct)
    {
        try { return RunUpdateCore(source, target, o, dryRun, progress, ct); }
        catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6 or 517)   // BUSY, LOCKED, BUSY_SNAPSHOT
        {
            throw new DomainException("The database is busy (another part of the program or another copy is writing to it). Nothing was changed; try again in a moment.");
        }
    }

    private NatMusUpdatePreview RunUpdateCore(INatMusSource source, Tenant target, NatMusUpdateOptions o, bool dryRun, IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report("Reading the backup...");
        // the plays are read after the newest one already recorded: with no window asked for, everything after that, and nothing at all when none is recorded yet
        DateTime? watermark;
        using (var c0 = _db.Open())
            watermark = Db.Scalar(c0, "SELECT MAX(played_at) FROM air_extras WHERE station_id = @s AND source = @src", new { s = target.StationId, src = HistorySource }) is { } mx ? Db.ParseDateTime(mx) : null;
        int days = o.HistoryDays != 0 ? o.HistoryDays : watermark is not null ? -1 : 0;
        var plan = BuildPlan(source, new NatMusOptions { OwnLibrary = true, HistoryDays = days }, ct);
        var rep = new NatMusUpdatePreview { BackupStationCall = plan.StationCall, BackupDate = Date(plan.BackupDate) is { } bd ? bd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "" };
        rep.Warnings.AddRange(plan.Report.Warnings.Where(w => !w.StartsWith("The station will be created", StringComparison.Ordinal)));
        using var c = _db.Open();
        Db.Execute(c, "PRAGMA busy_timeout=" + BusyTimeoutMs.ToString(CultureInfo.InvariantCulture));
        using var tx = c.BeginTransaction(deferred: false);   // IMMEDIATE: the write lock is taken now, so a later BUSY cannot come in the middle
        var st = Db.QueryOne<Station>(c, "SELECT * FROM stations WHERE id = @id", new { id = target.StationId }, tx) ?? throw new DomainException("That station does not exist.");
        var groupId = StationService.GroupOf(c, st.Id);
        if (groupId is null || groupId != target.GroupId) throw new DomainException("That station is not in the group being worked on; an update never touches another group's data.");
        rep.StationName = st.Name;
        var marker = ReadMarker(c, tx, st.Id);
        rep.HasMarker = marker is not null; rep.MarkerText = marker?.Text ?? ""; rep.MarkerStationCall = marker?.SourceStationCall ?? "";
        if (marker is not null && marker.SourceStationCall.Length > 0 && plan.StationCall.Length > 0 && !marker.SourceStationCall.Equals(plan.StationCall, StringComparison.OrdinalIgnoreCase))
        {
            if (!o.AllowDifferentStation)
                throw new DomainException($"This backup is from station \"{plan.StationCall}\", but \"{st.Name}\" was imported from station \"{marker.SourceStationCall}\". Applying it would mix two stations' libraries. Tick \"This backup is from a different station: update anyway\" only if that is what you want.");
            rep.Warnings.Insert(0, $"The backup is from a different station (\"{plan.StationCall}\" instead of \"{marker.SourceStationCall}\"): updating anyway, as asked.");
        }
        if (marker is not null && Date(plan.BackupDate) is { } newDate && DateTime.TryParse(marker.BackupDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var oldDate) && newDate.Date < oldDate.Date)
        {
            rep.OlderBackup = true;
            rep.Warnings.Insert(0, $"This backup ({newDate:yyyy-MM-dd}) is older than the one the station was imported from ({oldDate:yyyy-MM-dd}).");
        }
        var sid = st.Id;

        // existing import keys of this station
        var keys = new Dictionary<string, Dictionary<string, KeyRow>>();
        foreach (var r in Db.Rows(c, "SELECT id, entity, external_id, local_id, snapshot, origin FROM import_keys WHERE station_id = @s", new { s = sid }, tx))
        {
            var ent = r[1]!.ToString()!;
            if (!keys.TryGetValue(ent, out var d)) keys[ent] = d = new Dictionary<string, KeyRow>(StringComparer.Ordinal);
            d[r[2]!.ToString()!] = new KeyRow(r[0]!.ToString()!, r[3]!.ToString()!, r[4]?.ToString(), r[5]?.ToString());
        }
        Dictionary<string, KeyRow> KeysOf(string ent) => keys.TryGetValue(ent, out var d) ? d : (keys[ent] = new Dictionary<string, KeyRow>(StringComparer.Ordinal));
        void UpsertKey(string ent, string ext, string local, string? snap, string origin = "update")
        {
            var d = KeysOf(ent);
            if (d.TryGetValue(ext, out var cur))
            {
                if (cur.Local == local && cur.Snapshot == snap) return;
                Db.Execute(c, "UPDATE import_keys SET local_id = @l, snapshot = @snap WHERE id = @id", new { l = local, snap, id = cur.Id }, tx);
                d[ext] = cur with { Local = local, Snapshot = snap };
            }
            else
            {
                var id = Guid.NewGuid().ToString();
                Db.Execute(c, "INSERT INTO import_keys (id, station_id, entity, external_id, local_id, snapshot, origin) VALUES (@id, @s, @e, @x, @l, @snap, @o)", new { id, s = sid, e = ent, x = ext, l = local, snap, o = origin }, tx);
                d[ext] = new KeyRow(id, local, snap, origin);
            }
            rep.KeysRecorded++;
        }
        void DropKey(string ent, string ext) { if (KeysOf(ent).Remove(ext, out var k)) Db.Execute(c, "DELETE FROM import_keys WHERE id = @id", new { id = k.Id }, tx); }
        rep.Legacy = KeysOf("song").Values.All(k => k.Snapshot is null);

        var cats = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g ORDER BY rowid", new { g = groupId }, tx);
        var catById = cats.ToDictionary(x => x.Id);
        var arts = Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g ORDER BY rowid", new { g = groupId }, tx);
        var artById = arts.ToDictionary(x => x.Id);
        var songs = Db.Query<Song>(c, "SELECT * FROM songs WHERE group_id = @g ORDER BY rowid", new { g = groupId }, tx);
        var songById = songs.ToDictionary(x => x.Id);
        ct.ThrowIfCancellationRequested();

        // ── categories ──
        progress?.Report("Comparing categories and artists...");
        var catMap = new Dictionary<string, string>();   // plan category id -> local id
        var usedCodes = cats.Select(x => x.ShortCode.ToUpperInvariant()).ToHashSet(); var usedNames = cats.Select(x => x.Name.ToLowerInvariant()).ToHashSet();
        foreach (var pc in plan.Categories)
        {
            var code = plan.CategoryKey[pc];
            Category? local = null;
            KeysOf("category").TryGetValue(code, out var ck);
            if (ck is not null && catById.TryGetValue(ck.Local, out var byKey)) local = byKey;
            if (local is null && ck is null)   // no record (an import from before records were kept): the category code, else the name; never one that another code's record owns
            {
                var others = KeysOf("category").Select(kv => kv.Value.Local).ToHashSet();
                local = cats.FirstOrDefault(x => x.ShortCode.Equals(pc.ShortCode, StringComparison.OrdinalIgnoreCase) && !others.Contains(x.Id))
                        ?? cats.FirstOrDefault(x => Norm(x.Name) == Norm(pc.Name) && Norm(pc.Name).Length > 0 && !others.Contains(x.Id));
            }
            if (local is null)
            {
                if (usedNames.Contains(pc.Name.ToLowerInvariant())) pc.Name += " (" + (plan.StationCall.Length > 0 ? plan.StationCall : "NatMus") + ")";
                if (usedCodes.Contains(pc.ShortCode)) pc.ShortCode = FreeCode(usedCodes, pc.ShortCode);
                usedNames.Add(pc.Name.ToLowerInvariant()); usedCodes.Add(pc.ShortCode);
                pc.GroupId = groupId; Db.Insert(c, pc, tx); cats.Add(pc); catById[pc.Id] = pc;
                catMap[pc.Id] = pc.Id; rep.CategoriesAdded++;
                UpsertKey("category", code, pc.Id, CategorySnap(pc));
                continue;
            }
            catMap[pc.Id] = local.Id;
            var snap = ck is not null && ck.Local == local.Id ? ParseSnap(ck.Snapshot) : null;
            bool changed = false;
            foreach (var f in CategoryFields)
            {
                var cur = f.Get(local); var neu = f.Get(pc);
                if (cur == neu) continue;
                if (f.Name == "name" && cats.Any(x => x.Id != local.Id && x.Name.Equals(neu, StringComparison.OrdinalIgnoreCase))) continue;   // a name another category has (an import into a shared library renamed it): left as it is
                if (snap is not null ? snap.GetValueOrDefault(f.Name) == cur : LegacyMayFill(f.Name, cur, neu)) { f.Set(local, pc); changed = true; }
            }
            if (changed) { Db.Update(c, local, tx); rep.CategoriesChanged++; }
            UpsertKey("category", code, local.Id, CategorySnap(pc), "match");
        }
        string? uncat = null;
        string UncatId() => uncat ??= LibraryService.GetOrCreateUncategorized(c, groupId, tx);

        // ── artists ──
        var planLinks = plan.Artists.ToDictionary(a => a.Id, a => a.LinkedArtistIds.ToList());
        foreach (var a in plan.Artists) a.LinkedArtistIds = new List<string>();   // plan ids mean nothing in the library: links are made below from local ids
        var artMap = new Dictionary<string, string>();   // plan artist id -> local id
        var artByName = new Dictionary<string, Artist>();
        foreach (var a in arts) artByName.TryAdd(LibraryService.ArtistNameKey(a.Name), a);
        var changedArtists = new HashSet<string>();
        foreach (var pa in plan.Artists)
        {
            plan.ArtistKeys.TryGetValue(pa, out var ids); ids ??= new List<string>();
            Artist? local = null; string? foundKey = null;
            foreach (var id in ids) if (KeysOf("artist").TryGetValue(id, out var k) && artById.TryGetValue(k.Local, out var la)) { local = la; foundKey = id; break; }
            local ??= artByName.GetValueOrDefault(LibraryService.ArtistNameKey(pa.Name));
            if (local is null)
            {
                pa.GroupId = groupId; Db.Insert(c, pa, tx); arts.Add(pa); artById[pa.Id] = pa; artByName[LibraryService.ArtistNameKey(pa.Name)] = pa;
                artMap[pa.Id] = pa.Id; rep.ArtistsAdded++;
                foreach (var id in ids) UpsertKey("artist", id, pa.Id, ArtistSnap(pa));
                continue;
            }
            artMap[pa.Id] = local.Id;
            var snapRow = foundKey is null ? null : KeysOf("artist").GetValueOrDefault(foundKey);
            var snap = snapRow is not null && snapRow.Local == local.Id ? ParseSnap(snapRow.Snapshot) : null;   // no snapshot: an artist that was not made by an import is not edited
            if (snap is not null && local.Notes != pa.Notes && snap.GetValueOrDefault("notes") == local.Notes) { local.Notes = pa.Notes; changedArtists.Add(local.Id); rep.ArtistsChanged++; }
            foreach (var id in ids) UpsertKey("artist", id, local.Id, snap is not null ? ArtistSnap(pa) : KeysOf("artist").GetValueOrDefault(id)?.Snapshot, "match");
        }
        // protection links: added, two-way, from local ids, never removed
        foreach (var pa in plan.Artists)
            foreach (var pb in planLinks[pa.Id])
            {
                if (!artMap.TryGetValue(pa.Id, out var la) || !artMap.TryGetValue(pb, out var lb) || la == lb) continue;
                var a1 = artById[la]; var b1 = artById[lb];
                if (!a1.LinkedArtistIds.Contains(lb)) { a1.LinkedArtistIds.Add(lb); changedArtists.Add(la); rep.ArtistLinksAdded++; }
                if (!b1.LinkedArtistIds.Contains(la)) { b1.LinkedArtistIds.Add(la); changedArtists.Add(lb); }
            }
        foreach (var id in changedArtists) Db.Update(c, artById[id], tx);
        ct.ThrowIfCancellationRequested();

        // ── songs ──
        progress?.Report($"Comparing {plan.Songs.Count} songs...");
        var songKeys = KeysOf("song");
        var projs = new Dictionary<Song, Song>();
        foreach (var ps in plan.Songs)
        {
            var proj = Copy(ps);   // the plan song with its artist, other artists and category pointing at local rows
            proj.GroupId = groupId;
            proj.ArtistId = artMap.GetValueOrDefault(ps.ArtistId, ps.ArtistId);
            proj.SecondaryArtistIds = ps.SecondaryArtistIds.Select(x => artMap.GetValueOrDefault(x, x)).Distinct().Where(x => x != proj.ArtistId).ToList();
            proj.CategoryId = ps.CategoryId == UncategorizedMarker ? UncatId() : catMap.GetValueOrDefault(ps.CategoryId, ps.CategoryId);
            projs[ps] = proj;
        }
        var claimed = new HashSet<string>();
        var matched = new Dictionary<Song, (Song Local, string How)>();
        var deletedInApp = new HashSet<Song>();
        // pass 1: the import key only
        foreach (var ps in plan.Songs)
        {
            if (!songKeys.TryGetValue(plan.SongKey[ps], out var sk)) continue;
            if (!songById.TryGetValue(sk.Local, out var byKey)) { deletedInApp.Add(ps); continue; }   // a song you deleted in the app does not come back
            if (claimed.Add(byKey.Id)) matched[ps] = (byKey, "key");
        }
        // pass 2: cut id, then artist and title, only against songs no key owns and nobody has claimed; the first of equals, in the order they were made
        var keyedLocals = songKeys.Values.Select(k => k.Local).ToHashSet();
        string TitleKey(string artistId, string title) => (artById.TryGetValue(artistId, out var a) ? LibraryService.ArtistNameKey(a.Name) : "") + "|" + Norm(title);
        var cutIndex = new Dictionary<string, List<Song>>(StringComparer.OrdinalIgnoreCase);
        var titleIndex = new Dictionary<string, List<Song>>();
        foreach (var s in songs.Where(s => !keyedLocals.Contains(s.Id)))
        {
            if (!JunkCut(s.CutId)) { if (!cutIndex.TryGetValue(s.CutId.Trim(), out var l)) cutIndex[s.CutId.Trim()] = l = new List<Song>(); l.Add(s); }
            if (Norm(s.Title).Length > 0) { var k = TitleKey(s.ArtistId, s.Title); if (!titleIndex.TryGetValue(k, out var l2)) titleIndex[k] = l2 = new List<Song>(); l2.Add(s); }
        }
        foreach (var ps in plan.Songs.Where(p => !matched.ContainsKey(p) && !deletedInApp.Contains(p)))
        {
            var proj = projs[ps];
            Song? local = null; string how = "";
            if (!JunkCut(ps.CutId) && cutIndex.TryGetValue(ps.CutId.Trim(), out var byCut))
                local = byCut.FirstOrDefault(s => !claimed.Contains(s.Id) && (s.ArtistId == proj.ArtistId || Similar(Norm(s.Title), Norm(proj.Title))));   // a shared cut number alone is not enough
            if (local is not null) how = "cut";
            if (local is null && Norm(proj.Title).Length > 0 && titleIndex.TryGetValue(TitleKey(proj.ArtistId, proj.Title), out var byTitle)) { local = byTitle.FirstOrDefault(s => !claimed.Contains(s.Id)); if (local is not null) how = "title"; }
            if (local is not null) { claimed.Add(local.Id); matched[ps] = (local, how); }
        }
        var cutsInUse = songs.Where(s => !JunkCut(s.CutId)).Select(s => s.CutId.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var localOf = new Dictionary<string, string>();     // plan song id -> local song id
        var floors = new Dictionary<string, (int Plays, DateTime? Last)>();
        var changedSongs = new List<Song>();
        void Count(SortedDictionary<string, int> d, string k) => d[k] = d.GetValueOrDefault(k) + 1;
        foreach (var ps in plan.Songs)
        {
            var ext = plan.SongKey[ps]; var proj = projs[ps];
            if (deletedInApp.Contains(ps)) { rep.SongsDeletedInApp++; if (rep.DeletedInApp.Count < 25) rep.DeletedInApp.Add(ps.Title); continue; }
            if (!matched.TryGetValue(ps, out var m))
            {
                if (proj.CutId.Trim().Length > 0 && !cutsInUse.Add(proj.CutId.Trim())) proj.CutId = "";
                proj.AddedDate ??= DateTime.UtcNow; proj.CreatedAt = proj.UpdatedAt = DateTime.UtcNow;
                Db.Insert(c, proj, tx); songById[proj.Id] = proj; claimed.Add(proj.Id); localOf[ps.Id] = proj.Id; rep.SongsAdded++;
                floors[proj.Id] = (proj.PlayCountTotal, proj.LastScheduledAt);
                UpsertKey("song", ext, proj.Id, SongSnap(proj));
                continue;
            }
            var (local, how) = m;
            localOf[ps.Id] = local.Id;
            if (how == "key") rep.MatchedByKey++; else if (how == "cut") rep.MatchedByCutId++; else rep.MatchedByTitle++;
            songKeys.TryGetValue(ext, out var sk);
            var snap = how == "key" && sk is not null && sk.Local == local.Id ? ParseSnap(sk.Snapshot) : null;
            if (proj.CutId.Trim().Length > 0 && !proj.CutId.Equals(local.CutId, StringComparison.OrdinalIgnoreCase) && cutsInUse.Contains(proj.CutId.Trim())) proj.CutId = local.CutId;   // another song has it
            bool changed = false, kept = false;
            foreach (var f in SongFields)
            {
                var cur = f.Get(local); var neu = f.Get(proj);
                if (cur == neu) continue;
                bool apply = snap is not null ? snap.GetValueOrDefault(f.Name) == cur : LegacyMayFill(f.Name, cur, neu);   // the app's value is still what the import wrote (or, with no record, still empty)
                if (apply)
                {
                    if (rep.Examples.Count < 40 && rep.FieldChanges.GetValueOrDefault(f.Name) < 3) rep.Examples.Add($"{local.Title}: {f.Name} {Show(cur)} -> {Show(neu)}");
                    f.Set(local, proj); changed = true; Count(rep.FieldChanges, f.Name);
                    if (f.Name == "cut id") { if (cur.Trim().Length > 0) cutsInUse.Remove(cur.Trim()); if (neu.Trim().Length > 0) cutsInUse.Add(neu.Trim()); }
                }
                else { kept = true; Count(rep.FieldsKept, f.Name); }
            }
            if (kept) rep.SongsKeptChangedInApp++;
            // the counts and the last play only ever grow
            var newPlays = Math.Max(local.PlayCountTotal, proj.PlayCountTotal);
            var newLast = Later(local.LastScheduledAt, proj.LastScheduledAt); var newAired = Later(local.LastAiredAt, proj.LastAiredAt);
            if (newPlays != local.PlayCountTotal || newLast != local.LastScheduledAt || newAired != local.LastAiredAt)
            {
                local.PlayCountTotal = newPlays; local.LastScheduledAt = newLast; local.LastAiredAt = newAired; changed = true; Count(rep.FieldChanges, "play count / last played");
            }
            floors[local.Id] = (local.PlayCountTotal, local.LastScheduledAt);
            if (changed) { local.UpdatedAt = DateTime.UtcNow; changedSongs.Add(local); rep.SongsChanged++; }
            UpsertKey("song", ext, local.Id, SongSnap(proj), "match");
        }
        foreach (var s in changedSongs) Db.Update(c, s, tx);
        ct.ThrowIfCancellationRequested();

        // songs of this station's import that the backup does not have any more: kept, or switched off if asked (and only where that is safe)
        bool ownLibrary = Db.ScalarLong(c, "SELECT COUNT(*) FROM stations s JOIN markets m ON m.id = s.market_id JOIN regions r ON r.id = m.region_id WHERE r.group_id = @g", new { g = groupId }, tx) == 1;
        var keyOfLocal = songKeys.Values.GroupBy(k => k.Local).ToDictionary(g => g.Key, g => g.First());
        var today = Db.FormatDate(DateOnly.FromDateTime(DateTime.Today));
        foreach (var s in songs.Where(s => !claimed.Contains(s.Id)))
        {
            keyOfLocal.TryGetValue(s.Id, out var key);
            bool legacyNote = key is null && ownLibrary && (s.Notes.StartsWith(ImportedNotePrefix, StringComparison.Ordinal) || s.Notes.StartsWith(OldImportedNotePrefix, StringComparison.Ordinal));
            if (key is null && !legacyNote) continue;
            rep.SongsNotInBackup++;
            if (rep.NotInBackup.Count < 25) rep.NotInBackup.Add(s.Title);
            if (!o.SwitchOffMissing || !s.IsActive) continue;
            string? skip = null;
            if (key is not null && key.Origin == "match") skip = "it was matched to the backup later, not made by the import";
            else if (Db.Scalar(c, "SELECT 1 FROM import_keys WHERE entity = 'song' AND local_id = @id AND station_id <> @s LIMIT 1", new { id = s.Id, s = sid }, tx) is not null
                     || Db.Scalar(c, "SELECT 1 FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id WHERE e.song_id = @id AND l.station_id <> @s LIMIT 1", new { id = s.Id, s = sid }, tx) is not null
                     || Db.Scalar(c, "SELECT 1 FROM air_extras WHERE song_id = @id AND station_id <> @s LIMIT 1", new { id = s.Id, s = sid }, tx) is not null) skip = "another station uses it";
            else if (Db.Scalar(c, "SELECT 1 FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id WHERE e.song_id = @id AND l.station_id = @s AND l.schedule_date >= @today LIMIT 1", new { id = s.Id, s = sid, today }, tx) is not null) skip = "it is in a schedule from today on";
            if (skip is not null) { rep.SwitchOffSkipped.Add($"{s.Title}: not switched off, {skip}"); continue; }
            Db.Execute(c, "UPDATE songs SET is_active = 0, updated_at = @now WHERE id = @id", new { now = DateTime.UtcNow, id = s.Id }, tx); rep.SongsSwitchedOff++;
        }

        // ── plays ──
        if (days != 0 && plan.History.Count > 0)
        {
            progress?.Report($"Adding plays ({plan.History.Count} in the window)...");
            var added = new HashSet<string>();
            using var dup = Db.Cmd(c, "SELECT 1 FROM air_extras WHERE station_id = @s AND song_id = @song AND played_at >= @lo AND played_at <= @hi", null, tx);
            var pSong = dup.Parameters.Add("@song", SqliteType.Text); var pLo = dup.Parameters.Add("@lo", SqliteType.Text); var pHi = dup.Parameters.Add("@hi", SqliteType.Text);
            dup.Parameters.AddWithValue("@s", sid);
            using var dupLog = Db.Cmd(c, "SELECT 1 FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id WHERE l.station_id = @s AND e.song_id = @song AND (e.air_status = 'played' OR e.played_at IS NOT NULL) AND COALESCE(e.air_status, '') <> 'missed' AND COALESCE(e.played_at, e.scheduled_time) >= @lo AND COALESCE(e.played_at, e.scheduled_time) <= @hi", null, tx);
            var lSong = dupLog.Parameters.Add("@song", SqliteType.Text); var lLo = dupLog.Parameters.Add("@lo", SqliteType.Text); var lHi = dupLog.Parameters.Add("@hi", SqliteType.Text);
            dupLog.Parameters.AddWithValue("@s", sid);
            using var ins = Db.Cmd(c, "INSERT OR IGNORE INTO air_extras (id, station_id, song_id, played_at, source, created_at) VALUES (@id, @s, @song, @at, @src, @now)", null, tx);
            var iId = ins.Parameters.Add("@id", SqliteType.Text); var iSong = ins.Parameters.Add("@song", SqliteType.Text); var iAt = ins.Parameters.Add("@at", SqliteType.Text);
            ins.Parameters.AddWithValue("@s", sid); ins.Parameters.AddWithValue("@src", HistorySource); ins.Parameters.AddWithValue("@now", Db.FormatDateTime(DateTime.UtcNow));
            int n = 0;
            var latest = DateTime.Now.AddDays(1);   // a play dated after tomorrow is a typo, not a play (the plan already dropped those with a warning)
            foreach (var (planSong, at) in plan.History)
            {
                if (!localOf.TryGetValue(planSong, out var lid) || at > latest) { rep.PlaysSkipped++; continue; }
                if (watermark is { } cut && at <= cut) { rep.PlaysSkipped++; continue; }
                var lo = Db.FormatDateTime(at - AsPlayedService.SameAiring); var hi = Db.FormatDateTime(at + AsPlayedService.SameAiring);
                pSong.Value = lid; pLo.Value = lo; pHi.Value = hi; lSong.Value = lid; lLo.Value = lo; lHi.Value = hi;
                if (dup.ExecuteScalar() is not null || dupLog.ExecuteScalar() is not null) { rep.PlaysSkipped++; continue; }   // the same airing is already recorded, by the as-played file or by a reconciled log (the same 120 seconds)
                iId.Value = Guid.NewGuid().ToString(); iSong.Value = lid; iAt.Value = Db.FormatDateTime(at);
                if (ins.ExecuteNonQuery() > 0) { rep.PlaysToAdd++; added.Add(lid); }
                if (++n % 5000 == 0) ct.ThrowIfCancellationRequested();
            }
            if (added.Count > 0)
            {
                Engine.RecomputeSongHistory(c, added, tx: tx);
                foreach (var id in added)
                    if (floors.TryGetValue(id, out var fl))   // never reduced: the song's own totals are kept when larger than what the plays recorded here add up to
                        Db.Execute(c, "UPDATE songs SET play_count_total = MAX(play_count_total, @n), last_scheduled_at = CASE WHEN last_scheduled_at IS NULL OR last_scheduled_at < @l THEN @l ELSE last_scheduled_at END WHERE id = @id", new { n = fl.Plays, l = fl.Last, id }, tx);
            }
        }
        ct.ThrowIfCancellationRequested();

        // ── clocks, week grids, rules: only when asked, and only what the import made and nobody changed ──
        if (o.ReimportClocks) ReplaceClocks(c, tx, sid, plan, catMap, rep, KeysOf, UpsertKey);
        if (o.ReimportRules) ReplaceRules(c, tx, sid, plan, rep, KeysOf, UpsertKey, DropKey);

        // ── the marker ──
        if (rep.AnyChange || marker is null)
        {
            if (marker is null)
                Db.Execute(c, "INSERT INTO import_sources (id, station_id, kind, source_name, source_station_call, backup_date, imported_at, last_updated_at) VALUES (@id, @s, @k, @n, @call, @b, @now, @now)",
                    new { id = Guid.NewGuid().ToString(), s = sid, k = Kind, n = source.SourceName, call = plan.StationCall, b = Date(plan.BackupDate), now = DateTime.UtcNow }, tx);
            else
                Db.Execute(c, "UPDATE import_sources SET source_name = @n, source_station_call = @call, backup_date = @b, last_updated_at = @now WHERE station_id = @s AND kind = @k",
                    new { n = source.SourceName, call = plan.StationCall, b = Date(plan.BackupDate), now = DateTime.UtcNow, s = sid, k = Kind }, tx);
        }
        Checkpoint?.Invoke("update");
        if (dryRun) tx.Rollback(); else tx.Commit();
        return rep;
    }

    private static string Show(string v) => v.Length == 0 ? "(empty)" : v.Length > 40 ? v[..40] + "..." : v;
    private static DateTime? Later(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;

    private delegate void KeyUpsert(string entity, string external, string local, string? snapshot, string origin = "update");

    private void ReplaceClocks(SqliteConnection c, SqliteTransaction tx, string sid, Plan plan, Dictionary<string, string> catMap, NatMusUpdatePreview rep,
        Func<string, Dictionary<string, KeyRow>> keysOf, KeyUpsert upsert)
    {
        var existing = ClockService.LoadClocks(c, sid, null, tx);
        var existingGrids = Db.Query<WeekGrid>(c, "SELECT * FROM week_grids WHERE station_id = @s", new { s = sid }, tx);
        var codes = Db.Query<Category>(c, "SELECT id, short_code FROM categories", null, tx).ToDictionary(x => x.Id, x => x.ShortCode);
        string Code(string? id) => id is not null && codes.TryGetValue(id, out var sc) ? sc : "";
        foreach (var cl in plan.Clocks) foreach (var p in cl.Positions) if (p.CategoryId is not null) p.CategoryId = catMap.GetValueOrDefault(p.CategoryId, p.CategoryId);   // the plan's categories become the library's
        var clockMap = new Dictionary<string, string>();   // plan clock id -> local clock id
        var clockKeys = keysOf("clock");
        bool touched = false;
        foreach (var pcl in plan.Clocks)
        {
            var ext = plan.ClockKey[pcl];
            var newSig = Hash(ClockSig(pcl, Code));
            clockKeys.TryGetValue(ext, out var k);
            var old = k is not null ? existing.FirstOrDefault(x => x.Id == k.Local) : existing.FirstOrDefault(x => x.Name.Equals(pcl.Name, StringComparison.OrdinalIgnoreCase));
            if (old is null)
            {
                if (k is not null) { rep.ClocksKept.Add($"{pcl.Name}: deleted in the app, not restored"); continue; }
                pcl.StationId = sid; Db.Insert(c, pcl, tx); foreach (var p in pcl.Positions) Db.Insert(c, p, tx);
                clockMap[pcl.Id] = pcl.Id; upsert("clock", ext, pcl.Id, newSig); rep.ClocksNew++; touched = true;
                continue;
            }
            clockMap[pcl.Id] = old.Id;
            var curSig = Hash(ClockSig(old, Code));
            if (curSig == newSig) { upsert("clock", ext, old.Id, newSig, "match"); continue; }
            var snap = k is not null && k.Local == old.Id ? k.Snapshot : null;
            if (snap is null) { rep.ClocksKept.Add($"{old.Name}: no record of what was imported, so it cannot be told whether you changed it; kept"); continue; }
            if (snap != curSig) { rep.ClocksKept.Add($"{old.Name}: changed in the app, kept"); continue; }
            // unchanged since the import: its positions are replaced in place (the clock keeps its id, so grids and logs still point at it, and its own rules stay)
            rep.LogEntriesUnlinked += (int)Db.ScalarLong(c, "SELECT COUNT(*) FROM schedule_entries WHERE clock_position_id IN (SELECT id FROM clock_positions WHERE clock_id = @k)", new { k = old.Id }, tx);
            Db.Execute(c, "UPDATE schedule_entries SET clock_position_id = NULL WHERE clock_position_id IN (SELECT id FROM clock_positions WHERE clock_id = @k)", new { k = old.Id }, tx);
            Db.Execute(c, "DELETE FROM clock_positions WHERE clock_id = @k", new { k = old.Id }, tx);
            foreach (var p in pcl.Positions) { p.ClockId = old.Id; Db.Insert(c, p, tx); }
            old.Name = pcl.Name; old.Description = pcl.Description; Db.Update(c, old, tx);
            upsert("clock", ext, old.Id, newSig, "match"); rep.ClocksNew++; touched = true;
        }
        // week grids
        var finalClocks = ClockService.LoadClocks(c, sid, null, tx).ToDictionary(x => x.Id, x => x.Name);
        string ClockName(string? id) => id is not null && finalClocks.TryGetValue(id, out var n) ? n : "";
        var gridKeys = keysOf("grid");
        var localGrid = new Dictionary<string, string>();   // plan grid id -> the station's grid it stands for
        foreach (var pg in plan.Grids)
        {
            pg.Slots = pg.Slots.Select(s => s is not null && clockMap.TryGetValue(s, out var l) ? l : null).ToList();
            var newSig = Hash(GridSig(pg, ClockName));
            gridKeys.TryGetValue(pg.Name, out var k);
            var old = k is not null ? existingGrids.FirstOrDefault(x => x.Id == k.Local) : existingGrids.FirstOrDefault(x => x.Name.Equals(pg.Name, StringComparison.OrdinalIgnoreCase));
            if (old is null)
            {
                if (k is not null) { rep.ClocksKept.Add($"{pg.Name} (week grid): deleted in the app, not restored"); continue; }
                pg.StationId = sid; if (pg.IsDefault && existingGrids.Any(x => x.IsDefault && x.IsHoliday == pg.IsHoliday)) pg.IsDefault = false;
                Db.Insert(c, pg, tx); upsert("grid", pg.Name, pg.Id, Hash(GridSig(pg, ClockName))); rep.WeekGridsNew++; touched = true;
                localGrid[pg.Id] = pg.Id;
                continue;
            }
            localGrid[pg.Id] = old.Id;
            var curSig = Hash(GridSig(old, ClockName));
            if (curSig == newSig) { upsert("grid", pg.Name, old.Id, newSig, "match"); continue; }
            var snap = k is not null && k.Local == old.Id ? k.Snapshot : null;
            if (snap is null) { rep.ClocksKept.Add($"{old.Name} (week grid): no record of what was imported; kept"); continue; }
            if (snap != curSig) { rep.ClocksKept.Add($"{old.Name} (week grid): changed in the app, kept"); continue; }
            old.Slots = pg.Slots; old.IsHoliday = pg.IsHoliday; if (pg.IsDefault) old.IsDefault = true; Db.Update(c, old, tx);
            upsert("grid", pg.Name, old.Id, newSig, "match"); rep.WeekGridsNew++; touched = true;
        }
        rep.ClocksReplaced = touched; rep.ClocksSame = !touched && rep.ClocksKept.Count == 0;
        foreach (var why in plan.GridDateRejects) rep.Warnings.Add(why);
        var added = AddGridDates(c, tx, sid, plan, localGrid, null);
        rep.GridDatesNew = added.Count; rep.GridDatesPast = added.Count(a => a.EndDate < DateOnly.FromDateTime(DateTime.Today));
    }

    /// <summary>A rule the import made: it carries the origin tag, has a record of its imported form, or (made before the tag existed) has one of the importer's "nm_" ids.</summary>
    internal static bool IsImportedRule(JsonObject r, ICollection<string>? recordedIds = null)
    {
        if (Rule.Str(r, "origin") == RuleOrigin) return true;
        var id = Rule.Str(r, "id");
        return id.StartsWith("nm_", StringComparison.Ordinal) || (recordedIds?.Contains(id) ?? false);
    }

    private void ReplaceRules(SqliteConnection c, SqliteTransaction tx, string sid, Plan plan, NatMusUpdatePreview rep,
        Func<string, Dictionary<string, KeyRow>> keysOf, KeyUpsert upsert, Action<string, string> dropKey)
    {
        var row = Db.QueryOne<StationRules>(c, "SELECT * FROM station_rules WHERE station_id = @s", new { s = sid }, tx);
        var existing = row?.Rules?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
        var ruleKeys = keysOf("rule");
        var neu = plan.Rules.OfType<JsonObject>().ToList();
        rep.RulesNew = neu.Count;
        // an imported rule is replaced only while it is still what the import wrote (or, with no record of that, because it is plainly the import's)
        bool Replaceable(JsonObject r)
        {
            if (!IsImportedRule(r, ruleKeys.Keys)) return false;
            if (ruleKeys.TryGetValue(Rule.Str(r, "id"), out var k) && k.Snapshot is not null && k.Snapshot != Hash(RuleCanon(r)))
            { rep.RulesKeptEdited.Add($"{Rule.Str(r, "label", Rule.Str(r, "type"))}: changed in the app, kept"); return false; }
            return true;
        }
        var queues = neu.GroupBy(RuleSig).ToDictionary(g => g.Key, g => new Queue<JsonObject>(g));
        var result = new List<JsonObject>();
        var replacedIds = new List<string>();
        int insertAt = -1;
        foreach (var r in existing)
        {
            if (!Replaceable(r))
            {
                result.Add(r);
                // an imported rule kept because it was edited stands in for the backup's rule of the same kind: that one is not added a second time
                if (IsImportedRule(r, ruleKeys.Keys) && queues.TryGetValue(RuleSig(r), out var stand) && stand.Count > 0) stand.Dequeue();
                continue;
            }
            replacedIds.Add(Rule.Str(r, "id"));
            insertAt = result.Count;
            if (queues.TryGetValue(RuleSig(r), out var q) && q.Count > 0) { result.Add((JsonObject)q.Dequeue().DeepClone()); insertAt = result.Count; }   // in the same place in the list
        }
        var left = queues.Values.SelectMany(q => q).ToList();
        if (insertAt < 0) insertAt = result.Count;
        foreach (var r in left.AsEnumerable().Reverse()) result.Insert(insertAt, (JsonObject)r.DeepClone());   // rules the old list did not have: after the last imported rule, in the backup's order
        rep.RulesKept = result.Count(r => !IsImportedRule(r, ruleKeys.Keys));
        string Show(IEnumerable<JsonObject> l) => string.Join("\n", l.Select(RuleCanon));
        if (Show(result) == Show(existing)) { rep.RulesSame = true; return; }
        var list = new JsonArray();
        foreach (var r in result) list.Add(r.DeepClone());
        if (row is null) Db.Insert(c, new StationRules { StationId = sid, StationName = sid, Rules = list }, tx);
        else { row.Rules = list; Db.Update(c, row, tx); }
        foreach (var id in replacedIds) dropKey("rule", id);
        foreach (var r in neu) if (result.Any(x => Rule.Str(x, "id") == Rule.Str(r, "id"))) upsert("rule", Rule.Str(r, "id"), Rule.Str(r, "id"), Hash(RuleCanon(r)));
        rep.RulesReplaced = true;
    }
}
