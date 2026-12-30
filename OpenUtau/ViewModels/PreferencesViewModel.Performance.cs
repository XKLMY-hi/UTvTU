using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using NAudio.Midi;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Serilog;

namespace OpenUtau.App.ViewModels;

internal readonly record struct AuditionChanged(bool Enabled);

internal static class PerformanceDefaults {
    internal static NotePerformance NewNote => new() {
        Velocity = Math.Clamp(Preferences.Default.InstrumentVelocity, 1, 127),
        Channel = Math.Clamp(Preferences.Default.InstrumentChannel, 1, 16),
    };

    internal static void SetAudition(bool enabled) {
        if (Preferences.Default.PlayTone == enabled) return;
        Preferences.Default.PlayTone = enabled;
        Preferences.Save();
        MessageBus.Current.SendMessage(new AuditionChanged(enabled));
    }

    // The first entry is always the local keyboard. Never open a MIDI device during discovery.
    internal static List<string> Inputs(out string? error) {
        error = null;
        var result = new List<string> { ThemeManager.GetString("instrument.panel.keyboard") };
        try {
            int count = MidiIn.NumberOfDevices;
            for (int i = 0; i < count; i++) result.Add(ScoreRecording.InputName(i));
        } catch (Exception e) {
            Log.Warning(e, "Cannot enumerate MIDI inputs");
            error = e.Message;
        }
        return result;
    }

    internal static int FindInput(IReadOnlyList<string> inputs, string? selected) {
        if (string.IsNullOrEmpty(selected)) return 0;
        // Windows can renumber devices. Only follow a product name if it is unambiguous.
        static string Name(string entry) {
            int at = entry.IndexOf(" · ", StringComparison.Ordinal);
            return at < 0 ? entry : entry[(at + 3)..];
        }
        string product = Name(selected);
        int found = 0;
        for (int i = 1; i < inputs.Count; ++i) {
            if (inputs[i] == selected) return i;
            if (Name(inputs[i]) == product) found = found == 0 ? i : -1;
        }
        return Math.Max(0, found);
    }
}

public partial class PreferencesViewModel {
    [Reactive] public bool AuditionNotes { get; set; }
    [Reactive] public int InstrumentVelocity { get; set; }
    [Reactive] public int InstrumentChannel { get; set; }
    [Reactive] public bool ScoreCountIn { get; set; }
    [Reactive] public bool ScoreClick { get; set; }
    [Reactive] public bool ScoreQuantize { get; set; }
    [Reactive] public bool CheckVstAtStartup { get; set; }
    [Reactive] public bool RealtimeInstrumentExport { get; set; }
    public int[] Channels { get; } = Enumerable.Range(1, 16).ToArray();

    bool performanceDirty;

    void BindPerformancePreferences() {
        var prefs = Preferences.Default;
        var note = PerformanceDefaults.NewNote;
        InstrumentVelocity = note.Velocity;
        InstrumentChannel = note.Channel;
        AuditionNotes = prefs.PlayTone;
        ScoreCountIn = prefs.ScoreCountIn;
        ScoreClick = prefs.ScoreClick;
        ScoreQuantize = prefs.ScoreQuantize;
        CheckVstAtStartup = prefs.CheckVstAtStartup;
        RealtimeInstrumentExport = prefs.RealtimeInstrumentExport;

        this.WhenAnyValue(x => x.AuditionNotes).Skip(1)
            .Subscribe(PerformanceDefaults.SetAudition).DisposeWith(subscriptions);
        MessageBus.Current.Listen<AuditionChanged>()
            .Subscribe(change => AuditionNotes = change.Enabled).DisposeWith(subscriptions);
        this.WhenAnyValue(x => x.InstrumentVelocity, x => x.InstrumentChannel)
            .Skip(1).Subscribe(values => {
                performanceDirty = true;
                prefs.InstrumentVelocity = Math.Clamp(values.Item1, 1, 127);
                prefs.InstrumentChannel = Math.Clamp(values.Item2, 1, 16);
            }).DisposeWith(subscriptions);
        this.WhenAnyValue(x => x.ScoreCountIn, x => x.ScoreClick, x => x.ScoreQuantize,
                x => x.CheckVstAtStartup, x => x.RealtimeInstrumentExport)
            .Skip(1).Subscribe(values => {
                (prefs.ScoreCountIn, prefs.ScoreClick, prefs.ScoreQuantize,
                    prefs.CheckVstAtStartup, prefs.RealtimeInstrumentExport) = values;
                Preferences.Save();
            }).DisposeWith(subscriptions);
    }
}
