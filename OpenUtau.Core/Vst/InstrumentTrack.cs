using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Vst;

public enum InstrumentScope { Clip, MatchingSound, SamePlugin }

// A device is inferred from the playable clips on a track. A missing plug-in, a legacy project,
// or several independently edited sounds on one track must not overwrite the user's settings.
public static class InstrumentTrack {
    public static IReadOnlyList<UWavePart> Clips(UProject project, UTrack track) {
        int index = project.tracks.IndexOf(track);
        if (index < 0) return Array.Empty<UWavePart>();
        return project.parts.OfType<UWavePart>()
            .Where(part => part.trackNo == index && part.instrument != null)
            .OrderBy(part => part.position).ToArray();
    }

    public static UWavePart? Template(UProject project, UTrack track, int tick, string? pluginUid = null) {
        var clips = Clips(project, track).Where(part =>
            string.IsNullOrEmpty(pluginUid) || part.instrument?.PluginUid == pluginUid).ToArray();
        return clips.LastOrDefault(part => part.position <= tick && part.End > tick)
            ?? clips.LastOrDefault(part => part.position <= tick) ?? clips.FirstOrDefault();
    }

    public static IReadOnlyList<UWavePart> Related(UProject project, UTrack track, UWavePart? current,
            UInstrumentClip? source, string uid, InstrumentScope scope) {
        if (scope == InstrumentScope.Clip || string.IsNullOrWhiteSpace(uid)) return Array.Empty<UWavePart>();
        // Match the sound BEFORE editing. Do not conflate different sounds just because the CID matches.
        return Clips(project, track).Where(part => part != current && part.instrument is { } clip && clip.PluginUid == uid &&
            (scope == InstrumentScope.SamePlugin ||
             (scope == InstrumentScope.MatchingSound && source?.PluginUid == uid &&
              (BuiltinInstruments.Contains(uid) || !string.IsNullOrWhiteSpace(source.StateBase64) &&
               source.StateBase64 == clip.StateBase64)))).ToArray();
    }
}
