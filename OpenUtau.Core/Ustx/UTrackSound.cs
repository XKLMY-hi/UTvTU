using System;
using System.Buffers.Text;
using System.IO;
using System.Linq;

namespace OpenUtau.Core.Ustx;

/// <summary>Null on a track keeps pre-NEXT projects' automatic source selection.
/// Audio clips always play their own media, independently of the note destination.</summary>
public enum TrackSoundRole { Singer, Instrument, Sample }

/// <summary>The last edited preset, kept while the track is used for voice or samples.
/// It is inert until the same registered instrument is explicitly selected again.</summary>
public sealed record UTrackPatch {
    public string PluginUid { get; init; } = "";
    public string StateBase64 { get; init; } = "";
}

/// <summary>Portable track assignment. Never accept a DLL or a file to open from
/// the project. A plug-in must be resolved by ID against the local library.</summary>
public sealed record UTrackSound {
    public TrackSoundRole Role { get; init; }
    public string? PluginUid { get; init; }
    public string? Name { get; init; }
    public string? StateBase64 { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public UTrackPatch? LastPatch { get; init; }

    // Only source selection uses this policy. Low-level commands and history
    // replay always set their exact before/after values, including a reset.
    public UTrackSound SwitchingFrom(UTrackSound? previous) {
        if (previous == null) return this;
        if (Role == TrackSoundRole.Instrument) {
            return StateBase64 == null && previous.LastPatch is { } stored && stored.PluginUid == PluginUid
                ? this with { StateBase64 = stored.StateBase64 } : this;
        }
        var last = previous is { Role: TrackSoundRole.Instrument, PluginUid: { } uid, StateBase64: { } state }
            ? new UTrackPatch { PluginUid = uid, StateBase64 = state } : previous.LastPatch;
        return last == null ? this : this with { LastPatch = last };
    }

    public static UTrackSound Singer => new() { Role = TrackSoundRole.Singer };
    public static UTrackSound Sample => new() { Role = TrackSoundRole.Sample };
    public static UTrackSound Instrument(string uid, string name, string? state = null) =>
        new UTrackSound { Role = TrackSoundRole.Instrument, PluginUid = uid, Name = name, StateBase64 = state }.Checked();

    internal UTrackSound Checked() {
        if (!IsValid()) throw new InvalidDataException("Invalid UTV track sound.");
        return this;
    }

    internal bool IsValid() {
        static bool Label(string? text) => !string.IsNullOrWhiteSpace(text) &&
            text.Length <= 4096 && !text.Any(char.IsControl);
        if (Role is TrackSoundRole.Singer or TrackSoundRole.Sample)
            return PluginUid == null && Name == null && StateBase64 == null &&
                (LastPatch == null || Label(LastPatch.PluginUid) && !string.IsNullOrEmpty(LastPatch.StateBase64)
                    && Base64.IsValid(LastPatch.StateBase64));
        return Role == TrackSoundRole.Instrument && LastPatch == null && Label(PluginUid) && Label(Name) &&
            (StateBase64 == null || StateBase64.Length > 0 && Base64.IsValid(StateBase64));
    }
}

/// <summary>Per-note playing data stays with the score even when a singer is active.
/// Durations are musical ticks, so they follow tempo edits and can be trimmed at playback.</summary>
public sealed record NotePerformance {
    public static readonly NotePerformance Default = new();
    public int Velocity { get; init; } = 100;
    public int Channel { get; init; } = 1;
    public int FadeInTicks { get; init; }
    public int FadeOutTicks { get; init; }

    internal NotePerformance Checked() {
        if (Velocity is < 1 or > 127 || Channel is < 1 or > 16 || FadeInTicks < 0 || FadeOutTicks < 0)
            throw new InvalidDataException("Invalid UTV note performance.");
        return this;
    }
}
