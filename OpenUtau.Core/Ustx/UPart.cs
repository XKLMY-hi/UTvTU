using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NWaves.Operations;
using NWaves.Signals;
using OpenUtau.Api;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using Serilog;
using SharpCompress;
using YamlDotNet.Serialization;

namespace OpenUtau.Core.Ustx {
    public abstract class UPart : IUnknownYamlHolder {
        [YamlIgnore] public Pipeline.PartId Id { get; internal set; } = Pipeline.PartId.New();
        /// <summary>W27：文件里我们没建模的键（原样保留，保存时写回）。见 <see cref="UstxYaml"/>。</summary>
        [YamlIgnore]
        public UnknownYaml? Unknown { get; set; }

        public string name = "New Part";
        public string comment = string.Empty;
        public int trackNo;
        public int position = 0;

        [YamlIgnore] public virtual string DisplayName { get; }
        [YamlIgnore] public virtual int Duration { set; get; }
        [YamlIgnore] public int End { get { return position + Duration; } }

        public UPart() { }

        public abstract int GetMinDurTick(UProject project);
        public abstract int GetMaxPosiTick(UProject project);

        public virtual void BeforeSave(UProject project, UTrack track) { }
        public virtual void AfterLoad(UProject project, UTrack track) { }

        public virtual void Validate(ValidateOptions options, UProject project, UTrack track) { }

        public abstract UPart Clone();
    }

    public class UVoicePart : UPart {
        public int duration;

        [YamlMember(Order = 100)]
        public SortedSet<UNote> notes = new SortedSet<UNote>();
        [YamlMember(Order = 101)]
        public List<UCurve> curves = new List<UCurve>();
        [YamlMember(Order = 102)] public List<UMaskedCurve> maskedCurves = new();
        [YamlIgnore] public ImmutableArray<VocalTake> VocalTakes { get; internal set; } = [];
        [YamlIgnore] internal long phraseGeneration;
        [YamlIgnore] internal long phraseAppliedGeneration;
        [YamlIgnore] internal readonly Pipeline.PhraseBuildGate phraseGate = new();

        [YamlIgnore] public List<UPhoneme> phonemes = new List<UPhoneme>();
        [YamlIgnore] public int phonemesRevision = 0;
        [YamlIgnore] public List<RenderPhrase> renderPhrases = new List<RenderPhrase>();

        [YamlIgnore] private PhonemizerResponse? phonemizerResponse;
        [YamlIgnore] private Dictionary<string, Phonemizer> overridePhonemizers = new Dictionary<string, Phonemizer>();
        [YamlIgnore] private long notesTimestamp;
        [YamlIgnore] private long phonemesTimestamp;
        [YamlIgnore] private long renderRevision;

        [YamlIgnore] private ISignalSource? mix;

        [YamlIgnore] public bool PhonemesUpToDate => notesTimestamp == phonemesTimestamp;
        [YamlIgnore] public ISignalSource? Mix => mix;

        public override string DisplayName => name;
        public override int Duration { get => duration; set => duration = value; }

        public override int GetMinDurTick(UProject project) {
            int endTicks = position + (notes.Count == 0 ? 1 : notes.Max(n => n.End));
            project.timeAxis.TickPosToBarBeat(endTicks, out int bar, out int beat, out int remainingTicks);
            return project.timeAxis.BarBeatToTickPos(bar, beat + 1) - position;
        }
        /// <summary>
        /// Limits a line of curve values from (x0, y0) to (x1, y1) to the ticks of the part, from its
        /// start to its end, cutting the line where it crosses them. False when the line lies wholly
        /// outside the part, where values would have no effect.
        /// </summary>
        public bool ClipToPart(ref int x0, ref double y0, ref int x1, ref double y1) {
            int start = 0;
            int end = Duration;
            if (Math.Max(x0, x1) < start || Math.Min(x0, x1) > end) {
                return false;
            }
            (int ax, double ay, int bx, double by) = (x0, y0, x1, y1);
            double At(int x) => ax == bx ? ay : ay + (by - ay) * (x - ax) / (bx - ax);
            if (x0 < start) {
                (x0, y0) = (start, At(start));
            } else if (x0 > end) {
                (x0, y0) = (end, At(end));
            }
            if (x1 < start) {
                (x1, y1) = (start, At(start));
            } else if (x1 > end) {
                (x1, y1) = (end, At(end));
            }
            return true;
        }

        /// <summary>Whether a tick of the part lies within it.</summary>
        public bool ContainsTick(int x) => 0 <= x && x <= Duration;

        public int GetMinDurTickForNoteEdit(UProject project, int noteEnd) {
            // An edit inside a clip (including a cut or a change of key)
            // must not silently extend its right edge into the next clip.
            if (noteEnd <= Duration) return Duration;
            project.timeAxis.TickPosToBarBeat(position + noteEnd - 1, out int bar, out int beat, out int remainingTicks);
            return project.timeAxis.BarBeatToTickPos(bar + 2, 0) - position;
        }

        public override int GetMaxPosiTick(UProject project) {
            int maxStartTick = position + (notes.FirstOrDefault()?.position ?? Duration);
            project.timeAxis.TickPosToBarBeat(maxStartTick, out int bar, out int beat, out int remainingTicks);
            return project.timeAxis.BarBeatToTickPos(bar, beat - 1);
        }

        public override void BeforeSave(UProject project, UTrack track) {
            foreach (var note in notes) {
                note.BeforeSave(project, track, this);
            }
        }

        public override void AfterLoad(UProject project, UTrack track) =>
            BindVoice(project, track, project.exactVoiceLengths);

        // Native clip archives have their own explicit durations. A short
        // clip may exist only in redo, with no shortened clip in the live project.
        internal void BindVoice(UProject project, UTrack track, bool exactLength) {
            foreach (var note in notes) {
                note.AfterLoad(project, track, this);
            }
            // An explicit clip boundary is also part of the UTV history identity.
            if (!exactLength || Duration <= 0 || notes.Any(n => n.End > Duration))
                Duration = Math.Max(Duration, GetMinDurTick(project));
            foreach (var curve in curves) {
                // Curves may belong to track expressions, so resolve through the track.
                // Keep the existing descriptor when not found, so that undoing an expression
                // configuration change does not lose curves.
                if (track.TryGetExpDescriptor(project, curve.abbr, out var descriptor)) {
                    curve.descriptor = descriptor;
                } else if (project.PreserveUnboundExpressions && curve.descriptor == null) {
                    // A descriptor can return via undo, redo or a future engine. Preserve
                    // the exact sampled points without exposing an editable parameter.
                    curve.descriptor = new UExpressionDescriptor {
                        name = curve.abbr, abbr = curve.abbr, type = UExpressionType.Curve,
                        min = int.MinValue, max = int.MaxValue,
                    };
                }
            }
            // An exchange import can still discard unknown curves.
            foreach (var curve in curves.Where(curve => curve.descriptor == null)) {
                Log.Warning($"Removed curve \"{curve.abbr}\" with unknown expression from part \"{name}\".");
            }
            curves.RemoveAll(curve => curve.descriptor == null);
        }

        internal void ResetOverridePhonemizers() => overridePhonemizers.Clear();

        public override void Validate(ValidateOptions options, UProject project, UTrack track) =>
            ValidateVoice(options, project, track, null);

        sealed class PreviewPreparation {
            internal PhonemizerRequest? Request;
            internal Pipeline.PhraseSource? Source;
        }

        // Only for a detached copy. Complete the normal two validation passes
        // without adding this copy to the project or the live snapshot store.
        internal async Task PreparePreviewAsync(UProject project, UTrack track, CancellationToken token) {
            var doc = DocManager.Inst;
            var revision = doc.Revision;
            var runner = doc.PhonemizerRunner ?? throw new InvalidOperationException("takes.unavailable");
            void Check() {
                token.ThrowIfCancellationRequested();
                if (doc.Project != project || doc.Revision != revision || project.parts.Contains(this) ||
                        (uint)trackNo >= project.tracks.Count || project.tracks[trackNo] != track)
                    throw new InvalidOperationException("takes.stale");
            }
            Check();
            var preparation = new PreviewPreparation();
            ValidateVoice(new ValidateOptions { SkipTiming = true }, project, track, preparation);
            var response = await runner.PreviewAsync(preparation.Request!, project, track, token);
            Check();
            SetPhonemizerResponse(response);
            ValidateVoice(new ValidateOptions { SkipTiming = true, SkipPhonemizer = true }, project, track, preparation);
            var source = preparation.Source ?? throw new InvalidOperationException("takes.unavailable");
            var phrases = await Task.Run(source.BuildPhrases, token);
            Check();
            ApplyPhraseSourceResult(source, phrases);
        }

        void ValidateVoice(ValidateOptions options, UProject project, UTrack track, PreviewPreparation? preview) {
            UNote lastNote = null;
            foreach (UNote note in notes) {
                note.Prev = lastNote;
                note.Next = null;
                if (lastNote != null) {
                    lastNote.Next = note;
                }
                lastNote = note;
            }
            foreach (UNote note in notes) {
                note.ExtendedDuration = note.duration;
                if (track.UsesSinger && note.Prev != null && note.Prev.End == note.position && note.lyric.StartsWith("+")) {
                    note.Extends = note.Prev.Extends ?? note.Prev;
                    note.Extends.ExtendedDuration = note.End - note.Extends.position;
                } else {
                    note.Extends = null;
                }
            }
            foreach (UNote note in notes) {
                note.Validate(options, project, track, this);
            }
            if (!track.UsesSinger) {
                // Invalidate outstanding voice jobs, without touching lyrics, curves,
                // timing overrides or pitch. Chords and overlapping notes are legal here.
                lock (this) {
                    notesTimestamp = phonemesTimestamp = 0;
                    phonemizerResponse = null;
                    if (phonemes.Count > 0) { phonemes.Clear(); ++phonemesRevision; }
                    renderPhrases.Clear();
                    mix = null;
                    ++renderRevision;
                    phraseGate.MarkCompleted(++phraseGeneration);
                }
                Pipeline.DocumentSnapshotStore.Inst.RemovePart(Id);
                return;
            }
            if (!options.SkipPhonemizer) {
                var noteIndexes = new List<int>();
                var groups = new List<Phonemizer.Note[]>();

                var trackPhonemizers = new List<Phonemizer> { track.Phonemizer };
                var notePhonemizerIndices = new List<int>();

                int noteIndex = 0;
                foreach (var note in notes) {
                    if (note.OverlapError || note.Extends != null) {
                        noteIndex++;
                        continue;
                    }
                    var group = new List<UNote>() { note };
                    var next = note.Next;
                    while (next != null && next.Extends == note) {
                        group.Add(next);
                        next = next.Next;
                    }
                    groups.Add(group.Select(e => e.ToPhonemizerNote(track, this)).ToArray());
                    noteIndexes.Add(noteIndex);

                    int pIndex = 0;
                    if (!string.IsNullOrEmpty(note.PhonemizerOverride)) {
                        pIndex = trackPhonemizers.FindIndex(p => p != null && p.Name == note.PhonemizerOverride);
                        if (pIndex == -1) {
                            if (!overridePhonemizers.TryGetValue(note.PhonemizerOverride, out var newPhonemizer)) {
                                var factory = PhonemizerFactory.GetAll().FirstOrDefault(f => f.name == note.PhonemizerOverride);
                                newPhonemizer = factory?.Create();
                                if (newPhonemizer != null) {
                                    overridePhonemizers[note.PhonemizerOverride] = newPhonemizer;
                                }
                            }

                            if (newPhonemizer != null) {
                                trackPhonemizers.Add(newPhonemizer);
                                pIndex = trackPhonemizers.Count - 1;
                            } else {
                                pIndex = 0;
                            }
                        }
                    }
                    notePhonemizerIndices.Add(pIndex);
                    noteIndex++;
                }

                var request = new PhonemizerRequest() {
                    singer = track.Singer,
                    part = this,
                    timestamp = DateTime.Now.ToFileTimeUtc(),
                    noteIndexes = noteIndexes.ToArray(),
                    notes = groups.ToArray(),

                    // NEW: Feed the runner our multi-phonemizer data instead of a single phonemizer
                    phonemizers = trackPhonemizers.ToArray(),
                    notePhonemizerIndices = notePhonemizerIndices.ToArray(),

                    timeAxis = project.timeAxis.Clone(),
                };
                notesTimestamp = request.timestamp;
                if (preview != null) { preview.Request = request; return; }
                DocManager.Inst.PhonemizerRunner?.Push(request);
            }
            lock (this) {
                if (phonemizerResponse != null) {
                    var resp = phonemizerResponse;
                    if (resp.timestamp == notesTimestamp) {
                        phonemes.Clear();
                        foreach (var note in notes) {
                            note.phonemizerExpressions.Clear();
                        }

                        // Duplicate indexes only matter per note; a set keeps this linear
                        // instead of rescanning every phoneme added so far.
                        var seenIndexes = new HashSet<(UNote, int)>();
                        for (int i = 0; i < resp.phonemes.Length; ++i) {
                            var indexes = new List<int>();
                            var note = notes.ElementAtOrDefault(resp.noteIndexes[i]);
                            for (int j = 0; j < resp.phonemes[i].Length; ++j) {
                                var phoneme = new UPhoneme() {
                                    rawPosition = resp.phonemes[i][j].position - position,
                                    rawPhoneme = resp.phonemes[i][j].phoneme,
                                    index = resp.phonemes[i][j].index ?? j,
                                    Parent = note,
                                    ErrorException = resp.phonemes[i][j].error
                                };
                                // Check for duplicate indexes
                                if (!seenIndexes.Add((phoneme.Parent, phoneme.index))) {
                                    try {
                                        throw new ArgumentException("Duplicate phoneme index.");
                                    } catch (Exception e) {
                                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                                        continue;
                                    }
                                }
                                phonemes.Add(phoneme);
                                indexes.Add(phoneme.index);
                                if (resp.phonemes[i][j].expressions != null && resp.phonemes[i][j].expressions.Any()) {
                                    resp.phonemes[i][j].expressions.ForEach(exp => {
                                        if (track.TryGetExpDescriptor(project, exp.abbr, out var descriptor)) {
                                            if (descriptor.type != UExpressionType.Curve && descriptor.min <= exp.value && exp.value <= descriptor.max) {
                                                note.phonemizerExpressions.Add(new UExpression(descriptor) {
                                                    index = phoneme.index,
                                                    value = exp.value
                                                });
                                            }
                                        }
                                    });
                                }
                            }
                            indexes.Sort();
                            note.phonemeIndexes = indexes.ToArray();
                        }
                        phonemesTimestamp = resp.timestamp;
                    }
                    phonemizerResponse = null;
                }
            }
            if (!options.SkipPhoneme) {
                UPhoneme lastPhoneme = null;
                foreach (var phoneme in phonemes) {
                    phoneme.Prev = lastPhoneme;
                    phoneme.Next = null;
                    if (lastPhoneme != null) {
                        lastPhoneme.Next = phoneme;
                    }
                    lastPhoneme = phoneme;
                }
                foreach (var note in notes) {
                    for (int i = note.phonemeOverrides.Count - 1; i >= 0; --i) {
                        if (note.phonemeOverrides[i].IsEmpty) {
                            note.phonemeOverrides.RemoveAt(i);
                        }
                    }
                }
                foreach (var phoneme in phonemes) {
                    phoneme.position = phoneme.rawPosition;
                    phoneme.phoneme = phoneme.rawPhoneme;
                    phoneme.preutterDelta = null;
                    phoneme.overlapDelta = null;
                    phoneme.attackTimeDelta = null;
                    phoneme.releaseTimeDelta = null;
                    var note = phoneme.Parent;
                    if (note == null) {
                        continue;
                    }
                    var o = note.phonemeOverrides.FirstOrDefault(o => o.index == phoneme.index);
                    if (o != null) {
                        phoneme.position += o.offset ?? 0;
                        phoneme.phoneme = !string.IsNullOrWhiteSpace(o.phoneme) ? o.phoneme : phoneme.rawPhoneme;
                        phoneme.preutterDelta = o.preutterDelta;
                        phoneme.overlapDelta = o.overlapDelta;
                        phoneme.attackTimeDelta = o.attackTimeDelta;
                        phoneme.releaseTimeDelta = o.releaseTimeDelta;
                    }
                }
                // 音素化器应当按下标返回递增位置：如果没做到，先报出来，而不是让下面的
                // "安全处理"静默修好（rawPosition 是用户音素覆盖**之前**的音素化器输出，
                // 所以这里只会命中音素化器本身的问题，不会误报用户改过的 offset）。
                // （上游 fe0894d3）
                for (int i = 0; i < phonemes.Count - 1; ++i) {
                    if (phonemes[i].rawPosition > phonemes[i + 1].rawPosition) {
                        Log.Warning("Out-of-order phonemes in part {Part}: {Phoneme} at {Position} comes after {Next} at {NextPosition}.",
                            name, phonemes[i].rawPhoneme, phonemes[i].rawPosition,
                            phonemes[i + 1].rawPhoneme, phonemes[i + 1].rawPosition);
                        break;
                    }
                }
                // Safety treatment after phonemizer output and phoneme overrides.
                for (int i = phonemes.Count - 2; i >= 0; --i) {
                    phonemes[i].position = Math.Min(phonemes[i].position, phonemes[i + 1].position - 10);
                }
                foreach (var phoneme in phonemes) {
                    var note = phoneme.Parent;
                    if (note == null) {
                        continue;
                    }
                    phoneme.Validate(options, project, track, this, note);
                }
            }
            long generation = ++phraseGeneration;
            if (!PhonemesUpToDate) {
                lock (this) { renderPhrases.Clear(); ++renderRevision; }
                phraseGate.MarkCompleted(generation);
                return;
            }
            var source = Pipeline.PhraseSource.FromPart(project, track, this, generation);
            if (source == null) {
                lock (this) { renderPhrases.Clear(); ++renderRevision; }
                phraseGate.MarkCompleted(generation);
                return;
            }
            if (preview != null) { preview.Source = source; return; }
            Pipeline.DocumentSnapshotStore.Inst.SetPart(this, source);
            phraseGate.MarkPending(generation);
            var builder = Pipeline.PhraseSourceBuilder.Current;
            if (ReferenceEquals(project, DocManager.Inst.Project) && builder != null && builder.Push(source, this)) return;
            ApplyPhraseSourceResult(source, source.BuildPhrases());
        }

        internal void ApplyPhraseSourceResult(Pipeline.PhraseSource source, RenderPhrase[] phrases) {
            lock (this) {
                if (source.Generation != phraseGeneration || source.Generation <= phraseAppliedGeneration) return;
                phraseAppliedGeneration = source.Generation;
                renderPhrases.Clear(); renderPhrases.AddRange(phrases); ++renderRevision;
            }
            phraseGate.MarkCompleted(source.Generation);
            if (Pipeline.PhraseSourceBuilder.Current != null && DocManager.Inst.Project.parts.Contains(this)) {
                DocManager.Inst.ExecuteCmd(new PhonemizedNotification());
            }
        }
        internal bool WaitPhraseSource(TimeSpan timeout, System.Threading.CancellationToken token = default) =>
            phraseGate.WaitFor(System.Threading.Interlocked.Read(ref phraseGeneration), timeout, token);

        internal void SetPhonemizerResponse(PhonemizerResponse response) {
            lock (this) {
                phonemizerResponse = response;
            }
        }

        internal RenderPartRequest GetRenderRequest() {
            lock (this) {
                return new RenderPartRequest() {
                    part = this,
                    revision = renderRevision,
                    trackNo = trackNo,
                    phrases = renderPhrases.ToArray(),
                };
            }
        }

        internal void SetMix(ISignalSource mix) {
            lock (this) {
                this.mix = mix;
            }
        }

        internal bool TrySetMix(ISignalSource mix, long revision) {
            lock (this) {
                if (revision != renderRevision) return false;
                this.mix = mix;
                return true;
            }
        }

        public override UPart Clone() {
            return new UVoicePart() {
                Unknown = Unknown?.Copy(),
                name = name,
                comment = comment,
                trackNo = trackNo,
                position = position,
                notes = new SortedSet<UNote>(notes.Select(note => note.Clone())),
                curves = curves.Select(c => c.Clone()).ToList(),
                maskedCurves = maskedCurves.Select(c => c.Clone()).ToList(),
                VocalTakes = VocalTakes,
                Duration = Duration,
            };
        }
    }

    public partial class UWavePart : UPart {
        string _filePath;

        [YamlIgnore]
        public string FilePath {
            set {
                _filePath = value;
                name = Path.GetFileName(value);
            }
            get { return _filePath; }
        }

        [YamlMember(Order = 100)] public string relativePath;
        [YamlMember(Order = 101)] public double fileDurationMs;
        [YamlMember(Order = 102)] public int skip;
        [YamlMember(Order = 103)] public int trim;
        [YamlMember(Order = 104)] public int fadein;
        [YamlMember(Order = 105)] public int fadeout;
        [YamlMember(Order = 106)] public UInstrumentClip? instrument;
        [YamlMember(Order = 107, DefaultValuesHandling = DefaultValuesHandling.OmitNull)]
        public UAudioEdit? audio;
        [YamlIgnore] public bool IsLiveInstrument => instrument?.Live == true;

        [YamlIgnore]
        public override string DisplayName => Missing ? $"[Missing] {name}" : name;
        [YamlIgnore]
        public override int Duration {
            get => duration;
            set { }
        }
        [YamlIgnore] public bool Missing { get; private set; }
        [YamlIgnore] public float[] Samples { get; private set; }
        [YamlIgnore] public Task<DiscreteSignal[]> Peaks { get; set; }

        [YamlIgnore] public int channels;
        [YamlIgnore] public int sampleRate;
        [YamlIgnore] public int peaksSampleRate;

        private int duration;

        // Empty live inputs are valid only inside the monitor graph. The temporary
        // range must never be serialized or replace the actual edited part.
        internal UWavePart ForRecording(int endTick) => ForMonitor(position, endTick);

        public UWavePart ForMonitor(int startTick, int endTick) {
            if (!IsLiveInstrument || endTick <= startTick || startTick < 0)
                throw new ArgumentOutOfRangeException(nameof(endTick));
            return new UWavePart {
                trackNo = trackNo, name = name, position = startTick, skip = checked(skip + startTick - position),
                instrument = instrument, duration = checked(endTick - startTick),
            };
        }

        public double GetSkipMs(UProject project) {
            return project.timeAxis.MsBetweenTickPos(position - skip, position);
        }

        public double GetTrimMs(UProject project) {
            return project.timeAxis.MsBetweenTickPos(End, End + trim);
        }

        public override int GetMinDurTick(UProject project) {
            return project.resolution;
        }

        public override int GetMaxPosiTick(UProject project) {
            return End - project.resolution;
        }

        public override UPart Clone() {
            var part = CopyMetadata(duplicate: true);
            part.Load(DocManager.Inst.Project);
            return part;
        }

        internal UWavePart CopyForTiming(UProject project, bool duplicate = false) {
            var part = CopyMetadata(duplicate);
            lock (loadLockObj) {
                // A clock change does not modify the audio file. Keep one decoded buffer in
                // memory for the undo pair. Never share an in-flight load with another owner.
                if (Samples != null && loadingPath == FilePath) {
                    part.Samples = Samples;
                    part.Peaks = Peaks;
                    part.sampleRate = sampleRate;
                    part.peaksSampleRate = peaksSampleRate;
                    part.channels = channels;
                    part.loadingPath = loadingPath;
                    part.sampleLoad = sampleLoad;
                    return part;
                }
            }
            part.Load(project);
            return part;
        }

        UWavePart CopyMetadata(bool duplicate) {
            return new UWavePart() {
                Unknown = Unknown?.Copy(),
                name = name,
                comment = comment,
                trackNo = trackNo,
                position = position,
                fileDurationMs = fileDurationMs,
                duration = duration,
                _filePath = _filePath,
                instrument = instrument?.Copy(duplicate),
                audio = audio,
                relativePath = relativePath,
                skip = skip,
                trim = trim,
                // 补 fades——此前复制/重复波形件静默丢渐入渐出
                fadein = fadein,
                fadeout = fadeout,
            };
        }

        readonly object loadLockObj = new();
        TaskCompletionSource<Exception?>? sampleLoad;
        string? loadingPath;

        // A consumer can abandon its wait without cancelling a decode shared by other jobs.
        // The editor's waveform peaks are independent of playback readiness.
        internal Exception? WaitForSamples(CancellationToken token) {
            while (Volatile.Read(ref sampleLoad) is { } load) {
                token.ThrowIfCancellationRequested();
                var failure = load.Task.WaitAsync(token).GetAwaiter().GetResult();
                if (ReferenceEquals(load, Volatile.Read(ref sampleLoad))) return failure;
            }
            return null; // In-memory sources need no decode.
        }

        public void Load(UProject project) => Load(project, Format.Wave.OpenFile);

        // A private audition is never drawn in the arrangement. Do not resample it for
        // waveform peaks, and let its owner wait until the temporary file has been closed.
        public async Task LoadForAuditionAsync(UProject project) {
            Load(project, Format.Wave.OpenFile, buildPeaks: false);
            if (await sampleLoad!.Task.ConfigureAwait(false) is { } failure)
                throw new InvalidDataException("Could not decode instrument preview.", failure);
        }

        internal void Load(UProject project, Func<string, NAudio.Wave.WaveStream> open, bool buildPeaks = true,
                CancellationToken cancellation = default) {
            if (IsLiveInstrument) {
                // Reuse the arrangement's trim, fade and undo model, without inventing
                // a WAV, queuing a decoder, or opening the plug-in while loading a file.
                _filePath = relativePath = string.Empty;
                sampleRate = Vst.InstrumentRender.Rate;
                channels = 2;
                Missing = false;
                Peaks = Task.FromResult<DiscreteSignal[]>(null!);
                UpdateDuration(project);
                return;
            }
            string path = FilePath;
            lock (loadLockObj) {
                if (loadingPath == path && sampleLoad != null && !Missing &&
                    (Samples != null || !sampleLoad.Task.IsCompleted)) {
                    UpdateDuration(project);
                    return;
                }
                var ready = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var previous = Interlocked.Exchange(ref sampleLoad, ready);
                previous?.TrySetResult(null); // Wake consumers so they observe the replacement.
                loadingPath = path;
                Missing = false;
                Samples = null!;
                sampleRate = peaksSampleRate = channels = 0;
                try {
                    using var wave = open(path);
                    fileDurationMs = wave.TotalTime.TotalMilliseconds;
                    channels = Math.Min(wave.WaveFormat.Channels, 2);
                    if (channels <= 0 || fileDurationMs <= 0)
                        throw new InvalidDataException("Empty audio stream.");
                    UpdateDuration(project);
                } catch (Exception error) {
                    Log.Error(error, "Failed to open wave part {Path}", path);
                    Missing = true;
                    if (fileDurationMs <= 0) fileDurationMs = 10000;
                    Peaks = Task.FromResult<DiscreteSignal[]>(null!);
                    ready.TrySetResult(error);
                    return;
                }
                int channelCount = channels;
                var warp = audio?.Warp;
                Peaks = Task.Run(() => LoadSamples(path, open, channelCount, ready, buildPeaks, warp, cancellation));
            }
        }

        DiscreteSignal[] LoadSamples(string path, Func<string, NAudio.Wave.WaveStream> open, int channelCount,
                TaskCompletionSource<Exception?> ready, bool buildPeaks, UAudioWarp? warp, CancellationToken cancellation) {
            var timer = Stopwatch.StartNew();
            float[] samples;
            try {
                using (var wave = open(path)) {
                    if (Math.Min(wave.WaveFormat.Channels, 2) != channelCount)
                        throw new InvalidDataException("Audio channels changed while loading.");
                    cancellation.ThrowIfCancellationRequested();
                    samples = Format.Wave.GetStereoSamples(wave);
                    if (samples.Length == 0 || samples.Length % channelCount != 0)
                        throw new InvalidDataException("Audio could not be decoded into complete frames.");
                }
                if (warp != null) samples = AudioWarpProcessor.Render(samples, channelCount, warp, cancellation);
            } catch (Exception error) {
                lock (loadLockObj) {
                    if (sampleLoad == ready) Missing = true;
                    ready.TrySetResult(error);
                }
                if (error is not OperationCanceledException) Log.Error(error, "Failed to decode wave part {Path}", path);
                return null!;
            }
            const int rate = 44100;
            lock (loadLockObj) {
                if (sampleLoad != ready) return null!;
                sampleRate = rate;
                Samples = samples;
                ready.TrySetResult(null);
            }
            Log.Information("Loaded {Path} {Elapsed}", path, timer.Elapsed);
            if (!buildPeaks) return null!;
            try {
                timer.Restart();
                int length = samples.Length / channelCount;
                var peaks = new DiscreteSignal[channelCount];
                var resampler = new Resampler();
                for (int i = 0; i < channelCount; ++i) {
                    if (Volatile.Read(ref sampleLoad) != ready) return null!;
                    var channel = new float[length];
                    for (int j = 0; j < length; ++j) channel[j] = samples[j * channelCount + i];
                    peaks[i] = resampler.Decimate(new DiscreteSignal(rate, channel, false), 10);
                    var values = peaks[i].Samples;
                    for (int j = 0; j < values.Length; ++j) values[j] = Math.Clamp(values[j], -1, 1);
                }
                lock (loadLockObj) {
                    if (sampleLoad != ready) return null!;
                    peaksSampleRate = rate / 10;
                }
                Log.Information("Built peaks {Path} {Elapsed}", path, timer.Elapsed);
                return peaks;
            } catch (Exception error) {
                Log.Warning(error, "Waveform preview failed for {Path}", path);
                return null!;
            }
        }

        public override void Validate(ValidateOptions options, UProject project, UTrack track) {
            if (audio?.Warp != null && sampleLoad == null && Samples == null) Load(project);
            UpdateDuration(project);
        }

        private void UpdateDuration(UProject project) {
            if (audio != null) {
                audio.Validate();
                if (instrument != null) throw new InvalidDataException("An instrument cannot own an audio edit.");
                double start = project.timeAxis.TickPosToMsPos(position);
                duration = Math.Max(1, project.timeAxis.MsPosToTickPos(start + UAudioEdit.Ms(audio.Frames)) - position);
                return;
            }
            double fileStartMs = project.timeAxis.TickPosToMsPos(position - skip);
            if (IsLiveInstrument) {
                int origin = checked(position - skip);
                var clip = instrument!;
                if (string.IsNullOrWhiteSpace(clip.PluginUid) || clip.InstanceId == Guid.Empty ||
                    clip.Notes is not { Count: > 0 } || clip.Notes.Any(n => n == null || !n.IsValid()))
                    throw new System.IO.InvalidDataException("Invalid live instrument clip.");
                int end = checked(origin + clip.Notes.Max(n => n.Tick + n.Length));
                fileDurationMs = project.timeAxis.TickPosToMsPos(end) - fileStartMs + Vst.InstrumentTiming.TailSeconds * 1000d;
                if (!double.IsFinite(fileDurationMs) || fileDurationMs <= 0)
                    throw new System.IO.InvalidDataException("Invalid live instrument duration.");
            }
            int fileEnd = project.timeAxis.MsPosToTickPos(fileStartMs + fileDurationMs);
            duration = fileEnd - trim - position;
        }

        public override void BeforeSave(UProject project, UTrack track) {
            if (IsLiveInstrument) {
                relativePath = string.Empty;
                return;
            }
            var directory = Path.GetDirectoryName(project.FilePath);
            relativePath = string.IsNullOrEmpty(directory) ? FilePath : Path.GetRelativePath(directory,FilePath);
        }

        public override void AfterLoad(UProject project, UTrack track) {
            if (IsLiveInstrument) {
                Load(project);
                return;
            }
            try {
                // A project may carry a renamed clip or a frozen instrument whose file name is a hash.
                if (!string.IsNullOrWhiteSpace(relativePath) || string.IsNullOrEmpty(_filePath)) {
                    _filePath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project.FilePath) ?? "", relativePath ?? ""));
                }
                if (string.IsNullOrWhiteSpace(name) || name == "New Part") {
                    name = Path.GetFileName(_filePath);
                }
            } catch {
                if (string.IsNullOrWhiteSpace(FilePath)) {
                    throw;
                }
            }
            Load(project);
        }

        public ISignalSource TrimSamples(UProject project) {
            var axis = project.timeAxis;
            var data = Samples ?? throw new InvalidOperationException("The audio clip is not decoded.");
            if (audio is { } edit) {
                edit.Validate();
                int trim = Math.Max(0, data.Length / channels - edit.StartFrame - edit.Frames);
                return new AudioClipSource(data, channels, UAudioEdit.Frame(project, position), edit.StartFrame,
                    trim, edit.InLength, edit.OutLength, edit.GainDb, edit.Reverse, edit.InOffset, edit.OutOffset);
            }
            int Frames(double ms) => (int)(ms * sampleRate / 1000);
            return new AudioClipSource(data, channels,
                (int)(axis.TickPosToMsPos(position) * AudioSettings.SampleRate / 1000),
                Frames(GetSkipMs(project)), Frames(GetTrimMs(project)),
                Frames(axis.MsBetweenTickPos(position, position + fadein)),
                Frames(axis.MsBetweenTickPos(End - fadeout, End)));
        }
    }
}
