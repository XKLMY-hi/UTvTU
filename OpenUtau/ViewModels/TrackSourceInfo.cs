using System.Collections.Generic;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.ViewModels;

// A projection over the clips. Do not split mixed tracks, change instruments or
// infer their preset names from the name of the first plug-in.
internal enum TrackSourceKind { Empty, Voice, Audio, Instrument, Mixed }

internal readonly record struct TrackSourceInfo(TrackSourceKind Kind, string? Label, int Count, int Sounds, bool HasVoice) {
    // Drawing with the pencil on a blank or mixed track still creates a
    // vocal part. Only a dedicated wave/instrument track redirects the gesture.
    public bool RedirectPencil => Kind is TrackSourceKind.Audio or TrackSourceKind.Instrument;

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
        int types = (voices > 0 ? 1 : 0) + (audio > 0 ? 1 : 0) + (instruments > 0 ? 1 : 0);
        bool assigned = track.Singer is { } singer && (singer.Found || !string.IsNullOrEmpty(singer.Name));
        if (types > 1)
            return new(TrackSourceKind.Mixed, null, voices + instruments + audio, sounds?.Count ?? 0, voices > 0 || assigned);
        if (instruments > 0)
            return new(TrackSourceKind.Instrument, differentPlugins ? null : sound, instruments, sounds!.Count, assigned);
        if (audio > 0)
            return new(TrackSourceKind.Audio, audio == 1 ? firstFile : null, audio, 0, assigned);
        return voices > 0 || assigned ? new(TrackSourceKind.Voice, null, voices, 0, true) : default;
    }
}
