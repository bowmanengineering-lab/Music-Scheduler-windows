using System.Text.Json;
using System.Text.Json.Serialization;
using MusicDirector.Core.Data;

namespace MusicDirector.Core.Models;

/// <summary>What a category's watched folder does with a new file beyond importing it: the same analyses as AI Tools, each filling only what the
/// file's own chunks / tags did not already provide. Stored as JSON on the category.</summary>
public sealed class WatchOptions
{
    public bool Key { get; set; }
    public bool Bpm { get; set; }
    /// <summary>AI clean-up of title and artist name.</summary>
    public bool Titles { get; set; }
    /// <summary>AI: male, female or group.</summary>
    public bool Gender { get; set; }
    /// <summary>Intro time by speech detection, saved to the library and the WAV's CART chunk.</summary>
    public bool Intros { get; set; }
    public string IntroModel { get; set; } = "base";
    /// <summary>End of message from the audio level (Settings), saved to the library and the WAV's CART chunk.</summary>
    public bool Eom { get; set; }

    [JsonIgnore] public bool AnyAnalysis => Key || Bpm || Titles || Gender || Intros || Eom;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static WatchOptions Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<WatchOptions>(json, Json) ?? new(); } catch { return new(); }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}

/// <summary>A play that aired without being scheduled (the as-played file shows a library song no log entry accounts for, or a person added it). It counts
/// against the song like a scheduled play. Source is the as-played file it came from, or "manual".</summary>
[Table("air_extras")]
public sealed class AirExtra : Entity
{
    [Col("station_id")] public string StationId { get; set; } = "";
    [Col("song_id")] public string SongId { get; set; } = "";
    [Col("played_at")] public DateTime PlayedAt { get; set; }
    [Col("source")] public string Source { get; set; } = "";
    [Col("created_at")] public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>One line of the watched-folder activity log: something was imported, skipped, analysed, or went wrong.</summary>
[Table("watch_events")]
public sealed class WatchEvent : Entity
{
    [Col("group_id")] public string? GroupId { get; set; }
    [Col("category_id")] public string? CategoryId { get; set; }
    [Col("at")] public DateTime At { get; set; } = DateTime.UtcNow;
    /// <summary>imported | analysed | skipped | problem | folder-missing</summary>
    [Col("kind")] public string Kind { get; set; } = "";
    [Col("path")] public string Path { get; set; } = "";
    [Col("message")] public string Message { get; set; } = "";
}

/// <summary>A song that was imported from a watched folder and is waiting for its analysis. It stays inactive (out of the scheduler) until the
/// analysis is done, and survives the program being closed in between.</summary>
[Table("watch_pending")]
public sealed class WatchPending : Entity
{
    [Col("group_id")] public string? GroupId { get; set; }
    [Col("category_id")] public string? CategoryId { get; set; }
    [Col("song_id")] public string SongId { get; set; } = "";
    [Col("added_at")] public DateTime AddedAt { get; set; } = DateTime.UtcNow;
    [Col("tries")] public int Tries { get; set; }
}
