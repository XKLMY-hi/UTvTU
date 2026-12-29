using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Interactivity;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views;

public partial class HarmonyDialog : WorkspaceToolView {
    static readonly VocalInterval[] intervals = Enum.GetValues<VocalInterval>();
    readonly UProject? project;
    readonly UVoicePart? part;
    readonly UNote[] selected = [];
    string previousName = "";
    internal VocalHarmony? Proposal { get; private set; }
    internal string? AcceptedName { get; private set; }
    static string Text(string key, params object[] args) {
        string label = ThemeManager.GetString("harmony." + key);
        return args.Length == 0 ? label : string.Format(label, args);
    }

    public HarmonyDialog() => InitializeComponent();

    internal HarmonyDialog(UProject project, UVoicePart source, UNote[] selection) : this() {
        this.project = project;
        part = source;
        selected = selection;
        var track = project.tracks[source.trackNo];
        Lead.Text = $"{track.TrackName}   /   {source.DisplayName}";
        var mode = project.Harmony.Scale;
        KeyLabel.Text = $"{ChordSymbols.Pitch(project.key, ChordSymbols.PreferFlats(project.key, mode))}  {ChordDialog.Text(mode.ToString())}";
        Interval.ItemsSource = intervals.Select(i => Text(i.ToString())).ToArray();
        Interval.SelectedIndex = 0;
        SelectedOnly.IsVisible = selection.Length > 0;
        SelectedOnly.IsChecked = SelectedOnly.IsVisible;
        Chords.IsChecked = project.Harmony.InRange(part.position, part.End).Any();
        Interval.SelectionChanged += (_, _) => Refresh();
        Chords.IsCheckedChanged += (_, _) => Refresh();
        SelectedOnly.IsCheckedChanged += (_, _) => Refresh();
        TrackName.TextChanged += (_, _) => EnableCreate();
        Refresh();
    }

    void EnableCreate() {
        Create.IsEnabled = Proposal?.InRange == true &&
            !string.IsNullOrWhiteSpace(TrackName.Text) && !TrackName.Text.Any(char.IsControl);
    }

    void Refresh() {
        if (project == null || part == null || Interval.SelectedIndex < 0) return;
        var interval = intervals[Interval.SelectedIndex];
        bool follow = interval is VocalInterval.ThirdAbove or VocalInterval.ThirdBelow or
            VocalInterval.SixthAbove or VocalInterval.SixthBelow;
        Chords.IsEnabled = follow && project.Harmony.InRange(part.position, part.End).Any();
        string warning = "";
        try {
            var plan = new VocalHarmony(project, part, SelectedOnly.IsChecked == true ? selected : [],
                interval, Chords.IsEnabled && Chords.IsChecked == true);
            Proposal = plan;
            var suggestion = $"{plan.Lead.TrackName} · {Text(interval.ToString())}";
            if (previousName == "" || TrackName.Text == previousName) TrackName.Text = suggestion;
            previousName = suggestion;
            var info = new List<string> {
                Text("notes", plan.Notes.Count, MusicMath.GetToneName(plan.Lowest), MusicMath.GetToneName(plan.Highest))
            };
            if (plan.IncludedByTie > 0) info.Add(Text("tied", plan.IncludedByTie));
            if (plan.ChordTones > 0) info.Add(Text("chords", plan.ChordTones));
            Summary.Text = string.Join("   ·   ", info);
            if (!plan.InRange) warning = Text("range");
            else if (project.tracks.Any(t => t.Solo)) warning = Text("solo");
        } catch (InvalidOperationException ex) when (ex.Message.StartsWith("harmony.", StringComparison.Ordinal)) {
            Proposal = null;
            Summary.Text = "";
            warning = ThemeManager.GetString(ex.Message);
        }
        Preview.Set(Proposal);
        Status.Text = warning;
        Status.IsVisible = warning.Length > 0;
        EnableCreate();
    }

    void OnCancel(object? sender, RoutedEventArgs e) => Close();

    void OnCreate(object? sender, RoutedEventArgs e) {
        EnableCreate();
        if (!Create.IsEnabled || Proposal == null) return;
        if (!Proposal.IsCurrent || project != DocManager.Inst.Project) {
            Status.Text = Text("stale");
            Status.IsVisible = true;
            Create.IsEnabled = false;
            return;
        }
        AcceptedName = TrackName.Text!.Trim();
        Close();
    }
}
