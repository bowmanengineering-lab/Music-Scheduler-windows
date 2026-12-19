using System.Collections;
using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MusicDirector.App;

/// <summary>After a row was opened for editing (double-click, or its Edit / Open button) and the list reloads, the grid scrolls back
/// to that row instead of starting again at the top. Rows are found by their Id; a list without Ids falls back to the same position.</summary>
public static class GridScrollKeeper
{
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10);

    public static void Attach(DataGrid grid)
    {
        string? key = null; int index = -1; var at = DateTime.MinValue; var pending = false; INotifyCollectionChanged? hooked = null; NotifyCollectionChangedEventHandler? onChange = null; var disarmHooked = false;
        void Disarm() { at = DateTime.MinValue; key = null; index = -1; }

        void Remember(Control? src)
        {
            var row = src?.FindAncestorOfType<DataGridRow>(true);
            if (row?.DataContext is not { } item) return;
            key = KeyOf(item); index = row.Index; at = DateTime.UtcNow;
            // the next click anywhere in the window (a sort, a page button, another row) ends the wait: a cancelled edit must not steal a later scroll
            if (!disarmHooked && TopLevel.GetTopLevel(grid) is { } top)
            {
                disarmHooked = true;
                top.AddHandler(InputElement.PointerPressedEvent, (_, _) => Disarm(), RoutingStrategies.Tunnel, handledEventsToo: true);
            }
        }

        void Restore()
        {
            pending = false;
            if (at == DateTime.MinValue || DateTime.UtcNow - at > Fresh) return;
            var items = (grid.ItemsSource as IEnumerable)?.Cast<object>().ToList();
            if (items is null || items.Count == 0) return;
            // rows with an Id are found by it (and left alone when gone); only a list without Ids falls back to the same position
            var target = key is not null ? items.FirstOrDefault(i => KeyOf(i) == key) : (index >= 0 ? items[Math.Min(index, items.Count - 1)] : null);
            Disarm();   // once per edit
            if (target is null) return;
            try { grid.ScrollIntoView(target, grid.Columns.FirstOrDefault()); } catch { /* the grid is not on screen any more */ }
        }

        void Schedule()
        {
            if (at == DateTime.MinValue || pending) return;
            pending = true;   // the reload clears and refills in one go: scroll once, after it
            Dispatcher.UIThread.Post(Restore, DispatcherPriority.Background);
        }

        void Hook()
        {
            if (hooked is not null && onChange is not null) hooked.CollectionChanged -= onChange;
            hooked = null;
            if (grid.ItemsSource is INotifyCollectionChanged cc)
            {
                hooked = cc;
                onChange = (_, _) => Schedule();
                cc.CollectionChanged += onChange;
            }
        }

        grid.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.Source is Control c && c.FindAncestorOfType<Button>(true) is { Content: string label } && label is "Edit" or "Open") Remember(c);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        grid.DoubleTapped += (_, e) => Remember(e.Source as Control);
        grid.PropertyChanged += (_, e) => { if (e.Property == DataGrid.ItemsSourceProperty) { Hook(); Schedule(); } };   // a list replaced on reload counts too
        Hook();
    }

    private static string? KeyOf(object item) => item.GetType().GetProperty("Id")?.GetValue(item)?.ToString();
}
