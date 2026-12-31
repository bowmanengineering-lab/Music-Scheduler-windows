using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class ArtistsView : UserControl
{
    private ArtistEditWindow? _dialog;

    public ArtistsView()
    {
        InitializeComponent();   // a double-click on a row runs the grid's EditCommand (ctl:GridEdit.Command in the XAML)
        DataContextChanged += (_, _) =>
        {
            if (DataContext is ArtistsViewModel vm) vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ArtistsViewModel.ShowForm)) SyncDialog(vm); };
        };
    }

    /// <summary>The form is a dialog: it opens when the view model starts a form and closes when the form ends (saved or cancelled).</summary>
    private void SyncDialog(ArtistsViewModel vm)
    {
        if (vm.ShowForm && _dialog is null)
        {
            var owner = (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            if (owner is null) return;
            _dialog = new ArtistEditWindow { DataContext = vm };
            _dialog.Closed += (_, _) => _dialog = null;
            _ = _dialog.ShowDialog(owner);
        }
        else if (!vm.ShowForm && _dialog is not null) { var d = _dialog; _dialog = null; if (!d.IsClosing) d.Close(); }
    }
}
