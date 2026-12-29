using System;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core {
    public abstract class ProjectCommand : UCommand {
        public readonly UProject project;
        public bool ChangesTiming => this is BpmCommand or TimeSignatureCommand or AddTempoChangeCommand or
            AddTimeSigCommand or ImportSettingsCommand { Edit.After: not null };
        public ProjectCommand(UProject project) {
            this.project = project;
        }
    }

    public class BpmCommand : ProjectCommand {
        public readonly double newBpm;
        public readonly double oldBpm;
        public BpmCommand(UProject project, double bpm) : base(project) {
            if (!double.IsFinite(bpm)) throw new ArgumentOutOfRangeException(nameof(bpm));
            newBpm = Math.Clamp(bpm, 10, 1000);
            oldBpm = project.tempos[0].bpm;
        }
        public override void Execute() => project.tempos[0].bpm = newBpm;
        public override string ToString() => $"Change BPM from {oldBpm} to {newBpm}";
        public override void Unexecute() => project.tempos[0].bpm = oldBpm;
    }

    public class AddTempoChangeCommand : ProjectCommand {
        protected int tick;
        protected double bpm;
        public AddTempoChangeCommand(UProject project, int tick, double bpm) : base(project) {
            if (!double.IsFinite(bpm) || bpm <= 0) throw new ArgumentOutOfRangeException(nameof(bpm));
            if (tick <= 0 || project.tempos.Any(t => t.position == tick)) throw new ArgumentOutOfRangeException(nameof(tick));
            this.tick = tick;
            this.bpm = bpm;
        }
        protected AddTempoChangeCommand(UProject project) : base(project) { }
        public override void Execute() {
            int index = project.tempos.FindIndex(timSig => timSig.position > tick);
            var tempo = new UTempo {
                position = tick,
                bpm = bpm,
            };
            if (index >= 0) {
                project.tempos.Insert(index, tempo);
            } else {
                project.tempos.Add(tempo);
            }
        }
        public override void Unexecute() {
            int index = project.tempos.FindIndex(tempo => tempo.position == tick);
            if (index >= 0) {
                project.tempos.RemoveAt(index);
            } else {
                throw new Exception("Cannot remove non-exist tempo change.");
            }
        }
        public override string ToString() => $"Add tempo change {bpm} at {tick}";
    }

    public class DelTempoChangeCommand : AddTempoChangeCommand {
        public DelTempoChangeCommand(UProject project, int tick) : base(project) {
            this.tick = tick;
            if (tick <= 0) throw new ArgumentOutOfRangeException(nameof(tick));
            var tempo = project.tempos.Find(tempo => tempo.position == tick)
                ?? throw new ArgumentOutOfRangeException(nameof(tick));
            bpm = tempo.bpm;
        }
        public override void Execute() {
            base.Unexecute();
        }
        public override void Unexecute() {
            base.Execute();
        }
        public override string ToString() => $"Del tempo change {bpm} at {tick}";
    }

    public class AddTimeSigCommand : ProjectCommand {
        protected int bar;
        protected int beatPerBar;
        protected int beatUnit;
        public AddTimeSigCommand(UProject project, int bar, int beatPerBar, int beatUnit) : base(project) {
            this.bar = bar;
            this.beatPerBar = beatPerBar;
            this.beatUnit = beatUnit;
        }
        protected AddTimeSigCommand(UProject project) : base(project) { }
        public override void Execute() {
            int index = project.timeSignatures.FindIndex(timSig => timSig.barPosition > bar);
            var timeSig = new UTimeSignature {
                barPosition = bar,
                beatPerBar = beatPerBar,
                beatUnit = beatUnit,
            };
            if (index >= 0) {
                project.timeSignatures.Insert(index, timeSig);
            } else {
                project.timeSignatures.Add(timeSig);
            }
        }
        public override void Unexecute() {
            int index = project.timeSignatures.FindIndex(timSig => timSig.barPosition == bar);
            if (index >= 0) {
                project.timeSignatures.RemoveAt(index);
            } else {
                throw new Exception("Cannot remove non-exist time signature change");
            }
        }
        public override string ToString() => $"Add time sig change {beatPerBar}/{beatUnit} at bar {bar}";
    }

    public class DelTimeSigCommand : AddTimeSigCommand {
        public DelTimeSigCommand(UProject project, int bar) : base(project) {
            this.bar = bar;
            if (bar <= 0) throw new ArgumentOutOfRangeException(nameof(bar));
            var timeSig = project.timeSignatures.Find(timSig => timSig.barPosition == bar)
                ?? throw new ArgumentOutOfRangeException(nameof(bar));
            beatPerBar = timeSig.beatPerBar;
            beatUnit = timeSig.beatUnit;
        }
        public override void Execute() {
            base.Unexecute();
        }
        public override void Unexecute() {
            base.Execute();
        }
        public override string ToString() => $"Del time sig change {beatPerBar}/{beatUnit} at bar {bar}";
    }

    public class TimeSignatureCommand : ProjectCommand {
        public readonly int oldBeatPerBar;
        public readonly int oldBeatUnit;
        public readonly int newBeatPerBar;
        public readonly int newBeatUnit;
        public TimeSignatureCommand(UProject project, int beatPerBar, int beatUnit) : base(project) {
            oldBeatPerBar = project.timeSignatures[0].beatPerBar;
            oldBeatUnit = project.timeSignatures[0].beatUnit;
            newBeatPerBar = beatPerBar;
            newBeatUnit = beatUnit;
        }
        public override string ToString() => $"Change time signature for {oldBeatPerBar}/{oldBeatUnit} to {newBeatPerBar}/{newBeatUnit}";
        public override void Execute() {
            project.timeSignatures[0].beatPerBar = newBeatPerBar;
            project.timeSignatures[0].beatUnit = newBeatUnit;
        }
        public override void Unexecute() {
            project.timeSignatures[0].beatPerBar = oldBeatPerBar;
            project.timeSignatures[0].beatUnit = oldBeatUnit;
        }
    }

    public class KeyCommand : ProjectCommand{
        public readonly int oldKey;
        public readonly int newKey;
        public override bool AffectsSynthesis => false;
        public KeyCommand(UProject project, int key) : this(project, project.key, key) { }
        internal KeyCommand(UProject project, int before, int after) : base(project) {
            if ((uint)after >= 12) throw new ArgumentOutOfRangeException(nameof(after));
            oldKey = before;
            newKey = after;
        }
        public override string ToString() => $"Change key from {oldKey} to {newKey}";
        public override void Execute() => project.key = newKey;
        public override void Unexecute() => project.key = oldKey;
    }

    public class ConfigureExpressionsCommand : ProjectCommand {
        readonly UExpressionDescriptor[] oldProjectDescriptors;
        readonly UExpressionDescriptor[] newProjectDescriptors;
        readonly UExpressionDescriptor[]? oldTrackDescriptors;
        readonly UExpressionDescriptor[]? newTrackDescriptors;
        readonly bool normalized;
        internal UTrack? Track { get; }
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
        };
        public ConfigureExpressionsCommand(UProject project, UExpressionDescriptor[] descriptors)
            : this(project, null, project.expressions.Values.ToArray(), descriptors, null, null, false) { }

        public ConfigureExpressionsCommand(UProject project, UExpressionDescriptor[] projectDescriptors,
                UTrack track, UExpressionDescriptor[] trackDescriptors)
            : this(project, track, project.expressions.Values.ToArray(), projectDescriptors,
                track.TrackExpressions.ToArray(), trackDescriptors, false) { }

        internal ConfigureExpressionsCommand(UProject project, UTrack? track, UExpressionDescriptor[] before,
                UExpressionDescriptor[] after, UExpressionDescriptor[]? previous, UExpressionDescriptor[]? next,
                bool normalized = true) : base(project) {
            oldProjectDescriptors = before;
            newProjectDescriptors = after;
            oldTrackDescriptors = previous;
            newTrackDescriptors = next;
            Track = track;
            this.normalized = normalized;
        }

        public override string ToString() => "Configure expressions";
        public override void Execute() => Apply(newProjectDescriptors, newTrackDescriptors, !normalized);
        public override void Unexecute() => Apply(oldProjectDescriptors, oldTrackDescriptors, false);

        void Apply(UExpressionDescriptor[] globals, UExpressionDescriptor[]? local, bool addDefaults) {
            project.expressions = globals.ToDictionary(descriptor => descriptor.abbr);
            if (addDefaults) Format.Ustx.AddDefaultExpressions(project);
            if (Track != null) Track.TrackExpressions = local!.ToList();
            // Rebinding an expression must not expand an explicitly cut voice clip.
            foreach (var part in project.parts.OfType<UVoicePart>())
                part.BindVoice(project, project.tracks[part.trackNo], exactLength: true);
            project.ValidateFull();
        }
    }
}
