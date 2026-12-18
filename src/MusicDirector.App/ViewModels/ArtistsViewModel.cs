using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Models;

namespace MusicDirector.App.ViewModels;

public sealed partial class ArtistsViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public ObservableCollection<Artist> Artists { get; } = new();

    [ObservableProperty] private bool _showForm;
    [ObservableProperty] private string? _editingId;
    [ObservableProperty] private string _formName = "";
    [ObservableProperty] private string _formAliases = "";
    [ObservableProperty] private string _formNotes = "";
    [ObservableProperty] private string _search = "";
    public string FormTitle => EditingId is null ? "New Artist" : "Edit Artist";
    public string SaveLabel => EditingId is null ? "Create" : "Save";

    public ArtistsViewModel(MainViewModel main) => _main = main;

    public override Task OnActivatedAsync() => RunAsync(Load);

    private void Load()
    {
        var list = _main.State.Library.ListArtists(_main.Tenant);
        var q = Search.Trim().ToLowerInvariant();
        OnUi(() =>
        {
            Artists.Clear();
            foreach (var a in list.Where(a => q.Length == 0 || a.Name.ToLowerInvariant().Contains(q) || a.Aliases.Any(x => x.ToLowerInvariant().Contains(q)))) Artists.Add(a);
        });
    }

    partial void OnSearchChanged(string value) => _ = RunAsync(Load, clearError: false);
    partial void OnEditingIdChanged(string? value) { OnPropertyChanged(nameof(FormTitle)); OnPropertyChanged(nameof(SaveLabel)); }

    [RelayCommand]
    private void New()
    {
        EditingId = null; FormName = ""; FormAliases = ""; FormNotes = ""; ShowForm = true;
    }

    [RelayCommand]
    private void Edit(Artist a)
    {
        EditingId = a.Id; FormName = a.Name; FormAliases = string.Join(", ", a.Aliases); FormNotes = a.Notes; ShowForm = true;
    }

    [RelayCommand]
    private Task Save() => RunAsync(() =>
    {
        var aliases = FormAliases.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        if (EditingId is null) _main.State.Library.CreateArtist(_main.Tenant, FormName, aliases, FormNotes);
        else
        {
            // Edit the stored row so fields not on this form (linked_artist_ids) survive the full-row update
            var cur = _main.State.Library.ListArtists(_main.Tenant).FirstOrDefault(a => a.Id == EditingId) ?? throw new Core.Services.NotFoundException("Artist not found");
            cur.Name = Core.Services.LibraryService.CleanArtistName(FormName); cur.Aliases = aliases; cur.Notes = FormNotes;
            _main.State.Library.UpdateArtist(_main.Tenant, cur);
        }
        OnUi(() => ShowForm = false);
        Load();
    });

    [RelayCommand]
    private void Cancel() => ShowForm = false;

    [RelayCommand]
    private async Task Delete(Artist a)
    {
        if (!await Dialogs.ConfirmAsync("Delete this artist?", "Delete artist", "Delete")) return;
        await RunAsync(() =>
        {
            try { _main.State.Library.DeleteArtist(_main.Tenant, a.Id); }
            catch (Core.Services.DomainException e) { OnUi(async () => await Dialogs.AlertAsync(e.Message)); }
            Load();
        });
    }
}
