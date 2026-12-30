using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        const int MaxHistoryVersion = 30;
        internal sealed record AutomationEdit(Guid Id, UTrackAutomation Before, UTrackAutomation After);
        internal sealed record SectionEdit(USection[] Before, USection[] After);
        internal sealed record Value(int Tick, int Pitch, string Lyric) {
            public static Value Of(UNote note) => new(note.position, note.tone, note.lyric);
        }
        internal sealed record NoteBinding(Guid Id, Value Value, int Length, string? Image = null);
        internal sealed record PartBinding(Guid Id, int Track, int Tick, string Name, int Length, NoteBinding[] Notes);
        internal sealed record Change(Guid Id, Value Before, Value After, int? BeforeTicks = null, int? AfterTicks = null, float? BeforeVibrato = null, float? AfterVibrato = null);
        internal sealed record Step(Guid Part, int BeforeLength, int AfterLength, Change[] Notes, WaveEdit? Wave = null, MixEdit[]? Mix = null, TrackMixProperty? Property = null, Membership? Membership = null, TrackEdit? Track = null, bool? Insert = null, VoiceMembership? Voice = null, ParameterEdit[]? Parameters = null, ImportEdit? Import = null, VoiceMove? Move = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TrackSourceEdit? Source = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SectionEdit? Sections = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AutomationEdit? Automation = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RoutingEdit? Routing = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LabelEdit? Label = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HarmonyEdit? Harmony = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InfoEdit? Info = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TakeEdit? Takes = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GraphEdit? Graph = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DefinitionEdit? Definitions = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MasterEdit? Master = null);
        internal sealed record Gesture(string? Name, Step[] Steps);
        internal sealed record Document(int Version, PartBinding[] Parts, Gesture[] Groups, int Cursor, SavedVoice[]? Inactive = null, DetachedNote[]? Detached = null,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TakeArchive? Takes = null);

        static readonly ConditionalWeakTable<UProject, UtvHistory> sessions = new();
        readonly Dictionary<UVoicePart, Guid> parts = new();
        readonly Dictionary<UNote, Guid> notes = new();
        readonly ConditionalWeakTable<UCommand, Step> steps = new();
        readonly ConditionalWeakTable<UCommandGroup, Gesture> completed = new();
        internal UCommandGroup[] Groups = Array.Empty<UCommandGroup>();
        internal int Cursor;
        bool unsupported;
        // A changed tempo map also has to reach the portable projection after
        // the corresponding gesture has aged out of the undo queue.
        internal bool ImportedTiming { get; private set; }
        // This belongs to the current file binding only. Never serialize it into a copy or recovery log.
        internal string? PreviousFormatSource { get; set; }
        internal static UtvHistory? For(UProject p) => sessions.TryGetValue(p, out var session) ? session : null;
        internal static void Adopt(UProject project,UtvHistory recorder) => sessions.AddOrUpdate(project,recorder);
        internal static void Detach(UProject project) => sessions.Remove(project);

        static Guid Identity<T>(Dictionary<T, Guid> map, T item) where T : notnull {
            if (!map.TryGetValue(item, out var id)) map.Add(item, id = Guid.NewGuid());
            return id;
        }
        internal Guid PartId(UVoicePart part) => Identity(parts, part);
        internal Guid NoteId(UNote note) => Identity(notes, note);

        internal void Execute(UCommand cmd) {
            if (cmd is ConfigureExpressionsCommand configure) {
                ExecuteDefinitions(configure);
                return;
            }
            if (cmd is ExpressionGraph.SetExpressionGraphsCommand graph) {
                var editGraph = GraphEdit.Capture(this, graph);
                cmd.Execute();
                steps.Add(cmd, new Step(Guid.Empty, 0, 0, [], Graph: editGraph));
                return;
            }
            if (cmd is SetVocalTakesCommand versions) {
                var editTakes = new TakeEdit(PartId(versions.Part), References(versions.Before), References(versions.After));
                cmd.Execute();
                steps.Add(cmd, new Step(Guid.Empty, 0, 0, [], Takes: editTakes));
                return;
            }
            if (cmd is SetProjectInfoCommand details) {
                cmd.Execute();
                steps.Add(cmd, new Step(Guid.Empty, 0, 0, Array.Empty<Change>(),
                    Info: new InfoEdit(details.Before, details.After, details.Cover)));
                return;
            }
            if (cmd is KeyCommand key) {
                var previousChart = key.project.Harmony;
                cmd.Execute();
                steps.Add(cmd, new Step(Guid.Empty, 0, 0, Array.Empty<Change>(),
                    Harmony: new HarmonyEdit(key.oldKey, key.newKey, previousChart, key.project.Harmony)));
                return;
            }
            if (TryLabel(cmd)) return;
            if (cmd is SetMasterOutputCommand master) {
                cmd.Execute();
                steps.Add(cmd, new Step(Guid.Empty, 0, 0, [], Master: new MasterEdit(master.Before, master.After)));
                return;
            }
            if (cmd is SetMixRoutingCommand routing) {
                var busEdit = RoutingEdit.Capture(routing, this);
                cmd.Execute();
                steps.Add(cmd, new Step(Guid.Empty, 0, 0, Array.Empty<Change>(), Routing: busEdit));
                return;
            }
            if (cmd is SetTrackAutomationCommand automation) {
                cmd.Execute();
                steps.Add(cmd, new Step(Guid.Empty, 0, 0, Array.Empty<Change>(),
                    Automation: new AutomationEdit(TrackId(automation.Track), automation.Before, automation.After)));
                return;
            }
            if (cmd is SetSectionsCommand sections) {
                cmd.Execute();
                steps.Add(cmd, new Step(Guid.Empty, 0, 0, Array.Empty<Change>(),
                    Sections: new SectionEdit(sections.Before, sections.After)));
                return;
            }
            if (cmd is ImportSettingsCommand import) {
                ImportedTiming |= import.Edit.After != null;
                cmd.Execute();
                steps.Add(cmd,new Step(Guid.Empty,0,0,Array.Empty<Change>(),Import:import.Edit));
                return;
            }
            if (cmd is ProjectCommand { ChangesTiming: true } timing) {
                // The v11 time-map operation already validates both sides before replay.
                // Use the same operation for interactive tempo and meter edits.
                var initialMap = ImportSettings.Read(timing.project);
                cmd.Execute();
                var after = ImportSettings.Read(timing.project);
                ImportedTiming = true;
                try {
                    initialMap.Validate();
                    after.Validate();
                } catch (InvalidDataException) {
                    // An unusual legacy map is still editable. Keep the explicit partial-history boundary.
                    return;
                }
                var change = new ImportEdit(initialMap, after, Array.Empty<string>());
                steps.Add(cmd, new Step(Guid.Empty, 0, 0, Array.Empty<Change>(), Import: change));
                return;
            }
            if (ExecuteNoteSetting(cmd) || ExecuteParameters(cmd) || ExecuteVoiceMembership(cmd) || ExecuteArrangement(cmd)) return;
            if (cmd is not (MoveNoteCommand or ChangeNoteLyricCommand or AddNoteCommand or RemoveNoteCommand or ResizeNoteCommand or RemapNotesCommand or VibratoLengthCommand)) {
                cmd.Execute();
                return;
            }
            var edit = (NoteCommand)cmd;
            var before = edit.Notes.Select(Value.Of).ToArray();
            var ticks = edit.Notes.Select(n => n.duration).ToArray();
            bool resize = cmd is ResizeNoteCommand or RemapNotesCommand or VibratoLengthCommand;
            var vibrato = resize ? edit.Notes.Select(n => n.vibrato.length).ToArray() : null;
            bool? insert = cmd is AddNoteCommand ? true : cmd is RemoveNoteCommand ? false : null;
            int length = edit.Part.Duration;
            cmd.Execute();
            var changes = edit.Notes.Select((n,i) => new Change(NoteId(n),before[i],Value.Of(n),
                insert.HasValue || resize ? ticks[i] : null,
                insert.HasValue || resize ? n.duration : null,
                vibrato?[i],resize ? n.vibrato.length : null)).ToArray();
            steps.Add(cmd,new Step(PartId(edit.Part),length,edit.Part.Duration,changes,Insert:insert));
        }

        internal void RetireAppliedGroup(UCommandGroup group) {
            // Retired edits are outside the saved range. Refresh the timing projection.
            if (!completed.TryGetValue(group,out _)) ImportedTiming = true;
        }

        internal Document Capture(UProject p, UCommandGroup[] groups, int cursor) {
            if (unsupported) throw new NotSupportedException("This session used an unsupported edit.");
            foreach (var track in p.tracks) TrackId(track);
            var bindings = p.parts.OfType<UVoicePart>().Select(part => {
                var simultaneous = part.notes.GroupBy(n => n.position).Where(g => g.Skip(1).Any()).Select(g => g.Key).ToHashSet();
                return new PartBinding(PartId(part),part.trackNo,part.position,part.name,part.Duration,
                    part.notes.Select(n => new NoteBinding(NoteId(n),Value.Of(n),n.duration,
                        simultaneous.Contains(n.position) ? TwinImage(p,part,n) : null)).ToArray());
            }).ToArray();
            var gestures = groups.Select(group => completed.TryGetValue(group,out var gesture)
                ? gesture : throw new NotSupportedException("Unsupported history group.")).ToArray();
            var recorded = gestures.SelectMany(g => g.Steps).ToArray();
            int version = 1;
            if (recorded.Any(step => step.Source != null || step.Parameters?.Any(e => e.Target.Kind == ParameterKind.Vocal) == true)) version = 14;
            else if (recorded.Any(step => step.Parameters?.Any(e => e.Slot?.Changes != null) == true)) version = 13;
            else if (recorded.Any(step => step.Move != null || step.Notes.Any(n => n.BeforeVibrato.HasValue))) version = 12;
            else if (recorded.Any(step => step.Import != null)) version = 11;
            else if (recorded.Any(step => step.Parameters?.Any(e => e.Slot != null) == true)) version = 10;
            else if (recorded.Any(step => step.Parameters != null)) version = 9;
            else if (recorded.Any(step => step.Voice != null)) version = 8;
            else if (bindings.Any(part => part.Notes.Any(n => n.Image != null)) || recorded.Any(step => step.Insert.HasValue || step.Notes.Any(n => n.BeforeTicks.HasValue))) version = 7;
            else if (recorded.Any(step => step.Track?.Voices != null)) version = 6;
            else if (recorded.Any(step => step.Track?.Neighbor != null)) version = 5;
            else if (recorded.Any(step => step.Track != null)) version = 4;
            else if (recorded.Any(step => step.Membership != null)) version = 3;
            else if (recorded.Any(step => step.Wave != null || step.Mix != null)) version = 2;
            var doc = new Document(version,bindings,gestures,cursor,ArchiveVoices(p,gestures,cursor),ArchiveNotes(recorded));
            if (p.parts.OfType<UWavePart>().Any(w => w.IsLiveInstrument) ||
                Retained(p,doc).Any(pair => pair.Wave.IsLiveInstrument)) doc = doc with { Version = 15 };
            if (recorded.Any(s => s.Sections != null)) doc = doc with { Version = 16 };
            if (p.parts.OfType<UWavePart>().Any(w => w.audio != null) ||
                Retained(p,doc).Any(pair => pair.Wave.audio != null) ||
                recorded.Any(s => s.Wave?.Before.Audio != null || s.Wave?.After.Audio != null))
                doc = doc with { Version = 17 };
            if (recorded.Any(s => s.Automation != null) || p.tracks.Any(t => !t.Automation.IsEmpty) ||
                    recorded.Any(s => s.Track != null && trackIds.Any(t => t.Value == s.Track.Id && !t.Key.Automation.IsEmpty)))
                doc = doc with { Version = 18 };
            if (recorded.Any(s => s.Routing != null) || p.MixBuses.Buses.Count > 0 ||
                    recorded.Any(s => s.Track != null && trackIds.Any(t => t.Value == s.Track.Id && !t.Key.Routing.IsDirect)))
                doc = doc with { Version = 19 };
            if (p.parts.OfType<UWavePart>().Any(w => w.audio?.Warp != null) ||
                    Retained(p,doc).Any(pair => pair.Wave.audio?.Warp != null) ||
                    recorded.Any(s => s.Wave?.Before.Audio?.Warp != null || s.Wave?.After.Audio?.Warp != null))
                doc = doc with { Version = 20 };
            if (recorded.Any(s => s.Label != null)) doc = doc with { Version = 21 };
            if (!p.Harmony.IsEmpty || recorded.Any(s => s.Harmony != null)) doc = doc with { Version = 22 };
            if (recorded.Any(s => s.Info != null)) doc = doc with { Version = 23 };
            if (ArchiveTakes(p, doc, groups) is { } takes) doc = doc with { Version = 24, Takes = takes };
            if (recorded.Any(s => s.Parameters?.Any(e => e.Target.IsSetting) == true))
                doc = doc with { Version = 25 };
            if (recorded.Any(s => s.Parameters?.Any(e => e.Target.Kind == ParameterKind.Expressions) == true))
                doc = doc with { Version = 26 };
            if (recorded.Any(s => s.Graph != null)) doc = doc with { Version = 27 };
            if (recorded.Any(s => s.Definitions != null)) doc = doc with { Version = 28 };
            if (p.Master != default || recorded.Any(s => s.Master != null)) doc = doc with { Version = 29 };
            if (p.tracks.Any(t => t.Sound != null) ||
                    p.parts.OfType<UVoicePart>().Any(part => part.notes.Any(n => n.Performance != null)) ||
                    recorded.Any(s => s.Source?.Kind == TrackSourceKind.Sound ||
                        s.Parameters?.Any(e => e.Target.Kind == ParameterKind.Performance) == true ||
                        s.Track != null && trackIds.Any(t => t.Value == s.Track.Id && t.Key.Sound != null)) ||
                    (doc.Detached != null || doc.Inactive != null) && notes.Keys.Any(n => n.Performance != null))
                doc = doc with { Version = 30 };
            Bind(p,doc,this); // Check identity and both replay directions before publishing a new copy.
            return doc;
        }

        internal static void Attach(UProject p, Document? doc, JsonObject body, Guid[]? waveIds, Dormant[]? dormant, SavedTrack[]? inactive) {
            if ((doc?.Version ?? 0) < 20 && (p.parts.OfType<UWavePart>().Any(w => w.audio?.Warp != null) ||
                    dormant?.Any(r => r.Value.Audio?.Warp != null) == true ||
                    doc?.Groups.SelectMany(g => g.Steps).Any(s => s.Wave?.Before.Audio?.Warp != null ||
                        s.Wave?.After.Audio?.Warp != null) == true))
                throw new InvalidDataException("Audio time and pitch changes require history version 20.");
            if ((doc?.Version ?? 0) < 19 && inactive?.Any(t => t.Routing != null) == true)
                throw new InvalidDataException("Archived channel routing requires history version 19.");
            if ((doc?.Version ?? 0) < 18 && inactive?.Any(t => t.Automation != null) == true)
                throw new InvalidDataException("Archived channel automation requires history version 18.");
            if ((doc?.Version ?? 0) < 17 && (p.parts.OfType<UWavePart>().Any(w => w.audio != null) ||
                dormant?.Any(r => r.Value.Audio != null) == true ||
                doc?.Groups.SelectMany(g => g.Steps).Any(s => s.Wave?.Before.Audio != null || s.Wave?.After.Audio != null) == true))
                throw new InvalidDataException("The history version does not support edited audio.");
            if ((doc?.Version ?? 0) < 15 && (p.parts.OfType<UWavePart>().Any(w => w.IsLiveInstrument) ||
                dormant?.Any(r => r.Instrument?.Live == true) == true))
                throw new InvalidDataException("The history version does not support live instruments.");
            var ids = new UtvHistory();
            ids.BindArrangement(p,body,waveIds);
            foreach (var clip in body["clips"]!.AsObject()) {
                var source = (string)clip.Value!["source"]!;
                if ((string?)body["sources"]![source]?["kind"] == "singing")
                    ids.voiceClips.Add(Guid.Parse(source),Guid.Parse(clip.Key));
            }
            foreach (var voice in doc?.Inactive ?? Array.Empty<SavedVoice>())
                ids.voiceClips.Add(voice.Binding.Id,voice.Clip);
            if (ids.voiceClips.Values.Distinct().Count() != ids.voiceClips.Count)
                throw new InvalidDataException("Duplicate vocal clip identity.");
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
            if (doc.Version is < 1 or > MaxHistoryVersion || doc.Cursor < 0 || doc.Cursor > doc.Groups.Length)
                throw new InvalidDataException("Unsupported UTV history version or cursor.");
            var history = new UtvHistory { voiceClips = ids.voiceClips, waveIds = ids.waveIds, trackIds = ids.trackIds, unsupported = ids.unsupported };
            var byPart = new Dictionary<Guid,UVoicePart>();
            var byNote = new Dictionary<Guid,UNote>();
            var owners = new Dictionary<Guid,Guid>();
            var lengths = new Dictionary<Guid,int>();
            var values = new Dictionary<Guid,Value>();
            var projectParts = p.parts.OfType<UVoicePart>().ToLookup(x => (x.trackNo,x.position,x.name));
            var archived = new Dictionary<Guid,UVoicePart>();
            if (doc.Inactive != null && doc.Version < 6) throw new InvalidDataException("Unexpected archived voice.");
            var recordedOwners = VoiceOwners(doc.Groups,doc.Cursor);
            foreach (var entry in doc.Inactive ?? Array.Empty<SavedVoice>()) {
                if (!recordedOwners.TryGetValue(entry.Binding.Id,out var owner) || owner != entry.Owner)
                    throw new InvalidDataException("Archived voice has no matching track deletion.");
                var track = ids.trackIds.Single(t => t.Value == entry.Owner).Key;
                if (doc.Version < 8 && p.tracks.Contains(track)) throw new InvalidDataException("Archived voice has an active track.");
                archived.Add(entry.Binding.Id,ReadVoice(p,track,entry));
            }
            foreach (var part in doc.Parts.Concat(doc.Inactive?.Select(v => v.Binding) ?? Enumerable.Empty<PartBinding>())) {
                var matches = archived.TryGetValue(part.Id,out var detached) ? new[]{detached} : projectParts[(part.Track,part.Tick,part.Name)].ToArray();
                if (matches.Length != 1) throw new InvalidDataException("Ambiguous or missing UTV part identity.");
                var actual = matches[0];
                if (part.Length != actual.Duration || part.Notes.Length != actual.notes.Count)
                    throw new InvalidDataException("UTV part differs from the saved history.");
                history.parts.Add(actual,part.Id);
                byPart.Add(part.Id,actual);
                lengths.Add(part.Id,part.Length);
                var lookup = actual.notes.ToLookup(n => (Value.Of(n),n.duration));
                foreach (var n in part.Notes) {
                    var candidates = lookup[(n.Value,n.Length)].Where(note => n.Image == null ||
                        ids.notes.GetValueOrDefault(note) == n.Id || loadedTwinIds.TryGetValue(note,out var binding) && binding.Id == n.Id).ToArray();
                    if (candidates.Length != 1) throw new InvalidDataException("Ambiguous or missing UTV note identity.");
                    history.notes.Add(candidates[0],n.Id);
                    byNote.Add(n.Id,candidates[0]);
                    owners.Add(n.Id,part.Id);
                    values.Add(n.Id,n.Value);
                }
            }
            if (history.parts.Count != p.parts.OfType<UVoicePart>().Count() + archived.Count) throw new InvalidDataException("Incomplete part map.");
            var takeImages = BindTakes(doc, byPart);
            var presentNotes = byNote.Keys.ToHashSet();
            foreach (var entry in doc.Detached ?? Array.Empty<DetachedNote>()) {
                if (doc.Version < 7) throw new InvalidDataException("Unexpected detached note.");
                var part = byPart[entry.Part];
                var track = archived.ContainsKey(entry.Part) ? ids.trackIds.Single(t => t.Value == recordedOwners[entry.Part]).Key : p.tracks[part.trackNo];
                var note = ReadDetachedNote(entry.Yaml,p,track,part);
                history.notes.Add(note,entry.Id);
                byNote.Add(entry.Id,note);
                owners.Add(entry.Id,entry.Part);
                values.Add(entry.Id,Value.Of(note));
            }
            if (doc.Version < 30) {
                // An abandoned redo branch can still have IDs in a live recorder.
                // Validate only tracks that are actually part of this document.
                var sounds = ids.trackIds.Where(t => t.Key.Sound != null).Select(t => t.Value).ToHashSet();
                if (byNote.Values.Any(n => n.Performance != null) || p.tracks.Any(t => t.Sound != null) ||
                        sounds.Count > 0 && doc.Groups.SelectMany(g => g.Steps).Any(s => s.Track != null && sounds.Contains(s.Track.Id)))
                    throw new InvalidDataException("Track sounds and note performance require UTV history v30.");
            }
            void Verify(IEnumerable<Gesture> groups, bool forward) {
                var timing = ImportSettings.Read(p);
                var expressions = new Dictionary<string, UExpressionDescriptor>(p.expressions);
                Dictionary<Guid, IReadOnlyList<UExpressionDescriptor>>? trackExpressions = null;
                var presentAtStep = presentNotes.ToHashSet();
                var parameters = new Dictionary<ParameterTarget,string>();
                var slots = new Dictionary<(Guid,int),SlotIdentity?>();
                var ticks = byNote.ToDictionary(pair => pair.Key,pair => pair.Value.duration);
                var vibrato = byNote.ToDictionary(pair => pair.Key,pair => pair.Value.vibrato.length);
                var positions = byPart.ToDictionary(pair => pair.Key,pair => pair.Value.position);
                var state = new Dictionary<Guid,Value>(values);
                var duration = new Dictionary<Guid,int>(lengths);
                var waveState = ids.waveIds.ToDictionary(k => k.Value,k => WaveValue.Of(k.Key));
                var mixState = ids.trackIds.ToDictionary(k => k.Value,k => MixValue.Of(k.Key));
                var automation = ids.trackIds.ToDictionary(k => k.Value,k => k.Key.Automation);
                var sources = new Dictionary<Guid, TrackSourceState>();
                LabelState? labels = null;
                GraphVerifier? graphs = null;
                int projectKey = p.key;
                var chart = p.Harmony;
                var details = ProjectInfo.From(p);
                var versions = doc.Takes == null ? null :
                    byPart.ToDictionary(pair => pair.Key, pair => References(pair.Value.VocalTakes));
                string artwork = p.album?.coverJpeg ?? "";
                var sections = p.sections;
                USection.Validate(sections);
                var present = p.parts.OfType<UWavePart>().Where(ids.waveIds.ContainsKey).Select(w => ids.waveIds[w]).ToHashSet();
                var order = p.tracks.Select(t => ids.trackIds[t]).ToList();
                var master = p.Master;
                master.Validate();
                var bank = p.MixBuses;
                var routing = ids.trackIds.ToDictionary(k => k.Value, k => k.Key.Routing);
                foreach (var id in order) bank.Validate(routing[id]);
                var activeVoices = doc.Parts.ToDictionary(v => v.Id,v => order[v.Track]);
                foreach (var group in groups) {
                    if (group.Steps.Length == 0) throw new InvalidDataException("Empty history gesture.");
                    foreach (var s in forward ? group.Steps.AsEnumerable() : group.Steps.Reverse()) {
                        if (s.Master is { } output) {
                            if (doc.Version < 29 || s.Notes.Length != 0 ||
                                    s != new Step(Guid.Empty, 0, 0, s.Notes, Master: output))
                                throw new InvalidDataException("Unexpected master output operation.");
                            master = output.Verify(master, forward);
                            continue;
                        }
                        if (s.Definitions is { } definitions) {
                            if (doc.Version < 28 || s.Notes.Length != 0 ||
                                    s != new Step(Guid.Empty, 0, 0, s.Notes, Definitions: definitions))
                                throw new InvalidDataException("Unexpected expression definition operation.");
                            trackExpressions ??= ids.trackIds.ToDictionary(t => t.Value,
                                t => (IReadOnlyList<UExpressionDescriptor>)t.Key.TrackExpressions);
                            definitions.Verify(order, expressions, trackExpressions, forward);
                            continue;
                        }
                        if (s.Graph is { } graph) {
                            if (doc.Version < 27 || s.Notes.Length != 0 ||
                                    s != new Step(Guid.Empty, 0, 0, s.Notes, Graph: graph))
                                throw new InvalidDataException("Unexpected expression graph operation.");
                            graphs ??= new GraphVerifier(p, ids);
                            graphs.Verify(graph, order, forward);
                            continue;
                        }
                        if (s.Takes is { } takes) {
                            if (doc.Version < 24 || versions == null || s.Notes.Length != 0 ||
                                    s != new Step(Guid.Empty, 0, 0, s.Notes, Takes: takes))
                                throw new InvalidDataException("Unexpected vocal version operation.");
                            takes.Verify(versions, activeVoices, forward);
                            continue;
                        }
                        if (s.Info is { } info) {
                            if (doc.Version < 23 || s.Notes.Length != 0 ||
                                    s != new Step(Guid.Empty, 0, 0, s.Notes, Info: info))
                                throw new InvalidDataException("Unexpected project information operation.");
                            info.Verify(ref details, ref artwork, forward);
                            continue;
                        }
                        if (s.Harmony is { } harmony) {
                            if (doc.Version < 22 || s.Notes.Length != 0 ||
                                    s != new Step(Guid.Empty, 0, 0, s.Notes, Harmony: harmony))
                                throw new InvalidDataException("Unexpected chord operation.");
                            harmony.Verify(ref projectKey, ref chart, forward);
                            continue;
                        }
                        if (s.Label is { } label) {
                            if (doc.Version < 21 || s.Notes.Length != 0 ||
                                    s != new Step(Guid.Empty, 0, 0, s.Notes, Label: label))
                                throw new InvalidDataException("Unexpected label operation.");
                            labels ??= new LabelState(ids, byPart);
                            labels.Verify(label, forward, order, present, activeVoices);
                            continue;
                        }
                        if (s.Routing is { } route) {
                            if (doc.Version < 19 || s.Notes.Length != 0 ||
                                    s != new Step(Guid.Empty, 0, 0, s.Notes, Routing: route))
                                throw new InvalidDataException("Unexpected mix routing operation.");
                            route.Verify(order, ref bank, routing, forward);
                            continue;
                        }
                        if (s.Automation is { } trim) {
                            if (doc.Version < 18 || !order.Contains(trim.Id) || trim.Before == null || trim.After == null ||
                                s.Notes.Length != 0 || s != new Step(Guid.Empty, 0, 0, s.Notes, Automation: trim) ||
                                !automation[trim.Id].Same(forward ? trim.Before : trim.After))
                                throw new InvalidDataException("Channel automation history does not match the active lane.");
                            automation[trim.Id] = forward ? trim.After : trim.Before;
                            continue;
                        }
                        if (s.Sections is { } rangeEdit) {
                            if (doc.Version < 16 || s.Part != Guid.Empty || s.BeforeLength != 0 || s.AfterLength != 0 ||
                                    s.Notes.Length != 0 || s.Wave != null || s.Mix != null || s.Property != null ||
                                    s.Membership != null || s.Track != null || s.Insert != null || s.Voice != null ||
                                    s.Parameters != null || s.Import != null || s.Move != null || s.Source != null)
                                throw new InvalidDataException("Invalid UTV section rangeEdit.");
                            USection.Validate(rangeEdit.Before);
                            USection.Validate(rangeEdit.After);
                            if (!sections.SequenceEqual(forward ? rangeEdit.Before : rangeEdit.After))
                                throw new InvalidDataException("Section history does not match the project.");
                            sections = forward ? rangeEdit.After : rangeEdit.Before;
                            continue;
                        }
                        if (s.Source is { } source) {
                            if (doc.Version < (source.Kind == TrackSourceKind.Sound ? 30 : 14) || !order.Contains(source.Id) || s.Part != Guid.Empty ||
                                    s.BeforeLength != 0 || s.AfterLength != 0 || s.Notes.Length != 0 || s.Wave != null ||
                                    s.Mix != null || s.Property != null || s.Membership != null || s.Track != null ||
                                    s.Insert != null || s.Voice != null || s.Parameters != null || s.Import != null || s.Move != null)
                                throw new InvalidDataException("Invalid UTV track source step.");
                            var current = sources.TryGetValue(source.Id, out var prior) ? prior :
                                TrackSourceState.Read(ids.trackIds.Single(pair => pair.Value == source.Id).Key);
                            sources[source.Id] = source.Verify(current, forward);
                            continue;
                        }
                        if (s.Move is { } move) {
                            var from = forward ? move.Before : move.After;
                            var to = forward ? move.After : move.Before;
                            if (doc.Version < 12 || s.Import != null || s.Parameters != null || s.Notes.Length != 0 ||
                                    s.Insert != null || s.Voice != null || s.Wave != null || s.Mix != null ||
                                    s.Track != null || s.Membership != null ||
                                    (uint)from.Track >= (uint)order.Count || (uint)to.Track >= (uint)order.Count ||
                                    !activeVoices.TryGetValue(move.Part,out var owner) || owner != order[from.Track] ||
                                    positions[move.Part] != from.Tick)
                                throw new InvalidDataException("Invalid singing clip move.");
                            activeVoices[move.Part] = order[to.Track];
                            positions[move.Part] = to.Tick;
                            continue;
                        }
                        if (s.Import is { } import) {
                            if (doc.Version < 11 || s.Parameters != null || s.Notes.Length != 0 || s.Insert != null ||
                                    s.Voice != null || s.Wave != null || s.Mix != null || s.Track != null || s.Membership != null)
                                throw new InvalidDataException("Invalid UTV import step.");
                            import.Verify(ref timing, expressions, forward);
                            continue;
                        }
                        if (s.Parameters is { } edits) {
                            if (doc.Version < 9 || edits.Length == 0 || s.Notes.Length != 0 || s.Insert != null ||
                                    s.Voice != null || s.Wave != null || s.Mix != null || s.Track != null || s.Membership != null)
                                throw new InvalidDataException("Invalid UTV parameter step.");
                            foreach (var edit in edits) {
                                var target = edit.Target;
                                if (target.Kind == ParameterKind.Expressions) {
                                    if (doc.Version < 26 || s.Part != target.Owner)
                                        throw new InvalidDataException("Invalid UTV expression version or owner.");
                                    target.Validate(forward ? edit.Before : edit.After);
                                }
                                if (target.IsSetting) {
                                    if (doc.Version < (target.Kind == ParameterKind.Performance ? 30 : 25) || s.Part != target.Owner)
                                        throw new InvalidDataException("Invalid UTV note setting version or owner.");
                                    target.Validate(forward ? edit.Before : edit.After);
                                }
                                if (target.Kind == ParameterKind.Vocal) {
                                    if (doc.Version < 14 || s.Part != target.Owner)
                                        throw new InvalidDataException("Invalid UTVocal history target.");
                                    target.Validate(forward ? edit.Before : edit.After);
                                }
                                if (target.IsEffect ? !order.Contains(target.Owner) :
                                        !activeVoices.ContainsKey(target.Owner) || target.Note is Guid id &&
                                        (!presentAtStep.Contains(id) || owners[id] != target.Owner))
                                    throw new InvalidDataException("Inactive UTV parameter target.");
                                if (edit.Slot is { } slot) {
                                    if (doc.Version < 10 || !target.IsEffect || slot.Index < 0 ||
                                            slot.Before == null && slot.After == null ||
                                            (slot.Before?.Id != slot.After?.Id) != (slot.State != null) ||
                                            slot.Before is { } oldSlot && (oldSlot.Id == Guid.Empty || string.IsNullOrEmpty(oldSlot.Uid)) ||
                                            slot.After is { } newSlot && (newSlot.Id == Guid.Empty || string.IsNullOrEmpty(newSlot.Uid)) ||
                                            slot.Before?.Id == slot.After?.Id && slot.Before?.Uid != slot.After?.Uid)
                                        throw new InvalidDataException("Invalid UTV slot edit.");
                                    if (slot.Changes is { } changes && (doc.Version < 13 ||
                                            slot.Before != slot.After || edit.Before != edit.After || changes.Length == 0 ||
                                            changes.Any(c => c == null || !(c.Before is >= 0 and <= 1) ||
                                                !(c.After is >= 0 and <= 1) || c.Before == c.After) ||
                                            changes.Select(c => c.Id).Distinct().Count() != changes.Length))
                                        throw new InvalidDataException("Invalid VST parameter gesture.");
                                    var owner = ids.trackIds.Single(t => t.Value == target.Owner).Key;
                                    var key = (target.Owner,slot.Index);
                                    if (slot.Index >= owner.VstSlots.Count ||
                                            (slots.TryGetValue(key,out var last) ? last : SlotIdentity.Read(owner,slot.Index))
                                            != (forward ? slot.Before : slot.After))
                                        throw new InvalidDataException("UTV slot history differs from the project.");
                                    slots[key] = forward ? slot.After : slot.Before;
                                }
                                if (doc.Version >= 26 && target.Kind == ParameterKind.Vocal) {
                                    VerifyVocalInExpressions(parameters, edit, byNote[target.Note!.Value], forward);
                                    continue;
                                }
                                var current = parameters.TryGetValue(target,out var prior) ? prior :
                                    target.Read(byPart,byNote,ids.trackIds);
                                if (target.Kind == ParameterKind.Vibrato && target.Note is Guid noteId) {
                                    var stateAtStep = VibratoState.Read(current) with { Length = vibrato[noteId] };
                                    current = JsonSerializer.Serialize(stateAtStep);
                                    vibrato[noteId] = VibratoState.Read(forward ? edit.After : edit.Before).Length;
                                }
                                if (current != (forward ? edit.Before : edit.After))
                                    throw new InvalidDataException($"UTV {target.Kind} history differs from the project ({target.Key}).");
                                var next = forward ? edit.After : edit.Before;
                                target.Validate(next);
                                parameters[target] = next;
                            }
                            continue;
                        }
                        if (s.Voice is { } voice) {
                            if (doc.Version < 8 || !order.Contains(voice.Owner) || !byPart.ContainsKey(voice.Part))
                                throw new InvalidDataException("Invalid voice membership history.");
                            if (voice.Add == forward) {
                                if (!activeVoices.TryAdd(voice.Part,voice.Owner)) throw new InvalidDataException("Voice already present.");
                            } else {
                                if (!activeVoices.Remove(voice.Part,out var owner) || owner != voice.Owner) throw new InvalidDataException("Voice is absent or has another owner.");
                            }
                            continue;
                        }
                        if (s.Track is { } trackEdit) {
                            if (doc.Version < 4 || (doc.Version < 5 && (trackEdit.Neighbor != null || trackEdit.Swap)) || !mixState.ContainsKey(trackEdit.Id)) throw new InvalidDataException("Invalid track history.");
                            if (trackEdit.Voices != null && (doc.Version < 6 || trackEdit.Add || trackEdit.Swap))
                                throw new InvalidDataException("Invalid voice membership operation.");
                            if (!trackEdit.Swap) {
                                var voices = trackEdit.Voices ?? Array.Empty<Guid>();
                                if (forward == trackEdit.Add) {
                                    foreach (var id in voices) {
                                        if (!byPart.ContainsKey(id) || !activeVoices.TryAdd(id,trackEdit.Id))
                                            throw new InvalidDataException("Invalid restored voice identity.");
                                    }
                                } else {
                                    if (!activeVoices.Where(v => v.Value == trackEdit.Id).Select(v => v.Key).ToHashSet().SetEquals(voices))
                                        throw new InvalidDataException("Voice membership differs from arrangement.");
                                    foreach (var id in voices) activeVoices.Remove(id);
                                }
                            }
                            trackEdit.Verify(order,present,waveState,forward);
                            if (order.Contains(trackEdit.Id)) bank.Validate(routing[trackEdit.Id]);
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
                        if (!activeVoices.ContainsKey(s.Part) || duration[s.Part] != (forward ? s.BeforeLength : s.AfterLength)) throw new InvalidDataException("Invalid part history.");
                        duration[s.Part] = forward ? s.AfterLength : s.BeforeLength;
                        foreach (var n in s.Notes) {
                            if (owners[n.Id] != s.Part || state[n.Id] != (forward ? n.Before : n.After))
                                throw new InvalidDataException("Invalid note history.");
                            if (s.Insert.HasValue) {
                                bool add = s.Insert.Value == forward;
                                if (doc.Version < 7 || !(add ? presentAtStep.Add(n.Id) : presentAtStep.Remove(n.Id)))
                                    throw new InvalidDataException("Invalid note membership transition.");
                            } else if (!presentAtStep.Contains(n.Id)) {
                                throw new InvalidDataException("Edited note is absent.");
                            }
                            if (n.BeforeTicks.HasValue || n.AfterTicks.HasValue || s.Insert.HasValue) {
                                int? expected = forward ? n.BeforeTicks : n.AfterTicks;
                                int? next = forward ? n.AfterTicks : n.BeforeTicks;
                                if (doc.Version < 7 || ticks[n.Id] != expected || next is not > 0)
                                    throw new InvalidDataException("Invalid note duration transition.");
                                ticks[n.Id] = next.Value;
                            }
                            if (n.BeforeVibrato.HasValue || n.AfterVibrato.HasValue) {
                                var target = forward ? n.AfterVibrato : n.BeforeVibrato;
                                if (doc.Version < 12 || vibrato[n.Id] != (forward ? n.BeforeVibrato : n.AfterVibrato) ||
                                        target is not (>= 0 and <= 100))
                                    throw new InvalidDataException("Invalid vibrato length transition.");
                                vibrato[n.Id] = target.Value;
                            }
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
                    UCommand cmd = step.Master is { } output ? new SetMasterOutputCommand(p, output.Before, output.After) :
                        step.Definitions is { } definitions ? definitions.Restore(p, ids.trackIds) :
                        step.Graph is { } graph ? graph.Restore(p) :
                        step.Takes is { } takes ? takes.Restore(byPart, takeImages) :
                        step.Info is { } info ?
                        new SetProjectInfoCommand(p, info.Before, info.After, info.Cover) :
                        step.Harmony is { } harmony ?
                        new SetHarmonyCommand(p, harmony.BeforeKey, harmony.AfterKey, harmony.Before, harmony.After) :
                        step.Label is { } label ? label.Restore(p, ids, byPart) :
                        step.Routing is { } route ? route.Restore(p, ids.trackIds) :
                        step.Automation is { } trim ?
                        new SetTrackAutomationCommand(ids.trackIds.Single(t => t.Value == trim.Id).Key, trim.Before, trim.After) :
                        step.Sections is { } sections ? new SetSectionsCommand(p, sections.Before, sections.After) :
                        step.Import is { } import ? new ImportSettingsCommand(p,import) :
                        step.Source is { } source ? source.Restore(p, ids.trackIds.Single(t => t.Value == source.Id).Key) :
                        RestoreParameters(p,step,byPart,byNote,ids.trackIds) ?? history.RestoreVoiceMembership(p,step) ??
                        history.RestoreArrangement(p,step) ??
                        (step.Notes.Length == 0 && step.BeforeLength != step.AfterLength
                            ? new ResizeVoicePartCommand(p, byPart[step.Part], checked(step.AfterLength - step.BeforeLength), false)
                            : new Replay(byPart[step.Part], step.Notes.Select(n => byNote[n.Id]), step));
                    group.Commands.Add(cmd);
                }
                history.completed.Add(group,g);
                return group;
            }).ToArray();
            history.ImportedTiming = doc.Groups.SelectMany(g => g.Steps).Any(s => s.Import?.After != null);
            history.Cursor = doc.Cursor;
            return history;
        }
        sealed class Replay : NoteCommand, IRestoredNoteEdit {
            public UVoicePart AffectedPart => Part;
            public override bool RemovesNotes => step.Insert == false;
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
                        var ticks = forward ? step.Notes[i].AfterTicks : step.Notes[i].BeforeTicks;
                        if (ticks.HasValue) n.duration = ticks.Value;
                        var vibrato = forward ? step.Notes[i].AfterVibrato : step.Notes[i].BeforeVibrato;
                        if (vibrato.HasValue) n.vibrato.length = vibrato.Value;
                        if (step.Insert == null || step.Insert == forward) Part.notes.Add(n);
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
