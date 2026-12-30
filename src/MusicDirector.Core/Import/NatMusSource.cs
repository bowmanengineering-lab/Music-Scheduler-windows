using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MusicDirector.Core.Import;

/// <summary>A problem reading a Natural Music backup (the message is meant to be shown to the person).</summary>
public sealed class NatMusException : Exception
{
    public NatMusException(string message) : base(message) { }
}

/// <summary>One row of a Natural Music table: column name (any case) to text. Dates are ISO text, booleans "True"/"False", empty = null.</summary>
public sealed class NatMusRow : Dictionary<string, string?>
{
    public NatMusRow() : base(StringComparer.OrdinalIgnoreCase) { }

    /// <summary>The trimmed value, "" when the column is missing or empty.</summary>
    public string S(string column) => TryGetValue(column, out var v) && v is not null ? v.Trim() : "";
}

public static class NatMusTables
{
    public const string History = "History";
    /// <summary>Everything except the play history, which is read only when asked for (it is the big one).</summary>
    public static readonly string[] Library =
    {
        "StationSetUp", "Categories", "Artists", "SongArtists", "AlsoProtect", "Songs", "Clocks", "HourSettings", "DayParts", "Rules", "RuleNames",
    };
}

/// <summary>Where the importer reads a Natural Music database from: tables as lists of string-keyed rows.</summary>
public interface INatMusSource
{
    /// <summary>Get the tables ready (the file source runs its 32-bit helper here, once). historyDays: 0 = no history, -1 = all of it, n = the last n days before the newest play.</summary>
    void Prepare(IReadOnlyCollection<string> tables, int historyDays, CancellationToken ct);
    IReadOnlyList<NatMusRow> Table(string name);
    /// <summary>Things the source could not or would not read (an unsupported linked table, say); shown as warnings.</summary>
    IReadOnlyList<string> Problems { get; }
    /// <summary>The name of what was read (the backup file), kept with the station it made.</summary>
    string SourceName { get; }
}

/// <summary>Tables held in memory (tests, and anything that already has the rows).</summary>
public sealed class MemoryNatMusSource : INatMusSource
{
    private readonly Dictionary<string, List<NatMusRow>> _tables = new(StringComparer.OrdinalIgnoreCase);

    public MemoryNatMusSource Add(string table, params (string Column, string? Value)[] values)
    {
        var row = new NatMusRow();
        foreach (var (k, v) in values) row[k] = v;
        if (!_tables.TryGetValue(table, out var list)) _tables[table] = list = new List<NatMusRow>();
        list.Add(row);
        return this;
    }

    public void Prepare(IReadOnlyCollection<string> tables, int historyDays, CancellationToken ct) { }

    public IReadOnlyList<string> Problems { get; } = new List<string>();
    public string SourceName { get; set; } = "memory";

    public IReadOnlyList<NatMusRow> Table(string name) => _tables.TryGetValue(name, out var l) ? l : new List<NatMusRow>();
}

/// <summary>Reads a Natural Music backup (the .zip, or the main .NMD database itself). The input is never opened in place: the database is copied
/// to a fresh temp folder (zip entries are checked for unsafe paths and size, and only *.NMD is taken out), and read there by a 32-bit PowerShell
/// helper through the Jet 4.0 provider (these are Access 97 era files that the 64-bit providers refuse). Nothing from the archive is ever run.
/// The temp folder is deleted by Dispose.</summary>
public sealed class NatMusFileSource : INatMusSource, IDisposable
{
    public const long DefaultMaxEntryBytes = 1L << 30;
    public const int DefaultMaxEntries = 20000;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    public const string NeedsJetMessage = "Reading Natural Music files needs the 32-bit Jet provider: Windows with the 32-bit Windows PowerShell and the Microsoft Jet 4.0 OLE DB provider. "
        + "This computer does not have it (or it is locked down), so the backup cannot be read here.";

    private readonly string _dir;
    private readonly string _nmd;
    private readonly Dictionary<string, List<NatMusRow>> _tables = new(StringComparer.OrdinalIgnoreCase);
    private int _historyDaysLoaded;
    private bool _historyLoaded;
    public TimeSpan Timeout { get; set; } = DefaultTimeout;
    /// <summary>The name of the database inside the archive (or the file picked), for messages.</summary>
    public string DatabaseName { get; }
    public string SourceName { get; private set; } = "";

    private NatMusFileSource(string dir, string nmd, string name) { _dir = dir; _nmd = nmd; DatabaseName = name; }

    public static string PowerShell32Path() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "WindowsPowerShell", "v1.0", "powershell.exe");

    public static bool IsAvailable() => OperatingSystem.IsWindows() && File.Exists(PowerShell32Path());

    /// <summary>Extracts the database from a .zip (or copies a .NMD) into a fresh temp folder. Throws <see cref="NatMusException"/> for an unusable input.</summary>
    public static NatMusFileSource Open(string path, long maxEntryBytes = DefaultMaxEntryBytes, int maxEntries = DefaultMaxEntries)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new NatMusException("That file does not exist.");
        SweepStale(TimeSpan.FromDays(1));
        var dir = Path.Combine(Path.GetTempPath(), "mdnatmus-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var target = Path.Combine(dir, "natmus.NMD");
            string name;
            var ext = Path.GetExtension(path);
            if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)) name = ExtractFromZip(path, target, maxEntryBytes, maxEntries);
            else if (ext.Equals(".nmd", StringComparison.OrdinalIgnoreCase))
            {
                if (new FileInfo(path).Length > maxEntryBytes) throw new NatMusException("That database is too large to import.");
                CopyLimited(File.OpenRead(path), target, maxEntryBytes);
                name = Path.GetFileName(path);
            }
            else throw new NatMusException("Pick the Natural Music backup (.zip) or its main database (.NMD).");
            return new NatMusFileSource(dir, target, name) { SourceName = Path.GetFileName(path) };
        }
        catch
        {
            TryDelete(dir);
            throw;
        }
    }

    /// <summary>Checks every entry name, then takes out the one database. Returns the entry's name.</summary>
    private static string ExtractFromZip(string zipPath, string target, long maxEntryBytes, int maxEntries)
    {
        ZipArchive zip;
        try { zip = ZipFile.OpenRead(zipPath); }
        catch (Exception e) when (e is InvalidDataException or IOException) { throw new NatMusException("That is not a readable zip file: " + e.Message); }
        using (zip)
        {
            if (zip.Entries.Count > maxEntries) throw new NatMusException($"The zip holds {zip.Entries.Count} entries; that is more than a Natural Music backup should have.");
            var candidates = new List<ZipArchiveEntry>();
            foreach (var e in zip.Entries)
            {
                var n = e.FullName.Replace('\\', '/');
                bool wantedName = e.Name.EndsWith(".NMD", StringComparison.OrdinalIgnoreCase);
                bool odd = n.StartsWith('/') || n.Contains(':');
                // an entry that climbs out of the folder is refused outright; an odd name on something that is not a database is just ignored
                // (nothing is ever extracted under its own name: the one database goes to a fixed name in a fresh folder)
                if (n.Split('/').Contains("..") || (odd && wantedName)) throw new NatMusException($"The zip contains an unsafe path ({e.FullName}); it was not opened.");
                if (wantedName && !odd) candidates.Add(e);
            }
            if (candidates.Count == 0) throw new NatMusException("The zip has no .NMD database in it; it is not a Natural Music backup.");
            var entry = candidates[0];
            if (candidates.Count > 1)
            {
                // several databases: the one that holds the song tables is the station's
                var real = candidates.Where(HasSongTables).ToList();
                if (real.Count != 1)
                    throw new NatMusException($"The zip holds several .NMD databases ({string.Join(", ", candidates.Select(c => c.FullName))}) and {(real.Count == 0 ? "none" : "more than one")} of them looks like a station database; "
                        + "open the right .NMD file on its own instead.");
                entry = real[0];
            }
            if (entry.Length > maxEntryBytes) throw new NatMusException($"The database in the zip ({entry.Name}) is larger than the {maxEntryBytes / (1024 * 1024)} MB limit; it was not opened.");
            CopyLimited(entry.Open(), target, maxEntryBytes);   // the declared size can lie: the copy counts what really comes out
            return entry.Name;
        }
    }

    /// <summary>Whether the database's catalog names the song tables (a plain scan of the first 64 MB for the table name; the file is only read, never opened as a database).</summary>
    private static bool HasSongTables(ZipArchiveEntry e)
    {
        var needle = Encoding.ASCII.GetBytes("SongArtists");
        try
        {
            using var s = e.Open();
            var buf = new byte[1 << 20];
            int keep = 0; long total = 0; const long max = 64L << 20; int n;
            while (total < max && (n = s.Read(buf, keep, buf.Length - keep)) > 0)
            {
                total += n;
                var have = keep + n;
                if (buf.AsSpan(0, have).IndexOf(needle) >= 0) return true;
                keep = Math.Min(needle.Length - 1, have);
                buf.AsSpan(have - keep, keep).CopyTo(buf);   // the tail, in case the name straddles two reads
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { }
        return false;
    }

    private static void CopyLimited(Stream input, string target, long max)
    {
        using (input)
        using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
        {
            var buf = new byte[81920];
            long total = 0;
            int n;
            while ((n = input.Read(buf, 0, buf.Length)) > 0)
            {
                total += n;
                if (total > max) throw new NatMusException("The database is larger than its declared size or the size limit; it was not opened.");
                output.Write(buf, 0, n);
            }
        }
    }

    public void Prepare(IReadOnlyCollection<string> tables, int historyDays, CancellationToken ct)
    {
        var want = tables.Where(t => !t.Equals(NatMusTables.History, StringComparison.OrdinalIgnoreCase) && !_tables.ContainsKey(t)).ToList();
        bool wantHistory = tables.Any(t => t.Equals(NatMusTables.History, StringComparison.OrdinalIgnoreCase)) && historyDays != 0
                           && !(_historyLoaded && (_historyDaysLoaded < 0 || (historyDays > 0 && historyDays <= _historyDaysLoaded)));
        if (wantHistory) want.Add(NatMusTables.History);
        if (want.Count == 0) return;
        foreach (var t in want) if (!Regex.IsMatch(t, "^[A-Za-z]+$")) throw new NatMusException("Bad table name.");
        if (!IsAvailable()) throw new NatMusException(NeedsJetMessage);

        var outDir = Path.Combine(_dir, "out-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(outDir);
        var script = Path.Combine(_dir, "dump.ps1");
        File.WriteAllText(script, DumpScript, new UTF8Encoding(true));

        var psi = new ProcessStartInfo(PowerShell32Path())
        {
            RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-DbPath", _nmd, "-Out", outDir, "-Tables", string.Join(',', want),
                     "-HistoryDays", (wantHistory ? historyDays : 0).ToString(System.Globalization.CultureInfo.InvariantCulture) })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new NatMusException(NeedsJetMessage);
        var stderr = new StringBuilder();
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null && stderr.Length < 4000) stderr.AppendLine(e.Data); };
        p.OutputDataReceived += (_, _) => { };
        p.BeginErrorReadLine(); p.BeginOutputReadLine();
        var deadline = DateTime.UtcNow + Timeout;
        while (!p.WaitForExit(250))
        {
            if (ct.IsCancellationRequested) { Kill(p); ct.ThrowIfCancellationRequested(); }
            if (DateTime.UtcNow > deadline) { Kill(p); throw new NatMusException($"Reading the backup took longer than {Timeout.TotalMinutes:0} minutes and was stopped."); }
        }
        p.WaitForExit();   // lets the redirected output finish
        if (p.ExitCode != 0)
        {
            var err = stderr.ToString();
            if (err.Contains("not registered", StringComparison.OrdinalIgnoreCase) || err.Contains("Jet.OLEDB", StringComparison.OrdinalIgnoreCase) && err.Contains("provider", StringComparison.OrdinalIgnoreCase))
                throw new NatMusException(NeedsJetMessage);
            throw new NatMusException("The Natural Music database could not be read: " + (err.Trim().Length > 0 ? FirstLines(err, 3) : "the helper stopped with code " + p.ExitCode));
        }
        foreach (var (t, rows) in LoadHelperOutput(outDir, want, _problems)) _tables[t] = rows;
        if (wantHistory) { _historyLoaded = true; _historyDaysLoaded = historyDays; }
        TryDelete(outDir);
    }

    public IReadOnlyList<NatMusRow> Table(string name) =>
        _tables.TryGetValue(name, out var l) ? l
        : name.Equals(NatMusTables.History, StringComparison.OrdinalIgnoreCase) && _problems.Count > 0 ? new List<NatMusRow>()
        : throw new NatMusException($"The table {name} was not read.");

    private readonly List<string> _problems = new();
    public IReadOnlyList<string> Problems => _problems;

    /// <summary>Reads what the helper wrote. A table it refused to read (it is a linked table, a view or a saved query, not a real table of this file) is reported as
    /// "unsupported linked/view table NAME": the play history is then skipped with a problem line; any other table is needed, so the import fails.</summary>
    public static Dictionary<string, List<NatMusRow>> LoadHelperOutput(string outDir, IEnumerable<string> tables, ICollection<string> problems)
    {
        var result = new Dictionary<string, List<NatMusRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tables)
        {
            var bad = Path.Combine(outDir, t + ".unsupported");
            if (File.Exists(bad))
            {
                var msg = $"unsupported linked/view table {t} ({File.ReadAllText(bad).Trim()})";
                if (t.Equals(NatMusTables.History, StringComparison.OrdinalIgnoreCase)) { problems.Add(msg + "; the play history was skipped"); continue; }
                throw new NatMusException(msg + ": this backup is not a plain Natural Music database, so it was not imported.");
            }
            var file = Path.Combine(outDir, t + ".json");
            if (!File.Exists(file)) throw new NatMusException($"The table {t} could not be read from the backup.");
            result[t] = ReadJson(file);
        }
        return result;
    }

    private static string FirstLines(string s, int n) => string.Join(" ", s.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(n).Select(x => x.Trim()));

    /// <summary>Kills the helper and waits for it to be gone, so its files can be deleted afterwards.</summary>
    private static void Kill(Process p) { try { p.Kill(entireProcessTree: true); p.WaitForExit(10000); } catch { } }

    /// <summary>Removes temp folders of earlier runs that were never cleaned up (a crash, a killed program): older than the given age.</summary>
    public static void SweepStale(TimeSpan olderThan)
    {
        try
        {
            foreach (var d in Directory.EnumerateDirectories(Path.GetTempPath(), "mdnatmus-*"))
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(d) > olderThan) TryDelete(d);
        }
        catch { /* best effort */ }
    }

    /// <summary>The whole file is parsed at once: a 90-day history is a few MB, but all of a big station's history (200,000+ plays) is tens of MB of text and a few hundred MB of objects.
    /// Ask for a window rather than everything on a small machine.</summary>
    private static List<NatMusRow> ReadJson(string file)
    {
        using var stream = File.OpenRead(file);
        using var doc = JsonDocument.Parse(stream);
        var cols = doc.RootElement.GetProperty("columns").EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
        var rows = new List<NatMusRow>();
        foreach (var r in doc.RootElement.GetProperty("rows").EnumerateArray())
        {
            var row = new NatMusRow();
            int i = 0;
            foreach (var v in r.EnumerateArray())
            {
                if (i >= cols.Length) break;
                row[cols[i++]] = v.ValueKind switch
                {
                    JsonValueKind.Null => null,
                    JsonValueKind.True => "True",
                    JsonValueKind.False => "False",
                    JsonValueKind.String => v.GetString(),
                    _ => v.GetRawText(),
                };
            }
            rows.Add(row);
        }
        return rows;
    }

    private static void TryDelete(string dir) { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }

    public void Dispose() => TryDelete(_dir);

    /// <summary>The helper that runs under the 32-bit PowerShell: dumps the requested tables of one database to JSON files (columns + rows of text). It only reads (Mode=Read).</summary>
    private const string DumpScript = """"
param([Parameter(Mandatory=$true)][string]$DbPath,[Parameter(Mandatory=$true)][string]$Out,[Parameter(Mandatory=$true)][string]$Tables,[int]$HistoryDays=0)
$ErrorActionPreference='Stop'
$inv=[Globalization.CultureInfo]::InvariantCulture
$bs=[string][char]92
function J([object]$v){
  if($v -eq $null -or $v -is [DBNull]){ return 'null' }
  if($v -is [bool]){ if($v){return 'true'}else{return 'false'} }
  if($v -is [datetime]){ return '"'+$v.ToString('yyyy-MM-ddTHH:mm:ss',$inv)+'"' }
  if($v -is [byte[]]){ return 'null' }
  if($v -is [string]){
    $e=$v.Replace($bs,$bs+$bs).Replace('"',$bs+'"')
    if($e -match '[\x00-\x1f]'){ $e=[regex]::Replace($e,'[\x00-\x1f]',{param($m) $bs+'u'+([int][char]$m.Value).ToString('x4')}) }
    return '"'+$e+'"'
  }
  return '"'+[Convert]::ToString($v,$inv)+'"'
}
$c=New-Object System.Data.OleDb.OleDbConnection "Provider=Microsoft.Jet.OLEDB.4.0;Data Source=$DbPath;Mode=Read;Persist Security Info=False;"
$c.Open()
try {
  # only real tables of this file are read: a linked table (it would open another file or a server), a view or a saved query is refused
  $types=@{}
  $sch=$c.GetOleDbSchemaTable([System.Data.OleDb.OleDbSchemaGuid]::Tables,@($null,$null,$null,$null))
  foreach($row in $sch.Rows){ $types[[string]$row['TABLE_NAME']]=[string]$row['TABLE_TYPE'] }
  foreach($t in ($Tables -split ',')){
    if($t -notmatch '^[A-Za-z]+$'){ throw "bad table name" }
    $ty=$types[$t]
    if($ty -ne 'TABLE'){
      $shown=$ty; if(-not $shown){ $shown='not found' }
      [System.IO.File]::WriteAllText((Join-Path $Out "$t.unsupported"),$shown)
      continue
    }
    $sql="SELECT * FROM [$t]"
    if($t -eq 'History' -and $HistoryDays -gt 0){
      $lo=(Get-Date '1900-01-02').ToString('MM/dd/yyyy',$inv); $hi=(Get-Date).AddDays(1).ToString('MM/dd/yyyy',$inv)
      $m=New-Object System.Data.OleDb.OleDbCommand "SELECT MAX(HistDateTime) FROM [History] WHERE HistDateTime >= #$lo# AND HistDateTime <= #$hi#",$c
      $mx=$m.ExecuteScalar()
      if($mx -is [datetime]){ $d=$mx.Date.AddDays(-$HistoryDays); $sql+=" WHERE HistDateTime >= #"+$d.ToString('MM/dd/yyyy',$inv)+"#" }
    }
    $cmd=New-Object System.Data.OleDb.OleDbCommand $sql,$c
    $r=$cmd.ExecuteReader()
    $n=$r.FieldCount
    $names=New-Object 'System.Collections.Generic.List[string]'
    for($i=0;$i -lt $n;$i++){ $names.Add((J $r.GetName($i))) }
    $sw=New-Object System.IO.StreamWriter((Join-Path $Out "$t.json"),$false,(New-Object System.Text.UTF8Encoding $false))
    $sw.Write('{"columns":['+($names -join ',')+'],"rows":[')
    $first=$true
    while($r.Read()){
      $parts=New-Object 'System.Collections.Generic.List[string]'
      for($i=0;$i -lt $n;$i++){ $parts.Add((J $r.GetValue($i))) }
      if(-not $first){$sw.Write(',')}; $first=$false
      $sw.Write('['+($parts -join ',')+']')
    }
    $sw.Write(']}'); $sw.Close(); $r.Close()
  }
} finally { $c.Close() }
"""";
}
