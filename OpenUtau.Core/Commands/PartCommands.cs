using OpenUtau.Core.Ustx;
using SharpCompress;

namespace OpenUtau.Core {
    public abstract class PartCommand : UCommand {
        public readonly UProject project;
        public readonly UPart part;
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
        };
        public PartCommand(UProject project, UPart part) {
            this.project = project;
            this.part = part;
        }
    }

    public class AddPartCommand : PartCommand {
        public AddPartCommand(UProject project, UPart part) : base(project, part) { }
        public override string ToString() => "Add part";
        public override void Execute() => project.parts.Add(part);
        public override void Unexecute() => project.parts.Remove(part);
    }

    public class RemovePartCommand : PartCommand {
        public RemovePartCommand(UProject project, UPart part) : base(project, part) { }
        public override string ToString() => "Remove parts";
        public override void Execute() => project.parts.Remove(part);
        public override void Unexecute() => project.parts.Add(part);
    }

    public class MovePartCommand : PartCommand {
        public readonly int newPos;
        public readonly int oldPos;
        public readonly int newTrackNo;
        public readonly int oldTrackNo;
        public MovePartCommand(UProject project, UPart part, int position, int trackNo)
            : this(project, part, position, trackNo, part.position, part.trackNo) { }
        internal MovePartCommand(UProject project, UPart part, int position, int trackNo, int fromTick, int fromTrack) : base(project, part) {
            newPos = position;
            newTrackNo = trackNo;
            oldPos = fromTick;
            oldTrackNo = fromTrack;
        }
        public override string ToString() => "Move parts";
        public override void Execute() {
            part.position = newPos;
            part.trackNo = newTrackNo;
        }
        public override void Unexecute() {
            part.position = oldPos;
            part.trackNo = oldTrackNo;
        }
    }

    public class ResizeVoicePartCommand : PartCommand {
        public readonly new UVoicePart part;
        internal int Delta { get; }
        internal bool FromStart { get; }
        public ResizeVoicePartCommand(UProject project, UVoicePart part, int deltaDur, bool fromStart) : base(project, part) {
            this.part = part;
            Delta = deltaDur;
            FromStart = fromStart;
        }
        public override string ToString() => "Change parts duration";
        public override void Execute() => Apply(Delta);
        public override void Unexecute() => Apply(-Delta);

        void Apply(int delta) {
            part.Duration += delta;
            if (!FromStart) return;
            // The left edge changes the origin. All musical events stay at their project ticks.
            part.position -= delta;
            part.VocalTakes = VocalTake.Shift(part.VocalTakes, delta);
            foreach (var note in part.notes) note.position += delta;
            foreach (var curve in part.curves) {
                for (int i = 0; i < curve.xs.Count; i++) curve.xs[i] += delta;
            }
            foreach (var curve in part.maskedCurves) {
                foreach (var run in curve.runs) run.x += delta;
            }
        }
    }

    public sealed class SetAudioClipCommand : PartCommand {
        readonly UWavePart wave;
        readonly UAudioEdit? before;
        readonly UAudioEdit after;
        readonly int skip, trim;

        public SetAudioClipCommand(UProject project, UWavePart part, double gainDb, bool reverse) : base(project, part) {
            wave = part;
            (skip, trim, before) = (part.skip, part.trim, part.audio);
            after = UAudioEdit.Capture(project, part) with { GainDb = gainDb, Reverse = reverse };
            after.Validate();
        }

        public override string ToString() => "Set audio clip gain and direction";
        public override void Execute() {
            wave.audio = after;
            if ((before?.Reverse ?? false) != after.Reverse) after.SetHandles(project, wave);
        }
        public override void Unexecute() => (wave.audio, wave.skip, wave.trim) = (before, skip, trim);
    }

    public class ResizeWavePartCommand : PartCommand {
        readonly UAudioEdit? before, after;
        public readonly new UWavePart part;
        readonly int deltaDur;
        readonly bool fromStart;
        public ResizeWavePartCommand(UProject project, UWavePart part, int deltaDur, bool fromStart) : base(project, part) {
            this.part = part;
            this.deltaDur = deltaDur;
            this.fromStart = fromStart;
            before = part.audio;
            after = before?.Resize(project, part, deltaDur, fromStart);
        }
        public override string ToString() => "Change parts duration";
        public override void Execute() {
            part.audio = after;
            if (fromStart) {
                part.position -= deltaDur;
                part.skip -= deltaDur;
            } else {
                part.trim -= deltaDur;
            }
        }
        public override void Unexecute() {
            part.audio = before;
            if (fromStart) {
                part.position += deltaDur;
                part.skip += deltaDur;
            } else {
                part.trim += deltaDur;
            }
        }
    }

    public class PartFadeInCommand : PartCommand {
        readonly UAudioEdit? before, after;
        public readonly new UWavePart part;
        readonly int fadeTick;
        readonly int oldFade;
        public PartFadeInCommand(UProject project, UWavePart part, int fadeTick) : base(project, part) {
            this.part = part;
            this.fadeTick = fadeTick;
            this.oldFade = part.fadein;
            before = part.audio;
            after = before?.Fade(project, part, fadeTick, true);
        }
        public override string ToString() => "Fade in part";
        public override void Execute() {
            part.audio = after;
            part.fadein = fadeTick;
        }
        public override void Unexecute() {
            part.audio = before;
            part.fadein = oldFade;
        }
    }

    public class PartFadeOutCommand : PartCommand {
        readonly UAudioEdit? before, after;
        public readonly new UWavePart part;
        readonly int fadeTick;
        readonly int oldFade;
        public PartFadeOutCommand(UProject project, UWavePart part, int fadeTick) : base(project, part) {
            this.part = part;
            this.fadeTick = fadeTick;
            this.oldFade = part.fadeout;
            before = part.audio;
            after = before?.Fade(project, part, fadeTick, false);
        }
        public override string ToString() => "Fade out part";
        public override void Execute() {
            part.audio = after;
            part.fadeout = fadeTick;
        }
        public override void Unexecute() {
            part.audio = before;
            part.fadeout = oldFade;
        }
    }

    public class RenamePartCommand : PartCommand {
        internal readonly string newName, oldName;
        public override bool AffectsSynthesis => false;
        public RenamePartCommand(UProject project, UPart part, string name)
            : this(project, part, part.name, name) { }
        internal RenamePartCommand(UProject project, UPart part, string before, string after) : base(project, part) {
            oldName = before;
            newName = after;
        }
        public override string ToString() => "Rename part";
        public override void Execute() => part.name = newName;
        public override void Unexecute() => part.name = oldName;
    }

    public class ReplacePartCommand : PartCommand {
        public readonly int index;
        public readonly UPart newPart;
        public ReplacePartCommand(UProject project, UPart part, UPart newPart) : base(project, part) {
            index = project.parts.IndexOf(part);
            this.newPart = newPart;
        }
        public override string ToString() => "Replace part";
        public override void Execute() => project.parts[project.parts.IndexOf(part)] = newPart;
        public override void Unexecute() => project.parts[project.parts.IndexOf(newPart)] = part;
    }
}
