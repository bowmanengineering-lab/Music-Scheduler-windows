using Avalonia.Controls;
using Avalonia.Interactivity;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class AiAnalysisView : UserControl
{
    public AiAnalysisView() => InitializeComponent();

    private void OnHeaderCheck(object? sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && DataContext is AiAnalysisViewModel vm) vm.ToggleVisibleCommand.Execute(cb.IsChecked == true);
    }
}
