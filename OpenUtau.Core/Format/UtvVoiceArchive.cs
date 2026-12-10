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

        SavedVoice[]? ArchiveVoices(UProject project, Step[] steps) {
            var records = new List<SavedVoice>();
            var references = steps.Where(s => s.Track?.Voices != null)
                .SelectMany(s => s.Track!.Voices!.Select(id => (Part:id, Owner:s.Track.Id))).Distinct();
            foreach (var reference in references) {
                var part = parts.Single(pair => pair.Value == reference.Part).Key;
                if (project.parts.Contains(part)) continue;
                var track = trackIds.Single(pair => pair.Value == reference.Owner).Key;
                part.BeforeSave(project,track);
                var binding = new PartBinding(reference.Part,-1,part.position,part.name,part.Duration,
                    part.notes.Select(n => new NoteBinding(NoteId(n),Value.Of(n),n.duration)).ToArray());
                records.Add(new SavedVoice(VoiceClipId(reference.Part),reference.Owner,binding,UstxYaml.SerializeTree(VoiceTree(part))));
            }
            return records.Count == 0 ? null : records.ToArray();
        }

        static UVoicePart ReadVoice(UProject project,UTrack track,SavedVoice record) {
            var root = UstxYaml.ParseTree(record.Yaml);
            var part = Yaml.DefaultDeserializer.Deserialize<UVoicePart>(record.Yaml);
            if (part.trackNo != -1 || part.position != record.Binding.Tick || part.name != record.Binding.Name ||
                part.Duration != record.Binding.Length) throw new InvalidDataException("Archived voice identity mismatch.");
            UstxYaml.CaptureUnknown(root,part);
            var saved = NoteTrees(root);
            foreach (var note in part.notes) UstxYaml.CaptureUnknown(saved[(Value.Of(note),note.duration)],note);
            part.AfterLoad(project,track);
            // The desktop loader can normalise expression lists. Reject any change to archived edit data.
            var restored = VoiceTree(part);
            var restoredNotes = NoteTrees(restored);
            if (saved.Count != restoredNotes.Count || saved.Any(n => !restoredNotes.TryGetValue(n.Key,out var node) || !node.Equals(n.Value)))
                throw new InvalidDataException("Archived note data cannot be restored losslessly. Save as USTXP.");
            root.Children.Remove("notes");
            restored.Children.Remove("notes");
            if (!root.Equals(restored)) throw new InvalidDataException("Archived voice data cannot be restored losslessly. Save as USTXP.");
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
                    throw new InvalidDataException("Ambiguous archived note identity. Save as USTXP.");
            }
            return notes;
        }
    }
}
