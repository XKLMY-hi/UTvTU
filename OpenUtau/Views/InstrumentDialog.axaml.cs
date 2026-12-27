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
    readonly UProject project;
    readonly UWavePart? previous;
    readonly UTrack? placeholder;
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
    bool busy, syncing, nativeEdited, soundChanged, confirmReset;
    double duration;

    static string Text(string key) => ThemeManager.GetString("instrument.panel." + key);

    public InstrumentDialog() : this(DocManager.Inst.Project, null) { }

    public InstrumentDialog(UProject project, UWavePart? selected, string? initialPluginUid = null,
            int? startTick = null, bool reuseInitialTrack = false)
        : this(project, selected, initialPluginUid, startTick, VstPluginRegistry.Inst.Instruments, reuseInitialTrack) { }

    internal InstrumentDialog(UProject project, UWavePart? selected, string? initialPluginUid, int? startTick,
            IReadOnlyList<VstPluginEntry> instruments, bool reuseInitialTrack = false) {
        InitializeComponent();
        this.project = project;
        previous = selected;
        if (reuseInitialTrack && selected == null) {
            placeholder = InitialTrack(project);
            initialRevision = DocManager.Inst.Revision;
        }
        origin = selected == null ? Math.Max(0, startTick ?? 0) : selected.position - selected.skip;
        draft = new InstrumentDraft(previous?.instrument);
        if (previous?.instrument is { } old) {
            sounds.Add(old.PluginUid, old.Copy(false));
            Freeze.Content = Text("refresh");
        } else Title = ThemeManager.GetString("studio.instrument.add");
        var choices = instruments.Where(p => p.Type == VstPluginType.VST3 && p.Role == VstPluginRole.Instrument).ToArray();
        string? uid = previous?.instrument?.PluginUid ?? initialPluginUid;
        plugin = uid == null ? choices.FirstOrDefault() : choices.FirstOrDefault(p => p.Uid == uid);
        Plugins.ItemsSource = choices;
        Plugins.SelectedItem = plugin;
        Plugins.SelectionChanged += (_, _) => SwitchPlugin();
        project.timeAxis.TickPosToBarBeat(Math.Max(0, origin), out int bar, out int beat, out _);
        OriginLabel.Text = string.Format(Text("playfrom"), bar + 1, beat + 1);
        Piano.Initialize(draft, project, origin);
        Piano.Edited += RefreshDraft;
        Piano.ViewChanged += UpdateScroll;
        Piano.PlayRequested += TogglePreview;
        Piano.KeyPlayed += PlayKey;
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
                var note = draft.Add(project.resolution);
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
        PreviewStop.Click += (_, _) => StopPreview();
        ResetSound.Click += (_, _) => Confirm(true);
        CancelButton.Click += (_, _) => RequestClose();
        KeepButton.Click += (_, _) => ContinueEditing();
        ConfirmButton.Click += (_, _) => {
            if (!confirmReset) Close();
            else { ContinueEditing(); ResetPlugin(); }
        };
        Freeze.Click += (_, _) => RenderClip();
        transport.Tick += (_, _) => UpdateTransport();
        Closed += (_, _) => Shutdown();
        Opened += (_, _) => Dispatcher.UIThread.Post(() => {
            if (IsClosed) return;
            if (draft.Notes.Count > 0) Piano.Fit();
            Piano.Focus();
        });
        RefreshDraft();
        ShowHint();
    }

    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);
        if (e.Handled || busy || Confirmation.IsVisible || e.KeyModifiers != KeyModifiers.Control) return;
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
            Notes.ItemsSource = null;
            Notes.ItemsSource = draft.Notes;
            if (Notes.IsVisible) {
                foreach (var item in draft.Selection) Notes.SelectedItems.Add(item);
            }
        } finally { syncing = false; }
        Remove.IsEnabled = draft.Selection.Count > 0;
        UndoEdit.IsEnabled = draft.CanUndo;
        RedoEdit.IsEnabled = draft.CanRedo;
        NoteCount.Text = string.Format(Text("count"), draft.Notes.Count);
        Export.IsEnabled = draft.Notes.Count > 0;
        UpdateButtons();
        Piano.UpdateView();
    }

    void SwitchView(bool roll) {
        if (roll && !CommitGrid()) return;
        RollTools.IsVisible = RollSurface.IsVisible = roll;
        ListTools.IsVisible = Notes.IsVisible = !roll;
        RollView.Classes.Set("primary", roll);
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
        Status[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(error ? "Next.Warning" : "Next.StudioMuted");
    }

    void ShowHint() {
        if (plugin == null) {
            SetStatus(previous?.instrument != null ? Text("missingSound") :
                ThemeManager.GetString("instrument.scan"), true);
        } else if (playback.IsRunning) SetStatus(Text("monitor"));
        else SetStatus(Notes.IsVisible ? ThemeManager.GetString("instrument.help") : Text("ready"));
    }

    void UpdateButtons() {
        EditPlugin.IsEnabled = ResetSound.IsEnabled = plugin != null;
        PreviewPlay.IsEnabled = plugin != null && draft.Notes.Count != 0;
        PreviewStop.IsEnabled = session != null;
        Freeze.IsEnabled = !busy && plugin != null && draft.Notes.Count != 0;
    }

    void SetBusy(bool value) {
        if (value) Piano.ReleaseKeys();
        busy = value;
        EditorBody.IsEnabled = !busy && !Confirmation.IsVisible;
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

    UInstrumentClip NewClip() {
        var result = plugin != null && sounds.TryGetValue(plugin.Uid, out var sound) ? sound.Copy(false) :
            new UInstrumentClip { PluginUid = plugin?.Uid ?? "", PluginName = plugin?.Name ?? previous?.name ?? "MIDI" };
        result.Notes = draft.Notes.Select(note => note.Copy()).ToList();
        return result;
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
        session = await InstrumentAudition.OpenAsync(NewClip(), project, origin, lifetime.Token);
        ShowHint();
        return session;
    }

    async Task EndSession() {
        ClearTransport();
        var old = session;
        session = null;
        if (old != null) await old.DisposeAsync();
    }

    async Task<bool> SaveSound() {
        if (!nativeEdited || plugin == null) return true;
        string? state = session == null ? null : await session.CaptureAsync(lifetime.Token);
        if (string.IsNullOrEmpty(state)) {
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
        if (plugin == null || busy) return;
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

    async void PlayKey(int key, bool down) {
        if ((busy && down) || plugin == null || IsClosed) return;
        await Serialized(async () => {
            if (down) {
                var worker = await EnsureSession();
                await worker.PressAsync(key, 98, lifetime.Token);
            } else if (session != null) await session.ReleaseAsync(key, lifetime.Token);
        });
    }

    async void TogglePreview() {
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
        Piano.ReleaseKeys();
        await Serialized(async () => {
            ClearTransport();
            if (session != null) await session.StopAsync(lifetime.Token);
            ShowHint();
        });
    }

    void UpdateTransport() {
        if (playback.Elapsed.TotalSeconds >= duration) {
            StopPreview();
            return;
        }
        double ms = project.timeAxis.TickPosToMsPos(origin) + playback.Elapsed.TotalMilliseconds;
        Piano.Playhead = project.timeAxis.MsPosToNonExactTickPos(ms) - origin;
    }

    void ClearTransport() {
        transport.Stop();
        playback.Reset();
        Piano.Playhead = null;
    }

    void Confirm(bool reset) {
        confirmReset = reset;
        Question.Text = Text(reset ? "keep" : "discard");
        ConfirmButton.Content = Text(reset ? "reset" : "discardbutton");
        Actions.IsVisible = EditorBody.IsEnabled = false;
        Confirmation.IsVisible = true;
        KeepButton.Focus();
    }

    void ContinueEditing() {
        Confirmation.IsVisible = false;
        Actions.IsVisible = EditorBody.IsEnabled = true;
    }

    internal override void RequestClose() {
        if (busy) { rendering?.Cancel(); return; }
        if (Confirmation.IsVisible) { ContinueEditing(); return; }
        if (Notes.IsVisible) Notes.CommitEdit();
        if (draft.HasChanges || soundChanged || previous?.instrument is { } old && plugin != null && old.PluginUid != plugin.Uid)
            Confirm(false);
        else Close();
    }

    async void Shutdown() {
        ClearTransport();
        lifetime.Cancel();
        try {
            await queue.WaitAsync();
            try { await EndSession(); }
            finally { queue.Release(); }
        } catch (Exception ex) { Log.Warning(ex, "Unable to shut down instrument worker"); }
    }

    async void RenderClip() {
        if (busy || plugin == null || !CommitGrid() || draft.Notes.Count == 0) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        rendering = request;
        SetBusy(true);
        try {
            await Serialized(async () => {
                if (!await SaveSound()) return;
                await EndSession();
                request.Token.ThrowIfCancellationRequested();
                var clip = NewClip();
                var manager = DocManager.Inst;
                var revision = manager.Revision;
                SetStatus(ThemeManager.GetString("instrument.busy"));
                var result = await InstrumentRender.RunAsync(clip, project.timeAxis, origin,
                    Path.Combine(PathManager.Inst.DataPath, "InstrumentAudio"), request.Token, project.resolution);
                bool keep = false;
                try {
                    request.Token.ThrowIfCancellationRequested();
                    if (manager.Project != project || manager.Revision != revision || manager.HasOpenUndoGroup ||
                            previous != null && !project.parts.Contains(previous)) {
                        SetStatus(ThemeManager.GetString("instrument.changed"), true);
                        return;
                    }
                    if (result.Stats.Peak == 0) {
                        SetStatus(ThemeManager.GetString("instrument.silent"), true);
                        return;
                    }
                    clip.StateBase64 = result.Stats.State;
                    Publish(project, previous, clip, result.Wave, origin, revision == initialRevision ? placeholder : null);
                    keep = true;
                    Close();
                } finally {
                    if (!keep) {
                        File.Delete(result.Wave);
                        string folder = Path.GetDirectoryName(result.Wave)!;
                        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                    }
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

    internal static void Publish(UProject project,UWavePart? old,UInstrumentClip clip,string file,
            int startTick = 0, UTrack? initialTrack = null) {
        var manager = DocManager.Inst;
        bool reuse = old == null && initialTrack != null && initialTrack == InitialTrack(project);
        var wave = new UWavePart {
            FilePath=file, instrument=clip, name=old?.name ?? clip.PluginName,
            comment=old?.comment ?? "",position=old?.position ?? startTick,trackNo=old?.trackNo ?? (reuse ? 0 : project.tracks.Count),
            fadein=old?.fadein ?? 0,fadeout=old?.fadeout ?? 0,skip=old?.skip ?? 0,trim=old?.trim ?? 0
        };
        wave.Load(project);
        if (wave.Duration <= 0) throw new InvalidDataException(ThemeManager.GetString("instrument.empty"));
        manager.StartUndoGroup("instrument.render");
        try {
            if (old == null) {
                // Adding the named instrument track and removing an untouched placeholder are
                // both supported by UTV history. This avoids an unsupported rename step.
                manager.ExecuteCmd(new AddTrackCommand(project,new UTrack(project) { TrackNo=project.tracks.Count,TrackName=clip.PluginName }));
                if (reuse) manager.ExecuteCmd(new RemoveTrackCommand(project, initialTrack!));
                manager.ExecuteCmd(new AddPartCommand(project,wave));
            } else manager.ExecuteCmd(new ReplacePartCommand(project,old,wave));
        } catch {
            manager.RollBackUndoGroup();
            throw;
        } finally { manager.EndUndoGroup(); }
    }
}
