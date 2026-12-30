using System.Collections.Generic;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.ViewModels;

// Explicit sound assignments survive empty tracks and mixed media. Only older
// tracks without an assignment need a projection over their clips.
internal enum TrackSourceKind { Empty, Voice, Audio, Instrument, Mixed }

internal readonly record struct TrackSourceInfo(TrackSourceKind Kind, string? Label, int Count, int Sounds, bool HasVoice, bool Assigned = false, int SampleCount = 0) {
    public bool RedirectPencil => Kind == TrackSourceKind.Audio || Kind == TrackSourceKind.Instrument && !Assigned;

    public static TrackSourceInfo Read(UProject project, UTrack track) {
        int index = track.TrackNo;
        if ((uint)index >= (uint)project.tracks.Count || project.tracks[index] != track) return default;
        int audio = 0, instruments = 0, voices = 0;
        string? sound = null, uid = null, firstFile = null;
        bool differentPlugins = false;
        HashSet<(string, string?)>? sounds = null;
        foreach (var part in project.parts) {
            if (part.trackNo != index) continue;
            if (part is not UWavePart wave) {
                voices++;
            } else if (wave.instrument is { } clip) {
                if (instruments++ == 0) {
                    sound = clip.PluginName;
                    uid = clip.PluginUid;
                } else if (clip.PluginUid != uid) differentPlugins = true;
                // The instance ID and live/frozen state are not part of a sound.
                (sounds ??= new()).Add((clip.PluginUid, string.IsNullOrEmpty(clip.StateBase64) ? null : clip.StateBase64));
            } else {
                audio++;
                firstFile ??= wave.DisplayName;
            }
        }
        int total = voices + instruments + audio;
        if (track.Sound is { } selection) {
            return selection.Role switch {
                TrackSoundRole.Instrument => new(TrackSourceKind.Instrument, selection.Name, total, 1, false, true),
                TrackSoundRole.Sample => new(TrackSourceKind.Audio, audio == 1 ? firstFile : null, total, 0, false, true, audio),
                _ => new(TrackSourceKind.Voice, null, total, 0, true, true),
            };
        }
        int types = (voices > 0 ? 1 : 0) + (audio > 0 ? 1 : 0) + (instruments > 0 ? 1 : 0);
        bool assigned = track.Singer is { } singer && (singer.Found || !string.IsNullOrEmpty(singer.Name));
        if (types > 1)
            return new(TrackSourceKind.Mixed, null, voices + instruments + audio, sounds?.Count ?? 0, voices > 0 || assigned);
        if (instruments > 0)
            return new(TrackSourceKind.Instrument, differentPlugins ? null : sound, instruments, sounds!.Count, assigned);
        if (audio > 0)
            return new(TrackSourceKind.Audio, audio == 1 ? firstFile : null, audio, 0, assigned, SampleCount: audio);
        return voices > 0 || assigned ? new(TrackSourceKind.Voice, null, voices, 0, true) : default;
    }
}
