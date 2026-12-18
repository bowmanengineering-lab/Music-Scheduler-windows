using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

public sealed record StationChoice(string Id, string Label);

public sealed partial class MainViewModel : ObservableObject
{
    public AppState State { get; }

    [ObservableProperty] private ViewModelBase? _current;
    [ObservableProperty] private string _page = "";
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private StationChoice? _selectedStation;
    public ObservableCollection<StationChoice> Stations { get; } = new();

    private readonly Dictionary<string, ViewModelBase> _pages = new();
    private bool _switching;

    public MainViewModel(AppState state)
    {
        State = state;
        RefreshStations();
        if (state.StartupNotes.Count > 0) Notice = string.Join(" ", state.StartupNotes);
        state.TenantChanged += () =>
        {
            RefreshStations();
            if (Current is not null) _ = Current.OnActivatedAsync();
        };
        _ = Navigate("dashboard");
    }

    public void RefreshStations()
    {
        _switching = true;
        Stations.Clear();
        var list = State.Stations.ListStations();
        bool multiGroup = list.Select(s => s.GroupId).Distinct().Count() > 1;
        foreach (var s in list)
            Stations.Add(new StationChoice(s.Station.Id, multiGroup && s.GroupName is not null ? $"{s.Station.Name} ({s.GroupName})" : s.Station.Name));
        SelectedStation = Stations.FirstOrDefault(s => s.Id == State.Tenant?.StationId) ?? Stations.FirstOrDefault();
        _switching = false;
    }

    partial void OnSelectedStationChanged(StationChoice? value)
    {
        if (_switching || value is null || value.Id == State.Tenant?.StationId) return;
        if (Current is not null && !Current.CanDeactivate()) { RefreshStations(); return; }
        _pages.Clear();   // every page refetches for the new station
        State.SetStation(value.Id);
        var page = Page;
        Current = null;
        _ = Navigate(page);
    }

    public bool IsDashboard => Page == "dashboard";
    public bool IsSchedule => Page == "schedule";
    public bool IsLog => Page == "log";
    public bool IsGrid => Page == "grid";
    public bool IsLibrary => Page == "library";
    public bool IsClocks => Page == "clocks";
    public bool IsEvents => Page == "events";
    public bool IsRules => Page == "rules";
    public bool IsCategories => Page == "categories";
    public bool IsArtists => Page == "artists";
    public bool IsImport => Page == "import";
    public bool IsAi => Page == "ai";
    public bool IsIntros => Page == "intros";
    public bool IsSettings => Page == "settings";
    public bool IsAdmin => Page == "admin";

    partial void OnPageChanged(string value)
    {
        foreach (var p in new[] { nameof(IsDashboard), nameof(IsSchedule), nameof(IsLog), nameof(IsGrid), nameof(IsLibrary), nameof(IsClocks), nameof(IsEvents), nameof(IsRules), nameof(IsCategories), nameof(IsArtists), nameof(IsImport), nameof(IsAi), nameof(IsIntros), nameof(IsSettings), nameof(IsAdmin) })
            OnPropertyChanged(p);
    }

    /// <summary>Pages that other pages open with a parameter (e.g. a log id) are created fresh.</summary>
    public async Task Navigate(string page, object? parameter = null)
    {
        if (Current is not null && Page != page && !Current.CanDeactivate()) return;
        if (parameter is not null) _pages.Remove(page);
        if (!_pages.TryGetValue(page, out var vm))
        {
            vm = Create(page, parameter);
            _pages[page] = vm;
        }
        Page = page;
        Current = vm;
        await vm.OnActivatedAsync();
    }

    [RelayCommand]
    private Task NavigateTo(string page) => Navigate(page);

    [RelayCommand]
    private void DismissNotice() => Notice = null;

    private ViewModelBase Create(string page, object? parameter) => page switch
    {
        "dashboard" => new DashboardViewModel(this),
        "schedule" => new ScheduleViewModel(this),
        "log" => new LogEditViewModel(this, parameter as LogEditViewModel.OpenRequest),
        "grid" => new WeekGridViewModel(this),
        "library" => new LibraryViewModel(this),
        "clocks" => new ClocksViewModel(this),
        "events" => new EventsViewModel(this),
        "rules" => new RulesViewModel(this),
        "categories" => new CategoriesViewModel(this),
        "artists" => new ArtistsViewModel(this),
        "import" => new ImportViewModel(this),
        "ai" => new AiAnalysisViewModel(this, parameter as AiAnalysisViewModel.Scope),
        "intros" => new DetectIntrosViewModel(this),
        "settings" => new SettingsViewModel(this),
        "admin" => new AdminViewModel(this),
        _ => new DashboardViewModel(this),
    };

    public bool CanClose() => Current?.CanDeactivate() ?? true;

    public Tenant Tenant => State.RequireTenant();
}
