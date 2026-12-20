using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace MusicDirector.App.Controls;

/// <summary>Double-clicking a row does what that row's Edit button does: set <c>ctl:GridEdit.Command</c> on a DataGrid to the same command the button uses.
/// The row's item is the command parameter. A double-click on a button, box or tick inside the row is left to that control.</summary>
public static class GridEdit
{
    public static readonly AttachedProperty<ICommand?> CommandProperty = AvaloniaProperty.RegisterAttached<DataGrid, ICommand?>("Command", typeof(GridEdit));
    public static ICommand? GetCommand(DataGrid g) => g.GetValue(CommandProperty);
    public static void SetCommand(DataGrid g, ICommand? v) => g.SetValue(CommandProperty, v);

    static GridEdit() => CommandProperty.Changed.AddClassHandler<DataGrid>((g, e) =>
    {
        g.DoubleTapped -= OnDoubleTapped;
        if (e.NewValue is ICommand) g.DoubleTapped += OnDoubleTapped;
    });

    private static void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not DataGrid g || GetCommand(g) is not { } cmd || e.Source is not Control c) return;
        if (c.FindAncestorOfType<Button>(true) is not null || c.FindAncestorOfType<TextBox>(true) is not null || c.FindAncestorOfType<CheckBox>(true) is not null
            || c.FindAncestorOfType<ComboBox>(true) is not null || c.FindAncestorOfType<NumericUpDown>(true) is not null) return;
        if (c.FindAncestorOfType<DataGridColumnHeader>(true) is not null) return;
        var row = c.FindAncestorOfType<DataGridRow>(true);
        if (row?.DataContext is { } item && cmd.CanExecute(item)) { e.Handled = true; cmd.Execute(item); }
    }
}
