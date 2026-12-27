using MusicDirector.App.ViewModels;
using MusicDirector.Core.Services;

namespace MusicDirector.App;

/// <summary>After the library's title, artist, cut id or year of some songs changed: bring those songs' audio files (CART and SCOT chunks) in line, off the UI thread,
/// and say what happened. The library change is never undone by a file that cannot be written: it is listed, and the Utils chunk sync can repair it later.</summary>
internal static class ChunkSyncUi
{
    public static async Task RunAsync(MainViewModel main, IReadOnlyCollection<string> songIds)
    {
        if (songIds.Count == 0) return;
        try
        {
            // a file that is playing is held open by the player: let it go first, as the song editor does
            var player = AudioPlayer.Instance;
            if (player.NowPlayingId is string playing && songIds.Contains(playing)) player.Stop();
            main.ShowTransient($"Updating the audio files of {songIds.Count} song{(songIds.Count == 1 ? "" : "s")}…", 4000);
            var folder = main.State.Settings.MusicFolder;
            var tenant = main.Tenant;
            var result = await Task.Run(() => main.State.ChunkSync.SyncSongs(tenant, songIds, folder));
            var text = ChunkSyncService.Summarize(result);
            if (result.Failed > 0 || result.Skipped - result.NotWav > 0) await Dialogs.AlertAsync(text);
            else main.ShowTransient(text, 9000);
        }
        catch (Exception e) { await Dialogs.AlertAsync("The library was updated, but the audio files could not be: " + e.Message + "\n\nThe Utils chunk sync can bring them in line later."); }
    }
}
