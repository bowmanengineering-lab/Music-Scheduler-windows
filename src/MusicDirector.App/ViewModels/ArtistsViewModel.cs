using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Models;

namespace MusicDirector.App.ViewModels;

/// <summary>One line of the artists table.</summary>
public sealed record ArtistRow(Artist Artist, string ProtectedText)
{
    public string Id => Artist.Id;
    public string Name => Artist.Name;
    public List<string> Aliases => Artist.Aliases;
    public string Notes => Artist.Notes;
    public bool HasProtected => ProtectedText.Length > 0;
}

public sealed partial class ArtistsViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public ObservableCollection<ArtistRow> Artists { get; } = new();
    private List<Artist> _all = new();

    // ── "Protected with": any number of related acts (The Beatles <-> Paul McCartney, Lionel Richie <-> The Commodores) ──
    public ObservableCollection<Artist> LinkedArtists { get; } = new();
    public ObservableCollection<Artist> LinkSuggestions { get; } = new();
    [ObservableProperty] private string _linkSearch = "";
    public bool HasLinks => LinkedArtists.Count > 0;
    public bool HasSuggestions => LinkSuggestions.Count > 0;

    partial void OnLinkSearchChanged(string value) => RefreshSuggestions();

    private void RefreshSuggestions()
    {
        LinkSuggestions.Clear();
        var q = LinkSearch.Trim();
        if (q.Length > 0)
            foreach (var a in _all.Where(a => a.Id != EditingId && LinkedArtists.All(l => l.Id != a.Id)
                         && (a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || a.Aliases.Any(x => x.Contains(q, StringComparison.OrdinalIgnoreCase))))
                         .OrderBy(a => a.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(a => a.Name).Take(8))
                LinkSuggestions.Add(a);
        OnPropertyChanged(nameof(HasSuggestions));
    }

    [RelayCommand]
    private void AddLink(Artist a)
    {
        if (a is null || LinkedArtists.Any(l => l.Id == a.Id)) return;
        LinkedArtists.Add(a); LinkSearch = ""; RefreshSuggestions(); OnPropertyChanged(nameof(HasLinks));
    }

    [RelayCommand]
    private void RemoveLink(Artist a)
    {
        var hit = LinkedArtists.FirstOrDefault(l => l.Id == a?.Id);
        if (hit is not null) LinkedArtists.Remove(hit);
        RefreshSuggestions(); OnPropertyChanged(nameof(HasLinks));
    }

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
        var byId = list.ToDictionary(a => a.Id);
        OnUi(() =>
        {
            _all = list;
            Artists.Clear();
            foreach (var a in list.Where(a => q.Length == 0 || a.Name.ToLowerInvariant().Contains(q) || a.Aliases.Any(x => x.ToLowerInvariant().Contains(q))))
                Artists.Add(new ArtistRow(a, string.Join(", ", a.LinkedArtistIds.Select(id => byId.GetValueOrDefault(id)?.Name).Where(n => n is not null).OrderBy(n => n))));
        });
    }

    partial void OnSearchChanged(string value) => _ = RunAsync(Load, clearError: false);
    partial void OnEditingIdChanged(string? value) { OnPropertyChanged(nameof(FormTitle)); OnPropertyChanged(nameof(SaveLabel)); }

    [RelayCommand]
    private void New()
    {
        EditingId = null; FormName = ""; FormAliases = ""; FormNotes = ""; LinkedArtists.Clear(); LinkSearch = ""; RefreshSuggestions(); OnPropertyChanged(nameof(HasLinks)); ShowForm = true;
    }

    [RelayCommand]
    private void Edit(ArtistRow row)
    {
        var a = row.Artist;
        EditingId = a.Id; FormName = a.Name; FormAliases = string.Join(", ", a.Aliases); FormNotes = a.Notes;
        LinkedArtists.Clear();
        // this card's links plus any other card that lists this artist (links written one-way elsewhere still protect, so they must be visible and removable)
        var linkedIds = a.LinkedArtistIds.Concat(_all.Where(o => o.LinkedArtistIds.Contains(a.Id)).Select(o => o.Id)).Distinct();
        foreach (var l in linkedIds.Select(id => _all.FirstOrDefault(x => x.Id == id)).Where(x => x is not null).OrderBy(x => x!.Name)) LinkedArtists.Add(l!);
        LinkSearch = ""; RefreshSuggestions(); OnPropertyChanged(nameof(HasLinks));
        ShowForm = true;
    }

    [RelayCommand]
    private async Task Save()
    {
        // renaming an artist rewrites the artist stored inside every one of their songs' WAV files (CART and SCOT chunks); aliases, notes and links never touch a file
        string? renamedId = null;
        if (EditingId is not null)
        {
            var before = _main.State.Library.ListArtists(_main.Tenant).FirstOrDefault(a => a.Id == EditingId);
            if (before is not null && !string.Equals(before.Name, Core.Services.LibraryService.CleanArtistName(FormName), StringComparison.Ordinal))
            {
                renamedId = before.Id;
                var songIds = await Task.Run(() => _main.State.ChunkSync.SongIdsOfArtist(_main.Tenant, before.Id));
                var n = await Task.Run(() => _main.State.ChunkSync.CountAudioFiles(_main.Tenant, songIds));
                Core.Services.ChunkPreview? pre = null;
                if (n.Wav + n.Mp3 > 0) { _main.ShowTransient("Checking the audio files first…", 4000); pre = await Task.Run(() => _main.State.ChunkSync.PreviewDifferences(_main.Tenant, _main.State.Settings.MusicFolder, songIds)); }
                if (n.Wav + n.Mp3 > 0 && !await PreviewDialogs.ConfirmAsync($"Renaming this artist also rewrites the artist name stored inside {Core.Services.ChunkSyncService.DescribeFiles(n)}, so other software sees the new name.\n\nRename and update the files?", "Rename artist", "Rename", pre, n.Wav + n.Mp3)) return;
            }
        }
        await SaveCore();
        if (renamedId is not null && string.IsNullOrEmpty(Error))
        {
            var ids = await Task.Run(() => _main.State.ChunkSync.SongIdsOfArtist(_main.Tenant, renamedId));
            await ChunkSyncUi.RunAsync(_main, ids);
        }
    }

    private Task SaveCore() => RunAsync(() =>
    {
        var aliases = FormAliases.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        string savedId;
        var linkIds = LinkedArtists.Select(l => l.Id).ToList();
        if (EditingId is null)
        {
            // an artist with this name exists already: never touch its links from a blank "new" form
            var key = Core.Services.LibraryService.ArtistNameKey(FormName);
            if (key.Length > 0 && _main.State.Library.ListArtists(_main.Tenant).Any(x => Core.Services.LibraryService.ArtistNameKey(x.Name) == key))
                throw new Core.Services.DomainException($"An artist called \"{Core.Services.LibraryService.CleanArtistName(FormName)}\" already exists. Find it in the list and use Edit to change its protected artists.");
            var created = _main.State.Library.CreateArtist(_main.Tenant, FormName, aliases, FormNotes); savedId = created.Id;
        }
        else
        {
            savedId = EditingId;
            // Edit the stored row so fields not on this form (linked_artist_ids) survive the full-row update
            var cur = _main.State.Library.ListArtists(_main.Tenant).FirstOrDefault(a => a.Id == EditingId) ?? throw new Core.Services.NotFoundException("Artist not found");
            cur.Name = Core.Services.LibraryService.CleanArtistName(FormName); cur.Aliases = aliases; cur.Notes = FormNotes;
            _main.State.Library.UpdateArtist(_main.Tenant, cur);
        }
        _main.State.Library.SetArtistLinks(_main.Tenant, savedId, linkIds);
        OnUi(() => ShowForm = false);
        Load();
    });

    [RelayCommand]
    private void Cancel() => ShowForm = false;

    [RelayCommand]
    private async Task Delete(ArtistRow row)
    {
        var a = row.Artist;
        if (!await Dialogs.ConfirmAsync(a.LinkedArtistIds.Count > 0 ? $"Delete this artist? It is protected with {a.LinkedArtistIds.Count} other artist(s); those links are removed." : "Delete this artist?", "Delete artist", "Delete")) return;
        await RunAsync(() =>
        {
            try { _main.State.Library.DeleteArtist(_main.Tenant, a.Id); }
            catch (Core.Services.DomainException e) { OnUi(async () => await Dialogs.AlertAsync(e.Message)); }
            Load();
        });
    }
}
