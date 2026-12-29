using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.SignalChain;

namespace OpenUtau.Core.Ustx;

/// <summary>The edit refers to the original decoded media, never a previous
/// stretch. A split reuses the same transform and crops in output frames.</summary>
public sealed record UAudioWarp {
    public int Version { get; init; } = 1;
    public int OriginalFrames { get; init; }
    public int InputStart { get; init; }
    public int InputFrames { get; init; }
    public int OutputFrames { get; init; }
    public double Semitones { get; init; }

    internal void Validate() {
        if (Version != 1 || OriginalFrames < 1 || InputStart < 0 || InputFrames < 1 ||
            InputFrames > OriginalFrames - InputStart || OutputFrames < 1 || OutputFrames > Array.MaxLength / 2 ||
            OutputFrames * 2L + 1 < InputFrames || OutputFrames > 2L * InputFrames ||
            !(Semitones is >= -12 and <= 12))
            throw new InvalidDataException("Invalid timing or pitch transform.");
    }

    internal int OriginalAt(int frame) => checked(InputStart +
        (int)Math.Round((double)frame * InputFrames / OutputFrames, MidpointRounding.AwayFromZero));
}

public partial class UWavePart {
    // A dormant undo version needs no stretching until it actually enters the timeline.
    internal void LoadRetained(UProject project) {
        if (audio?.Warp == null) {
            Load(project);
            return;
        }
        Missing = !File.Exists(FilePath);
        UpdateDuration(project);
    }

    public async Task<UWavePart> PrepareAudioEditAsync(UProject project, double gainDb, bool reverse,
            double durationRatio, double semitones, CancellationToken token = default) {
        token.ThrowIfCancellationRequested();
        if (instrument != null || Missing) throw new InvalidOperationException("section.missing");
        var current = Volatile.Read(ref sampleLoad);
        if (current != null && await current.Task.WaitAsync(token) is { } error)
            throw new InvalidDataException("Could not decode source audio.", error);
        token.ThrowIfCancellationRequested();
        var before = UAudioEdit.Capture(project, this);
        var after = before.Retime(durationRatio, semitones) with { GainDb = gainDb, Reverse = reverse };
        after.Validate();
        var copy = after.Warp == before.Warp ? CopyForTiming(project) : CopyMetadata(false);
        copy.audio = after;
        after.SetHandles(project, copy);
        if (after.Warp == before.Warp) copy.UpdateDuration(project);
        else {
            copy.Load(project, Format.Wave.OpenFile, buildPeaks: true, token);
            var failed = await copy.sampleLoad!.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (failed != null || copy.Samples == null)
                throw new InvalidDataException("Could not prepare the timing and pitch edit.", failed);
        }
        return copy;
    }
}
