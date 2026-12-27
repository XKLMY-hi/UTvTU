using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace OpenUtau.App.ViewModels {
    class NoteDefaultsViewModel : ViewModelBase {

        [Reactive] public string? DefaultLyric { get; set; }
        [Reactive] public string? SplittedLyric { get; set; }
        [Reactive] public int CurrentPortamentoLength { get; set; }
        [Reactive] public int CurrentPortamentoStart { get; set; }
        [Reactive] public int CurrentPitchShape { get; set; }
        [Reactive] public float CurrentVibratoLength { get; set; }
        [Reactive] public float CurrentVibratoPeriod { get; set; }
        [Reactive] public float CurrentVibratoDepth { get; set; }
        [Reactive] public float CurrentVibratoIn { get; set; }
        [Reactive] public float CurrentVibratoOut { get; set; }
        [Reactive] public float CurrentVibratoShift { get; set; }
        [Reactive] public float CurrentVibratoDrift { get; set; }
        [Reactive] public float CurrentVibratoVolLink { get; set; }
        [Reactive] public float AutoVibratoNoteLength { get; set; }
        [Reactive] public bool AutoVibratoToggle { get; set; }

        public ObservableCollection<NotePresets.PortamentoPreset> PortamentoPresets { get; }
        public ObservableCollection<NotePresets.VibratoPreset> VibratoPresets { get; }
        [Reactive] public NotePresets.PortamentoPreset? ApplyPortamentoPreset { get; set; }
        [Reactive] public NotePresets.VibratoPreset? ApplyVibratoPreset { get; set; }
        public bool IsPortamentoApplied => ApplyPortamentoPreset != null;
        public bool IsVibratoApplied => ApplyVibratoPreset != null;

        readonly NotePresets.SerializableNotePresets settings;
        readonly Action persist;
        readonly Action presetsChanged;
        bool dirty;

        public NoteDefaultsViewModel() : this(NotePresets.Default, NotePresets.Save,
            () => DocManager.Inst.ExecuteCmd(new NotePresetChangedNotification())) { }

        internal NoteDefaultsViewModel(NotePresets.SerializableNotePresets settings, Action persist, Action presetsChanged) {
            this.settings = settings;
            this.persist = persist;
            this.presetsChanged = presetsChanged;
            DefaultLyric = settings.DefaultLyric;
            SplittedLyric = settings.SplittedLyric;
            CurrentPitchShape = (int)settings.DefaultPitchShape;
            CurrentPortamentoLength = settings.DefaultPortamento.PortamentoLength;
            CurrentPortamentoStart = settings.DefaultPortamento.PortamentoStart;
            LoadVibrato(settings.DefaultVibrato);
            AutoVibratoNoteLength = settings.AutoVibratoNoteDuration;
            AutoVibratoToggle = settings.AutoVibratoToggle;
            PortamentoPresets = new(settings.PortamentoPresets);
            VibratoPresets = new(settings.VibratoPresets);
            PropertyChanged += OnSettingChanged;
        }

        void LoadVibrato(NotePresets.VibratoPreset preset) {
            CurrentVibratoLength = Math.Clamp(preset.VibratoLength, 0, 100);
            CurrentVibratoPeriod = Math.Clamp(preset.VibratoPeriod, 5, 500);
            CurrentVibratoDepth = Math.Clamp(preset.VibratoDepth, 5, 200);
            CurrentVibratoIn = Math.Clamp(preset.VibratoIn, 0, 100);
            CurrentVibratoOut = Math.Clamp(preset.VibratoOut, 0, 100 - CurrentVibratoIn);
            CurrentVibratoShift = Math.Clamp(preset.VibratoShift, 0, 100);
            CurrentVibratoDrift = Math.Clamp(preset.VibratoDrift, -100, 100);
            CurrentVibratoVolLink = Math.Clamp(preset.VibratoVolLink, -100, 100);
        }

        // Keep editing responsive. The current values are available immediately in memory.
        // Only close or an explicit preset operation writes the file.
        void OnSettingChanged(object? sender, PropertyChangedEventArgs e) {
            var vibrato = settings.DefaultVibrato;
            switch (e.PropertyName) {
                case nameof(ApplyPortamentoPreset):
                    this.RaisePropertyChanged(nameof(IsPortamentoApplied));
                    if (ApplyPortamentoPreset is { } portamento) {
                        CurrentPortamentoLength = portamento.PortamentoLength;
                        CurrentPortamentoStart = portamento.PortamentoStart;
                    }
                    return;
                case nameof(ApplyVibratoPreset):
                    this.RaisePropertyChanged(nameof(IsVibratoApplied));
                    if (ApplyVibratoPreset is { } preset) LoadVibrato(preset);
                    return;
                case nameof(DefaultLyric) when DefaultLyric != null: settings.DefaultLyric = DefaultLyric; break;
                case nameof(SplittedLyric) when SplittedLyric != null: settings.SplittedLyric = SplittedLyric; break;
                case nameof(CurrentPortamentoLength): settings.DefaultPortamento.PortamentoLength = CurrentPortamentoLength; break;
                case nameof(CurrentPortamentoStart): settings.DefaultPortamento.PortamentoStart = CurrentPortamentoStart; break;
                case nameof(CurrentPitchShape) when Enum.IsDefined((PitchPointShape)CurrentPitchShape):
                    settings.DefaultPitchShape = (PitchPointShape)CurrentPitchShape;
                    break;
                case nameof(CurrentVibratoLength): vibrato.VibratoLength = Math.Clamp(CurrentVibratoLength, 0, 100); break;
                case nameof(CurrentVibratoPeriod): vibrato.VibratoPeriod = Math.Clamp(CurrentVibratoPeriod, 5, 500); break;
                case nameof(CurrentVibratoDepth): vibrato.VibratoDepth = Math.Clamp(CurrentVibratoDepth, 5, 200); break;
                case nameof(CurrentVibratoIn):
                    vibrato.VibratoIn = Math.Clamp(CurrentVibratoIn, 0, 100);
                    if (vibrato.VibratoOut + vibrato.VibratoIn > 100)
                        CurrentVibratoOut = MathF.Round(100 - vibrato.VibratoIn, 1);
                    break;
                case nameof(CurrentVibratoOut):
                    vibrato.VibratoOut = Math.Clamp(CurrentVibratoOut, 0, 100);
                    if (vibrato.VibratoOut + vibrato.VibratoIn > 100)
                        CurrentVibratoIn = MathF.Round(100 - vibrato.VibratoOut, 1);
                    break;
                case nameof(CurrentVibratoShift): vibrato.VibratoShift = Math.Clamp(CurrentVibratoShift, 0, 100); break;
                case nameof(CurrentVibratoDrift): vibrato.VibratoDrift = Math.Clamp(CurrentVibratoDrift, -100, 100); break;
                case nameof(CurrentVibratoVolLink): vibrato.VibratoVolLink = Math.Clamp(CurrentVibratoVolLink, -100, 100); break;
                case nameof(AutoVibratoToggle): settings.AutoVibratoToggle = AutoVibratoToggle; break;
                case nameof(AutoVibratoNoteLength): settings.AutoVibratoNoteDuration = (int)Math.Max(10, AutoVibratoNoteLength); break;
                default: return;
            }
            dirty = true;
        }

        internal void Flush() {
            if (!dirty) return;
            persist();
            dirty = false;
        }

        void PublishPresets() {
            dirty = true;
            Flush();
            presetsChanged();
        }

        public void SavePortamentoPreset(string name) {
            if (string.IsNullOrWhiteSpace(name)) return;
            var preset = new NotePresets.PortamentoPreset(name.Trim(), CurrentPortamentoLength, CurrentPortamentoStart);
            settings.PortamentoPresets.Add(preset);
            PortamentoPresets.Add(preset);
            ApplyPortamentoPreset = preset;
            PublishPresets();
        }

        public void RemoveAppliedPortamentoPreset() {
            if (ApplyPortamentoPreset is not { } preset || !settings.PortamentoPresets.Remove(preset)) return;
            ApplyPortamentoPreset = null;
            PortamentoPresets.Remove(preset);
            PublishPresets();
        }

        public void SaveVibratoPreset(string name) {
            if (string.IsNullOrWhiteSpace(name)) return;
            var v = settings.DefaultVibrato;
            var preset = new NotePresets.VibratoPreset(name.Trim(), v.VibratoLength, v.VibratoPeriod, v.VibratoDepth,
                v.VibratoIn, v.VibratoOut, v.VibratoShift, v.VibratoDrift, v.VibratoVolLink);
            settings.VibratoPresets.Add(preset);
            VibratoPresets.Add(preset);
            ApplyVibratoPreset = preset;
            PublishPresets();
        }

        public void RemoveAppliedVibratoPreset() {
            if (ApplyVibratoPreset is not { } preset || !settings.VibratoPresets.Remove(preset)) return;
            ApplyVibratoPreset = null;
            VibratoPresets.Remove(preset);
            PublishPresets();
        }
    }
}
