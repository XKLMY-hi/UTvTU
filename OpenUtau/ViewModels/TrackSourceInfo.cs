using OpenUtau.Core.Ustx;

namespace OpenUtau.App.ViewModels;

// Existing projects allow different sounds and clip kinds on one track. This is a projection,
// never a conversion. A voice or assigned singer keeps its phonemizer and renderer controls.
internal enum TrackSourceKind { Voice, Audio, Instrument }

internal readonly record struct TrackSourceInfo(TrackSourceKind Kind, string? Label, int Count) {
    public static TrackSourceInfo Read(UProject project, UTrack track) {
        if (track.Singer is { } singer && (singer.Found || !string.IsNullOrEmpty(singer.Name))) return default;
        int index = track.TrackNo;
        if (index < 0 || index >= project.tracks.Count || project.tracks[index] != track) return default;
        int audio = 0, clips = 0;
        string? sound = null, uid = null, firstFile = null;
        bool mixed = false;
        foreach (var part in project.parts) {
            if (part.trackNo != index) continue;
            if (part is not UWavePart wave) return default;
            if (wave.instrument is not { } clip) {
                audio++;
                firstFile ??= wave.DisplayName;
                continue;
            }
            if (clips++ == 0) {
                sound = clip.PluginName;
                uid = clip.PluginUid;
            } else if (clip.PluginUid != uid) mixed = true;
        }
        if (clips > 0)
            return new TrackSourceInfo(TrackSourceKind.Instrument, mixed ? null : sound, clips);
        return audio == 0 ? default : new TrackSourceInfo(TrackSourceKind.Audio, audio == 1 ? firstFile : null, audio);
    }
}
