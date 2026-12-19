using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class SongEditWindow : Window
{
    private SongEditViewModel _vm;
    private bool _savedAny;
    /// <summary>True when a song was saved through Back / Next (the list behind this window must refresh), however the window is closed.</summary>
    public bool SavedAny => _savedAny || _vm.SavedWhileNavigating;

    public SongEditWindow(SongEditViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        Attach(vm);
        Opened += async (_, _) => await vm.OnActivatedAsync();
        Closed += (_, _) => { _vm.StopIfOurs(); _vm.Detach(); Detach(_vm); };
        AddHandler(KeyDownEvent, OnWindowKey, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);   // before a text box or the window's own key handling takes Alt+arrows
    }

    private void Attach(SongEditViewModel vm)
    {
        DataContext = vm;
        Dayparts.Restrictions = vm.Dayparts;
        Dayparts.Changed += vm.DaypartsChanged;
        vm.DaypartsReset += OnDaypartsReset;
        vm.PropertyChanged += OnVmChanged;
        vm.NavigateRequested += OnNavigate;
    }

    private void Detach(SongEditViewModel vm)
    {
        Dayparts.Changed -= vm.DaypartsChanged;
        vm.DaypartsReset -= OnDaypartsReset;
        vm.PropertyChanged -= OnVmChanged;
        vm.NavigateRequested -= OnNavigate;
    }

    private void OnDaypartsReset() { Dayparts.Restrictions = _vm.Dayparts; Dayparts.InvalidateVisual(); }
    private void OnVmChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SongEditViewModel.Dayparts)) { Dayparts.Restrictions = _vm.Dayparts; Dayparts.InvalidateVisual(); }
    }

    /// <summary>The song was saved (or unchanged); show the neighbour in this same window.</summary>
    private async void OnNavigate(string songId)
    {
        try
        {
            var old = _vm;
            if (old.SavedWhileNavigating) _savedAny = true;
            var next = new SongEditViewModel(old.Main, songId, old.NavIds);
            old.StopIfOurs(); old.Detach(); Detach(old);
            _vm = next;
            Attach(next);
            await next.OnActivatedAsync();
            if (this.FindControl<ScrollViewer>("FormScroll") is { } sv) sv.ScrollToHome();
        }
        catch (Exception ex) { _vm.Error = ex.Message; }
    }

    private void OnWindowKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Left or Key.Right)) return;
        e.Handled = true;
        this.FindControl<WaveformEditor>("WaveEdit")?.CommitBoxes();   // typed but not yet applied marker times count
        (e.Key == Key.Left ? _vm.BackCommand : _vm.NextCommand).Execute(null);
    }

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        if (await _vm.SaveAsync()) Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(SavedAny);

    private void OnKeywordKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { _vm.AddKeywordCommand.Execute(null); e.Handled = true; }
    }

    private void OnSeek(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is Slider s) AudioPlayer.Instance.Seek(s.Value);
    }
}
