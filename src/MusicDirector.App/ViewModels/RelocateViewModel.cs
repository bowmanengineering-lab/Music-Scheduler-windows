using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;

namespace MusicDirector.App.ViewModels;

/// <summary>"Relocate Files": re-point file paths from an old folder to a new one, and "Find
/// missing paths": scan a folder tree for songs whose file can't be found.</summary>
public sealed partial class RelocateViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    private readonly List<Song> _songs;
    public RelocateViewModel(MainViewModel main, List<Song> songs) { _main = main; _songs = songs; }

    [ObservableProperty] private string _oldFolder = "";
    [ObservableProperty] private string _newFolder = "";
    [ObservableProperty] private int? _previewCount;
    [ObservableProperty] private bool _applying;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _root = "";
    [ObservableProperty] private bool _scanning;
    [ObservableProperty] private string _findResult = "";
    [ObservableProperty] private bool _findUpdated;
    public ObservableCollection<string> Failures { get; } = new();

    public bool CanPreview => OldFolder.Trim().Length > 0 && !Applying;
    public bool CanApply => OldFolder.Trim().Length > 0 && NewFolder.Trim().Length > 0 && PreviewCount > 0 && !Applying;
    public bool CanFind => Root.Trim().Length > 0 && !Scanning;
    public string ApplyLabel => Applying ? "Applying…" : "Apply";
    public string FindLabel => Scanning ? "Scanning…" : "Find & Fix";

    partial void OnOldFolderChanged(string value) { PreviewCount = null; Status = ""; Notify(); }
    partial void OnNewFolderChanged(string value) => Notify();
    partial void OnPreviewCountChanged(int? value) => Notify();
    partial void OnApplyingChanged(bool value) => Notify();
    partial void OnRootChanged(string value) => Notify();
    partial void OnScanningChanged(bool value) => Notify();
    private void Notify() { foreach (var p in new[] { nameof(CanPreview), nameof(CanApply), nameof(CanFind), nameof(ApplyLabel), nameof(FindLabel) }) OnPropertyChanged(p); }

    [RelayCommand] private async Task BrowseOld() { var p = await Dialogs.PickFolderAsync("Select Folder", OldFolder); if (p is not null) OldFolder = p; }
    [RelayCommand] private async Task BrowseNew() { var p = await Dialogs.PickFolderAsync("Select Folder", NewFolder); if (p is not null) NewFolder = p; }
    [RelayCommand] private async Task BrowseRoot() { var p = await Dialogs.PickFolderAsync("Select Folder", Root.Length > 0 ? Root : _main.State.Settings.MusicFolder); if (p is not null) Root = p; }

    private List<Song> Targets() => _songs.Where(s => AudioPaths.IsUnderFolder(s.FilePath, OldFolder)).ToList();

    [RelayCommand]
    private void Preview()
    {
        var n = Targets().Count;
        PreviewCount = n; Failures.Clear();
        Status = n > 0 ? $"{n} song{(n == 1 ? "" : "s")} will be updated." : "No songs have a file inside that folder.";
    }

    [RelayCommand]
    private async Task Apply()
    {
        if (!CanApply) return;
        var targets = Targets();
        var t = _main.State.Tenant;
        if (t is null) { Status = "No station is selected."; return; }
        Applying = true; Failures.Clear();
        int done = 0, ok = 0;
        foreach (var s in targets)
        {
            done++; Status = $"Updating {done} of {targets.Count}…";
            var newPath = AudioPaths.RelocatePath(s.FilePath, OldFolder, NewFolder);
            if (newPath is null) continue;
            try
            {
                var fresh = await Task.Run(() => _main.State.Library.GetSong(t, s.Id));
                if (fresh is null) { Failures.Add($"✕ {s.Title} — song no longer exists"); continue; }
                var edited = CopyWithPath(fresh, newPath);
                await Task.Run(() => _main.State.Library.UpdateSong(t, edited, fresh));
                s.FilePath = newPath; ok++;
            }
            catch (Exception e) { Failures.Add($"✕ {s.Title} — {e.Message}"); }
        }
        Status = $"✓ Updated {ok} of {targets.Count} song{(targets.Count == 1 ? "" : "s")}.";
        Applying = false; PreviewCount = null;
    }

    private static Song CopyWithPath(Song s, string path)
    {
        var c = new Song();
        foreach (var p in typeof(Song).GetProperties().Where(p => p.CanWrite && p.CanRead)) p.SetValue(c, p.GetValue(s));
        c.FilePath = path;
        return c;
    }

    [RelayCommand]
    private async Task Find()
    {
        if (!CanFind) return;
        Scanning = true; FindResult = ""; Error = null;
        try
        {
            var musicFolder = _main.State.Settings.MusicFolder;
            var r = await Task.Run(() => _main.State.Library.FindPaths(_main.Tenant, Root.Trim(), musicFolder));
            var text = $"Scanned {r.Scanned} files — matched {r.Found}, updated {r.Updated} songs.";
            if (r.Ambiguous > 0) text += $" Skipped {r.Ambiguous} with the same file name in several folders.";
            if (r.Conflicts > 0) text += $" Skipped {r.Conflicts} whose file is already used by another song.";
            FindResult = text; FindUpdated = r.Updated > 0;
        }
        catch (Exception e) { await Dialogs.AlertAsync("Error: " + e.Message); }
        finally { Scanning = false; }
    }
}
