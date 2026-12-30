using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

/// <summary>Station default scheduling rules.</summary>
public sealed partial class RulesViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public RuleListViewModel Editor { get; } = new(showColor: true, offerAutomationCategory: true);
    public ObservableCollection<ClockChoice> Clocks { get; } = new();

    [ObservableProperty] private ClockChoice? _copyTarget;
    [ObservableProperty] private bool _saving;
    [ObservableProperty] private bool _copying;
    [ObservableProperty] private bool _copied;
    [ObservableProperty] private bool _dirty;

    public string SaveLabel => Saving ? "Saving…" : "Save Rules";
    public string CopyLabel => Copying ? "…" : Copied ? "✓ Copied" : "Copy";
    public bool CanCopy => CopyTarget?.Id is { Length: > 0 } && !Copying;

    public RulesViewModel(MainViewModel main)
    {
        _main = main;
        Editor.Changed += () => Dirty = true;
    }

    partial void OnSavingChanged(bool value) => OnPropertyChanged(nameof(SaveLabel));
    partial void OnCopyingChanged(bool value) { OnPropertyChanged(nameof(CopyLabel)); OnPropertyChanged(nameof(CanCopy)); }
    partial void OnCopiedChanged(bool value) => OnPropertyChanged(nameof(CopyLabel));
    partial void OnCopyTargetChanged(ClockChoice? value) => OnPropertyChanged(nameof(CanCopy));

    public override Task OnActivatedAsync() => RunAsync(() =>
    {
        var t = _main.Tenant;
        var sr = _main.State.Clocks.GetOrCreateRules(t);
        var clocks = _main.State.Clocks.ListClocks(t);
        var rules = RuleDefs.FromStored(sr.Rules);
        foreach (var d in RuleDefs.SepDefaults()) if (rules.All(r => r.Type != d.Type)) rules.Insert(0, d);
        // how soon each active music category brings a title or an artist round, from the week's clocks and the library: the tightest one limits the separation
        List<(Category Category, RotationEstimate Estimate)> estimates;
        try { estimates = _main.State.PlayMap.EstimateAll(t); } catch { estimates = new(); }
        Editor.EstimateProvider = card =>
        {
            if (card.Type is not ("title_sep" or "artist_sep") || estimates.Count == 0) return null;
            bool title = card.Type == "title_sep";
            var tight = estimates.OrderBy(e => title ? e.Estimate.SongRepeatMinutes : e.Estimate.ArtistRepeatMinutes).First();
            return RuleEstimate.For(card, $"Tightest category ({tight.Category.ShortCode}, over a normal week)", title ? tight.Estimate.Songs : tight.Estimate.Artists, tight.Estimate.PlaysPerDay / 24.0);
        };
        List<Song> songs;
        try { songs = _main.State.Library.ListSongs(t); } catch { songs = new(); }
        var choices = new Dictionary<string, IReadOnlyList<string>>();
        Editor.ValueProvider = attr => choices.TryGetValue(attr, out var l) ? l : choices[attr] = RuleValueChoices.For(songs, attr);
        OnUi(() =>
        {
            Editor.Load(rules); Dirty = false;
            Clocks.Clear(); Clocks.Add(new ClockChoice("", "Copy to clock…"));
            foreach (var c in clocks) Clocks.Add(new ClockChoice(c.Id, c.Name));
            CopyTarget = Clocks[0];
        });
    });

    [RelayCommand]
    private async Task Save()
    {
        Saving = true; Error = null;
        try
        {
            var json = Editor.ToJson();
            await Task.Run(() => _main.State.Clocks.SaveRules(_main.Tenant, json));
            Dirty = false;
            Flash("Rules saved.");
        }
        catch (Exception e) { Error = e.Message; }
        finally { Saving = false; }
    }

    [RelayCommand]
    private async Task Copy()
    {
        if (!CanCopy || CopyTarget is null) return;
        Copying = true; Error = null;
        try
        {
            var json = Editor.ToJson();
            await Task.Run(() => _main.State.Clocks.UpdateClock(_main.Tenant, CopyTarget.Id, new ClockService.ClockUpdate { Rules = json, RulesSet = true }));
            Copied = true;
            _ = Task.Delay(2500).ContinueWith(_ => OnUi(() => Copied = false));
        }
        catch (Exception e) { Error = e.Message; }
        finally { Copying = false; }
    }
}
