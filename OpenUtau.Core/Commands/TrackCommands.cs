using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core {
    public abstract class TrackCommand : UCommand {
        public UProject project;
        public UTrack track;
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
        };
        public void UpdateTrackNo() {
            Dictionary<int, int> trackNoRemapTable = new Dictionary<int, int>();
            for (int i = 0; i < project.tracks.Count; i++) {
                if (project.tracks[i].TrackNo != i) {
                    trackNoRemapTable.Add(project.tracks[i].TrackNo, i);
                    project.tracks[i].TrackNo = i;
                }
            }

            foreach (var part in project.parts) {
                if (trackNoRemapTable.Keys.Contains(part.trackNo))
                    part.trackNo = trackNoRemapTable[part.trackNo];
            }
        }
    }

    public class AddTrackCommand : TrackCommand {
        public AddTrackCommand(UProject project, UTrack track) { this.project = project; this.track = track; }
        public override string ToString() { return "Add track"; }
        public override void Execute() {
            if (track.TrackNo < project.tracks.Count) project.tracks.Insert(track.TrackNo, track);
            else project.tracks.Add(track);
            UpdateTrackNo();
        }
        public override void Unexecute() { Vst.VstPluginManager.Inst.Detach(track); project.tracks.Remove(track); UpdateTrackNo(); }
    }

    public class RemoveTrackCommand : TrackCommand {
        public List<UPart> removedParts = new List<UPart>();
        public RemoveTrackCommand(UProject project, UTrack track) {
            this.project = project;
            this.track = track;
            foreach (var part in project.parts) {
                if (part.trackNo == track.TrackNo)
                    removedParts.Add(part);
            }
        }
        public override string ToString() { return "Remove track"; }
        public override void Execute() {
            Vst.VstPluginManager.Inst.Detach(track); project.tracks.Remove(track);
            foreach (var part in removedParts) {
                project.parts.Remove(part);
                part.trackNo = -1;
            }
            UpdateTrackNo();
        }
        public override void Unexecute() {
            if (track.TrackNo < project.tracks.Count)
                project.tracks.Insert(track.TrackNo, track);
            else
                project.tracks.Add(track);
            foreach (var part in removedParts)
                project.parts.Add(part);
            track.TrackNo = -1;
            UpdateTrackNo();
        }
    }

    public class MoveTrackCommand : TrackCommand {
        public readonly int index;
        public MoveTrackCommand(UProject project, UTrack track, bool up) {
            this.project = project;
            this.track = track;
            index = track.TrackNo + (up ? -1 : 0);
        }
        internal MoveTrackCommand(UProject project, UTrack track, int leftIndex) {
            this.project = project;
            this.track = track;
            index = leftIndex;
        }
        public override string ToString() => "Move track";
        public override void Execute() {
            project.tracks.Reverse(index, 2);
            UpdateTrackNo();
        }
        public override void Unexecute() {
            project.tracks.Reverse(index, 2);
            UpdateTrackNo();
        }
    }

    public class RenameTrackCommand : TrackCommand {
        internal readonly string newName, oldName;
        public override bool AffectsSynthesis => false;
        public RenameTrackCommand(UProject project, UTrack track, string name)
            : this(project, track, track.TrackName, name) { }
        internal RenameTrackCommand(UProject project, UTrack track, string before, string after) {
            this.project = project;
            this.track = track;
            oldName = before;
            newName = after;
        }
        public override string ToString() => "Rename track";
        public override void Execute() => track.TrackName = newName;
        public override void Unexecute() => track.TrackName = oldName;
    }

    public class ChangeTrackColorCommand : TrackCommand {
        internal readonly string newName, oldName;
        public override bool AffectsSynthesis => false;
        public ChangeTrackColorCommand(UProject project, UTrack track, string colorName)
            : this(project, track, track.TrackColor, colorName) { }
        internal ChangeTrackColorCommand(UProject project, UTrack track, string before, string after) {
            this.project = project;
            this.track = track;
            oldName = before;
            newName = after;
        }
        public override string ToString() => "Change track color";
        public override void Execute() => track.TrackColor = newName;
        public override void Unexecute() => track.TrackColor = oldName;
    }

    public class TrackChangeSingerCommand : TrackCommand {
        readonly Func<USinger?> newSinger, oldSinger;
        readonly URenderSettings oldSettings;
        URenderSettings? newSettings;

        public TrackChangeSingerCommand(UProject project, UTrack track, USinger newSinger) {
            this.project = project;
            this.track = track;
            var previous = track.Singer;
            this.newSinger = () => newSinger;
            oldSinger = () => previous;
            oldSettings = track.RendererSettings.Clone();
        }

        internal TrackChangeSingerCommand(UProject project, UTrack track, Func<USinger?> before, Func<USinger?> after,
                URenderSettings previous, URenderSettings next) {
            this.project = project;
            this.track = track;
            oldSinger = before;
            newSinger = after;
            oldSettings = previous;
            newSettings = next;
        }

        void Apply(USinger? singer, URenderSettings settings) {
            track.Singer = singer;
            track.RendererSettings = settings.Clone();
            // Selecting a singer can implicitly replace its renderer. Record that choice
            // before publishing the command, including when validation is deferred.
            track.Validate(ValidateOptions, project);
        }

        public override string ToString() { return "Change singer"; }
        public override void Execute() {
            var selected = newSinger();
            bool compatible = selected?.Found == true && track.Singer?.Found == true &&
                selected.SingerType == track.Singer.SingerType;
            Apply(selected, newSettings ?? (compatible ? oldSettings : new URenderSettings()));
            newSettings ??= track.RendererSettings.Clone();
        }
        public override void Unexecute() => Apply(oldSinger(), oldSettings);
    }

    public class TrackChangePhonemizerCommand : TrackCommand {
        readonly Func<Phonemizer> newPhonemizer, oldPhonemizer;
        public TrackChangePhonemizerCommand(UProject project, UTrack track, Phonemizer newPhonemizer) {
            this.project = project;
            this.track = track;
            var previous = track.Phonemizer;
            this.newPhonemizer = () => newPhonemizer;
            oldPhonemizer = () => previous;
        }
        internal TrackChangePhonemizerCommand(UProject project, UTrack track, string before, string after) {
            this.project = project;
            this.track = track;
            oldPhonemizer = () => UTrack.ResolvePhonemizer(before, keepMissing: true);
            newPhonemizer = () => UTrack.ResolvePhonemizer(after, keepMissing: true);
        }
        public override string ToString() { return "Change phonemizer"; }
        public override void Execute() {
            track.Phonemizer = newPhonemizer();
        }
        public override void Unexecute() {
            track.Phonemizer = oldPhonemizer();
        }
    }

    public class TrackChangeRenderSettingCommand : TrackCommand {
        readonly URenderSettings newSettings;
        readonly URenderSettings oldSettings;
        public TrackChangeRenderSettingCommand(UProject project, UTrack track, URenderSettings newSettings)
                : this(project, track, track.RendererSettings, newSettings) { }
        internal TrackChangeRenderSettingCommand(UProject project, UTrack track, URenderSettings oldSettings, URenderSettings newSettings) {
            this.project = project;
            this.track = track;
            this.newSettings = newSettings.Clone();
            this.oldSettings = oldSettings.Clone();
        }
        public override string ToString() { return "Change render setting"; }
        public override void Execute() {
            track.RendererSettings = newSettings.Clone();
            track.ValidateRenderer(project);
        }
        public override void Unexecute() {
            track.RendererSettings = oldSettings.Clone();
            track.ValidateRenderer(project);
        }
    }
}
