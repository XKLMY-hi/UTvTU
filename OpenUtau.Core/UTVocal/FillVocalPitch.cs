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
    readonly Pipeline.DocRevision documentRevision;
    readonly Dictionary<int, (UNote Note, int Start, int End)> selection;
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
        documentRevision = DocManager.Inst.Revision;
        var targets = selected.ToHashSet();
        selection = part.notes.Select((note, index) => (note, index))
            .Where(item => targets.Contains(item.note))
            .ToDictionary(item => item.index, item => (item.note, item.note.position, item.note.End));
    }

    public sealed record Range(int Start, int End, int Notes, int Selected, string Lyrics);

    /// <summary>One immutable phonemizer grouping, used for both the confirmation and the inference.</summary>
    public sealed class Scope {
        readonly FillVocalPitch owner;
        readonly long revision;
        readonly RenderPhrase[] phrases;
        public IReadOnlyList<Range> Ranges { get; }
        public int Selected => owner.selection.Count;
        public int Extra { get; }
        public int Missing { get; }
        public UTVPhraseProblem? Problem { get; }
        public bool Ready => Missing == 0 && phrases.Length > 0 && Problem == null
            && owner.singer.Capabilities.SupportsPitchPreview;
        public bool IsCurrent(DocManager doc) => owner.CanApply(doc, revision);

        internal Scope(FillVocalPitch owner, long revision, RenderPhrase[] candidates, CancellationToken token) {
            this.owner = owner;
            this.revision = revision;
            var included = new List<RenderPhrase>();
            var ranges = new List<Range>();
            var covered = new HashSet<int>();
            var matched = new HashSet<int>();
            foreach (var phrase in candidates) {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(phrase.singer, owner.singer)) continue;
                int selected = 0;
                foreach (var note in phrase.MusicalNotes) {
                    if (owner.selection.TryGetValue(note.noteIndex, out var target)
                            && note.position + phrase.position == target.Start + owner.offset
                            && note.duration == target.End - target.Start) {
                        selected++;
                        matched.Add(note.noteIndex);
                    }
                }
                if (selected == 0) continue;
                included.Add(phrase);
                Problem ??= owner.singer.Engine.InspectPhrase(phrase);
                var words = new System.Text.StringBuilder();
                foreach (var note in phrase.MusicalNotes) {
                    covered.Add(note.noteIndex);
                    if (words.Length < 128) {
                        if (words.Length != 0) words.Append(' ');
                        words.Append(note.lyric);
                    }
                }
                ranges.Add(new Range(phrase.position, phrase.end, phrase.MusicalNotes.Length, selected, words.ToString()));
            }
            phrases = included.ToArray();
            Ranges = ranges.AsReadOnly();
            Missing = Selected - matched.Count;
            Extra = covered.Count - (Selected - Missing);
        }

        // Run on a worker. A failure or cancellation discards the entire draft.
        public Draft Generate(bool wholePhrases, Action<int, int> progress, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            if (!Ready) throw new InvalidOperationException("No complete UTVocal pitch selection.");
            using var hold = PlaybackManager.Inst.HoldPreRender();
            var offsets = new SortedDictionary<int, int>();
            progress(0, phrases.Length);
            for (int i = 0; i < phrases.Length; ++i) {
                token.ThrowIfCancellationRequested();
                var phrase = phrases[i];
                var preview = phrase.renderer.LoadRenderedPitch(phrase, token)
                    ?? throw new InvalidOperationException("UTVocal did not return a pitch preview.");
                Collect(phrase, owner.offset, preview, offsets);
                progress(i + 1, phrases.Length);
            }
            token.ThrowIfCancellationRequested();
            if (!wholePhrases) owner.LimitToSelection(offsets);
            return new Draft(owner, revision, offsets);
        }
    }

    public sealed class Draft {
        readonly FillVocalPitch owner;
        readonly long revision;
        readonly SortedDictionary<int, int> offsets;

        internal Draft(FillVocalPitch owner, long revision, SortedDictionary<int, int> offsets) {
            this.owner = owner;
            this.revision = revision;
            this.offsets = offsets;
        }

        /// <summary>On the UI thread. A stale draft, cancelled operation or open gesture makes no edit.</summary>
        public int? Apply(DocManager doc, CancellationToken token) {
            if (token.IsCancellationRequested || !owner.CanApply(doc, revision) || doc.ActiveUndoGroup != null)
                return null;
            var command = BuildCommand(owner.project, owner.part, offsets, out int added);
            if (command != null) {
                doc.StartUndoGroup("command.batch.note", true);
                try { doc.ExecuteCmd(command); }
                finally { doc.EndUndoGroup(); }
            }
            owner.completed(added);
            return added;
        }
    }

    // Only read immutable snapshots off-thread. Never recompute the phrase set after confirmation.
    public Scope Analyze(CancellationToken token) {
        token.ThrowIfCancellationRequested();
        var ready = selection.Count > 0 && part.WaitPhraseSource(TimeSpan.FromSeconds(10), token);
        var request = part.GetRenderRequest();
        token.ThrowIfCancellationRequested();
        return new Scope(this, request.revision, ready ? request.phrases : [], token);
    }

    void LimitToSelection(SortedDictionary<int, int> offsets) {
        // Include both interpolation anchors inside each contiguous run. Otherwise the line to
        // the first generated point can change the last few ticks of an unselected neighbour.
        var ranges = new List<(int Start, int End)>();
        foreach (var item in selection.Values.OrderBy(item => item.Start)) {
            if (ranges.Count > 0 && ranges[^1].End >= item.Start)
                ranges[^1] = (ranges[^1].Start, Math.Max(ranges[^1].End, item.End));
            else ranges.Add((item.Start, item.End));
        }
        int cursor = 0;
        foreach (int x in offsets.Keys.ToArray()) {
            while (cursor < ranges.Count && ranges[cursor].End <= x) cursor++;
            if (cursor == ranges.Count || x - UCurve.interval < ranges[cursor].Start
                    || x + UCurve.interval > ranges[cursor].End) offsets.Remove(x);
        }
    }

    public void Run(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager) =>
        RunAsync(project, part, selectedNotes, docManager, (_, _) => { }, CancellationToken.None);

    public void RunAsync(UProject project, UVoicePart part, List<UNote> selectedNotes, DocManager docManager,
            Action<int, int> setProgressCallback, CancellationToken cancellationToken) {
        if (project != this.project || part != this.part || selection.Count == 0) return;
        try {
            var scope = Analyze(cancellationToken);
            var draft = scope.Ready ? scope.Generate(false, setProgressCallback, cancellationToken) : null;
            docManager.PostOnUIThread(() => {
                if (cancellationToken.IsCancellationRequested || !scope.IsCurrent(docManager)) return;
                if (draft == null || docManager.ActiveUndoGroup != null) completed(null);
                else draft.Apply(docManager, cancellationToken);
            });
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            // No partial edits, including when the worker is interrupted during startup.
        }
    }

    internal bool CanApply(DocManager doc, long revision) =>
        ReferenceEquals(doc.Project, project) && documentRevision == doc.Revision && project.parts.Contains(part)
        && selection.Values.All(s => part.notes.Contains(s.Note) && s.Note.position == s.Start && s.Note.End == s.End)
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
