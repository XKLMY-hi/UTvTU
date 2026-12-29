using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format;

internal sealed partial class UtvHistory {
    internal enum LabelField { TrackName, TrackColor, VoiceName, WaveName }

    // The command must be rebuilt with both values from the gesture. On reopen
    // its target contains the value at the cursor, not necessarily the old one.
    internal sealed record LabelEdit(Guid Id, LabelField Field, string Before, string After) {
        internal UCommand Restore(UProject project, UtvHistory ids, Dictionary<Guid, UVoicePart> voices) {
            UTrack Track() => ids.trackIds.Single(pair => pair.Value == Id).Key;
            return Field switch {
                LabelField.TrackName => new RenameTrackCommand(project, Track(), Before, After),
                LabelField.TrackColor => new ChangeTrackColorCommand(project, Track(), Before, After),
                LabelField.VoiceName => new RenamePartCommand(project, voices[Id], Before, After),
                LabelField.WaveName => new RenamePartCommand(project,
                    ids.waveIds.Single(pair => pair.Value == Id).Key, Before, After),
                _ => throw new InvalidDataException("Unrecognized label field.")
            };
        }
    }

    bool TryLabel(UCommand cmd) {
        LabelEdit? edit = cmd switch {
            RenameTrackCommand track => new(TrackId(track.track), LabelField.TrackName, track.oldName, track.newName),
            ChangeTrackColorCommand color => new(TrackId(color.track), LabelField.TrackColor, color.oldName, color.newName),
            RenamePartCommand { part: UVoicePart voice } text =>
                new(PartId(voice), LabelField.VoiceName, text.oldName, text.newName),
            RenamePartCommand { part: UWavePart wave } text =>
                new(WaveId(wave), LabelField.WaveName, text.oldName, text.newName),
            _ => null
        };
        if (edit == null) return false;
        cmd.Execute();
        steps.Add(cmd, new Step(Guid.Empty, 0, 0, Array.Empty<Change>(), Label: edit));
        return true;
    }

    sealed class LabelState {
        readonly Dictionary<(Guid, LabelField), string> values = new();

        internal LabelState(UtvHistory ids, Dictionary<Guid, UVoicePart> voices) {
            foreach (var (track, id) in ids.trackIds) {
                values.Add((id, LabelField.TrackName), track.TrackName);
                values.Add((id, LabelField.TrackColor), track.TrackColor);
            }
            foreach (var (wave, id) in ids.waveIds) values.Add((id, LabelField.WaveName), wave.name);
            foreach (var (id, part) in voices) values.Add((id, LabelField.VoiceName), part.name);
        }

        internal void Verify(LabelEdit edit, bool forward, List<Guid> tracks,
                HashSet<Guid> waves, Dictionary<Guid, Guid> voices) {
            bool active = edit.Field switch {
                LabelField.TrackName or LabelField.TrackColor => tracks.Contains(edit.Id),
                LabelField.WaveName => waves.Contains(edit.Id),
                LabelField.VoiceName => voices.ContainsKey(edit.Id),
                _ => false
            };
            var key = (edit.Id, edit.Field);
            if (!active || edit.Before == null || edit.After == null ||
                    !values.TryGetValue(key, out var current) || current != (forward ? edit.Before : edit.After))
                throw new InvalidDataException("Label history does not match the project.");
            values[key] = forward ? edit.After : edit.Before;
        }
    }
}
