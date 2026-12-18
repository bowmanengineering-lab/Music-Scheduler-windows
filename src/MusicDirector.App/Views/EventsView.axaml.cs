using Avalonia.Controls;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class EventsView : UserControl
{
    public EventsView()
    {
        InitializeComponent();
        GridDoubleClick.Attach(Grid, item => { if (item is EventRow row && DataContext is EventsViewModel vm) vm.EditCommand.Execute(row); });
    }
}
