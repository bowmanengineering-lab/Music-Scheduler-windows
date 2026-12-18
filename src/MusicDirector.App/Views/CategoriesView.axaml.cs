using Avalonia.Controls;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class CategoriesView : UserControl
{
    public CategoriesView()
    {
        InitializeComponent();
        foreach (var grid in new[] { MusicGrid, NonMusicGrid })
            GridDoubleClick.Attach(grid, item => { if (item is CategoryRow row && DataContext is CategoriesViewModel vm) vm.EditCommand.Execute(row); });
    }
}
