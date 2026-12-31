using Avalonia.Controls;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

/// <summary>The artist edit form (name, aliases, notes, protected-with links), opened by Add Artist and by double-clicking an artist.</summary>
public partial class ArtistEditWindow : Window
{
    public ArtistEditWindow() => InitializeComponent();

    public bool IsClosing { get; private set; }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        IsClosing = true;
        if (DataContext is ArtistsViewModel { ShowForm: true } vm) vm.CancelCommand.Execute(null);   // closing the window by its X is Cancel
    }
}
