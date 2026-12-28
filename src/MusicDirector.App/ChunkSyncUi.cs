using MusicDirector.App.ViewModels;
using MusicDirector.Core.Services;

namespace MusicDirector.App;

/// <summary>After the library's title, artist, cut id or year of some songs changed: bring those songs' audio files (CART and SCOT chunks) in line, off the UI thread,
/// and say what happened. The library change is never undone by a file that cannot be written: it is listed, and the Utils chunk sync can repair it later.</summary>
internal static class ChunkSyncUi
{
    public static async Task RunAsync(MainViewModel main, IReadOnlyCollection<string> songIds, bool timers = false)
    {
        if (songIds.Count == 0) return;
        try
        {
            // a file that is playing is held open by the player: let it go first, as the song editor does
            var player = AudioPlayer.Instance;
            if (player.NowPlayingId is string playing && songIds.Contains(playing)) player.Stop();
            var folder = main.State.Settings.MusicFolder;
            var tenant = main.Tenant;
            using var cts = new CancellationTokenSource();
            var win = SyncProgressWindow.Open(songIds.Count, cts);   // a counter and a Cancel button: a long run on the network drive can be stopped between files
            ChunkSyncResult result;
            try
            {
                var progress = new Progress<ChunkSyncProgress>(p => win?.Report(p));
                result = await Task.Run(() => main.State.ChunkSync.SyncSongs(tenant, songIds, folder, progress, cts.Token, timers));
            }
            finally { win?.Finish(); }
            var text = ChunkSyncService.Summarize(result);
            if (result.Busy || result.Cancelled || result.NotWritten > 0) await Dialogs.AlertAsync(text);
            else main.ShowTransient(text, 9000);
        }
        catch (Exception e) { await Dialogs.AlertAsync("The library was updated, but the audio files could not be: " + e.Message + "\n\nThe Utils chunk sync can bring them in line later."); }
    }
}
