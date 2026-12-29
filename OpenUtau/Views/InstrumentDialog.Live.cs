using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;

namespace OpenUtau.App.Views;

public partial class InstrumentDialog {
    CancellationTokenSource? mixCancellation;
    Task? mixTask;

    void RequestLive() {
        if (busy || plugin == null || !CommitGrid() || draft.Notes.Count == 0) return;
        var revision = DocManager.Inst.Revision;
        var related = RelatedClips((InstrumentScope)ApplyScope.SelectedIndex);
        if (related.Count == 0) _ = ApplyToTrack(related, revision);
        else Confirm(string.Format(Text("liveconfirm"), related.Count), Text("applylive"),
            () => _ = ApplyToTrack(related, revision));
    }

    bool CurrentTarget(DocRevision revision) =>
        !IsClosed && project == DocManager.Inst.Project && revision == DocManager.Inst.Revision &&
        !DocManager.Inst.HasOpenUndoGroup && (destination == null || project.tracks.Contains(destination)) &&
        (previous == null || (project.parts.Contains(previous) && previous.instrument == originalSound &&
            project.tracks.ElementAtOrDefault(previous.trackNo) == destination &&
            initialWindow == (previous.position, previous.skip, previous.trim)));

    async Task ApplyToTrack(IReadOnlyList<UWavePart> related, DocRevision revision) {
        if (busy || plugin == null) return;
        SetBusy(true);
        try {
            await StopMix();
            await Serialized(async () => {
                if (!CurrentTarget(revision)) {
                    SetStatus(ThemeManager.GetString("instrument.changed"), true);
                    return;
                }
                ClearTransport();
                if (session != null) {
                    await session.StopAsync(lifetime.Token);
                    if (!await SaveSound(captureDefault: originalSound == null && NewClip().StateBase64 == null)) return;
                } else if (!await SaveSound()) return;
                if (!CurrentTarget(revision) || !related.SequenceEqual(RelatedClips((InstrumentScope)ApplyScope.SelectedIndex))) {
                    SetStatus(ThemeManager.GetString("instrument.changed"), true);
                    return;
                }
                var part = PublishLive(project, previous, NewClip(), origin,
                    revision == initialRevision ? placeholder : null, destination, related);
                CommittedPart = part;
                // The editor can now go away without taking the instrument with it.
                if (PlaybackManager.Inst.AttachInstrument(project, part, session)) session = null;
                Close();
            });
        } finally { SetBusy(false); }
    }

    async void ToggleMix() {
        if (mixCancellation != null) { await StopMix(); return; }
        if (busy || plugin == null || !CommitGrid() || draft.Notes.Count == 0) return;
        var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        mixCancellation = request;
        mixTask = PlayMix(request);
        await mixTask;
    }

    async Task StopMix() {
        if (mixCancellation == null) return;
        mixCancellation.Cancel();
        if (mixTask is { } pending) await pending;
    }

    // The draft has its own live instrument but goes through the destination's
    // normal channel, FX and master. Do not hold the command queue during playback:
    // keys, plug-in controls and stop must still respond.
    async Task PlayMix(CancellationTokenSource request) {
        var revision = DocManager.Inst.Revision;
        UpdateButtons();
        ClearTransport();
        SetStatus(Text("preparingmix"));
        InstrumentAudition? worker = null;
        try {
            await Serialized(async () => {
                worker = await EnsureSession();
                await worker.StopAsync(lifetime.Token);
            });
            request.Token.ThrowIfCancellationRequested();
            if (worker == null || worker != session || !worker.IsAlive) return;
            if (!CurrentTarget(revision)) {
                SetStatus(ThemeManager.GetString("instrument.changed"), true);
                return;
            }
            if (!CommitGrid() || draft.Notes.Count == 0) return;
            var track = destination ?? (revision == initialRevision ? placeholder : null);
            int target = track == null ? project.tracks.Count : project.tracks.IndexOf(track);
            var clip = NewClip();
            clip.Live = true;
            var wave = PrepareWave(project, previous, clip, string.Empty, origin, target);
            bool page = Beats.IsVisible && LoopMix.IsChecked == true;
            if (page) wave = wave.ForMonitor(checked(origin + Beats.Pattern.Start), checked(origin + Beats.Pattern.End));
            int sent = draft.Revision;
            bool sending = false;
            bool repeat = LoopMix.IsChecked == true;
            async Task SendLatest() {
                sending = true;
                try {
                    await Serialized(async () => {
                        if (request.IsCancellationRequested || worker != session || draft.IsEditing || draft.InvalidIndex >= 0) return;
                        // Coalesce committed MIDI edits into at most one
                        // update per UI transport tick. Keep the pass bounds fixed.
                        sent = draft.Revision;
                        await worker.UpdateDraftAsync(project, wave, draft.Notes, request.Token);
                    });
                } finally { sending = false; }
            }
            SetStatus(Text(repeat ? "repeating" : "playingmix"));
            transport.Start();
            await PlaybackManager.Inst.AuditionInstrumentAsync(project, previous, wave, tick => {
                MoveCursor(tick - origin);
                if (sent != draft.Revision && !sending && !draft.IsEditing && draft.InvalidIndex < 0) _ = SendLatest();
            }, request.Token, worker, repeat, wholeRange: page);
        } catch (OperationCanceledException) when (request.IsCancellationRequested || IsClosed) { }
        catch (Exception error) {
            if (!IsClosed) ShowError(error);
            return;
        } finally {
            if (!IsClosed && worker is { IsAlive: true } && worker == session)
                await Serialized(() => worker.StopAsync(lifetime.Token));
            mixCancellation = null;
            request.Dispose();
            ClearTransport();
            if (!IsClosed) UpdateButtons();
        }
        if (!IsClosed) ShowHint();
    }
}
