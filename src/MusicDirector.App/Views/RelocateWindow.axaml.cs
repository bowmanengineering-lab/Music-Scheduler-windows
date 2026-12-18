using Avalonia.Controls;
using Avalonia.Interactivity;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class RelocateWindow : Window
{
    public RelocateWindow(RelocateViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
