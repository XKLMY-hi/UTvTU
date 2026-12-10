using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        internal sealed record Value(int Tick, int Pitch, string Lyric) {
            public static Value Of(UNote note) => new(note.position, note.tone, note.lyric);
        }
        internal sealed record NoteBinding(Guid Id, Value Value, int Length);
        internal sealed record PartBinding(Guid Id, int Track, int Tick, string Name, int Length, NoteBinding[] Notes);
        internal sealed record Change(Guid Id, Value Before, Value After);
        internal sealed record Step(Guid Part, int BeforeLength, int AfterLength, Change[] Notes, WaveEdit? Wave = null, MixEdit[]? Mix = null, TrackMixProperty? Property = null, Membership? Membership = null, TrackEdit? Track = null);
        internal sealed record Gesture(string? Name, Step[] Steps);
        internal sealed record Document(int Version, PartBinding[] Parts, Gesture[] Groups, int Cursor);

        static readonly ConditionalWeakTable<UProject, UtvHistory> sessions = new();
        readonly Dictionary<UVoicePart, Guid> parts = new();
        readonly Dictionary<UNote, Guid> notes = new();
        readonly ConditionalWeakTable<UCommand, Step> steps = new();
        internal UCommandGroup[] Groups = Array.Empty<UCommandGroup>();
        internal int Cursor;
        bool unsupported;
        internal static UtvHistory? For(UProject p) => sessions.TryGetValue(p, out var session) ? session : null;
        static Guid Identity<T>(Dictionary<T, Guid> map, T item) where T : notnull {
            if (!map.TryGetValue(item, out var id)) map.Add(item, id = Guid.NewGuid());
            return id;
        }
        internal Guid PartId(UVoicePart part) => Identity(parts, part);
        internal Guid NoteId(UNote note) => Identity(notes, note);

        internal void Execute(UCommand cmd) {
            if (ExecuteArrangement(cmd)) return;
            if (cmd is not (MoveNoteCommand or ChangeNoteLyricCommand)) {
                cmd.Execute();
                unsupported = true;
                return;
            }
            var edit = (NoteCommand)cmd;
            var before = edit.Notes.Select(Value.Of).ToArray();
            int length = edit.Part.Duration;
            cmd.Execute();
            var changes = edit.Notes.Select((n,i) => new Change(NoteId(n), before[i], Value.Of(n))).ToArray();
            steps.Add(cmd,new Step(PartId(edit.Part),length,edit.Part.Duration,changes));
        }

        internal Document Capture(UProject p, UCommandGroup[] groups, int cursor) {
            if (unsupported) throw new NotSupportedException("This session used an unsupported edit. Save your current work as USTXP.");
            foreach (var track in p.tracks) TrackId(track);
            var bindings = p.parts.OfType<UVoicePart>().Select(part => new PartBinding(PartId(part),part.trackNo,
                part.position,part.name,part.Duration,part.notes.Select(n => new NoteBinding(NoteId(n),Value.Of(n),n.duration)).ToArray())).ToArray();
            var gestures = groups.Select(group => new Gesture(group.NameKey, group.Commands.Select(cmd =>
                steps.TryGetValue(cmd,out var step) ? step : throw new NotSupportedException("Unsupported history group. Save as USTXP.")).ToArray())).ToArray();
            var recorded = gestures.SelectMany(g => g.Steps).ToArray();
            int version = 1;
            if (recorded.Any(step => step.Track?.Neighbor != null)) version = 5;
            else if (recorded.Any(step => step.Track != null)) version = 4;
            else if (recorded.Any(step => step.Membership != null)) version = 3;
            else if (recorded.Any(step => step.Wave != null || step.Mix != null)) version = 2;
            var doc = new Document(version,bindings,gestures,cursor);
            Bind(p,doc,this); // Check identity and both replay directions before publishing a new copy.
            return doc;
        }

        internal static void Attach(UProject p, Document? doc, JsonObject body, Guid[]? waveIds, Dormant[]? dormant, SavedTrack[]? inactive) {
            var ids = new UtvHistory();
            ids.BindArrangement(p,body,waveIds);
            ids.RestoreTracks(p,inactive);
            ids.RestoreDormant(p,body,dormant);
            sessions.Add(p,doc == null ? ids : Bind(p,doc,ids));
        }
        internal static void ValidateProjection(Document doc, JsonObject body) {
            var sources = body["sources"]!.AsObject();
            var clips = body["clips"]!.AsObject().Select(c => c.Value!).ToLookup(c => (string)c["source"]!);
            var order = body["order"]!.AsArray();
            if (doc.Parts.Length != sources.Count(s => (string?)s.Value?["kind"] == "singing")) throw new InvalidDataException("Incomplete UTV source identities.");
            foreach (var part in doc.Parts) {
                string id = part.Id.ToString();
                var clip = clips[id].Single();
                if ((int)clip["tick"]! != part.Tick || (string)clip["track"]! != (string)order[part.Track]!)
                    throw new InvalidDataException("UTV source binding differs from the arrangement.");
                var notes = sources[id]!["notes"]!.AsArray().ToDictionary(n => (string)n!["id"]!);
                if (notes.Count != part.Notes.Length) throw new InvalidDataException("Incomplete UTV note identities.");
                foreach (var binding in part.Notes) {
                    var note = notes[binding.Id.ToString()]!;
                    if ((int)note["length"]! != binding.Length ||
                        new Value((int)note["tick"]!, (int)note["pitch"]!, (string)note["lyric"]!) != binding.Value)
                        throw new InvalidDataException("UTV note identity differs from the arrangement.");
                }
            }
        }
        static UtvHistory Bind(UProject p, Document doc, UtvHistory ids) {
            if (doc.Version is not (1 or 2 or 3 or 4 or 5) || doc.Cursor < 0 || doc.Cursor > doc.Groups.Length)
                throw new InvalidDataException("Unsupported UTV history version or cursor.");
            var history = new UtvHistory { waveIds = ids.waveIds, trackIds = ids.trackIds, unsupported = ids.unsupported };
            var byPart = new Dictionary<Guid,UVoicePart>();
            var byNote = new Dictionary<Guid,UNote>();
            var owners = new Dictionary<Guid,Guid>();
            var lengths = new Dictionary<Guid,int>();
            var values = new Dictionary<Guid,Value>();
            var projectParts = p.parts.OfType<UVoicePart>().ToLookup(x => (x.trackNo,x.position,x.name));
            foreach (var part in doc.Parts) {
                var matches = projectParts[(part.Track,part.Tick,part.Name)].ToArray();
                if (matches.Length != 1) throw new InvalidDataException("Ambiguous or missing UTV part identity.");
                var actual = matches[0];
                if (part.Length != actual.Duration || part.Notes.Length != actual.notes.Count)
                    throw new InvalidDataException("UTV part differs from the saved history.");
                history.parts.Add(actual,part.Id);
                byPart.Add(part.Id,actual);
                lengths.Add(part.Id,part.Length);
                var lookup = actual.notes.ToLookup(n => (Value.Of(n),n.duration));
                foreach (var n in part.Notes) {
                    var candidates = lookup[(n.Value,n.Length)].ToArray();
                    if (candidates.Length != 1) throw new InvalidDataException("Ambiguous or missing UTV note identity.");
                    history.notes.Add(candidates[0],n.Id);
                    byNote.Add(n.Id,candidates[0]);
                    owners.Add(n.Id,part.Id);
                    values.Add(n.Id,n.Value);
                }
            }
            if (history.parts.Count != p.parts.OfType<UVoicePart>().Count()) throw new InvalidDataException("Incomplete part map.");
            void Verify(IEnumerable<Gesture> groups, bool forward) {
                var state = new Dictionary<Guid,Value>(values);
                var duration = new Dictionary<Guid,int>(lengths);
                var waveState = ids.waveIds.ToDictionary(k => k.Value,k => WaveValue.Of(k.Key));
                var mixState = ids.trackIds.ToDictionary(k => k.Value,k => MixValue.Of(k.Key));
                var present = p.parts.OfType<UWavePart>().Where(ids.waveIds.ContainsKey).Select(w => ids.waveIds[w]).ToHashSet();
                var order = p.tracks.Select(t => ids.trackIds[t]).ToList();
                foreach (var group in groups) {
                    if (group.Steps.Length == 0) throw new InvalidDataException("Empty history gesture.");
                    foreach (var s in forward ? group.Steps.AsEnumerable() : group.Steps.Reverse()) {
                        if (s.Track is { } trackEdit) {
                            if (doc.Version < 4 || (doc.Version < 5 && (trackEdit.Neighbor != null || trackEdit.Swap)) || !mixState.ContainsKey(trackEdit.Id)) throw new InvalidDataException("Invalid track history.");
                            trackEdit.Verify(order,present,waveState,forward);
                            continue;
                        }
                        if (s.Mix != null && s.Mix.Any(m => !order.Contains(m.Track)))
                            throw new InvalidDataException("Mixer target is absent.");
                        if (s.Membership is { } membership) {
                            if (doc.Version < 3) throw new InvalidDataException("Unexpected clip membership operation.");
                            membership.Verify(present,waveState,forward);
                            continue;
                        }
                        if (s.Wave != null || s.Mix != null) {
                            if (s.Wave != null && !present.Contains(s.Wave.Clip)) throw new InvalidDataException("Audio clip is absent.");
                            if (doc.Version < 2) throw new InvalidDataException("Unexpected arrangement operation.");
                            VerifyArrangement(s,forward,waveState,mixState,order.Count);
                            continue;
                        }
                        if (duration[s.Part] != (forward ? s.BeforeLength : s.AfterLength)) throw new InvalidDataException("Invalid part history.");
                        duration[s.Part] = forward ? s.AfterLength : s.BeforeLength;
                        foreach (var n in s.Notes) {
                            if (owners[n.Id] != s.Part || state[n.Id] != (forward ? n.Before : n.After))
                                throw new InvalidDataException("Invalid note history.");
                            state[n.Id] = forward ? n.After : n.Before;
                        }
                    }
                }
            }
            Verify(doc.Groups.Take(doc.Cursor).Reverse(),false);
            Verify(doc.Groups.Skip(doc.Cursor),true);
            history.Groups = doc.Groups.Select(g => {
                var group = new UCommandGroup(g.Name,true);
                foreach (var step in g.Steps) {
                    var cmd = history.RestoreArrangement(p,step) ?? new Replay(byPart[step.Part],step.Notes.Select(n => byNote[n.Id]),step);
                    history.steps.Add(cmd,step);
                    group.Commands.Add(cmd);
                }
                return group;
            }).ToArray();
            history.Cursor = doc.Cursor;
            return history;
        }
        sealed class Replay : NoteCommand {
            readonly Step step;
            internal Replay(UVoicePart part,IEnumerable<UNote> notes,Step step) : base(part,notes) { this.step=step; }
            void Apply(bool forward) {
                lock (Part) {
                    for (int i=0;i<Notes.Length;i++) {
                        var n=Notes[i];
                        var value=forward ? step.Notes[i].After : step.Notes[i].Before;
                        Part.notes.Remove(n);
                        n.position=value.Tick;
                        n.tone=value.Pitch;
                        n.lyric=value.Lyric;
                        Part.notes.Add(n);
                    }
                    Part.Duration=forward ? step.AfterLength : step.BeforeLength;
                }
            }
            public override void Execute() => Apply(true);
            public override void Unexecute() => Apply(false);
            public override string ToString() => "Edit singing notes";
        }
    }
}
