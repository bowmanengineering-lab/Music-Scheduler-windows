using System.Text;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

public class WatchLogExportTests
{
    private static void Add(TestEnv env, string kind, string path, string message, DateTime at, Category? cat)
    {
        using var c = env.Db.Open();
        Db.Insert(c, new WatchEvent { GroupId = env.T.GroupId, CategoryId = cat?.Id, Kind = kind, Path = path, Message = message, At = at });
    }

    private static List<string[]> Parse(string csv)
    {
        // a small RFC 4180 reader: enough to prove the quoting round-trips
        var rows = new List<string[]>(); var row = new List<string>(); var cell = new StringBuilder(); bool q = false;
        for (int i = 0; i < csv.Length; i++)
        {
            var ch = csv[i];
            if (q) { if (ch == '"') { if (i + 1 < csv.Length && csv[i + 1] == '"') { cell.Append('"'); i++; } else q = false; } else cell.Append(ch); }
            else if (ch == '"') q = true;
            else if (ch == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (ch == '\r') { }
            else if (ch == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add(row.ToArray()); row.Clear(); }
            else cell.Append(ch);
        }
        return rows;
    }

    [Fact]
    public void ImportedRowsOldestFirst_WithCategoryFileSongAndTheStillInLibraryState()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Christmas", 0, 60); cat.ShortCode = "XMS";
        using (var c = env.Db.Open()) Db.Update(c, cat);
        var art = env.Artist("Artist");
        var folder = Path.Combine(env.Dir, "Music");
        env.Song(cat, art, "Active Song", s => s.FilePath = Path.Combine(folder, "Active.wav"));
        env.Song(cat, art, "Inactive Song", s => { s.FilePath = Path.Combine(folder, "Inactive.wav"); s.IsActive = false; });
        env.Song(cat, art, "Relative Song", s => s.FilePath = "Sub/Relative.wav");        // stored relative to the music folder
        var t0 = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        Add(env, "imported", Path.Combine(folder, "Sub", "Relative.wav").ToUpperInvariant(), "Relative Song — Artist", t0.AddMinutes(2), cat);   // case differs, resolved via the music folder
        Add(env, "imported", Path.Combine(folder, "active.WAV"), "Active Song — Artist", t0, cat);                                         // oldest, case differs
        Add(env, "imported", Path.Combine(folder, "Inactive.wav"), "Inactive Song — Artist", t0.AddMinutes(1), cat);
        Add(env, "imported", Path.Combine(folder, "Gone.wav"), "Gone Song — Artist", t0.AddMinutes(3), null);                             // deleted from the library since
        Add(env, "skipped", Path.Combine(folder, "Dup.wav"), "already in the library", t0.AddMinutes(4), cat);

        var x = new WatchLogExporter(env.Db).Build(env.T, folder);
        Assert.Equal(4, x.Imported); Assert.Equal(0, x.Other);
        var rows = Parse(x.Csv);
        Assert.Equal(new[] { "Imported at", "Category", "File", "Song", "Still in library", "State" }, rows[0]);
        Assert.Equal(5, rows.Count);                                                     // header + the four imported (the skipped one is not listed)
        Assert.Equal(new[] { "Active Song — Artist", "Inactive Song — Artist", "Relative Song — Artist", "Gone Song — Artist" }, rows.Skip(1).Select(r => r[3]));   // oldest first
        Assert.Equal(new[] { "Christmas (XMS)", "Christmas (XMS)", "Christmas (XMS)", "" }, rows.Skip(1).Select(r => r[1]));
        Assert.Equal(new[] { ("yes", "active"), ("yes", "inactive"), ("yes", "active"), ("no", "") }, rows.Skip(1).Select(r => (r[4], r[5])));
        Assert.Equal(t0.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), rows[1][0]);        // local time
    }

    [Fact]
    public void IncludeOtherEvents_AddsKindAndMessage()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Gold", 0, 60);
        var t0 = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        Add(env, "imported", @"C:\m\a.wav", "A — B", t0, cat);
        Add(env, "skipped", @"C:\m\b.wav", "already in the library", t0.AddMinutes(1), cat);
        Add(env, "problem", @"C:\m\c.wav", "could not be read", t0.AddMinutes(2), cat);
        var x = new WatchLogExporter(env.Db).Build(env.T, @"C:\m", includeOther: true);
        Assert.Equal(1, x.Imported); Assert.Equal(2, x.Other);
        var rows = Parse(x.Csv);
        Assert.Equal(new[] { "Time", "Kind", "Category", "File", "Song", "Still in library", "State", "Message" }, rows[0]);
        Assert.Equal(new[] { "imported", "skipped", "problem" }, rows.Skip(1).Select(r => r[1]));
        Assert.Equal("already in the library", rows[2][7]); Assert.Equal("", rows[2][4]);
        Assert.Equal("A — B", rows[1][4]); Assert.Equal("", rows[1][7]);
    }

    [Fact]
    public void QuotingCommasQuotesAndLineBreaks_AndNoFormulaInjection()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Gold", 0, 60);
        Add(env, "imported", @"C:\m\a, b ""c"".wav", "Title, with comma — \"Quoted\" Artist\nsecond line", DateTime.UtcNow, cat);
        Add(env, "imported", @"C:\m\x.wav", "=HYPERLINK(\"http://evil\")", DateTime.UtcNow.AddSeconds(1), cat);
        Add(env, "imported", @"C:\m\y.wav", "+1+1", DateTime.UtcNow.AddSeconds(2), cat);
        Add(env, "imported", @"C:\m\z.wav", "@SUM(A1)", DateTime.UtcNow.AddSeconds(3), cat);
        Add(env, "imported", @"C:\m\w.wav", "-2+3", DateTime.UtcNow.AddSeconds(4), cat);
        var rows = Parse(new WatchLogExporter(env.Db).Build(env.T, @"C:\m").Csv);
        Assert.Equal(@"C:\m\a, b ""c"".wav", rows[1][2]);
        Assert.Equal("Title, with comma — \"Quoted\" Artist\nsecond line", rows[1][3]);
        Assert.All(rows.Skip(1), r => Assert.Equal(6, r.Length));
        Assert.Equal("'=HYPERLINK(\"http://evil\")", rows[2][3]); Assert.Equal("'+1+1", rows[3][3]); Assert.Equal("'@SUM(A1)", rows[4][3]); Assert.Equal("'-2+3", rows[5][3]);
        Assert.Equal("plain", WatchLogExporter.Cell("plain")); Assert.Equal("\"a,b\"", WatchLogExporter.Cell("a,b"));
    }

    [Fact]
    public void AnEmptyLog_HasNothingToExport_AndSavingWritesUtf8WithABom_WithoutTouchingTheDatabase()
    {
        using var env = new TestEnv();
        var x = new WatchLogExporter(env.Db).Build(env.T, env.Dir);
        Assert.Equal(0, x.Imported); Assert.Equal(0, x.Other);
        var cat = env.Cat("Gold", 0, 60);
        Add(env, "imported", @"C:\m\é.wav", "Café — Zoë", DateTime.UtcNow, cat);
        long before; using (var c = env.Db.Open()) before = Db.ScalarLong(c, "SELECT COUNT(*) FROM watch_events");
        var path = Path.Combine(env.Dir, "out.csv");
        var y = new WatchLogExporter(env.Db).Build(env.T, env.Dir);
        WatchLogExporter.Save(path, y.Csv);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
        Assert.Contains("Café — Zoë", File.ReadAllText(path, Encoding.UTF8));
        long after; using (var c = env.Db.Open()) after = Db.ScalarLong(c, "SELECT COUNT(*) FROM watch_events");
        Assert.Equal(before, after);
        Assert.Equal("watcher-imports-Test-2026-12-27.csv", WatchLogExporter.SuggestedFileName(new Tenant("s", "Test", "g"), new DateTime(2026, 12, 27)));
        Assert.Equal("watcher-imports-Radio-Yacht-2026-12-27.csv", WatchLogExporter.SuggestedFileName(new Tenant("s", "Radio Yacht!", "g"), new DateTime(2026, 12, 27)));
    }
}
