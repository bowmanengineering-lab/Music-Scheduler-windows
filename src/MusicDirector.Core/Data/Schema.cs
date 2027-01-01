using Microsoft.Data.Sqlite;
using MusicDirector.Core.Models;

namespace MusicDirector.Core.Data;

/// <summary>
/// Creates and upgrades the database. The DDL mirrors what the web app's SQLAlchemy models
/// produce (same tables, columns, types and indexes) and the column migrations are the same
/// list, so a database made by either program opens in the other.
/// </summary>
public static class Schema
{
    public static string TableFor(string typeName) => typeName switch
    {
        nameof(BroadcastGroup) => "broadcast_groups",
        nameof(Region) => "regions",
        nameof(Market) => "markets",
        nameof(Station) => "stations",
        nameof(Artist) => "artists",
        nameof(Category) => "categories",
        nameof(Song) => "songs",
        nameof(Event) => "events",
        nameof(Clock) => "clocks",
        nameof(ClockPosition) => "clock_positions",
        nameof(WeekGrid) => "week_grids",
        nameof(StationRules) => "station_rules",
        nameof(ScheduleLog) => "schedule_logs",
        nameof(ScheduleEntry) => "schedule_entries",
        nameof(AppSettings) => "app_settings",
        _ => throw new InvalidOperationException($"No table for {typeName}"),
    };

    private static readonly string[] CreateTables =
    {
        """
        CREATE TABLE IF NOT EXISTS broadcast_groups (
            id VARCHAR NOT NULL, name VARCHAR NOT NULL, short_code VARCHAR(8) NOT NULL,
            is_active BOOLEAN, created_at DATETIME, licensed_stations INTEGER, license_manual BOOLEAN,
            PRIMARY KEY (id), UNIQUE (name))
        """,
        """
        CREATE TABLE IF NOT EXISTS regions (
            id VARCHAR NOT NULL, group_id VARCHAR NOT NULL, name VARCHAR NOT NULL, is_active BOOLEAN,
            PRIMARY KEY (id), FOREIGN KEY(group_id) REFERENCES broadcast_groups (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS markets (
            id VARCHAR NOT NULL, region_id VARCHAR NOT NULL, name VARCHAR NOT NULL, is_active BOOLEAN,
            PRIMARY KEY (id), FOREIGN KEY(region_id) REFERENCES regions (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS stations (
            id VARCHAR NOT NULL, name VARCHAR NOT NULL, short_code VARCHAR(8) NOT NULL, market_id VARCHAR,
            is_active BOOLEAN, created_at DATETIME,
            PRIMARY KEY (id), UNIQUE (name), UNIQUE (short_code))
        """,
        """
        CREATE TABLE IF NOT EXISTS air_extras (
            id VARCHAR NOT NULL, station_id VARCHAR NOT NULL, song_id VARCHAR NOT NULL, played_at DATETIME NOT NULL, source VARCHAR, created_at DATETIME,
            PRIMARY KEY (id), UNIQUE (station_id, song_id, played_at))
        """,
        """
        CREATE TABLE IF NOT EXISTS watch_events (
            id VARCHAR NOT NULL, group_id VARCHAR, category_id VARCHAR, at DATETIME, kind VARCHAR, path VARCHAR, message VARCHAR,
            PRIMARY KEY (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS watch_seen (
            group_id TEXT NOT NULL, path_key TEXT NOT NULL, size INTEGER NOT NULL, ticks INTEGER NOT NULL,
            PRIMARY KEY (group_id, path_key)
        );
        CREATE TABLE IF NOT EXISTS import_sources (
            id VARCHAR NOT NULL, station_id VARCHAR NOT NULL, kind VARCHAR NOT NULL, source_name VARCHAR, source_station_call VARCHAR,
            backup_date DATETIME, imported_at DATETIME, last_updated_at DATETIME,
            PRIMARY KEY (id), UNIQUE (station_id, kind))
        """,
        """
        CREATE TABLE IF NOT EXISTS import_keys (
            id VARCHAR NOT NULL, station_id VARCHAR NOT NULL, entity VARCHAR NOT NULL, external_id VARCHAR NOT NULL, local_id VARCHAR NOT NULL, snapshot VARCHAR, origin VARCHAR,
            PRIMARY KEY (id), UNIQUE (station_id, entity, external_id))
        """,
        """
        CREATE TABLE IF NOT EXISTS watch_pending (
            id VARCHAR NOT NULL, group_id VARCHAR, category_id VARCHAR, song_id VARCHAR NOT NULL, added_at DATETIME, tries INTEGER DEFAULT 0,
            PRIMARY KEY (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS users (
            id VARCHAR NOT NULL, username VARCHAR NOT NULL, display_name VARCHAR, hashed_password VARCHAR,
            role VARCHAR NOT NULL, is_active BOOLEAN, scope_type VARCHAR, scope_id VARCHAR,
            invite_token VARCHAR, invite_token_expires DATETIME, reset_token VARCHAR, reset_token_expires DATETIME,
            token_version INTEGER DEFAULT 0 NOT NULL, created_at DATETIME,
            PRIMARY KEY (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS artists (
            id VARCHAR NOT NULL, group_id VARCHAR, name VARCHAR NOT NULL, aliases JSON, linked_artist_ids JSON, notes VARCHAR,
            PRIMARY KEY (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS categories (
            id VARCHAR NOT NULL, group_id VARCHAR, name VARCHAR NOT NULL, short_code VARCHAR(3) NOT NULL, color VARCHAR(7),
            category_type VARCHAR NOT NULL, non_music_type VARCHAR NOT NULL, rest_period_minutes INTEGER,
            scheduling_order INTEGER, priority INTEGER, is_active BOOLEAN, notes VARCHAR,
            PRIMARY KEY (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS songs (
            id VARCHAR NOT NULL, group_id VARCHAR, title VARCHAR NOT NULL, artist_id VARCHAR NOT NULL, album VARCHAR, isrc VARCHAR,
            duration_ms INTEGER, intro_duration_ms INTEGER, outro_duration_ms INTEGER, segue_point_ms INTEGER,
            cut_id VARCHAR, automation_category VARCHAR, file_path VARCHAR, category_id VARCHAR NOT NULL,
            genre VARCHAR, sound_codes JSON, release_year INTEGER, decade VARCHAR, added_date DATETIME,
            tempo VARCHAR, bpm INTEGER, energy INTEGER, mood VARCHAR, "key" VARCHAR, keywords JSON,
            gender VARCHAR, language VARCHAR, is_active BOOLEAN, is_holdback BOOLEAN, max_plays_per_day INTEGER,
            min_rest_minutes INTEGER, priority_override INTEGER, daypart_restrictions JSON, secondary_artist_ids JSON,
            last_scheduled_at DATETIME, last_aired_at DATETIME, play_count_total INTEGER, play_count_30d INTEGER,
            play_count_7d INTEGER, notes VARCHAR, created_at DATETIME, updated_at DATETIME,
            PRIMARY KEY (id), FOREIGN KEY(artist_id) REFERENCES artists (id), FOREIGN KEY(category_id) REFERENCES categories (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS events (
            id VARCHAR NOT NULL, group_id VARCHAR, event_id VARCHAR NOT NULL, title VARCHAR NOT NULL, event_type VARCHAR NOT NULL,
            content VARCHAR, duration_ms INTEGER, starts_at_seconds INTEGER, is_active BOOLEAN, notes VARCHAR,
            PRIMARY KEY (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS clocks (
            id VARCHAR NOT NULL, station_id VARCHAR, name VARCHAR NOT NULL, description VARCHAR, is_active BOOLEAN,
            rules JSON, category_rules JSON, allowed_category_ids JSON,
            PRIMARY KEY (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS clock_positions (
            id VARCHAR NOT NULL, clock_id VARCHAR NOT NULL, order_index INTEGER NOT NULL, position_type VARCHAR,
            category_id VARCHAR, alternate_category_ids JSON, event_id VARCHAR, offset_seconds INTEGER,
            is_break BOOLEAN, break_duration_ms INTEGER, notes VARCHAR,
            PRIMARY KEY (id), FOREIGN KEY(clock_id) REFERENCES clocks (id), FOREIGN KEY(category_id) REFERENCES categories (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS week_grids (
            id VARCHAR NOT NULL, station_id VARCHAR, name VARCHAR NOT NULL, description VARCHAR, is_default BOOLEAN,
            is_holiday BOOLEAN, slots JSON,
            PRIMARY KEY (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS grid_assignments (
            id VARCHAR NOT NULL, station_id VARCHAR NOT NULL, grid_id VARCHAR NOT NULL, start_date DATE NOT NULL, end_date DATE NOT NULL,
            repeat_yearly BOOLEAN DEFAULT 0, note VARCHAR DEFAULT '', created_at DATETIME, origin VARCHAR DEFAULT '',
            PRIMARY KEY (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS station_rules (
            id VARCHAR NOT NULL, station_id VARCHAR, station_name VARCHAR, max_gender_row INTEGER, max_tempo_row INTEGER,
            max_mood_row INTEGER, max_energy_row INTEGER, max_key_row INTEGER, max_bpm_change_pct INTEGER,
            keyword_separation_minutes INTEGER, rules JSON,
            PRIMARY KEY (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS schedule_logs (
            id VARCHAR NOT NULL, station_id VARCHAR, station_name VARCHAR, schedule_date DATE NOT NULL, clock_id VARCHAR,
            status VARCHAR, created_at DATETIME, generated_at DATETIME,
            PRIMARY KEY (id), FOREIGN KEY(clock_id) REFERENCES clocks (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS schedule_entries (
            id VARCHAR NOT NULL, log_id VARCHAR NOT NULL, position INTEGER NOT NULL, hour INTEGER NOT NULL,
            scheduled_time DATETIME, song_id VARCHAR, category_id VARCHAR, clock_position_id VARCHAR,
            clock_position_type VARCHAR, event_id VARCHAR, rotation_score VARCHAR, rule_violations JSON,
            was_manual BOOLEAN, is_locked BOOLEAN,
            PRIMARY KEY (id), FOREIGN KEY(log_id) REFERENCES schedule_logs (id), FOREIGN KEY(song_id) REFERENCES songs (id),
            FOREIGN KEY(category_id) REFERENCES categories (id), FOREIGN KEY(clock_position_id) REFERENCES clock_positions (id))
        """,
        """
        CREATE TABLE IF NOT EXISTS app_settings (
            id VARCHAR NOT NULL, music_folder VARCHAR, scan_error_csv_path VARCHAR, anthropic_api_key VARCHAR,
            abyssmedia_bpm_path VARCHAR, export_format VARCHAR, export_output_path VARCHAR, export_custom_fields JSON,
            export2_format VARCHAR, export2_output_path VARCHAR, print_header VARCHAR, print_columns JSON,
            print_page_numbers VARCHAR, print_entries_per_page VARCHAR, mailgun_api_key VARCHAR, mailgun_domain VARCHAR,
            app_base_url VARCHAR, intro_null_migrated VARCHAR, seed_migrated VARCHAR, mailgun_key_encrypted VARCHAR,
            PRIMARY KEY (id))
        """,
    };

    // Columns added after the first release (table, column, definition). Mostly the web app's database._MIGRATIONS list; songs.secondary_artist_ids is desktop-only until the web app is ported.
    private static readonly (string Table, string Column, string Def)[] ColumnMigrations =
    {
        ("categories", "category_type", "VARCHAR DEFAULT 'music' NOT NULL"),
        ("categories", "non_music_type", "VARCHAR DEFAULT '' NOT NULL"),
        ("songs", "cut_id", "VARCHAR DEFAULT ''"),
        ("songs", "file_path", "VARCHAR DEFAULT ''"),
        ("clock_positions", "event_id", "VARCHAR DEFAULT NULL"),
        ("clock_positions", "hard_sync", "BOOLEAN DEFAULT 0"),
        ("schedule_entries", "event_id", "VARCHAR DEFAULT NULL"),
        ("songs", "bpm", "INTEGER DEFAULT 0"),
        ("categories", "watch_folder", "VARCHAR DEFAULT ''"),
        ("categories", "watch_enabled", "BOOLEAN DEFAULT 0"),
        ("categories", "watch_subfolders", "BOOLEAN DEFAULT 0"),
        ("categories", "watch_options", "VARCHAR DEFAULT ''"),
        ("categories", "watch_since", "DATETIME"),
        ("songs", "secondary_artist_ids", "JSON DEFAULT '[]'"),
        ("songs", "key", "VARCHAR DEFAULT ''"),
        ("songs", "keywords", "JSON DEFAULT '[]'"),
        ("categories", "artist_separation_minutes", "INTEGER DEFAULT 0"),
        ("station_rules", "keyword_separation_minutes", "INTEGER DEFAULT 0"),
        ("songs", "automation_category", "VARCHAR DEFAULT ''"),
        ("songs", "end_style", "VARCHAR DEFAULT ''"),
        ("songs", "sync_style", "VARCHAR DEFAULT ''"),
        ("events", "sync_style", "VARCHAR DEFAULT ''"),
        ("events", "end_style", "VARCHAR DEFAULT ''"),
        ("categories", "scheduling_order", "INTEGER DEFAULT 0"),
        ("clocks", "rules", "JSON DEFAULT NULL"),
        ("clocks", "is_hidden", "BOOLEAN DEFAULT 0"),
        ("station_rules", "rules", "JSON DEFAULT NULL"),
        ("app_settings", "scan_error_csv_path", "VARCHAR DEFAULT ''"),
        ("app_settings", "anthropic_api_key", "VARCHAR DEFAULT ''"),
        ("app_settings", "abyssmedia_bpm_path", "VARCHAR DEFAULT ''"),
        ("app_settings", "export_format", "VARCHAR DEFAULT 'csv'"),
        ("app_settings", "export_output_path", "VARCHAR DEFAULT ''"),
        ("app_settings", "export_audio_id", "VARCHAR DEFAULT 'cart'"),
        ("app_settings", "export_custom_fields", "JSON DEFAULT NULL"),
        ("app_settings", "export2_format", "VARCHAR DEFAULT 'print_html'"),
        ("app_settings", "export2_output_path", "VARCHAR DEFAULT ''"),
        ("app_settings", "export_file_pattern", "VARCHAR DEFAULT ''"),
        ("app_settings", "export2_file_pattern", "VARCHAR DEFAULT ''"),
        ("app_settings", "print_header", "VARCHAR DEFAULT ''"),
        ("app_settings", "print_columns", "JSON DEFAULT NULL"),
        ("app_settings", "print_page_numbers", "INTEGER DEFAULT 1"),
        ("app_settings", "print_entries_per_page", "INTEGER DEFAULT 0"),
        ("clock_positions", "is_break", "BOOLEAN DEFAULT 0"),
        ("import_keys", "origin", "VARCHAR DEFAULT NULL"),
        ("clock_positions", "break_duration_ms", "INTEGER DEFAULT 0"),
        ("events", "starts_at_seconds", "INTEGER DEFAULT NULL"),
        ("schedule_entries", "clock_position_type", "VARCHAR DEFAULT NULL"),
        ("clocks", "allowed_category_ids", "JSON DEFAULT NULL"),
        ("clocks", "category_rules", "JSON DEFAULT NULL"),
        ("app_settings", "intro_null_migrated", "INTEGER DEFAULT 0"),
        ("app_settings", "seed_migrated", "INTEGER DEFAULT 0"),
        ("app_settings", "mailgun_api_key", "VARCHAR DEFAULT ''"),
        ("app_settings", "mailgun_domain", "VARCHAR DEFAULT ''"),
        ("app_settings", "app_base_url", "VARCHAR DEFAULT 'https://music.scheduleradio.com'"),
        ("stations", "market_id", "VARCHAR DEFAULT NULL"),
        ("stations", "faai_url", "VARCHAR DEFAULT ''"),
        ("stations", "faai_key_encrypted", "VARCHAR DEFAULT ''"),
        ("stations", "faai_station_identifier", "VARCHAR DEFAULT ''"),
        ("stations", "license_state", "VARCHAR DEFAULT NULL"),
        ("users", "scope_type", "VARCHAR DEFAULT NULL"),
        ("users", "scope_id", "VARCHAR DEFAULT NULL"),
        ("users", "invite_token", "VARCHAR DEFAULT NULL"),
        ("users", "invite_token_expires", "DATETIME DEFAULT NULL"),
        ("users", "reset_token", "VARCHAR DEFAULT NULL"),
        ("users", "reset_token_expires", "DATETIME DEFAULT NULL"),
        ("broadcast_groups", "licensed_stations", "INTEGER DEFAULT NULL"),
        ("broadcast_groups", "license_manual", "INTEGER DEFAULT 0"),
        ("app_settings", "mailgun_key_encrypted", "INTEGER DEFAULT 0"),
        ("app_settings", "base_url_migrated", "INTEGER DEFAULT 0"),
        ("users", "token_version", "INTEGER DEFAULT 0 NOT NULL"),
        ("songs", "group_id", "VARCHAR DEFAULT NULL"),
        ("artists", "group_id", "VARCHAR DEFAULT NULL"),
        ("categories", "group_id", "VARCHAR DEFAULT NULL"),
        ("events", "group_id", "VARCHAR DEFAULT NULL"),
        ("clocks", "station_id", "VARCHAR DEFAULT NULL"),
        ("week_grids", "station_id", "VARCHAR DEFAULT NULL"),
        ("station_rules", "station_id", "VARCHAR DEFAULT NULL"),
        ("schedule_logs", "station_id", "VARCHAR DEFAULT NULL"),
        ("app_settings", "tenancy_migrated", "INTEGER DEFAULT 0"),
        // As-played reconciliation: what actually aired. played_at is the real air time, air_status NULL (not reconciled) / played / missed
        // (scheduled but did not air), air_manual set when a person made the call (the automatic pass never overwrites it).
        ("schedule_entries", "played_at", "DATETIME DEFAULT NULL"),
        ("schedule_entries", "air_status", "VARCHAR DEFAULT NULL"),
        ("schedule_entries", "air_manual", "BOOLEAN DEFAULT 0"),
        ("app_settings", "as_played_system", "VARCHAR DEFAULT 'futuri'"),
        ("app_settings", "as_played_folder", "VARCHAR DEFAULT ''"),
        ("app_settings", "as_played_file", "VARCHAR DEFAULT ''"),
        ("app_settings", "as_played_format", "JSON DEFAULT NULL"),
        ("app_settings", "as_played_auto", "BOOLEAN DEFAULT 0"),
        ("app_settings", "as_played_time", "VARCHAR DEFAULT '09:00'"),
        ("app_settings", "as_played_day_offset", "INTEGER DEFAULT 0"),
        ("app_settings", "as_played_last_run", "VARCHAR DEFAULT ''"),
    };

    private static readonly (string Name, string Table, string Columns, bool Unique)[] Indexes =
    {
        ("ix_users_username", "users", "username", true),
        ("ix_regions_group_id", "regions", "group_id", false),
        ("ix_markets_region_id", "markets", "region_id", false),
        ("ix_artists_name", "artists", "name", false),
        ("ix_songs_title", "songs", "title", false),
        ("ix_songs_cut_id", "songs", "cut_id", false),
        ("ix_events_event_id", "events", "event_id", false),
        ("ix_station_rules_station_name", "station_rules", "station_name", true),
        ("ix_schedule_entries_log_id", "schedule_entries", "log_id", false),
        ("ix_schedule_entries_song_id", "schedule_entries", "song_id", false),
        ("ix_schedule_logs_station_date", "schedule_logs", "station_name, schedule_date", false),
        ("ix_songs_category_id", "songs", "category_id", false),
        ("ix_songs_artist_id", "songs", "artist_id", false),
        ("ix_songs_file_path", "songs", "file_path", false),
        ("ix_clock_positions_clock_id", "clock_positions", "clock_id", false),
        ("ix_songs_group_id", "songs", "group_id", false),
        ("ix_artists_group_id", "artists", "group_id", false),
        ("ix_categories_group_id", "categories", "group_id", false),
        ("ix_events_group_id", "events", "group_id", false),
        ("ix_clocks_station_id", "clocks", "station_id", false),
        ("ix_air_extras_station_played", "air_extras", "station_id, played_at", false),
        ("ix_air_extras_song_id", "air_extras", "song_id", false),
        ("ix_week_grids_station_id", "week_grids", "station_id", false),
        ("ix_grid_assignments_station_start", "grid_assignments", "station_id, start_date", false),
        ("ix_grid_assignments_grid_id", "grid_assignments", "grid_id", false),
        ("ix_station_rules_station_id", "station_rules", "station_id", false),
        ("ix_schedule_logs_station_id", "schedule_logs", "station_id", false),
        ("uq_events_group_event_id", "events", "group_id, event_id", true),
    };

    public sealed record InitReport(List<string> Notes);

    /// <summary>Create missing tables, add missing columns, make indexes, run the one-time data
    /// migrations, then make sure a group, market and station exist for a local install.</summary>
    public static InitReport Initialize(Db db)
    {
        var notes = new List<string>();
        using var c = db.Open();
        using (var tx = c.BeginTransaction())
        {
            foreach (var ddl in CreateTables) Db.Execute(c, ddl, tx: tx);
            foreach (var (table, column, def) in ColumnMigrations)
            {
                var existing = Db.Rows(c, $"PRAGMA table_info({table})", tx: tx).Select(r => r[1]!.ToString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!existing.Contains(column))
                {
                    var col = column == "key" ? "\"key\"" : column;
                    Db.Execute(c, $"ALTER TABLE {table} ADD COLUMN {col} {def}", tx: tx);
                    // the daily as-played run used to read yesterday's file: an install that already had it switched on keeps doing so (once, when the column is made)
                    if (table == "app_settings" && column == "as_played_day_offset")
                        Db.Execute(c, "UPDATE app_settings SET as_played_day_offset = 1 WHERE as_played_auto = 1", tx: tx);
                }
            }
            // Event ids were once unique across the install; make them unique per group
            var idx = Db.Rows(c, "PRAGMA index_list(events)", tx: tx);
            foreach (var row in idx)
            {
                if (row[1]?.ToString() == "ix_events_event_id" && Convert.ToInt64(row[2]) == 1)
                {
                    Db.Execute(c, "DROP INDEX ix_events_event_id", tx: tx);
                }
            }
            foreach (var (name, table, cols, unique) in Indexes)
            {
                var quoted = string.Join(", ", cols.Split(',').Select(s => Db.Quote(s.Trim())));
                try { Db.Execute(c, $"CREATE {(unique ? "UNIQUE " : "")}INDEX IF NOT EXISTS {name} ON {table} ({quoted})", tx: tx); }
                catch (SqliteException e) when (unique)
                {
                    // An older web database may hold duplicates the web never indexed; keep opening it
                    notes.Add($"Index {name} not created: {e.Message}");
                }
            }
            // wording of imported notes: no scheduler is named in what the program shows (the import marker and the origin tag keep their own ids)
            foreach (var (table, col, from, to) in new[]
            {
                ("artists", "notes", "Natural Music artist separation:", "Artist separation:"),
                ("artists", "notes", "Made from the Natural Music protection group", "Made from the protection group"),
                ("songs", "notes", "Natural Music song ", "Imported song "),
                ("categories", "notes", "Imported from Natural Music", "Imported"),
                ("clocks", "description", "Natural Music clock ", "Imported clock "),
                ("week_grids", "description", "Natural Music setup ", "Imported setup "),
                ("grid_assignments", "note", "Natural Music setup ", "Imported setup "),
            })
            {
                try { Db.Execute(c, $"UPDATE {table} SET {col} = REPLACE({col}, '{from}', '{to}') WHERE {col} LIKE '%{from}%'", tx: tx); }
                catch (SqliteException) { /* a table or column this database does not have */ }
            }
            // Settings row
            if (Db.ScalarLong(c, "SELECT COUNT(*) FROM app_settings", tx: tx) == 0)
            {
                Db.Insert(c, new AppSettings { Id = AppSettings.SingletonId }, tx, orIgnore: true);
            }
            // One-time migrations (same semantics as the web app)
            var flag = Db.Scalar(c, "SELECT intro_null_migrated FROM app_settings ORDER BY rowid LIMIT 1", tx: tx);
            if (flag is long l && l == 0)
            {
                Db.Execute(c, "UPDATE songs SET intro_duration_ms = NULL WHERE intro_duration_ms = 0", tx: tx);
                Db.Execute(c, "UPDATE app_settings SET intro_null_migrated = 1", tx: tx);
            }
            else if (flag is string s && s == "0")
            {
                Db.Execute(c, "UPDATE app_settings SET intro_null_migrated = 1", tx: tx);
            }
            var urlFlag = Db.Scalar(c, "SELECT base_url_migrated FROM app_settings ORDER BY rowid LIMIT 1", tx: tx);
            if (urlFlag is long ul && ul == 0 || urlFlag is string us && us == "0")
            {
                Db.Execute(c, "UPDATE app_settings SET app_base_url = 'https://music.scheduleradio.com' WHERE app_base_url IN ('https://scheduleradio.com', 'https://scheduleradio.com/')", tx: tx);
                Db.Execute(c, "UPDATE app_settings SET base_url_migrated = 1", tx: tx);
            }
            tx.Commit();
        }

        MigrateToTenancy(c, notes);
        EnsureScheduleLogUniqueIndex(c, notes);
        return new InitReport(notes);
    }

    /// <summary>Port of database.migrate_to_tenancy for a single-tenant database, plus the
    /// local bootstrap: a fresh database gets "Default Group" / "Default" region and market / a
    /// first station called "My Station" so the app is usable at once.</summary>
    private static void MigrateToTenancy(SqliteConnection c, List<string> notes)
    {
        using var tx = c.BeginTransaction();
        var flag = Db.Scalar(c, "SELECT tenancy_migrated FROM app_settings ORDER BY rowid LIMIT 1", tx: tx);
        bool pending = flag is null || (flag is long l && l == 0) || (flag is string s && s == "0");

        var groups = Db.Rows(c, "SELECT id, name FROM broadcast_groups ORDER BY rowid", tx: tx);
        var stationGroup = StationGroups(c, tx);
        var stations = Db.Rows(c, "SELECT id, name, short_code FROM stations ORDER BY created_at IS NULL, created_at, rowid", tx: tx);
        var homeless = stations.Where(st => !stationGroup.ContainsKey(st[0]!.ToString()!)).ToList();
        string[] libraryTables = { "songs", "artists", "categories", "events" };
        string[] stationTables = { "clocks", "week_grids", "station_rules", "schedule_logs" };
        bool unowned = libraryTables.Any(t => Db.Scalar(c, $"SELECT 1 FROM {t} WHERE group_id IS NULL LIMIT 1", tx: tx) is not null)
                    || stationTables.Any(t => Db.Scalar(c, $"SELECT 1 FROM {t} WHERE station_id IS NULL LIMIT 1", tx: tx) is not null);

        // Same rules as the web app: run once (flag 0), never guess between several groups.
        // The only local extra is the bootstrap of an empty database (no groups, no stations).
        bool emptyDb = groups.Count == 0 && stations.Count == 0;
        if (!pending && !emptyDb)
        {
            if (homeless.Count > 0 || unowned) notes.Add("Some stations or data have no group; fix that in the web app's Admin page (nothing was changed).");
            tx.Commit();
            return;
        }

        string? target = null;
        if (groups.Count == 1) target = groups[0][0]!.ToString();
        else if (groups.Count > 1 && (homeless.Count > 0 || unowned))
        {
            notes.Add($"{groups.Count} groups exist and some data has no owner; the tenancy migration was not run. Run the web app with MD_TENANCY_GROUP set, or fix ownership in its Admin page.");
            tx.Commit();
            return;
        }

        Db.Execute(c, "UPDATE app_settings SET tenancy_migrated = 2 WHERE rowid = (SELECT MIN(rowid) FROM app_settings)", tx: tx);

        var now = DateTime.UtcNow;
        if (target is null && (homeless.Count > 0 || unowned || stations.Count == 0))
        {
            target = Guid.NewGuid().ToString();
            Db.Insert(c, new BroadcastGroup { Id = target, Name = "Default Group", ShortCode = "DEFAULT", IsActive = true, CreatedAt = now }, tx);
            notes.Add("Created 'Default Group'.");
        }
        if (target is not null && (homeless.Count > 0 || stations.Count == 0))
        {
            var region = new Region { GroupId = target, Name = "Default", IsActive = true };
            var market = new Market { RegionId = region.Id, Name = "Default", IsActive = true };
            Db.Insert(c, region, tx);
            Db.Insert(c, market, tx);
            foreach (var st in homeless)
            {
                Db.Execute(c, "UPDATE stations SET market_id = @m WHERE id = @s", new { m = market.Id, s = st[0]!.ToString() }, tx);
                stationGroup[st[0]!.ToString()!] = target;
                notes.Add($"Station '{st[1]}' had no market; moved to the Default market.");
            }
            if (stations.Count == 0)
            {
                var station = new Station { Name = "My Station", ShortCode = "MYST", MarketId = market.Id, IsActive = true, CreatedAt = now };
                Db.Insert(c, station, tx);
                stations = Db.Rows(c, "SELECT id, name, short_code FROM stations ORDER BY created_at IS NULL, created_at, rowid", tx: tx);
                stationGroup[station.Id] = target;
                notes.Add("Created station 'My Station'.");
            }
        }
        if (target is not null)
        {
            foreach (var t in libraryTables)
            {
                var n = Db.Execute(c, $"UPDATE {t} SET group_id = @g WHERE group_id IS NULL", new { g = target }, tx);
                if (n > 0) notes.Add($"{n} {t} assigned to the group.");
            }
        }
        foreach (var st in stations)
        {
            Db.Execute(c, "UPDATE schedule_logs SET station_id = @s WHERE station_id IS NULL AND station_name = @n AND station_name != ''",
                new { s = st[0]!.ToString(), n = st[1]!.ToString() }, tx);
        }
        var inTarget = stations.Where(st => stationGroup.TryGetValue(st[0]!.ToString()!, out var g) && g == target).ToList();
        var primary = inTarget.FirstOrDefault();
        if (primary is not null)
        {
            var others = inTarget.Skip(1).ToList();
            var clocks = Db.Rows(c, "SELECT id FROM clocks WHERE station_id IS NULL ORDER BY rowid", tx: tx).Select(r => r[0]!.ToString()!).ToList();
            var grids = Db.Rows(c, "SELECT id, slots FROM week_grids WHERE station_id IS NULL ORDER BY rowid", tx: tx);
            var rules = Db.Rows(c, "SELECT id FROM station_rules WHERE station_id IS NULL ORDER BY rowid", tx: tx).Select(r => r[0]!.ToString()!).ToList();
            foreach (var other in others)
            {
                var sid = other[0]!.ToString()!;
                var positionMap = new Dictionary<string, string>();
                var clockMap = new Dictionary<string, string>();
                foreach (var cid in clocks) clockMap[cid] = CopyClock(c, tx, cid, sid, positionMap);
                foreach (var (oldId, newId) in clockMap)
                    Db.Execute(c, "UPDATE schedule_logs SET clock_id = @new WHERE station_id = @s AND clock_id = @old", new { @new = newId, old = oldId, s = sid }, tx);
                foreach (var (oldId, newId) in positionMap)
                    Db.Execute(c, "UPDATE schedule_entries SET clock_position_id = @new WHERE clock_position_id = @old AND log_id IN (SELECT id FROM schedule_logs WHERE station_id = @s)",
                        new { @new = newId, old = oldId, s = sid }, tx);
                foreach (var g in grids)
                {
                    var slots = new List<string?>();
                    try
                    {
                        var arr = System.Text.Json.Nodes.JsonNode.Parse(g[1]?.ToString() ?? "[]") as System.Text.Json.Nodes.JsonArray;
                        if (arr is not null) slots = arr.Select(x => x?.GetValue<string>()).ToList();
                    }
                    catch { }
                    if (slots.Count != 168) slots = Enumerable.Repeat<string?>(null, 168).ToList();
                    var newSlots = System.Text.Json.JsonSerializer.Serialize(slots.Select(x => x is not null && clockMap.TryGetValue(x, out var m) ? m : x));
                    CopyRow(c, tx, "week_grids", g[0]!.ToString()!, new Dictionary<string, object?> { ["station_id"] = sid, ["slots"] = newSlots });
                }
                foreach (var rid in rules.Take(1))
                    CopyRow(c, tx, "station_rules", rid, new Dictionary<string, object?> { ["station_id"] = sid, ["station_name"] = sid });
            }
            foreach (var t in stationTables)
            {
                var n = Db.Execute(c, $"UPDATE {t} SET station_id = @s WHERE station_id IS NULL", new { s = primary[0]!.ToString() }, tx);
                if (n > 0) notes.Add($"{n} {t} assigned to station '{primary[1]}'.");
            }
        }
        tx.Commit();
    }

    private static Dictionary<string, string> StationGroups(SqliteConnection c, SqliteTransaction tx)
    {
        var rows = Db.Rows(c, "SELECT s.id, g.id FROM stations s JOIN markets m ON m.id = s.market_id JOIN regions r ON r.id = m.region_id JOIN broadcast_groups g ON g.id = r.group_id", tx: tx);
        return rows.ToDictionary(r => r[0]!.ToString()!, r => r[1]!.ToString()!);
    }

    private static string CopyRow(SqliteConnection c, SqliteTransaction tx, string table, string oldId, Dictionary<string, object?> fixedCols)
    {
        var newId = Guid.NewGuid().ToString();
        var cols = Db.Rows(c, $"PRAGMA table_info({table})", tx: tx).Select(r => r[1]!.ToString()!).ToList();
        var rest = cols.Where(x => x != "id" && !fixedCols.ContainsKey(x)).ToList();
        var names = string.Join(", ", new[] { "id" }.Concat(fixedCols.Keys).Concat(rest).Select(Db.Quote));
        var values = string.Join(", ", new[] { "@_new" }.Concat(fixedCols.Keys.Select(k => "@" + k)).Concat(rest.Select(Db.Quote)));
        var args = new Dictionary<string, object?> { ["_new"] = newId, ["_old"] = oldId };
        foreach (var (k, v) in fixedCols) args[k] = v;
        Db.Execute(c, $"INSERT INTO {table} ({names}) SELECT {values} FROM {table} WHERE id = @_old", args, tx);
        return newId;
    }

    private static string CopyClock(SqliteConnection c, SqliteTransaction tx, string clockId, string stationId, Dictionary<string, string> positionMap)
    {
        var newId = CopyRow(c, tx, "clocks", clockId, new Dictionary<string, object?> { ["station_id"] = stationId });
        foreach (var row in Db.Rows(c, "SELECT id FROM clock_positions WHERE clock_id = @c ORDER BY rowid", new { c = clockId }, tx))
        {
            var pid = row[0]!.ToString()!;
            positionMap[pid] = CopyRow(c, tx, "clock_positions", pid, new Dictionary<string, object?> { ["clock_id"] = newId });
        }
        return newId;
    }

    /// <summary>One log per station per day, unless the data already holds duplicates.</summary>
    public static bool EnsureScheduleLogUniqueIndex(SqliteConnection c, List<string>? notes = null)
    {
        var dup = Db.Rows(c, "SELECT station_id, schedule_date, COUNT(*) FROM schedule_logs WHERE station_id IS NOT NULL GROUP BY station_id, schedule_date HAVING COUNT(*) > 1 LIMIT 1");
        if (dup.Count > 0)
        {
            notes?.Add($"Duplicate logs exist (station {dup[0][0]} on {dup[0][1]}); the unique log index was not created.");
            return false;
        }
        Db.Execute(c, "CREATE UNIQUE INDEX IF NOT EXISTS uq_schedule_logs_station_id_date ON schedule_logs (station_id, schedule_date)");
        Db.Execute(c, "DROP INDEX IF EXISTS uq_schedule_logs_station_date");
        return true;
    }
}
