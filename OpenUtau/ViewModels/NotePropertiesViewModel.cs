using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Disposables;
using Avalonia.Media;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.UTVocal;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using SharpCompress;
using OpenUtau.Api;
using OpenUtau.App.Editing;

namespace OpenUtau.App.ViewModels {
    public class NotePropertiesViewModel : ViewModelBase, ICmdSubscriber, IDisposable {
        readonly CompositeDisposable subscriptions = new();
        volatile bool disposed;
        NotePropertyEditSession? activeInput;
        readonly OpenUtau.App.UiThreadAffinity affinity = new();
        int selectionVersion;
        int refreshDepth;
        internal bool IsRefreshingInputs => refreshDepth > 0;
        readonly HashSet<NotePropertyEditSession> inputSessions = new();
        readonly Dictionary<string, NotePropertyEditSession> discreteInputs = new();
        public bool IsDisposed => disposed;
        public string Title => selectedNotes.Count == 0 ? ThemeManager.GetString("noteproperty")
            : $"{ThemeManager.GetString("noteproperty")} · {selectedNotes.Count}";
        public UTVEngineCapabilities? VocalEngine { get; private set; }
        public bool IsVocal => VocalEngine != null;
        [Reactive] public bool IsInstrument { get; private set; }
        [Reactive] public bool UsesSinger { get; private set; } = true;
        public bool ShowPhonemizer => UsesSinger && !IsVocal;
        [Reactive] public int MidiVelocity { get; private set; } = 100;
        [Reactive] public int MidiChannel { get; private set; } = 1;
        [Reactive] public int LengthTicks { get; private set; }
        [Reactive] public int FadeInTicks { get; private set; }
        [Reactive] public int FadeOutTicks { get; private set; }
        [Reactive] public int FadeLimit { get; private set; } = 1;
        [Reactive] public bool MixedPlaying { get; private set; }

        void RefreshPlaying() {
            var first = selectedNotes.FirstOrDefault();
            var playing = first?.Playing ?? NotePerformance.Default;
            LengthTicks = first?.duration ?? 0;
            MidiVelocity = playing.Velocity;
            MidiChannel = playing.Channel;
            FadeLimit = Math.Max(1, LengthTicks);
            FadeInTicks = playing.FadeInTicks;
            FadeOutTicks = playing.FadeOutTicks;
            MixedPlaying = selectedNotes.Any(n => n.Playing != playing || n.duration != LengthTicks);
        }
        [Reactive] public bool CanResetPerformance { get; private set; }
        [Reactive] public string Lyric { get; set; } = string.Empty;
        [Reactive] public string Tone { get; set; } = string.Empty;
        [Reactive] public int Tuning { get; set; }
        [Reactive] public FontWeight TuningFontWeight { get; set; } = FontWeight.Normal;
        [Reactive] public float PortamentoLength { get; set; }
        [Reactive] public float PortamentoStart { get; set; }
        [Reactive] public int PitchCurveShape { get; set; } = -1;
        [Reactive] public bool VibratoEnable { get; set; }
        [Reactive] public float VibratoLength { get; set; }
        [Reactive] public float VibratoPeriod { get; set; }
        [Reactive] public float VibratoDepth { get; set; }
        [Reactive] public float VibratoIn { get; set; }
        [Reactive] public float VibratoOut { get; set; }
        [Reactive] public float VibratoShift { get; set; }
        [Reactive] public float VibratoDrift { get; set; }
        [Reactive] public float VibratoVolLink { get; set; }
        [Reactive] public float AutoVibratoNoteLength { get; set; }
        [Reactive] public bool AutoVibratoToggle { get; set; }
        [Reactive] public bool IsNoteSelected { get; set; } = false;
        [Reactive] public IReadOnlyList<MenuItemViewModel>? PhonemizerMenuItems { get; set; }
        public ReactiveCommand<string?, System.Reactive.Unit> SelectPhonemizerCommand { get; }
        [Reactive] public bool IsPhonemizerEnabled { get; set; } = true;
        public string PhonemizerOverrideText {
            get {
                string? targetId = PhonemizerOverride;
                bool isDefault = string.IsNullOrEmpty(targetId);
                if (isDefault) {
                    if (Part == null || Part.trackNo >= DocManager.Inst.Project.tracks.Count) return "Default";
                    var track = DocManager.Inst.Project.tracks[Part.trackNo];
                    string trackId = track.Phonemizer.Id ?? string.Empty;
                    return $"Default ({GetPhonemizerDisplayName(trackId)})";
                }
                var factory = OpenUtau.Api.PhonemizerFactory.GetAll().FirstOrDefault(f =>
                    f.name == targetId || f.Id == targetId || f.type.Name == targetId);
                if (factory != null) {
                    string displayName = !string.IsNullOrEmpty(factory.tag) ? factory.tag : factory.language;
                    return !string.IsNullOrEmpty(displayName) ? displayName : factory.ToString();
                }
                return targetId ?? "Default";
            }
        }

        private string? _phonemizerOverride;
        public string? PhonemizerOverride {
            get => _phonemizerOverride;
            set {
                this.RaiseAndSetIfChanged(ref _phonemizerOverride, value);
                this.RaisePropertyChanged(nameof(PhonemizerOverrideText));
            }
        }
        [Reactive] public ObservableCollection<NotePresets.PortamentoPreset>? PortamentoPresets { get; private set; }
        public NotePresets.PortamentoPreset? ApplyPortamentoPreset {
            get => appliedPortamentoPreset;
            set => this.RaiseAndSetIfChanged(ref appliedPortamentoPreset, value);
        }
        [Reactive] public ObservableCollection<NotePresets.VibratoPreset>? VibratoPresets { get; private set; }
        public NotePresets.VibratoPreset? ApplyVibratoPreset {
            get => appliedVibratoPreset;
            set => this.RaiseAndSetIfChanged(ref appliedVibratoPreset, value);
        }
        private NotePresets.PortamentoPreset? appliedPortamentoPreset = NotePresets.Default.DefaultPortamento;
        private NotePresets.VibratoPreset? appliedVibratoPreset = NotePresets.Default.DefaultVibrato;

        public UVoicePart? Part;
        private HashSet<UNote> selectedNotes = new HashSet<UNote>();
        public List<NotePropertyExpViewModel> Expressions = new List<NotePropertyExpViewModel>();
        // Retained for callers that inspect the former flag; it no longer grants
        // permission to edit or owns any document undo group.
        public static bool PanelControlPressed { get; set; } = false;
        public static bool NoteLoading { get; set; } = false;

        public NotePropertiesViewModel() {
            try {
                PortamentoPresets = new ObservableCollection<NotePresets.PortamentoPreset>(NotePresets.Default.PortamentoPresets);
                VibratoPresets = new ObservableCollection<NotePresets.VibratoPreset>(NotePresets.Default.VibratoPresets);

                this.WhenAnyValue(vm => vm.ApplyPortamentoPreset)
                    .Skip(1)
                    .WhereNotNull()
                    .Subscribe(portamentoPreset => {
                        ApplyDiscreteInput(nameof(ApplyPortamentoPreset), edit => {
                            edit.ApplyParameter("PortamentoPreset", portamentoPreset);
                        });
                    }).DisposeWith(subscriptions);
                this.WhenAnyValue(vm => vm.ApplyVibratoPreset)
                    .Skip(1)
                    .WhereNotNull()
                    .Subscribe(vibratoPreset => {
                        ApplyDiscreteInput(nameof(ApplyVibratoPreset), edit => {
                            edit.ApplyParameter("VibratoLength", Math.Max(0, Math.Min(100, vibratoPreset.VibratoLength)));
                            edit.ApplyParameter("VibratoPeriod", Math.Max(5, Math.Min(500, vibratoPreset.VibratoPeriod)));
                            edit.ApplyParameter("VibratoDepth", Math.Max(5, Math.Min(200, vibratoPreset.VibratoDepth)));
                            edit.ApplyParameter("VibratoIn", Math.Max(0, Math.Min(100, vibratoPreset.VibratoIn)));
                            edit.ApplyParameter("VibratoOut", Math.Max(0, Math.Min(100, vibratoPreset.VibratoOut)));
                            edit.ApplyParameter("VibratoShift", Math.Max(0, Math.Min(100, vibratoPreset.VibratoShift)));
                            edit.ApplyParameter("VibratoDrift", Math.Max(-100, Math.Min(100, vibratoPreset.VibratoDrift)));
                            edit.ApplyParameter("VibratoVolLink", Math.Max(-100, Math.Min(100, vibratoPreset.VibratoVolLink)));
                        });
                    }).DisposeWith(subscriptions);
                this.WhenAnyValue(vm => vm.PitchCurveShape)
                    .Skip(1)
                    .Subscribe(shape => {
                        if (shape >= 0) ApplyDiscreteInput(nameof(PitchCurveShape), edit => edit.ApplyParameter("PitchCurveShape", shape));
                    }).DisposeWith(subscriptions);
                SelectPhonemizerCommand = ReactiveCommand.Create<string?>(name => {
                    ApplyDiscreteInput(nameof(PhonemizerOverride), edit => edit.ApplyParameter("PhonemizerOverride", name));
                });
                SelectPhonemizerCommand.DisposeWith(subscriptions);

                MessageBus.Current.Listen<NotesSelectionEvent>()
                    .Subscribe(e => affinity.Post(() => {
                        if (disposed) return;
                        CancelInputEdits();
                        selectionVersion++;
                    bool previousLoading = NoteLoading;
                    NoteLoading = true;
                    try {
                        selectedNotes.Clear();
                        selectedNotes.UnionWith(e.selectedNotes);
                        selectedNotes.UnionWith(e.tempSelectedNotes);
                        OnSelectNotes();
                    } finally { NoteLoading = previousLoading; }
                    })).DisposeWith(subscriptions);

                DocManager.Inst.AddSubscriber(this);
            } catch { Dispose(); throw; }
        }

        public void Dispose() {
            if (disposed) return;
            CancelInputEdits();
            discreteInputs.Clear();
            disposed = true;
            subscriptions.Dispose();
            DocManager.Inst.RemoveSubscriber(this);
            foreach (var expression in Expressions) expression.Dispose();
            Expressions.Clear();
            selectedNotes.Clear();
            Part = null;
        }

        // note -> panel
        private void OnSelectNotes(bool resetSelectionMetadata = true) {
            refreshDepth++;
            try { OnSelectNotesCore(resetSelectionMetadata); }
            finally { refreshDepth--; }
        }

        private void OnSelectNotesCore(bool resetSelectionMetadata) {
            this.RaisePropertyChanged(nameof(Title));
            RefreshPlaying();
            if (resetSelectionMetadata) {
                ApplyPortamentoPreset = null;
                ApplyVibratoPreset = null;
                PitchCurveShape = -1;
            }

            if (selectedNotes.Count > 0) {
                IsNoteSelected = true;
                var note = selectedNotes.First();
                IsPhonemizerEnabled = !note.lyric.StartsWith("+");
                if (!IsPhonemizerEnabled) {
                    PhonemizerOverride = ThemeManager.GetString("noteproperty.parent.phonemizer");
                } else {
                    PhonemizerOverride = note.PhonemizerOverride ?? "";
                }

                Lyric = note.lyric;
                Tone = MusicMath.GetToneName(note.tone);
                Tuning = note.tuning;
                SetTuningFontWeight();
                if (note.pitch.data.Count >= 2) {
                    PortamentoLength = note.pitch.data.Last().X - note.pitch.data.First().X;
                    PortamentoStart = note.pitch.data.First().X;
                } else {
                    PortamentoLength = NotePresets.Default.DefaultPortamento.PortamentoLength;
                    PortamentoStart = NotePresets.Default.DefaultPortamento.PortamentoStart;
                }
                VibratoEnable = note.vibrato.length == 0 ? false : true;
                VibratoLength = note.vibrato.length;
                VibratoPeriod = note.vibrato.period;
                VibratoDepth = note.vibrato.depth;
                VibratoIn = note.vibrato.@in;
                VibratoOut = note.vibrato.@out;
                VibratoShift = note.vibrato.shift;
                VibratoDrift = note.vibrato.drift;
                VibratoVolLink = note.vibrato.volLink;
            } else {
                IsNoteSelected = false;
                Lyric = string.Empty;
                Tone = string.Empty;
                Tuning = 0;
                PhonemizerOverride = "";
                SetTuningFontWeight();
                PortamentoLength = NotePresets.Default.DefaultPortamento.PortamentoLength;
                PortamentoStart = NotePresets.Default.DefaultPortamento.PortamentoStart;
                VibratoEnable = false;
                VibratoLength = NotePresets.Default.DefaultVibrato.VibratoLength;
                VibratoPeriod = NotePresets.Default.DefaultVibrato.VibratoPeriod;
                VibratoDepth = NotePresets.Default.DefaultVibrato.VibratoDepth;
                VibratoIn = NotePresets.Default.DefaultVibrato.VibratoIn;
                VibratoOut = NotePresets.Default.DefaultVibrato.VibratoOut;
                VibratoShift = NotePresets.Default.DefaultVibrato.VibratoShift;
                VibratoDrift = NotePresets.Default.DefaultVibrato.VibratoDrift;
                VibratoVolLink = NotePresets.Default.DefaultVibrato.VibratoVolLink;
            }
            if (resetSelectionMetadata) {
                AutoVibratoNoteLength = NotePresets.Default.AutoVibratoNoteDuration;
                AutoVibratoToggle = NotePresets.Default.AutoVibratoToggle;
            }

            AttachExpressions();
        }

        public void LoadPart(UPart? part) {
            if (disposed) return;
            CancelInputEdits();
            selectionVersion++;
            foreach (var expression in Expressions) expression.Dispose();
            Expressions.Clear();
            VocalEngine = null;
            CanResetPerformance = false;
            if (part is UVoicePart && DocManager.Inst.Project.parts.Contains(part) &&
                part.trackNo >= 0 && part.trackNo < DocManager.Inst.Project.tracks.Count) {
                this.Part = part as UVoicePart;
                selectedNotes.RemoveWhere(note => !this.Part!.notes.Contains(note));
                IsNoteSelected = selectedNotes.Count > 0;
                var track = DocManager.Inst.Project.tracks[part.trackNo];
                IsInstrument = track.IsInstrument;
                UsesSinger = track.UsesSinger;
                VocalEngine = UsesSinger ? (track.Singer as UTVSinger)?.Capabilities : null;
                foreach (var descriptor in UsesSinger ? track.GetSupportedExps(DocManager.Inst.Project) : []) {
                    if (descriptor.type is UExpressionType.Numerical or UExpressionType.Options) {
                        var viewModel = new NotePropertyExpViewModel(descriptor, this);
                        if (descriptor.abbr == Ustx.CLR) {
                            if (track.VoiceColorExp != null && track.VoiceColorExp.options.Length > 0) {
                                viewModel.Options.Clear();
                                Array.ForEach(track.VoiceColorExp.options, opt => viewModel.Options.Add(opt));
                            }
                        }
                        Expressions.Add(viewModel);
                    }
                }
                AttachExpressions();
                if (ShowPhonemizer) RefreshPhonemizers();
            } else {
                IsInstrument = false;
                UsesSinger = true;
                this.Part = null;
                selectedNotes.Clear();
                IsNoteSelected = false;
            }
            RefreshPlaying();
            this.RaisePropertyChanged(nameof(ShowPhonemizer));
            this.RaisePropertyChanged(nameof(IsVocal));
            this.RaisePropertyChanged(nameof(Title));
        }

        internal void ResetPerformance() {
            if (!CanResetPerformance || !IsVocal || disposed || IsRefreshingInputs || NoteLoading) return;
            using (var edit = BeginInputEdit()) {
                foreach (var expression in Expressions.Where(e => e.IsVocal && e.HasValue)) {
                    if (!edit.ApplyExpression(expression, null)) break;
                }
            }
            RefreshInputs();
        }

        private string GetPhonemizerDisplayName(string? targetId) {
            if (string.IsNullOrEmpty(targetId)) return "Default";
            var factory = OpenUtau.Api.PhonemizerFactory.GetAll().FirstOrDefault(f =>
                f.name == targetId || f.Id == targetId || f.type.Name == targetId);

            if (factory == null) return targetId;
            string displayName = !string.IsNullOrEmpty(factory.tag) ? factory.tag : factory.language;
            return !string.IsNullOrEmpty(displayName) ? displayName : factory.ToString();
        }

        public void RefreshPhonemizers() {
            if (disposed) return;
            var items = new List<MenuItemViewModel>();

            string defaultHeader = "Default";
            if (Part != null) {
                var track = DocManager.Inst.Project.tracks[Part.trackNo];
                string trackId = track.Phonemizer.Id ?? "";
                defaultHeader = $"Default ({GetPhonemizerDisplayName(trackId)})";
            }
            items.Add(new MenuItemViewModel() {
                Header = defaultHeader,
                Command = SelectPhonemizerCommand,
                CommandParameter = null
            });

            items.Add(new MenuItemViewModel() { Header = "-", Height = 1 });
            items.AddRange(Preferences.Default.RecentPhonemizers
                .Select(name => PhonemizerFactory.Get(name))
                .OfType<PhonemizerFactory>()
                .OrderBy(factory => factory.tag)
                .Select(factory => new MenuItemViewModel() {
                    Header = factory.ToString(),
                    Command = SelectPhonemizerCommand,
                    CommandParameter = factory.name,
                }));

            items.Add(new MenuItemViewModel() {
                Header = $"{ThemeManager.GetString("tracks.more")} ...",
                Items = PhonemizerFactory.GetAll().GroupBy(factory => factory.language)
                .OrderBy(group => group.Key)
                .Select(group => new MenuItemViewModel() {
                    Header = GetPhonemizerGroupHeader(group.Key),
                    Items = group.Select(factory => new MenuItemViewModel() {
                        Header = factory.ToString(),
                        Command = SelectPhonemizerCommand,
                        CommandParameter = factory.name,
                    }).ToArray(),
                }).ToArray()
            });

            PhonemizerMenuItems = items;
        }

        public string GetPhonemizerGroupHeader(string key) {
            if (string.IsNullOrEmpty(key)) return "General";
            if (ThemeManager.TryGetString($"languages.{key.ToLowerInvariant()}", out var value)) {
                return $"{key}: {value}";
            }
            return key;
        }

        private void AttachExpressions() {
            if (Expressions.Count > 0) {
                if (selectedNotes.Count > 0) {
                    var note = selectedNotes.First();

                    foreach (NotePropertyExpViewModel exp in Expressions) {
                        exp.IsNoteSelected = true;
                        var phonemeExpression = note.phonemeExpressions.FirstOrDefault(e =>
                            e.abbr == exp.abbr && (e.index == 0 || exp.IsVocal && e.index == null));
                        if (phonemeExpression != null) {
                            if (exp.IsNumerical) {
                                exp.Value = phonemeExpression.value;
                            } else if (exp.IsOptions) {
                                exp.DisplayOption((int)phonemeExpression.value);
                            }
                            exp.HasValue = true;
                        } else {
                            if (exp.IsNumerical) {
                                exp.Value = exp.defaultValue;
                            } else if (exp.IsOptions) {
                                exp.DisplayOption((int)exp.defaultValue);
                            }

                            if (selectedNotes.Any(note => note.phonemeExpressions.FirstOrDefault(e => e.abbr == exp.abbr) != null)) {
                                exp.HasValue = true;
                            } else {
                                exp.HasValue = false;
                            }
                        }
                    }
                } else {
                    foreach (NotePropertyExpViewModel exp in Expressions) {
                        exp.IsNoteSelected = false;
                        exp.HasValue = false;
                        if (exp.IsNumerical) {
                            exp.Value = exp.defaultValue;
                        } else if (exp.IsOptions) {
                            exp.DisplayOption((int)exp.defaultValue);
                        }
                    }
                }
            }
            CanResetPerformance = IsVocal && Expressions.Any(e => e.IsVocal && e.HasValue);
        }

        #region ICmdSubscriber
        public void OnNext(UCommand cmd, bool isUndo) {
            if (disposed) return;
            affinity.Post(() => {
                if (disposed) return;
                refreshDepth++;
                try { OnNextCore(cmd, isUndo); }
                finally { refreshDepth--; }
            });
        }

        void OnNextCore(UCommand cmd, bool isUndo) {
            if (cmd is LoadPartNotification notification) {
                LoadPart(notification.part);
                return;
            }
            if (cmd is LoadProjectNotification) {
                selectedNotes.Clear();
                LoadPart(null);
                return;
            }
            var note = selectedNotes.FirstOrDefault();
            if (cmd is TrackChangePhonemizerCommand or PackagesChangedNotification) {
                RefreshPhonemizers();
                this.RaisePropertyChanged(nameof(PhonemizerOverrideText));
            }
            if (note == null) { return; }

            if (cmd is IRestoredNoteEdit restored && restored.AffectedPart == Part) {
                RefreshInputs();
                return;
            }
            if (cmd is SetNotePerformanceCommand or ResizeNoteCommand) {
                if (((NoteCommand)cmd).Part == Part) RefreshPlaying();
                return;
            }
            if (cmd is NoteCommand) {
                if (cmd is ChangeNoteLyricCommand) {
                    Lyric = note.lyric;
                    this.RaisePropertyChanged(nameof(Lyric));
                } else if (cmd is MoveNoteCommand) {
                    Tone = MusicMath.GetToneName(note.tone);
                    this.RaisePropertyChanged(nameof(Tone));
                } else if (cmd is ChangeNoteTuningCommand) {
                    Tuning = note.tuning;
                    SetTuningFontWeight();
                    this.RaisePropertyChanged(nameof(Tuning));
                    this.RaisePropertyChanged(nameof(TuningFontWeight));
                } else if (cmd is VibratoCommand) {
                    if (cmd is VibratoLengthCommand || cmd is SetVibratoCommand) {
                        if (note.vibrato.length > 0) {
                            VibratoEnable = true;
                        } else {
                            VibratoEnable = false;
                        }
                        VibratoLength = note.vibrato.length;
                        this.RaisePropertyChanged(nameof(VibratoEnable));
                        this.RaisePropertyChanged(nameof(VibratoLength));
                    }
                    if (cmd is VibratoFadeInCommand or VibratoFadeOutCommand or SetVibratoCommand) {
                        VibratoIn = note.vibrato.@in;
                        this.RaisePropertyChanged(nameof(VibratoIn));
                        VibratoOut = note.vibrato.@out;
                        this.RaisePropertyChanged(nameof(VibratoOut));
                    }
                    if (cmd is VibratoDepthCommand || cmd is SetVibratoCommand) {
                        VibratoDepth = note.vibrato.depth;
                        this.RaisePropertyChanged(nameof(VibratoDepth));
                    }
                    if (cmd is VibratoPeriodCommand || cmd is SetVibratoCommand) {
                        VibratoPeriod = note.vibrato.period;
                        this.RaisePropertyChanged(nameof(VibratoPeriod));
                    }
                    if (cmd is VibratoShiftCommand || cmd is SetVibratoCommand) {
                        VibratoShift = note.vibrato.shift;
                        this.RaisePropertyChanged(nameof(VibratoShift));
                    }
                    if (cmd is VibratoDriftCommand || cmd is SetVibratoCommand) {
                        VibratoDrift = note.vibrato.drift;
                        this.RaisePropertyChanged(nameof(VibratoDrift));
                    }
                    if (cmd is VibratoVolumeLinkCommand || cmd is SetVibratoCommand) {
                        VibratoVolLink = note.vibrato.volLink;
                        this.RaisePropertyChanged(nameof(VibratoVolLink));
                    }
                } else if (cmd is ChangeNotePhonemizerCommand) {
                    PhonemizerOverride = note.PhonemizerOverride ?? "";
                    if (Part != null) {
                        DocManager.Inst.Project.Validate(new ValidateOptions { Part = Part });
                    }
                }
            } else if (cmd is ExpCommand) {
                if (cmd is PitchExpCommand) {
                    if (note.pitch.data.Count >= 2) {
                        PortamentoLength = note.pitch.data.Last().X - note.pitch.data.First().X;
                        PortamentoStart = note.pitch.data.First().X;
                    } else {
                        PortamentoLength = NotePresets.Default.DefaultPortamento.PortamentoLength;
                        PortamentoStart = NotePresets.Default.DefaultPortamento.PortamentoStart;
                    }
                    this.RaisePropertyChanged(nameof(PortamentoLength));
                    this.RaisePropertyChanged(nameof(PortamentoStart));
                } else if (cmd is SetNoteExpressionCommand or SetNotesSameExpressionCommand or SetPhonemeExpressionCommand or ResetExpressionsCommand ||
                        cmd is ExpCommand { Key: string key } && VocalEngine?.NoteKeys.Contains(key) == true) {
                    AttachExpressions();
                }
            } else if (cmd is NotePresetChangedNotification) {
                PortamentoPresets = new ObservableCollection<NotePresets.PortamentoPreset>(NotePresets.Default.PortamentoPresets);
                VibratoPresets = new ObservableCollection<NotePresets.VibratoPreset>(NotePresets.Default.VibratoPresets);
            }
        }
        #endregion

        private void SetTuningFontWeight() {
            if (selectedNotes.Any(note => note.tuning != 0)) {
                TuningFontWeight = FontWeight.Bold;
            } else {
                TuningFontWeight = FontWeight.Normal;
            }
        }

        private float ParseValue(object? obj, string tag, float min, float max, float defaultValue) {
            if (obj != null && (obj is float f || float.TryParse(obj.ToString(), out f))) {
                if (tag.EndsWith("_TextBox")) {
                    return f;
                }
                return Math.Clamp(f, min, max);
            }
            return defaultValue;
        }

        // panel -> note
        void SetNoteParams(string tag, object? obj) {
            if (disposed) return;
            if (activeInput?.IsCurrent == true && Part != null && selectedNotes.Count > 0) {
                if (tag == "Lyric") {
                    if (obj is string s && !string.IsNullOrEmpty(s)) {
                        foreach (UNote note in selectedNotes) {
                            ExecuteEditCommand(new ChangeNoteLyricCommand(Part, note, s));
                        }
                    } else {
                        var note = selectedNotes.FirstOrDefault();
                        Lyric = note != null ? note.lyric : string.Empty;
                        this.RaisePropertyChanged(nameof(Lyric));
                    }
                } else if (tag == "PhonemizerOverride") {
                    string? newOverride = obj as string;
                    if (string.IsNullOrEmpty(newOverride)) {
                        newOverride = null;
                    }

                    foreach (UNote note in selectedNotes) {
                        if (note.PhonemizerOverride != newOverride) {
                            ExecuteEditCommand(new ChangeNotePhonemizerCommand(Part, note, newOverride));
                        }
                    }
                } else if (tag == "Tone") {
                    try {
                        if (obj is string s && !string.IsNullOrEmpty(s)) {
                            int tone = MusicMath.NameToTone(s);

                            if ((s.StartsWith("+") || s.StartsWith("-")) && int.TryParse(s, out int i) && i != 0) {
                                foreach (UNote note in selectedNotes) {
                                    ExecuteEditCommand(new MoveNoteCommand(Part, note, 0, i));
                                }
                            } else if (tone >= 0) {
                                foreach (UNote note in selectedNotes) {
                                    ExecuteEditCommand(new MoveNoteCommand(Part, note, 0, tone - note.tone));
                                }
                            } else {
                                throw new FormatException();
                            }
                        } else {
                            throw new FormatException();
                        }
                    } catch {
                        var note = selectedNotes.FirstOrDefault();
                        Tone = note != null ? MusicMath.GetToneName(note.tone) : string.Empty;
                        this.RaisePropertyChanged(nameof(Tone));
                    }
                } else if (tag == "Tuning") {
                    int value;
                    if (obj != null && (obj is int i || int.TryParse(obj.ToString(), out i)) && i >= -100 && i <= 100) {
                        value = i;
                    } else {
                        value = 0;
                    }
                    foreach (UNote note in selectedNotes) {
                        ExecuteEditCommand(new ChangeNoteTuningCommand(Part, note, value));
                    }
                } else if (tag == "PortamentoLength" || tag == "PortamentoLength_TextBox") {
                    PortamentoLength = ParseValue(obj, tag, 2, 320, NotePresets.Default.DefaultPortamento.PortamentoLength);
                    foreach (var note in selectedNotes) {
                        if (note.pitch.data.Count < 2) {
                            continue;
                        }
                        var firstPoint = note.pitch.data.First();
                        var oldPortamentoLength = note.pitch.data.Last().X - firstPoint.X;
                        if (oldPortamentoLength <= 0) {
                            continue;
                        }
                        var scale = PortamentoLength / oldPortamentoLength;
                        foreach (var pitchPoint in note.pitch.data.Skip(1)) {
                            var newX = firstPoint.X + (pitchPoint.X - firstPoint.X) * scale;
                            var deltaX = newX - pitchPoint.X;
                            if (deltaX != 0) {
                                ExecuteEditCommand(new MovePitchPointCommand(Part, pitchPoint, deltaX, 0));
                            }
                        }
                    }
                } else if (tag == "PortamentoStart" || tag == "PortamentoStart_TextBox") {
                    var oldPortamentoStart = selectedNotes.FirstOrDefault()?.pitch.data.FirstOrDefault()?.X
                        ?? NotePresets.Default.DefaultPortamento.PortamentoStart;
                    PortamentoStart = ParseValue(obj, tag, -200, 200, NotePresets.Default.DefaultPortamento.PortamentoStart);
                    var deltaX = PortamentoStart - oldPortamentoStart;
                    if (deltaX != 0) {
                        foreach (var note in selectedNotes) {
                            foreach (var pitchPoint in note.pitch.data) {
                                ExecuteEditCommand(new MovePitchPointCommand(Part, pitchPoint, deltaX, 0));
                            }
                        }
                    }
                } else if (tag == "PortamentoPreset" && obj is NotePresets.PortamentoPreset preset) {
                    PortamentoStart = preset.PortamentoStart;
                    PortamentoLength = preset.PortamentoLength;
                    foreach (var note in selectedNotes) {
                        ExecuteEditCommand(new SetPitchPointsCommand(Part, note, CreatePitchFromPreset(preset)));
                    }
                } else if (tag == "PitchCurveShape") {
                    if (obj != null && (obj is int value || int.TryParse(obj.ToString(), out value)) && Enum.IsDefined(typeof(PitchPointShape), value)) {
                        ExecuteEditCommand(new SetPitchPointShapeCommand(Part, selectedNotes, (PitchPointShape)value));
                    }
                } else if (tag == "VibratoLength") {
                    float value;
                    if (obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= 0 && f <= 100) {
                        value = f;
                    } else {
                        value = NotePresets.Default.DefaultVibrato.VibratoLength;
                    }
                    UNote first = selectedNotes.First();
                    foreach (UNote note in selectedNotes) {
                        if (note != first && AutoVibratoToggle && note.duration < AutoVibratoNoteLength) {
                            if (note.vibrato.length != 0) {
                                ExecuteEditCommand(new VibratoLengthCommand(Part, note, 0));
                            }
                        } else {
                            ExecuteEditCommand(new VibratoLengthCommand(Part, note, value));
                        }
                    }
                    if (first.vibrato.length > 0) {
                        VibratoEnable = true;
                    } else {
                        VibratoEnable = false;
                    }
                } else if (tag == "VibratoPeriod") {
                    float value;
                    if (obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= 5 && f <= 500) {
                        value = f;
                    } else {
                        value = NotePresets.Default.DefaultVibrato.VibratoPeriod;
                    }
                    foreach (UNote note in selectedNotes) {
                        ExecuteEditCommand(new VibratoPeriodCommand(Part, note, value));
                    }
                } else if (tag == "VibratoDepth") {
                    float value;
                    if (obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= 5 && f <= 200) {
                        value = f;
                    } else {
                        value = NotePresets.Default.DefaultVibrato.VibratoDepth;
                    }
                    foreach (UNote note in selectedNotes) {
                        ExecuteEditCommand(new VibratoDepthCommand(Part, note, value));
                    }
                } else if (tag == "VibratoIn") {
                    float value;
                    if (obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= 0 && f <= 100) {
                        value = f;
                    } else {
                        value = NotePresets.Default.DefaultVibrato.VibratoIn;
                    }
                    foreach (UNote note in selectedNotes) {
                        ExecuteEditCommand(new VibratoFadeInCommand(Part, note, value));
                    }
                } else if (tag == "VibratoOut") {
                    float value;
                    if (obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= 0 && f <= 100) {
                        value = f;
                    } else {
                        value = NotePresets.Default.DefaultVibrato.VibratoOut;
                    }
                    foreach (UNote note in selectedNotes) {
                        ExecuteEditCommand(new VibratoFadeOutCommand(Part, note, value));
                    }
                } else if (tag == "VibratoShift") {
                    float value;
                    if (obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= 0 && f <= 100) {
                        value = f;
                    } else {
                        value = NotePresets.Default.DefaultVibrato.VibratoShift;
                    }
                    foreach (UNote note in selectedNotes) {
                        ExecuteEditCommand(new VibratoShiftCommand(Part, note, value));
                    }
                } else if (tag == "VibratoDrift") {
                    float value;
                    if (obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= -100 && f <= 100) {
                        value = f;
                    } else {
                        value = NotePresets.Default.DefaultVibrato.VibratoDrift;
                    }
                    foreach (UNote note in selectedNotes) {
                        ExecuteEditCommand(new VibratoDriftCommand(Part, note, value));
                    }
                } else if (tag == "VibratoVolLink") {
                    float value;
                    if (obj != null && (obj is float f || float.TryParse(obj.ToString(), out f)) && f >= -100 && f <= 100) {
                        value = f;
                    } else {
                        value = NotePresets.Default.DefaultVibrato.VibratoVolLink;
                    }
                    foreach (UNote note in selectedNotes) {
                        ExecuteEditCommand(new VibratoVolumeLinkCommand(Part, note, value));
                    }
                }
            }
        }
        public void SetVibratoEnable() {
            if (disposed || IsRefreshingInputs || NoteLoading) return;
            using (var edit = new NotePropertyEditSession(this, "command.vibrato.edit")) edit.ToggleVibrato();
            RefreshInputs();
            this.RaisePropertyChanged(nameof(VibratoEnable));
        }
        internal NotePropertyEditSession BeginInputEdit() => new(this);

        internal void CancelInputEdits() {
            foreach (var session in inputSessions.ToArray()) session.Dispose();
        }

        void ExecuteEditCommand(UCommand command) {
            activeInput?.Execute(command);
        }

        internal NotePropertyEditSession BeginDiscreteInput(string input) {
            EndDiscreteInput(input);
            var nameKey = input == nameof(ApplyVibratoPreset) ? "command.vibrato.edit" :
                input == nameof(PhonemizerOverride) ? "command.property.edit" : "command.pitch.editpoint";
            var edit = new NotePropertyEditSession(this, nameKey);
            discreteInputs[input] = edit;
            return edit;
        }

        internal void EndDiscreteInput(string input, NotePropertyEditSession? expected = null) {
            if (!discreteInputs.TryGetValue(input, out var edit) || expected != null && !ReferenceEquals(expected, edit)) return;
            discreteInputs.Remove(input);
            edit.Dispose();
        }

        internal void EndDiscreteInputs() {
            foreach (var input in discreteInputs.Keys.ToArray()) EndDiscreteInput(input);
        }

        void ApplyDiscreteInput(string input, Action<NotePropertyEditSession> apply) {
            if (disposed || IsRefreshingInputs || NoteLoading) return;
            if (discreteInputs.TryGetValue(input, out var edit) && edit.IsCurrent) {
                apply(edit);
            } else {
                // A stale popup must not make the newly selected note appear to have
                // received a preset which was rejected by its captured session.
                refreshDepth++;
                try {
                    if (input == nameof(ApplyPortamentoPreset)) ApplyPortamentoPreset = null;
                    else if (input == nameof(ApplyVibratoPreset)) ApplyVibratoPreset = null;
                    else if (input == nameof(PitchCurveShape)) PitchCurveShape = -1;
                } finally { refreshDepth--; }
            }
            RefreshInputs();
        }

        internal sealed class NotePropertyEditSession : IDisposable {
            readonly NotePropertiesViewModel owner;
            readonly UProject project;
            readonly UVoicePart? part;
            readonly UTrack? track;
            readonly UNote[] notes;
            readonly int selectionVersion;
            readonly DocumentEditGesture gesture;

            internal NotePropertyEditSession(NotePropertiesViewModel owner, string nameKey = "command.property.edit") {
                this.owner = owner;
                project = DocManager.Inst.Project;
                part = owner.Part;
                track = part != null && part.trackNo >= 0 && part.trackNo < project.tracks.Count
                    ? project.tracks[part.trackNo] : null;
                notes = owner.selectedNotes.ToArray();
                selectionVersion = owner.selectionVersion;
                gesture = new DocumentEditGesture(project, nameKey);
                owner.inputSessions.Add(this);
            }

            internal bool IsCurrent => gesture.CanExecute && !owner.disposed && part != null && track != null &&
                ReferenceEquals(part, owner.Part) && selectionVersion == owner.selectionVersion &&
                project.parts.Contains(part) && part.trackNo >= 0 && part.trackNo < project.tracks.Count &&
                ReferenceEquals(project.tracks[part.trackNo], track) && notes.Length > 0 &&
                owner.selectedNotes.SetEquals(notes) && notes.All(part.notes.Contains);

            internal bool Execute(UCommand command) => IsCurrent && gesture.Execute(command);

            internal bool ApplyExpression(NotePropertyExpViewModel expression, object? input) {
                if (!IsCurrent || expression.IsDisposed || !ReferenceEquals(expression.parentViewmodel, owner) ||
                    !expression.TryParseNumerical(input, out var value)) return false;
                return ApplyExpressionValue(expression, value, useCustomDefault: true);
            }

            internal bool ApplyOption(NotePropertyExpViewModel expression, int index) {
                if (!IsCurrent || owner.IsRefreshingInputs || NoteLoading || expression.IsDisposed ||
                    !ReferenceEquals(expression.parentViewmodel, owner) || !expression.IsOptions ||
                    index < 0 || index >= expression.Options.Count) return false;
                return ApplyExpressionValue(expression, expression.OptionValue(index), useCustomDefault: false);
            }

            bool ApplyExpressionValue(NotePropertyExpViewModel expression, float? value, bool useCustomDefault) {
                var targetTrack = track!;
                if (targetTrack.TryGetExpDescriptor(project, expression.abbr, out var descriptor) &&
                    (useCustomDefault ? descriptor.CustomDefaultValue : descriptor.defaultValue) == value)
                    value = null;
                if (notes.All(note => {
                    var oldValues = note.GetExpressionNoteHas(project, targetTrack, expression.abbr);
                    if (oldValues.Length != 0) return oldValues.All(old => old == value);
                    var stored = note.phonemeExpressions.Where(e => e.abbr == expression.abbr);
                    return value == null ? !stored.Any() : stored.Any(e => e.index == 0 && e.value == value)
                        && stored.All(e => e.value == value);
                }))
                    return true;
                return Execute(new SetNotesSameExpressionCommand(project, targetTrack, part!, notes, expression.abbr, value));
            }

            bool ApplyPlaying(string tag, object? input) {
                if (track?.IsInstrument != true || part == null) return false;
                int value;
                if (input == null) {
                    value = tag switch { nameof(MidiChannel) => 1, nameof(MidiVelocity) => 100, _ => 0 };
                } else if (input is float or double) {
                    double raw = Convert.ToDouble(input);
                    if (!double.IsFinite(raw) || raw < 0 || raw > int.MaxValue) return false;
                    value = (int)Math.Round(raw);
                } else if (!int.TryParse(input.ToString(), out value)) return false;
                if (tag == nameof(LengthTicks)) {
                    if (value < 1 || notes.Any(n => (long)n.position + part.position + value + project.resolution * 4L > int.MaxValue))
                        return false;
                    foreach (var durations in notes.Where(n => n.duration != value).GroupBy(n => n.duration)) {
                        if (!Execute(new ResizeNoteCommand(part, durations.OrderBy(n => n.position).ToList(), value - durations.Key)))
                            return false;
                    }
                    return true;
                }
                if (value < 0 || tag == nameof(MidiVelocity) && value is < 1 or > 127 ||
                    tag == nameof(MidiChannel) && value is < 1 or > 16) return false;
                NotePerformance Change(NotePerformance p) => tag switch {
                    nameof(MidiVelocity) => p with { Velocity = value },
                    nameof(MidiChannel) => p with { Channel = value },
                    nameof(FadeInTicks) => p with { FadeInTicks = value },
                    nameof(FadeOutTicks) => p with { FadeOutTicks = value },
                    _ => p
                };
                var changed = notes.Where(n => n.Playing != Change(n.Playing)).ToArray();
                return changed.Length == 0 || Execute(new SetNotePerformanceCommand(part, changed, Change));
            }

            internal bool ApplyParameter(string tag, object? input) {
                if (!IsCurrent || owner.IsRefreshingInputs || NoteLoading) return false;
                if (tag is nameof(MidiChannel) or nameof(MidiVelocity) or nameof(FadeInTicks) or nameof(FadeOutTicks) or nameof(LengthTicks))
                    return ApplyPlaying(tag, input);
                if (track?.UsesSinger == false && tag != nameof(Tone)) return false;
                if (tag != "Lyric" && tag != "Tone" && tag != "PhonemizerOverride" && tag != "PortamentoPreset" && input != null &&
                    !string.IsNullOrWhiteSpace(input.ToString()) &&
                    (!float.TryParse(input.ToString(), out var number) || !float.IsFinite(number))) return false;
                var previous = owner.activeInput;
                owner.activeInput = this;
                try { owner.SetNoteParams(tag, input); }
                finally { owner.activeInput = previous; }
                return true;
            }

            internal bool ToggleVibrato() {
                if (!IsCurrent || owner.IsRefreshingInputs || NoteLoading) return false;
                bool enabled = owner.VibratoEnable;
                bool auto = owner.AutoVibratoToggle;
                float threshold = owner.AutoVibratoNoteLength;
                foreach (var note in notes) {
                    float length = enabled || note != notes[0] && auto && note.duration < threshold
                        ? 0 : NotePresets.Default.DefaultVibrato.VibratoLength;
                    if (note.vibrato.length != length && !Execute(new VibratoLengthCommand(part!, note, length))) return false;
                }
                return true;
            }

            public void Dispose() {
                gesture.Dispose();
                owner.inputSessions.Remove(this);
            }
        }

        internal void RefreshInputs() { if (!disposed) OnSelectNotes(resetSelectionMetadata: false); }

        // presets
        public static UPitch CreatePitchFromPreset(NotePresets.PortamentoPreset preset) {
            var pitch = new UPitch();
            if (preset.PitchPoints?.Count >= 2) {
                foreach (var point in preset.PitchPoints) pitch.AddPoint(point.Clone());
            } else {
                var shape = NotePresets.Default.DefaultPitchShape;
                pitch.AddPoint(new PitchPoint(preset.PortamentoStart, 0, shape));
                pitch.AddPoint(new PitchPoint(preset.PortamentoStart + preset.PortamentoLength, 0, shape));
            }
            return pitch;
        }
        public void SavePortamentoPreset(string name) {
            if (disposed) return;
            if (string.IsNullOrEmpty(name)) {
                return;
            }
            var note = selectedNotes.FirstOrDefault();
            NotePresets.Default.PortamentoPresets.Add(note?.pitch.data.Count > 2
                ? new NotePresets.PortamentoPreset(name, note.pitch.data)
                : new NotePresets.PortamentoPreset(name, (int)PortamentoLength, (int)PortamentoStart));
            NotePresets.Save();
            PortamentoPresets = new ObservableCollection<NotePresets.PortamentoPreset>(NotePresets.Default.PortamentoPresets);
        }
        public void RemoveAppliedPortamentoPreset() {
            if (disposed) return;
            if (appliedPortamentoPreset == null) {
                return;
            }
            NotePresets.Default.PortamentoPresets.Remove(appliedPortamentoPreset);
            NotePresets.Save();
            PortamentoPresets = new ObservableCollection<NotePresets.PortamentoPreset>(NotePresets.Default.PortamentoPresets);
        }
        public void SaveVibratoPreset(string name) {
            if (disposed) return;
            if (string.IsNullOrEmpty(name)) {
                return;
            }
            NotePresets.Default.VibratoPresets.Add(new NotePresets.VibratoPreset(name, VibratoLength, VibratoPeriod, VibratoDepth, VibratoIn, VibratoOut, VibratoShift, VibratoDrift, VibratoVolLink));
            NotePresets.Save();
            VibratoPresets = new ObservableCollection<NotePresets.VibratoPreset>(NotePresets.Default.VibratoPresets);
        }
        public void RemoveAppliedVibratoPreset() {
            if (disposed) return;
            if (appliedVibratoPreset == null) {
                return;
            }
            NotePresets.Default.VibratoPresets.Remove(appliedVibratoPreset);
            NotePresets.Save();
            VibratoPresets = new ObservableCollection<NotePresets.VibratoPreset>(NotePresets.Default.VibratoPresets);
        }
    }

    public class NotePropertyExpViewModel : ViewModelBase, IDisposable {
        readonly CompositeDisposable subscriptions = new();
        NotePropertiesViewModel.NotePropertyEditSession? optionEdit;
        public bool IsDisposed { get; private set; }
        public string Name { get; set; }
        public bool IsNumerical { get; set; } = false;
        public bool IsOptions { get; set; } = false;
        public float Min { get; set; }
        public float Max { get; set; }
        public ObservableCollection<string> Options { get; set; } = new ObservableCollection<string>();
        public string abbr;
        public bool IsVocal { get; }
        readonly int[]? optionValues;
        string[]? allOptions;
        [Reactive] public string? OptionPlaceholder { get; private set; }
        internal int OptionValue(int index) => optionValues == null ? index : optionValues[index];
        internal void DisplayOption(int value) {
            // A stored marker (e.g. 2.1 falsetto) must not silently become another style.
            if (optionValues == null) {
                bool missingVoice = IsVocal && abbr == "uvc" && (uint)value >= Options.Count;
                SelectedOption = missingVoice ? -1 : value;
                OptionPlaceholder = missingVoice
                    ? string.Format(ThemeManager.GetString("utvocal.unavailablevoice"), (long)value + 1) : null;
                return;
            }
            if (abbr == "uvl" && parentViewmodel.VocalEngine is { } engine) value = engine.DisplayLevel(value);
            SelectedOption = Array.IndexOf(optionValues, value);
            OptionPlaceholder = SelectedOption < 0 && allOptions != null && (uint)value < allOptions.Length
                ? string.Format(ThemeManager.GetString("utvocal.stored"), allOptions[value].TrimEnd(' ', '*'))
                : null;
        }
        public float defaultValue;

        [Reactive] public bool IsNoteSelected { get; set; } = false;
        [Reactive] public float Value { get; set; }
        [Reactive] public int SelectedOption { get; set; }
        [Reactive] public bool DropDownOpen { get; set; }
        [Reactive] public bool HasValue { get; set; } = false;
        [Reactive] public FontWeight NameFontWeight { get; set; }

        internal readonly NotePropertiesViewModel parentViewmodel;

        public NotePropertyExpViewModel(UExpressionDescriptor descriptor, NotePropertiesViewModel parent) {
            parentViewmodel = parent;
            IsVocal = parent.VocalEngine?.NoteKeys.Contains(descriptor.abbr) == true;
            Name = IsVocal && ThemeManager.TryGetString("utvocal." + descriptor.abbr, out var label)
                ? label : descriptor.name;
            defaultValue = descriptor.CustomDefaultValue;
            abbr = descriptor.abbr;
            if (descriptor.type == UExpressionType.Numerical) {
                IsNumerical = true;
                Max = descriptor.max;
                Min = descriptor.min;
                Value = defaultValue;
            } else if (descriptor.type == UExpressionType.Options) {
                IsOptions = true;
                var options = !IsVocal ? descriptor.options : descriptor.abbr switch {
                    "uvs"=>ThemeManager.GetString("utvocal.styles").Split('|'),
                    "uvl"=>ThemeManager.GetString("utvocal.levels").Split('|'),
                    "uvx" or "uvi"=>ThemeManager.GetString("utvocal.switch").Split('|'),
                    _=>descriptor.options,
                };
                if (options.Length != descriptor.options.Length) options = descriptor.options;
                if (IsVocal && descriptor.abbr is "uvs" or "uvl") {
                    optionValues = (descriptor.abbr == "uvs" ? parent.VocalEngine!.StyleIds : parent.VocalEngine!.LevelIds).ToArray();
                    allOptions = options;
                    foreach (int index in optionValues) Options.Add(options[index].TrimEnd(' ', '*'));
                } else {
                    foreach (var option in options) Options.Add(option);
                }
                DisplayOption((int)defaultValue);
            }

            if (IsOptions) {
                this.WhenAnyValue(vm => vm.SelectedOption)
                    .Subscribe(value => {
                        if (!IsDisposed && optionEdit != null && !parentViewmodel.IsRefreshingInputs && !NotePropertiesViewModel.NoteLoading) {
                            if (!optionEdit.ApplyOption(this, value)) RefreshInput();
                        }
                    }).DisposeWith(subscriptions);
            }

            this.WhenAnyValue(vm => vm.HasValue)
                .Subscribe(value => {
                    if (IsDisposed) return;
                    if (value) {
                        NameFontWeight = FontWeight.Bold;
                    } else {
                        NameFontWeight = FontWeight.Normal;
                    }
                }).DisposeWith(subscriptions);
        }

        internal bool TryParseNumerical(object? obj, out float? value) {
            value = null;
            if (obj == null || string.IsNullOrWhiteSpace(obj.ToString())) return true;
            if (!(obj is float f || float.TryParse(obj.ToString(), out f)) || !float.IsFinite(f) || f < Min || f > Max)
                return false;
            value = f;
            return true;
        }

        internal NotePropertiesViewModel.NotePropertyEditSession BeginInputEdit() => parentViewmodel.BeginInputEdit();

        internal void BeginOptionEdit() {
            EndOptionEdit();
            if (!IsDisposed && IsOptions) optionEdit = BeginInputEdit();
        }

        internal void EndOptionEdit() {
            var edit = optionEdit;
            optionEdit = null;
            edit?.Dispose();
        }

        internal void RefreshInput() => parentViewmodel.RefreshInputs();

        public void Dispose() {
            if (IsDisposed) return;
            IsDisposed = true;
            EndOptionEdit();
            subscriptions.Dispose();
        }

        public override string ToString() {
            return Name;
        }
    }
}
