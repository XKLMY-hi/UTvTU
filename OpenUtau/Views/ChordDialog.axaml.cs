using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views;

public partial class ChordDialog : WorkspaceToolView {
    static readonly UScaleMode[] modes = Enum.GetValues<UScaleMode>();
    internal static string Text(string id, params object[] args) {
        string template = ThemeManager.GetString("chords." + id);
        return args.Length == 0 ? template : string.Format(template, args);
    }

    readonly UProject project;
    readonly UChordChart source;
    readonly int initialKey;
    readonly int count;
    readonly ChordRange range;
    readonly Button[] palette = new Button[14];
    internal bool Accepted { get; private set; }
    internal bool SendToMidi { get; private set; }
    internal UChordChart Result { get; private set; }
    internal int KeyIndex => Tonic.SelectedIndex;
    internal bool StillCurrent => DocManager.Inst.Project == project && project.Harmony == source &&
        project.key == initialKey && !DocManager.Inst.HasOpenUndoGroup;
    internal bool Changed => KeyIndex != initialKey || !Result.Same(source);

    public ChordDialog() : this(DocManager.Inst.Project, new ChordRange(0, 1920)) { }

    internal ChordDialog(UProject project, ChordRange target) {
        this.project = project;
        initialKey = project.key;
        source = Result = project.Harmony;
        range = target;
        InitializeComponent();
        string Location(int tick) {
            project.timeAxis.TickPosToBarBeat(tick, out int bar, out int beat, out int delta);
            return $"{bar + 1}.{beat + 1}" + (delta == 0 ? "" : $".{delta}");
        }
        Target.Text = Text("range", Location(range.Start), Location(range.End));
        Tonic.ItemsSource = Enumerable.Range(0, 12).Select(key => {
            string sharp = ChordSymbols.Pitch(key, false), flat = ChordSymbols.Pitch(key, true);
            return sharp == flat ? sharp : $"{sharp}/{flat}";
        }).ToArray();
        Tonic.SelectedIndex = initialKey;
        Scale.ItemsSource = modes.Select(mode => Text(mode.ToString())).ToArray();
        Scale.SelectedIndex = Array.IndexOf(modes, source.Scale);
        var chords = source.InRange(range.Start, range.End).ToArray();
        count = chords.Length;
        bool flats = ChordSymbols.PreferFlats(initialKey, source.Scale);
        Existing.Text = count == 0 ? Text("empty") :
            string.Join("   ·   ", chords.Take(18).Select(c => ChordSymbols.Name(c, flats))) + (count > 18 ? "   …" : "");
        if (count == 1 && chords[0].Start == range.Start && chords[0].End == range.End)
            Entry.Text = ChordSymbols.Name(chords[0], flats);

        for (int i = 0; i < palette.Length; i++) {
            var item = new Button {
                Classes = { "nextAction", "compact" },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                FontSize = 12, Margin = new Avalonia.Thickness(2, 0), Padding = new Avalonia.Thickness(1, 0),
                MinWidth = 0, CornerRadius = new Avalonia.CornerRadius(4)
            };
            item.Click += (_, _) => Insert((string)item.Content!);
            palette[i] = item;
            (i < 7 ? Triads : Sevenths).Children.Add(item);
        }
        Erase.IsEnabled = count != 0;
        Tonic.SelectionChanged += (_, _) => UpdateScale();
        Scale.SelectionChanged += (_, _) => UpdateScale();
        Entry.PropertyChanged += (_, e) => {
            if (e.Property == TextBox.TextProperty) Preview();
        };
        UpdateScale();
        Opened += (_, _) => Dispatcher.UIThread.Post(() => {
            if (!IsClosed && Entry.IsEffectivelyVisible) {
                Entry.Focus();
                Entry.SelectAll();
            }
        }, DispatcherPriority.Input);
    }

    void Insert(string symbol) {
        var text = Entry.Text ?? "";
        int from = Math.Min(Entry.SelectionStart, Entry.SelectionEnd);
        int to = Math.Max(Entry.SelectionStart, Entry.SelectionEnd);
        // A selected symbol is a replacement target. With no selection the
        // palette appends, so repeated clicks build a multi-slot selection.
        string head = (from == to ? text : text[..from]).TrimEnd();
        string tail = from == to ? "" : text[to..].TrimStart();
        if (text.Trim() == "-") head = tail = "";
        string prefix = head.Length == 0 ? symbol : head + " " + symbol;
        string input = tail.Length == 0 ? prefix : prefix + " " + tail;
        if (input.Length > Entry.MaxLength) return;
        Entry.Text = input;
        Entry.Focus();
        Entry.SelectionStart = Entry.SelectionEnd = Entry.CaretIndex = prefix.Length;
    }

    void UpdateScale() {
        if (KeyIndex < 0 || Scale.SelectedIndex < 0) return;
        var mode = modes[Scale.SelectedIndex];
        for (int i = 0; i < palette.Length; ++i) {
            var symbol = ChordSymbols.Degree(KeyIndex, mode, i % 7, i >= 7);
            palette[i].Content = symbol;
            ToolTip.SetTip(palette[i], symbol);
        }
        Preview();
    }

    void Preview() {
        string text = Entry.Text?.Trim() ?? "";
        Result = source;
        Midi.Content = Text("midi");
        Apply.IsEnabled = Midi.IsEnabled = false;
        if (KeyIndex < 0 || Scale.SelectedIndex < 0) return;
        if (text.Length > 0) {
            if (!range.TryFill(source, text, out var parsed, out string error)) {
                Status.Text = error.Length == 0
                    ? Text("size", Math.Min(ChordRange.MaxSlots, range.End - range.Start))
                    : Text("invalid", error);
                return;
            }
            Result = parsed;
            int slots = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            int notes = Result.InRange(range.Start, range.End).Sum(c => ChordSymbols.Intervals(c.Quality).Length + 1);
            Status.Text = Text("pending", slots, notes);
        } else {
            Status.Text = count == 0 ? Text("empty") : Text("kept", count);
        }
        Result = Result.WithScale(modes[Scale.SelectedIndex]);
        Apply.IsEnabled = Changed;
        Midi.IsEnabled = Result.InRange(range.Start, range.End).Any();
        Midi.Content = Text(Changed ? "applyMidi" : "midi");
    }

    void Finish(bool send) {
        Preview();
        if (!(send ? Midi : Apply).IsEnabled) return;
        if (!StillCurrent) {
            Status.Text = Text("stale");
            Midi.IsEnabled = Apply.IsEnabled = false;
            return;
        }
        Accepted = true;
        SendToMidi = send;
        Close();
    }
    void OnEntryKey(object? sender, KeyEventArgs e) {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        Finish(false);
    }
    void OnClear(object? sender, RoutedEventArgs e) {
        Entry.Text = "-";
        Entry.Focus();
        Entry.SelectAll();
    }
    void OnApply(object? sender, RoutedEventArgs e) => Finish(false);
    void OnMidi(object? sender, RoutedEventArgs e) => Finish(true);
    void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
