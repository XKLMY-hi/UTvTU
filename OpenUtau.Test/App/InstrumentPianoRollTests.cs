#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    static UTrackSound PianoSource => UTrackSound.Instrument(BuiltinInstruments.Piano, "Studio Piano");

    [AvaloniaFact]
    public void PerformanceInspectorEditsAChordAsOneStepAndFollowsASourceChangeAndRestoredUndo() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var p = Doc.Project;
        var part = vm.StartInstrumentPart(PianoSource, 480, p.tracks[0], notes: [
            new() { Key = 48, Length = 720, Velocity = 74, Channel = 2 },
            new() { Key = 64, Length = 240, Velocity = 103, Channel = 7 },
        ])!;
        using var roll = new NotesViewModel();
        var inspector = new NotePropertiesControl { Width = 292 };
        using var view = (NotePropertiesViewModel)inspector.DataContext!;
        var window = new Window { Width = 292, Height = 520, Content = inspector };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        void Open(UVoicePart score, UProject project) {
            Doc.ExecuteCmd(new LoadPartNotification(score, project, score.position));
            roll.SelectNote(score.notes.First());
            roll.SelectNote(score.notes.Last(), false);
            Layout();
            Assert.True(roll.IsInstrument && view.IsInstrument);
            Assert.False(roll.PhonemesVisible);
            Assert.True(inspector.PlayingPanel.IsEffectivelyVisible);
            Assert.False(inspector.ExpressionGroup.IsEffectivelyVisible || inspector.PortamentoGroup.IsEffectivelyVisible ||
                inspector.VibratoGroup.IsEffectivelyVisible);
            Assert.True(view.MixedPlaying);
        }
        void Edit(string key, string value, Key submit = Key.Enter) {
            var box = inspector.PlayingPanel.GetVisualDescendants().OfType<TextBox>().Single(b => (string?)b.Tag == key);
            Assert.True(box.IsEffectivelyEnabled && box.IsEffectivelyVisible);
            Assert.True(box.Focus());
            box.Text = value;
            box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = submit });
            Layout();
            Assert.False(Doc.HasOpenUndoGroup);
        }
        try {
            window.Show();
            Open(part, p);
            var before = Doc.GetUtvCopyCounts();
            Edit("MidiVelocity", "0");
            Edit("MidiVelocity", "128");
            Edit("MidiChannel", "17");
            Edit("LengthTicks", "NaN");
            Edit("LengthTicks", "0");
            Edit("FadeOutTicks", "72", Key.Escape);
            Edit("FadeInTicks", "-20");
            Assert.Equal(before, Doc.GetUtvCopyCounts());
            Edit("MidiVelocity", "88");
            Assert.All(part.notes, n => Assert.Equal(88, n.Playing.Velocity));
            Assert.Equal(new[] { 2, 7 }, part.notes.OrderBy(n => n.tone).Select(n => n.Playing.Channel));
            Edit("MidiChannel", "6");
            Edit("FadeInTicks", "150");
            Edit("FadeOutTicks", "120");
            Edit("LengthTicks", "180");
            Assert.False(view.MixedPlaying);
            Assert.All(part.notes, n => Assert.Equal((6, 150, 120, 180),
                (n.Playing.Channel, n.Playing.FadeInTicks, n.Playing.FadeOutTicks, n.duration)));
            Assert.Equal((before.Item1 + 5, 0, 0), Doc.GetUtvCopyCounts());
            Doc.Undo();
            Assert.Equal(new[] { 720, 240 }, part.notes.OrderBy(n => n.tone).Select(n => n.duration));
            Assert.True(view.MixedPlaying);
            var stale = view.BeginInputEdit();
            Assert.True(TrackVoiceSelection.Select(p, p.tracks[0], null));
            Layout();
            Assert.False(roll.IsInstrument || view.IsInstrument || inspector.PlayingPanel.IsEffectivelyVisible);
            Assert.True(roll.HasSingingPart && inspector.PortamentoGroup.IsEffectivelyVisible);
            Assert.False(stale.ApplyParameter("MidiVelocity", 104));
            stale.Dispose();
            Assert.All(part.notes, n => Assert.Equal("a", n.lyric));
            Doc.Undo();
            Layout();
            Assert.True(view.IsInstrument);
            Assert.True(vm.SaveProject(Path.Combine(folder.FullName, "performance.utv")));
            vm.OpenProject([Path.Combine(folder.FullName, "performance.utv")]);
            var loaded = Assert.Single(Doc.Project.parts.OfType<UVoicePart>());
            Open(loaded, Doc.Project);
            Doc.Undo();
            Layout();
            Assert.Equal(0, view.FadeOutTicks);
            Assert.Equal(150, view.FadeInTicks);
            Assert.All(loaded.notes, n => Assert.Equal(0, n.Playing.FadeOutTicks));
            Doc.Redo();
            Layout();
            Assert.Equal(120, view.FadeOutTicks);
            Assert.False(Doc.HasOpenUndoGroup);
        } finally {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void InstrumentPencilAndInsertUseAnIndependentDefaultLyric() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var p = Doc.Project;
        var part = vm.StartInstrumentPart(PianoSource, 0, p.tracks[0])!;
        using var roll = new NotesViewModel();
        Doc.ExecuteCmd(new LoadPartNotification(part, p, 0));
        Assert.True(roll.IsInstrument);
        Doc.StartUndoGroup();
        var note = roll.MaybeAddNote(roll.TickToneToPoint(100, 60), false,
            cmd => { Doc.ExecuteCmd(cmd); return true; });
        Doc.EndUndoGroup();
        Assert.Same(note, Assert.Single(part.notes));
        roll.SelectNote(note!);
        roll.InsertNote();
        Assert.Equal(2, part.notes.Count);
        Assert.All(part.notes, n => {
            Assert.Equal("a", n.lyric);
            Assert.Equal(NotePerformance.Default, n.Performance);
        });
        Doc.Undo();
        Doc.Undo();
        Assert.Empty(part.notes);
    }

    [AvaloniaFact]
    public void SharedPianoRollSwitchesInPlaceWithAnEditablePolyphonicVelocityLane() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var p = Doc.Project;
        var part = vm.StartInstrumentPart(PianoSource, 0, p.tracks[0], notes: [
            new() { Key = 55, Tick = 240, Length = 360, Velocity = 74, Channel = 3 },
            new() { Key = 64, Tick = 240, Length = 240, Velocity = 105, Channel = 7 },
        ])!;
        Doc.SearchAllLegacyPlugins();
        using var piano = new PianoRoll(new PianoRollViewModel());
        piano.InitializePianoRollWindowAsync();
        var window = new Window { Width = 1160, Height = 690, Content = piano };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        var roll = piano.ViewModel.NotesViewModel;
        try {
            window.Show();
            Layout();
            piano.ViewModel.ToolIndex = 6;
            Doc.ExecuteCmd(new LoadPartNotification(part, p, 0));
            piano.AttachExpressions();
            piano.ExpPanel.IsCollapsed = false;
            Layout();
            var lane = piano.VelocityEditor;
            Assert.Equal(1, piano.ViewModel.ToolIndex);
            Assert.True(lane.IsEffectivelyVisible && lane.Bounds.Height >= 50, lane.Bounds.ToString());
            Assert.False(piano.ExpressionTools.IsEffectivelyVisible || piano.LyricRibbon.IsEffectivelyVisible ||
                piano.HarmonyButton.IsEffectivelyVisible || piano.EditorAction3.IsEffectivelyVisible);
            Assert.Equal("Studio Piano", piano.VoiceName.Text);
            Assert.True(piano.PianoGlyph.IsEffectivelyVisible && piano.ScoreMidi.IsEffectivelyVisible);
            var handles = lane.Handles(roll).ToArray();
            Assert.Equal(2, handles.Length);
            Assert.Equal(new[] { 55, 64 }, handles.Select(h => h.Note.tone));
            Assert.True(handles[1].Center.X - handles[0].Center.X >= 6);
            Point At(int index, int velocity) => lane.TranslatePoint(new Point(handles[index].Center.X, lane.Y(velocity)), window)!.Value;
            var start = At(1, handles[1].Note.Playing.Velocity);
            var end = At(1, 40);
            var before = Doc.GetUtvCopyCounts();
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(At(1, 82), RawInputModifiers.LeftMouseButton);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Layout();
            Assert.Equal(40, handles[1].Note.Playing.Velocity);
            Assert.Equal(74, handles[0].Note.Playing.Velocity);
            Assert.Equal((before.Item1 + 1, 0, 0), Doc.GetUtvCopyCounts());
            Assert.False(Doc.HasOpenUndoGroup);
            Doc.Undo();
            Layout();
            Assert.Equal(105, handles[1].Note.Playing.Velocity);
            roll.SelectAllNotes();
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(At(1, 55), RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(1, 55), MouseButton.Left);
            Layout();
            Assert.All(part.notes, n => Assert.Equal(55, n.Playing.Velocity));
            Assert.Equal(2, roll.Selection.Count);
            Assert.True(TrackVoiceSelection.Select(p, p.tracks[0], null));
            Layout();
            Assert.Same(part, roll.Part);
            Assert.Equal(2, roll.Selection.Count);
            Assert.Equal(6, piano.ViewModel.ToolIndex);
            Assert.True(piano.SingerGlyph.IsEffectivelyVisible && piano.LyricRibbon.IsEffectivelyVisible &&
                piano.ExpressionTools.IsEffectivelyVisible && piano.EditorAction3.IsEffectivelyVisible);
            Assert.False(lane.IsEffectivelyVisible || piano.ScoreMidi.IsEffectivelyVisible);
            Doc.Undo();
            Layout();
            Assert.Same(part, roll.Part);
            Assert.True(lane.IsEffectivelyVisible);
            Assert.Equal(2, lane.Handles(roll).Count());
        } finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task VerticalArrangementDragKeepsPickupLyricsAndOpenPianoRollAcrossSourcesAndHistory() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1500, Height = 980 };
        var vm = window.ViewModel;
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            var project = Doc.Project;
            var score = vm.StartVocalPart(null, true, 173);
            var word = project.CreateNote(62, 2, 240);
            word.lyric = "远";
            word.tuning = -17;
            Doc.StartUndoGroup();
            Doc.ExecuteCmd(new AddNoteCommand(score, word));
            Doc.EndUndoGroup();
            var source = project.tracks[score.trackNo];
            var instrument = vm.SetTrackSource(PianoSource, null, 0)!;
            await window.OpenPartFromLyrics(score);
            var timeline = window.FindControl<PartsCanvas>("partsCanvas")!;
            var tracks = vm.TracksViewModel;
            tracks.TickOffset = 0;
            tracks.TrackOffset = 0;
            tracks.TrackHeight = 64;
            Layout();
            var piano = Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>());
            var roll = piano.ViewModel.NotesViewModel;
            roll.SelectNote(word);
            var block = timeline.GetVisualDescendants().OfType<PartControl>().Single(c => c.part == score);
            void Drag(int destination) {
                Layout();
                Assert.True(timeline.IsEffectivelyVisible);
                var left = block.TranslatePoint(new Point(Math.Min(48, block.Bounds.Width / 2), block.Bounds.Height / 2), window)!.Value;
                var right = left + new Vector(1, (destination - score.trackNo) * tracks.TrackHeight);
                Assert.Same(block, window.InputHitTest(left));
                Assert.True(timeline.Bounds.Height > (destination + .5) * tracks.TrackHeight, timeline.Bounds.ToString());
                window.MouseDown(left, MouseButton.Left);
                window.MouseMove(right, RawInputModifiers.LeftMouseButton);
                window.MouseUp(right, MouseButton.Left);
                Layout();
                Assert.False(Doc.HasOpenUndoGroup);
                Assert.Equal(destination, score.trackNo);
                Assert.Equal(173, score.position);
                Assert.Same(word, score.notes.First());
                Assert.Equal(("远", -17), (word.lyric, word.tuning));
                Assert.Same(score, roll.Part);
            }
            var before = Doc.GetUtvCopyCounts();
            Drag(instrument.TrackNo);
            Assert.True(roll.IsInstrument);
            Assert.Contains(" · ", block.Text);
            Assert.False(piano.LyricRibbon.IsEffectivelyVisible);
            Assert.Equal((before.Item1 + 1, 0, 0), Doc.GetUtvCopyCounts());
            roll.InsertNote();
            Assert.Equal("a", score.notes.Last().lyric);
            Drag(source.TrackNo);
            Assert.True(roll.HasSingingPart);
            Assert.True(piano.LyricRibbon.IsEffectivelyVisible);
            Assert.Equal(new[] { "远", "a" }, score.notes.Select(n => n.lyric));
            Assert.Equal((before.Item1 + 3, 0, 0), Doc.GetUtvCopyCounts());
            var path = Path.Combine(folder.FullName, "cross-track.utv");
            Assert.True(vm.SaveProject(path));
            vm.OpenProject([path]);
            var loaded = Assert.IsType<UVoicePart>(Assert.Single(Doc.Project.parts));
            Doc.Undo();
            Assert.Equal(instrument.TrackNo, loaded.trackNo);
            Assert.Equal(new[] { "远", "a" }, loaded.notes.Select(n => n.lyric));
            Doc.Undo();
            Assert.Equal("远", Assert.Single(loaded.notes).lyric);
            Doc.Undo();
            Assert.Equal(source.TrackNo, loaded.trackNo);
            Assert.Equal(173, loaded.position);
            Assert.Equal(-17, loaded.notes.First().tuning);
        } finally { CloseTestShell(window); }
    }

    [AvaloniaFact]
    public async Task PastingRecreatesTheSoundButNotEffectsAndExtractingAnInstrumentTopLineKeepsItsWords() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false);
        var previous = Doc.PartsClipboard;
        try {
            window.Show();
            var vm = window.ViewModel;
            var tracks = vm.TracksViewModel;
            var p = Doc.Project;
            var track = p.tracks[0];
            var sound = PianoSource with { StateBase64 = "AQID" };
            var score = vm.StartInstrumentPart(sound, 173, track, notes: [
                new() { Key = 48, Tick = 0, Length = 720, Velocity = 30, Channel = 2 },
                new() { Key = 64, Tick = 240, Length = 240, Velocity = 73, Channel = 7 },
            ])!;
            Doc.StartUndoGroup();
            Doc.ExecuteCmd(new ChangeNoteLyricCommand(score, score.notes.Last(), "星"));
            Doc.EndUndoGroup();
            tracks.CopyParts();
            Assert.True(TrackVoiceSelection.Select(p, track, null));
            var count = Doc.GetUtvCopyCounts();
            tracks.PasteParts();
            Assert.Equal((count.Item1 + 1, 0, 0), Doc.GetUtvCopyCounts());
            var pasted = Assert.IsType<UVoicePart>(Assert.Single(tracks.SelectedParts));
            Assert.Equal(173, pasted.position);
            Assert.Equal(sound, p.tracks[pasted.trackNo].Sound);
            Assert.True(track.UsesSinger);
            Assert.NotSame(score.notes.Last(), pasted.notes.Last());
            var context = new PartsContextMenuArgs { Part = pasted };
            Assert.True(context.IsInstrument && context.HasMidiNotes && context.CanSplit);
            Assert.False(context.HasVocalNotes || context.IsVoicePart || context.HasWaveFile);
            await window.CopyMelodyAsync(pasted);
            var top = Assert.Single(p.parts.OfType<UVoicePart>().Where(s => s != score && s != pasted));
            Assert.True(p.tracks[top.trackNo].UsesSinger);
            Assert.Equal(new[] { (0, 48, "a"), (240, 64, "星"), (480, 48, "a") },
                top.notes.Select(n => (n.position, n.tone, n.lyric)));
            Assert.All(top.notes, n => Assert.Equal(240, n.duration));
            Assert.Equal((7, 73), (top.notes.ElementAt(1).Playing.Channel, top.notes.ElementAt(1).Playing.Velocity));
            Assert.Equal(2, pasted.notes.Count);
            Doc.Undo();
            Doc.Undo();
            Assert.Same(score, Assert.Single(p.parts));
            Assert.Single(p.tracks);
        } finally {
            Doc.PartsClipboard = previous;
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public void DrawingOverSustainedKeysAndExtendingAToneDoesNotMoveTheOtherChordVoices() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var p = Doc.Project;
        var score = vm.StartInstrumentPart(PianoSource, 0, p.tracks[0], notes: [
            new() { Key = 56, Length = 960, Channel = 4, Velocity = 80 },
            new() { Key = 67, Tick = 600, Length = 600, Channel = 5, Velocity = 90 }
        ])!;
        var original = score.notes.ToArray();
        Doc.SearchAllLegacyPlugins();
        using var piano = new PianoRoll(new PianoRollViewModel());
        piano.InitializePianoRollWindowAsync();
        var window = new Window { Width = 1260, Height = 780, Content = piano };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            Layout();
            Doc.ExecuteCmd(new LoadPartNotification(score, p, 0));
            var roll = piano.ViewModel.NotesViewModel;
            var canvas = Assert.Single(piano.GetVisualDescendants().OfType<NotesCanvas>());
            piano.ViewModel.ToolIndex = 1;
            piano.ViewModel.PenToolIndex = 0;
            roll.PlayTone = false;
            roll.IsSnapOn = true;
            roll.SnapDiv = 16;
            roll.TickOffset = 0;
            roll.TickWidth = .18;
            roll.TrackHeight = 18;
            roll.TrackOffset = 57;
            // InputHitTest reads the last composed scene. Flush the transition
            // from the empty voice shell to the instrument score before aiming.
            Layout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Layout();
            Assert.True(roll.IsInstrument);
            Point At(int tick, int key) {
                var at = roll.TickToneToPoint(tick, key) + new Point(0, roll.TrackHeight / 2);
                return canvas.TranslatePoint(at, window)!.Value;
            }
            void Drag(Point start, Point end) {
                var hit = window.InputHitTest(start) as Visual;
                if (hit != canvas) {
                    string chain = hit == null ? "none" : string.Join(" > ", hit.GetSelfAndVisualAncestors()
                        .Select(v => $"{v.GetType().Name}#{v.Name} {v.Bounds}"));
                    log.WriteLine($"At {start}, canvas={canvas.TranslatePoint(default, window)} " +
                        $"{canvas.Bounds}, zoom={roll.TickWidth}/{roll.TrackHeight}, " +
                        $"offset={roll.TickOffset}/{roll.TrackOffset}, hit={chain}");
                }
                Assert.Same(canvas, hit);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left);
                Layout();
                Assert.False(Doc.HasOpenUndoGroup);
            }
            Drag(At(265, 60), At(400, 60));
            var added = Assert.Single(score.notes.Where(n => n.tone == 60));
            Assert.Equal("a", added.lyric);
            Assert.InRange(added.position, 1, 599);
            Assert.Equal(960, original[0].duration);
            Drag(At(added.End, 60) - new Point(2, 0), At(795, 60));
            Assert.True(added.End > 600);
            Assert.Equal((0, 960), (original[0].position, original[0].duration));
            Assert.Equal((600, 600), (original[1].position, original[1].duration));
            Assert.All(score.notes, note => Assert.False(note.OverlapError));
            Doc.Undo();
            Doc.Undo();
            Assert.Equal(original, score.notes.ToArray());
        } finally { window.Close(); }
    }

    [AvaloniaFact]
    public void MidiInTheSharedRollLayersAppendsAndReplacesAsSingleUndoSteps() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var project = Doc.Project;
        var part = vm.StartInstrumentPart(PianoSource, 120, project.tracks[0],
            notes: [new() { Key = 64, Tick = 60, Length = 300 }])!;
        using var roll = new NotesViewModel();
        Doc.ExecuteCmd(new LoadPartNotification(part, project, 120));
        var first = part.notes.Single();
        Doc.StartUndoGroup();
        Doc.ExecuteCmd(new ChangeNoteLyricCommand(part, first, "风"));
        Doc.EndUndoGroup();
        var before = part.Duration;
        var file = Path.Combine(folder.FullName, "held.mid");
        new UInstrumentClip { PluginName = "Input", Notes = [
            new() { Tick = 0, Length = 9630, Key = 42, Velocity = 83, Channel = 4 },
            new() { Tick = 810, Length = 80, Key = 75, Velocity = 55, Channel = 12 }
        ] }.ExportMidi(file, project, 120);
        var notes = UInstrumentClip.ImportMidi(file, project.resolution);
        var target = InstrumentEditTarget.Capture(roll)!;
        Assert.True(target.Write(notes, InstrumentImportMode.Layer, "instrument.panel.midi"));
        Assert.Equal(2, roll.Selection.Count);
        Assert.True(part.Duration >= 9630);
        Assert.False(target.Write(notes, InstrumentImportMode.Replace, "instrument.panel.midi"));
        Assert.Equal(3, part.notes.Count);
        Assert.Equal("风", first.lyric);
        Assert.All(roll.Selection.ToList(), n => Assert.Equal("a", n.lyric));
        var exported = InstrumentScore.ToClip(project.tracks[0], part);
        exported.ExportMidi(file, project, part.position);
        var bass = UInstrumentClip.ImportMidi(file, project.resolution).Single(n => n.Key == 42);
        Assert.Equal((0, 9630, 83, 4), (bass.Tick, bass.Length, bass.Velocity, bass.Channel));
        Doc.Undo();
        Assert.Equal(before, part.Duration);
        Assert.Same(first, part.notes.Single());
        target = InstrumentEditTarget.Capture(roll)!;
        Assert.True(target.Write(notes, InstrumentImportMode.Append, "instrument.panel.midi"));
        Assert.Equal(360, part.notes.Single(n => n.tone == 42).position);
        var both = roll.Selection.ToList();
        Doc.StartUndoGroup();
        Doc.ExecuteCmd(new MoveNoteCommand(part, both, 12000, 0));
        Doc.EndUndoGroup();
        Assert.True(part.Duration >= part.notes.Max(n => n.End));
        Doc.Undo();
        Doc.StartUndoGroup();
        Doc.ExecuteCmd(new ResizeNoteCommand(part, both, 12000));
        Doc.EndUndoGroup();
        Assert.True(part.Duration >= part.notes.Max(n => n.End));
        Doc.Undo();
        Assert.True(InstrumentEditTarget.Capture(roll)!.Write(notes, InstrumentImportMode.Replace, "instrument.panel.midi"));
        Assert.Equal(2, part.notes.Count);
        Assert.DoesNotContain(first, part.notes);
        Doc.Undo();
        Assert.Equal("风", part.notes.Single(n => n.tone == 64).lyric);
        Doc.Undo();
        Assert.Same(first, Assert.Single(part.notes));
        Assert.Equal(before, part.Duration);
    }

    [AvaloniaFact]
    public void PatchChangesApplyToTheTrackAndRetainFullUndoAfterReopen() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var project = Doc.Project;
        var track = project.tracks[0];
        using var header = new TrackHeaderViewModel(track);
        Assert.Null(TrackPatchTarget.Capture(track));
        var score = vm.StartInstrumentPart(PianoSource, 0, track, notes: [new()])!;
        Assert.False(header.HasPatchEditor);
        var sound = UTrackSound.Instrument("test:patch", "Studio Piano", "AQI=");
        vm.SetTrackSource(sound, track, 0);
        Assert.True(header.HasPatchEditor);
        var before = Doc.GetUtvCopyCounts();
        var target = TrackPatchTarget.Capture(track)!;
        Assert.True(target.Apply("AQI="));
        Assert.Throws<InvalidDataException>(() => target.Apply("invalid!"));
        Assert.Equal(before, Doc.GetUtvCopyCounts());
        Assert.True(target.Apply("BAUG"));
        Assert.False(target.Apply(null));
        Assert.Equal("BAUG", track.Sound!.StateBase64);
        Assert.Same(score, Assert.Single(project.parts));
        Assert.Equal((before.Undo + 1, 0, 0), Doc.GetUtvCopyCounts());
        var file = Path.Combine(folder.FullName, "patch.utv");
        Assert.True(vm.SaveProject(file));
        vm.OpenProject([file]);
        Assert.Equal("BAUG", Doc.Project.tracks[0].Sound!.StateBase64);
        Doc.Undo();
        Assert.Equal(sound, Doc.Project.tracks[0].Sound);
        Doc.Undo();
        Assert.Equal(PianoSource, Doc.Project.tracks[0].Sound);
        Assert.False(target.Apply(null));
    }

    [AvaloniaFact]
    public async Task UnavailableInstrumentEditorCanBeCancelledWithoutChangingTheTrack() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1100, Height = 760 };
        try {
            window.Show();
            var project = Doc.Project;
            var track = project.tracks[0];
            var missing = UTrackSound.Instrument("test:missing-editor", "Missing");
            var part = window.ViewModel.StartInstrumentPart(missing, 0, track)!;
            await window.OpenPartFromLyrics(part);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var before = Doc.GetUtvCopyCounts();
            var roll = Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>());
            Assert.True(roll.ScorePatch.IsEffectivelyVisible);
            Click(roll.ScorePatch);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var dialog = Assert.Single(window.GetVisualDescendants().OfType<InstrumentPatchDialog>());
            Assert.True(dialog.CancelButton.IsEffectivelyVisible);
            Assert.False(dialog.ApplyPatch.IsEnabled);
            Assert.Equal("Missing", dialog.InstrumentName.Text);
            Click(dialog.CancelButton);
            Assert.True(dialog.IsClosed);
            Assert.Equal(before, Doc.GetUtvCopyCounts());
            Assert.Same(missing, track.Sound);
            Assert.Same(part, Assert.Single(project.parts));
        } finally { CloseTestShell(window); }
    }

    [AvaloniaFact]
    public async Task InlineKeyboardOverdubStaysInTheOpenRollAndKeepsOneUndoOrDiscards() {
        var player = PlaybackManager.Inst;
        var previousAudio = player.AudioOutput;
        var device = new OpenUtau.Test.Core.Vst.LiveInstrumentPlaybackTests.Device();
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1280, Height = 820 };
        PianoRoll? piano = null;
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        void KeyEvent(Key key, bool down = true) {
            var args = new KeyEventArgs { RoutedEvent = down ? InputElement.KeyDownEvent : InputElement.KeyUpEvent, Key = key };
            piano!.RaiseEvent(args);
            Assert.True(args.Handled, key.ToString());
        }
        async Task Until(Func<bool> ready) {
            for (int i = 0; i < 500 && !ready(); i++) { await Task.Delay(10); Layout(); }
            Assert.True(ready(), piano?.ScoreTakeStatus.Text);
        }
        async Task Advance(int blocks) {
            var buffer = new float[512];
            for (int i = 0; i < blocks; i++) {
                Assert.Equal(buffer.Length, device.Output.Read(buffer, 0, buffer.Length));
                device.Position += buffer.Length * sizeof(float);
            }
            await Task.Delay(65);
            Layout();
        }
        try {
            window.Show();
            player.AudioOutput = device;
            var project = Doc.Project;
            var track = project.tracks[0];
            var part = window.ViewModel.StartInstrumentPart(PianoSource, 480, track, notes: [
                new() { Tick = 600, Length = 960, Key = 52, Velocity = 68 }
            ])!;
            var original = part.notes.Single();
            await window.OpenPartFromLyrics(part);
            Doc.ExecuteCmd(new SetPlayPosTickNotification(720));
            Layout();
            piano = Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>());
            var before = Doc.GetUtvCopyCounts();
            Preferences.Default.InstrumentChannel = 11;
            Preferences.Default.InstrumentVelocity = 93;
            Click(piano.ScoreRecord);
            Layout();
            Assert.True(piano.ScoreRecordBar.IsEffectivelyVisible && piano.ScoreTakeStart.IsEffectivelyVisible);
            Assert.Equal(new Size(28, 28), piano.ScoreRecord.Bounds.Size);
            Assert.False(string.IsNullOrWhiteSpace(Avalonia.Automation.AutomationProperties.GetName(piano.ScoreRecord)));
            Assert.NotNull(ToolTip.GetTip(piano.ScoreRecord));
            Assert.Equal(0, piano.ScoreInput.SelectedIndex);
            piano.ScoreCountIn.IsChecked = false;
            Click(piano.ScoreTakeStart);
            await Until(() => device.Started.CurrentCount == 1);
            Assert.True(piano.ScoreTakeLayer.IsEffectivelyVisible && piano.IsTaking);
            await Advance(8);
            await Until(() => piano.ScoreTakeLayer.Recording?.Clock.Now != null);
            KeyEvent(Key.A);
            KeyEvent(Key.A);
            KeyEvent(Key.D);
            Assert.Equal(2, piano.ScoreTakeLayer.Recording!.Take.Active.Count);
            await Advance(34);
            KeyEvent(Key.A, false);
            KeyEvent(Key.D, false);
            Assert.Same(original, Assert.Single(part.notes));
            KeyEvent(Key.Space);
            await Until(() => !piano.IsTaking);
            Assert.Equal(3, part.notes.Count);
            Assert.Contains(original, part.notes);
            Assert.Equal(new[] { 60, 64 }, part.notes.Except([original]).Select(n => n.tone).Order().ToArray());
            Assert.All(part.notes.Except([original]), n => {
                Assert.Equal((93, 11), (n.Playing.Velocity, n.Playing.Channel));
                Assert.InRange(n.position, 240, 370);
                Assert.True(n.duration > 0);
                Assert.Equal("a", n.lyric);
            });
            Assert.Equal((before.Undo + 1, 0, 0), Doc.GetUtvCopyCounts());
            Doc.Undo();
            Assert.Same(original, Assert.Single(part.notes));
            var undone = Doc.GetUtvCopyCounts();
            device.Position = 0;
            Click(piano.ScoreTakeStart);
            await Until(() => device.Started.CurrentCount == 2);
            await Advance(8);
            await Until(() => piano.ScoreTakeLayer.Recording?.Clock.Now != null);
            KeyEvent(Key.W);
            await Advance(4);
            KeyEvent(Key.Escape);
            await Until(() => !piano.IsTaking);
            Assert.Equal(undone, Doc.GetUtvCopyCounts());
            Assert.Same(original, Assert.Single(part.notes));
            Assert.True(TrackVoiceSelection.Select(project, track, null));
            Layout();
            Assert.False(piano.ScoreRecordBar.IsEffectivelyVisible || piano.ScoreRecord.IsEffectivelyVisible);
        } finally {
            if (piano?.IsTaking == true) {
                Click(piano.ScoreTakeDiscard);
                await Until(() => !piano.IsTaking);
            }
            player.StopPlayback();
            await player.ReleaseInstrumentsAsync();
            player.AudioOutput = previousAudio;
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public async Task LibraryDropsRespectScrolledHeadersPlayheadAndSamplePositionsWithoutReplacingLyrics() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1400, Height = 800 };
        var vm = window.ViewModel;
        var singer = UTVocalTests.CreateWorkspaceBank(folder.FullName);
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            var project = Doc.Project;
            var track = project.tracks.Single();
            var part = vm.StartInstrumentPart(PianoSource, 840, track, notes: [
                new() { Key = 50, Length = 200, Velocity = 53, Channel = 2 }
            ])!;
            var note = part.notes.Single();
            Doc.StartUndoGroup();
            Doc.ExecuteCmd(new ChangeNoteLyricCommand(part, note, "桥"));
            Doc.EndUndoGroup();
            var canvas = window.FindControl<PartsCanvas>("partsCanvas")!;
            var header = window.FindControl<Control>("ArrangementHeaders")!;
            var tracks = vm.TracksViewModel;
            tracks.TrackHeight = 84;
            tracks.TickOffset = tracks.TrackOffset = 0;
            Doc.ExecuteCmd(new SetPlayPosTickNotification(173));
            Layout();
            var atHeader = window.LibraryTargetAt(header.TranslatePoint(new Point(18, 22), window)!.Value, false)!;
            Assert.Equal(new LibraryTarget(track, 173), atHeader);
            var voice = new LibraryAsset(project, Singer: singer);
            await window.DropLibraryItem(voice, atHeader);
            Assert.True(track.UsesSinger);
            Assert.Same(singer, track.Singer);
            var plugin = new LibraryAsset(project, PluginUid: BuiltinInstruments.Pad);
            await window.DropLibraryItem(plugin, atHeader);
            Assert.Equal(BuiltinInstruments.Pad, track.Sound!.PluginUid);
            Assert.Equal("桥", note.lyric);
            Assert.Same(part, Assert.Single(project.parts));
            Assert.Single(project.tracks);
            var audio = new LibraryAsset(project, Sample: AudioFile("sample.wav"));
            var point = tracks.TickTrackToPoint(761, 0) + new Point(.01 * tracks.TickWidth, 38);
            var location = window.LibraryTargetAt(canvas.TranslatePoint(point, window)!.Value, true)!;
            Assert.Equal(new LibraryTarget(track, 761), location);
            await window.DropLibraryItem(audio, location);
            var wave = Assert.Single(project.parts.OfType<UWavePart>());
            await wave.Peaks;
            Assert.True(track.IsInstrument);
            Assert.Equal((0, 761), (wave.trackNo, wave.position));
            Assert.Single(project.tracks);
            Doc.Undo();
            Doc.Undo();
            Assert.True(track.UsesSinger && track.Singer == singer);
            Doc.Undo();
            Assert.Equal(PianoSource, track.Sound);
            Assert.Same(note, Assert.Single(part.notes));
            Assert.Equal(("桥", 53, 2), (note.lyric, note.Playing.Velocity, note.Playing.Channel));
            Assert.Null(window.LibraryTargetAt(new Point(-1, -1), false));
            var after = window.LibraryTargetAt(canvas.TranslatePoint(new Point(10, tracks.TrackHeight + 8), window)!.Value, false)!;
            Assert.Null(after.Track);
            await window.DropLibraryItem(plugin, after);
            Assert.Equal(BuiltinInstruments.Pad, project.tracks.Last().Sound!.PluginUid);
            Assert.Equal(2, project.tracks.Count);
            for (int i = 0; i < 10; i++) vm.SetTrackSource(UTrackSound.Sample, null, 0);
            Layout();
            tracks.TrackOffset = 2.25;
            Layout();
            var fromList = window.LibraryTargetAt(header.TranslatePoint(new Point(18, 90), window)!.Value, false)!;
            var fromGrid = window.LibraryTargetAt(canvas.TranslatePoint(new Point(40, 90), window)!.Value, false)!;
            Assert.Same(project.tracks[3], fromList.Track);
            Assert.Same(fromList.Track, fromGrid.Track);
            var before = Doc.GetUtvCopyCounts();
            await window.DropLibraryItem(plugin with { PluginUid = "test:foreign-uid" }, fromGrid);
            await window.DropLibraryItem(voice with { Project = Ustx.Create() }, fromGrid);
            Assert.Equal(before, Doc.GetUtvCopyCounts());
        } finally {
            await PlaybackManager.Inst.ReleaseInstrumentsAsync();
            CloseTestShell(window);
        }
    }

    [AvaloniaFact]
    public void SelectedInstrumentNotesHaveIndependentFadeHandlesThatCommitOnlyOnMouseUp() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var p = Doc.Project;
        var score = vm.StartInstrumentPart(PianoSource, 0, p.tracks[0], notes: [
            new() { Key = 60, Tick = 120, Length = 960, Channel = 9, Velocity = 45 }
        ])!;
        var note = score.notes.Single();
        var initial = note.Playing;
        Doc.SearchAllLegacyPlugins();
        using var piano = new PianoRoll(new PianoRollViewModel());
        piano.InitializePianoRollWindowAsync();
        var window = new Window { Width = 1260, Height = 780, Content = piano };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        try {
            window.Show();
            Layout();
            Doc.ExecuteCmd(new LoadPartNotification(score, p, 0));
            var roll = piano.ViewModel.NotesViewModel;
            var canvas = Assert.Single(piano.GetVisualDescendants().OfType<NotesCanvas>());
            piano.ViewModel.ToolIndex = 0;
            roll.PlayTone = false;
            roll.IsSnapOn = true;
            roll.SnapDiv = 16;
            roll.TickOffset = 0;
            roll.TickWidth = .25;
            roll.TrackHeight = 20;
            roll.TrackOffset = 57;
            roll.SelectNote(note);
            Layout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Layout();

            void Pull(bool attack, double dx, bool cancel = false) {
                var body = NotesGeometry.NoteBodyRect(roll.TickToneToPoint(note.position, note.tone),
                    roll.TickToneToSize(note.duration, 1));
                var handles = NotesGeometry.FadeHandles(body, note.duration, note.Playing);
                var local = attack ? handles.Attack : handles.Release;
                Assert.Equal(attack, roll.HitTest.HitTestNote(local).hitFadeIn);
                var start = canvas.TranslatePoint(local, window)!.Value;
                var before = note.Playing;
                window.MouseMove(start);
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(start + new Point(dx, 0), RawInputModifiers.LeftMouseButton);
                Assert.Equal(before, note.Playing);
                if (cancel) piano.CancelActiveInput();
                window.MouseUp(start + new Point(dx, 0), MouseButton.Left);
                Layout();
                Assert.False(Doc.HasOpenUndoGroup);
                Assert.Equal((120, 960, "a"), (note.position, note.duration, note.lyric));
            }
            Pull(true, 43);
            Assert.Equal(initial with { FadeInTicks = 172 }, note.Playing);
            Pull(false, -28);
            Assert.Equal(initial with { FadeInTicks = 172, FadeOutTicks = 112 }, note.Playing);
            Pull(false, 80, cancel: true);
            Assert.Equal(112, note.Playing.FadeOutTicks);
            Doc.Undo();
            Assert.Equal(initial with { FadeInTicks = 172 }, note.Playing);
            Doc.Undo();
            Assert.Equal(initial, note.Playing);
            var tight = NotesGeometry.FadeHandles(new Rect(0, 0, 30, 15), 10,
                initial with { FadeInTicks = 10, FadeOutTicks = 10 });
            Assert.True(tight.Release.X - tight.Attack.X >= 10);
        } finally { window.Close(); }
    }

    [AvaloniaFact]
    public void CuttingAnOffGridKeyPreservesItsBoundsAndPutsTheTwoFadesOnlyOnTheOutside() {
        using var vm = new MainWindowViewModel();
        vm.NewProject();
        var p = Doc.Project;
        var part = vm.StartInstrumentPart(PianoSource, 0, p.tracks[0], notes: [
            new() { Tick = 67, Length = 494, Key = 67, Velocity = 51, Channel = 6 }
        ])!;
        var note = part.notes.Single();
        Doc.StartUndoGroup();
        Doc.ExecuteCmd(new ChangeNoteLyricCommand(part, note, "声"));
        Doc.ExecuteCmd(new SetNotePerformanceCommand(part, [note], a => a with { FadeInTicks = 10, FadeOutTicks = 30 }));
        Doc.EndUndoGroup();
        var data = note.Playing;
        int duration = part.Duration;
        Doc.SearchAllLegacyPlugins();
        using var piano = new PianoRoll(new PianoRollViewModel());
        piano.InitializePianoRollWindowAsync();
        Doc.ExecuteCmd(new LoadPartNotification(part, p, 0));
        var roll = piano.ViewModel.NotesViewModel;
        roll.TickOffset = 0;
        roll.TickWidth = .25;
        roll.IsSnapOn = true;
        roll.SnapDiv = 16;
        Point At(int tick) => roll.TickToneToPoint(tick, 67);
        var cutting = new NoteSplitEditState(new Border(), piano.ViewModel, piano, note);
        Assert.True(cutting.BeginKeyboardSplit(At(232)));
        Assert.Equal(240, note.End);
        cutting.MoveKeyboardSplit(At(452));
        Assert.Equal(480, note.End);
        cutting.MoveKeyboardSplit(At(357));
        cutting.EndKeyboardSplit();
        Assert.Equal((67, 360, "声"), (note.position, note.End, note.lyric));
        var right = part.notes.Last();
        Assert.Equal((360, 561, 67, "a"), (right.position, right.End, right.tone, right.lyric));
        Assert.Equal(data with { FadeOutTicks = 0 }, note.Playing);
        Assert.Equal(data with { FadeInTicks = 0 }, right.Playing);
        Assert.Equal(duration, part.Duration);
        Doc.Undo();
        Assert.Same(note, Assert.Single(part.notes));
        Assert.Equal(data, note.Playing);
        Assert.Equal(561, note.End);
        roll.IsSnapOn = false;
        cutting = new NoteSplitEditState(new Border(), piano.ViewModel, piano, note);
        Assert.True(cutting.BeginKeyboardSplit(At(197)));
        cutting.EndKeyboardSplit();
        Assert.Equal(197, note.End);
        Doc.Undo();
        Doc.StartUndoGroup();
        var free = roll.MaybeAddNote(At(711), false, cmd => { Doc.ExecuteCmd(cmd); return true; });
        Doc.EndUndoGroup();
        Assert.Equal(711, free!.position);
        Doc.Undo();
        Assert.Same(note, Assert.Single(part.notes));
    }

    [AvaloniaFact]
    public async Task DragPickedNotesOntoAnotherTrackAndReturnByMenuWithLyricsAndHistoryIntact() {
        var window = new MainWindow(skipWelcome: true, checkForUpdates: false) { Width = 1590, Height = 1100 };
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        var vm = window.ViewModel;
        try {
            window.Show();
            var project = Doc.Project;
            var part = vm.StartInstrumentPart(PianoSource, 173, project.tracks[0], notes: [
                new() { Key = 60, Tick = 111, Length = 240, Channel = 5, Velocity = 84 },
                new() { Key = 62, Tick = 411, Length = 180, Channel = 9, Velocity = 60 },
                new() { Key = 56, Tick = 0, Length = 865, Channel = 1, Velocity = 42 }
            ])!;
            var selected = part.notes.Skip(1).ToList();
            Doc.StartUndoGroup();
            Doc.ExecuteCmd(new ChangeNoteLyricCommand(part, selected[0], "云"));
            Doc.ExecuteCmd(new SetNotePerformanceCommand(part, selected, a => a with { FadeOutTicks = 40 }));
            Doc.EndUndoGroup();
            var voice = vm.SetTrackSource(UTrackSound.Singer, null, 0)!;
            vm.SetTrackSource(UTrackSound.Sample, null, 0);
            await window.OpenPartFromLyrics(part);
            Layout();
            var piano = Assert.Single(window.GetVisualDescendants().OfType<PianoRoll>());
            var roll = piano.ViewModel.NotesViewModel;
            var canvas = Assert.Single(piano.GetVisualDescendants().OfType<NotesCanvas>());
            var header = window.FindControl<Control>("ArrangementHeaders")!;
            var feedback = window.FindControl<Control>("LibraryDropFeedback")!;
            var tracks = vm.TracksViewModel;
            tracks.TrackOffset = 0;
            tracks.TickOffset = 0;
            tracks.TrackHeight = 64;
            piano.ViewModel.ToolIndex = 0;
            roll.PlayTone = false;
            roll.TickWidth = .25;
            roll.TrackHeight = 18;
            roll.TrackOffset = 60;
            roll.TickOffset = 0;
            roll.SelectNote(selected[0]);
            roll.SelectNote(selected[1], false);
            Layout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Layout();
            Assert.Single(piano.MoveNotesMenu()!.Items!); // sample and source are excluded
            var start = canvas.TranslatePoint(roll.TickToneToPoint(200, 60) + new Point(0, roll.TrackHeight / 2), window)!.Value;
            Assert.Same(canvas, window.InputHitTest(start));
            var dest = header.TranslatePoint(new Point(25, (voice.TrackNo + .5) * tracks.TrackHeight), window)!.Value;
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(start + new Point(18, -25), RawInputModifiers.LeftMouseButton);
            window.MouseMove(dest, RawInputModifiers.LeftMouseButton);
            Assert.True(feedback.IsVisible);
            window.MouseUp(dest, MouseButton.Left);
            Layout();
            Assert.False(feedback.IsVisible);
            Assert.False(Doc.HasOpenUndoGroup);
            Assert.Equal(56, Assert.Single(part.notes).tone);
            var target = project.parts.OfType<UVoicePart>().Single(p => p.trackNo == voice.TrackNo);
            Assert.Equal(284, target.position);
            Assert.Equal(new[] { "云", "a" }, target.notes.Select(n => n.lyric));
            Assert.Equal(new[] { (0, 60), (300, 62) }, target.notes.Select(n => (n.position, n.tone)));
            Assert.Equal((5, 84, 40), (target.notes.First().Playing.Channel, target.notes.First().Playing.Velocity,
                target.notes.First().Playing.FadeOutTicks));
            await window.OpenPartFromLyrics(target);
            roll.SelectNote(target.notes.First());
            roll.SelectNote(target.notes.Last(), false);
            var menu = Assert.Single(piano.MoveNotesMenu()!.Items!);
            Assert.Contains(PianoSource.Name!, menu.Header);
            menu.Command!.Execute(null);
            Layout();
            Assert.Empty(target.notes);
            Assert.Equal(new[] { (0, 56), (111, 60), (411, 62) }, part.notes.Select(n => (n.position, n.tone)));
            string path = Path.Combine(folder.FullName, "picked-notes.utv");
            Assert.True(vm.SaveProject(path));
            vm.OpenProject([path]);
            var loaded = Doc.Project.parts.OfType<UVoicePart>().Single(p => p.trackNo == 0);
            Doc.Undo();
            Assert.Single(loaded.notes);
            Doc.Undo();
            Assert.Same(loaded, Assert.Single(Doc.Project.parts));
            Assert.Equal(new[] { (0, 56), (111, 60), (411, 62) }, loaded.notes.Select(n => (n.position, n.tone)));
            Assert.Equal("云", loaded.notes.ElementAt(1).lyric);
            Doc.Redo();
            Doc.Redo();
            Assert.Equal(40, loaded.notes.Last().Playing.FadeOutTicks);
        } finally { CloseTestShell(window); }
    }

    [AvaloniaFact]
    public void VocalOnlyExportsFollowTrackRoleWithoutLosingOriginalPartNumbers() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        project.tracks.Add(new UTrack(project) { TrackNo = 1, Sound = PianoSource });
        project.tracks.Add(new UTrack(project) { TrackNo = 2, Sound = UTrackSound.Sample });
        var keys = InstrumentScore.CreatePart(project, 1, 0, "Keys", [new() { Key = 60, Length = 120 }]);
        var voice = InstrumentScore.CreatePart(project, 0, 40, "Voice", [new() { Key = 66, Length = 120 }]);
        project.parts.Add(keys);
        project.parts.Add(new UVoicePart { trackNo = 0 });
        project.parts.Add(voice);
        Assert.Equal((2, voice), Assert.Single(MainWindow.SingingParts(project)));
        voice.trackNo = 2;
        Assert.Empty(MainWindow.SingingParts(project));
        project.tracks[1].Sound = UTrackSound.Singer;
        Assert.Equal((0, keys), Assert.Single(MainWindow.SingingParts(project)));
    }
}
