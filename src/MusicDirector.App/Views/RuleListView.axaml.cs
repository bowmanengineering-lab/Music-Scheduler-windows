using Avalonia.Controls;
using Avalonia.Input;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class RuleListView : UserControl
{
    public RuleListView() => InitializeComponent();

    private void OnLabelKey(object? sender, KeyEventArgs e) => (DataContext as RuleListViewModel)?.LabelEdited();
}
