using Avalonia.VisualTree;
using Avalonia.Input;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Logging;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MusicDirector.App.ViewModels;
using MusicDirector.App.Views;

namespace MusicDirector.App;

/// <summary>`MusicDirector.exe --smoke DBPATH OUTDIR`: open the database, show every page, render
/// each to a PNG and collect Avalonia binding warnings. Exit code 1 when a page throws or a
/// binding error is logged. Used by the build to catch XAML mistakes without clicking through.</summary>
public static class Smoke
{
    private sealed class Sink : ILogSink
    {
        public readonly List<string> Lines = new();
        public bool IsEnabled(LogEventLevel level, string area) => level >= LogEventLevel.Warning;
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) => Add(level, area, source, messageTemplate);
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        {
            var msg = messageTemplate;
            var re = new System.Text.RegularExpressions.Regex(@"\{[^}]*\}");
            for (int i = 0; i < propertyValues.Length; i++) msg = re.Replace(msg, (propertyValues[i]?.ToString() ?? "null").Replace("$", "$$"), 1);
            Add(level, area, source, msg);
        }
        private void Add(LogEventLevel level, string area, object? source, string msg)
        {
            if (area == LogArea.Binding && msg.Contains("$parent[") && msg.Contains("DataContext: Value is null")) return;   // view being torn down
            lock (Lines) Lines.Add($"[{level}] {area} {source?.GetType().Name}: {msg}");
        }
    }

    /// <summary>Press a few rows of a grid (the first rows and half-visible ones at the bottom) and report how far the
    /// row, its contents, the column headers or the grid's scroll position moved. A click must move nothing.</summary>
    private static async Task<(double Worst, double RowShift, double Content, double Header, double Scroll, string Detail)> ClickStability(Window window, DataGrid cg)
    {
        await Task.Delay(200);
        var scrollBars = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(cg).OfType<Avalonia.Controls.Primitives.ScrollBar>().ToList();
        double YOf(DataGridRow r) => r.TranslatePoint(new Point(0, 0), cg)?.Y ?? double.NaN;
        var rows = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(cg).OfType<DataGridRow>().Where(r => r.IsVisible && r.Bounds.Height > 1 && !double.IsNaN(YOf(r))).OrderBy(YOf).ToList();
        double rowW = 0, contW = 0, hdrW = 0, scrW = 0; var detail = "";
        foreach (var rowV in rows.Take(2).Concat(rows.TakeLast(2)).Distinct().ToList())
        {
            var cell = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(rowV).OfType<DataGridCell>().FirstOrDefault(); if (cell is null) continue;
            Rect[] Snap() => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(rowV).OfType<Control>().Where(c => c is TextBlock || c is Button).Select(c => new Rect(c.TranslatePoint(new Point(0, 0), cg) ?? default, c.Bounds.Size)).ToArray();
            Point[] Hdr() => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(cg).OfType<DataGridColumnHeader>().Select(h => h.TranslatePoint(new Point(0, 0), cg) ?? default).ToArray();
            var y0 = YOf(rowV); var s0 = Snap(); var h0 = Hdr(); var sc0 = scrollBars.Select(b => b.Value).ToArray();
            var ptr = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), Avalonia.Input.PointerType.Mouse, true);
            var props = new Avalonia.Input.PointerPointProperties(Avalonia.Input.RawInputModifiers.LeftMouseButton, Avalonia.Input.PointerUpdateKind.LeftButtonPressed);
            cell.RaiseEvent(new Avalonia.Input.PointerPressedEventArgs(cell, ptr, cell, new Point(8, Math.Min(cell.Bounds.Height - 2, 6)), 0, props, Avalonia.Input.KeyModifiers.None, 1) { RoutedEvent = Avalonia.Input.InputElement.PointerPressedEvent });
            await Task.Delay(150); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var y1 = YOf(rowV); var s1 = Snap(); var h1 = Hdr(); var sc1 = scrollBars.Select(b => b.Value).ToArray();
            rowW = Math.Max(rowW, double.IsNaN(y1) ? 999 : Math.Abs(y1 - y0));
            if (s0.Length != s1.Length) contW = 999; else for (var q = 0; q < s0.Length; q++) contW = Math.Max(contW, Math.Max(Math.Abs(s0[q].X - s1[q].X), Math.Abs(s0[q].Y - s1[q].Y)));
            for (var q = 0; q < Math.Min(h0.Length, h1.Length); q++) hdrW = Math.Max(hdrW, Math.Max(Math.Abs(h0[q].X - h1[q].X), Math.Abs(h0[q].Y - h1[q].Y)));
            for (var q = 0; q < Math.Min(sc0.Length, sc1.Length); q++) scrW = Math.Max(scrW, Math.Abs(sc0[q] - sc1[q]));
            detail += $"[sel={(cg.SelectedItem != null)} y{y0:0}->{y1:0}]";
        }
        return (Math.Max(Math.Max(rowW, contW), Math.Max(hdrW, scrW)), rowW, contW, hdrW, scrW, detail);
    }

    public static async Task RunAsync(Window window, string dbPath, string outDir)
    {
        ViewModels.SongEditViewModel.CartWritesEnabled = false;   // the smoke run edits songs whose files are real audio: it must never write into them
        var sink = new Sink();
        Logger.Sink = sink;
        Directory.CreateDirectory(outDir);
        var report = new StringBuilder();
        var failures = 0;
        AppState state;
        try { state = AppState.LoadFrom(dbPath); }
        catch (Exception e) { File.WriteAllText(Path.Combine(outDir, "report.txt"), "OPEN FAILED: " + e); Environment.Exit(2); return; }
        var vm = new MainViewModel(state);
        window.DataContext = vm;
        if (Environment.GetEnvironmentVariable("MD_SMOKE_SIZE") is { Length: > 0 } sz && sz.Split('x') is { Length: 2 } wh && int.TryParse(wh[0], out var winW) && int.TryParse(wh[1], out var winH))
        { window.Width = winW; window.Height = winH; }
        window.Show();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        report.AppendLine($"db={dbPath} station={state.Tenant?.StationName} stations={vm.Stations.Count}");
        // the licensing lock screen, as a new install sees it (no network call is made in a smoke run)
        vm.LicenseGate = true; vm.LicenseTitle = "Waiting for authorization";
        vm.LicenseDetail = "This installation has registered with the licensing server and is waiting to be authorized. It checks again every minute and unlocks on its own; there is nothing to enter here.";
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Save(window, Path.Combine(outDir, "license-gate.png"));
        vm.LicenseGate = false;
        report.AppendLine($"    license gate: {(state.LicensingDisabled ? "ok (off in smoke)" : "FAILED (licensing active in smoke run)")}");
        if (!state.LicensingDisabled) failures++;

        var t = state.Tenant!;
        var firstLog = state.Schedule.ListLogs(t).FirstOrDefault();
        var pages = new List<(string Name, string Page, object? Param)>
        {
            ("schedule", "schedule", null), ("log", "log", firstLog is null ? null : new LogEditViewModel.OpenRequest(firstLog.Id)),
            ("grid", "grid", null), ("library", "library", null), ("clocks", "clocks", null), ("events", "events", null), ("rules", "rules", null),
            ("categories", "categories", null), ("artists", "artists", null), ("import", "import", null), ("ai", "ai", null), ("intros", "intros", null), ("utils", "utils", null),
            ("settings", "settings", null), ("admin", "admin", null), ("util-asplayed", "util-asplayed", null), ("util-files", "util-files", null), ("util-watched", "util-watched", null), ("util-station", "util-station", null), ("util-backup", "util-backup", null), ("set-ai", "set-ai", null), ("set-license", "set-license", null), ("set-output", "set-output", null),
        };
        foreach (var (name, page, param) in pages)
        {
            var before = sink.Lines.Count;
            try
            {
                await vm.Navigate(page, param);
                await Task.Delay(400);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                if (vm.Current is ClocksViewModel cvm)
                {
                    // create a clock, check it is selected and listed, then delete it again
                    var n0 = cvm.Clocks.Count;
                    await cvm.NewClockCommand.ExecuteAsync(null);
                    cvm.NewName = "Smoke Clock"; cvm.NewDescription = "created by --smoke";
                    await cvm.CreateClockCommand.ExecuteAsync(null);
                    var okCreate = cvm.Selected?.Name == "Smoke Clock" && cvm.Clocks.Count == n0 + 1 && cvm.Clocks.Any(c => c.IsSelected && c.Name == "Smoke Clock");
                    report.AppendLine($"    clock create: {(okCreate ? "ok" : "FAILED")} (selected={cvm.Selected?.Name}, count {n0}->{cvm.Clocks.Count})");
                    if (!okCreate) failures++;
                    if (cvm.Selected?.Name == "Smoke Clock")
                    {
                        // add a spot break position pointing at a new event, save, reload, and check the event stuck
                        var ev = state.Library.CreateEvent(t, new Core.Models.Event { EventId = "SMOKE BREAK", EventType = "spot_break", Title = "Smoke break", DurationMs = 120000, StartsAtSeconds = 1500 });
                        await cvm.OnActivatedAsync();   // picks up the new event in the dropdown list
                        cvm.AddPositionCommand.Execute("spot_break");
                        var pos = cvm.Positions.Last();
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        // pick through the real ComboBox in the row, as a user would
                        var combo = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<ComboBox>()
                            .FirstOrDefault(cb => ReferenceEquals(cb.DataContext, pos) && cb.ItemsSource is IEnumerable<EventChoice>);
                        var choice = combo?.ItemsSource?.OfType<EventChoice>().FirstOrDefault(c => c.EventId == "SMOKE BREAK");
                        var trace = new List<string>();
                        pos.PropertyChanged += (_, pe) => trace.Add($"{pe.PropertyName}:'{pos.EventId}'/{(pos.SpotBreakChoice?.EventId ?? "null")}");
                        if (combo is not null) combo.SelectionChanged += (_, se) => trace.Add($"combo sel -> {(combo.SelectedItem as EventChoice)?.EventId ?? "null"} (items={combo.ItemsSource?.OfType<EventChoice>().Count()})");
                        if (combo is not null && choice is not null) combo.SelectedItem = choice; else pos.SpotBreakChoice = pos.SpotBreakChoices.FirstOrDefault(c => c.EventId == "SMOKE BREAK");
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        report.AppendLine($"    spot break combo: found={combo is not null} selectedAfterPick={(combo?.SelectedItem as EventChoice)?.EventId} vmEventId={pos.EventId}");
                        foreach (var line in trace.Take(40)) report.AppendLine("      " + line);
                        Save(window, Path.Combine(outDir, "clocks-break.png"));
                        var beforeSave = pos.EventId;
                        pos.BreakDurationText = "1:30";                       // own break length
                        pos.StartsAtText = "40:00";                           // own hard start (event says 25:00)
                        cvm.AddPositionCommand.Execute("timesync");           // and a timesync after it
                        await cvm.SavePositionsCommand.ExecuteAsync(null);
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        var storedAll = state.Clocks.GetClock(t, cvm.Selected!.Id)!.Positions.OrderBy(p => p.OrderIndex).ToList();
                        var stored = storedAll[^2]; var storedSync = storedAll[^1];
                        var shown = cvm.Positions[^2];
                        var okBreak = beforeSave == "SMOKE BREAK" && stored.EventId == "SMOKE BREAK" && stored.BreakDurationMs == 90000 && stored.OffsetSeconds == 2400 && storedSync.PositionType == "timesync"
                                      && shown.EventId == "SMOKE BREAK" && shown.SpotBreakChoice?.EventId == "SMOKE BREAK" && shown.BreakDurationText == "1:30" && shown.StartsAtText == "40:00";
                        report.AppendLine($"    spot break: {(okBreak ? "ok" : "FAILED")} choiceFound={choice is not null} beforeSave={beforeSave} stored={stored.EventId} storedDur={stored.BreakDurationMs} storedStart={stored.OffsetSeconds} sync={storedSync.PositionType} shownAfter={shown.EventId} shownChoice={shown.SpotBreakChoice?.EventId} shownDur={shown.BreakDurationText} shownStart={shown.StartsAtText} saveError={cvm.SaveError}");
                        if (!okBreak) failures++;
                        // Ctrl+C / Ctrl+V on a clock line, through the window's key handling (not only the commands)
                        {
                            var clocksView = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<MusicDirector.App.Views.ClocksView>().FirstOrDefault();
                            var countBefore = cvm.Positions.Count; var logMark = sink.Lines.Count;
                            // the key press starts from a button OUTSIDE the clock page (the keyboard focus is elsewhere), as after a click on a line's background
                            var elsewhere = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Button>().FirstOrDefault(b => clocksView is null || !Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(clocksView).Contains(b));
                            Control? keySource = (Control?)elsewhere ?? clocksView;
                            KeyEventArgs Key2(Key k) => new() { RoutedEvent = InputElement.KeyDownEvent, Key = k, KeyModifiers = KeyModifiers.Control, Source = keySource };
                            keySource?.RaiseEvent(Key2(Key.V));   // nothing copied yet: nothing happens
                            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                            var nothingYet = cvm.Positions.Count == countBefore;
                            cvm.CopyPosition(cvm.Positions[0]);
                            keySource?.RaiseEvent(Key2(Key.V));
                            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                            // a synthetic key press makes Avalonia log one 'PlatformImpl is null' line for the window; a real key press does not
                            lock (sink.Lines) for (int li = sink.Lines.Count - 1; li >= logMark; li--) if (sink.Lines[li].Contains("PlatformImpl is null, couldn't handle input")) sink.Lines.RemoveAt(li);
                            var okPaste = clocksView is not null && nothingYet && cvm.Positions.Count == countBefore + 1 && elsewhere is not null;
                            report.AppendLine($"    clock paste (Ctrl+V via the window): {(okPaste ? "ok" : "FAILED")} (view={(clocksView is not null)}, {countBefore} -> {cvm.Positions.Count})");
                            if (!okPaste) failures++;
                        }
                        Save(window, Path.Combine(outDir, "clocks-break.png"));
                        state.Clocks.DeleteClock(t, cvm.Selected.Id);
                        state.Library.DeleteEvent(t, ev.Id);
                        await cvm.OnActivatedAsync();
                    }
                    if (cvm.Clocks.Count > 0) { await cvm.SelectClockCommand.ExecuteAsync(cvm.Clocks[0]); await Task.Delay(300); }
                }
                if (vm.Current is LibraryViewModel)
                {
                    await Task.Delay(400);
                    // load a fixture into the player so the transport bar shows in library.png
                    var wavDir = Environment.GetEnvironmentVariable("MD_SMOKE_WAVS");
                    var wav = wavDir is { Length: > 0 } && Directory.Exists(wavDir) ? Directory.EnumerateFiles(wavDir, "*.wav").FirstOrDefault() : null;
                    if (wav is not null)
                    {
                        var started = AudioPlayer.Instance.Play(wav, "smoke", "Smoke test — " + Path.GetFileName(wav));
                        await Task.Delay(300);
                        AudioPlayer.Instance.Pause();
                        report.AppendLine($"    player: started={started} hasTrack={AudioPlayer.Instance.HasTrack} paused={AudioPlayer.Instance.IsPaused} err={AudioPlayer.Instance.Error}");
                        if (!started || !AudioPlayer.Instance.HasTrack) failures++;
                    }
                }
                if (vm.Current is UtilsViewModel uvm)
                {
                    // the page as it looks once the licence has switched the feature on (sample rows, nothing is sent anywhere)
                    uvm.Available = true; uvm.StatusText = "Cloud backup is on for this installation. A copy of the database is kept on the licensing server.";
                    uvm.LastBackupText = "Last backup: Fri 19 Dec 2026, 02:15"; uvm.KeepText = "The newest 30 backups are kept; older ones are removed by the server.";
                    foreach (var (d, mb, lab) in new[] { (0, 11.8, "1.0.41 · Classic Rock"), (1, 11.7, "1.0.41 · Classic Rock"), (2, 11.7, "1.0.40 · Classic Rock, Radio Yacht") })
                        uvm.Backups.Add(new BackupRow(new Core.CloudBackup.CloudBackupInfo(d + 1, DateTime.UtcNow.AddDays(-d).AddHours(-3), (long)(mb * 1048576), "x", lab)));
                    await Task.Delay(300);
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Save(window, Path.Combine(outDir, "utils-on.png"));
                    uvm.Backups.Clear(); uvm.Available = false;
                }
                if (vm.Current is CategoriesViewModel wcv)
                {
                    // a category that watches a folder: the form saves the settings, a scan imports a new file (EOM filled from the audio),
                    // and saving the form again keeps the settings. Everything it makes is removed again.
                    var wdir = Path.Combine(Path.GetTempPath(), "md-smoke-watch-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(wdir);
                    string? wcatId = null; var wnote = new List<string>();
                    try
                    {
                        wcv.NewMusicCommand.Execute(null);
                        wcv.FormName = "Watch Smoke"; wcv.FormCode = "WSM"; wcv.FormWatchEnabled = true; wcv.FormWatchFolder = wdir; wcv.FormWatchEom = true; wcv.FormWatchExisting = false;
                        await wcv.SaveCommand.ExecuteAsync(null);
                        var wt = state.Tenant!;
                        var wcat = state.Library.ListCategories(wt).FirstOrDefault(c => c.ShortCode == "WSM");
                        wcatId = wcat?.Id;
                        if (wcat is null || !wcat.WatchEnabled || wcat.WatchFolder != wdir || !Core.Models.WatchOptions.Parse(wcat.WatchOptionsJson).Eom || wcat.WatchSince is null) wnote.Add("the form did not save the watch settings");
                        else
                        {
                            // a file arrives after the watch started
                            await Task.Delay(1100);
                            using (var ww = new NAudio.Wave.WaveFileWriter(Path.Combine(wdir, "Smoke Artist - Smoke Tone.wav"), new NAudio.Wave.WaveFormat(44100, 16, 1)))
                            { for (int i = 0; i < 3 * 44100; i++) ww.WriteSample((float)(0.7 * Math.Sin(2 * Math.PI * 440 * i / 44100.0))); for (int i = 0; i < 2 * 44100; i++) ww.WriteSample(0f); }
                            var wsvc = new Core.Services.FolderWatchService(state.Db, state.Import, state.Settings, new Core.Services.WatchAnalyzer(state.Db, state.Settings, state.AiApply, null, () => -11)) { StableAfter = TimeSpan.Zero };
                            var wr = await wsvc.ScanAsync(wt, Core.Scanner.FilenamePattern.ArtistTitle);
                            var wsong = state.Library.ListSongs(wt).FirstOrDefault(s => s.CategoryId == wcat.Id);
                            if (wr.Imported != 1 || wr.Analysed != 1 || wsong is null) wnote.Add($"scan imported {wr.Imported}, analysed {wr.Analysed}");
                            else if (!wsong.IsActive || wsong.SeguePointMs < 2800 || wsong.SeguePointMs > 3300 || wsong.Title != "Smoke Tone") wnote.Add($"song not as expected (active={wsong.IsActive}, eom={wsong.SeguePointMs}, title={wsong.Title})");
                            // the form again: nothing is lost
                            await wcv.OnActivatedAsync();
                            var row = wcv.MusicCats.FirstOrDefault(r => r.Category.Id == wcat.Id);
                            if (row is null) wnote.Add("category row not found");
                            else
                            {
                                wcv.EditCommand.Execute(row); await wcv.SaveCommand.ExecuteAsync(null);
                                var again = state.Library.ListCategories(wt).First(c => c.Id == wcat.Id);
                                if (!again.WatchEnabled || again.WatchFolder != wdir || again.WatchSince != wcat.WatchSince || !Core.Models.WatchOptions.Parse(again.WatchOptionsJson).Eom) wnote.Add("saving the form again changed the watch settings");
                            }
                        }
                    }
                    catch (Exception we) { wnote.Add("exception: " + we.Message); }
                    finally
                    {
                        try
                        {
                            using var wc = state.Db.Open();
                            if (wcatId is not null) { Core.Data.Db.Execute(wc, "DELETE FROM watch_pending WHERE category_id = @c", new { c = wcatId }); Core.Data.Db.Execute(wc, "DELETE FROM watch_events WHERE category_id = @c", new { c = wcatId }); Core.Data.Db.Execute(wc, "DELETE FROM songs WHERE category_id = @c", new { c = wcatId }); Core.Data.Db.Execute(wc, "DELETE FROM categories WHERE id = @c", new { c = wcatId }); }
                            Core.Data.Db.Execute(wc, "DELETE FROM artists WHERE name = 'Smoke Artist'");
                        }
                        catch { }
                        try { Directory.Delete(wdir, true); } catch { }
                    }
                    report.AppendLine($"    folder watch: {(wnote.Count == 0 ? "ok" : "FAILED")}{(wnote.Count == 0 ? "" : " (" + string.Join("; ", wnote) + ")")}");
                    if (wnote.Count > 0) failures++;
                    await wcv.OnActivatedAsync();
                }
                if (vm.Current is CategoriesViewModel catVm) { catVm.NewMusicCommand.Execute(null); await Task.Delay(200); }
                if (vm.Current is LogEditViewModel lvm && lvm.Entries.FirstOrDefault(e => e.HasSong) is { } firstEntry)
                {
                    // open the candidates panel for a filled slot and load one candidate's map (song + artist plays)
                    await lvm.Pick(firstEntry);
                    var cand = lvm.Candidates.FirstOrDefault();
                    if (cand is not null) await lvm.ShowCandidateMap(cand, pinned: true);
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    var okCand = lvm.PanelOpen && lvm.Candidates.Count > 0 && cand?.MapPlays is not null && cand.MapArtistPlays is not null;
                    report.AppendLine($"    candidates: {(okCand ? "ok" : "FAILED")} count={lvm.Candidates.Count} mapPlays={cand?.MapPlays?.Count} artistPlays={cand?.MapArtistPlays?.Count}");
                    if (!okCand) failures++;
                    Save(window, Path.Combine(outDir, "log-candidates.png"));
                    lvm.ClearSelectionCommand.Execute(null);
                    // drag and drop: the drop handler calls MoveTo; one row onto a neighbour in the same hour
                    var list = lvm.Entries.ToList();
                    var a = list.FirstOrDefault(e => e.HasSong && list.IndexOf(e) + 1 < list.Count && list[list.IndexOf(e) + 1].HasSong && list[list.IndexOf(e) + 1].Entry.Hour == e.Entry.Hour);
                    if (a is null) report.AppendLine("    drag-drop: SKIPPED (no adjacent pair)");
                    else
                    {
                        var b = list[list.IndexOf(a) + 1];
                        var idA = a.Id; var idB = b.Id;
                        await lvm.MoveTo(a, b);
                        var now = lvm.Entries.ToList();
                        var okDnd = now.FindIndex(e => e.Id == idA) > now.FindIndex(e => e.Id == idB) && !lvm.CanDropOn(a, a)
                            && !lvm.CanDropOn(a, now.First(e => e.Entry.Hour != a.Entry.Hour));
                        report.AppendLine($"    drag-drop (log): {(okDnd ? "ok" : "FAILED")}");
                        if (!okDnd) failures++;
                        // keyboard: a real Alt+Down key event to the grid moves the selected row down one place
                        var grid = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<DataGrid>().FirstOrDefault(g => g.Name == "Grid");
                        await Task.Delay(400); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        if (grid is not null && grid.SelectedItem is null) { grid.SelectedIndex = 0; await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background); }
                        var selK = grid?.SelectedItem as EntryRow;
                        var curK = lvm.Entries.ToList();
                        var iK = selK is null ? -1 : curK.FindIndex(e => e.Id == selK.Id);
                        if (selK is null || iK < 0 || iK + 1 >= curK.Count || curK[iK + 1].Entry.Hour != selK.Entry.Hour) report.AppendLine("    keyboard move: SKIPPED (no movable selection)");
                        else
                        {
                            var kev = new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Down, KeyModifiers = Avalonia.Input.KeyModifiers.Alt, Source = grid };
                            grid!.RaiseEvent(kev);
                            var idK = selK.Id;
                            for (var w = 0; w < 30; w++) { await Task.Delay(100); if (lvm.Entries.ToList().FindIndex(e => e.Id == idK) != iK) break; }
                            var okKey = kev.Handled && lvm.Entries.ToList().FindIndex(e => e.Id == idK) == iK + 1;
                            report.AppendLine($"    keyboard move (Alt+Down): {(okKey ? "ok" : "FAILED")} handled={kev.Handled} reorderError={lvm.ReorderError} from={iK} to={lvm.Entries.ToList().FindIndex(e => e.Id == idK)}");
                            if (!okKey) failures++;
                        }
                    }
                }
                foreach (var cgrid in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<DataGrid>().Where(g => g.IsVisible && g.Bounds.Height > 40).ToList())
                {
                    var res = await ClickStability(window, cgrid);
                    report.AppendLine($"    click stability [{name}/{cgrid.Name ?? "grid"}]: {(res.Worst < 0.5 ? "ok" : "FAILED")} rowShift={res.RowShift:0.0} contentShift={res.Content:0.0} headerShift={res.Header:0.0} gridScrollShift={res.Scroll:0.0} {res.Detail}");
                    if (res.Worst >= 0.5) failures++;
                }
                if (vm.Current is LogEditViewModel auditVm && page == "log")
                {
                    // rules audit badge (debounced, off the UI thread) and the Why explanation for a filled slot
                    for (var w = 0; w < 50 && auditVm.AuditSummary is null; w++) await Task.Delay(100);
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Save(window, Path.Combine(outDir, "log-audit.png"));
                    var okBadge = auditVm.HasAudit && auditVm.AuditText.Length > 0;   // the badge renders; a log scheduled under older rules may legitimately read "error"
                    var filledRow = auditVm.Entries.FirstOrDefault(e => e.ShowReplace);
                    var okWhy = false; string whyText = "";
                    if (filledRow is not null && auditVm.Log is not null)
                    {
                        try
                        {
                            var ex = state.Schedule.ExplainEntry(t, auditVm.Log.Log.Id, filledRow.Id);
                            okWhy = ex.Chosen is not null && ex.PoolSize > 0 && ex.Alternatives.All(a => a.WhyNot.Length > 0) && (ex.ChosenScore ?? 0) > 0;
                            whyText = ExplainDialog.Describe(ex).Replace("\n", " / ");
                            // open the real dialog, photograph it, close it
                            var shown = ExplainDialog.ShowAsync($"{filledRow.DisplayTime}  {filledRow.CatCode}  {filledRow.Title} — {filledRow.Artist}", ex);
                            var life = Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;
                            Window? dlgWin = null;
                            for (var w = 0; w < 30 && dlgWin is null; w++) { await Task.Delay(100); dlgWin = life?.Windows.FirstOrDefault(x => x != window && x.IsVisible); }
                            if (dlgWin is null) okWhy = false;
                            else { await Task.Delay(400); Save(dlgWin, Path.Combine(outDir, "log-why.png")); dlgWin.Close(); }
                            await shown;
                        }
                        catch (Exception ex2) { whyText = ex2.Message; okWhy = false; }
                    }
                    report.AppendLine($"    rules audit badge: {(okBadge ? "ok" : "FAILED")} level={auditVm.AuditSummary?.Level} text='{auditVm.AuditText}'; why: {(okWhy ? "ok" : "FAILED")} {whyText}");
                    if (!okBadge || !okWhy) failures++;
                }
                if (vm.Current is LogEditViewModel && page == "log")
                {
                    // live theme flip with a log open: it must stay open (same log), and row colours must follow the theme
                    var openId = ((LogEditViewModel)vm.Current).Log?.Log.Id;
                    ThemeService.Apply("dark");
                    await Task.Delay(300); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    vm.RefreshTheme();
                    for (var w = 0; w < 30 && !(vm.Current is LogEditViewModel l1 && l1.Log is not null); w++) await Task.Delay(100);
                    var l2 = vm.Current as LogEditViewModel;
                    var darkOk = l2?.Log?.Log.Id == openId && vm.Page == "log" && l2.Entries.Any(e => e.HasSong && e.TitleColor == "#ECE7DB");
                    Save(window, Path.Combine(outDir, "log-liveflip-dark.png"));
                    ThemeService.Apply(Environment.GetEnvironmentVariable("MD_SMOKE_THEME") is { Length: > 0 } startTheme ? startTheme : "light");
                    await Task.Delay(300); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    vm.RefreshTheme();
                    for (var w = 0; w < 30 && !(vm.Current is LogEditViewModel l3 && l3.Log is not null); w++) await Task.Delay(100);
                    var l4 = vm.Current as LogEditViewModel;
                    var lightOk = l4?.Log?.Log.Id == openId && l4.Entries.Any(e => e.HasSong && e.TitleColor == (Environment.GetEnvironmentVariable("MD_SMOKE_THEME") == "dark" ? "#ECE7DB" : "#1A1A18"));
                    report.AppendLine($"    live theme flip with a log open: dark={(darkOk ? "ok" : "FAILED")} back to light={(lightOk ? "ok" : "FAILED")}");
                    if (!darkOk || !lightOk) failures++;
                }
                if (vm.Current is CategoriesViewModel catvm)
                {
                    catvm.NewMusicCommand.Execute(null);
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background); await Task.Delay(300);
                    Save(window, Path.Combine(outDir, "categories-form.png"));
                    catvm.CancelCommand.Execute(null);
                }
                if (vm.Current is ArtistsViewModel avm)
                {
                    // protected-with: add several related acts to a card through the page, save, and check both cards and the table
                    var lib = state.Library;
                    var band = lib.CreateArtist(t, "Smoke Band"); var m1 = lib.CreateArtist(t, "Smoke Member One"); var m2 = lib.CreateArtist(t, "Smoke Member Two"); var m3 = lib.CreateArtist(t, "Smoke Member Three");
                    try
                    {
                        await avm.OnActivatedAsync(); await Task.Delay(300); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        avm.EditCommand.Execute(avm.Artists.First(r => r.Id == band.Id));
                        avm.LinkSearch = "Smoke Member";
                        var sug = avm.LinkSuggestions.Select(x => x.Id).ToList();
                        foreach (var a in avm.LinkSuggestions.ToList()) avm.AddLinkCommand.Execute(a);
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        Save(window, Path.Combine(outDir, "artists-links.png"));
                        await avm.SaveCommand.ExecuteAsync(null); await Task.Delay(300); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        var cards = lib.ListArtists(t).ToDictionary(a => a.Id);
                        var okAdd = sug.Count == 3 && cards[band.Id].LinkedArtistIds.Count == 3 && new[] { m1, m2, m3 }.All(m => cards[m.Id].LinkedArtistIds.Contains(band.Id));
                        var rowText = avm.Artists.FirstOrDefault(r => r.Id == band.Id)?.ProtectedText ?? "";
                        var okTable = rowText.Contains("Smoke Member One") && rowText.Contains("Smoke Member Three");
                        // remove one link through the page
                        avm.EditCommand.Execute(avm.Artists.First(r => r.Id == band.Id));
                        avm.RemoveLinkCommand.Execute(avm.LinkedArtists.First(x => x.Id == m2.Id));
                        await avm.SaveCommand.ExecuteAsync(null);
                        cards = lib.ListArtists(t).ToDictionary(a => a.Id);
                        var okRemove = cards[band.Id].LinkedArtistIds.Count == 2 && cards[m2.Id].LinkedArtistIds.Count == 0 && cards[m1.Id].LinkedArtistIds.Contains(band.Id);
                        // a "new" artist with the name of an existing one must not touch that artist's links
                        avm.NewCommand.Execute(null); avm.FormName = "smoke  BAND";
                        await avm.SaveCommand.ExecuteAsync(null);
                        var okDup = avm.Error is not null && lib.ListArtists(t).First(a => a.Id == band.Id).LinkedArtistIds.Count == 2;
                        avm.CancelCommand.Execute(null);
                        report.AppendLine($"    artist protection: duplicate-name-new-artist-keeps-links={(okDup ? "ok" : "FAILED")}");
                        if (!okDup) failures++;
                        report.AppendLine($"    artist protection: add-3={(okAdd ? "ok" : "FAILED")} table-shows-them={(okTable ? "ok" : "FAILED")} remove-one={(okRemove ? "ok" : "FAILED")}");
                        if (!okAdd || !okTable || !okRemove) failures++;
                    }
                    finally
                    {
                        try { lib.SetArtistLinks(t, band.Id, Array.Empty<string>()); foreach (var a in new[] { band, m1, m2, m3 }) lib.DeleteArtist(t, a.Id); } catch { }
                        await avm.OnActivatedAsync();
                    }
                }
                if (vm.Current is ImportViewModel ivm && Environment.GetEnvironmentVariable("MD_SMOKE_WAVS") is { Length: > 0 } wavs && Directory.Exists(wavs))
                {
                    await ivm.AddDropped(new[] { wavs });
                    await Task.Delay(300);
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    var nullCats = ivm.Rows.Count(r => r.Category is null);
                    report.AppendLine($"    import scanned {ivm.Rows.Count} files, selected {ivm.Rows.Count(r => r.Selected)}, rows with null category after render: {nullCats}");
                    if (nullCats > 0) failures++;
                    // a category created on the import screen exists afterwards and the selected rows are in it (not "??")
                    {
                        ivm.SelectAllCommand.Execute(true);
                        ivm.NewCatName = "Smoke Category"; ivm.NewCatCode = "smk"; ivm.NewCatColor = "#33aa55";
                        await ivm.CreateAndApplyCommand.ExecuteAsync(null);
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        var newCat = state.Library.ListCategories(t).FirstOrDefault(c => c.ShortCode == "SMK");
                        var rowsOk = newCat is not null && ivm.Rows.Count > 0 && ivm.Rows.All(r => r.Category?.Id == newCat.Id && r.Row.CategoryId == newCat.Id);
                        var firstRow = ivm.Rows.FirstOrDefault();
                        string? savedCat = null;
                        if (firstRow is not null && newCat is not null)
                        {
                            var title = firstRow.Row.Title;
                            await ivm.ImportRows(new List<ImportRow> { firstRow });
                            var savedSong = state.Library.ListSongs(t).FirstOrDefault(x => x.Title == title && x.CategoryId == newCat.Id);
                            savedCat = savedSong?.CategoryId;
                            if (savedSong is not null) state.Library.DeleteSong(t, savedSong.Id);
                        }
                        var importOk = newCat is not null && savedCat == newCat.Id;
                        report.AppendLine($"    new category from the import screen: created={(newCat is not null ? "ok" : "FAILED")} applied-to-rows={(rowsOk ? "ok" : "FAILED")} imported-song-in-it={(importOk ? "ok" : "FAILED")}");
                        if (!rowsOk || !importOk) failures++;
                        if (newCat is not null) { try { state.Library.DeleteCategory(t, newCat.Id); } catch { } }
                        ivm.ClearCommand.Execute(null);
                        await ivm.OnActivatedAsync(); await Task.Delay(300);
                        await ivm.AddDropped(new[] { wavs }); await Task.Delay(300);
                    }
                    // MP3: ID3 tags land in the row; import it; the saved song has them; it plays and has a waveform
                    var mp3Row = ivm.Rows.FirstOrDefault(r => r.Row.FileName.Equals("tagged.mp3", StringComparison.OrdinalIgnoreCase));
                    if (mp3Row is null) { report.AppendLine("    mp3: FAILED (tagged.mp3 not scanned)"); failures++; }
                    else
                    {
                        var rw = mp3Row.Row;
                        var tagsOk = rw.Title == "Fixture Song" && rw.ArtistName == "Fixture Artist" && rw.Album == "Fixture Album" && rw.Genre == "Classic Rock" && rw.ReleaseYear == 1985 && rw.Bpm == 128 && rw.DurationMs is > 2900 and < 3200;
                        var mcat = ivm.CategoryChoices.FirstOrDefault(c => c.Id is not null); if (mcat is not null) mp3Row.Category = mcat;
                        var mpath = rw.FilePath;
                        await ivm.ImportRows(new List<ImportRow> { mp3Row });
                        var ms = state.Library.ListSongs(t).FirstOrDefault(x => x.Title == "Fixture Song" && x.FilePath == mpath);
                        var savedOk = ms is not null && ms.Album == "Fixture Album" && ms.Genre == "Classic Rock" && ms.ReleaseYear == 1985 && ms.Bpm == 128 && ms.DurationMs is > 2900 and < 3200 && ms.Artist?.Name == "Fixture Artist";
                        var played = AudioPlayer.Instance.Play(mpath, ms?.Id ?? "mp3", "Fixture Song");
                        await Task.Delay(900);
                        var playOk = played && AudioPlayer.Instance.IsPlaying && AudioPlayer.Instance.PositionSeconds > 0.3 && AudioPlayer.Instance.DurationSeconds is > 2.8 and < 3.3;
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        Save(window, Path.Combine(outDir, "playerbar.png"));
                        AudioPlayer.Instance.Stop();
                        var peaks = await Controls.WaveformPeaks.LoadAsync(mpath);
                        var waveOk = peaks.Max.Length > 0 && peaks.Max.Max() > 0.05f;
                        report.AppendLine($"    mp3: tags={(tagsOk ? "ok" : "FAILED")} saved={(savedOk ? "ok" : "FAILED")} play={(playOk ? "ok" : "FAILED")} (pos={AudioPlayer.Instance.PositionSeconds:0.0}, err={AudioPlayer.Instance.Error}) waveform={(waveOk ? "ok" : "FAILED")}");
                        if (!tagsOk || !savedOk || !playOk || !waveOk) failures++;
                        if (ms is not null) state.Library.DeleteSong(t, ms.Id);
                        await ivm.AddDropped(new[] { wavs });   // restore the rows
                        await Task.Delay(300);
                    }
                    var startRows = ivm.Rows.Count;
                    // choose a category on the first row, import the first two, check the rows leave and the category sticks
                    var cat = ivm.CategoryChoices.FirstOrDefault(c => c.Id is not null);
                    var first = ivm.Rows[0]; var second = ivm.Rows.Count > 1 ? ivm.Rows[1] : null;
                    if (cat is not null) first.Category = cat;
                    var toImport = new List<ImportRow> { first }; if (second is not null) toImport.Add(second);
                    var titles = toImport.Select(r => r.Row.Title).ToList();
                    await ivm.ImportRows(toImport);
                    var left = ivm.Rows.Count;
                    var okCount = ivm.Results.Count(r => r.Ok);
                    var saved = state.Library.ListSongs(t).Where(s => titles.Contains(s.Title)).ToList();
                    var catOk = cat is null || !ivm.Results[0].Ok || saved.Any(s => s.CategoryId == cat.Id && s.Title == titles[0]);
                    report.AppendLine($"    import run: results={ivm.Results.Count} ok={okCount} rowsLeft={left} savedSongs={saved.Count} categoryApplied={catOk}");
                    foreach (var res in ivm.Results) report.AppendLine($"      {res.File}: {res.Status}");
                    // imported rows leave the list, rejected rows stay (with their reason shown)
                    if (okCount == 0 || left != startRows - okCount || !catOk || ivm.Rows.Any(r => r.ImportError is null && toImport.Contains(r))) failures++;
                    foreach (var s in saved) state.Library.DeleteSong(t, s.Id);
                    Save(window, Path.Combine(outDir, "import-after.png"));
                    await ivm.AddDropped(new[] { wavs });   // rows back for the page screenshot
                    await Task.Delay(300);
                }
                if (vm.Current is WeekGridViewModel gvm && gvm.Active is not null && gvm.Clocks.Count > 0)
                {
                    // paint one cell, save, reload from the database, then restore it
                    var gid = gvm.Active.Id; var original = gvm.Slots[5];
                    var brush = gvm.Brushes.First(b => b.Clock is not null);
                    gvm.SelectBrushCommand.Execute(brush);
                    gvm.PaintRange(0, 0, 5, 5);
                    await gvm.SaveCommand.ExecuteAsync(null);
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);   // let the posted UI updates run
                    var stored = state.Clocks.ListGrids(t).First(g => g.Id == gid).Slots[5];
                    var ok = stored == brush.Clock!.Id && !gvm.Dirty && gvm.Slots[5] == brush.Clock.Id;
                    report.AppendLine($"    grid paint+save: {(ok ? "ok" : "FAILED")} stored={stored} dirty={gvm.Dirty}");
                    if (!ok) failures++;
                    gvm.PaintRange(0, 0, 5, 5); gvm.Slots[5] = original; await gvm.SaveCommand.ExecuteAsync(null);
                }
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Save(window, Path.Combine(outDir, $"{name}.png"));
                if (vm.Current is LibraryViewModel && name == "library")
                {
                    // first play must not change the layout: the grid keeps its position and size, nothing jumps
                    var lg = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<DataGrid>().FirstOrDefault(g => g.IsVisible && g.Bounds.Height > 40);
                    var firstSong = state.Library.ListSongs(t).Select(x => Core.Scanner.AudioPaths.ResolveAudioFile(x.FilePath, state.Settings.MusicFolder)).FirstOrDefault(pth => pth is not null);
                    var anyWav = Environment.GetEnvironmentVariable("MD_SMOKE_WAVS") is { Length: > 0 } wd && Directory.Exists(wd) ? Directory.EnumerateFiles(wd, "*.wav").FirstOrDefault() : null;
                    var playFile = firstSong ?? anyWav;
                    if (lg is not null && playFile is not null)
                    {
                        AudioPlayer.Instance.Stop(); await Task.Delay(200); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        Rect GridRect() => new Rect(lg.TranslatePoint(new Point(0, 0), window) ?? default, lg.Bounds.Size);
                        var r0 = GridRect(); var bar0 = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<PlayerBar>().First().Bounds.Height;
                        AudioPlayer.Instance.Play(playFile, "layout-probe", "Layout probe");
                        await Task.Delay(500); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        var r1 = GridRect(); var bar1 = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<PlayerBar>().First().Bounds.Height;
                        var okLayout = Math.Abs(r0.Y - r1.Y) < 0.5 && Math.Abs(r0.Height - r1.Height) < 0.5 && Math.Abs(r0.Width - r1.Width) < 0.5 && Math.Abs(bar0 - bar1) < 0.5 && bar1 > 40;
                        report.AppendLine($"    first play does not shift the page: {(okLayout ? "ok" : "FAILED")} grid {r0.Y:0},{r0.Height:0} -> {r1.Y:0},{r1.Height:0}; player bar {bar0:0} -> {bar1:0}");
                        if (!okLayout) failures++;
                        AudioPlayer.Instance.Stop();
                    }
                    else report.AppendLine("    first play does not shift the page: SKIPPED (no grid or audio file)");
                }
                if (vm.Current is LibraryViewModel) AudioPlayer.Instance.Stop();
                var err = (vm.Current as ViewModelBase)?.Error;
                var newLines = sink.Lines.Skip(before).Where(l => !(name == "clocks" && l.Contains("PlatformImpl is null, couldn't handle input"))).ToList();   // logged for the synthetic Ctrl+V of the clock check only
                report.AppendLine($"{name}: ok{(err is null ? "" : $" (page error: {err})")} bindingWarnings={newLines.Count}");
                foreach (var l in newLines.Distinct().Take(30)) report.AppendLine("    " + l);
                if (newLines.Count > 0 || (err is not null && !err.Contains(".secret_key"))) failures++;
            }
            catch (Exception e) { failures++; report.AppendLine($"{name}: EXCEPTION {e.GetType().Name}: {e.Message}\n{e.StackTrace}"); }
        }
        // the nav bar must not move when another page becomes the active one
        try
        {
            Rect[] NavPos() => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Button>().Where(b => b.Classes.Contains("side") && b.IsVisible)
                .Select(b => new Rect(b.TranslatePoint(new Point(0, 0), window) ?? default, b.Bounds.Size)).ToArray();
            await vm.Navigate("schedule"); await Task.Delay(300); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var n0 = NavPos(); var worstNav = 0.0;
            foreach (var pg in new[] { "clocks", "library", "log", "grid", "settings", "schedule" })
            {
                await vm.Navigate(pg); await Task.Delay(250); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var n1 = NavPos();
                if (n1.Length != n0.Length) { worstNav = 999; break; }
                for (var q = 0; q < n0.Length; q++) worstNav = Math.Max(worstNav, Math.Max(Math.Max(Math.Abs(n0[q].X - n1[q].X), Math.Abs(n0[q].Y - n1[q].Y)), Math.Max(Math.Abs(n0[q].Width - n1[q].Width), Math.Abs(n0[q].Height - n1[q].Height))));
            }
            report.AppendLine($"nav bar stays put across pages: {(worstNav < 0.5 ? "ok" : "FAILED")} worstShift={worstNav:0.0} buttons={n0.Length}");
            if (worstNav >= 0.5) failures++;
        }
        catch (Exception e) { failures++; report.AppendLine("nav check EXCEPTION " + e.Message); }
        // Edit Fields window: a value every selected song shares is already filled in
        try
        {
            var allSongs = state.Library.ListSongs(t);
            var grp = allSongs.Where(x => x.ArtistId.Length > 0).GroupBy(x => x.ArtistId).OrderByDescending(g => g.Count()).FirstOrDefault();
            if (grp is not null && grp.Count() >= 2)
            {
                var picked = grp.Take(5).ToList();
                var mixed = new List<MusicDirector.Core.Models.Song> { picked[0], allSongs.First(x => x.ArtistId != picked[0].ArtistId) };
                var cats = state.Library.ListCategories(t);
                var names = state.Library.ListArtists(t).ToDictionary(a => a.Id, a => a.Name);
                var bw = new BulkEditWindow(picked.Count, cats, names.Values, picked, names);
                bw.Show();
                await Task.Delay(500);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Save(bw, Path.Combine(outDir, "bulkedit.png"));
                var box = bw.GetVisualDescendants().OfType<AutoCompleteBox>().First();
                var shown = box.Text ?? "";
                var expect = picked[0].Artist?.Name ?? "";
                bw.Close();
                var bw2 = new BulkEditWindow(mixed.Count, cats, names.Values, mixed, names);
                bw2.Show(); await Task.Delay(300);
                var mixedText = bw2.GetVisualDescendants().OfType<AutoCompleteBox>().First().Text ?? "";
                bw2.Close();
                var okBulk = shown == expect && expect.Length > 0 && mixedText.Length == 0;
                if (!okBulk) failures++;
                report.AppendLine($"bulkedit prefill: {(okBulk ? "ok" : "FAIL")} shared='{shown}' expected='{expect}' mixed='{mixedText}'");
            }
        }
        catch (Exception e) { failures++; report.AppendLine("bulkedit prefill EXCEPTION " + e.Message); }
        // song editor window
        try
        {
            var song = state.Library.ListSongs(t).FirstOrDefault();
            if (song is not null)
            {
                var before = sink.Lines.Count;
                var navSongs = state.Library.ListSongs(t).Take(3).ToList();
                var navIds = navSongs.Select(x => x.Id).ToList();
                var sw = new SongEditWindow(new SongEditViewModel(vm, song.Id, navIds));
                sw.Show();
                await Task.Delay(600);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Save(sw, Path.Combine(outDir, "songedit.png"));
                // Back / Next: edit a field, press Next: it is saved and the next song is shown in the same window; Back returns
                if (navIds.Count >= 3)
                {
                    var vm1 = (SongEditViewModel)sw.DataContext!;
                    var marker = "smoke-nav-" + Guid.NewGuid().ToString("N")[..8];
                    var origNotes = vm1.Notes; vm1.Notes = marker;
                    var okFirst = !vm1.CanBack && vm1.CanNext && vm1.NavLabel == "1 of 3";
                    await vm1.NextCommand.ExecuteAsync(null);
                    for (var w = 0; w < 30 && ReferenceEquals(sw.DataContext, vm1); w++) await Task.Delay(100);
                    await Task.Delay(500); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    var vm2 = sw.DataContext as SongEditViewModel;
                    var savedNotes = state.Library.GetSong(t, navIds[0])?.Notes;
                    var okNext = vm2 is not null && !ReferenceEquals(vm2, vm1) && vm2.NavLabel == "2 of 3" && vm2.Title == navSongs[1].Title && savedNotes == marker && vm2.CanBack && vm2.CanNext;
                    Save(sw, Path.Combine(outDir, "songedit-next.png"));
                    // an invalid field blocks the move and shows the problem
                    var badDur = vm2!.DurationText; vm2.DurationText = "banana";
                    await vm2.NextCommand.ExecuteAsync(null); await Task.Delay(200);
                    var okBlock = ReferenceEquals(sw.DataContext, vm2) && vm2.Error is not null;
                    vm2.DurationText = badDur; vm2.Error = null;
                    await vm2.BackCommand.ExecuteAsync(null);
                    for (var w = 0; w < 30 && ReferenceEquals(sw.DataContext, vm2); w++) await Task.Delay(100);
                    await Task.Delay(500);
                    var vm3 = sw.DataContext as SongEditViewModel;
                    var okBack = vm3 is not null && vm3.NavLabel == "1 of 3" && vm3.Title == navSongs[0].Title && vm3.Notes == marker;
                    report.AppendLine($"    back/next: first={(okFirst ? "ok" : "FAILED")} next-saves-and-moves={(okNext ? "ok" : "FAILED")} invalid-blocks={(okBlock ? "ok" : "FAILED")} back={(okBack ? "ok" : "FAILED")}");
                    if (!okFirst || !okNext || !okBlock || !okBack) failures++;
                    // put the song back as it was
                    if (vm3 is not null) { vm3.Notes = origNotes; await vm3.SaveAsync(); }
                    // unchanged song: moving does not rewrite it
                    var vmA = (SongEditViewModel)sw.DataContext!;
                    var stampBefore = state.Library.GetSong(t, navIds[0])?.UpdatedAt;
                    await Task.Delay(1100);
                    await vmA.NextCommand.ExecuteAsync(null);
                    for (var w = 0; w < 30 && ReferenceEquals(sw.DataContext, vmA); w++) await Task.Delay(100);
                    await Task.Delay(400);
                    var stampAfter = state.Library.GetSong(t, navIds[0])?.UpdatedAt;
                    var okClean = stampBefore == stampAfter && sw.DataContext is SongEditViewModel { NavLabel: "2 of 3" };
                    // a typed intro time that was never confirmed with Enter is applied to ITS song when moving by keyboard
                    var ed = sw.FindControl<WaveformEditor>("WaveEdit"); var box = ed?.FindControl<TextBox>("IntroBox");
                    var vmB = (SongEditViewModel)sw.DataContext!; var introB0 = state.Library.GetSong(t, navIds[1])?.IntroDurationMs; var introC0 = state.Library.GetSong(t, navIds[2])?.IntroDurationMs;
                    var okTyped = false;
                    if (box is not null)
                    {
                        box.Text = (introB0 == 90000) ? "1:20" : "1:30"; var typedMs = introB0 == 90000 ? 80000 : 90000;
                        box.Text = (introB0 == 90000) ? "1:20" : "1:30";
                        var kev2 = new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Right, KeyModifiers = Avalonia.Input.KeyModifiers.Alt, Source = sw };
                        sw.RaiseEvent(kev2);
                        for (var w = 0; w < 30 && ReferenceEquals(sw.DataContext, vmB); w++) await Task.Delay(100);
                        await Task.Delay(500); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        var savedB = state.Library.GetSong(t, navIds[1])?.IntroDurationMs; var savedC = state.Library.GetSong(t, navIds[2])?.IntroDurationMs;
                        var vmC = sw.DataContext as SongEditViewModel;
                        var boxNow = sw.FindControl<WaveformEditor>("WaveEdit")?.FindControl<TextBox>("IntroBox")?.Text ?? "";
                        okTyped = savedB == typedMs && savedC == introC0 && vmC is { NavLabel: "3 of 3" } && vmC.IntroMsValue == introC0 && (introC0 is null ? boxNow == "" : boxNow.Length > 0);
                        report.AppendLine($"      typed-intro detail: typedMs={typedMs} savedB={savedB} (was {introB0}) savedC={savedC} (was {introC0}) vmC.label={vmC?.NavLabel} vmC.intro={vmC?.IntroMsValue} boxNow='{boxNow}' errB={vmB.Error} saving={vmB.Saving} unsaved={vmB.HasUnsavedChanges} sameVm={ReferenceEquals(sw.DataContext, vmB)} path={vmB.ResolvedPath ?? "-"}");
                        // restore song 2's intro
                        var restore = state.Library.GetSong(t, navIds[1]); if (restore is not null) { var orig = state.Library.GetSong(t, navIds[1])!; restore.IntroDurationMs = introB0; try { state.Library.UpdateSong(t, restore, orig); } catch { } }
                    }
                    report.AppendLine($"    back/next: unchanged-song-not-rewritten={(okClean ? "ok" : "FAILED")} typed-intro-applied-to-its-own-song={(okTyped ? "ok" : "FAILED")}");
                    if (!okClean || !okTyped) failures++;
                }
                sw.Close();
                var newLines = sink.Lines.Skip(before).ToList();
                report.AppendLine($"songedit: ok bindingWarnings={newLines.Count}");
                foreach (var l in newLines.Distinct().Take(30)) report.AppendLine("    " + l);
                if (newLines.Count > 0) failures++;
            }
        }
        catch (Exception e) { failures++; report.AppendLine($"songedit: EXCEPTION {e.Message}\n{e.StackTrace}"); }
        // waveform editor on a fixture file
        try
        {
            var wavDir = Environment.GetEnvironmentVariable("MD_SMOKE_WAVS");
            var wav = wavDir is { Length: > 0 } && Directory.Exists(wavDir) ? Directory.EnumerateFiles(wavDir, "*.wav").FirstOrDefault() : null;
            if (wav is not null)
            {
                var before = sink.Lines.Count;
                var editor = new WaveformEditor { FilePath = wav, IntroMs = 1200, EomMs = 2500, Margin = new Thickness(16) };
                var ww = new Window { Width = 760, Height = 300, Content = editor };
                ww.Bind(Window.BackgroundProperty, ww.GetResourceObservable("MdBackground"));
                ww.Show();
                await Task.Delay(1200);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Save(ww, Path.Combine(outDir, "waveform.png"));
                var peaksOk = editor.FindControl<Controls.WaveformControl>("Wave")?.Peaks is { } pk && pk.Max.Length > 0;
                ww.Close();
                var newLines = sink.Lines.Skip(before).ToList();
                report.AppendLine($"waveform: peaks={peaksOk} bindingWarnings={newLines.Count}");
                if (!peaksOk || newLines.Count > 0) failures++;
            }
        }
        catch (Exception e) { failures++; report.AppendLine($"waveform: EXCEPTION {e.Message}\n{e.StackTrace}"); }
        // recycle-bin helper used by the Import page's "also delete the file" option
        try
        {
            var probe = Path.Combine(outDir, "recycle-probe.wav");
            File.WriteAllBytes(probe, new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0 });
            var fails = RecycleBin.Delete(new[] { probe, Path.Combine(outDir, "does-not-exist.wav") });
            var gone = !File.Exists(probe);
            report.AppendLine($"recycle: probe removed={gone} failures={fails.Count} ({string.Join("; ", fails)})");
            if (!gone || fails.Count != 1) failures++;
        }
        catch (Exception e) { failures++; report.AppendLine($"recycle: EXCEPTION {e.Message}"); }
        // end to end: generate one far-future day with the engine, then remove it again
        try
        {
            var day = new DateOnly(2031, 3, 5);
            var existing = state.Schedule.ListLogs(t).FirstOrDefault(l => l.ScheduleDate == day);
            if (existing is not null) state.Schedule.DeleteLog(t, existing.Id);
            var genWatch = System.Diagnostics.Stopwatch.StartNew();
            var results = await state.Schedule.GenerateAsync(t, new Core.Services.ScheduleService.GenerateRequest { ScheduleDate = day, ClockId = "" }, null, null, CancellationToken.None);
            genWatch.Stop();
            var r = results.Single();
            var view = r.LogId is null ? null : state.Schedule.GetLog(t, r.LogId);
            var music = view?.Entries.Count(e => e.IsMusic) ?? 0;
            var filled = view?.Entries.Count(e => e.IsMusic && e.Entry.SongId is not null) ?? 0;
            var unsched = r.LogId is null ? new() : state.Schedule.Unscheduled(t, r.LogId);
            report.AppendLine($"generate: seconds={genWatch.Elapsed.TotalSeconds:F1} status={r.Status} songs={r.Songs.Count} musicSlots={music} filled={filled} unscheduled={unsched.Count} exports={string.Join(",", r.Exports.Select(x => $"{x.Format}:{(x.Ok ? "ok" : x.Error)}"))} {r.Error}");
            // a freshly generated day must satisfy the audit: no hard break by the scheduler, no disagreement between its checker and the independent one
            var au = r.Audit;
            var okAudit = au is not null && au.Hard == 0 && au.Disagreements == 0;
            report.AppendLine($"generate audit: {(okAudit ? "ok" : "FAILED")} level={au?.Level} hard={au?.Hard} disagreements={au?.Disagreements} headline='{au?.Headline}'");
            if (!okAudit) failures++;
            if (r.Status != "created" || filled == 0) failures++;
            report.AppendLine($"generate audit: level={r.Audit?.Level} headline='{r.Audit?.Headline}'");
            if (r.Audit is null || r.Audit.Level == "error") failures++;   // the engine must never break a hard rule, and its two checkers must agree
            if (view is not null)
            {
                var csv = new StringBuilder("hour,position,type,category_id,song_id,score,violations\n");
                foreach (var e in view.Entries.OrderBy(e => e.Entry.Position))
                    csv.AppendLine($"{e.Entry.Hour},{e.Entry.Position},{e.PositionType},{e.Entry.CategoryId},{e.Entry.SongId},{e.Entry.RotationScore},{string.Join("|", e.Entry.RuleViolations.OfType<System.Text.Json.Nodes.JsonObject>().Select(v => v["rule"]?.GetValue<string>()).OrderBy(x => x))}");
                File.WriteAllText(Path.Combine(outDir, "generated.csv"), csv.ToString());
            }
            if (r.LogId is not null && Environment.GetEnvironmentVariable("MD_SMOKE_KEEP_LOG") != "1") state.Schedule.DeleteLog(t, r.LogId);
        }
        catch (Exception e) { failures++; report.AppendLine($"generate: EXCEPTION {e.Message}\n{e.StackTrace}"); }
        // switching station through the view model (what the Change station menu does), on a page with data, and back
        try
        {
            var firstId = state.Tenant!.StationId;
            var g = state.Stations.CreateGroup("Smoke Group", "SMG"); var s2 = state.Stations.CreateStation("Smoke Two", "SM2", g.Id);
            vm.RefreshStations();
            await vm.Navigate("schedule"); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background); await Task.Delay(300);
            vm.SelectedStation = vm.Stations.First(x => x.Id == s2.Id);
            await Task.Delay(600); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var onTwo = state.Tenant?.StationId == s2.Id && vm.Current is not null;
            Save(window, Path.Combine(outDir, "station-two.png"));
            vm.SelectedStation = vm.Stations.First(x => x.Id == firstId);
            await Task.Delay(600); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var back = state.Tenant?.StationId == firstId && vm.Current is not null;
            report.AppendLine($"station switch: {(onTwo && back ? "ok" : "FAILED")} onTwo={onTwo} back={back} header={vm.SelectedStation?.Label}");
            if (!(onTwo && back)) failures++;
        }
        catch (Exception e) { failures++; report.AppendLine($"station switch: EXCEPTION {e.Message} {e.StackTrace}"); }
        report.AppendLine(failures == 0 ? "RESULT: PASS" : $"RESULT: FAIL ({failures})");
        File.WriteAllText(Path.Combine(outDir, "report.txt"), report.ToString());
        state.Dispose();
        Environment.Exit(failures == 0 ? 0 : 1);
    }

    /// <summary>`--find-paths DBPATH ROOT OUTFILE`: run the library's "Find missing paths" repair (songs
    /// whose file is missing are matched by file name under ROOT) and write the counts.</summary>
    public static void FindPaths(string dbPath, string root, string outFile)
    {
        var state = AppState.LoadFrom(dbPath);
        var t = state.Tenant!;
        string text;
        try
        {
            var r = state.Library.FindPaths(t, root, state.Settings.MusicFolder);
            text = $"Scanned {r.Scanned} files — matched {r.Found}, updated {r.Updated} songs. Ambiguous (same name in several folders): {r.Ambiguous}. Conflicts (file already used by another song): {r.Conflicts}.";
        }
        catch (Exception e) { text = "FAILED: " + e.Message; }
        File.WriteAllText(outFile, text);
        state.Dispose();
        Environment.Exit(0);
    }

    /// <summary>`--update-check OUTFILE`: read the manifest at MD_UPDATE_URL (required, so a test never
    /// pulls the real installer by accident), and if it names a newer version download and verify it
    /// into the temp folder without starting it. Exit 0 on a clean result, 3 on an error.</summary>
    public static void UpdateCheck(string outFile)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MD_UPDATE_URL")))
        { File.WriteAllText(outFile, "refused: set MD_UPDATE_URL to a test manifest\n"); Environment.Exit(2); }
        var sb = new StringBuilder();
        var code = 0;
        try
        {
            var (u, msg) = Task.Run(() => UpdateService.CheckAsync()).GetAwaiter().GetResult();
            sb.AppendLine($"current={UpdateService.Current.ToString(3)}");
            sb.AppendLine($"message={msg}");
            if (u is not null)
            {
                sb.AppendLine($"update={u.VersionText} url={u.Url} size={u.Size} sha256={u.Sha256}");
                var path = Task.Run(() => UpdateService.DownloadAsync(u, null)).GetAwaiter().GetResult();
                sb.AppendLine($"downloaded={path} bytes={new FileInfo(path).Length} verified=yes");
            }
        }
        catch (Exception e) { sb.AppendLine("ERROR " + e.Message); code = 3; }
        File.WriteAllText(outFile, sb.ToString());
        Environment.Exit(code);
    }

    /// <summary>`--license-check OUTFILE [INSTALLID]`: one check-in against the licensing server
    /// (MD_LICENSE_URL to point at a local one) with a throwaway install id unless one is given.
    /// Writes the status and message; exit 0 on an answer, 3 if the server could not be reached.</summary>
    public static void LicenseCheck(string outFile, string? installId)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MD_LICENSE_URL")))
        { File.WriteAllText(outFile, "refused: set MD_LICENSE_URL to a test server; this mode must not register throwaway installs on production\n"); Environment.Exit(2); }
        installId ??= Guid.NewGuid().ToString("N");
        var r = Task.Run(() => LicenseClient.CheckInAsync(installId, "Smoke Station")).GetAwaiter().GetResult();   // off the UI thread: no sync-context deadlock
        File.WriteAllText(outFile, $"server={LicenseClient.BaseUrl}\ninstallId={installId}\nmachineId={LicenseClient.MachineId()}\nversion={LicenseClient.AppVersion()}\nstatus={r.Status}\nmessage={r.Message}\n");
        Environment.Exit(r.Status == LicenseStatus.Unreachable ? 3 : 0);
    }

    /// <summary>`--cloud-backup-check OUTFILE DBPATH [INSTALLID]`: the whole cloud backup round trip against a TEST licensing server
    /// (MD_LICENSE_URL): check in, take the feature flag and the one-time token from the reply, back up a copy of DBPATH, list it, download it,
    /// verify it, stage and apply it as a restore on a scratch copy. The install must already be authorized with Cloud backup switched on
    /// on that server. Exit 0 when every step held.</summary>
    public static void CloudBackupCheck(string outFile, string dbPath, string? installId)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MD_LICENSE_URL")))
        { File.WriteAllText(outFile, "refused: set MD_LICENSE_URL to a test server" + Environment.NewLine); Environment.Exit(2); }
        var sb = new StringBuilder(); int fails = 0;
        void Check(string name, bool ok, string detail = "") { sb.AppendLine($"{(ok ? "ok   " : "FAIL ")} {name}{(ok || detail.Length == 0 ? "" : " — " + detail)}"); if (!ok) fails++; }
        try
        {
            installId ??= Guid.NewGuid().ToString("N");
            var secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();   // this probe install's own backup secret
            var r = Task.Run(() => LicenseClient.CheckInAsync(installId, "Probe Station", default, secret)).GetAwaiter().GetResult();
            Check("check-in answered authorized", r.Status == LicenseStatus.Authorized, r.Status + " " + r.Message);
            Check("reply says cloud backup is on", r.CloudBackup);
            Check("the server holds this install's secret (state ok, nothing secret came back)", r.BackupState == "ok", r.BackupState ?? "null");
            Check("reply names the size limit", r.BackupMaxBytes is > 0);
            var work = Path.Combine(Path.GetTempPath(), "md-cloudcheck-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(work);
            var client = new Core.CloudBackup.CloudBackupClient(Core.CloudBackup.CloudBackupClient.CreateHttpClient(TimeSpan.FromMinutes(5)), LicenseClient.BaseUrl, LicenseClient.Product, installId, secret);
            var src = AppState.LoadFrom(dbPath);
            var zip = Core.CloudBackup.BackupPackage.CreateZip(dbPath, work, LicenseClient.AppVersion(), src.Stations.ListStations().Select(s => s.Station.Name));
            Check("zip made from the database", File.Exists(zip), $"{new FileInfo(zip).Length / 1024} KB");
            var up = Task.Run(() => client.UploadAsync(zip, "probe " + LicenseClient.AppVersion())).GetAwaiter().GetResult();
            Check("uploaded and the server stored the same bytes", up.Id > 0 && up.SizeBytes == new FileInfo(zip).Length);
            var (list, keep) = Task.Run(() => client.ListAsync()).GetAwaiter().GetResult();
            Check("listed, newest first", list.Count > 0 && list[0].Id == up.Id, $"{list.Count} backups, keep {keep}");
            var back = Path.Combine(work, "down.zip");
            Task.Run(() => client.DownloadAsync(up, back)).GetAwaiter().GetResult();
            Check("downloaded and the checksum matched", File.Exists(back));
            var db2 = Path.Combine(work, "restored.db");
            Core.CloudBackup.BackupPackage.ExtractDatabase(back, db2);
            var live = Path.Combine(work, "live", "musicdirector.db"); Directory.CreateDirectory(Path.GetDirectoryName(live)!);
            File.WriteAllBytes(live, new byte[8192]);   // a stand-in for the database in use
            Core.CloudBackup.PendingRestore.Stage(live, db2);
            var msg = Core.CloudBackup.PendingRestore.TryApply(live);
            Check("staged restore swapped in, the replaced file kept", msg is not null && msg.Contains("now in use") && Directory.GetFiles(Path.GetDirectoryName(live)!, "*.before-restore-*").Length == 1, msg ?? "null");
            var restored = AppState.LoadFrom(live);
            var songsBefore = src.Library.ListSongs(src.Tenant!).Count; var songsAfter = restored.Library.ListSongs(restored.Tenant!).Count;
            Check("the restored database opens with the same songs", songsBefore == songsAfter && songsAfter > 0, $"{songsBefore} vs {songsAfter}");
            Task.Run(() => client.DeleteAsync(up.Id)).GetAwaiter().GetResult();

            // rules-audit reports: upload a real audit of the newest log, list it, read it back byte for byte, refuse a wrong token, delete it
            var auditLog = src.Schedule.ListLogs(src.Tenant!).FirstOrDefault();
            if (auditLog is null) sb.AppendLine("skip  audit report (this database has no log to audit)");
            else
            {
                var rep = src.Schedule.AuditLog(src.Tenant!, auditLog.Id);
                var text = Core.Scheduler.Audit.Render(rep); var sm = Core.Scheduler.Audit.Summarize(rep);
                var ai = Task.Run(() => client.UploadAuditReportAsync(text, rep.Station, rep.Date, sm.Level, sm.Headline)).GetAwaiter().GetResult();
                Check("audit report uploaded", ai.Id > 0 && ai.SizeBytes == System.Text.Encoding.UTF8.GetByteCount(text), $"{ai.SizeBytes} bytes, {ai.Level}: {ai.Headline}");
                var reports = Task.Run(() => client.ListAuditReportsAsync()).GetAwaiter().GetResult();
                Check("audit report listed, newest first, with its day and level", reports.Count > 0 && reports[0].Id == ai.Id && reports[0].Date == rep.Date.ToString("yyyy-MM-dd") && reports[0].Level == sm.Level);
                var got = Task.Run(() => client.GetAuditReportAsync(ai.Id)).GetAwaiter().GetResult();
                Check("audit report read back identical", got == text);
                var bad = new Core.CloudBackup.CloudBackupClient(Core.CloudBackup.CloudBackupClient.CreateHttpClient(TimeSpan.FromSeconds(30)), LicenseClient.BaseUrl, LicenseClient.Product, installId, new string('f', 64));
                var denied = false; try { Task.Run(() => bad.UploadAuditReportAsync(text, rep.Station, rep.Date, sm.Level, sm.Headline)).GetAwaiter().GetResult(); } catch (Core.CloudBackup.CloudBackupException ex) { denied = ex.StatusCode == 401; }
                Check("a wrong token is refused (401)", denied);
                Task.Run(() => client.DeleteAuditReportAsync(ai.Id)).GetAwaiter().GetResult();
                Check("audit report deleted", Task.Run(() => client.ListAuditReportsAsync()).GetAwaiter().GetResult().All(x => x.Id != ai.Id));
            }
            try { Directory.Delete(work, true); } catch { }
        }
        catch (Exception e) { Check("no exception", false, e.GetType().Name + ": " + e.Message); }
        sb.AppendLine(fails == 0 ? "ALL PASSED" : $"{fails} FAILED");
        File.WriteAllText(outFile, sb.ToString());
        Environment.Exit(fails == 0 ? 0 : 1);
    }

    /// <summary>`--probe-audio DBPATH OUTFILE`: try to open every song file in the latest log the way
    /// the player and the waveform do, and list the ones that fail. Diagnostic only.</summary>
    public static void ProbeAudio(string dbPath, string outFile)
    {
        var state = AppState.LoadFrom(dbPath);
        var t = state.Tenant!;
        var log = state.Schedule.ListLogs(t).FirstOrDefault();
        var sb = new StringBuilder();
        if (log is null) { sb.AppendLine("no logs"); }
        else
        {
            var view = state.Schedule.GetLog(t, log.Id);
            var folder = state.Settings.MusicFolder;
            int ok = 0, bad = 0;
            foreach (var e in view.Entries.Where(e => e.Entry.Song is not null))
            {
                var song = e.Entry.Song!;
                var path = Core.Scanner.AudioPaths.ResolveAudioFile(song.FilePath, folder);
                if (path is null) { bad++; sb.AppendLine($"MISSING  {song.Title} | {song.FilePath}"); continue; }
                string? playerErr = null, waveErr = null; double playerSec = 0, waveSec = 0;
                try { using var r = new NAudio.Wave.AudioFileReader(path); playerSec = r.TotalTime.TotalSeconds; } catch (Exception ex) { playerErr = ex.GetType().Name + ": " + ex.Message; }
                try { using var r = Core.Scanner.AudioDecoder.OpenReader(path); waveSec = r.TotalTime.TotalSeconds; } catch (Exception ex) { waveErr = ex.GetType().Name + ": " + ex.Message; }
                var dbSec = song.DurationMs / 1000.0;
                bool lenOdd = playerErr is null && Math.Abs(playerSec - dbSec) > 2;
                if (playerErr is not null || waveErr is not null || lenOdd)
                {
                    bad++;
                    sb.AppendLine($"PROBLEM  {song.Title} | {path}\n    player: {(playerErr ?? $"ok {playerSec:0.0}s")}  waveform: {(waveErr ?? $"ok {waveSec:0.0}s")}  db duration: {dbSec:0.0}s");
                }
                else ok++;
            }
            sb.Insert(0, $"log {log.ScheduleDate:yyyy-MM-dd}: {ok} ok, {bad} with problems\n");
        }
        File.WriteAllText(outFile, sb.ToString());
        state.Dispose();
        Environment.Exit(0);
    }

    private static void Save(Window w, string path)
    {
        var size = new PixelSize((int)Math.Max(100, w.Bounds.Width), (int)Math.Max(100, w.Bounds.Height));
        using var rtb = new RenderTargetBitmap(size, new Vector(96, 96));
        rtb.Render(w);
        rtb.Save(path);
    }
}
