using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NAudio.Wave;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Format;

// USTX cannot represent a reversed source or a partial fade. Deliver only the
// audible frames, before the track rack, and roll them back if publication fails.
internal sealed class AudioClipDelivery : IDisposable {
    readonly List<string> files = new();
    bool accepted;

    internal string Write(UProject project, UWavePart clip, string folder, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        var edit = clip.audio ?? throw new InvalidOperationException("No audio edit.");
        if (clip.WaitForSamples(token) is { } error)
            throw new InvalidDataException("Could not read the audio clip.", error);
        if (clip.Missing || clip.Samples == null || clip.Samples.Length / clip.channels < edit.StartFrame + edit.Frames)
            throw new InvalidDataException("The source recording is missing or incomplete.");
        var source = clip.TrimSamples(project);
        int first = UAudioEdit.Frame(project, clip.position);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"clip-{Guid.NewGuid():N}.wav");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        files.Add(path);
        using var writer = new WaveFileWriter(stream, WaveFormat.CreateIeeeFloatWaveFormat(AudioSettings.SampleRate, 2));
        var buffer = new float[16384];
        for (int i = 0; i < edit.Frames;) {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(edit.Frames - i, buffer.Length / 2);
            Array.Clear(buffer, 0, count * 2);
            source.Mix(checked((first + i) * 2), buffer, 0, count * 2);
            writer.WriteSamples(buffer, 0, count * 2);
            i += count;
        }
        return path;
    }

    internal void Accept() => accepted = true;

    public void Dispose() {
        if (accepted) return;
        foreach (var file in files) {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                Log.Warning(ex, "Could not discard temporary clip {File}", file);
            }
        }
    }
}
