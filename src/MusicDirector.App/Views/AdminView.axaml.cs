using Avalonia.Controls;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class AdminView : UserControl
{
    public AdminView()
    {
        InitializeComponent();
        GridDoubleClick.Attach(StationsGrid, item => { if (item is StationRow row && DataContext is AdminViewModel vm) vm.EditStationCommand.Execute(row); });
        GridDoubleClick.Attach(GroupsGrid, item => { if (item is GroupRow row && DataContext is AdminViewModel vm) vm.EditGroupCommand.Execute(row); });
    }
}
