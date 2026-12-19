using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

public abstract partial class ViewModelBase : ObservableObject
{
    [ObservableProperty] private string? _error;
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private bool _busy;

    protected static Window? MainWindow => (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    /// <summary>Run work off the UI thread, reporting DomainException messages as an error line.</summary>
    protected async Task RunAsync(Func<Task> work, bool clearError = true)
    {
        if (clearError) Error = null;
        Busy = true;
        try { await work(); }
        catch (DomainException e) { Error = e.Message; }
        catch (NotFoundException e) { Error = e.Message; }
        catch (OperationCanceledException) { }
        catch (Exception e) { Error = e.Message; }
        finally { Busy = false; }
    }

    protected Task RunAsync(Action work, bool clearError = true) => RunAsync(() => Task.Run(work), clearError);

    protected static void OnUi(Action a)
    {
        if (Dispatcher.UIThread.CheckAccess()) a(); else Dispatcher.UIThread.Post(a);
    }

    /// <summary>Show a short-lived notice (replaces the web app's "Saved" banners).</summary>
    protected async void Flash(string text, int ms = 2500)
    {
        Notice = text;
        await Task.Delay(ms);
        if (Notice == text) Notice = null;
    }

    public virtual Task OnActivatedAsync() => Task.CompletedTask;
    public virtual bool CanDeactivate() => true;
    /// <summary>True when rebuilding this page would lose something (unsaved edits, scanned rows, a running job, a
    /// download). Unlike CanDeactivate it never changes state or shows a message.</summary>
    public virtual bool HoldsWork => false;
}
