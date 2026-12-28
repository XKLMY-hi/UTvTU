using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Vst;

// Freeze into private files first. A failed render, cancelled request or changed document
// must leave all the previous clips playable. Ownership transfers only after the undo group.
public sealed class InstrumentBatch : IDisposable {
    public sealed record Item(UWavePart? Previous, UInstrumentClip Sound, string Wave);
    public sealed class SilentClipException : InvalidOperationException { }

    readonly List<Item> items = new();
    public IReadOnlyList<Item> Items => items;
    bool accepted;

    InstrumentBatch() { }

    public static Task<InstrumentBatch> RenderAsync(UInstrumentClip primary, UWavePart? previous, int origin,
            IReadOnlyList<UWavePart> linked, TimeAxis axis, int resolution, string folder,
            IProgress<(int Index, int Count)> progress, CancellationToken token) {
        var clock = axis.Clone();
        return RenderAsync(primary, previous, origin, linked,
            (clip, tick, ct) => InstrumentRender.RunAsync(clip, clock, tick, folder, ct, resolution), progress, token);
    }

    internal static async Task<InstrumentBatch> RenderAsync(UInstrumentClip primary, UWavePart? previous, int origin,
            IReadOnlyList<UWavePart> linked, Func<UInstrumentClip, int, CancellationToken, Task<InstrumentRender.Result>> render,
            IProgress<(int Index, int Count)>? progress, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        var plan = new List<(UWavePart? Part, UInstrumentClip Clip, int Tick)> {
            (previous, primary.Copy(false), origin),
        };
        int? track = previous?.trackNo ?? linked.FirstOrDefault()?.trackNo;
        var seen = new HashSet<UWavePart>();
        foreach (var part in linked) {
            if (part == previous || !seen.Add(part) || part.trackNo != track ||
                    part.instrument == null || part.instrument.PluginUid != primary.PluginUid)
                throw new InvalidOperationException("The selected instrument clips have changed.");
            plan.Add((part, part.instrument.Copy(false), checked(part.position - part.skip)));
        }
        return await RenderPlanAsync(plan, true, render, progress, token).ConfigureAwait(false);
    }

    // A plain USTX receiver knows only WAV clips. Capture the inputs before
    // going to a worker and keep every file private until the copy commits.
    internal static Task<InstrumentBatch> ForCopyAsync(UProject project, UWavePart[] clips, string folder,
            IProgress<(int Index, int Count)>? progress, CancellationToken token) {
        var axis = project.timeAxis.Clone();
        int resolution = project.resolution;
        var plan = new List<(UWavePart? Part, UInstrumentClip Clip, int Tick)>();
        foreach (var part in clips) {
            token.ThrowIfCancellationRequested();
            plan.Add((part, part.instrument!.Copy(false), checked(part.position - part.skip)));
        }
        return Task.Run(() => RenderPlanAsync(plan, false, (clip, tick, ct) =>
            InstrumentRender.RunAsync(clip, axis, tick, folder, ct, resolution), progress, token), token);
    }

    public static Task<InstrumentBatch> RefreshAsync(UProject project, IReadOnlyList<UWavePart> clips, string folder,
            IProgress<(int Index, int Count)>? progress, CancellationToken token) {
        var clock = project.timeAxis.Clone();
        int resolution = project.resolution;
        return RefreshAsync(project, clips,
            (clip, tick, ct) => InstrumentRender.RunAsync(clip, clock, tick, folder, ct, resolution), progress, token);
    }

    internal static Task<InstrumentBatch> RefreshAsync(UProject project, IReadOnlyList<UWavePart> clips,
            Func<UInstrumentClip, int, CancellationToken, Task<InstrumentRender.Result>> render,
            IProgress<(int Index, int Count)>? progress, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        var plan = new List<(UWavePart? Part, UInstrumentClip Clip, int Tick)>();
        var seen = new HashSet<UWavePart>();
        var existing = project.parts.ToHashSet();
        foreach (var part in clips) {
            if (!seen.Add(part) || !existing.Contains(part) || !InstrumentTiming.NeedsUpdate(project, part))
                throw new InvalidOperationException("The selected instrument clips have changed.");
            plan.Add((part, part.instrument!.Copy(false), checked(part.position - part.skip)));
        }
        if (plan.Count == 0) throw new InvalidOperationException("No instrument clips to refresh.");
        return RenderPlanAsync(plan, false, render, progress, token);
    }

    static async Task<InstrumentBatch> RenderPlanAsync(
            IReadOnlyList<(UWavePart? Part, UInstrumentClip Clip, int Tick)> plan, bool shareSound,
            Func<UInstrumentClip, int, CancellationToken, Task<InstrumentRender.Result>> render,
            IProgress<(int Index, int Count)>? progress, CancellationToken token) {
        var batch = new InstrumentBatch();
        try {
            // One child at a time bounds the plugin working set even on a long arrangement.
            // Reuse a single snapshot, never the individual worker's post-render state.
            string? sound = plan[0].Clip.StateBase64;
            foreach (var (part, clip, tick) in plan) {
                token.ThrowIfCancellationRequested();
                progress?.Report((batch.items.Count + 1, plan.Count));
                if (shareSound) clip.StateBase64 = sound;
                var result = await render(clip, tick, token).ConfigureAwait(false);
                // A plug-in may serialize transient counters or random IDs on load. Keep an
                // explicit saved preset byte-identical so an inherited sound still matches.
                if (shareSound && batch.items.Count == 0) sound ??= result.Stats.State;
                clip.StateBase64 ??= shareSound ? sound : result.Stats.State;
                batch.items.Add(new Item(part, clip, result.Wave));
                token.ThrowIfCancellationRequested();
                if (!float.IsFinite(result.Stats.Peak) || result.Stats.Peak <= 0) throw new SilentClipException();
            }
            return batch;
        } catch {
            batch.Dispose();
            throw;
        }
    }

    public void Accept() => accepted = true;

    public void Dispose() {
        if (accepted) return;
        foreach (var item in items) {
            try {
                File.Delete(item.Wave);
                string? folder = Path.GetDirectoryName(item.Wave);
                if (folder != null && Guid.TryParseExact(Path.GetFileName(folder), "N", out _) &&
                    !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                Log.Warning(ex, "Cannot remove temporary instrument freeze {Path}", item.Wave);
            }
        }
        items.Clear();
    }
}
