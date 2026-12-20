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
        public string PrintHeader { get; set; } = "";
        public JsonNode? PrintColumns { get; set; }
        public bool PrintPageNumbers { get; set; } = true;
        public int PrintEntriesPerPage { get; set; }
        public string MailgunApiKey { get; set; } = "";     // empty = keep
        public string MailgunDomain { get; set; } = "";
        public string AppBaseUrl { get; set; } = "";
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
        s.MusicFolder = u.MusicFolder.Trim();
        s.ScanErrorCsvPath = u.ScanErrorCsvPath.Trim();
        s.AbyssmediaBpmPath = u.AbyssmediaBpmPath.Trim();
        s.ExportFormat = u.ExportFormat.Trim();
        s.ExportOutputPath = u.ExportOutputPath.Trim();
        s.ExportAudioId = u.ExportAudioId == "path" ? "path" : "cart";
        s.ExportCustomFields = u.ExportCustomFields ?? new JsonArray();
        s.Export2Format = u.Export2Format.Trim();
        s.Export2OutputPath = u.Export2OutputPath.Trim();
        s.PrintHeader = u.PrintHeader.Trim();
        s.PrintColumns = u.PrintColumns ?? new JsonArray();
        s.PrintPageNumbers = u.PrintPageNumbers ? "1" : "0";
        s.PrintEntriesPerPage = u.PrintEntriesPerPage.ToString();
        if (u.AnthropicApiKey.Trim().Length > 0) s.AnthropicApiKey = Secrets.Encrypt(u.AnthropicApiKey.Trim());
        if (u.MailgunApiKey.Trim().Length > 0) s.MailgunApiKey = Secrets.Encrypt(u.MailgunApiKey.Trim());
        if (u.MailgunDomain.Trim().Length > 0) s.MailgunDomain = u.MailgunDomain.Trim();
        if (base_.Length > 0) s.AppBaseUrl = base_;
        using var c = _db.Open();
        Db.Update(c, s);
        return s;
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
