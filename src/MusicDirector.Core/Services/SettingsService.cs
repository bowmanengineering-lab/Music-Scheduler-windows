using System.Text.Json.Nodes;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Security;

namespace MusicDirector.Core.Services;

public sealed class SettingsService
{
    private readonly Db _db;
    public SecretStore Secrets { get; }

    public SettingsService(Db db)
    {
        _db = db;
        Secrets = new SecretStore(db.Path);
    }

    /// <summary>The one settings row (the oldest, if an old race left two), created if missing.</summary>
    public AppSettings Get()
    {
        using var c = _db.Open();
        var s = Db.QueryOne<AppSettings>(c, "SELECT * FROM app_settings ORDER BY rowid LIMIT 1");
        if (s is null)
        {
            s = new AppSettings { Id = AppSettings.SingletonId };
            Db.Insert(c, s, orIgnore: true);
            s = Db.QueryOne<AppSettings>(c, "SELECT * FROM app_settings ORDER BY rowid LIMIT 1")!;
        }
        return s;
    }

    public string MusicFolder => Get().MusicFolder.Trim();

    public string AnthropicApiKey()
    {
        var s = Get();
        var key = Secrets.Decrypt(s.AnthropicApiKey ?? "");
        if (string.IsNullOrEmpty(key)) key = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") ?? "";
        return key;
    }

    public string MailgunApiKey() => Secrets.Decrypt(Get().MailgunApiKey ?? "");

    public sealed class Update
    {
        public string MusicFolder { get; set; } = "";
        public string ScanErrorCsvPath { get; set; } = "";
        public string AnthropicApiKey { get; set; } = "";   // empty = keep
        public string AbyssmediaBpmPath { get; set; } = "";
        public string ExportFormat { get; set; } = "csv";
        public string ExportOutputPath { get; set; } = "";
        public string ExportAudioId { get; set; } = "cart";
        public JsonNode? ExportCustomFields { get; set; }
        public string Export2Format { get; set; } = "print_html";
        public string Export2OutputPath { get; set; } = "";
        public string ExportFilePattern { get; set; } = "";
        public string Export2FilePattern { get; set; } = "";
        public string PrintHeader { get; set; } = "";
        public JsonNode? PrintColumns { get; set; }
        public bool PrintPageNumbers { get; set; } = true;
        public int PrintEntriesPerPage { get; set; }
        public string MailgunApiKey { get; set; } = "";     // empty = keep
        public string MailgunDomain { get; set; } = "";
        public string AppBaseUrl { get; set; } = "";
        // As-played log (null = keep what is saved)
        public string? AsPlayedSystem { get; set; }
        public string? AsPlayedFolder { get; set; }
        public string? AsPlayedFile { get; set; }
        public JsonNode? AsPlayedFormat { get; set; }
        public bool? AsPlayedAuto { get; set; }
        public string? AsPlayedTime { get; set; }
        public int? AsPlayedDayOffset { get; set; }
    }

    /// <summary>The parts of the settings that are saved on their own (each has its own Save button).</summary>
    public enum Section { MusicFolder, ScanErrors, Ai, Email, Export1, Export2, Print }

    private string? ExportPathChange(string label, string value, string? current)
    {
        if (value.Trim() == (current ?? "").Trim()) return null;
        var problem = Export.ExportPaths.ExportPathProblem(value, _db.Path);
        return problem is null ? null : $"{label}: {problem}";
    }

    private static string? Json(JsonNode? n) => n?.ToJsonString(Db.JsonOptions);

    /// <summary>Save one section: only its own columns are validated and written, whatever else <paramref name="u"/> holds. Empty secrets keep what is stored.
    /// (<see cref="Save"/> still writes everything at once.)</summary>
    public AppSettings SaveSection(Section section, Update u)
    {
        var s = Get();
        var cols = new Dictionary<string, object?>();
        switch (section)
        {
            case Section.MusicFolder:
                cols["music_folder"] = u.MusicFolder.Trim();
                break;
            case Section.ScanErrors:
                cols["scan_error_csv_path"] = u.ScanErrorCsvPath.Trim();
                break;
            case Section.Ai:
                cols["abyssmedia_bpm_path"] = u.AbyssmediaBpmPath.Trim();
                if (u.AnthropicApiKey.Trim().Length > 0) cols["anthropic_api_key"] = Secrets.Encrypt(u.AnthropicApiKey.Trim());
                break;
            case Section.Email:
            {
                var base_ = u.AppBaseUrl.Trim();
                if (base_.Length > 0 && !(Uri.TryCreate(base_, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https")))
                    throw new DomainException("App base URL must start with https:// or http://");
                if (u.MailgunApiKey.Trim().Length > 0) cols["mailgun_api_key"] = Secrets.Encrypt(u.MailgunApiKey.Trim());
                if (u.MailgunDomain.Trim().Length > 0) cols["mailgun_domain"] = u.MailgunDomain.Trim();
                if (base_.Length > 0) cols["app_base_url"] = base_;
                break;
            }
            case Section.Export1:
                if (ExportPathChange("Export output path", u.ExportOutputPath, s.ExportOutputPath) is { } p1) throw new DomainException(p1);
                cols["export_format"] = u.ExportFormat.Trim();
                cols["export_output_path"] = u.ExportOutputPath.Trim();
                cols["export_audio_id"] = u.ExportAudioId == "path" ? "path" : "cart";
                cols["export_custom_fields"] = Json(u.ExportCustomFields ?? new JsonArray());
                if (Export.ExportEngines.FilePatternProblem(u.ExportFilePattern) is { } f1) throw new DomainException("Export file name: " + f1);
                cols["export_file_pattern"] = u.ExportFilePattern.Trim();
                break;
            case Section.Export2:
                if (ExportPathChange("Second export output path", u.Export2OutputPath, s.Export2OutputPath) is { } p2) throw new DomainException(p2);
                cols["export2_format"] = u.Export2Format.Trim();
                cols["export2_output_path"] = u.Export2OutputPath.Trim();
                if (Export.ExportEngines.FilePatternProblem(u.Export2FilePattern) is { } f2) throw new DomainException("Second export file name: " + f2);
                cols["export2_file_pattern"] = u.Export2FilePattern.Trim();
                break;
            case Section.Print:
                cols["print_header"] = u.PrintHeader.Trim();
                cols["print_columns"] = Json(u.PrintColumns ?? new JsonArray());
                cols["print_page_numbers"] = u.PrintPageNumbers ? "1" : "0";
                cols["print_entries_per_page"] = u.PrintEntriesPerPage.ToString();
                break;
        }
        if (cols.Count > 0)
        {
            using var c = _db.Open();
            var names = cols.Keys.ToList();
            using var cmd = Db.Cmd(c, $"UPDATE app_settings SET {string.Join(", ", names.Select((n, i) => n + " = @v" + i))} WHERE id = @id");
            for (int i = 0; i < names.Count; i++) cmd.Parameters.AddWithValue("@v" + i, cols[names[i]] ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@id", s.Id);
            cmd.ExecuteNonQuery();
        }
        return Get();
    }

    public AppSettings Save(Update u)
    {
        var base_ = u.AppBaseUrl.Trim();
        if (base_.Length > 0 && !(Uri.TryCreate(base_, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https")))
            throw new DomainException("App base URL must start with https:// or http://");
        var s = Get();
        foreach (var (label, value, current) in new[]
                 {
                     ("Export output path", u.ExportOutputPath, s.ExportOutputPath),
                     ("Second export output path", u.Export2OutputPath, s.Export2OutputPath),
                 })
        {
            if (value.Trim() == (current ?? "").Trim()) continue;
            var problem = Export.ExportPaths.ExportPathProblem(value, _db.Path);
            if (problem is not null) throw new DomainException($"{label}: {problem}");
        }
        ValidateAsPlayed(u);
        if (Export.ExportEngines.FilePatternProblem(u.ExportFilePattern) is { } fp1) throw new DomainException("Export file name: " + fp1);
        if (Export.ExportEngines.FilePatternProblem(u.Export2FilePattern) is { } fp2) throw new DomainException("Second export file name: " + fp2);
        s.MusicFolder = u.MusicFolder.Trim();
        s.ScanErrorCsvPath = u.ScanErrorCsvPath.Trim();
        s.AbyssmediaBpmPath = u.AbyssmediaBpmPath.Trim();
        s.ExportFormat = u.ExportFormat.Trim();
        s.ExportOutputPath = u.ExportOutputPath.Trim();
        s.ExportAudioId = u.ExportAudioId == "path" ? "path" : "cart";
        s.ExportCustomFields = u.ExportCustomFields ?? new JsonArray();
        s.Export2Format = u.Export2Format.Trim();
        s.Export2OutputPath = u.Export2OutputPath.Trim();
        s.ExportFilePattern = u.ExportFilePattern.Trim();
        s.Export2FilePattern = u.Export2FilePattern.Trim();
        s.PrintHeader = u.PrintHeader.Trim();
        s.PrintColumns = u.PrintColumns ?? new JsonArray();
        s.PrintPageNumbers = u.PrintPageNumbers ? "1" : "0";
        s.PrintEntriesPerPage = u.PrintEntriesPerPage.ToString();
        if (u.AnthropicApiKey.Trim().Length > 0) s.AnthropicApiKey = Secrets.Encrypt(u.AnthropicApiKey.Trim());
        if (u.MailgunApiKey.Trim().Length > 0) s.MailgunApiKey = Secrets.Encrypt(u.MailgunApiKey.Trim());
        if (u.MailgunDomain.Trim().Length > 0) s.MailgunDomain = u.MailgunDomain.Trim();
        if (base_.Length > 0) s.AppBaseUrl = base_;
        ApplyAsPlayed(s, u);
        using var c = _db.Open();
        Db.Update(c, s);
        return s;
    }

    private static void ValidateAsPlayed(Update u)
    {
        if (u.AsPlayedSystem is not null && u.AsPlayedSystem.Trim().ToLowerInvariant() is not ("futuri" or "playit" or "custom"))
            throw new DomainException("As-played log: the automation system must be Futuri, PlayIt or Custom.");
        if (u.AsPlayedTime is not null && !TimeOnly.TryParseExact(u.AsPlayedTime.Trim(), new[] { "HH:mm", "H:mm" }, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
            throw new DomainException("As-played log: enter the daily time as HH:mm, for example 09:00.");
        if (u.AsPlayedDayOffset is not null and not (0 or 1))
            throw new DomainException("As-played log: the file is dated today or yesterday.");
        foreach (var (label, value) in new[] { ("folder", u.AsPlayedFolder), ("file name", u.AsPlayedFile) })
            if (!string.IsNullOrWhiteSpace(value) && Services.AsPlayedService.Expand(value, DateOnly.FromDateTime(DateTime.Today), "STN", "X").Problem is { } tokenProblem)
                throw new DomainException($"As-played log {label}: {tokenProblem}");
    }

    private static void ApplyAsPlayed(AppSettings s, Update u)
    {
        if (u.AsPlayedSystem is not null) s.AsPlayedSystem = u.AsPlayedSystem.Trim().ToLowerInvariant();
        if (u.AsPlayedFolder is not null) s.AsPlayedFolder = u.AsPlayedFolder.Trim();
        if (u.AsPlayedFile is not null) s.AsPlayedFile = u.AsPlayedFile.Trim();
        if (u.AsPlayedFormat is not null) s.AsPlayedFormat = u.AsPlayedFormat;
        if (u.AsPlayedAuto is not null) s.AsPlayedAuto = u.AsPlayedAuto.Value;
        if (u.AsPlayedDayOffset is not null) s.AsPlayedDayOffset = u.AsPlayedDayOffset.Value;
        if (u.AsPlayedTime is not null) s.AsPlayedTime = TimeOnly.ParseExact(u.AsPlayedTime.Trim(), new[] { "HH:mm", "H:mm" }, System.Globalization.CultureInfo.InvariantCulture).ToString("HH:mm");
    }

    /// <summary>Save only the as-played columns (the Utils screen); nothing else in the settings is read from <paramref name="u"/> or written.</summary>
    public AppSettings SaveAsPlayed(Update u)
    {
        ValidateAsPlayed(u);
        var s = Get();
        ApplyAsPlayed(s, u);
        using var c = _db.Open();
        Db.Execute(c, "UPDATE app_settings SET as_played_system = @a, as_played_folder = @b, as_played_file = @f, as_played_format = @m, as_played_auto = @u, as_played_time = @t, as_played_day_offset = @o WHERE id = @id",
            new { a = s.AsPlayedSystem, b = s.AsPlayedFolder, f = s.AsPlayedFile, m = s.AsPlayedFormat?.ToJsonString(Db.JsonOptions), u = s.AsPlayedAuto, t = s.AsPlayedTime, o = s.AsPlayedDayOffset, id = s.Id });
        return s;
    }

    /// <summary>Remember that a station's day was reconciled automatically (only that column is written, so a settings save in between is not undone).</summary>
    public void SetAsPlayedLastRun(string stationId, DateOnly day)
    {
        using var c = _db.Open();
        var raw = Db.Scalar(c, "SELECT as_played_last_run FROM app_settings ORDER BY rowid LIMIT 1")?.ToString() ?? "";
        var parts = raw.Split(';', StringSplitOptions.RemoveEmptyEntries).Where(p => !p.StartsWith(stationId + "=")).ToList();
        parts.Add(stationId + "=" + day.ToString("yyyy-MM-dd"));
        Db.Execute(c, "UPDATE app_settings SET as_played_last_run = @v WHERE id = (SELECT id FROM app_settings ORDER BY rowid LIMIT 1)", new { v = string.Join(";", parts) });
    }

    /// <summary>The last day reconciled automatically for a station, from the stored text.</summary>
    public static DateOnly? AsPlayedLastRunFor(string? raw, string stationId)
    {
        foreach (var p in (raw ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            if (p.StartsWith(stationId + "=") && DateOnly.TryParseExact(p[(stationId.Length + 1)..], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)) return d;
        return null;
    }

    public sealed record ScanErrorRecord(string CutId, string Title, string Artist, string Category, string Duration, List<string> Errors);

    /// <summary>Write the library-scan error CSV to the configured path. Returns (ok, message/path).</summary>
    public (bool Ok, string Message) WriteScanErrors(IReadOnlyList<ScanErrorRecord> records)
    {
        var path = Get().ScanErrorCsvPath.Trim();
        if (path.Length == 0) return (false, "No CSV path configured in Settings");
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception) { return (false, "Configured scan-error path is not valid"); }
        var parts = full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Select(p => p.ToLowerInvariant()).ToList();
        if (parts.Any(p => p is "windows" or "program files" or "program files (x86)" or "programdata"))
            return (false, "Configured scan-error path is not permitted");
        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var w = new StreamWriter(full, false, new System.Text.UTF8Encoding(false));
            w.NewLine = "\r\n";
            w.WriteLine(Export.Csv.Row(new[] { "CutId", "Title", "Artist", "CAT", "Duration", "Errors" }));
            foreach (var r in records)
                w.WriteLine(Export.Csv.Row(new[] { r.CutId, r.Title, r.Artist, r.Category, r.Duration, string.Join("; ", r.Errors) }));
        }
        catch (IOException e) { return (false, "Could not write the scan-error file: " + e.Message); }
        catch (UnauthorizedAccessException e) { return (false, "Could not write the scan-error file: " + e.Message); }
        return (true, full);
    }
}
