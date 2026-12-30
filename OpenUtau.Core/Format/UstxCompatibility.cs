using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Vst;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;
using YamlDotNet.RepresentationModel;

namespace OpenUtau.Core.Format {
    /// <summary>USTX exchange and one-way import of archived Plus projects.</summary>
    public static class UstxCompatibility {
        public const string LegacyExtension = ".ustx";

        public static bool IsUstxpFile(string? path) =>
            string.Equals(Path.GetExtension(path), ".ustxp", StringComparison.OrdinalIgnoreCase);

        internal static bool IsUstxFile(string path) =>
            path.EndsWith(LegacyExtension, StringComparison.OrdinalIgnoreCase);

        internal static void RejectArchive(string path) {
            if (IsUstxpFile(path))
                throw new MessageCustomizableException("Migrate this legacy file to UTV first.",
                    "<translate:utv.migrate.required>", new FileFormatException(path), false);
        }

        internal static UProject Load(string filePath) {
            RejectArchive(filePath);
            return Deserialize(File.ReadAllText(filePath, Encoding.UTF8), filePath, false, out _);
        }

        internal static UProject ReadForMigration(string text, string path, out YamlMappingNode tree) {
            var project = Deserialize(text, path, true, out var parsed);
            tree = parsed ?? throw new InvalidDataException("Cannot read legacy project metadata.");
            return project;
        }

        static UProject Deserialize(string text, string filePath, bool readOnlyMigration, out YamlMappingNode? tree) {
            var decoded = ProjectYaml.Decode(text, filePath);
            tree = decoded.Tree;
            var project = decoded.Project;
            // Only a native UTV document can assign a plug-in. Exchange files supply notes.
            foreach (var track in project.tracks) track.Sound = null;
            if (project.voiceParts != null) foreach (var part in project.voiceParts)
                foreach (var note in part.notes) note.Performance = null;
            Ustx.AddDefaultExpressions(project);
            project.FilePath = filePath;
            project.Saved = true;
            // The archived header belongs to the migration report only. A renamed
            // exchange file cannot opt into the old desktop duration semantics.
            project.exactVoiceLengths &= readOnlyMigration && tree?.Children.ContainsKey("ustxp_version") == true;
            project.PreserveUnboundExpressions = readOnlyMigration;
            project.AfterLoad();
            project.ValidateFull();

            // 版本墙（W27）：比我们新 ⇒ warning + 备份 + 尽力读
            if (project.ustxVersion > Ustx.kUstxVersion) {
                Log.Warning(
                    $"Project file {filePath} is newer than this software " +
                    $"(file ustx_version={project.ustxVersion}, ours={Ustx.kUstxVersion}). " +
                    "Attempting best-effort load; unmodeled fields are preserved by unknown-key passthrough. " +
                    "Backup kept at .bak");
                if (!readOnlyMigration) BackupOnce(filePath);
            }

            // 迁移阶梯（一张可查的表，见 UstxMigrations）
            UstxMigrations.Run(project);

            // Upgrade USTX base version to latest
            project.ustxVersion = Ustx.kUstxVersion;

            return project;
        }

        /// <summary>
        /// 版本比我们新时留一份原始文件（**不覆盖已存在的备份**：第一次打开时的那份最原始，最值得留）。
        /// </summary>
        internal static string BackupOnce(string filePath) {
            string backup = filePath + ".bak";
            try {
                if (!File.Exists(backup)) {
                    File.Copy(filePath, backup, overwrite: false);
                    Log.Information($"Backup written: {backup}");
                }
            } catch (Exception ex) {
                Log.Warning(ex, $"Failed to write backup for {filePath}");
            }
            return backup;
        }

        /// <summary>
        /// Export an OpenUtau copy. This is not a save point, and must not capture
        /// plug-in state, rewrite live part paths or change the active document.
        /// </summary>
        public static void ExportCleanUstx(string filePath, UProject project) =>
            ExportCleanUstxAsync(filePath, project).GetAwaiter().GetResult();

        public static async Task ExportCleanUstxAsync(string filePath, UProject project, Func<bool>? isCurrent = null,
                IProgress<(int Index, int Count)>? progress = null, CancellationToken token = default) {
            token.ThrowIfCancellationRequested();
            filePath = Path.GetFullPath(Path.ChangeExtension(filePath, LegacyExtension));
            CheckCopyDestination(filePath, project);
            var clips = project.parts.OfType<UWavePart>().Where(p => p.IsLiveInstrument).ToArray();
            var edits = project.parts.OfType<UWavePart>().Where(p => p.audio != null).ToArray();
            if (clips.Length == 0 && edits.Length == 0) {
                WriteCleanCopy(filePath, project, null);
                return;
            }
            string folder = Path.ChangeExtension(filePath, edits.Length == 0 ? ".instruments" : ".audio");
            bool existed = Directory.Exists(folder);
            try {
                using var delivery = new AudioClipDelivery();
                var paths = new Dictionary<UWavePart, string>();
                int count = clips.Length + edits.Length;
                using var batch = clips.Length == 0 ? null : await InstrumentBatch.ForCopyAsync(project, clips, folder,
                    edits.Length == 0 ? progress : new CopyProgress(progress, count), token).ConfigureAwait(isCurrent != null);
                if (batch != null) foreach (var item in batch.Items) paths.Add(item.Previous!, item.Wave);
                foreach (var wave in edits) {
                    token.ThrowIfCancellationRequested();
                    if (isCurrent?.Invoke() == false) throw new MessageCustomizableException("The project changed during delivery.",
                        "<translate:instrument.changed>", new InvalidOperationException(), false);
                    progress?.Report((paths.Count + 1, count));
                    string output = await Task.Run(() => delivery.Write(project, wave, folder, token), token)
                        .ConfigureAwait(isCurrent != null);
                    paths.Add(wave, output);
                }
                token.ThrowIfCancellationRequested();
                if (isCurrent?.Invoke() == false) {
                    throw new MessageCustomizableException("The project changed during delivery.",
                        "<translate:instrument.changed>", new InvalidOperationException(), false);
                }
                WriteCleanCopy(filePath, project, paths);
                delivery.Accept();
                batch?.Accept();
            } finally {
                if (!existed && Directory.Exists(folder)) {
                    try {
                        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                    } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                        Log.Warning(e, "Could not remove empty USTX instrument directory");
                    }
                }
            }
        }

        sealed class CopyProgress(IProgress<(int Index, int Count)>? target, int total) : IProgress<(int Index, int Count)> {
            public void Report((int Index, int Count) step) => target?.Report((step.Index, total));
        }

        static void WriteCleanCopy(string filePath, UProject project, Dictionary<UWavePart, string>? rendered) {
            var directory = Path.GetDirectoryName(filePath)!;
            // Project only the serializable USTX fields. Voice data is read-only here:
            // do not run BeforeSave on the source (it also sorts live note expressions).
            var clean = new UProject {
                name = project.name, comment = project.comment,
                outputDir = project.outputDir, cacheDir = project.cacheDir,
                ustxVersion = Ustx.kUstxVersion, key = project.key,
                expressions = project.expressions, expSelectors = project.expSelectors,
                expPrimary = project.expPrimary, expSecondary = project.expSecondary,
                expressionGraphs = project.expressionGraphs,
                defaultExpressionGraphs = project.defaultExpressionGraphs,
                timeSignatures = project.timeSignatures, tempos = project.tempos,
                tracks = project.tracks.Select(CleanTrack).ToList(),
                voiceParts = project.parts.OfType<UVoicePart>()
                    .OrderBy(p => p.trackNo).ThenBy(p => p.position).Select(CleanScore).ToList(),
                waveParts = project.parts.OfType<UWavePart>()
                    .OrderBy(p => p.trackNo).ThenBy(p => p.position)
                    .Select(wave => CleanWave(project, wave, directory, rendered)).ToList(),
            };
            AtomicFile.WriteAllText(filePath, Yaml.DefaultSerializer.Serialize(clean));
            Log.Information("Exported clean .ustx copy: {Path}", filePath);
        }

        static void CheckCopyDestination(string filePath, UProject project) {
            if (!string.IsNullOrWhiteSpace(project.FilePath) &&
                string.Equals(Path.GetFullPath(filePath), Path.GetFullPath(project.FilePath), StringComparison.OrdinalIgnoreCase)) {
                throw new MessageCustomizableException("Choose a different file for the copy.",
                    "<translate:ustx.exportclean.source>", new IOException(filePath), false);
            }
        }

        static UVoicePart CleanScore(UVoicePart score) {
            if (score.notes.All(n => n.Performance == null)) return score;
            var copy = (UVoicePart)score.Clone();
            foreach (var note in copy.notes) note.Performance = null;
            return copy;
        }

        static UTrack CleanTrack(UTrack source) {
            var track = new UTrack {
                TrackName = source.TrackName, TrackColor = source.TrackColor,
                Mute = source.Mute, Solo = source.Solo, Volume = source.Volume, Pan = source.Pan,
                TrackExpressions = source.TrackExpressions,
                ExpressionGraph = source.ExpressionGraph,
                VstSlots = null!, // Serialization-only. Even an empty list emits a non-USTX key.
            };
            // USTX has no sound role. Preserve notation without making an inactive
            // voice or its renderer sing the instrument's chords in another editor.
            if (source.UsesSinger) {
                track.Singer = source.Singer;
                track.Phonemizer = source.Phonemizer;
                track.RendererSettings = source.RendererSettings;
                track.VoiceColorExp = source.VoiceColorExp;
            }
            track.BeforeSave();
            return track;
        }

        static UWavePart CleanWave(UProject project, UWavePart wave, string directory,
                Dictionary<UWavePart, string>? rendered) {
            // Clone() loads samples and duplicates instrument state. A clean copy needs
            // only the existing audio reference and trim/fade metadata.
            if (wave.audio is { } edit) {
                return new UWavePart {
                    name = wave.name, comment = wave.comment, trackNo = wave.trackNo, position = wave.position,
                    relativePath = Path.GetRelativePath(directory, rendered![wave]), fileDurationMs = UAudioEdit.Ms(edit.Frames),
                };
            }
            string path = wave.IsLiveInstrument && rendered != null ? rendered[wave] :
                string.IsNullOrWhiteSpace(wave.FilePath) ? wave.relativePath : wave.FilePath;
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException($"No audio path for {wave.name}.");
            if (!Path.IsPathFullyQualified(path) && !string.IsNullOrWhiteSpace(project.FilePath)) {
                path = Path.GetFullPath(path, Path.GetDirectoryName(Path.GetFullPath(project.FilePath))!);
            }
            return new UWavePart {
                name = wave.name, comment = wave.comment, trackNo = wave.trackNo, position = wave.position,
                relativePath = Path.GetRelativePath(directory, path), fileDurationMs = wave.fileDurationMs,
                skip = wave.skip, trim = wave.trim, fadein = wave.fadein, fadeout = wave.fadeout,
            };
        }

    }
}
