using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    public static partial class UtvProject {
        // Independent of the public manifest schema, musical history and crash log.
        // Older desktop snapshots used a Plus file header inside their YAML instead.
        const int PayloadVersion = 1;
        // This is the serialized model revision for payload 1, independent of
        // future upgrades to the exchange importer.
        static readonly Version PayloadModelVersion = new(0, 10);

        /// <summary>Return a non-destructive sibling suggestion only when saving over the
        /// older desktop snapshot that was opened. The actual save still uses create-only.</summary>
        public static string? SuggestUpgradeCopy(UProject project, string target) {
            string? source = UtvHistory.For(project)?.PreviousFormatSource;
            if (source == null || !string.Equals(Path.GetFullPath(target), source, StringComparison.OrdinalIgnoreCase))
                return null;
            var folder = Path.GetDirectoryName(source)!;
            string title = Path.GetFileNameWithoutExtension(source);
            // Leave room for a suffix on volumes limited to 255 UTF-16 units per component.
            if (title.Length > 232) title = title[..(char.IsHighSurrogate(title[231]) ? 231 : 232)];
            for (int n = 1; ; ++n) {
                var suffix = n == 1 ? "-NEXT" : "-NEXT (" + n + ")";
                string next = Path.Combine(folder, title + suffix + Extension);
                if (!File.Exists(next) && !Directory.Exists(next) && !HasSidecar(next)) return next;
            }
        }

        static void WritePayload(JsonObject ext, UProject project, Dictionary<UWavePart,string> embedded, bool recovery) {
            foreach (var part in project.parts.OfType<UVoicePart>()) UtvHistory.ValidateCurves(part);
            var oldPaths = project.parts.OfType<UWavePart>().ToDictionary(w => w,w => w.relativePath);
            var missingSingerColors = project.tracks.Where(track => track.Singer?.Found != true)
                .ToDictionary(track => track,track => track.VoiceColorNames);
            var oldBase = project.ustxVersion;
            bool oldBounds = project.exactVoiceLengths;
            try {
                project.ustxVersion = PayloadModelVersion;
                project.exactVoiceLengths = false;
                project.BeforeSave(recovery ? TimeSpan.FromMilliseconds(100) : null);
                foreach (var pair in missingSingerColors) {
                    pair.Key.VoiceColorNames = pair.Value;
                    pair.Key.singer ??= pair.Key.Singer?.Name;
                }
                foreach (var wave in oldPaths.Keys) wave.relativePath = embedded[wave];
                ext["payload_version"] = PayloadVersion;
                ext["yaml"] = ProjectYaml.Encode(project);
            } finally {
                project.ustxVersion = oldBase;
                project.exactVoiceLengths = oldBounds;
                project.AfterSave();
                foreach (var entry in oldPaths) entry.Key.relativePath = entry.Value;
            }
        }

        static UProject ReadPayload(JsonObject ext, string filePath, HashSet<string> media, UtvHistory.Document? history) {
            bool legacy = !ext.TryGetPropertyValue("payload_version", out var version);
            if (!legacy && (version is not JsonValue number || !number.TryGetValue<int>(out int current)
                    || current != PayloadVersion))
                throw new InvalidDataException("Unsupported UTV desktop payload version.");
            var text = (string?)ext["yaml"] ?? throw new InvalidDataException("Missing desktop data.");
            // Legacy headers and colliding note identities require the original YAML nodes.
            bool twins = history is { Version: >= 7 } && history.Parts.Any(p => p.Notes.Any(n => n.Image != null));
            var (project, tree) = ProjectYaml.DecodeDesktop(text, filePath, requireTree: legacy || twins);
            if (project.ustxVersion != PayloadModelVersion)
                throw new InvalidDataException("Invalid UTV desktop model.");
            YamlDotNet.RepresentationModel.YamlNode? header = null;
            bool archived = tree != null && tree.Children.TryGetValue("ustxp_version", out header);
            if (archived != legacy || archived && header is not YamlDotNet.RepresentationModel.YamlScalarNode { Value: "1.0" })
                throw new InvalidDataException("Invalid UTV desktop payload header.");

            if (project.waveParts != null) {
                foreach (var wave in project.waveParts) {
                    if (wave.IsLiveInstrument && string.IsNullOrEmpty(wave.relativePath)) continue;
                    if (wave.IsLiveInstrument) throw new InvalidDataException("Unexpected media path for a live instrument.");
                    var relative = wave.relativePath?.Replace('\\','/');
                    string hash = relative?.StartsWith("media/",StringComparison.Ordinal) == true ? relative.Substring(6) : "";
                    if (hash.Length != 64 || hash.Any(c => !Uri.IsHexDigit(c)) || !media.Contains(hash))
                        throw new InvalidDataException("Invalid embedded audio reference.");
                    var path = Path.Combine(Path.GetDirectoryName(filePath)!,relative!);
                    if (File.Exists(path)) {
                        using var stream = File.OpenRead(path);
                        if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(hash,StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Embedded audio checksum mismatch.");
                    }
                }
            }

            if (project.voiceParts != null) foreach (var part in project.voiceParts) UtvHistory.ValidateCurves(part);
            Ustx.AddDefaultExpressions(project);
            project.FilePath = filePath;
            project.Saved = true;
            UtvHistory.RestoreTwinNotes(project, history, tree);
            // A short cut may exist only in the redo branch. Keep its exact bounds too.
            project.exactVoiceLengths = true;
            project.PreserveMissingRendererSettings = true;
            project.PreserveUnboundExpressions = true;
            var waveNames = project.waveParts?.Select(w => (w, w.name)).ToArray();
            project.AfterLoad();
            if (waveNames != null) foreach (var (wave, name) in waveNames) wave.name = name;
            project.ValidateFull();
            return project;
        }
    }
}
