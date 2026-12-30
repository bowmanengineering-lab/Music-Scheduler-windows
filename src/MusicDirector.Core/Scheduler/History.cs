using MusicDirector.Core.Models;

namespace MusicDirector.Core.Scheduler;

/// <summary>A song placed in a log (this day or a neighbouring one).</summary>
public sealed class Placed
{
    public DateTime Time { get; }
    public int Seq { get; }
    public Song Song { get; }
    public string? CategoryId { get; }
    /// <summary>The hard adjacency rules of this song's own slot (key mixing, runs, BPM change, mood): what it asks of the song placed next to it.</summary>
    public List<Rule>? AdjRules { get; set; }
    public Placed(DateTime time, int seq, Song song, string? categoryId, List<Rule>? adjRules = null) { Time = time; Seq = seq; Song = song; CategoryId = categoryId; AdjRules = adjRules; }
}

/// <summary>Placed music kept sorted by (time, position), with per-song, per-artist and
/// per-keyword time indexes for fast separation checks. Port of the engine's _History.</summary>
public sealed class History
{
    /// <summary>Sorts after every real position at the same time.</summary>
    public const int SeqEnd = 1_000_000_000;

    /// <summary>song id -> the station's latest scheduled play (rotation); null = use the song's own field.</summary>
    public Dictionary<string, DateTime>? StationLast { get; }

    private readonly List<(DateTime T, int Seq)> _keys = new();
    private readonly List<Placed> _items = new();
    private readonly Dictionary<string, List<DateTime>> _songTimes = new();
    private readonly Dictionary<string, List<(DateTime T, string SongId)>> _artistPlays = new();
    private readonly Dictionary<string, List<DateTime>> _kwTimes = new();
    private readonly Dictionary<(string, DateOnly), int> _dayCounts = new();

    // Every music slot known to the day, filled or not, sorted. Adjacency rules walk SLOTS: the neighbour of a slot is the song in
    // the next slot, and an empty slot is a gap that ends the walk (there is nothing there to compare with).
    private readonly List<(DateTime T, int Seq)> _slotKeys = new();
    private readonly HashSet<(DateTime, int)> _slotSet = new();

    public bool RegisterSlot(DateTime t, int seq)
    {
        if (!_slotSet.Add((t, seq))) return false;
        _slotKeys.Insert(BisectRight(_slotKeys, (t, seq), CompareKey), (t, seq));
        return true;
    }

    public bool HasSlot(DateTime t, int seq) => _slotSet.Contains((t, seq));

    public void DropSlot(DateTime t, int seq)
    {
        if (!_slotSet.Remove((t, seq))) return;
        int i = BisectLeft(_slotKeys, (t, seq), CompareKey);
        if (i < _slotKeys.Count && CompareKey(_slotKeys[i], (t, seq)) == 0) _slotKeys.RemoveAt(i);
    }

    public void CopySlotsFrom(History other)
    {
        _slotKeys.Clear(); _slotKeys.AddRange(other._slotKeys);
        _slotSet.Clear(); _slotSet.UnionWith(other._slotSet);
    }

    private List<Placed> PlacedAt((DateTime T, int Seq) key)
    {
        int i = BisectLeft(_keys, key, CompareKey);
        var got = new List<Placed>();
        while (i < _keys.Count && CompareKey(_keys[i], key) == 0) { got.Add(_items[i]); i++; }
        return got;
    }

    private readonly Dictionary<string, HashSet<string>> _links;

    /// <param name="artistLinks">artist id -> the artists protected with it (both ways, see ArtistLinkMap). A play by any of them
    /// counts against the artist's separation, so The Beatles and Paul McCartney are kept apart like one artist.</param>
    public History(Dictionary<string, DateTime>? stationLast, Dictionary<string, HashSet<string>>? artistLinks = null)
    {
        StationLast = stationLast;
        _links = artistLinks ?? new();
    }

    /// <summary>Links as stored on each artist card, made two-way: if A lists B, B is protected with A too (one level, not chained).</summary>
    public static Dictionary<string, HashSet<string>> ArtistLinkMap(IEnumerable<(string Id, IEnumerable<string> Links)> artists)
    {
        var map = new Dictionary<string, HashSet<string>>();
        void Add(string a, string b)
        {
            if (a == b || string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return;
            if (!map.TryGetValue(a, out var set)) map[a] = set = new HashSet<string>();
            set.Add(b);
        }
        foreach (var (id, links) in artists) foreach (var l in links) { Add(id, l); Add(l, id); }
        return map;
    }

    private static int CompareKey((DateTime T, int Seq) a, (DateTime T, int Seq) b)
    {
        var c = a.T.CompareTo(b.T);
        return c != 0 ? c : a.Seq.CompareTo(b.Seq);
    }

    private static int BisectLeft<T>(List<T> list, T value, Comparison<T> cmp)
    {
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (cmp(list[mid], value) < 0) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private static int BisectRight<T>(List<T> list, T value, Comparison<T> cmp)
    {
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (cmp(value, list[mid]) < 0) hi = mid; else lo = mid + 1;
        }
        return lo;
    }

    private static readonly Comparison<DateTime> DtCmp = (a, b) => a.CompareTo(b);
    private static readonly Comparison<(DateTime T, string SongId)> ArtistCmp = (a, b) => { var c = a.T.CompareTo(b.T); return c != 0 ? c : string.CompareOrdinal(a.SongId, b.SongId); };
    private static readonly Comparison<(DateTime T, string SongId)> ArtistTimeCmp = (a, b) => a.T.CompareTo(b.T);

    /// <summary>A play that aired without a slot of its own (an unscheduled play): it counts for the song's, artist's and keyword's separation and for the
    /// day's count, but it is no slot and no placement, so it is never a neighbour of anything and the adjacency walk does not see it.</summary>
    public void AddExtra(DateTime t, Song song) { _extras.Add((t, song)); Index(t, song); }

    private readonly List<(DateTime T, Song Song)> _extras = new();
    /// <summary>The unscheduled plays added with <see cref="AddExtra"/>, so a copy of the history (the audit's) can count them the same way.</summary>
    public IReadOnlyList<(DateTime T, Song Song)> Extras => _extras;

    public void Add(DateTime t, int seq, Song song, string? categoryId, List<Rule>? adjRules = null)
    {
        var key = (t, seq);
        RegisterSlot(t, seq);
        int i = BisectRight(_keys, key, CompareKey);
        _keys.Insert(i, key);
        _items.Insert(i, new Placed(t, seq, song, categoryId, adjRules));
        Index(t, song);
    }

    private void Index(DateTime t, Song song)
    {
        if (!_songTimes.TryGetValue(song.Id, out var st)) _songTimes[song.Id] = st = new List<DateTime>();
        st.Insert(BisectRight(st, t, DtCmp), t);
        foreach (var aid in song.AllArtistIds())   // the main artist and every secondary artist: the play counts for each of them
        {
            if (!_artistPlays.TryGetValue(aid, out var ap)) _artistPlays[aid] = ap = new List<(DateTime, string)>();
            ap.Insert(BisectRight(ap, (t, song.Id), ArtistCmp), (t, song.Id));
        }
        foreach (var kw in song.Keywords.Distinct())
        {
            if (!_kwTimes.TryGetValue(kw, out var kt)) _kwTimes[kw] = kt = new List<DateTime>();
            kt.Insert(BisectRight(kt, t, DtCmp), t);
        }
        var dk = (song.Id, DateOnly.FromDateTime(t));
        _dayCounts[dk] = _dayCounts.GetValueOrDefault(dk) + 1;
    }

    /// <summary>Every placement, in (time, position) order. Read-only view for the audit.</summary>
    public IReadOnlyList<Placed> Items => _items;

    /// <summary>The artist-protection links this history was built with.</summary>
    public Dictionary<string, HashSet<string>> Links => _links;

    /// <summary>Take one placement back out: the inverse of <see cref="Add"/>. False when it is not there.</summary>
    public bool Remove(DateTime t, int seq, Song song, bool keepSlot = true)
    {
        var key = (t, seq);
        int i = BisectLeft(_keys, key, CompareKey);
        while (i < _keys.Count && CompareKey(_keys[i], key) == 0 && _items[i].Song.Id != song.Id) i++;
        if (i >= _keys.Count || CompareKey(_keys[i], key) != 0) return false;
        _keys.RemoveAt(i);
        _items.RemoveAt(i);
        void Drop<T>(List<T>? list, T value, Comparison<T> cmp)
        {
            if (list is null) return;
            int j = BisectLeft(list, value, cmp);
            if (j < list.Count && cmp(list[j], value) == 0) list.RemoveAt(j);
        }
        _songTimes.TryGetValue(song.Id, out var st); Drop(st, t, DtCmp);
        foreach (var aid in song.AllArtistIds()) { _artistPlays.TryGetValue(aid, out var ap); Drop(ap, (t, song.Id), ArtistCmp); }
        foreach (var kw in song.Keywords.Distinct()) { _kwTimes.TryGetValue(kw, out var kt); Drop(kt, t, DtCmp); }
        var dk = (song.Id, DateOnly.FromDateTime(t));
        if (_dayCounts.TryGetValue(dk, out var n) && n > 0) _dayCounts[dk] = n - 1;
        if (!keepSlot && PlacedAt(key).Count == 0) DropSlot(t, seq);
        return true;
    }

    /// <summary>The songs in the slots strictly before (t, seq), nearest first, for as long as the slots are filled: the walk stops at the first empty slot.</summary>
    public IEnumerable<Placed> Before(DateTime t, int seq)
    {
        int i = BisectLeft(_slotKeys, (t, seq), CompareKey);
        for (int j = i - 1; j >= 0; j--)
        {
            var got = PlacedAt(_slotKeys[j]);
            if (got.Count == 0) yield break;
            for (int k = got.Count - 1; k >= 0; k--) yield return got[k];
        }
    }

    /// <summary>The songs in the slots strictly after (t, seq), nearest first, for as long as the slots are filled.</summary>
    public IEnumerable<Placed> After(DateTime t, int seq)
    {
        int i = BisectRight(_slotKeys, (t, seq), CompareKey);
        for (int j = i; j < _slotKeys.Count; j++)
        {
            var got = PlacedAt(_slotKeys[j]);
            if (got.Count == 0) yield break;
            foreach (var p in got) yield return p;
        }
    }

    private static double? Nearest(List<DateTime>? times, DateTime t, double windowMin)
    {
        if (times is null || times.Count == 0 || windowMin <= 0) return null;
        var w = TimeSpan.FromMinutes(windowMin);
        int lo = BisectLeft(times, t - w, DtCmp);
        int hi = BisectRight(times, t + w, DtCmp);
        double? best = null;
        for (int i = lo; i < hi; i++)
        {
            var m = Math.Abs((t - times[i]).TotalSeconds) / 60.0;
            if (best is null || m < best) best = m;
        }
        return best;
    }

    private int FirstAt((DateTime T, int Seq) key) => BisectLeft(_keys, key, CompareKey);

    /// <summary>Whether any song placed in the slot at <paramref name="slot"/> has the attribute value.</summary>
    private bool SlotHasValue((DateTime T, int Seq) slot, string attr, string value)
    {
        for (int i = FirstAt(slot); i < _keys.Count && CompareKey(_keys[i], slot) == 0; i++)
            if (_items[i].Song.HasAttributeValue(attr, value)) return true;
        return false;
    }

    /// <summary>How many songs in a row, on both sides of the slot together, have the attribute value, counting no more than <paramref name="cap"/>. Neighbours are SLOTS:
    /// an empty slot ends the walk on its side. Same walk as <see cref="Before"/> and <see cref="After"/>, without their iterators.</summary>
    public int ValueRun(DateTime t, int seq, string attr, string value, int cap)
    {
        int run = 0;
        int at = BisectLeft(_slotKeys, (t, seq), CompareKey);
        for (int j = at - 1; j >= 0 && run < cap; j--)
        {
            var key = _slotKeys[j]; int p = FirstAt(key);
            if (p >= _keys.Count || CompareKey(_keys[p], key) != 0) break;            // empty slot: a gap
            int end = p; while (end + 1 < _keys.Count && CompareKey(_keys[end + 1], key) == 0) end++;
            bool broke = false;
            for (int k = end; k >= p; k--) { if (!_items[k].Song.HasAttributeValue(attr, value)) { broke = true; break; } if (++run >= cap) break; }
            if (broke || run >= cap) break;
        }
        for (int j = BisectRight(_slotKeys, (t, seq), CompareKey); j < _slotKeys.Count && run < cap; j++)
        {
            var key = _slotKeys[j]; int p = FirstAt(key);
            if (p >= _keys.Count || CompareKey(_keys[p], key) != 0) break;
            bool broke = false;
            for (int k = p; k < _keys.Count && CompareKey(_keys[k], key) == 0; k++) { if (!_items[k].Song.HasAttributeValue(attr, value)) { broke = true; break; } if (++run >= cap) break; }
            if (broke || run >= cap) break;
        }
        return run;
    }

    /// <summary>Whether a song with the attribute value sits within <paramref name="n"/> music SLOTS of this one, either side. Slots are counted whether they hold a song yet or not:
    /// "at least n other songs between" is measured in slots, so closing a gap later (or filling a slot in between) can never turn a legal pair into a break.</summary>
    public bool ValueWithinSlots(DateTime t, int seq, int n, string attr, string value)
    {
        int at = BisectLeft(_slotKeys, (t, seq), CompareKey);
        for (int j = at - 1, c = 0; j >= 0 && c < n; j--, c++) if (SlotHasValue(_slotKeys[j], attr, value)) return true;
        for (int j = BisectRight(_slotKeys, (t, seq), CompareKey), c = 0; j < _slotKeys.Count && c < n; j++, c++) if (SlotHasValue(_slotKeys[j], attr, value)) return true;
        return false;
    }

    /// <summary>Placed songs further than the next slot, up to <paramref name="maxSlots"/> slots away on either side, that carry a hard value_sep rule at least that far reaching:
    /// placing a song between them and a candidate can matter to them even though they are not its immediate neighbours.</summary>
    public List<(Placed Nb, int Dist, bool After)> SeparationNeighbours(DateTime t, int seq, int maxSlots)
    {
        List<(Placed, int, bool)>? found = null;
        void Look(int j, int dist, bool after)
        {
            var key = _slotKeys[j];
            for (int i = FirstAt(key); i < _keys.Count && CompareKey(_keys[i], key) == 0; i++)
                if (_items[i].AdjRules is { Count: > 0 } ar && ar.Any(r => r.Type == "value_sep" && r.Min >= dist)) (found ??= new()).Add((_items[i], dist, after));
        }
        int at = BisectLeft(_slotKeys, (t, seq), CompareKey);
        for (int j = at - 2, d = 2; j >= 0 && d <= maxSlots; j--, d++) Look(j, d, false);
        for (int j = BisectRight(_slotKeys, (t, seq), CompareKey) + 1, d = 2; j < _slotKeys.Count && d <= maxSlots; j++, d++) Look(j, d, true);
        return found ?? EmptySeparation;
    }
    private static readonly List<(Placed, int, bool)> EmptySeparation = new();

    /// <summary>How many songs with the attribute value play in [from, to): placed ones and plays that aired without being scheduled.</summary>
    public int CountValueBetween(DateTime from, DateTime to, string attr, string value)
    {
        int n = 0;
        for (int i = BisectLeft(_keys, (from, int.MinValue), CompareKey); i < _keys.Count && _keys[i].T < to; i++)
            if (_items[i].Song.HasAttributeValue(attr, value)) n++;
        foreach (var (et, es) in _extras) if (et >= from && et < to && es.HasAttributeValue(attr, value)) n++;
        return n;
    }

    /// <summary>The placements with time in [from, to), in order.</summary>
    public IEnumerable<Placed> Between(DateTime from, DateTime to)
    {
        int i = BisectLeft(_keys, (from, int.MinValue), CompareKey);
        for (; i < _keys.Count && _keys[i].T < to; i++) yield return _items[i];
    }

    /// <summary>Closest play, in minutes, by any artist on the song or one protected with them, counting plays of the song itself too (a prior-day check).</summary>
    public double? NearestArtistAny(Song song, DateTime t, double windowMin)
    {
        double? best = null;
        foreach (var aid in song.AllArtistIds())
        {
            var m = NearestArtist(aid, "", t, windowMin);
            if (m is not null && (best is null || m < best)) best = m;
        }
        return best;
    }

    public double? NearestSong(string songId, DateTime t, double windowMin) => Nearest(_songTimes.GetValueOrDefault(songId), t, windowMin);

    /// <summary>Closest play, in minutes, by ANY artist on this song (main or secondary, each with its protection links) other than the song itself.</summary>
    public double? NearestArtistOf(Song song, DateTime t, double windowMin)
    {
        double? best = null;
        foreach (var aid in song.AllArtistIds())
        {
            var m = NearestArtist(aid, song.Id, t, windowMin);
            if (m is not null && (best is null || m < best)) best = m;
        }
        return best;
    }

    public double? NearestArtist(string artistId, string excludeSongId, DateTime t, double windowMin)
    {
        var best = NearestPlayBy(artistId, excludeSongId, t, windowMin);
        if (_links.TryGetValue(artistId, out var linked))
            foreach (var other in linked)
            {
                var m = NearestPlayBy(other, excludeSongId, t, windowMin);
                if (m is not null && (best is null || m < best)) best = m;
            }
        return best;
    }

    private double? NearestPlayBy(string artistId, string excludeSongId, DateTime t, double windowMin)
    {
        if (!_artistPlays.TryGetValue(artistId, out var plays) || plays.Count == 0 || windowMin <= 0) return null;
        var w = TimeSpan.FromMinutes(windowMin);
        int lo = BisectLeft(plays, (t - w, ""), ArtistTimeCmp);
        double? best = null;
        for (int i = lo; i < plays.Count; i++)
        {
            var (x, sid) = plays[i];
            if (x > t + w) break;
            if (sid == excludeSongId) continue;
            var m = Math.Abs((t - x).TotalSeconds) / 60.0;
            if (best is null || m < best) best = m;
        }
        return best;
    }

    public double? NearestKeyword(string kw, DateTime t, double windowMin) => Nearest(_kwTimes.GetValueOrDefault(kw), t, windowMin);

    /// <summary>The song's latest placement at or before <paramref name="t"/>. A placement at exactly t counts: clock
    /// positions without offsets share one time, and a song just placed there has just played.</summary>
    public DateTime? LastPlayBefore(string songId, DateTime t)
    {
        if (!_songTimes.TryGetValue(songId, out var times) || times.Count == 0) return null;
        int i = BisectRight(times, t, DtCmp);
        return i > 0 ? times[i - 1] : null;
    }

    public int PlaysOn(string songId, DateOnly d) => _dayCounts.GetValueOrDefault((songId, d));
}

/// <summary>Circle-of-fifths helpers for the key_mix rule.</summary>
public static class KeyMixing
{
    private static readonly Dictionary<string, int> Cof = new()
    {
        ["C"] = 0, ["G"] = 1, ["D"] = 2, ["A"] = 3, ["E"] = 4, ["B"] = 5, ["F#"] = 6, ["Gb"] = 6, ["C#"] = 7, ["Db"] = 7,
        ["G#"] = 8, ["Ab"] = 8, ["D#"] = 9, ["Eb"] = 9, ["A#"] = 10, ["Bb"] = 10, ["F"] = 11,
    };

    public static (string? Root, bool IsMinor) ParseKey(string? keyStr)
    {
        if (string.IsNullOrEmpty(keyStr)) return (null, false);
        var k = keyStr.Trim();
        if (k.EndsWith('m') && k.Length >= 2)
        {
            var root = k[..^1];
            if (Cof.ContainsKey(root)) return (root, true);
        }
        if (Cof.ContainsKey(k)) return (k, false);
        return (null, false);
    }

    public static int? CofDistance(string? k1, string? k2)
    {
        var (r1, _) = ParseKey(k1);
        var (r2, _) = ParseKey(k2);
        if (r1 is null || r2 is null) return null;
        var d = Math.Abs(Cof[r1] - Cof[r2]);
        return Math.Min(d, 12 - d);
    }

    public static bool IsRelativePair(string? k1, string? k2)
    {
        var (r1, m1) = ParseKey(k1);
        var (r2, m2) = ParseKey(k2);
        if (r1 is null || r2 is null || m1 == m2) return false;
        var majorPos = !m1 ? Cof[r1] : Cof[r2];
        var minorPos = !m1 ? Cof[r2] : Cof[r1];
        return ((minorPos - majorPos) % 12 + 12) % 12 == 3;
    }

    /// <summary>same: dist 0; harmonic: dist &lt;= 1; overtone: dist &lt;= 1 or relative major/minor.</summary>
    public static bool RelationshipOk(string? candidateKey, string? prevKey, string mode)
    {
        var dist = CofDistance(candidateKey, prevKey);
        if (dist is null) return true;
        return mode switch
        {
            "same" => dist == 0,
            "harmonic" => dist <= 1,
            "overtone" => dist <= 1 || IsRelativePair(candidateKey, prevKey),
            _ => true,
        };
    }
}
