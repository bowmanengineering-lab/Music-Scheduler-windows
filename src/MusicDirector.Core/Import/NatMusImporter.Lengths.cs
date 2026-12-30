using System.Globalization;
using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Import;

/// <summary>What setting the planned break and news lengths on a station's imported clocks would do (preview) or did.</summary>
public sealed class NatMusLengthsPreview
{
    public string StationName { get; set; } = "";
    public int ClocksUpdated { get; set; }
    public int ClocksAlreadyDone { get; set; }
    public int PositionsGivenLength { get; set; }
    public int BreaksGiven { get; set; }
    public int NewsGiven { get; set; }
    public int ClocksNotInStation { get; set; }
    public List<string> Skipped { get; } = new();
    public List<string> Examples { get; } = new();
    public SortedDictionary<int, int> LengthCounts { get; } = new();
    public bool AnyChange => PositionsGivenLength > 0;

    public string Summary()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Planned break and news lengths for \"{StationName}\"");
        sb.AppendLine($"{PositionsGivenLength} positions get a length ({BreaksGiven} breaks, {NewsGiven} news) in {ClocksUpdated} clocks; {ClocksAlreadyDone} clocks already have them; {Skipped.Count} clocks left alone; {ClocksNotInStation} of the backup's clocks are not in this station.");
        if (LengthCounts.Count > 0) sb.AppendLine("Lengths: " + string.Join(", ", LengthCounts.OrderByDescending(kv => kv.Value).Take(8).Select(kv => $"{kv.Key / 60}:{kv.Key % 60:00} x{kv.Value}")));
        return sb.ToString().TrimEnd();
    }
}

public sealed partial class NatMusImporter
{
    /// <summary>What <see cref="ApplyLengths"/> would do. Nothing is written.</summary>
    public NatMusLengthsPreview PreviewLengths(INatMusSource source, Tenant target, CancellationToken ct = default) => RunLengths(source, target, dryRun: true, ct);

    /// <summary>One-time retrofit for a station imported before the clocks carried planned lengths: reads the backup again and sets the length of each break and news position that came from the
    /// import. Only clocks that are still as the import made them are touched (same positions; no length set, or the same one), so nothing edited in the app changes. Idempotent; one transaction;
    /// refused for a station without an import record.</summary>
    public NatMusLengthsPreview ApplyLengths(INatMusSource source, Tenant target, CancellationToken ct = default) => RunLengths(source, target, dryRun: false, ct);

    private NatMusLengthsPreview RunLengths(INatMusSource source, Tenant target, bool dryRun, CancellationToken ct)
    {
        try
        {
            var plan = BuildPlan(source, new NatMusOptions { OwnLibrary = true, HistoryDays = 0 }, ct);
            var rep = new NatMusLengthsPreview();
            using var c = _db.Open();
            Db.Execute(c, "PRAGMA busy_timeout=" + BusyTimeoutMs.ToString(CultureInfo.InvariantCulture));
            using var tx = c.BeginTransaction(deferred: false);
            var st = Db.QueryOne<Station>(c, "SELECT * FROM stations WHERE id = @id", new { id = target.StationId }, tx) ?? throw new DomainException("That station does not exist.");
            var groupId = StationService.GroupOf(c, st.Id);
            if (groupId is null || groupId != target.GroupId) throw new DomainException("That station is not in the group being worked on; this never touches another group's data.");
            rep.StationName = st.Name;
            var marker = ReadMarker(c, tx, st.Id) ?? throw new DomainException("This station has no Natural Music import record, so there is no telling which of its clocks came from the import. Use \"Update\" first, or import again.");
            if (marker.SourceStationCall.Length > 0 && plan.StationCall.Length > 0 && !marker.SourceStationCall.Equals(plan.StationCall, StringComparison.OrdinalIgnoreCase))
                throw new DomainException($"This backup is from station \"{plan.StationCall}\", but \"{st.Name}\" was imported from \"{marker.SourceStationCall}\".");
            var clockKeys = new Dictionary<string, (string Id, string Local, string? Snapshot)>();
            var catKeys = new Dictionary<string, string>();
            foreach (var r in Db.Rows(c, "SELECT id, entity, external_id, local_id, snapshot FROM import_keys WHERE station_id = @s AND entity IN ('clock', 'category')", new { s = st.Id }, tx))
            {
                if (r[1]!.ToString() == "clock") clockKeys[r[2]!.ToString()!] = (r[0]!.ToString()!, r[3]!.ToString()!, r[4]?.ToString());
                else catKeys[r[2]!.ToString()!] = r[3]!.ToString()!;
            }
            var localCats = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g", new { g = groupId }, tx);
            string? LocalCat(Category planCat)
            {
                var code = plan.CategoryKey[planCat];
                if (catKeys.TryGetValue(code, out var id) && localCats.Any(x => x.Id == id)) return id;
                return localCats.FirstOrDefault(x => x.ShortCode.Equals(planCat.ShortCode, StringComparison.OrdinalIgnoreCase))?.Id;
            }
            var planCatLocal = plan.Categories.ToDictionary(x => x.Id, LocalCat);
            var codes = localCats.ToDictionary(x => x.Id, x => x.ShortCode);
            string Code(string? id) => id is not null && codes.TryGetValue(id, out var sc) ? sc : "";
            var clocks = ClockService.LoadClocks(c, st.Id, null, tx).ToDictionary(x => x.Id);
            foreach (var pcl in plan.Clocks)
            {
                ct.ThrowIfCancellationRequested();
                var ext = plan.ClockKey[pcl];
                if (!clockKeys.TryGetValue(ext, out var key) || !clocks.TryGetValue(key.Local, out var local)) { rep.ClocksNotInStation++; continue; }
                var pp = pcl.Positions.OrderBy(p => p.OrderIndex).ToList(); var lp = local.Positions.OrderBy(p => p.OrderIndex).ToList();
                bool same = pp.Count == lp.Count && pp.Zip(lp).All(z => z.First.PositionType == z.Second.PositionType && z.First.OffsetSeconds == z.Second.OffsetSeconds
                                                                       && (z.First.CategoryId is null ? z.Second.CategoryId is null : planCatLocal.GetValueOrDefault(z.First.CategoryId) == z.Second.CategoryId));
                if (!same) { rep.Skipped.Add($"{local.Name}: its positions are not the ones the import made (changed in the app, or the backup changed it); left alone"); continue; }
                // a length somebody already set that is neither the planned one nor what an earlier build's cap made of it means the clock was worked on: leave the whole clock
                bool Ours(int i, ClockPosition lpos) => lpos.BreakDurationMs == 0 || lpos.BreakDurationMs == pp[i].BreakDurationMs || (NatMusImporter.OldCappedSeconds(pp, i) is { } old && lpos.BreakDurationMs == old * 1000);
                if (lp.Select((x, i) => !Ours(i, x)).Any(bad => bad)) { rep.Skipped.Add($"{local.Name}: a length was set in the app; left alone"); continue; }
                var todo = pp.Zip(lp).Where(z => z.First.BreakDurationMs > 0 && z.Second.BreakDurationMs != z.First.BreakDurationMs).ToList();
                if (todo.Count == 0) { rep.ClocksAlreadyDone++; continue; }
                var before = Hash(ClockSig(local, Code));
                foreach (var (planPos, localPos) in todo)
                {
                    localPos.BreakDurationMs = planPos.BreakDurationMs;
                    if (planPos.PositionType == "news") { localPos.IsBreak = true; rep.NewsGiven++; } else rep.BreaksGiven++;
                    rep.PositionsGivenLength++;
                    var sec = planPos.BreakDurationMs / 1000; rep.LengthCounts[sec] = rep.LengthCounts.GetValueOrDefault(sec) + 1;
                    if (rep.Examples.Count < 12) rep.Examples.Add($"{local.Name}: {localPos.PositionType} at {localPos.OffsetSeconds / 60}:{localPos.OffsetSeconds % 60:00} -> {sec / 60}:{sec % 60:00}");
                    Db.Update(c, localPos, tx);
                }
                rep.ClocksUpdated++;
                // the record of what was imported follows, so a later update does not take the new lengths for an edit
                if (key.Snapshot == before) Db.Execute(c, "UPDATE import_keys SET snapshot = @snap WHERE id = @id", new { snap = Hash(ClockSig(local, Code)), id = key.Id }, tx);
            }
            if (dryRun) tx.Rollback(); else tx.Commit();
            return rep;
        }
        catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6 or 517)
        {
            throw new DomainException("The database is busy (another part of the program or another copy is writing to it). Nothing was changed; try again in a moment.");
        }
    }
}
