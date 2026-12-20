using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Ai;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

public sealed partial class IntroResultRow : ObservableObject
{
    public IntroJob.ItemResult Item { get; }
    [ObservableProperty] private bool _accepted;
    public IntroResultRow(IntroJob.ItemResult i) { Item = i; _accepted = i.Status == "ok"; }
    public string Song => Item.Title.Length > 0 ? Item.Title : Item.File;
    public string Intro => Item.IntroMs is int ms ? $"{ms / 60000}:{ms / 1000 % 60:00}.{ms % 1000 / 100}" : "—";
    public string FirstWords => Item.FirstWords.Length > 0 ? Item.FirstWords : "—";
    public string Badge => Item.Status switch { "ok" => "✓", "skipped" => "skip", _ => "✗" };
    public string BadgeColor => Item.Status switch { "ok" => "#3dbf7d", "skipped" => "#7f8c8d", _ => "#e05c5c" };
    public string Tip => Item.Reason;
    public bool IsOk => Item.Status == "ok";
    public bool IsError => Item.Status == "error";
    public double Opacity => IsOk && !Accepted ? 0.5 : 1;
    partial void OnAcceptedChanged(bool value) => OnPropertyChanged(nameof(Opacity));
}

public sealed partial class DetectIntrosViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public DetectIntrosViewModel(MainViewModel main) => _main = main;

    public ObservableCollection<CategoryChoice> Categories { get; } = new();
    public ObservableCollection<NamedChoice> Artists { get; } = new();
    public ObservableCollection<IntroResultRow> Results { get; } = new();
    public string[] ModelChoices { get; } = { "tiny (fastest)", "base", "small (default)" };

    [ObservableProperty] private string _source = "untagged";
    [ObservableProperty] private CategoryChoice? _category;
    [ObservableProperty] private NamedChoice? _artist;
    [ObservableProperty] private string _model = "small (default)";
    [ObservableProperty] private bool _writeCart = true;
    [ObservableProperty] private string _phase = "idle";   // idle | running | review | done | cancelled
    [ObservableProperty] private string _status = "running";
    [ObservableProperty] private int _completed;
    [ObservableProperty] private int _total;
    [ObservableProperty] private string? _jobError;
    [ObservableProperty] private bool _applying;
    [ObservableProperty] private string? _applyError;
    [ObservableProperty] private int _applied;
    [ObservableProperty] private int _cartWrites;
    [ObservableProperty] private int _applyErrors;
    private IntroJob? _job;

    public bool SourceAll { get => Source == "all"; set { if (value) Source = "all"; } }
    public bool SourceUntagged { get => Source == "untagged"; set { if (value) Source = "untagged"; } }
    public bool SourceCategory { get => Source == "category"; set { if (value) Source = "category"; } }
    public bool SourceArtist { get => Source == "artist"; set { if (value) Source = "artist"; } }
    public bool IsIdle => Phase == "idle"; public bool IsRunning => Phase == "running"; public bool IsReview => Phase == "review"; public bool IsDone => Phase == "done"; public bool IsCancelled => Phase == "cancelled";
    public bool CanStart => !(Source == "category" && Category?.Id is null) && !(Source == "artist" && (Artist is null || Artist.Id.Length == 0));
    private static string SlowNote => System.Runtime.Intrinsics.X86.Avx.IsSupported || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64 ? "" : " (this processor has no AVX, so listening is slow)";
    public string StatusLine => Status switch { "running" => $"Running — {Completed} / {Total}" + (CurrentTitle.Length > 0 ? $" — listening to {CurrentTitle}" : "") + SlowNote, "done" => "Completed", "cancelled" => "Cancelled", _ => $"Failed: {JobError}" };
    [ObservableProperty] private double _fraction;       // how far through the song being listened to
    [ObservableProperty] private string _currentTitle = "";
    partial void OnFractionChanged(double value) { OnPropertyChanged(nameof(Pct)); OnPropertyChanged(nameof(PctText)); }
    partial void OnCurrentTitleChanged(string value) => OnPropertyChanged(nameof(StatusLine));
    public double Pct => Total == 0 ? 0 : Math.Min(100.0, (Completed + Fraction) * 100.0 / Total);
    public string PctText => $"{Pct:0}%";
    public string BarColor => Status switch { "running" => "#4f8ef7", "done" => "#3dbf7d", "cancelled" => "#7f8c8d", _ => "#e05c5c" };
    public int AcceptedCount => Results.Count(r => r.IsOk && r.Accepted);
    public string ApplyLabel => Applying ? "Applying…" : $"Apply {AcceptedCount} change{(AcceptedCount == 1 ? "" : "s")}";
    public bool CanApply => AcceptedCount > 0 && !Applying;
    public string Stats => $"{Results.Count(r => r.IsOk)} detected · {Results.Count(r => r.IsError)} errors · {Results.Count(r => r.Item.Status == "skipped")} skipped";
    public string DoneText => $"Applied {Applied} intro{(Applied == 1 ? "" : "s")}";
    public string CartText => $"{CartWrites} CART chunks updated";
    public string ErrorsText => $"{ApplyErrors} write error{(ApplyErrors == 1 ? "" : "s")}";
    public bool HasApplyErrors => ApplyErrors > 0;
    public string CancelledText => $"Detection cancelled — {Completed} of {Total} songs processed.";

    partial void OnSourceChanged(string value) { foreach (var p in new[] { nameof(SourceAll), nameof(SourceUntagged), nameof(SourceCategory), nameof(SourceArtist), nameof(CanStart) }) OnPropertyChanged(p); }
    partial void OnCategoryChanged(CategoryChoice? value) => OnPropertyChanged(nameof(CanStart));
    partial void OnArtistChanged(NamedChoice? value) => OnPropertyChanged(nameof(CanStart));
    partial void OnPhaseChanged(string value) { foreach (var p in new[] { nameof(IsIdle), nameof(IsRunning), nameof(IsReview), nameof(IsDone), nameof(IsCancelled), nameof(CancelledText) }) OnPropertyChanged(p); }
    partial void OnStatusChanged(string value) { OnPropertyChanged(nameof(StatusLine)); OnPropertyChanged(nameof(BarColor)); }
    partial void OnCompletedChanged(int value) { OnPropertyChanged(nameof(StatusLine)); OnPropertyChanged(nameof(Pct)); OnPropertyChanged(nameof(PctText)); }
    partial void OnTotalChanged(int value) { OnPropertyChanged(nameof(StatusLine)); OnPropertyChanged(nameof(Pct)); OnPropertyChanged(nameof(PctText)); }
    partial void OnApplyingChanged(bool value) { OnPropertyChanged(nameof(ApplyLabel)); OnPropertyChanged(nameof(CanApply)); }
    partial void OnAppliedChanged(int value) => OnPropertyChanged(nameof(DoneText));
    partial void OnCartWritesChanged(int value) => OnPropertyChanged(nameof(CartText));
    partial void OnApplyErrorsChanged(int value) { OnPropertyChanged(nameof(ErrorsText)); OnPropertyChanged(nameof(HasApplyErrors)); }
    private void ResultsChanged() { foreach (var p in new[] { nameof(AcceptedCount), nameof(ApplyLabel), nameof(CanApply), nameof(Stats) }) OnPropertyChanged(p); }

    public override Task OnActivatedAsync() => RunAsync(() =>
    {
        var t = _main.Tenant;
        var cats = _main.State.Library.ListCategories(t).Where(c => c.IsMusic).ToList();
        var artists = _main.State.Library.ListArtists(t);
        OnUi(() =>
        {
            Categories.Clear(); Categories.Add(new CategoryChoice(null, "— select —"));
            foreach (var c in cats) Categories.Add(new CategoryChoice(c.Id, $"{c.ShortCode} — {c.Name}"));
            Category ??= Categories[0];
            Artists.Clear(); Artists.Add(new NamedChoice("", "— select —"));
            foreach (var a in artists) Artists.Add(new NamedChoice(a.Id, a.Name));
            Artist ??= Artists[0];
            // reconnect to a job still running from an earlier visit
            if (_job is null && _main.State.ActiveIntroJob is { } running && running.NeedsReview && running.Results.Count + (running.IsRunning ? 1 : 0) > 0) Attach(running);
        });
    });

    private void Attach(IntroJob job)
    {
        _job = job; Total = job.Total; Status = job.Status; JobError = job.Error;
        job.Changed += () => OnUi(() => Sync(job));
        Phase = job.IsRunning ? "running" : job.Status == "done" ? "review" : "cancelled";
        Sync(job);
    }

    private void Sync(IntroJob job)
    {
        if (job != _job) return;
        List<IntroJob.ItemResult> items; lock (job.Results) items = job.Results.ToList();
        var have = Results.Select(r => r.Item).ToHashSet();
        foreach (var it in items.Where(i => !have.Contains(i)))
        {
            var row = new IntroResultRow(it);
            row.PropertyChanged += (_, _) => ResultsChanged();
            if (Phase == "running") Results.Insert(0, row); else Results.Add(row);
        }
        Completed = job.Completed; Status = job.Status; JobError = job.Error; Fraction = job.IsRunning ? job.Fraction : 0; CurrentTitle = job.IsRunning ? job.CurrentTitle : "";
        if (!job.IsRunning && Phase == "running")
        {
            if (job.Status == "done")
            {
                var ordered = Results.OrderBy(r => items.IndexOf(r.Item)).ToList();
                Results.Clear(); foreach (var r in ordered) Results.Add(r);
                Phase = "review";
            }
            else Phase = "cancelled";
        }
        ResultsChanged();
    }

    [RelayCommand]
    private async Task Start()
    {
        if (!CanStart) return;
        try
        {
            if (!await IntroPreflight.EnsureReadyAsync(_main.State, Model)) return;   // a missing model is found out now, not after a run that does nothing
            var t = _main.Tenant;
            var songs = await Task.Run(() => _main.State.Library.ListSongs(t));
            IEnumerable<Song> q = songs.Where(s => s.FilePath.Trim().Length > 0);
            if (Source == "untagged") q = q.Where(s => s.IntroDurationMs is null);
            if (Source == "category") q = q.Where(s => s.CategoryId == Category?.Id);
            if (Source == "artist") q = q.Where(s => s.ArtistId == Artist?.Id);
            var work = q.Select(s => (s.Id, s.Title, s.FilePath)).ToList();
            if (work.Count == 0) throw new DomainException("No songs found matching the given filters.");
            if (IntroJob.Busy) throw new DomainException("The intro detector is busy. Try again in a few minutes.");
            var job = new IntroJob(_main.State.Intros, work, Model.Split(' ')[0], WriteCart, _main.State.Settings.MusicFolder);
            job.NeedsReview = true;   // this page holds the results until they are applied
            _main.State.ActiveIntroJob = job;
            Results.Clear(); ApplyError = null;
            Attach(job);
            _ = job.Run();
        }
        catch (Exception e) { await Dialogs.AlertAsync("Failed to start job: " + e.Message); }
    }

    [RelayCommand] private void Cancel() { _job?.Cancel(); Status = "cancelled"; Phase = "cancelled"; }
    [RelayCommand] private void SelectAll() { foreach (var r in Results.Where(r => r.IsOk)) r.Accepted = true; }
    [RelayCommand] private void DeselectAll() { foreach (var r in Results) r.Accepted = false; }
    [RelayCommand] private void Reset() { if (_job is not null) _job.NeedsReview = false; _job = null; if (_main.State.ActiveIntroJob?.IsRunning != true) _main.State.ActiveIntroJob = null; Results.Clear(); Phase = "idle"; Status = "running"; Completed = 0; Total = 0; ApplyError = null; }

    [RelayCommand]
    private async Task Apply()
    {
        if (!CanApply) return;
        Applying = true; ApplyError = null;
        try
        {
            var entries = Results.Where(r => r.IsOk && r.Accepted && r.Item.IntroMs is int).Select(r => new AiApplyService.IntroEntry(r.Item.SongId, r.Item.IntroMs!.Value)).ToList();
            var res = await Task.Run(() => _main.State.AiApply.ApplyIntros(_main.Tenant, entries, WriteCart, _main.State.Settings.MusicFolder, keepLibraryValueWhenCartFails: true));
            Applied = res.Applied; CartWrites = res.CartWrites; ApplyErrors = res.Errors.Count;
            if (res.Errors.Count > 0) ApplyError = string.Join("\n", res.Errors.Take(10));
            Phase = "done";
            if (_job is not null) _job.NeedsReview = false;
            if (_main.State.ActiveIntroJob == _job) _main.State.ActiveIntroJob = null;
        }
        catch (Exception e) { ApplyError = e.Message; }
        finally { Applying = false; }
    }
}
