using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core;

internal sealed record VocalMixDraft(UVoicePart Original, UVoicePart Preview);

public partial class PlaybackManager {
    // A and B use the same project clock, real channel inserts and accompaniment.
    // No transport notification, project edit or undo entry is needed for either.
    public async Task AuditionVocalVersionAsync(UProject project, UVoicePart part, VocalTake take, bool current,
            Action<double> tick, CancellationToken cancellation) {
        cancellation.ThrowIfCancellationRequested();
        var doc = DocManager.Inst;
        if (IsRecording || project != doc.Project || !project.parts.Contains(part) || doc.HasOpenUndoGroup ||
                (uint)part.trackNo >= project.tracks.Count) throw new InvalidOperationException("takes.stale");
        var track = project.tracks[part.trackNo];
        if (track.Muted || MasterMuted) throw new InvalidOperationException("takes.muted");
        if (track.Singer is not { Found: true }) throw new InvalidOperationException("takes.unavailable");
        var preview = VocalVersions.Preview(project, part, take, current);
        var revision = doc.Revision;
        int from = checked(part.position + take.Start);
        int to = checked(part.position + take.End);
        StopPreview();
        StopPlayback();
        int epoch = Volatile.Read(ref renderEpoch);
        using var hold = HoldPreRender();
        await preview.PreparePreviewAsync(project, track, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (epoch != Volatile.Read(ref renderEpoch) || revision != doc.Revision || project != doc.Project ||
                !project.parts.Contains(part) || IsRecording) throw new InvalidOperationException("takes.stale");
        if (!preview.renderPhrases.Any(p => p.end > from && p.position < to))
            throw new InvalidOperationException("takes.unavailable");
        // Keep the onset of the first consonant and a short release audible.
        var axis = project.timeAxis;
        int start = Math.Max(0, axis.MsPosToTickPos(axis.TickPosToMsPos(from) - 100));
        int end = axis.MsPosToTickPos(axis.TickPosToMsPos(to) + 140);
        await PlayRangeAsync(project, start, end, tick, cancellation, null, false, null, new VocalMixDraft(part, preview));
    }
}
