using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using MusicDirector.App.ViewModels;
using MusicDirector.Core.Scanner;

namespace MusicDirector.App.Views;

/// <summary>"Song Details" for a scanned file: edit the row before import, re-scan, preview, raw chunk data.</summary>
public sealed class ImportDetailsWindow : Window
{
    private readonly ImportRow _row;
    private readonly MainViewModel _main;
    private readonly StackPanel _raw = new() { Spacing = 4 };

    public ImportDetailsWindow(ImportRow row, MainViewModel main)
    {
        _row = row; _main = main;
        var r = row.Row;
        Title = $"Song Details — {(r.Title.Length > 0 ? r.Title : r.FileName)}";
        Width = 820; Height = 720; WindowStartupLocation = WindowStartupLocation.CenterOwner;

        TextBox Text(string v, Action<string> set, string? watermark = null)
        {
            var tb = new TextBox { Text = v, Watermark = watermark };
            tb.LostFocus += (_, _) => set(tb.Text ?? "");
            return tb;
        }
        NumericUpDown Num(double v, double min, double max, Action<int> set)
        {
            var n = new NumericUpDown { Value = (decimal)v, Minimum = (decimal)min, Maximum = (decimal)max, FormatString = "0" };
            n.ValueChanged += (_, e) => set((int)(e.NewValue ?? 0));
            return n;
        }
        ComboBox Combo(string[] items, string v, Action<string> set)
        {
            var cb = new ComboBox { ItemsSource = items, SelectedItem = items.Contains(v) ? v : items[0], HorizontalAlignment = HorizontalAlignment.Stretch };
            cb.SelectionChanged += (_, _) => set(cb.SelectedItem as string ?? "");
            return cb;
        }
        TextBox TimeBox(int ms, Action<int> set)
        {
            var tb = new TextBox { Text = Converters.Fmt.Ms(ms).Length > 0 ? Converters.Fmt.Ms(ms) : "0:00" };
            tb.LostFocus += (_, _) =>
            {
                var t = (tb.Text ?? "").Trim();
                int value = 0;
                if (t.Contains(':')) { var p = t.Split(':'); if (p.Length == 2 && int.TryParse(p[0], out var m) && int.TryParse(p[1], out var s)) value = (m * 60 + s) * 1000; }
                else if (double.TryParse(t, out var sec)) value = (int)(sec * 1000);
                set(value); tb.Text = value > 0 ? Converters.Fmt.Ms(value) : "0:00";
            };
            return tb;
        }
        StackPanel Field(string label, Control c) => new() { Spacing = 2, Margin = new Thickness(0, 0, 12, 8), Children = { new TextBlock { Text = label, FontSize = 11, Foreground = Brushes.Gray }, c } };
        TextBlock Section(string t) => new() { Text = t, FontSize = 11, Foreground = Brushes.Gray, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 2) };

        var catChoices = row.CategoryChoices.ToList();
        var catBox = new ComboBox { ItemsSource = catChoices, SelectedItem = row.Category, HorizontalAlignment = HorizontalAlignment.Stretch, ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<CategoryChoice>((c, _) => new TextBlock { Text = c.Label }) };
        catBox.SelectionChanged += (_, _) => row.Category = catBox.SelectedItem as CategoryChoice;

        var grid = new UniformGrid { Columns = 2 };
        grid.Children.Add(Field("Title", Text(r.Title, v => { r.Title = v; r.TagHasTitle = true; })));
        grid.Children.Add(Field("Artist", Text(r.ArtistName, v => { r.ArtistName = v; r.TagHasArtist = true; })));
        grid.Children.Add(Field("Cut #", Text(r.CutId, v => r.CutId = v, "Automation ID from SCOT/CART")));
        grid.Children.Add(Field("Automation Category", Text(r.AutomationCategory, v => row.AutomationCategory = v)));
        grid.Children.Add(Field("File Path", Text(r.FilePath, v => r.FilePath = v)));
        grid.Children.Add(Field("Release Year", Num(r.ReleaseYear, 0, 2100, v => r.ReleaseYear = v)));
        grid.Children.Add(Field("Category", catBox));
        grid.Children.Add(Field("Genre", Text(r.Genre, v => r.Genre = v)));

        var timing = new UniformGrid { Columns = 3 };
        timing.Children.Add(Field("Duration", TimeBox(r.DurationMs, v => r.DurationMs = v)));
        timing.Children.Add(Field("Intro", TimeBox(r.IntroMs, v => r.IntroMs = v)));
        timing.Children.Add(Field("Segue Point", TimeBox(r.SegueMs, v => r.SegueMs = v)));

        // Waveform editor for Intro / EOM; writes back into the row's timing fields
        var wave = new WaveformEditor { FilePath = row.SourcePath, IntroMs = r.IntroMs > 0 ? r.IntroMs : null, EomMs = r.SegueMs > 0 ? r.SegueMs : null };
        wave.PropertyChanged += (_, e) =>
        {
            if (e.Property == WaveformEditor.IntroMsProperty) r.IntroMs = wave.IntroMs ?? 0;
            if (e.Property == WaveformEditor.EomMsProperty) r.SegueMs = wave.EomMs ?? 0;
        };

        var feel = new UniformGrid { Columns = 3 };
        feel.Children.Add(Field("BPM", Num(r.Bpm, 0, 300, v => r.Bpm = v)));
        feel.Children.Add(Field("Tempo", Combo(SongEditViewModel.Tempos, r.Tempo, v => r.Tempo = v)));
        feel.Children.Add(Field("Energy (1-10)", Num(r.Energy, 1, 10, v => r.Energy = v)));
        feel.Children.Add(Field("Mood", Combo(SongEditViewModel.Moods, r.Mood, v => r.Mood = v)));
        feel.Children.Add(Field("Gender", Combo(new[] { "—", "male", "female", "group", "duet", "instrumental" }, r.Gender.Length > 0 ? r.Gender : "—", v => r.Gender = v == "—" ? "" : v)));
        feel.Children.Add(Field("Decade", Combo(new[] { "—", "60s", "70s", "80s", "90s", "00s", "10s", "20s" }, r.Decade.Length > 0 ? r.Decade : "—", v => r.Decade = v == "—" ? "" : v)));

        var codes = Text(string.Join(", ", r.SoundCodes), v => r.SoundCodes = v.Split(',').Select(s => s.Trim().ToUpperInvariant()).Where(s => s.Length > 0).ToList());
        var notes = new TextBox { Text = r.Notes, AcceptsReturn = true, MinHeight = 48 };
        notes.LostFocus += (_, _) => r.Notes = notes.Text ?? "";

        var play = new Button { Content = "▶ Preview", Classes = { "sm" } };
        play.Click += (_, _) => { if (File.Exists(row.SourcePath)) AudioPlayer.Instance.Toggle(row.SourcePath, "import:" + row.FileName, row.FileName); };
        var rescan = new Button { Content = "↺ Re-scan", Classes = { "sm" } };
        rescan.Click += async (_, _) =>
        {
            rescan.Content = "Scanning…"; rescan.IsEnabled = false;
            var path = File.Exists(r.FilePath) ? r.FilePath : null;
            if (path is not null)
            {
                var fresh = await Task.Run(() => _main.State.Import.Scan(path));
                r.ChunksFound = fresh.ChunksFound; r.ParseErrors = fresh.ParseErrors; r.Raw = fresh.Raw;
                r.DurationMs = fresh.DurationMs; r.IntroMs = fresh.IntroMs; r.SegueMs = fresh.SegueMs; r.SampleRate = fresh.SampleRate; r.BitsPerSample = fresh.BitsPerSample; r.NumChannels = fresh.NumChannels;
                r.CategoryHint = fresh.CategoryHint; r.OutCue = fresh.OutCue; r.ReleaseYear = fresh.ReleaseYear; r.AutomationCategory = fresh.AutomationCategory; r.CutId = fresh.CutId;
                row.Refresh(); BuildRaw();
            }
            rescan.Content = "↺ Re-scan"; rescan.IsEnabled = true;
        };
        var done = new Button { Content = "Done", Classes = { "primary" }, MinWidth = 80, HorizontalAlignment = HorizontalAlignment.Right };
        done.Click += (_, _) => Close();

        BuildRaw();
        var rawToggle = new Expander { Header = "Raw Parse Data", Content = _raw, Margin = new Thickness(0, 8, 0, 0) };

        Content = new DockPanel
        {
            Children =
            {
                DockTo(new Border { Padding = new Thickness(16, 10), Child = new DockPanel { Children = { DockTo(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { play, rescan } }, Dock.Right), new TextBlock { Text = Title, FontSize = 16, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis } } } }, Dock.Top),
                DockTo(new Border { Padding = new Thickness(16, 8), Child = done }, Dock.Bottom),
                new ScrollViewer
                {
                    Content = new StackPanel
                    {
                        Margin = new Thickness(16, 0), Spacing = 2,
                        Children =
                        {
                            grid, Section("TIMING"), timing, Section("WAVEFORM — INTRO & EOM"), wave, Section("FEEL & ENERGY"), feel,
                            Section("SOUND CODES"), Field("Codes (comma-separated, e.g. UP, BALLAD, ROCK)", codes),
                            Section("NOTES"), notes, rawToggle,
                        },
                    },
                },
            },
        };
        Closed += (_, _) => { if (AudioPlayer.Instance.NowPlayingId == "import:" + row.FileName) AudioPlayer.Instance.Stop(); };
    }

    private static Control DockTo(Control c, Dock d) { DockPanel.SetDock(c, d); return c; }

    private void BuildRaw()
    {
        _raw.Children.Clear();
        var raw = _row.Row.Raw;
        if (raw is null) { _raw.Children.Add(new TextBlock { Text = MusicDirector.Core.Scanner.AudioFormats.IsMp3(_row.Row.FilePath) ? "MP3 files carry ID3 tags (shown in the fields), not RIFF chunks." : "No raw chunk data available — file may need re-scanning.", Foreground = Brushes.Gray }); return; }
        TextBlock Line(string k, string v, bool warn = false) => new() { Text = $"{k}: {v}", FontFamily = new FontFamily("Consolas"), FontSize = 12, Foreground = warn ? Brushes.IndianRed : null };
        TextBlock Head(string t) => new() { Text = t, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 2) };
        if (raw.Fmt is { } f)
        {
            _raw.Children.Add(Head("FMT chunk"));
            _raw.Children.Add(Line("audio_format", $"{f.AudioFormat} {(f.AudioFormat == 1 ? "(PCM)" : f.AudioFormat == 3 ? "(IEEE float)" : "(other)")}"));
            _raw.Children.Add(Line("num_channels", f.NumChannels.ToString())); _raw.Children.Add(Line("sample_rate", $"{f.SampleRate} Hz"));
            _raw.Children.Add(Line("byte_rate", f.ByteRate.ToString() + (f.ByteRate == 0 ? "  ← 0 causes duration=0" : ""), f.ByteRate == 0));
            _raw.Children.Add(Line("block_align", f.BlockAlign.ToString())); _raw.Children.Add(Line("bits_per_sample", f.BitsPerSample.ToString()));
        }
        if (raw.Cart is { } c)
        {
            _raw.Children.Add(Head($"CART chunk (v{c.Version})"));
            foreach (var (k, v) in new[] { ("title", c.Title), ("artist", c.Artist), ("cut_id", c.CutId), ("client_id", c.ClientId), ("category", c.Category), ("classification", c.Classification), ("out_cue", c.OutCue), ("start_date", c.StartDate), ("end_date", c.EndDate), ("producer_app_id", c.ProducerAppId), ("user_def", c.UserDef), ("url", c.Url), ("tag_text", c.TagText) })
                _raw.Children.Add(Line(k, v.Length > 0 ? v : "—"));
            _raw.Children.Add(Line("level_reference", c.LevelReference.ToString()));
            _raw.Children.Add(Head("CART Timers"));
            if (c.Timers.Count == 0) _raw.Children.Add(new TextBlock { Text = "no timers parsed", Foreground = Brushes.Gray });
            var sr = raw.Fmt?.SampleRate ?? 44100;
            foreach (var t in c.Timers) _raw.Children.Add(Line(t.Usage, t.IsSet ? $"{t.ValueSamples} samples → {(long)(t.ValueSamples / (double)sr * 1000)} ms" : "not set (0xFFFFFFFF)"));
        }
        if (raw.Scot is { } s)
        {
            _raw.Children.Add(Head("SCOT chunk"));
            _raw.Children.Add(Line("cut_number", s.CutId)); _raw.Children.Add(Line("title", s.Title)); _raw.Children.Add(Line("artist", s.Artist));
            _raw.Children.Add(Line("intro_seconds", $"{s.IntroSeconds} → {s.IntroMs} ms" + (s.IntroSeconds == 0 ? " (0 = no intro)" : "")));
            _raw.Children.Add(Line("end", $"{s.EndSeconds}.{s.EndHundredths:00} s → {s.DurationMs} ms" + (s.DurationMs == 0 ? "  ← 0 causes duration=0" : ""), s.DurationMs == 0));
            _raw.Children.Add(Line("eomstrt", $"{s.EomStrt} tenths → {s.SegueMs} ms")); _raw.Children.Add(Line("asclen", $"{s.Asclen} → {s.AsclenMs} ms"));
        }
        if (raw.ParseErrors.Count > 0) { _raw.Children.Add(Head("Parse Errors")); foreach (var e in raw.ParseErrors) _raw.Children.Add(Line("•", e, true)); }
    }
}
