using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using YamlDotNet.RepresentationModel;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        internal sealed record SavedVoice(Guid Clip, Guid Owner, PartBinding Binding, string Yaml);

        Dictionary<Guid,Guid> voiceClips = new();
        internal Guid VoiceClipId(Guid part) => Identity(voiceClips,part);

        // Resolve the owner at the saved cursor. A voice can have been created
        // on one track and later removed from a different one.
        static Dictionary<Guid,Guid> VoiceOwners(Gesture[] gestures, int cursor) {
            var owners = new Dictionary<Guid,Guid>();
            foreach (var step in gestures.Take(cursor).Reverse().SelectMany(g => g.Steps.Reverse())
                     .Concat(gestures.Skip(cursor).SelectMany(g => g.Steps))) {
                if (step.Voice is { } voice) owners.TryAdd(voice.Part,voice.Owner);
                if (step.Track is { Voices: { } voices } track)
                    foreach (var part in voices) owners.TryAdd(part,track.Id);
            }
            return owners;
        }

        // A missing engine can leave the parameter undefined. Its raw curve
        // must still be safe to sample as soon as the definition returns.
        internal static void ValidateCurves(UVoicePart part) {
            if (part.curves == null) throw new InvalidDataException("Missing UTV curves.");
            foreach (var curve in part.curves) {
                if (curve == null || string.IsNullOrWhiteSpace(curve.abbr) ||
                    curve.xs == null || curve.ys == null || curve.xs.Count != curve.ys.Count)
                    throw new InvalidDataException("Incomplete UTV curve.");
                for (int i = 1; i < curve.xs.Count; ++i) {
                    if (curve.xs[i - 1] > curve.xs[i])
                        throw new InvalidDataException("Unordered UTV curve positions.");
                }
            }
        }

        SavedVoice[]? ArchiveVoices(UProject project, Gesture[] gestures, int cursor) {
            var records = new List<SavedVoice>();
            var references = VoiceOwners(gestures,cursor).Select(pair => (Part:pair.Key,Owner:pair.Value));
            foreach (var reference in references) {
                var part = parts.Single(pair => pair.Value == reference.Part).Key;
                if (project.parts.Contains(part)) continue;
                var track = trackIds.Single(pair => pair.Value == reference.Owner).Key;
                ValidateCurves(part);
                part.BeforeSave(project,track);
                var binding = new PartBinding(reference.Part,-1,part.position,part.name,part.Duration,
                    part.notes.Select(n => new NoteBinding(NoteId(n),Value.Of(n),n.duration)).ToArray());
                var tree = VoiceTree(part);
                tree.Children["track_no"] = new YamlScalarNode("-1");
                records.Add(new SavedVoice(VoiceClipId(reference.Part),reference.Owner,binding,UstxYaml.SerializeTree(tree)));
            }
            return records.Count == 0 ? null : records.ToArray();
        }

        internal sealed record DetachedNote(Guid Part, Guid Id, string Yaml);

        DetachedNote[]? ArchiveNotes(Step[] recorded) {
            var references = recorded.Where(s => s.Insert.HasValue)
                .SelectMany(s => s.Notes.Select(n => (s.Part,n.Id))).Distinct().ToArray();
            if (references.Length == 0) return null;
            var byPart = parts.ToDictionary(pair => pair.Value,pair => pair.Key);
            var byNote = notes.ToDictionary(pair => pair.Value,pair => pair.Key);
            return references.Where(r => !byPart[r.Part].notes.Contains(byNote[r.Id]))
                .Select(r => new DetachedNote(r.Part,r.Id,UstxYaml.SerializeTree(NoteTree(byNote[r.Id])))).ToArray();
        }

        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UNote,NoteBinding> loadedTwinIds = new();

        static string TwinImage(UProject project,UVoicePart part,UNote note) {
            note.BeforeSave(project,project.tracks[part.trackNo],part);
            return UstxYaml.SerializeTree(NoteTree(note));
        }

        // Equally timed, equally pitched notes may reorder in SortedSet after deserialization.
        // Rehydrate each ambiguous cohort from its ID-keyed images before desktop validation.
        internal static void RestoreTwinNotes(UProject project,Document? doc,YamlMappingNode? root) {
            if (doc == null || doc.Version < 7) return;
            foreach (var binding in doc.Parts.Where(p => p.Notes.Any(n => n.Image != null))) {
                var part = project.voiceParts.Single(p => p.trackNo == binding.Track && p.position == binding.Tick && p.name == binding.Name);
                var partNodes = root?["voice_parts"] as YamlSequenceNode ?? throw new InvalidDataException("Missing desktop voice parts.");
                var rawNotes = (YamlSequenceNode)((YamlMappingNode)partNodes[project.voiceParts.IndexOf(part)])["notes"];
                var desktopNotes = rawNotes.Cast<YamlMappingNode>().ToLookup(node => {
                    var note = Yaml.DefaultDeserializer.Deserialize<UNote>(UstxYaml.SerializeTree(node));
                    return (Value.Of(note),note.duration);
                });
                var originalNotes = part.notes.ToLookup(n => (Value.Of(n),n.duration));
                var restoredTicks = binding.Notes.Where(n => n.Image != null).Select(n => n.Value.Tick).ToHashSet();
                foreach (var note in part.notes.Where(n => !restoredTicks.Contains(n.position))) {
                    var raw = desktopNotes[(Value.Of(note),note.duration)].Single();
                    note.Unknown = null;
                    UstxYaml.CaptureUnknown(raw,note);
                }
                foreach (var group in binding.Notes.Where(n => n.Image != null).GroupBy(n => (n.Value,n.Length))) {
                    var old = originalNotes[group.Key];
                    var images = desktopNotes[group.Key].ToList();
                    var rebound = new List<UNote>();
                    foreach (var n in group) {
                        var node = UstxYaml.ParseTree(n.Image!);
                        int match = images.FindIndex(image => image.Equals(node));
                        if (match < 0) throw new InvalidDataException("Saved note images differ from the desktop project.");
                        images.RemoveAt(match);
                        var note = Yaml.DefaultDeserializer.Deserialize<UNote>(n.Image!);
                        UstxYaml.CaptureUnknown(node,note);
                        loadedTwinIds.Add(note,n);
                        rebound.Add(note);
                    }
                    if (images.Count != 0) throw new InvalidDataException("Incomplete note image set.");
                    foreach (var note in old) part.notes.Remove(note);
                    foreach (var note in rebound) part.notes.Add(note);
                }
            }
        }

        internal static YamlMappingNode NoteTree(UNote note) {
            var node = UstxYaml.ParseTree(Yaml.DefaultSerializer.Serialize(note));
            UstxYaml.MergeInto(node,note);
            return node;
        }

        internal static UNote ReadDetachedNote(string yaml,UProject project,UTrack track,UVoicePart part) {
            var node = UstxYaml.ParseTree(yaml);
            var note = Yaml.DefaultDeserializer.Deserialize<UNote>(yaml);
            UstxYaml.CaptureUnknown(node,note);
            note.AfterLoad(project,track,part);
            if (!node.Equals(NoteTree(note))) throw new InvalidDataException("Cannot restore detached note losslessly.");
            return note;
        }

        static UVoicePart ReadVoice(UProject project,UTrack track,SavedVoice record) {
            var root = UstxYaml.ParseTree(record.Yaml);
            var part = Yaml.DefaultDeserializer.Deserialize<UVoicePart>(record.Yaml);
            if (part.trackNo != -1 || part.position != record.Binding.Tick || part.name != record.Binding.Name ||
                part.Duration != record.Binding.Length) throw new InvalidDataException("Archived voice identity mismatch.");
            UstxYaml.CaptureUnknown(root,part);
            var saved = NoteTrees(root);
            foreach (var note in part.notes) UstxYaml.CaptureUnknown(saved[(Value.Of(note),note.duration)],note);
            ValidateCurves(part);
            part.BindVoice(project, track, exactLength: true);
            // The desktop loader can normalise expression lists. Reject any change to archived edit data.
            var restored = VoiceTree(part);
            var restoredNotes = NoteTrees(restored);
            if (saved.Count != restoredNotes.Count || saved.Any(n => !restoredNotes.TryGetValue(n.Key,out var node) || !node.Equals(n.Value)))
                throw new InvalidDataException("Archived note data cannot be restored losslessly.");
            root.Children.Remove("notes");
            restored.Children.Remove("notes");
            if (!root.Equals(restored)) throw new InvalidDataException("Archived voice data cannot be restored losslessly.");
            return part;
        }

        static YamlMappingNode VoiceTree(UVoicePart part) {
            var root = UstxYaml.ParseTree(Yaml.DefaultSerializer.Serialize(part));
            UstxYaml.MergeInto(root,part);
            var nodes = NoteTrees(root);
            foreach (var note in part.notes) UstxYaml.MergeInto(nodes[(Value.Of(note),note.duration)],note);
            return root;
        }

        static Dictionary<(Value,int),YamlMappingNode> NoteTrees(YamlMappingNode root) {
            var notes = new Dictionary<(Value,int),YamlMappingNode>();
            if (!root.Children.TryGetValue("notes",out var sequence)) return notes;
            foreach (YamlMappingNode node in (YamlSequenceNode)sequence) {
                var note = Yaml.DefaultDeserializer.Deserialize<UNote>(UstxYaml.SerializeTree(node));
                if (!notes.TryAdd((Value.Of(note),note.duration),node))
                    throw new InvalidDataException("Ambiguous archived note identity.");
            }
            return notes;
        }
    }
}
