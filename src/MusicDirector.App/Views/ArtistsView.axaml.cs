using Avalonia.Controls;
using MusicDirector.App.ViewModels;
using MusicDirector.Core.Models;

namespace MusicDirector.App.Views;

public partial class ArtistsView : UserControl
{
    public ArtistsView()
    {
        InitializeComponent();
        GridDoubleClick.Attach(Grid, item => { if (item is Artist a && DataContext is ArtistsViewModel vm) vm.EditCommand.Execute(a); });
    }
}
