using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Vst;

public readonly record struct LiveInstrumentStatus(int Ready, int Loading, int Failed, int Underruns, string? Problem) {
    public int Count => Ready + Loading + Failed;
}

// Owns a project's resident synth processes. A playback lease owns only a stream.
// Stopping/looping the transport must never repeat plug-in discovery or creation.
internal sealed partial class LiveInstrumentRack {
    sealed class Slot {
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly Task<InstrumentAudition> Instrument;
        internal readonly string Name;
        internal LiveInstrumentSource? Source;
        internal bool Lost => Instrument.IsCompleted && (!Instrument.IsCompletedSuccessfully || !Instrument.Result.IsAlive);

        internal Slot(LiveInstrumentPlan plan, InstrumentAudition? adopted) {
            Name = plan.Name;
            Instrument = adopted != null ? Task.FromResult(adopted) : Task.Run(() => Load(plan, Lifetime.Token));
        }

        static async Task<InstrumentAudition> Load(LiveInstrumentPlan plan, CancellationToken token) {
            var entry = plan.Sound.Resolve(plan.Name);
            var setup = new InstrumentAudition.Setup(Environment.ProcessId, entry.Path, entry.Uid,
                plan.Sound.State, plan.Clock, InstrumentOutput.Resident);
            await startup.WaitAsync(token).ConfigureAwait(false);
            try { return await InstrumentAudition.LaunchAsync(setup, token).ConfigureAwait(false); }
            finally { startup.Release(); }
        }

        internal async Task Release() {
            try {
                Lifetime.Cancel();
                var session = await Instrument.ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
            } catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Debug(ex, "Releasing a VST3 instrument"); }
            finally { Lifetime.Dispose(); }
        }
    }

    // Limit simultaneous DLL initializations and sample-library disk pressure.
    static readonly SemaphoreSlim startup = new(2);
    readonly object gate = new();
    readonly Dictionary<LiveSound, Slot> slots = new();
    internal InstrumentScoreCache Scores { get; } = new();

    internal int Count { get { lock (gate) return slots.Count; } }

    // Read by the UI at low frequency. No property change events, strings or
    // logs are produced on a device callback, including when a process dies.
    internal LiveInstrumentStatus Snapshot() {
        lock (gate) {
            int ready = 0, loading = 0, failed = 0, drops = 0;
            string? problem = null, late = null;
            foreach (var slot in slots.Values) {
                if (!slot.Instrument.IsCompleted) loading++;
                else if (slot.Lost || slot.Source?.Failed == true) {
                    failed++;
                    problem ??= slot.Name;
                } else {
                    ready++;
                    int missed = slot.Source?.Underruns ?? 0;
                    if (missed != 0) late ??= slot.Name;
                    drops += missed;
                }
            }
            return new(ready, loading, failed, drops, problem ?? late);
        }
    }

    internal LiveInstrumentSource? CurrentSource(LiveSound key) {
        lock (gate) return slots.GetValueOrDefault(key)?.Source;
    }

    internal (int Pid, int Drops, bool Failed) Status(LiveSound key) {
        lock (gate) {
            if (!slots.TryGetValue(key, out var slot)) return default;
            return (slot.Instrument.IsCompletedSuccessfully && !slot.Lost ? slot.Instrument.Result.ProcessId : 0,
                slot.Source?.Underruns ?? 0, slot.Lost || slot.Source?.Failed == true);
        }
    }

    Slot Get(LiveInstrumentPlan plan, CancellationToken token, InstrumentAudition? adopted = null) {
        lock (gate) {
            token.ThrowIfCancellationRequested();
            if (slots.TryGetValue(plan.Sound, out var slot)) {
                if (!slot.Lost && slot.Source?.Failed != true) {
                    if (adopted != null && (!slot.Instrument.IsCompletedSuccessfully || slot.Instrument.Result != adopted))
                        _ = Task.Run(async () => await adopted.DisposeAsync());
                    return slot;
                }
                _ = Task.Run(slot.Release);
            }
            return slots[plan.Sound] = new Slot(plan, adopted);
        }
    }

    // Explicit Apply in the MIDI editor can hand over its warm synth. Loading an
    // untrusted project by itself never causes any third-party binaries to run.
    internal async Task WarmAsync(LiveInstrumentPlan plan, InstrumentAudition? adopted = null) {
        var slot = Get(plan, CancellationToken.None, adopted);
        try { await slot.Instrument.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warning(ex, "Could not warm instrument {Name}", plan.Name); }
    }

    internal async Task<LiveInstrumentSource> PrepareAsync(LiveInstrumentPlan plan, int first,
            CancellationToken token, InstrumentAudition? draft = null) {
        if (plan.Draft) {
            if (draft == null) throw new InvalidOperationException("The instrument editor is no longer available.");
            return await draft.PrepareAsync(plan, first, token).ConfigureAwait(false);
        }
        var slot = Get(plan, token);
        var session = await slot.Instrument.WaitAsync(token).ConfigureAwait(false);
        var source = await session.PrepareAsync(plan, first, token).ConfigureAwait(false);
        lock (gate) {
            token.ThrowIfCancellationRequested();
            if (slots.TryGetValue(plan.Sound, out var current) && current == slot)
                slot.Source = source;
            else {
                source.Retire();
                throw new OperationCanceledException("The instrument left the arrangement.");
            }
        }
        return source;
    }

    // A note-only edit cannot invalidate the mixer, voice phrases, clock or
    // transport. A later release can extend the stream. A new layer or an
    // earlier start needs a rebuild, indicated by a null result.
    internal Task? ReviseScore(UProject project, int index, int endTick, CancellationToken token) {
        if ((uint)index >= project.tracks.Count || !project.tracks[index].IsInstrument) return null;
        var track = project.tracks[index];
        LiveInstrumentPlan[] plans;
        lock (project)
            plans = LiveInstrumentPlan.CaptureScores(project, endTick: endTick, trackNo: index, cache: Scores);
        if (plans is not [var next]) return null;
        InstrumentAudition instrument;
        int ticket;
        lock (gate) {
            if (slots.Keys.Any(k => k.Track == track && k.ScoreLane > 0) ||
                    !slots.TryGetValue(next.Sound, out var slot) || !slot.Instrument.IsCompletedSuccessfully ||
                    slot.Lost || slot.Source is not { } source || !source.CanRevise(next)) return null;
            instrument = slot.Instrument.Result;
            ticket = source.Generation;
            source.MoveEnd(next.End);
        }
        return instrument.ReviseAsync(ticket, next.Notes, token, next.End);
    }

    internal Task Reconcile(UProject project) {
        Scores.ClearLegacy();
        if (Count == 0) return Task.CompletedTask;
        HashSet<LiveSound> keep;
        HashSet<UTrack?> layered;
        lock (gate) layered = slots.Keys.Where(k => k.ScoreLane > 0).Select(k => k.Track).ToHashSet();
        lock (project) {
            keep = project.parts.OfType<UWavePart>()
                .Where(p => p.IsLiveInstrument && p.trackNo >= 0 && p.trackNo < project.tracks.Count)
                .Select(p => LiveSound.For(project, p)).ToHashSet();
            foreach (var track in project.tracks) {
                if (!track.IsInstrument) { Scores.Forget(track); continue; }
                keep.Add(LiveSound.ForTrack(track));
                if (layered.Contains(track)) {
                    foreach (var plan in LiveInstrumentPlan.CaptureScores(project, trackNo: track.TrackNo, cache: Scores))
                        keep.Add(plan.Sound);
                }
            }
        }
        return ReleaseExcept(keep);
    }

    internal Task ClearAsync() {
        Scores.Clear();
        return ReleaseExcept(null);
    }

    Task ReleaseExcept(HashSet<LiveSound>? keep) {
        List<Slot>? removed = null;
        lock (gate) {
            if (keyboard != null) {
                var active = keyboard.Plan.Sound;
                if (keep == null || !keep.Contains(active with { ScoreLane = 0 })) {
                    // Let ReleaseExcept await the auxiliary slot as well.
                    Interlocked.Exchange(ref keyboard, null)?.Stop();
                } else keep.Add(active);
            }
            foreach (var key in slots.Keys.ToArray()) {
                if (keep?.Contains(key) == true) continue;
                (removed ??= new()).Add(slots[key]);
                slots.Remove(key);
            }
        }
        return removed == null ? Task.CompletedTask : Task.WhenAll(removed.Select(s => Task.Run(s.Release)));
    }
}
