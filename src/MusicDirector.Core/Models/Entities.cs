using System.Text.Json.Nodes;
using MusicDirector.Core.Data;

namespace MusicDirector.Core.Models;

/// <summary>Column names follow the web app's SQLite schema exactly, so a database file can be
/// opened by either program. Property names are the C# spelling of the same columns.</summary>
public abstract class Entity
{
    [Col("id")] public string Id { get; set; } = Guid.NewGuid().ToString();
}

public sealed class BroadcastGroup : Entity
{
    [Col("name")] public string Name { get; set; } = "";
    [Col("short_code")] public string ShortCode { get; set; } = "";
    [Col("is_active")] public bool IsActive { get; set; } = true;
    [Col("created_at")] public DateTime? CreatedAt { get; set; } = DateTime.UtcNow;
    [Col("licensed_stations")] public int? LicensedStations { get; set; }
    [Col("license_manual")] public bool LicenseManual { get; set; }
}

public sealed class Region : Entity
{
    [Col("group_id")] public string GroupId { get; set; } = "";
    [Col("name")] public string Name { get; set; } = "";
    [Col("is_active")] public bool IsActive { get; set; } = true;
}

public sealed class Market : Entity
{
    [Col("region_id")] public string RegionId { get; set; } = "";
    [Col("name")] public string Name { get; set; } = "";
    [Col("is_active")] public bool IsActive { get; set; } = true;
}

public sealed class Station : Entity
{
    [Col("name")] public string Name { get; set; } = "";
    [Col("short_code")] public string ShortCode { get; set; } = "";
    [Col("market_id")] public string? MarketId { get; set; }
    [Col("is_active")] public bool IsActive { get; set; } = true;
    [Col("created_at")] public DateTime? CreatedAt { get; set; } = DateTime.UtcNow;
    /// <summary>FAAI (AudioAI) address and, encrypted, this station's API key: where its breaknotes are pulled from.</summary>
    [Col("faai_url")] public string FaaiUrl { get; set; } = "";
    [Col("faai_key_encrypted")] public string FaaiKeyEncrypted { get; set; } = "";
    /// <summary>The station's FAAI identifier; sent with the request, as FAAI needs it when the key is not tied to a single station.</summary>
    [Col("faai_station_identifier")] public string FaaiStationIdentifier { get; set; } = "";
    /// <summary>What the licensing server last said about this station: "licensed", "pending" or "revoked". NULL = not managed by the server (the group's licensed count decides).</summary>
    [Col("license_state")] public string? LicenseState { get; set; }
}

public sealed class Artist : Entity
{
    [Col("group_id")] public string? GroupId { get; set; }
    [Col("name")] public string Name { get; set; } = "";
    [Col("aliases"), JsonCol] public List<string> Aliases { get; set; } = new();
    [Col("linked_artist_ids"), JsonCol] public List<string> LinkedArtistIds { get; set; } = new();
    [Col("notes")] public string Notes { get; set; } = "";
}

public static class CategoryType
{
    public const string Music = "music";
    public const string NonMusic = "non_music";
    public static readonly string[] NonMusicTypes = { "spot", "liner", "jingle", "sweeper", "news", "promo", "psa", "other" };
}

public sealed class Category : Entity
{
    [Col("group_id")] public string? GroupId { get; set; }
    [Col("name")] public string Name { get; set; } = "";
    [Col("short_code")] public string ShortCode { get; set; } = "";
    [Col("color")] public string Color { get; set; } = "#888888";
    [Col("category_type")] public string CategoryTypeValue { get; set; } = CategoryType.Music;
    [Col("non_music_type")] public string NonMusicType { get; set; } = "";
    [Col("rest_period_minutes")] public int RestPeriodMinutes { get; set; } = 240;
    [Col("artist_separation_minutes")] public int ArtistSeparationMinutes { get; set; }
    [Col("scheduling_order")] public int SchedulingOrder { get; set; }
    [Col("priority")] public int Priority { get; set; } = 5;
    [Col("is_active")] public bool IsActive { get; set; } = true;
    [Col("notes")] public string Notes { get; set; } = "";

    // Watched folder: new audio files that appear in it are imported into this category (see FolderWatchService)
    [Col("watch_folder")] public string WatchFolder { get; set; } = "";
    [Col("watch_enabled")] public bool WatchEnabled { get; set; }
    [Col("watch_subfolders")] public bool WatchSubfolders { get; set; }
    /// <summary>JSON of <see cref="WatchOptions"/>.</summary>
    [Col("watch_options")] public string WatchOptionsJson { get; set; } = "";
    /// <summary>Only files created or changed at or after this moment are imported; null imports everything in the folder.</summary>
    [Col("watch_since")] public DateTime? WatchSince { get; set; }

    public bool IsMusic => CategoryTypeValue != CategoryType.NonMusic;
    public bool IsUncategorized => ShortCode == "??";
}

/// <summary>A blocked (day, hour). Either may be missing in stored JSON; such an item never matches
/// (Python compares r.get("day") == weekday), so it must not read as Monday 00:00.</summary>
public sealed class DaypartRestriction
{
    public int? Day { get; set; }
    public int? Hour { get; set; }
}

public sealed class Song : Entity
{
    [Col("group_id")] public string? GroupId { get; set; }
    [Col("title")] public string Title { get; set; } = "";
    [Col("artist_id")] public string ArtistId { get; set; } = "";
    /// <summary>Other artists on this song (a duet partner, a featured artist). The song counts as a play for each of them, so artist separation
    /// protects every one of them.</summary>
    [Col("secondary_artist_ids"), JsonCol] public List<string> SecondaryArtistIds { get; set; } = new();
    [Col("album")] public string Album { get; set; } = "";
    [Col("isrc")] public string Isrc { get; set; } = "";
    [Col("duration_ms")] public int DurationMs { get; set; }
    [Col("intro_duration_ms")] public int? IntroDurationMs { get; set; }
    [Col("outro_duration_ms")] public int OutroDurationMs { get; set; }
    [Col("segue_point_ms")] public int SeguePointMs { get; set; }
    /// <summary>How the song ends, as the scheduler/automation log wants it: "F" fade, "C" cold, "!" , or "" when not set. Printed on the log and written to the Scott/SS32 file.</summary>
    [Col("end_style")] public string EndStyle { get; set; } = "";
    /// <summary>"" none, "soft" (written * in the Scott/SS32 file), "hard" (#) or "reset" (.): the song is meant to start at its scheduled time; reset is written as . so the merge program restarts the hour's clock at this line's time and can match imported commercials to it.</summary>
    [Col("sync_style")] public string SyncStyle { get; set; } = "";
    [Col("cut_id")] public string CutId { get; set; } = "";
    [Col("automation_category")] public string AutomationCategory { get; set; } = "";
    [Col("file_path")] public string FilePath { get; set; } = "";
    [Col("category_id")] public string CategoryId { get; set; } = "";
    [Col("genre")] public string Genre { get; set; } = "";
    [Col("sound_codes"), JsonCol] public List<string> SoundCodes { get; set; } = new();
    [Col("release_year")] public int ReleaseYear { get; set; }
    [Col("decade")] public string Decade { get; set; } = "";
    [Col("added_date")] public DateTime? AddedDate { get; set; } = DateTime.UtcNow;
    [Col("tempo")] public string Tempo { get; set; } = "medium";
    [Col("bpm")] public int Bpm { get; set; }
    [Col("energy")] public int Energy { get; set; } = 5;
    [Col("mood")] public string Mood { get; set; } = "neutral";
    [Col("key")] public string Key { get; set; } = "";
    [Col("keywords"), JsonCol] public List<string> Keywords { get; set; } = new();
    [Col("gender")] public string Gender { get; set; } = "";
    [Col("language")] public string Language { get; set; } = "en";
    [Col("is_active")] public bool IsActive { get; set; } = true;
    [Col("is_holdback")] public bool IsHoldback { get; set; }
    [Col("max_plays_per_day")] public int MaxPlaysPerDay { get; set; }
    [Col("min_rest_minutes")] public int MinRestMinutes { get; set; }
    [Col("priority_override")] public int PriorityOverride { get; set; }
    [Col("daypart_restrictions"), JsonCol] public List<DaypartRestriction> DaypartRestrictions { get; set; } = new();
    [Col("last_scheduled_at")] public DateTime? LastScheduledAt { get; set; }
    [Col("last_aired_at")] public DateTime? LastAiredAt { get; set; }
    [Col("play_count_total")] public int PlayCountTotal { get; set; }
    [Col("play_count_30d")] public int PlayCount30d { get; set; }
    [Col("play_count_7d")] public int PlayCount7d { get; set; }
    [Col("notes")] public string Notes { get; set; } = "";
    [Col("created_at")] public DateTime? CreatedAt { get; set; } = DateTime.UtcNow;
    [Col("updated_at")] public DateTime? UpdatedAt { get; set; } = DateTime.UtcNow;

    // Joined, not stored
    [NotMapped] public Artist? Artist { get; set; }
    [NotMapped] public Category? Category { get; set; }

    /// <summary>The main artist and the secondary artists, each once.</summary>
    public IEnumerable<string> AllArtistIds()
    {
        var seen = new HashSet<string>();
        if (!string.IsNullOrEmpty(ArtistId) && seen.Add(ArtistId)) yield return ArtistId;
        foreach (var a in SecondaryArtistIds) if (!string.IsNullOrEmpty(a) && seen.Add(a)) yield return a;
    }

    /// <summary>Whether the song has this value of an attribute (per-value rules): a keyword the song carries for attr "keyword", otherwise the attribute's text, ignoring case.</summary>
    public bool HasAttributeValue(string attr, string value)
    {
        if (attr.Length == 0 || value.Length == 0) return false;
        if (attr == "keyword") return Keywords.Any(k => string.Equals(k, value, StringComparison.OrdinalIgnoreCase));
        var v = AttributeValue(attr);
        return v is not null && string.Equals(v.ToString(), value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Value of a song attribute by its web-app field name (used by run-limit rules).</summary>
    public object? AttributeValue(string attr) => attr switch
    {
        "tempo" => Tempo,
        "gender" => Gender,
        "mood" => Mood,
        "key" => Key,
        "energy" => Energy,
        "decade" => Decade,
        "genre" => Genre,
        "language" => Language,
        "automation_category" => AutomationCategory,
        "bpm" => Bpm,
        "album" => Album,
        "title" => Title,
        _ => null,
    };
}

public static class EventTypes
{
    public static readonly Dictionary<string, string> Prefixes = new()
    {
        ["liner"] = "LN", ["jingle"] = "JG", ["sweeper"] = "SW", ["faai"] = "FA", ["spot"] = "SP", ["news"] = "NW", ["promo"] = "PR", ["note"] = "NT", ["spot_break"] = "SB",
    };
    public static readonly string[] All = { "liner", "jingle", "sweeper", "faai", "spot", "news", "promo", "note", "spot_break" };
}

public sealed class Event : Entity
{
    [Col("group_id")] public string? GroupId { get; set; }
    [Col("event_id")] public string EventId { get; set; } = "";
    [Col("title")] public string Title { get; set; } = "";
    [Col("event_type")] public string EventType { get; set; } = "liner";
    [Col("content")] public string Content { get; set; } = "";
    [Col("duration_ms")] public int DurationMs { get; set; }
    [Col("starts_at_seconds")] public int? StartsAtSeconds { get; set; }
    /// <summary>How the element ends, typed in the element setup (a spot break is "L" in the SS32 log when left empty); one character in the Scott/SS32 and WideOrbit logs.</summary>
    [Col("end_style")] public string EndStyle { get; set; } = "";
    /// <summary>"" none, "soft" (*), "hard" (#) or "reset" (.) in the Scott/SS32 file.</summary>
    [Col("sync_style")] public string SyncStyle { get; set; } = "";
    [Col("is_active")] public bool IsActive { get; set; } = true;
    [Col("notes")] public string Notes { get; set; } = "";
}

public sealed class Clock : Entity
{
    [Col("station_id")] public string? StationId { get; set; }
    [Col("name")] public string Name { get; set; } = "";
    [Col("description")] public string Description { get; set; } = "";
    [Col("is_active")] public bool IsActive { get; set; } = true;
    /// <summary>Hidden from the clock list, the Schedule clock choice and the week grid palette; grids that already use it keep working.</summary>
    [Col("is_hidden")] public bool IsHidden { get; set; }
    /// <summary>Clock-wide rule list (same shape as StationRules.Rules), or null.</summary>
    [Col("rules"), JsonCol] public JsonArray? Rules { get; set; }
    /// <summary>{ category_id: [rules] }, or null.</summary>
    [Col("category_rules"), JsonCol] public JsonObject? CategoryRules { get; set; }
    [Col("allowed_category_ids"), JsonCol] public List<string>? AllowedCategoryIds { get; set; }

    [NotMapped] public List<ClockPosition> Positions { get; set; } = new();
}

public sealed class ClockPosition : Entity
{
    [Col("clock_id")] public string ClockId { get; set; } = "";
    [Col("order_index")] public int OrderIndex { get; set; }
    [Col("position_type")] public string PositionType { get; set; } = "music";
    [Col("category_id")] public string? CategoryId { get; set; }
    [Col("alternate_category_ids"), JsonCol] public List<string> AlternateCategoryIds { get; set; } = new();
    [Col("event_id")] public string? EventId { get; set; }
    [Col("offset_seconds")] public int OffsetSeconds { get; set; }
    [Col("is_break")] public bool IsBreak { get; set; }
    [Col("break_duration_ms")] public int BreakDurationMs { get; set; }
    [Col("notes")] public string Notes { get; set; } = "";
    /// <summary>A Timesync only: written to the FAAI log as a Hard instead of a Soft Fixed Time Marker.</summary>
    [Col("hard_sync")] public bool HardSync { get; set; }
}

public sealed class WeekGrid : Entity
{
    [Col("station_id")] public string? StationId { get; set; }
    [Col("name")] public string Name { get; set; } = "";
    [Col("description")] public string Description { get; set; } = "";
    [Col("is_default")] public bool IsDefault { get; set; }
    [Col("is_holiday")] public bool IsHoliday { get; set; }
    /// <summary>168 entries: index = day*24 + hour (day 0 = Monday); each a clock id or null.</summary>
    [Col("slots"), JsonCol] public List<string?> Slots { get; set; } = Enumerable.Repeat<string?>(null, 168).ToList();
}

public sealed class StationRules : Entity
{
    [Col("station_id")] public string? StationId { get; set; }
    [Col("station_name")] public string StationName { get; set; } = "";
    [Col("max_gender_row")] public int MaxGenderRow { get; set; }
    [Col("max_tempo_row")] public int MaxTempoRow { get; set; }
    [Col("max_mood_row")] public int MaxMoodRow { get; set; }
    [Col("max_energy_row")] public int MaxEnergyRow { get; set; }
    [Col("max_key_row")] public int MaxKeyRow { get; set; }
    [Col("max_bpm_change_pct")] public int MaxBpmChangePct { get; set; }
    [Col("keyword_separation_minutes")] public int KeywordSeparationMinutes { get; set; }
    [Col("rules"), JsonCol] public JsonArray? Rules { get; set; }
}

public sealed class ScheduleLog : Entity
{
    [Col("station_id")] public string? StationId { get; set; }
    [Col("station_name")] public string StationName { get; set; } = "";
    [Col("schedule_date")] public DateOnly ScheduleDate { get; set; }
    [Col("clock_id")] public string? ClockId { get; set; }
    [Col("status")] public string Status { get; set; } = "draft";
    [Col("created_at")] public DateTime? CreatedAt { get; set; } = DateTime.UtcNow;
    [Col("generated_at")] public DateTime? GeneratedAt { get; set; }

    [NotMapped] public List<ScheduleEntry> Entries { get; set; } = new();
}

public sealed class ScheduleEntry : Entity
{
    [Col("log_id")] public string LogId { get; set; } = "";
    [Col("position")] public int Position { get; set; }
    [Col("hour")] public int Hour { get; set; }
    [Col("scheduled_time")] public DateTime? ScheduledTime { get; set; }
    [Col("song_id")] public string? SongId { get; set; }
    [Col("category_id")] public string? CategoryId { get; set; }
    [Col("clock_position_id")] public string? ClockPositionId { get; set; }
    [Col("clock_position_type")] public string? ClockPositionType { get; set; }
    [Col("event_id")] public string? EventId { get; set; }
    [Col("rotation_score")] public string? RotationScore { get; set; } = "0.0";
    [Col("rule_violations"), JsonCol] public JsonArray RuleViolations { get; set; } = new();
    [Col("was_manual")] public bool WasManual { get; set; }
    [Col("is_locked")] public bool IsLocked { get; set; }
    /// <summary>When it really aired (from the as-played log or set by hand); null = as scheduled. History uses this in place of scheduled_time.</summary>
    [Col("played_at")] public DateTime? PlayedAt { get; set; }
    /// <summary>null = not reconciled, "played", or "missed" (scheduled but did not air: it no longer counts as a play).</summary>
    [Col("air_status")] public string? AirStatus { get; set; }
    /// <summary>A person set played_at / air_status; the automatic reconcile leaves the entry alone.</summary>
    [Col("air_manual")] public bool AirManual { get; set; }

    /// <summary>Back to "as scheduled" (a different song, or none, now sits here).</summary>
    public void ClearAir() { PlayedAt = null; AirStatus = null; AirManual = false; }

    [NotMapped] public Song? Song { get; set; }
    [NotMapped] public Category? Category { get; set; }
}

public sealed class AppSettings : Entity
{
    public const string SingletonId = "singleton";

    [Col("music_folder")] public string MusicFolder { get; set; } = "";
    [Col("scan_error_csv_path")] public string ScanErrorCsvPath { get; set; } = "";
    [Col("anthropic_api_key")] public string AnthropicApiKey { get; set; } = "";
    [Col("abyssmedia_bpm_path")] public string AbyssmediaBpmPath { get; set; } = "";
    [Col("export_format")] public string ExportFormat { get; set; } = "csv";
    [Col("export_output_path")] public string ExportOutputPath { get; set; } = "";
    /// <summary>What the FAAI/PlayIt log puts in the Track ID column: "cart" (the cut id) or "path" (the audio file's path).</summary>
    [Col("export_audio_id")] public string ExportAudioId { get; set; } = "cart";
    [Col("export_custom_fields"), JsonCol] public JsonNode? ExportCustomFields { get; set; }
    [Col("export2_format")] public string Export2Format { get; set; } = "print_html";
    /// <summary>File name for Output 1 / Output 2 with the tokens YYYY YY MM DD STATION (e.g. DDMMYY.LOG); empty = the format's own default.</summary>
    [Col("export_file_pattern")] public string ExportFilePattern { get; set; } = "";
    [Col("export2_file_pattern")] public string Export2FilePattern { get; set; } = "";
    [Col("export2_output_path")] public string Export2OutputPath { get; set; } = "";
    [Col("print_header")] public string PrintHeader { get; set; } = "";
    [Col("print_columns"), JsonCol] public JsonNode? PrintColumns { get; set; }
    [Col("print_page_numbers")] public string PrintPageNumbers { get; set; } = "1";
    [Col("print_entries_per_page")] public string PrintEntriesPerPage { get; set; } = "0";
    [Col("mailgun_api_key")] public string MailgunApiKey { get; set; } = "";
    [Col("mailgun_domain")] public string MailgunDomain { get; set; } = "";
    [Col("app_base_url")] public string AppBaseUrl { get; set; } = "https://music.scheduleradio.com";
    [Col("intro_null_migrated")] public string IntroNullMigrated { get; set; } = "0";
    [Col("seed_migrated")] public string SeedMigrated { get; set; } = "0";
    [Col("mailgun_key_encrypted")] public string MailgunKeyEncrypted { get; set; } = "0";
    [Col("base_url_migrated")] public string BaseUrlMigrated { get; set; } = "0";
    [Col("tenancy_migrated")] public string TenancyMigrated { get; set; } = "0";
    /// <summary>As-played log (what the automation system says aired): "futuri" (default), "playit" or "custom"; empty templates use the system's own.</summary>
    [Col("as_played_system")] public string? AsPlayedSystem { get; set; } = "futuri";
    [Col("as_played_folder")] public string? AsPlayedFolder { get; set; } = "";
    [Col("as_played_file")] public string? AsPlayedFile { get; set; } = "";
    /// <summary>The custom system's overrides: delimiter, hasHeader, timeColumn, artistColumn, titleColumn, timeFormats.</summary>
    [Col("as_played_format"), JsonCol] public JsonNode? AsPlayedFormat { get; set; }
    [Col("as_played_auto")] public bool AsPlayedAuto { get; set; }
    /// <summary>HH:mm each day when the previous day's as-played file is reconciled automatically.</summary>
    [Col("as_played_time")] public string? AsPlayedTime { get; set; } = "09:00";
    /// <summary>Which file the daily run reads: 0 = the one dated today (the export is named for the day it is made and covers the previous 24 hours), 1 = dated yesterday.</summary>
    [Col("as_played_day_offset")] public int AsPlayedDayOffset { get; set; }
    /// <summary>Per station, the last day reconciled automatically: "stationId=yyyy-MM-dd" entries joined by ";".</summary>
    [Col("as_played_last_run")] public string? AsPlayedLastRun { get; set; } = "";

    public bool PrintPageNumbersBool => PrintPageNumbers is "1" or "True" or "true";
    public int PrintEntriesPerPageInt => int.TryParse(PrintEntriesPerPage, out var n) ? n : 0;
}
