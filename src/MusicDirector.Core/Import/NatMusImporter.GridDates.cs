using System.Globalization;
using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Import;

/// <summary>What assigning the backup's dated setups to the station's imported grids would do (preview) or did.</summary>
public sealed class NatMusGridDatesPreview
{
    public string StationName { get; set; } = "";
    /// <summary>Setups of the backup that carry a date range.</summary>
    public int SetupsWithDates { get; set; }
    public int Added { get; set; }
    public int AddedPast { get; set; }
    public int AlreadyThere { get; set; }
    public int GridsNotInStation { get; set; }
    public List<string> Lines { get; } = new();
    public List<string> Skipped { get; } = new();
    public bool AnyChange => Added > 0;

    public string Summary()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Grid dates for \"{StationName}\"");
        sb.AppendLine(SetupsWithDates == 0
            ? "No setup in this backup carries a date range, so there is nothing to assign."
            : $"{SetupsWithDates} setups carry dates: {Added} assigned now ({AddedPast} of them already over: history, flagged old), {AlreadyThere} already assigned, {GridsNotInStation} not among this station's imported grids.");
        return sb.ToString().TrimEnd();
    }
}

public sealed partial class NatMusImporter
{
    /// <summary>Makes a dated assignment for each planned date range whose grid is in the station (planGridId -> the station's grid id), unless the station already assigns that grid to exactly those
    /// dates (whoever made it) or this range was imported before (its import_keys record, entity "gridDate": a person who removed it is not undone). Returns the ones added; the ones skipped because
    /// they were imported before and are gone are put in removed. Never changes or removes an assignment.</summary>
    private static List<GridAssignment> AddGridDates(SqliteConnection c, SqliteTransaction tx, string stationId, Plan plan, Dictionary<string, string> localGrid, List<GridDate>? removed)
    {
        var added = new List<GridAssignment>();
        foreach (var gd in plan.GridDates)
        {
            if (!localGrid.TryGetValue(gd.Grid.Id, out var gid)) continue;
            if (Db.Scalar(c, "SELECT 1 FROM grid_assignments WHERE station_id = @s AND grid_id = @g AND start_date = @a AND end_date = @b AND repeat_yearly = 0",
                    new { s = stationId, g = gid, a = Db.FormatDate(gd.Start), b = Db.FormatDate(gd.End) }, tx) is not null) continue;
            var key = GridDateKey(gd);
            if (Db.Scalar(c, "SELECT 1 FROM import_keys WHERE station_id = @s AND entity = 'gridDate' AND external_id = @x", new { s = stationId, x = key }, tx) is not null) { removed?.Add(gd); continue; }
            var a = NewAssignment(stationId, gid, gd);
            Db.Insert(c, a, tx);
            Db.Execute(c, "INSERT OR IGNORE INTO import_keys (id, station_id, entity, external_id, local_id, snapshot, origin) VALUES (@id, @s, 'gridDate', @x, @l, NULL, 'import')",
                new { id = Guid.NewGuid().ToString(), s = stationId, x = key, l = a.Id }, tx);
            added.Add(a);
        }
        return added;
    }

    /// <summary>What <see cref="ApplyGridDates"/> would do. Nothing is written.</summary>
    public NatMusGridDatesPreview PreviewGridDates(INatMusSource source, Tenant target, CancellationToken ct = default) => RunGridDates(source, target, dryRun: true, ct);

    /// <summary>One-time retrofit for a station imported before the importer read dates: reads the backup again and assigns each dated setup to the station's grid that came from it (by the import's own
    /// record of it, else by the description the importer gave the grid). Assignments made in the app are never touched and an assignment already there is not made twice, so it can be run again.
    /// One transaction; refused for a station without an import record.</summary>
    public NatMusGridDatesPreview ApplyGridDates(INatMusSource source, Tenant target, CancellationToken ct = default) => RunGridDates(source, target, dryRun: false, ct);

    private NatMusGridDatesPreview RunGridDates(INatMusSource source, Tenant target, bool dryRun, CancellationToken ct)
    {
        try
        {
            var plan = BuildPlan(source, new NatMusOptions { OwnLibrary = true, HistoryDays = 0 }, ct);
            var rep = new NatMusGridDatesPreview { SetupsWithDates = plan.GridDates.Count };
            using var c = _db.Open();
            Db.Execute(c, "PRAGMA busy_timeout=" + BusyTimeoutMs.ToString(CultureInfo.InvariantCulture));
            using var tx = c.BeginTransaction(deferred: false);
            var st = Db.QueryOne<Station>(c, "SELECT * FROM stations WHERE id = @id", new { id = target.StationId }, tx) ?? throw new DomainException("That station does not exist.");
            var groupId = StationService.GroupOf(c, st.Id);
            if (groupId is null || groupId != target.GroupId) throw new DomainException("That station is not in the group being worked on; this never touches another group's data.");
            rep.StationName = st.Name;
            var marker = ReadMarker(c, tx, st.Id) ?? throw new DomainException("This station has no Natural Music import record, so there is no telling which of its grids came from the import. Use \"Update\" first, or import again.");
            if (marker.SourceStationCall.Length > 0 && plan.StationCall.Length > 0 && !marker.SourceStationCall.Equals(plan.StationCall, StringComparison.OrdinalIgnoreCase))
                throw new DomainException($"This backup is from station \"{plan.StationCall}\", but \"{st.Name}\" was imported from \"{marker.SourceStationCall}\".");
            var grids = Db.Query<WeekGrid>(c, "SELECT * FROM week_grids WHERE station_id = @s", new { s = st.Id }, tx);
            var keys = Db.Rows(c, "SELECT external_id, local_id FROM import_keys WHERE station_id = @s AND entity = 'grid'", new { s = st.Id }, tx).ToDictionary(r => r[0]!.ToString()!, r => r[1]!.ToString()!, StringComparer.OrdinalIgnoreCase);
            var localGrid = new Dictionary<string, string>();
            foreach (var gd in plan.GridDates)
            {
                ct.ThrowIfCancellationRequested();
                var g = keys.TryGetValue(gd.Grid.Name, out var id) ? grids.FirstOrDefault(x => x.Id == id)
                    : grids.FirstOrDefault(x => x.Description == gd.Grid.Description && x.Name.Equals(gd.Grid.Name, StringComparison.OrdinalIgnoreCase));   // an import from before keys were recorded
                if (g is null) { rep.GridsNotInStation++; rep.Skipped.Add($"{gd.Grid.Name}: not among this station's imported grids; its dates are left out"); continue; }
                localGrid[gd.Grid.Id] = g.Id;
            }
            var removedInApp = new List<GridDate>();
            var added = AddGridDates(c, tx, st.Id, plan, localGrid, removedInApp);
            foreach (var why in plan.GridDateRejects) rep.Skipped.Add(why);
            var today = DateOnly.FromDateTime(DateTime.Today);
            foreach (var gd in plan.GridDates.Where(x => localGrid.ContainsKey(x.Grid.Id)))
            {
                bool isNew = added.Any(a => a.GridId == localGrid[gd.Grid.Id] && a.StartDate == gd.Start && a.EndDate == gd.End);
                bool past = gd.End < today;
                if (isNew) { rep.Added++; if (past) rep.AddedPast++; } else rep.AlreadyThere++;   // (removed ones count here too: nothing is added)
                rep.Lines.Add($"{gd.Grid.Name}: {gd.Start.ToString("MMM d, yyyy", Inv)}" + (gd.End != gd.Start ? $" - {gd.End.ToString("MMM d, yyyy", Inv)}" : "") + (past ? "  (over: history)" : "") + (isNew ? "" : removedInApp.Contains(gd) ? "  (imported before and removed in the app: not added again)" : "  (already assigned)"));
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
