using CommunityToolkit.Mvvm.ComponentModel;

namespace MusicDirector.App.ViewModels;

public sealed partial class DashboardViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    [ObservableProperty] private int _songs;
    [ObservableProperty] private int _artists;
    [ObservableProperty] private int _categories;
    [ObservableProperty] private int _clocks;
    [ObservableProperty] private string _stationName = "";

    public DashboardViewModel(MainViewModel main) => _main = main;

    public override Task OnActivatedAsync() => RunAsync(() =>
    {
        var t = _main.Tenant;
        var lib = _main.State.Stations.GroupLibraryCounts(t.GroupId);
        var clocks = _main.State.Clocks.ListClocks(t).Count;
        OnUi(() =>
        {
            Songs = (int)lib.GetValueOrDefault("songs"); Artists = (int)lib.GetValueOrDefault("artists");
            Categories = (int)lib.GetValueOrDefault("categories"); Clocks = clocks; StationName = t.StationName;
        });
    });
}
