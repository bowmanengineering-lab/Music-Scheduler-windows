using MusicDirector.App.Controls;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

/// <summary>The data behind a song's bubble map: its plays, its artist's other plays and the projected rotation. Shared by the Log Editor and the Song Library.</summary>
public static class SongMaps
{
    public static async Task<(IReadOnlyList<BubblePlay> Song, IReadOnlyList<BubblePlay> Artist, IReadOnlyList<BubbleProjection> Projected)> LoadAsync(MainViewModel main, Song song)
    {
        try
        {
            var t = main.Tenant;
            return await Task.Run(() =>
            {
                var (p1, f1) = main.State.Schedule.SongScheduleGrid(t, song.Id);
                var (p2, f2) = song.ArtistId.Length > 0 ? main.State.Schedule.ArtistScheduleGrid(t, song.ArtistId, song.Id) : (new(), new());
                static BubblePlay Pt(ScheduleService.GridPlay p) => new(DateOnly.FromDateTime(p.ScheduledTime), p.ScheduledTime.Hour);
                // the projected rotation for the coming two weeks, on the days that have no log yet
                var today = DateOnly.FromDateTime(DateTime.Today);
                var projected = new List<BubbleProjection>();
                try   // a failed projection must not take the plays that are already known off the map
                {
                    projected = main.State.PlayMap.Map(t, song.Id, today.AddDays(1), today.AddDays(14), today, byArtist: false)
                        .Where(c => c.Kind == "projected").Select(c => new BubbleProjection(c.Date, c.Hour, c.Value)).ToList();
                }
                catch { }
                return ((IReadOnlyList<BubblePlay>)p1.Concat(f1).Select(Pt).ToList(), (IReadOnlyList<BubblePlay>)p2.Concat(f2).Select(Pt).ToList(), (IReadOnlyList<BubbleProjection>)projected);
            });
        }
        catch { return (Array.Empty<BubblePlay>(), Array.Empty<BubblePlay>(), Array.Empty<BubbleProjection>()); }
    }
}
