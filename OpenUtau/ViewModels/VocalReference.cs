using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;

namespace OpenUtau.App.ViewModels {
    public enum VocalReferenceMode { Off, All, Track }

    /// <summary>
    /// Read-only comparison in the open part's coordinates. A selected track is a
    /// session object, never an ordinal persisted into another project.
    /// </summary>
    public sealed class VocalReference : ReactiveObject {
        // A global replaying bus would keep the last edited project alive after
        // its piano roll closed. Only mounted canvases for this instance need updates.
        internal event Action<VocalReference>? GuidesChanged;
        readonly NotesViewModel owner;
        readonly Dictionary<UPart, Guide> guides = new();
        UProject? project;
        UTrack? selected;
        int origin, length;
        double previousHeight, previousOffset;
        UVoicePart? fittedPart;

        internal readonly record struct Note(int Start, int End, double Tone, int MaxEnd);

        // Notes are in onset order. The running end allows late seeks and still
        // includes a sustained note that started before the viewport.
        internal sealed class Guide {
            readonly Note[] notes;
            public readonly UTrack Track;
            public Guide(UTrack track, UVoicePart source, UVoicePart target) {
                Track = track;
                var clipped = new List<Note>();
                long offset = (long)source.position - target.position;
                int maxEnd = 0;
                foreach (var note in source.notes) {
                    long start = offset + note.position;
                    if (start >= target.Duration) break;
                    long end = Math.Min(start + note.duration, Math.Min(offset + source.Duration, target.Duration));
                    if (end <= Math.Max(0, start)) continue;
                    maxEnd = Math.Max(maxEnd, (int)end);
                    clipped.Add(new Note((int)Math.Max(0, start), (int)end, note.AdjustedTone, maxEnd));
                }
                notes = clipped.ToArray();
            }

            public ReadOnlySpan<Note> Window(double left, double right) {
                if (right <= left) return default;
                int lo = 0, hi = notes.Length;
                while (lo < hi) {
                    int mid = (lo + hi) >> 1;
                    if (notes[mid].MaxEnd <= left) lo = mid + 1;
                    else hi = mid;
                }
                int first = lo;
                hi = notes.Length;
                while (lo < hi) {
                    int mid = (lo + hi) >> 1;
                    if (notes[mid].Start < right) lo = mid + 1;
                    else hi = mid;
                }
                // In an overlapping chord a short note may have ended within the
                // prefix. Callers also check End against the left boundary.
                return notes.AsSpan(first, lo - first);
            }
        }

        internal VocalReference(NotesViewModel owner) {
            this.owner = owner;
            Mode = Preferred;
        }

        static VocalReferenceMode Preferred => Preferences.Default.ShowGhostNotes
            ? VocalReferenceMode.All : VocalReferenceMode.Off;
        public VocalReferenceMode Mode { get; private set; }
        public bool Enabled => Mode != VocalReferenceMode.Off;
        public UTrack? Selected => selected;
        public bool HasVisibleNotes { get; private set; }
        public string Name => selected?.TrackName ?? ThemeManager.GetString(
            Enabled ? "vocal.ref.all" : "vocal.ref.off");
        public bool Empty => Enabled && !HasVisibleNotes && owner.Part != null;
        internal IEnumerable<UPart> Parts => guides.Keys;
        internal Guide? For(UPart part) => guides.GetValueOrDefault(part);

        internal IEnumerable<UTrack> Candidates() {
            if (owner.Part is not { } active) yield break;
            var tracks = owner.Project.tracks;
            var numbers = owner.Project.parts.OfType<UVoicePart>().Select(p => p.trackNo).ToHashSet();
            for (int i = 0; i < tracks.Count; i++) {
                if (i != active.trackNo && numbers.Contains(i)) yield return tracks[i];
            }
        }

        internal bool Choose(VocalReferenceMode mode, UTrack? track = null, bool fit = true) {
            if (mode == VocalReferenceMode.Track && (track == null || !Candidates().Contains(track))) return false;
            selected = mode == VocalReferenceMode.Track ? track : null;
            Mode = mode;
            Refresh();
            if (mode == VocalReferenceMode.Off) {
                if (fittedPart != null && fittedPart == owner.Part) owner.SetPitchViewport(previousHeight, previousOffset);
                fittedPart = null;
            } else if (fit) {
                Fit();
            }
            return true;
        }

        internal void Clear() {
            selected = null;
            project = null;
            fittedPart = null;
            guides.Clear();
        }

        internal void Reset() {
            Clear();
            Mode = Preferred;
            Refresh();
        }

        internal void Refresh() {
            var active = owner.Part;
            if (active == null || fittedPart != active) fittedPart = null;
            guides.Clear();
            if (active != null) {
                var current = owner.Project;
                int index = selected == null ? -1 : current.tracks.IndexOf(selected);
                if (Mode == VocalReferenceMode.Track && (project != current || index < 0 || active.trackNo == index)) {
                    Mode = VocalReferenceMode.Off;
                    selected = null;
                }
                project = current;
                origin = active.position;
                length = active.Duration;
                if (Enabled) {
                    foreach (var part in current.parts) {
                        if (part is not UVoicePart voice || part.trackNo == active.trackNo ||
                            (uint)part.trackNo >= (uint)current.tracks.Count ||
                            (selected != null && part.trackNo != index) ||
                            (long)part.position + part.Duration <= origin ||
                            (long)origin + length <= part.position) continue;
                        guides[part] = new Guide(current.tracks[part.trackNo], voice, active);
                    }
                }
            }
            this.RaisePropertyChanged(nameof(Mode));
            this.RaisePropertyChanged(nameof(Enabled));
            this.RaisePropertyChanged(nameof(Selected));
            this.RaisePropertyChanged(nameof(Name));
            UpdateViewport();
            this.RaisePropertyChanged(nameof(Empty));
            GuidesChanged?.Invoke(this);
        }

        internal void ProjectEdited(UCommand cmd) {
            if (owner.Part is not { } active) return;
            // No index rebuild on playback, volume edits or pitch drawing.
            if (cmd is PartCommand or AddTrackCommand or MoveTrackCommand or RemoveTrackCommand or
                       RenameTrackCommand or ChangeTrackColorCommand or ValidateProjectNotification ||
                cmd is NoteCommand edit && edit.Part != active && Enabled && edit.Part.trackNo != active.trackNo ||
                active.position != origin || active.Duration != length) Refresh();
        }

        internal void UpdateViewport() {
            bool visible = false;
            double left = owner.TickOffset, right = left + owner.ViewportTicks;
            foreach (var guide in guides.Values) {
                if (!guide.Window(left, right).IsEmpty) { visible = true; break; }
            }
            if (visible == HasVisibleNotes) return;
            HasVisibleNotes = visible;
            this.RaisePropertyChanged(nameof(HasVisibleNotes));
            this.RaisePropertyChanged(nameof(Empty));
        }

        internal bool Fit() {
            if (!HasVisibleNotes || owner.Part is not { } active || owner.Bounds.Height <= 0) return false;
            double left = owner.TickOffset, right = left + owner.ViewportTicks;
            double low = double.PositiveInfinity, high = double.NegativeInfinity;
            void Include(double tone) {
                low = Math.Min(low, tone);
                high = Math.Max(high, tone);
            }
            foreach (var guide in guides.Values) {
                foreach (var note in guide.Window(left, right)) {
                    if (note.End > left) Include(note.Tone);
                }
            }
            foreach (var note in active.notes) {
                if (note.position >= right) break;
                if (note.End > left) Include(note.AdjustedTone);
            }
            if (!double.IsFinite(low) || !double.IsFinite(high)) return false;
            if (fittedPart != active) {
                previousHeight = owner.TrackHeight;
                previousOffset = owner.TrackOffset;
                fittedPart = active;
            }
            double height = Math.Clamp(owner.Bounds.Height / (high - low + 5),
                owner.TrackHeightMin, Math.Max(owner.TrackHeightMin, previousHeight));
            double center = ViewConstants.MaxTone - .5 - (high + low) * .5;
            owner.SetPitchViewport(height, center - owner.Bounds.Height / height * .5);
            return true;
        }
    }
}
