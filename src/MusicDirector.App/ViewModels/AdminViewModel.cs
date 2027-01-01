using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

public sealed class GroupRow
{
    public BroadcastGroup Group { get; }
    public int Stations { get; }
    public long Songs { get; }
    public GroupRow(BroadcastGroup g, int stations, long songs) { Group = g; Stations = stations; Songs = songs; }
    public string License => Group.LicensedStations is int n ? $"{Stations}/{n}" : $"{Stations} (unlimited)";
    public string On => Group.IsActive ? "✓" : "—";
}

public sealed class StationRow
{
    public Station Station { get; }
    public string GroupName { get; }
    public string? GroupId { get; }
    public bool IsCurrent { get; }
    public StationRow(Station s, string? groupId, string groupName, bool current) { Station = s; GroupId = groupId; GroupName = groupName; IsCurrent = current; }
    public string On => Station.IsActive ? "✓" : "—";
    public string Current => IsCurrent ? "● active" : "";
}

/// <summary>Stations and groups (the local equivalent of the web app's Admin hierarchy page;
/// users and invitations do not exist in the desktop version).</summary>
public sealed partial class AdminViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public ObservableCollection<GroupRow> Groups { get; } = new();
    public ObservableCollection<StationRow> Stations { get; } = new();
    public ObservableCollection<BroadcastGroup> GroupChoices { get; } = new();

    [ObservableProperty] private bool _showStationForm;
    [ObservableProperty] private string? _editingStationId;
    [ObservableProperty] private string _stationName = "";
    [ObservableProperty] private string _stationCode = "";
    [ObservableProperty] private BroadcastGroup? _stationGroup;
    [ObservableProperty] private bool _stationActive = true;
    [ObservableProperty] private bool _showGroupForm;
    [ObservableProperty] private string? _editingGroupId;
    [ObservableProperty] private string _groupName = "";
    [ObservableProperty] private string _groupCode = "";
    [ObservableProperty] private bool _groupActive = true;
    [ObservableProperty] private string _groupLicense = "";

    public string StationFormTitle => EditingStationId is null ? "New Station" : "Edit Station";
    public string GroupFormTitle => EditingGroupId is null ? "New Group" : "Edit Group";

    public AdminViewModel(MainViewModel main) => _main = main;

    partial void OnEditingStationIdChanged(string? value) => OnPropertyChanged(nameof(StationFormTitle));
    partial void OnEditingGroupIdChanged(string? value) => OnPropertyChanged(nameof(GroupFormTitle));

    public override Task OnActivatedAsync() => RunAsync(Load);

    private void Load()
    {
        var svc = _main.State.Stations;
        var stations = svc.ListStations();
        var groups = svc.ListGroups();
        var current = _main.State.Tenant?.StationId;
        var rows = groups.Select(g => new GroupRow(g, stations.Count(s => s.GroupId == g.Id), svc.GroupLibraryCounts(g.Id)["songs"])).ToList();
        OnUi(() =>
        {
            Groups.Clear(); foreach (var r in rows) Groups.Add(r);
            Stations.Clear(); foreach (var s in stations) Stations.Add(new StationRow(s.Station, s.GroupId, s.GroupName ?? "(no group)", s.Station.Id == current));
            GroupChoices.Clear(); foreach (var g in groups) GroupChoices.Add(g);
        });
    }

    [RelayCommand]
    private void NewStation()
    {
        EditingStationId = null; StationName = ""; StationCode = ""; StationGroup = GroupChoices.FirstOrDefault(g => g.Id == _main.State.Tenant?.GroupId) ?? GroupChoices.FirstOrDefault();
        StationActive = true; Error = null; ShowStationForm = true;
    }

    [RelayCommand]
    private void EditStation(StationRow row)
    {
        EditingStationId = row.Station.Id; StationName = row.Station.Name; StationCode = row.Station.ShortCode;
        StationGroup = GroupChoices.FirstOrDefault(g => g.Id == row.GroupId); StationActive = row.Station.IsActive; Error = null; ShowStationForm = true;
    }

    [RelayCommand]
    private Task SaveStation() => RunAsync(() =>
    {
        var svc = _main.State.Stations;
        if (StationGroup is null) throw new DomainException("Choose a group.");
        if (EditingStationId is null)
        {
            var st = svc.CreateStation(StationName, StationCode, StationGroup.Id);
            if (_main.State.Tenant is null) _main.State.SetStation(st.Id);
        }
        else
        {
            var st = Stations.First(s => s.Station.Id == EditingStationId).Station;
            st.Name = StationName.Trim(); st.ShortCode = StationCode.Trim(); st.IsActive = StationActive;
            svc.UpdateStation(st, StationGroup.Id);
            if (st.Id == _main.State.Tenant?.StationId) _main.State.SetStation(st.Id);
        }
        OnUi(() => { ShowStationForm = false; _main.RefreshStations(); _main.RequestLicenseCheckSoon(); });   // a new or renamed station is reported to the licensing server now, not in up to 6 hours
        Load();
    });

    [RelayCommand] private void CancelStation() => ShowStationForm = false;

    [RelayCommand]
    private async Task DeleteStation(StationRow row)
    {
        var st = _main.State;
        var tenant = st.Stations.TenantFor(row.Station.Id);
        int logs = 0, grids = 0, clocks = 0;
        if (tenant is not null) { logs = st.Schedule.ListLogs(tenant).Count; grids = st.Clocks.ListGrids(tenant).Count; clocks = st.Clocks.ListClocks(tenant).Count; }
        var what = logs + grids + clocks == 0 ? "" : $" This also deletes its {logs} schedule log(s), {grids} week grid(s) and {clocks} clock(s). The songs, artists and categories stay (the group's library is shared).";
        if (!await Dialogs.ConfirmAsync($"Delete station \"{row.Station.Name}\"?{what} This cannot be undone.", "Delete station", "Delete")) return;
        await RunAsync(() =>
        {
            st.Stations.DeleteStationWithData(row.Station.Id);
            if (row.Station.Id == st.Tenant?.StationId) st.SetStation(st.Stations.ListStations().FirstOrDefault()?.Station.Id);
            OnUi(() => _main.RefreshStations());
            Load();
        });
    }

    [RelayCommand]
    private void UseStation(StationRow row) => _main.State.SetStation(row.Station.Id);

    [RelayCommand]
    private void NewGroup() { EditingGroupId = null; GroupName = ""; GroupCode = ""; GroupActive = true; GroupLicense = ""; Error = null; ShowGroupForm = true; }

    [RelayCommand]
    private void EditGroup(GroupRow row)
    {
        EditingGroupId = row.Group.Id; GroupName = row.Group.Name; GroupCode = row.Group.ShortCode; GroupActive = row.Group.IsActive;
        GroupLicense = row.Group.LicensedStations?.ToString() ?? ""; Error = null; ShowGroupForm = true;
    }

    [RelayCommand]
    private Task SaveGroup() => RunAsync(() =>
    {
        var svc = _main.State.Stations;
        if (!StationService.TryParseLicensedStations(GroupLicense, out var license)) { OnUi(() => Error = "Licensed stations must be empty (unlimited) or a whole number, 0 or more."); return; }
        if (EditingGroupId is null)
        {
            var g = svc.CreateGroup(GroupName, GroupCode);
            if (license is not null || !GroupActive) { g.LicensedStations = license; g.LicenseManual = license is not null; g.IsActive = GroupActive; svc.UpdateGroup(g); }
        }
        else
        {
            var g = Groups.First(r => r.Group.Id == EditingGroupId).Group;
            g.Name = GroupName.Trim(); g.ShortCode = GroupCode.Trim().ToUpperInvariant(); g.IsActive = GroupActive; g.LicensedStations = license; g.LicenseManual = license is not null;
            svc.UpdateGroup(g);
        }
        OnUi(() => { ShowGroupForm = false; _main.RefreshStations(); });
        Load();
    });

    [RelayCommand] private void CancelGroup() => ShowGroupForm = false;

    [RelayCommand]
    private async Task DeleteGroup(GroupRow row)
    {
        if (!await Dialogs.ConfirmAsync($"Delete group \"{row.Group.Name}\" and its empty library? Stations and songs must be gone first.", "Delete group", "Delete")) return;
        await RunAsync(() => { _main.State.Stations.DeleteGroup(row.Group.Id); OnUi(() => _main.RefreshStations()); Load(); });
    }
}
