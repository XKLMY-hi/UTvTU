using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.UTVocal;

/// <summary>
/// Materializes automatic pitch into untouched PITD regions. Capture selection on the UI
/// thread, query immutable phrases on the worker, then publish one undoable curve edit.
/// </summary>
public sealed class FillVocalPitch : BatchEdit {
    readonly UProject project;
    readonly UVoicePart part;
    readonly UTrack track;
    readonly UTVSinger singer;
    readonly int offset;
    readonly long generation;
    readonly HashSet<int> selectedPositions;
    readonly Action<int?> completed;

    public string Name => "utvocal.editpitch";
    public bool IsAsync => true;

    public FillVocalPitch(UProject project, UVoicePart part, IEnumerable<UNote> selected, Action<int?> completed) {
        this.project = project;
        this.part = part;
        this.completed = completed;
        track = project.tracks[part.trackNo];
        singer = track.Singer as UTVSinger
            ?? throw new ArgumentException("The part must be assigned to a UTVocal singer.", nameof(part));
        offset = part.position;
        generation = Interlocked.Read(ref part.phraseGeneration);
        selectedPositions = selected.Where(part.notes.Contains).Select(note => note.position + offset).ToHashSet();
    }

    public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) =>
        RunAsync(project, part, selectedNotes, docManager, (_, _) => { }, CancellationToken.None);

    public void RunAsync(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager,
            Action<int, int> setProgressCallback, CancellationToken cancellationToken) {
        if (project != this.project || part != this.part || selectedPositions.Count == 0) return;
        using var hold = PlaybackManager.Inst.HoldPreRender();
        try {
            cancellationToken.ThrowIfCancellationRequested();
            var ready = part.WaitPhraseSource(TimeSpan.FromSeconds(10), cancellationToken);
            var request = part.GetRenderRequest();
            if (Interlocked.Read(ref part.phraseGeneration) != generation) return;
            var phrases = request.phrases.Where(phrase => ReferenceEquals(phrase.singer, singer)
                && phrase.notes.Any(note => selectedPositions.Contains(note.position + phrase.position)
                    && phrase.phones.Any(phone => phone.noteIndex == note.noteIndex))).ToArray();
            var offsets = new SortedDictionary<int, int>();
            if (ready) {
                setProgressCallback(0, phrases.Length);
                for (int i = 0; i < phrases.Length; ++i) {
                    cancellationToken.ThrowIfCancellationRequested();
                    var phrase = phrases[i];
                    var preview = phrase.renderer.LoadRenderedPitch(phrase, cancellationToken);
                    if (preview != null) Collect(phrase, offset, preview, offsets);
                    setProgressCallback(i + 1, phrases.Length);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            docManager.PostOnUIThread(() => {
                if (cancellationToken.IsCancellationRequested || !CanApply(docManager, request.revision)) return;
                if (!ready || phrases.Length == 0 || docManager.ActiveUndoGroup != null) {
                    completed(null);
                    return;
                }
                var command = BuildCommand(project, part, offsets, out int added);
                if (command != null) {
                    docManager.StartUndoGroup("command.batch.note", true);
                    try { docManager.ExecuteCmd(command); }
                    finally { docManager.EndUndoGroup(); }
                }
                completed(added);
            });
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            // No partial edits, including when the worker is interrupted during startup.
        }
    }

    internal bool CanApply(DocManager doc, long revision) =>
        ReferenceEquals(doc.Project, project) && project.parts.Contains(part)
        && (uint)part.trackNo < project.tracks.Count && ReferenceEquals(track, project.tracks[part.trackNo])
        && ReferenceEquals(track.Singer, singer) && offset == part.position
        && generation == Interlocked.Read(ref part.phraseGeneration) && revision == part.GetRenderRequest().revision;

    internal static void Collect(RenderPhrase phrase, int partPosition, RenderPitchResult pitch,
            SortedDictionary<int, int> offsets) {
        int start = phrase.position - partPosition;
        var values = new List<(int x, float y)>();
        LoadRenderedPitch.CollectRenderedPitch(pitch, start, phrase.duration, [], values);
        int note = 0;
        foreach (var (tick, cents) in values) {
            if (tick < start || tick >= start + phrase.duration) continue;
            int k = PitchIndex(phrase, tick - start);
            if (IsEdited(phrase, k, ref note)) continue;
            int deviation = (int)Math.Round(cents - phrase.pitchesBeforeDeviation[k]);
            if (deviation != 0) offsets[tick] = deviation;
        }
    }

    // The renderer and the editor must agree on which frames belong to manual edits.
    internal static int PitchIndex(RenderPhrase phrase, double tick) =>
        Math.Clamp((int)Math.Round((tick + phrase.leading) / UCurve.interval), 0, phrase.pitches.Length - 1);

    internal static bool IsEdited(RenderPhrase phrase, int index, ref int note) {
        int tick = index * UCurve.interval - phrase.leading;
        while (note + 1 < phrase.notes.Length && tick >= phrase.notes[note + 1].position) note++;
        return Math.Abs(phrase.pitches[index] - phrase.notes[note].tone * 100) > .01
            || Math.Abs(phrase.pitches[index] - phrase.pitchesBeforeDeviation[index]) > .01;
    }

    internal static MergedSetCurveCommand? BuildCommand(UProject project, UVoicePart part,
            SortedDictionary<int, int> offsets, out int added) {
        added = 0;
        const string key = Format.Ustx.PITD;
        if (!project.expressions.TryGetValue(key, out var descriptor) || descriptor.type != UExpressionType.Curve)
            return null;
        var original = part.curves.FirstOrDefault(c => c.abbr == key);
        var masked = part.maskedCurves.FirstOrDefault(c => c.abbr == Format.Ustx.RPIT);
        var fill = new SortedDictionary<int, int>();
        foreach (var (x, value) in offsets) {
            if (x < 0 || x >= part.Duration || masked != null && masked.TrySample(x, out _)) continue;
            if (original != null && (original.xs.BinarySearch(x) >= 0 ||
                !original.IsEmptyBetween(x - UCurve.interval, x + UCurve.interval, 0))) continue;
            int y = (int)Math.Clamp(value, descriptor.min, descriptor.max);
            if (y == 0) continue;
            // Keep interpolation from spilling out of a voiced run. Merge once instead of
            // repeatedly shifting all later control points for each generated sample.
            fill.TryAdd(x - UCurve.interval, 0);
            fill[x] = y;
            fill.TryAdd(x + UCurve.interval, 0);
            added++;
        }
        if (added == 0) return null;
        if (original != null) {
            for (int i = 0; i < original.xs.Count; ++i) fill[original.xs[i]] = original.ys[i];
        }
        return new MergedSetCurveCommand(project, part, key, original?.xs.ToArray() ?? [], original?.ys.ToArray() ?? [],
            fill.Keys.ToArray(), fill.Values.ToArray());
    }
}
