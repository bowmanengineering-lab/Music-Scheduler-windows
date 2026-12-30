using MusicDirector.Core.Data;
using MusicDirector.Core.Import;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>Per-station licensing decided by the licensing server: the answers are kept on the stations (license_state) and win over the group's licensed count,
/// for that station only; a missing answer, an older server and an unknown name change nothing.</summary>
public class StationServerLicenseTests
{
    private static void SetState(TestEnv env, string stationId, string? state)
    {
        using var c = env.Db.Open();
        Db.Execute(c, "UPDATE stations SET license_state = @s WHERE id = @id", new { s = state, id = stationId });
    }

    private static string? State(TestEnv env, string stationId)
    {
        using var c = env.Db.Open();
        return Db.Scalar(c, "SELECT license_state FROM stations WHERE id = @id", new { id = stationId })?.ToString();
    }

    private static void SetLimit(TestEnv env, string groupId, int? limit)
    {
        using var c = env.Db.Open();
        Db.Execute(c, "UPDATE broadcast_groups SET licensed_stations = @n WHERE id = @g", new { n = limit, g = groupId });
    }

    [Fact]
    public void Without_a_license_state_the_group_rule_decides_as_before()
    {
        using var env = new TestEnv();
        Assert.True(StationService.IsStationLicensed(env.Db, env.T.StationId));
        SetLimit(env, env.T.GroupId, 0);
        Assert.False(StationService.IsStationLicensed(env.Db, env.T.StationId));
    }

    [Theory]
    [InlineData("licensed", null, true)]
    [InlineData("licensed", 0, true)]       // the server's yes beats a group count of 0
    [InlineData("pending", null, false)]    // and its no beats an unlimited group
    [InlineData("revoked", null, false)]
    [InlineData("pending", 5, false)]
    public void A_license_state_wins_over_the_group_rule(string state, int? limit, bool expected)
    {
        using var env = new TestEnv();
        SetLimit(env, env.T.GroupId, limit); SetState(env, env.T.StationId, state);
        Assert.Equal(expected, StationService.IsStationLicensed(env.Db, env.T.StationId));
    }

    [Fact]
    public void A_licensed_override_does_not_unlock_the_siblings_in_the_group()
    {
        using var env = new TestEnv();
        var other = env.OtherStation("Two", "TWO");
        SetLimit(env, env.T.GroupId, 0);
        SetState(env, other.StationId, "licensed");
        Assert.True(StationService.IsStationLicensed(env.Db, other.StationId));
        Assert.False(StationService.IsStationLicensed(env.Db, env.T.StationId));   // the sibling is still held by the group's count
    }

    [Fact]
    public void Decisions_are_applied_by_name_any_case_and_unknown_names_are_ignored()
    {
        using var env = new TestEnv();
        var other = env.OtherStation("Fox 99", "FOX");
        var n = StationLicensing.ApplyDecisions(env.Db, new[] { new StationLicensing.StationDecision(null, "fox 99", "authorized"), new StationLicensing.StationDecision(null, "Nobody FM", "authorized"), new StationLicensing.StationDecision(null, "Dick FM", "unknown-status") });
        Assert.Equal(1, n);
        Assert.Equal("licensed", State(env, other.StationId));
        Assert.Null(State(env, env.T.StationId));
        StationLicensing.ApplyDecisions(env.Db, new[] { new StationLicensing.StationDecision(null, "FOX 99", "revoked") });
        Assert.Equal("revoked", State(env, other.StationId));
        StationLicensing.ApplyDecisions(env.Db, new[] { new StationLicensing.StationDecision(null, "Fox 99", "pending") });
        Assert.Equal("pending", State(env, other.StationId));
        Assert.False(StationService.IsStationLicensed(env.Db, other.StationId));
    }

    [Fact]
    public void A_station_not_named_in_the_reply_is_left_alone()
    {
        using var env = new TestEnv();
        var other = env.OtherStation("Fox 99", "FOX");
        SetState(env, other.StationId, "licensed");
        StationLicensing.ApplyDecisions(env.Db, new[] { new StationLicensing.StationDecision(null, env.T.StationName, "authorized") });
        Assert.Equal("licensed", State(env, other.StationId));
    }

    [Fact]
    public void An_old_server_reply_without_stations_changes_nothing()
    {
        using var env = new TestEnv();
        SetState(env, env.T.StationId, "pending");
        var parsed = StationLicensing.ParseReplyStations("""{"status":"authorized","message":"This installation is authorized.","isNew":false}""");
        Assert.Null(parsed);
        Assert.Equal(0, StationLicensing.ApplyDecisions(env.Db, parsed));
        Assert.Equal("pending", State(env, env.T.StationId));
    }

    [Fact]
    public void The_new_reply_shape_is_parsed_and_junk_is_tolerated()
    {
        var r = StationLicensing.ParseReplyStations("""{"status":"authorized","stations":[{"name":"Dick FM","status":"authorized"},{"Name":"Fox 99","Status":"pending"},{"name":"","status":"authorized"},{"name":"X"},5,{"name":"Y","status":7}],"features":{"cloudBackup":false}}""");
        Assert.NotNull(r);
        Assert.Equal(new[] { new StationLicensing.StationDecision(null, "Dick FM", "authorized"), new StationLicensing.StationDecision(null, "Fox 99", "pending") }, r);
        Assert.Empty(StationLicensing.ParseReplyStations("""{"stations":[]}""")!);
        Assert.Null(StationLicensing.ParseReplyStations("""{"stations":"Dick FM, Fox 99"}"""));
        Assert.Null(StationLicensing.ParseReplyStations("not json"));
        Assert.Null(StationLicensing.ParseReplyStations("[1,2]"));
    }

    [Fact]
    public void The_importer_starts_the_new_station_pending_and_a_server_authorization_unlocks_only_it()
    {
        using var env = new TestEnv();
        var res = new NatMusImporter(env.Db).Import(NatMusImporterTests.Synth(), env.T, new NatMusOptions());
        Assert.Equal("pending", State(env, res.StationId));
        Assert.Null(State(env, env.T.StationId));
        Assert.False(StationService.IsStationLicensed(env.Db, res.StationId));
        Assert.True(StationService.IsStationLicensed(env.Db, env.T.StationId));   // the existing station keeps working

        StationLicensing.ApplyDecisions(env.Db, new[] { new StationLicensing.StationDecision(null, res.StationName, "authorized") });
        Assert.True(StationService.IsStationLicensed(env.Db, res.StationId));
        Assert.True(StationService.IsStationLicensed(env.Db, env.T.StationId));
        using var c = env.Db.Open();
        Assert.Equal(0L, Convert.ToInt64(Db.Scalar(c, "SELECT licensed_stations FROM broadcast_groups WHERE id = @g", new { g = res.GroupId })));   // the group's count is not touched

        StationLicensing.ApplyDecisions(env.Db, new[] { new StationLicensing.StationDecision(null, res.StationName, "revoked") });
        Assert.False(StationService.IsStationLicensed(env.Db, res.StationId));
    }

    [Fact]
    public void A_shared_library_import_is_not_marked_pending_locally()
    {
        using var env = new TestEnv();
        var res = new NatMusImporter(env.Db).Import(NatMusImporterTests.Synth(), env.T, new NatMusOptions { OwnLibrary = false });
        Assert.Null(State(env, res.StationId));   // the server's answer decides once it is reported
    }

    [Fact]
    public void Typing_a_licensed_count_for_the_group_still_unlocks_a_pending_import()
    {
        using var env = new TestEnv();
        var res = new NatMusImporter(env.Db).Import(NatMusImporterTests.Synth(), env.T, new NatMusOptions());
        var svc = new StationService(env.Db);
        var g = svc.ListGroups().Single(x => x.Id == res.GroupId);
        g.LicensedStations = 1; g.LicenseManual = true;
        svc.UpdateGroup(g);
        Assert.Null(State(env, res.StationId));
        Assert.True(StationService.IsStationLicensed(env.Db, res.StationId));
    }

    [Fact]
    public void The_station_names_for_the_check_in_come_from_the_database()
    {
        using var env = new TestEnv();
        env.OtherStation("Fox 99", "FOX");
        var names = StationLicensing.StationNames(env.Db);
        Assert.Contains("Fox 99", names);
        Assert.Contains(env.T.StationName, names);
    }

    [Fact]
    public void The_not_licensed_message_says_it_is_pending_and_unlocks_at_the_next_check()
    {
        Assert.Contains("(pending)", StationService.NotLicensedMessage);
        Assert.Contains("unlocks at the next license check once it is authorized", StationService.NotLicensedMessage);
    }

    // ── ids, manual unlock, clipping ──

    private static StationLicensing.StationDecision D(string? id, string name, string status) => new(id, name, status);

    [Fact]
    public void A_decision_is_applied_by_id_first_so_a_renamed_station_is_still_found()
    {
        using var env = new TestEnv();
        var other = env.OtherStation("Fox 99", "FOX");
        // the server names it with the name it holds; the program has already renamed it locally
        using (var c = env.Db.Open()) Db.Execute(c, "UPDATE stations SET name = 'Fox 99.5' WHERE id = @id", new { id = other.StationId });
        StationLicensing.ApplyDecisions(env.Db, new[] { D(other.StationId, "Fox 99", "authorized") });
        Assert.Equal("licensed", State(env, other.StationId));
        Assert.Null(State(env, env.T.StationId));
    }

    [Fact]
    public void Names_are_clipped_to_80_characters_and_trimmed_before_they_are_sent_and_matched()
    {
        using var env = new TestEnv();
        var longName = new string('L', 100);
        var st = env.OtherStation(longName.Substring(0, 80), "LNG");
        Assert.Equal(80, StationLicensing.ClipName("  " + longName + " ").Length);
        Assert.Contains(StationLicensing.StationList(env.Db), x => x.Id == st.StationId && x.Name == new string('L', 80));
        StationLicensing.ApplyDecisions(env.Db, new[] { D(null, "  " + longName.ToLowerInvariant(), "authorized") });   // the server clips to the same 80 letters
        Assert.Equal("licensed", State(env, st.StationId));
    }

    [Fact]
    public void A_manual_licensed_count_survives_a_server_answer_of_pending_or_revoked()
    {
        using var env = new TestEnv();
        var res = new NatMusImporter(env.Db).Import(NatMusImporterTests.Synth(), env.T, new NatMusOptions());
        var svc = new StationService(env.Db);
        var g = svc.ListGroups().Single(x => x.Id == res.GroupId);
        g.LicensedStations = 1; g.LicenseManual = true;
        svc.UpdateGroup(g);                                                           // typed in by the admin
        Assert.True(StationService.IsStationLicensed(env.Db, res.StationId));
        Assert.Equal(0, StationLicensing.ApplyDecisions(env.Db, new[] { D(res.StationId, res.StationName, "pending") }));
        Assert.Equal(0, StationLicensing.ApplyDecisions(env.Db, new[] { D(res.StationId, res.StationName, "revoked") }));
        Assert.True(StationService.IsStationLicensed(env.Db, res.StationId));
        // the count is removed (the box emptied: no manual license any more): the server's answer applies again
        g = svc.ListGroups().Single(x => x.Id == res.GroupId);
        g.LicensedStations = null; g.LicenseManual = false;
        svc.UpdateGroup(g);
        Assert.Equal(1, StationLicensing.ApplyDecisions(env.Db, new[] { D(res.StationId, res.StationName, "pending") }));
        using var c = env.Db.Open();
        Assert.Equal("pending", Db.Scalar(c, "SELECT license_state FROM stations WHERE id = @id", new { id = res.StationId })?.ToString());
        Assert.False(StationService.IsStationLicensed(c, res.StationId));
    }

    [Fact]
    public void A_manual_unlock_does_not_stop_the_server_from_authorizing()
    {
        using var env = new TestEnv();
        var st = env.OtherStation("Two", "TWO");
        SetLimit(env, env.T.GroupId, 5);
        using (var c = env.Db.Open()) Db.Execute(c, "UPDATE broadcast_groups SET license_manual = 1 WHERE id = @g", new { g = env.T.GroupId });
        Assert.Equal(1, StationLicensing.ApplyDecisions(env.Db, new[] { D(st.StationId, "Two", "authorized") }));
        Assert.Equal("licensed", State(env, st.StationId));
    }

    [Fact]
    public void A_station_not_managed_by_a_manual_group_is_still_downgraded_by_the_server()
    {
        using var env = new TestEnv();
        var g2 = new StationService(env.Db).CreateGroup("Other", "OT");
        var st = new StationService(env.Db).CreateStation("Elsewhere", "ELS", g2.Id);
        SetLimit(env, env.T.GroupId, 5);
        using (var c = env.Db.Open()) Db.Execute(c, "UPDATE broadcast_groups SET license_manual = 1 WHERE id = @g", new { g = env.T.GroupId });   // another group's manual count
        Assert.Equal(1, StationLicensing.ApplyDecisions(env.Db, new[] { D(st.Id, "Elsewhere", "pending") }));
    }

    // ── the Licensing list in Settings ──

    private static void SetCreated(TestEnv env, string stationId, DateTime at)
    {
        using var c = env.Db.Open();
        Db.Execute(c, "UPDATE stations SET created_at = @t WHERE id = @id", new { t = at, id = stationId });
    }

    [Fact]
    public void The_license_rows_show_the_server_state_with_status_kind_and_detail()
    {
        using var env = new TestEnv();
        var a = env.OtherStation("Alpha", "ALP"); var b = env.OtherStation("Bravo", "BRV"); var d = env.OtherStation("Delta", "DLT");
        SetState(env, a.StationId, "licensed"); SetState(env, b.StationId, "pending"); SetState(env, d.StationId, "revoked");
        var rows = StationLicensing.LicenseRows(env.Db);
        var ra = rows.Single(r => r.StationId == a.StationId); var rb = rows.Single(r => r.StationId == b.StationId); var rd = rows.Single(r => r.StationId == d.StationId);
        Assert.Equal(("Licensed", "licensed", "Alpha", "ALP"), (ra.Status, ra.Kind, ra.Name, ra.Code));
        Assert.Equal(("Pending", "pending"), (rb.Status, rb.Kind));
        Assert.Contains("Waiting for authorization", rb.Detail);
        Assert.Equal(("Revoked", "revoked"), (rd.Status, rd.Kind));
    }

    [Fact]
    public void The_license_rows_of_the_group_rule_say_licensed_or_not_with_the_rank()
    {
        using var env = new TestEnv();
        var second = env.OtherStation("Second", "SEC"); var third = env.OtherStation("Third", "THR");
        var t0 = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        SetCreated(env, env.T.StationId, t0); SetCreated(env, second.StationId, t0.AddDays(1)); SetCreated(env, third.StationId, t0.AddDays(2));
        SetLimit(env, env.T.GroupId, 1);
        var rows = StationLicensing.LicenseRows(env.Db);
        Assert.Equal(new[] { env.T.StationId, second.StationId, third.StationId }, rows.Select(r => r.StationId));          // creation order
        Assert.Equal(("Licensed (group)", "group-licensed"), (rows[0].Status, rows[0].Kind));
        Assert.Contains("station 1 of 1 licensed", rows[0].Detail);
        Assert.Equal(("Not licensed (group limit)", "group-limit"), (rows[1].Status, rows[1].Kind));
        Assert.Contains("station 2 of 1 licensed", rows[1].Detail);
        Assert.Contains("Not reported yet", rows[1].Detail);
        SetLimit(env, env.T.GroupId, null);
        Assert.All(StationLicensing.LicenseRows(env.Db), r => { Assert.Equal("Licensed (group)", r.Status); Assert.Contains("no station limit", r.Detail); });
    }

    [Fact]
    public void The_license_rows_agree_with_the_gate_and_are_ordered_by_group_then_creation()
    {
        using var env = new TestEnv();
        var svc = new StationService(env.Db);
        var g2 = svc.CreateGroup("Aardvark group", "AAR");
        var st = svc.CreateStation("Zed", "ZED", g2.Id);
        var other = env.OtherStation("Other", "OTH");
        SetState(env, other.StationId, "pending");
        var rows = StationLicensing.LicenseRows(env.Db);
        Assert.Equal("Aardvark group", rows[0].Group);                                       // groups by name
        Assert.Equal(st.Id, rows[0].StationId);
        foreach (var r in rows)
            Assert.Equal(StationService.IsStationLicensed(env.Db, r.StationId), r.Kind is "licensed" or "group-licensed");
    }

    [Fact]
    public void The_station_list_for_the_check_in_carries_the_creation_time()
    {
        using var env = new TestEnv();
        var t = new DateTime(2021, 5, 4, 3, 2, 1, DateTimeKind.Utc);
        SetCreated(env, env.T.StationId, t);
        var item = StationLicensing.StationList(env.Db).Single(x => x.Id == env.T.StationId);
        Assert.Equal(t, DateTime.SpecifyKind(item.CreatedAt!.Value, DateTimeKind.Utc));   // stored as UTC; the client sends it as UTC
    }
}
