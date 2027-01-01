using System.Globalization;
using System.Text.RegularExpressions;

namespace MusicDirector.Core.Import;

/// <summary>A breaknote / lognote kept by another scheduler as one comma-delimited string in its title field:
/// <c>MM:SS,sync,category,title,,,,,,,length</c>. MM:SS is the time into the hour, sync is * (soft) or # (hard) or empty, a breaknote has no category (the field is
/// ignored), the title names it, and the last field is its length. A title such as ":30:00 Spots" is a spot break; its length becomes the spot break's length.</summary>
public sealed record BreaknoteLine(int? StartsAtSeconds, string Sync, string Title, int LengthSeconds, string Kind)
{
    public const string SpotBreak = "spot_break", News = "news", Breaknote = "faai";

    /// <summary>True when the text has the shape (at least MM:SS, sync, category, title); the parts are in <paramref name="line"/>. Never throws.</summary>
    public static bool TryParse(string? text, out BreaknoteLine line)
    {
        line = null!;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var f = text.Split(',');
        if (f.Length < 4) return false;
        var at = TimeSeconds(f[0], minSec: true);
        if (at is null) return false;
        var sync = f[1].Trim() is "*" ? "soft" : f[1].Trim() is "#" ? "hard" : f[1].Trim().Length == 0 ? "" : null;
        if (sync is null) return false;
        int last = f.Length - 1;
        while (last > 3 && f[last].Trim().Length == 0) last--;
        // the length is the last field when it reads as a time; a title may itself hold commas, so the title is everything from field 4 up to there
        int len = 0, titleEnd = last;
        if (last > 3 && TimeSeconds(f[last], minSec: false) is { } l) { len = l; titleEnd = last - 1; }
        while (titleEnd > 3 && f[titleEnd].Trim().Length == 0) titleEnd--;
        var title = string.Join(",", f[3..(titleEnd + 1)]).Trim().Trim('"').Trim();
        if (title.Length == 0) return false;
        line = new BreaknoteLine(at, sync, title, len, KindOf(title));
        return true;
    }

    /// <summary>A title that is just "Spots" / "Spot Break" / "Commercials" (after an optional time such as ":30:00") is a spot break, just "News" is news, anything else is a FAAI breaknote.</summary>
    public static string KindOf(string title)
        => Regex.IsMatch(title, @"^[\s:0-9]*(spots?|spot breaks?|commercials?|commercial breaks?)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? SpotBreak
         : Regex.IsMatch(title, @"^[\s:0-9]*news\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? News : Breaknote;

    /// <summary>"20" (seconds), "03:20" (mm:ss, minutes up to 999 for a length) or "1:03:20" (h:mm:ss) in seconds; null when it is not a time. With minSec the text must be mm:ss inside an hour.
    /// ASCII digits only.</summary>
    private static int? TimeSeconds(string s, bool minSec)
    {
        s = s.Trim();
        var m = Regex.Match(s, minSec ? @"^([0-9]{1,2}):([0-9]{2})$" : @"^(?:([0-9]{1,2}):)?([0-9]{1,3}):([0-9]{2})$");
        if (m.Success)
        {
            int h = 0, mi, se;
            if (minSec) { mi = P(m.Groups[1].Value); se = P(m.Groups[2].Value); if (mi > 59) return null; }
            else { h = m.Groups[1].Success ? P(m.Groups[1].Value) : 0; mi = P(m.Groups[2].Value); se = P(m.Groups[3].Value); if (h > 0 && mi > 59) return null; }
            return se > 59 ? null : h * 3600 + mi * 60 + se;
        }
        return !minSec && Regex.IsMatch(s, "^[0-9]{1,5}$") ? P(s) : null;
    }

    private static int P(string s) => int.Parse(s, NumberStyles.None, CultureInfo.InvariantCulture);
}
