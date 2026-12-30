using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views;

internal sealed record LibraryAsset(UProject Project, USinger? Singer = null, string? PluginUid = null, string? Sample = null);
internal sealed record LibraryTarget(UTrack? Track, int Tick);

public partial class MainWindow {
    static readonly DataFormat<LibraryAsset> LibraryFormat =
        DataFormat.CreateInProcessFormat<LibraryAsset>("UTvTU.TrackLibraryAsset");
    (PointerPressedEventArgs Input, Point Start, LibraryAsset Item)? libraryDrag;

    void OnSidebarPointerPressed(object? sender, PointerPressedEventArgs args) {
        if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed || !CanDropLibraryItem) return;
        var project = DocManager.Inst.Project;
        var data = sender == MidiPanel && args.Source is IInputElement input
            ? FindSelfOrAncestor<Button>(input)?.DataContext
            : (sender as Control)?.DataContext;
        LibraryAsset? item = data switch {
            SingerItem voice => new(project, Singer: voice.Singer),
            SampleItem audio => new(project, Sample: audio.Path),
            VstPluginItem plugin => new(project, PluginUid: plugin.Uid),
            _ => null,
        };
        if (item == null) return;
        ClearLibraryDrag();
        libraryDrag = (args, args.GetPosition(this), item);
        // Also observe a button that captured the pointer and a pointer which
        // has already left a short row. A click must never fire after a drag.
        AddHandler(PointerMovedEvent, OnLibraryMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, ClearLibraryDrag, RoutingStrategies.Tunnel);
        Deactivated += ClearLibraryDrag;
    }

    void ClearLibraryDrag(object? sender = null, EventArgs? e = null) {
        if (libraryDrag == null) return;
        libraryDrag = null;
        RemoveHandler(PointerMovedEvent, OnLibraryMoved);
        RemoveHandler(PointerReleasedEvent, ClearLibraryDrag);
        Deactivated -= ClearLibraryDrag;
    }

    async void OnLibraryMoved(object? sender, PointerEventArgs args) {
        if (libraryDrag is not { } drag || args.Pointer != drag.Input.Pointer) return;
        if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { ClearLibraryDrag(); return; }
        var delta = args.GetPosition(this) - drag.Start;
        if (Math.Abs(delta.X) < 5 && Math.Abs(delta.Y) < 5) return;
        ClearLibraryDrag();
        args.Pointer.Capture(null);
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(LibraryFormat, drag.Item));
        try {
            await DragDrop.DoDragDropAsync(drag.Input, data, DragDropEffects.Copy);
        } finally { HideLibraryTarget(); }
    }

    bool CanDropLibraryItem => CanTargetArrangement && !DocManager.Inst.HasOpenUndoGroup;

    bool CanTargetArrangement => !shellDisposed && !ToolDialogHost.IsBlocking && !ToolWorkspaceHost.IsVisible &&
        !PreferencesHost.IsVisible && !OverlayLayer.IsVisible && !homeBusy && renderTool?.IsRendering != true &&
        !PlaybackManager.Inst.IsRecording;

    internal LibraryTarget? LibraryTargetAt(Point position, bool sample) =>
        CanDropLibraryItem ? ArrangementTargetAt(position, sample) : null;

    LibraryTarget? ArrangementTargetAt(Point position, bool sample, int? headerTick = null) {
        if (!CanTargetArrangement) return null;
        var tracks = viewModel.TracksViewModel;
        bool Inside(Control control, out Point point) {
            point = this.TranslatePoint(position, control) ?? new Point(-1, -1);
            return control.IsEffectivelyVisible && new Rect(control.Bounds.Size).Contains(point);
        }
        int tick = headerTick ?? Math.Max(0, DocManager.Inst.playPosTick);
        if (Inside(partsCanvas, out var row)) {
            if (sample) tick = Math.Max(0, tracks.PointToTick(row));
            else tracks.PointToLineTick(row, out tick, out _);
        } else if (!Inside(ArrangementHeaders, out row)) return null;
        int index = tracks.PointToTrackNo(row);
        var track = DocManager.Inst.Project.tracks.ElementAtOrDefault(index);
        return new(track, tick);
    }

    // An embedded piano roll owns its own pointer and undo group. Resolve the
    // same scrolling surfaces as a library drag, without a nested OS drag loop.
    internal LibraryTarget? NoteTargetAt(Control canvas, Point local, UVoicePart source, int firstTick) {
        var project = DocManager.Inst.Project;
        if (canvas.TranslatePoint(local, this) is { } point &&
                ArrangementTargetAt(point, false, firstTick) is { Track: { } track } target &&
                NoteTrackTransfer.Accepts(project, source, track)) {
            ShowArrangementTarget(target, true);
            return target;
        }
        HideLibraryTarget();
        return null;
    }

    internal void HideLibraryTarget() => LibraryDropFeedback.IsVisible = false;
    void OnLibraryDragLeave(object? sender, RoutedEventArgs args) => HideLibraryTarget();

    void OnLibraryDragOver(object? sender, DragEventArgs args) {
        if (args.DataTransfer.TryGetValue(LibraryFormat) is not { } item) return;
        args.Handled = true;
        bool sample = item.Sample != null;
        if (item.Project != DocManager.Inst.Project || LibraryTargetAt(args.GetPosition(this), sample) is not { } target) {
            args.DragEffects = DragDropEffects.None;
            HideLibraryTarget();
            return;
        }
        args.DragEffects = DragDropEffects.Copy;
        ShowArrangementTarget(target, sample);
    }

    void ShowArrangementTarget(LibraryTarget target, bool showStart) {
        var tracks = viewModel.TracksViewModel;
        var point = tracks.TickTrackToPoint(target.Tick, target.Track?.TrackNo ?? DocManager.Inst.Project.tracks.Count);
        TargetChannel.Margin = new Thickness(0, point.Y, 0, 0);
        TargetChannel.Height = TargetSample.Height = tracks.TrackHeight;
        TargetSample.IsVisible = showStart;
        TargetSample.Margin = new Thickness(point.X, point.Y, 0, 0);
        LibraryDropFeedback.IsVisible = true;
    }

    internal async Task DropLibraryItem(LibraryAsset item, LibraryTarget target) {
        var project = item.Project;
        var track = target.Track;
        if (!CanDropLibraryItem || !SoundTargetIsCurrent(project, track)) return;
        try {
            if (item.Sample is { } path) {
                // Audio is additive. Dropping it on a singing or instrument
                // track must not silence or reinterpret any existing notes.
                if (track == null || TrackSourceInfo.Read(project, track).Kind == TrackSourceKind.Empty)
                    viewModel.SetTrackSource(UTrackSound.Sample, track, target.Tick, sample: path);
                else viewModel.ImportAudioFiles([path], tick: target.Tick, destination: track);
                return;
            }
            if (!await ResolveLyrics(DraftPurpose.Replace) || !await CanOpenClip(null) ||
                    !CanDropLibraryItem || !SoundTargetIsCurrent(project, track)) return;
            if (item.Singer is { } singer) {
                if (track == null) viewModel.AddSingerTrack(singer);
                else if (TrackVoiceSelection.Select(project, track, singer)) viewModel.TracksViewModel.SelectTrack(track);
            } else if (item.PluginUid is { } uid &&
                    viewModel.PluginBrowser.FindInstruments(null).FirstOrDefault(p => p.Uid == uid) is { } plugin) {
                var sound = track?.Sound?.PluginUid == uid ? track.Sound : UTrackSound.Instrument(uid, plugin.Name);
                if (viewModel.SetTrackSource(sound, track, target.Tick) is { } selected)
                    PlaybackManager.Inst.AttachInstrument(project, selected);
            }
        } catch (Exception error) {
            if (!shellDisposed) await MessageBox.ShowError(this, error);
        }
    }
}
