using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class SongEditWindow : Window
{
    private readonly SongEditViewModel _vm;

    public SongEditWindow(SongEditViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Dayparts.Restrictions = vm.Dayparts;
        Dayparts.Changed += vm.DaypartsChanged;
        vm.DaypartsReset += () => { Dayparts.Restrictions = vm.Dayparts; Dayparts.InvalidateVisual(); };
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SongEditViewModel.Dayparts)) { Dayparts.Restrictions = vm.Dayparts; Dayparts.InvalidateVisual(); } };
        Opened += async (_, _) => await vm.OnActivatedAsync();
        Closed += (_, _) => { vm.StopIfOurs(); vm.Detach(); };
    }

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        if (await _vm.SaveAsync()) Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    private void OnKeywordKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { _vm.AddKeywordCommand.Execute(null); e.Handled = true; }
    }

    private void OnSeek(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is Slider s) AudioPlayer.Instance.Seek(s.Value);
    }
}
