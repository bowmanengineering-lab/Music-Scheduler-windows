using MusicDirector.Core.Data;

namespace MusicDirector.Core.Models;

/// <summary>A week grid assigned to a date or a range of dates (end inclusive): generation uses that grid on those days instead of the station's default one.
/// With RepeatYearly the range recurs every year (matched by month and day). Origin is empty for what a person made in the app, or the importer's tag.</summary>
[Table("grid_assignments")]
public sealed class GridAssignment : Entity
{
    public const string NaturalMusicOrigin = "natural-music";

    [Col("station_id")] public string StationId { get; set; } = "";
    [Col("grid_id")] public string GridId { get; set; } = "";
    [Col("start_date")] public DateOnly StartDate { get; set; }
    [Col("end_date")] public DateOnly EndDate { get; set; }
    [Col("repeat_yearly")] public bool RepeatYearly { get; set; }
    [Col("note")] public string Note { get; set; } = "";
    [Col("created_at")] public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    /// <summary>Empty = made in the app; "natural-music" = read from a Natural Music backup (the retrofit and the update only ever touch these).</summary>
    [Col("origin")] public string Origin { get; set; } = "";
}
