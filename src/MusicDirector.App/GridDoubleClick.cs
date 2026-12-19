using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace MusicDirector.App;

/// <summary>Double-clicking a DataGrid row (not one of its buttons or editors) runs the row action,
/// the same as the row's Edit button.</summary>
public static class GridDoubleClick
{
    public static void Attach(DataGrid grid, Action<object> onRow)
    {
        GridScrollKeeper.Attach(grid);   // after the edit, the list comes back to this row
        grid.DoubleTapped += (_, e) =>
        {
            if (e.Source is not Control c) return;
            if (c.FindAncestorOfType<Button>(true) is not null || c.FindAncestorOfType<ComboBox>(true) is not null
                || c.FindAncestorOfType<TextBox>(true) is not null || c.FindAncestorOfType<CheckBox>(true) is not null
                || c.FindAncestorOfType<DataGridColumnHeader>(true) is not null) return;
            var row = c.FindAncestorOfType<DataGridRow>(true);
            if (row?.DataContext is { } item) { e.Handled = true; onRow(item); }
        };
    }
}
