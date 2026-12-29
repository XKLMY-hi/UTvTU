using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Serilog;

namespace OpenUtau.App.Views;

public partial class InstrumentDialog : WorkspaceToolView {
    internal UWavePart? CommittedPart { get; private set; }

    readonly UProject project;
    readonly UWavePart? previous;
    readonly (int Position, int Skip, int Trim) initialWindow;
    readonly UTrack? placeholder;
    readonly UTrack? destination;
    readonly UInstrumentClip? originalSound;
    readonly string? requestedUid;
    readonly OpenUtau.Core.Pipeline.DocRevision initialRevision;
    readonly InstrumentDraft draft;
    readonly int origin;
    readonly Dictionary<string, UInstrumentClip> sounds = new();
    readonly CancellationTokenSource lifetime = new();
    readonly SemaphoreSlim queue = new(1);
    readonly DispatcherTimer transport = new() { Interval = TimeSpan.FromMilliseconds(33) };
    readonly Stopwatch playback = new();
    VstPluginEntry? plugin;
    InstrumentAudition? session;
    CancellationTokenSource? rendering;
    bool busy, syncing, nativeEdited, soundChanged;
    Action? confirmed;
    double duration;

    static string Text(string key) => ThemeManager.GetString("instrument.panel." + key);

    public InstrumentDialog() : this(DocManager.Inst.Project, null) { }

    public InstrumentDialog(UProject project, UWavePart? selected, string? initialPluginUid = null,
            int? startTick = null, bool reuseInitialTrack = false, UTrack? destinationTrack = null,
            IReadOnlyList<UInstrumentNote>? initialNotes = null)
        : this(project, selected, initialPluginUid, startTick, VstPluginRegistry.Inst.Instruments,
            reuseInitialTrack, destinationTrack, initialNotes) { }

    internal InstrumentDialog(UProject project, UWavePart? selected, string? initialPluginUid, int? startTick,
            IReadOnlyList<VstPluginEntry> instruments, bool reuseInitialTrack = false, UTrack? destinationTrack = null,
            IReadOnlyList<UInstrumentNote>? initialNotes = null) {
        InitializeComponent();
        this.project = project;
        previous = selected;
        if (previous != null) initialWindow = (previous.position, previous.skip, previous.trim);
        destination = selected != null ? project.tracks.ElementAtOrDefault(selected.trackNo) : destinationTrack;
        if (reuseInitialTrack && selected == null && destination == null) {
            placeholder = InitialTrack(project);
            initialRevision = DocManager.Inst.Revision;
        }
        origin = selected == null ? Math.Max(0, startTick ?? 0) : selected.position - selected.skip;
        // Opening MIDI starts from an unmodified source. Dismissing it should not create a clip or an undo step.
        var baseline = previous?.instrument;
        if (baseline == null && initialNotes != null)
            baseline = new UInstrumentClip { Notes = initialNotes.ToList() };
        draft = new InstrumentDraft(baseline);
        originalSound = previous?.instrument ?? (destination == null ? null :
            InstrumentTrack.Template(project, destination, origin, initialPluginUid)?.instrument);
        if (originalSound is { } old) {
            var sound = old.Copy(previous == null);
            sound.Notes.Clear();
            sounds.Add(old.PluginUid, sound);
        }
        if (previous != null) {
            if (!previous.IsLiveInstrument) Freeze.Content = Text("refresh");
            ApplyLive.Content = Text(previous.IsLiveInstrument ? "applylive" : "unfreeze");
        } else Title = ThemeManager.GetString("studio.instrument.add");
        requestedUid = originalSound?.PluginUid ?? initialPluginUid;
        SetChoices(instruments);
        ScanInstruments.Click += async (_, _) => {
            if (WindowHost is not MainWindow main || busy || HasPlugin) return;
            await FollowScanAsync(main.ViewModel.PluginBrowser.RescanInBackgroundAsync(), () => VstPluginRegistry.Inst.Instruments);
        };
        Opened += async (_, _) => {
            if (WindowHost is MainWindow main && main.ViewModel.PluginBrowser.PendingScan is { } scan)
                await FollowScanAsync(scan, () => VstPluginRegistry.Inst.Instruments);
        };
        Plugins.SelectionChanged += (_, _) => SwitchPlugin();
        UpdateScope();
        ApplyScope.SelectionChanged += (_, _) => {
            if (ApplyScope.SelectedIndex > 0 && RelatedClips((InstrumentScope)ApplyScope.SelectedIndex).Count == 0)
                SetStatus(Text("emptylinked"));
            else ShowHint();
        };
        project.timeAxis.TickPosToBarBeat(Math.Max(0, origin), out int bar, out int beat, out _);
        OriginLabel.Text = string.Format(Text("playfrom"), bar + 1, beat + 1);
        Piano.Initialize(draft, project, origin);
        SetupDrums();
        ConfigureKeys();
        Piano.Edited += RefreshDraft;
        Piano.ViewChanged += UpdateScroll;
        Piano.PlayRequested += TogglePreview;
        Piano.KeyPlayed += PlayKey;
        SetupRecording();
        Timeline.ValueChanged += (_, _) => { if (!syncing) Piano.Scroll = Timeline.Value; };
        Quantize.SelectionChanged += (_, _) => {
            Piano.Snap = project.resolution / (Quantize.SelectedIndex switch {
                0 => 1, 1 => 2, 3 => 8, 4 => 3, 5 => 6, _ => 4,
            });
            UpdateScroll();
        };
        Fit.Click += (_, _) => Piano.Fit();
        Notes.BeginningEdit += (_, _) => draft.Begin();
        Notes.CellEditEnded += (_, args) => {
            if (args.EditAction == DataGridEditAction.Commit) draft.Commit();
            else draft.Revert();
            Dispatcher.UIThread.Post(() => { if (!IsClosed) RefreshDraft(); });
        };
        Notes.SelectionChanged += (_, _) => {
            if (syncing || !Notes.IsVisible) return;
            draft.Selection.Clear();
            draft.Selection.UnionWith(Notes.SelectedItems.OfType<UInstrumentNote>());
            Remove.IsEnabled = draft.Selection.Count > 0;
        };
        RollView.Click += (_, _) => SwitchView(true);
        ListView.Click += (_, _) => SwitchView(false);
        Add.Click += (_, _) => {
            if (!CommitGrid()) return;
            try {
                var note = draft.Add(project.resolution, Piano.InputChannel);
                RefreshDraft();
                Notes.ScrollIntoView(note, null);
            } catch (OverflowException ex) { ShowError(ex); }
              catch (ArgumentException ex) { ShowError(ex); }
        };
        Remove.Click += (_, _) => { if (Notes.CommitEdit()) { draft.Delete(); RefreshDraft(); } };
        UndoEdit.Click += (_, _) => Step(false);
        RedoEdit.Click += (_, _) => Step(true);
        Import.Click += (_, _) => TransferMidi(true);
        Export.Click += (_, _) => TransferMidi(false);
        EditPlugin.Click += (_, _) => EditSound();
        PreviewPlay.Click += (_, _) => TogglePreview();
        MixPreview.Click += (_, _) => ToggleMix();
        ApplyLive.Click += (_, _) => RequestLive();
        PreviewStop.Click += (_, _) => StopPreview();
        ResetSound.Click += (_, _) => Confirm(Text("keep"), Text("reset"), ResetPlugin);
        CancelButton.Click += (_, _) => RequestClose();
        KeepButton.Click += (_, _) => ContinueEditing();
        ConfirmButton.Click += (_, _) => {
            var action = confirmed;
            ContinueEditing();
            action?.Invoke();
        };
        Freeze.Click += (_, _) => RequestFreeze();
        transport.Tick += (_, _) => UpdateTransport();
        Closed += (_, _) => Shutdown();
        Opened += (_, _) => Dispatcher.UIThread.Post(() => {
            if (IsClosed) return;
            if (draft.Notes.Count > 0) Piano.Fit();
            if (Beats.IsVisible) Beats.Focus(); else Piano.Focus();
        });
        RefreshDraft();
        ShowHint();
    }

    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);
        if (e.Handled || busy || Recording || Confirmation.IsVisible || e.KeyModifiers != KeyModifiers.Control) return;
        if (e.Key == Key.Z || e.Key == Key.Y) {
            Step(e.Key == Key.Y);
            e.Handled = true;
        }
    }

    void Step(bool redo) {
        if (Notes.IsVisible && !Notes.CommitEdit()) return;
        if (redo) draft.Redo();
        else draft.Undo();
        RefreshDraft();
    }

    void UpdateScroll() {
        if (syncing) return;
        syncing = true;
        try {
            Timeline.Maximum = Piano.MaximumScroll;
            Timeline.ViewportSize = Piano.VisibleTicks;
            Timeline.SmallChange = Piano.Snap;
            Timeline.LargeChange = Math.Max(Piano.Snap, Piano.VisibleTicks * .8);
            Timeline.Value = Piano.Scroll;
        } finally { syncing = false; }
    }

    void RefreshDraft() {
        syncing = true;
        try {
            // The roll and table already share the same list. Only rebuild the
            // grid when it is shown, not on every pencil or selection gesture.
            if (Notes.IsVisible || Notes.ItemsSource == null) {
                Notes.ItemsSource = null;
                Notes.ItemsSource = draft.Notes;
            }
            if (Notes.IsVisible) {
                foreach (var item in draft.Selection) Notes.SelectedItems.Add(item);
            }
        } finally { syncing = false; }
        Remove.IsEnabled = draft.Selection.Count > 0;
        UndoEdit.IsEnabled = draft.CanUndo;
        RedoEdit.IsEnabled = draft.CanRedo;
        NoteCount.Text = string.Format(Text("count"), draft.Notes.Count);
        Export.IsEnabled = draft.Notes.Count > 0;
        RefreshDrums();
        UpdateButtons();
        Piano.UpdateView();
    }

    void SwitchView(bool roll) {
        if (roll && !CommitGrid()) return;
        if (Beats.IsVisible) HideDrums();
        RollTools.IsVisible = RollSurface.IsVisible = roll;
        ListTools.IsVisible = Notes.IsVisible = !roll;
        RollView.Classes.Set("primary", roll);
        if (RecordBar.IsVisible) ShowRecordBar(false);
        ListView.Classes.Set("primary", !roll);
        RefreshDraft();
        if (roll) {
            if (draft.Selection.FirstOrDefault() is { } note) Piano.Reveal(note);
            Piano.Focus();
        } else if (Notes.SelectedItem is UInstrumentNote note) Notes.ScrollIntoView(note, null);
        ShowHint();
    }

    bool CommitGrid() {
        if (Notes.IsVisible && !Notes.CommitEdit()) return false;
        int invalid = draft.InvalidIndex;
        if (invalid < 0) return true;
        SetStatus(string.Format(Text("invalid"), invalid + 1), true);
        return false;
    }

    void SetStatus(string message, bool error = false) {
        if (IsClosed) return;
        Status.Text = message;
        ToolTip.SetTip(Status, message);
        Status[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(error ? "Next.Warning" : "Next.StudioMuted");
    }

    void SetChoices(IReadOnlyList<VstPluginEntry> instruments) {
        var choices = StudioInstruments.Choices(instruments);
        // Never replace a missing patch with the first available instrument.
        plugin = requestedUid == null ? choices.FirstOrDefault() : choices.FirstOrDefault(p => p.Uid == requestedUid);
        syncing = true;
        try {
            Plugins.ItemsSource = choices;
            Plugins.SelectedItem = plugin;
        } finally { syncing = false; }
    }

    internal async Task FollowScanAsync(Task scan, Func<IReadOnlyList<VstPluginEntry>> results) {
        if (IsClosed) return;
        ScanInstruments.IsEnabled = false;
        if (plugin == null) SetStatus(ThemeManager.GetString("sidebar.effects.scanning"));
        try {
            await scan;
            if (IsClosed || busy) return;
            if (plugin == null) {
                RefreshMissingSound(results());
            } else {
                // Keep the current instance, patch and live audition intact when discovery
                // finishes while the musician is already editing a cached instrument.
                var choices = StudioInstruments.Choices(results(), plugin);
                syncing = true;
                try {
                    Plugins.ItemsSource = choices;
                    Plugins.SelectedItem = plugin;
                } finally { syncing = false; }
            }
        } catch (Exception e) {
            if (!IsClosed) ShowError(e);
        } finally {
            if (!IsClosed) ScanInstruments.IsEnabled = true;
        }
    }

    internal void RefreshMissingSound(IReadOnlyList<VstPluginEntry> instruments) {
        if (IsClosed || plugin != null || busy) return;
        SetChoices(instruments);
        ConfigureKeys();
        UpdateScope();
        ShowHint();
        UpdateButtons();
    }

    void ConfigureKeys() {
        bool kit = plugin?.Uid == BuiltinInstruments.Drums;
        Piano.SetKeyboardBase(kit || plugin?.Uid == BuiltinInstruments.Bass ? 36 : 60);
        Piano.InputChannel = kit ? DrumPattern.Channel : 1;
        StepView.IsVisible = kit || HasPlugin;
        if (kit && (draft.Notes.Count == 0 || draft.Notes.Any(n => n.Channel == DrumPattern.Channel))) ShowDrums();
        else if (Beats.IsVisible && !StepView.IsVisible) SwitchView(true);
    }

    void ShowHint() {
        if (plugin == null) {
            SetStatus(previous?.instrument != null ? Text("missingSound") :
                ThemeManager.GetString("instrument.scan"), true);
        } else if (mixCancellation != null) SetStatus(Text("playingmix"));
        else if (playback.IsRunning) SetStatus(Text("monitor"));
        else if (RecordBar.IsVisible) SetStatus(Text("recordhint"));
        else if (Notes.IsVisible) SetStatus(ThemeManager.GetString("instrument.help"));
        else if (Beats.IsVisible) SetStatus(Text("stephint"));
        else if (plugin.Uid == BuiltinInstruments.Drums) SetStatus(Text("drumkeys"));
        else if (!soundChanged && previous == null && originalSound?.PluginUid == plugin.Uid)
            SetStatus(string.Format(Text("tracksource"), originalSound.PluginName) + " · " + Text("monitorhint"));
        else SetStatus(Text("ready"));
    }

    bool HasPlugin => plugin != null && !BuiltinInstruments.Contains(plugin.Uid);

    void UpdateButtons() {
        ScanInstruments.IsVisible = !HasPlugin;
        EditPlugin.IsVisible = ResetSound.IsVisible = HasPlugin;
        bool mixing = mixCancellation != null;
        Plugins.IsEnabled = !mixing;
        LoopMix.IsEnabled = !mixing && !busy;
        EditPlugin.IsEnabled = HasPlugin;
        ResetSound.IsEnabled = HasPlugin && !mixing;
        PreviewPlay.IsEnabled = !mixing && plugin != null && draft.Notes.Count != 0;
        PreviewStop.IsEnabled = session != null || mixing;
        ApplyLive.IsEnabled = Freeze.IsEnabled = !busy && plugin != null && draft.Notes.Count != 0;
        MixPreview.IsEnabled = !busy && (mixing || ApplyLive.IsEnabled);
        MixPreview.Content = Text(mixing ? "stopmix" : "mix");
        StepView.IsEnabled = !Recording;
        StepTools.IsEnabled = !mixing;
        UpdateRecordingButtons();
    }

    void SetBusy(bool value) {
        if (value) Piano.ReleaseKeys();
        busy = value;
        EditorBody.IsEnabled = !busy && !Confirmation.IsVisible;
        TargetScope.IsEnabled = !busy;
        CancelButton.Content = rendering == null ? ThemeManager.GetString("button.cancel") : Text("stopper");
        CancelButton.IsEnabled = !busy || rendering != null;
        UpdateButtons();
    }

    void ShowError(Exception error) {
        Log.Warning(error, "Instrument editing failed");
        if (!IsClosed) SetStatus(error.Message, true);
    }

    async void TransferMidi(bool import) {
        if (busy || !CommitGrid() || (!import && draft.Notes.Count == 0)) return;
        SetBusy(true);
        try {
            if (import) {
                var path = await FilePicker.OpenFileAboutProject(WindowHost, "instrument.panel.midi", FilePicker.MIDI);
                if (path == null || IsClosed) return;
                var notes = await Task.Run(() => UInstrumentClip.ImportMidi(path, project.resolution), lifetime.Token);
                if (IsClosed) return;
                if (notes.Count == 0) { SetStatus(ThemeManager.GetString("instrument.empty"), true); return; }
                draft.Import(notes, (InstrumentImportMode)ImportMode.SelectedIndex);
                RefreshDraft();
                Piano.Fit();
            } else {
                var path = await FilePicker.SaveFileAboutProject(WindowHost, "instrument.panel.export", FilePicker.MIDI);
                if (path == null || IsClosed) return;
                var clip = NewClip();
                clip.ExportMidi(path, project, origin);
            }
            ShowHint();
        } catch (OperationCanceledException) { }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false); }
    }

    internal UInstrumentClip NewClip() {
        var result = plugin != null && sounds.TryGetValue(plugin.Uid, out var sound) ? sound.Copy(false) :
            new UInstrumentClip { PluginUid = plugin?.Uid ?? "", PluginName = plugin?.Name ?? previous?.name ?? "MIDI" };
        if (previous?.instrument is { } existing) result.InstanceId = existing.InstanceId;
        result.Notes = draft.Notes.Select(note => note.Copy()).ToList();
        return result;
    }

    IReadOnlyList<UWavePart> RelatedClips(InstrumentScope scope) => destination == null || plugin == null
        ? Array.Empty<UWavePart>() : InstrumentTrack.Related(project, destination, previous, originalSound, plugin.Uid, scope);

    void UpdateScope() {
        ApplyScope.SelectedIndex = 0;
        Matching.IsEnabled = RelatedClips(InstrumentScope.MatchingSound).Count != 0;
        TargetScope.IsVisible = Matching.IsEnabled || RelatedClips(InstrumentScope.SamePlugin).Count != 0;
        UnsavedHint.IsVisible = !TargetScope.IsVisible;
    }

    // Queue UI commands in order. A release sent while the synth is loading follows its note-on.
    async Task Serialized(Func<Task> action) {
        try {
            await queue.WaitAsync(lifetime.Token);
            try { if (!IsClosed) await action(); }
            finally { queue.Release(); }
        } catch (OperationCanceledException) { }
        catch (Exception ex) {
            if (session is { IsAlive: false }) {
                await EndSession();
                SetStatus(Text("loadingfailed"), true);
                Log.Warning(ex, "Instrument worker disconnected");
            } else ShowError(ex);
        } finally { UpdateButtons(); }
    }

    async Task<InstrumentAudition> EnsureSession() {
        if (session != null) {
            if (session.IsAlive) return session;
            await EndSession();
        }
        SetStatus(Text("loading"));
        session = await InstrumentAudition.OpenAsync(NewClip(), project, origin, lifetime.Token, InstrumentOutput.Resident);
        ShowHint();
        return session;
    }

    async Task EndSession() {
        ClearTransport();
        var old = session;
        session = null;
        if (old != null) await old.DisposeAsync();
    }

    async Task<bool> SaveSound(bool captureDefault = false) {
        if (plugin == null || !HasPlugin || !nativeEdited && !captureDefault) return true;
        string? state = session == null ? null : await session.CaptureAsync(lifetime.Token);
        if (string.IsNullOrEmpty(state)) {
            if (!nativeEdited) return true;
            SetStatus(Text("nostate"), true);
            return false;
        }
        var clip = NewClip();
        clip.Notes.Clear();
        clip.StateBase64 = state;
        sounds[plugin.Uid] = clip;
        nativeEdited = false;
        return true;
    }

    async void SwitchPlugin() {
        if (syncing || busy || Plugins.SelectedItem is not VstPluginEntry selected || selected == plugin) return;
        SetBusy(true);
        try {
            await Serialized(async () => {
                if (!await SaveSound()) return;
                await EndSession();
                plugin = selected;
                ConfigureKeys();
                UpdateScope();
                ShowHint();
            });
        } finally {
            Plugins.SelectedItem = plugin;
            SetBusy(false);
        }
    }

    async void ResetPlugin() {
        if (plugin == null || busy) return;
        SetBusy(true);
        try {
            await Serialized(async () => {
                await EndSession();
                sounds[plugin.Uid] = new UInstrumentClip { PluginUid = plugin.Uid, PluginName = plugin.Name };
                nativeEdited = false;
                soundChanged = true;
                ShowHint();
            });
        } finally { SetBusy(false); }
    }

    async void EditSound() {
        if (!HasPlugin || busy) return;
        SetBusy(true);
        try {
            await Serialized(async () => {
                var worker = await EnsureSession();
                if (await worker.OpenEditorAsync(lifetime.Token)) {
                    nativeEdited = soundChanged = true;
                    ShowHint();
                } else SetStatus(Text("noveditor"), true);
            });
        } finally { SetBusy(false); }
    }

    void PlayKey(int key, bool down) {
        if ((busy && down) || plugin == null || IsClosed) return;
        if (Recording) {
            if (RecordInput.SelectedIndex == 0)
                ReceiveKey(Stopwatch.GetTimestamp(), (down ? 0x90 : 0x80) + Piano.InputChannel - 1, key, down ? 98 : 0);
        } else MonitorKey(new PlayedKey(key, down ? 98 : 0, Piano.InputChannel));
    }

    async void MonitorKey(PlayedKey key) {
        var recording = take;
        await Serialized(async () => {
            if (recording != null && (recording != take || mixCancellation?.IsCancellationRequested != false)) return;
            if (key.Velocity > 0) {
                var worker = await EnsureSession();
                await worker.PressAsync(key.Key, key.Velocity, lifetime.Token, key.Channel);
                idleTicks = 0;
                transport.Start();
            } else if (session != null) await session.ReleaseAsync(key.Key, lifetime.Token, key.Channel);
        });
    }

    async void TogglePreview() {
        if (Recording) { EndTake(); return; }
        if (mixCancellation != null) { await StopMix(); return; }
        if (busy || plugin == null || !CommitGrid() || draft.Notes.Count == 0) return;
        if (playback.IsRunning) { StopPreview(); return; }
        await Serialized(async () => {
            var worker = await EnsureSession();
            duration = await worker.PlayAsync(NewClip(), project.timeAxis, origin, lifetime.Token);
            playback.Restart();
            transport.Start();
            ShowHint();
        });
    }

    async void StopPreview() {
        if (Recording) { EndTake(); return; }
        Piano.ReleaseKeys();
        if (mixCancellation != null) { await StopMix(); return; }
        await Serialized(async () => {
            ClearTransport();
            if (session != null) await session.StopAsync(lifetime.Token);
            ShowHint();
        });
    }

    readonly float[] monitorBuffer = new float[InstrumentPcm.SamplesPerBlock];
    long lastBlock;
    int idleTicks;
    const double MeterWidth = 84;

    void UpdateMeter() {
        var monitor = session?.Monitor;
        if (monitor == null) {
            if (!playback.IsRunning && mixCancellation == null) transport.Stop();
            return;
        }
        long newest = monitor.Latest;
        if (newest == 0 || newest <= lastBlock) {
            if (++idleTicks >= 12) {
                Meter.IsVisible = false;
                if (!playback.IsRunning && mixCancellation == null) transport.Stop();
            }
            return;
        }
        idleTicks = 0;
        double left = 0, right = 0;
        for (int i = 0; i < InstrumentPcm.Capacity && newest - i > lastBlock; ++i) {
            long n = newest - i;
            if (!monitor.TryRead(n, monitorBuffer, out var block)) continue;
            for (int sample = 0; sample < 2 * block.Frames; sample += 2) {
                left = Math.Max(left, Math.Abs(monitorBuffer[sample]));
                right = Math.Max(right, Math.Abs(monitorBuffer[sample + 1]));
            }
        }
        lastBlock = newest;
        Meter.IsVisible = true;
        static double WidthOf(double peak) => !double.IsFinite(peak) || peak <= .001 ? 0 :
            MeterWidth * Math.Clamp(1 + Math.Log10(peak) / 3, 0, 1);
        LeftMeter.Width = WidthOf(left);
        RightMeter.Width = WidthOf(right);
    }

    void UpdateTransport() {
        UpdateMeter();
        if (!playback.IsRunning) return;
        if (playback.Elapsed.TotalSeconds >= duration) {
            StopPreview();
            return;
        }
        double ms = project.timeAxis.TickPosToMsPos(origin) + playback.Elapsed.TotalMilliseconds;
        MoveCursor(project.timeAxis.MsPosToNonExactTickPos(ms) - origin);
    }

    void ClearTransport() {
        transport.Stop();
        playback.Reset();
        Meter.IsVisible = false;
        lastBlock = idleTicks = 0;
        MoveCursor(null);
    }

    void Confirm(string question, string button, Action action) {
        confirmed = action;
        Question.Text = question;
        ConfirmButton.Content = button;
        Actions.IsVisible = EditorBody.IsEnabled = false;
        Confirmation.IsVisible = true;
        KeepButton.Focus();
    }

    void ContinueEditing() {
        confirmed = null;
        Confirmation.IsVisible = false;
        Actions.IsVisible = EditorBody.IsEnabled = true;
    }

    bool docked, filesVisible;
    internal void AttachToDock() {
        if (docked) return;
        docked = true;
        SessionLayout.Classes.Add("midiDock");
        SessionLayout.RowSpacing = EditorBody.RowSpacing = 4;
        EditSurface.MinHeight = 112;
        EditSurface.MaxHeight = double.PositiveInfinity;
        Status.MaxLines = 1;
        Status.TextWrapping = Avalonia.Media.TextWrapping.NoWrap;
        UnsavedHint.MaxLines = 1;
        UnsavedHint.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
        FileToggle.Click += (_, _) => {
            filesVisible = !filesVisible;
            RefreshFileTools();
        };
        RefreshFileTools();
    }

    void RefreshFileTools() {
        bool available = !RecordBar.IsVisible && !Beats.IsVisible;
        FileToggle.IsVisible = docked && available;
        FileToggle.Classes.Set("primary", filesVisible);
        FileBar.IsVisible = available && (!docked || filesVisible);
    }

    internal UWavePart? SourceClip => previous;
    internal bool HasPendingEdits {
        get {
            if (busy || Recording || Confirmation.IsVisible) return true;
            if (Notes.IsVisible && !Notes.CommitEdit()) return true;
            return HasChanges;
        }
    }
    internal bool Working => busy || Recording || Confirmation.IsVisible;
    internal bool CanApplyDraft => !Working && ApplyLive.IsEnabled && draft.InvalidIndex < 0 &&
        CurrentTarget(DocManager.Inst.Revision);
    internal string DraftAction => Text(previous is { IsLiveInstrument: false } ? "refresh" :
        previous == null ? "live" : "applylive");
    internal int OtherTargets => RelatedClips((InstrumentScope)ApplyScope.SelectedIndex).Count;

    internal async Task<bool> ApplyDraft() {
        if (!CanApplyDraft || !CommitGrid() || draft.Notes.Count == 0) return false;
        var revision = DocManager.Inst.Revision;
        var related = RelatedClips((InstrumentScope)ApplyScope.SelectedIndex);
        // Preserve an existing freeze when no explicit conversion was requested.
        if (previous is { IsLiveInstrument: false }) await RenderClip(related, revision);
        else await ApplyToTrack(related, revision);
        return IsClosed && CommittedPart != null && project.parts.Contains(CommittedPart);
    }

    bool HasChanges => draft.HasChanges || soundChanged ||
        previous?.instrument is { } old && plugin != null && old.PluginUid != plugin.Uid;

    internal void PauseInput() {
        // Release typing-keyboard notes on focus changes. Project playback
        // and an external MIDI recording keep running while viewing the mixer.
        Piano.ReleaseKeys();
    }

    internal override void RequestClose() {
        if (Recording) { EndTake(); return; }
        if (busy) { rendering?.Cancel(); return; }
        if (Confirmation.IsVisible) { ContinueEditing(); return; }
        mixCancellation?.Cancel();
        if (Notes.IsVisible) Notes.CommitEdit();
        if (HasChanges)
            Confirm(Text("discard"), Text("discardbutton"), () => Close());
        else Close();
    }

    async void Shutdown() {
        CloseInput();
        ClearTransport();
        lifetime.Cancel();
        try {
            await queue.WaitAsync();
            try { await EndSession(); }
            finally { queue.Release(); }
        } catch (Exception ex) { Log.Warning(ex, "Unable to shut down instrument worker"); }
    }

    void RequestFreeze() {
        if (busy || plugin == null || !CommitGrid() || draft.Notes.Count == 0) return;
        var revision = DocManager.Inst.Revision;
        var related = RelatedClips((InstrumentScope)ApplyScope.SelectedIndex);
        if (related.Count == 0) _ = RenderClip(related, revision);
        else Confirm(string.Format(Text("applyconfirm"), related.Count), Text("applyall"), () => _ = RenderClip(related, revision));
    }

    async Task RenderClip(IReadOnlyList<UWavePart> related, OpenUtau.Core.Pipeline.DocRevision revision) {
        bool IsCurrent() {
            if (CurrentTarget(revision) && related.SequenceEqual(RelatedClips((InstrumentScope)ApplyScope.SelectedIndex))) return true;
            SetStatus(ThemeManager.GetString("instrument.changed"), true);
            return false;
        }
        if (busy || !IsCurrent()) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        rendering = request;
        SetBusy(true);
        try {
            await StopMix();
            await Serialized(async () => {
                if (!await SaveSound()) return;
                await EndSession();
                request.Token.ThrowIfCancellationRequested();
                if (!IsCurrent()) return;
                SetStatus(ThemeManager.GetString("instrument.busy"));
                var progress = new Progress<(int Index, int Count)>(p => {
                    if (rendering == request && p.Count > 1) SetStatus(string.Format(Text("progress"), p.Index, p.Count));
                });
                try {
                    using var batch = await InstrumentBatch.RenderAsync(NewClip(), previous, origin, related,
                        project.timeAxis, project.resolution, Path.Combine(PathManager.Inst.DataPath, "InstrumentAudio"),
                        progress, request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    if (!IsCurrent()) return;
                    var first = batch.Items[0];
                    var published = Publish(project, previous, first.Sound, first.Wave, origin,
                        revision == initialRevision ? placeholder : null, destination, batch.Items.Skip(1).ToArray());
                    batch.Accept();
                    CommittedPart = published;
                    Close();
                } catch (InstrumentBatch.SilentClipException) {
                    SetStatus(ThemeManager.GetString("instrument.silent"), true);
                }
            });
        } finally {
            rendering = null;
            SetBusy(false);
            if (request.IsCancellationRequested && !IsClosed) ShowHint();
        }
    }

    internal static UTrack? InitialTrack(UProject project) {
        var manager = DocManager.Inst;
        if (project != manager.Project || project.Saved || !string.IsNullOrEmpty(project.FilePath) ||
            !manager.ChangesSaved || manager.HasOpenUndoGroup || manager.GetUtvCopyCounts() != (0, 0, 0) ||
            project.tracks.Count != 1 || project.parts.Count != 0) return null;
        var track = project.tracks[0];
        if (track.TrackName != "Track1" || track.TrackNo != 0 || track.Singer != null ||
            !string.IsNullOrEmpty(track.singer) || track.Volume != 0 || track.Pan != 0 ||
            track.Mute || track.Solo || track.MixFx != null || track.TrackColor != "Blue" ||
            track.EffectRack?.Count > 0 || track.VstSlots.Any(slot => slot.IsLoaded || !string.IsNullOrEmpty(slot.PluginUid)) ||
            track.TrackExpressions.Count > 0 || !string.IsNullOrEmpty(track.ExpressionGraph)) return null;
        return track;
    }

    static UWavePart CreateWave(UProject project, UWavePart? old, UInstrumentClip clip, string file,
            int startTick, int target) {
        // Never mutate the previous clip, even if an editor passed us that exact object.
        var committed = clip.Copy(false);
        committed.Live = clip.Live && string.IsNullOrEmpty(file);
        committed.FrozenTiming = committed.Live ? null : InstrumentTiming.Capture(project.timeAxis, project.resolution,
            old == null ? startTick : checked(old.position - old.skip), committed);
        return new UWavePart {
            FilePath = file, instrument = committed, name = old?.name ?? clip.PluginName, Unknown = old?.Unknown,
            comment = old?.comment ?? "", position = old?.position ?? startTick, trackNo = old?.trackNo ?? target,
            fadein = old?.fadein ?? 0, fadeout = old?.fadeout ?? 0, skip = old?.skip ?? 0, trim = old?.trim ?? 0,
        };
    }

    static UWavePart PrepareWave(UProject project, UWavePart? old, UInstrumentClip clip, string file,
            int startTick, int target) {
        var wave = CreateWave(project, old, clip, file, startTick, target);
        wave.Load(project);
        if (wave.Missing || wave.Duration <= 0 || wave.channels == 0)
            throw new InvalidDataException(ThemeManager.GetString("instrument.empty"));
        return wave;
    }

    internal static void PublishRefresh(UProject project, OpenUtau.Core.Pipeline.DocRevision revision,
            IReadOnlyList<InstrumentBatch.Item> items) {
        var doc = DocManager.Inst;
        var existing = project.parts.ToHashSet();
        var seen = new HashSet<UWavePart>();
        if (project != doc.Project || revision != doc.Revision || doc.HasOpenUndoGroup || items.Count == 0 ||
                items.Any(item => item.Previous is not { instrument: { } original } part ||
                    !seen.Add(part) || !existing.Contains(part) || !InstrumentTiming.NeedsUpdate(project, part) ||
                    original.InstanceId != item.Sound.InstanceId || original.PluginUid != item.Sound.PluginUid))
            throw new InvalidOperationException(ThemeManager.GetString("instrument.changed"));
        var commands = items.Select(item => new ReplacePartCommand(project, item.Previous!,
            PrepareWave(project, item.Previous, item.Sound, item.Wave, 0, item.Previous!.trackNo))).ToArray();
        doc.StartUndoGroup("instrument.timing.undo");
        try {
            foreach (var command in commands) doc.ExecuteCmd(command);
        } catch {
            doc.RollBackUndoGroup();
            throw;
        } finally {
            doc.EndUndoGroup();
        }
    }

    internal static UWavePart PublishLive(UProject project, UWavePart? old, UInstrumentClip clip,
            int startTick = 0, UTrack? initialTrack = null, UTrack? destinationTrack = null,
            IReadOnlyList<UWavePart>? linked = null) {
        var sound = clip.Copy(false);
        sound.Live = true;
        var related = (linked ?? Array.Empty<UWavePart>()).Select(part => {
            var other = part.instrument!.Copy(false);
            other.Live = true;
            other.StateBase64 = sound.StateBase64;
            return new InstrumentBatch.Item(part, other, string.Empty);
        }).ToArray();
        return Publish(project, old, sound, string.Empty, startTick, initialTrack, destinationTrack, related);
    }

    internal static UWavePart Publish(UProject project, UWavePart? old, UInstrumentClip clip, string file,
            int startTick = 0, UTrack? initialTrack = null, UTrack? destinationTrack = null,
            IReadOnlyList<InstrumentBatch.Item>? linked = null) {
        var manager = DocManager.Inst;
        bool reuse = old == null && destinationTrack == null && initialTrack != null && initialTrack == InitialTrack(project);
        int target = destinationTrack == null ? old?.trackNo ?? project.tracks.Count : project.tracks.IndexOf(destinationTrack);
        linked ??= Array.Empty<InstrumentBatch.Item>();
        if (target < 0 || manager.Project != project || manager.HasOpenUndoGroup ||
                old != null && (old.trackNo != target || !project.parts.Contains(old)) ||
                linked.Any(item => item.Previous == null || item.Previous == old || !project.parts.Contains(item.Previous) ||
                    item.Previous.trackNo != target || item.Previous.instrument?.PluginUid != clip.PluginUid))
            throw new InvalidOperationException(ThemeManager.GetString("instrument.changed"));
        var wave = PrepareWave(project, old, clip, file, startTick, reuse ? 0 : target);
        var replacements = linked.Select(item => new ReplacePartCommand(project, item.Previous!,
            PrepareWave(project, item.Previous, item.Sound, item.Wave, startTick, target))).ToArray();
        manager.StartUndoGroup(wave.IsLiveInstrument ? "instrument.live.undo" : "instrument.render");
        try {
            if (old == null) {
                // Adding the named instrument track and removing an untouched placeholder are
                // both supported by UTV history. This avoids an unsupported rename step.
                if (destinationTrack == null)
                    manager.ExecuteCmd(new AddTrackCommand(project,new UTrack(project) { TrackNo=project.tracks.Count,TrackName=clip.PluginName }));
                if (reuse) manager.ExecuteCmd(new RemoveTrackCommand(project, initialTrack!));
                manager.ExecuteCmd(new AddPartCommand(project,wave));
            } else manager.ExecuteCmd(new ReplacePartCommand(project, old, wave));
            foreach (var replacement in replacements) manager.ExecuteCmd(replacement);
        } catch {
            manager.RollBackUndoGroup();
            throw;
        } finally { manager.EndUndoGroup(); }
        return wave;
    }
}
