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
    /// <summary>
    /// OpenUTAU Plus native project format (.ustxp).
    /// Extension of the USTX format with additional Plus-specific data:
    /// - Per-track VST plugin chains
    /// - Mixer state
    /// - Plus-only expressions and settings
    ///
    /// Saving: always writes .ustxp (Plus default).
    /// Loading: reads both .ustx (legacy) and .ustxp (native).
    /// </summary>
    public static class Ustxp {
        public static readonly Version kUstxpVersion = new Version(1, 0);

        public const string Extension = ".ustxp";
        public const string LegacyExtension = ".ustx";

        public static bool IsUstxpFile(string path) {
            return path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsUstxFile(string path) {
            return path.EndsWith(LegacyExtension, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsSupportedFile(string path) {
            return IsUstxpFile(path) || IsUstxFile(path);
        }

        /// <summary>
        /// Save project in .ustxp (Plus native) format.
        /// </summary>
        public static bool Save(string filePath, UProject project) => Save(filePath, project, false);

        /// <summary>A template is a separate document, never a save of the active project.</summary>
        public static bool SaveTemplate(string filePath, UProject project) {
            CheckCopyDestination(Path.ChangeExtension(filePath, Extension), project);
            return Save(filePath, project.CloneAsTemplate(), true);
        }

        private static bool Save(string filePath, UProject project, bool isTemplate) {
            string previousPath = project.FilePath;
            try {
                // Ensure .ustxp extension
                if (!filePath.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) {
                    filePath = Path.ChangeExtension(filePath, Extension);
                }
                project.ustxVersion = Ustx.kUstxVersion; // Base USTX version for compatibility
                project.ustxpVersion = kUstxpVersion;    // Plus version for Plus-specific tracking
                project.FilePath = filePath;
                project.BeforeSave();
                AtomicFile.WriteAllText(filePath, SerializeForSave(project));
                project.Saved = true;
            } catch (Exception ex) {
                project.FilePath = previousPath;
                var e = new MessageCustomizableException(
                    $"Failed to save ustxp: {filePath}",
                    $"<translate:errors.failed.save>: {filePath}", ex);
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                return false;
            } finally {
                project.AfterSave();
            }
            if (isTemplate) return true;
            // A preferences failure does not undo a successfully persisted project.
            try {
                Preferences.Default.RecoveryPath = string.Empty;
                Preferences.Save();
                DocManager.Inst.Recovered = false;
            } catch (Exception ex) {
                Log.Warning(ex, "Project saved, but recovery preferences could not be updated");
            }
            return true;
        }

        /// <summary>
        /// Auto-save for crash recovery. Uses .ustxp extension.
        /// </summary>
        public static void AutoSave(string filePath, UProject project) => TryAutoSave(filePath, project);

        /// <summary>Return success only when both the recovery file and its locator
        /// are durable, so a failed automatic save remains eligible for retry.</summary>
        public static bool TryAutoSave(string filePath, UProject project) {
            string previousRecoveryPath = Preferences.Default.RecoveryPath;
            try {
                // Always save as .ustxp for recovery
                if (!filePath.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) &&
                    !filePath.EndsWith(LegacyExtension, StringComparison.OrdinalIgnoreCase)) {
                    filePath = Path.ChangeExtension(filePath, Extension);
                }
                project.ustxVersion = Ustx.kUstxVersion;
                project.ustxpVersion = kUstxpVersion;
                // Autosave must still persist note edits if a plugin GUI is busy or hung.
                // A timed-out capture keeps the last stored plugin state, never an empty state.
                project.BeforeSave(TimeSpan.FromMilliseconds(100));
                AtomicFile.WriteAllText(filePath, SerializeForSave(project));
                Preferences.Default.RecoveryPath = filePath;
                if (!Preferences.TrySave()) {
                    Preferences.Default.RecoveryPath = previousRecoveryPath;
                    return false;
                }
                return true;
            } catch (Exception ex) {
                Log.Error(ex, $"Failed to autosave: {filePath}");
                Preferences.Default.RecoveryPath = previousRecoveryPath;
                return false;
            } finally {
                project.AfterSave();
            }
        }

        /// <summary>
        /// Load a project from either .ustxp or .ustx format.
        ///
        /// W27（task-37）两处止血：
        /// - **未知键透传**：文件里我们没建模的键（上游新增字段）收进模型的 <see cref="UnknownYaml"/>，
        ///   保存时写回（见 <see cref="UstxYaml"/>）。不改成"遇未知键就抛"。
        /// - **版本墙放宽**：`ustx_version` 比我们新时不再直接抛，改为 warning + 自动 `.bak` + 尽力读；
        ///   只有**解析失败**才抛（并给出可操作提示），因为"能读一部分"远好于"完全打不开"。
        /// </summary>
        public static UProject Load(string filePath) {
            return Deserialize(File.ReadAllText(filePath, Encoding.UTF8), filePath, false);
        }

        internal static UProject ReadForMigration(string text,string path) => Deserialize(text,path,false,readOnlyMigration:true);

        internal static UProject DeserializeDesktopCopy(string text,string path, System.Collections.Generic.HashSet<string> media, UtvHistory.Document? history = null) => Deserialize(text, path, true, media,history:history);

        static UProject Deserialize(string text, string filePath, bool desktopCopy, System.Collections.Generic.HashSet<string>? media = null, bool readOnlyMigration = false,UtvHistory.Document? history = null) {
            UProject project;
            YamlMappingNode? tree = null;
            try {
                project = Yaml.DefaultDeserializer.Deserialize<UProject>(text)
                    ?? throw new FileFormatException("Empty project file.");
            } catch (Exception ex) {
                throw new MessageCustomizableException(
                    $"Failed to parse project file: {filePath}",
                    $"<translate:errors.failed.openproject>:\n{filePath}",
                    new FileFormatException("Failed to parse project file.", ex));
            }

            // 未知键：解析一次树，把没建模的键挂到对象上（失败不影响加载）
            try {
                tree = UstxYaml.ParseTree(text);
                UstxYaml.CaptureAll(tree, project, message => Log.Warning($"Unknown key passthrough skipped: {message}"));
            } catch (Exception ex) {
                Log.Warning(ex, "Failed to capture unknown keys; the file will still load.");
            }

            if (desktopCopy && (project.ustxVersion != Ustx.kUstxVersion ||
                project.ustxpVersion != kUstxpVersion)) {
                throw new InvalidDataException("Unsupported desktop copy payload.");
            }

            if (desktopCopy && project.waveParts != null) {
                foreach (var wave in project.waveParts) {
                    if (wave.IsLiveInstrument && string.IsNullOrEmpty(wave.relativePath)) continue;
                    if (wave.IsLiveInstrument) throw new InvalidDataException("Unexpected media path for a live instrument.");
                    var relative = wave.relativePath?.Replace('\\','/');
                    string hash = relative?.StartsWith("media/",StringComparison.Ordinal) == true ? relative.Substring(6) : "";
                    if (hash.Length != 64 || hash.Any(c => !Uri.IsHexDigit(c)) || media?.Contains(hash) != true)
                        throw new InvalidDataException("Invalid embedded audio reference.");
                    var path = Path.Combine(Path.GetDirectoryName(filePath)!,relative!);
                    if (File.Exists(path)) {
                        using var stream = File.OpenRead(path);
                        if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).Equals(hash,StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Embedded audio checksum mismatch.");
                    }
                }
            }

            // Register default expressions
            Ustx.AddDefaultExpressions(project);

            project.FilePath = filePath;
            project.Saved = true;
            if (desktopCopy) UtvHistory.RestoreTwinNotes(project,history,tree);
            // The UTV archive can contain exact cuts in redo even when the
            // current timeline has no short clips. USTXP needs an explicit flag.
            project.exactVoiceLengths = desktopCopy || (project.ustxpVersion != null && project.exactVoiceLengths);
            project.PreserveMissingRendererSettings = desktopCopy;
            var waveNames = desktopCopy ? project.waveParts?.Select(w => (w,w.name)).ToArray() : null;
            project.AfterLoad();
            if (waveNames != null) foreach (var (wave,name) in waveNames) wave.name = name;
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
            UstxMigrations.Run(project, UstxMigrations.Kind.Ustx);

            // Upgrade USTX base version to latest
            project.ustxVersion = Ustx.kUstxVersion;

            // Run Plus-specific migrations if ustxpVersion is present
            if (project.ustxpVersion != null && project.ustxpVersion < kUstxpVersion) {
                Log.Information($"Upgrading Plus project from {project.ustxpVersion} to {kUstxpVersion}");
                RunPlusMigrations(project, project.ustxpVersion);
            }
            project.ustxpVersion = kUstxpVersion;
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
                    .OrderBy(p => p.trackNo).ThenBy(p => p.position).ToList(),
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
                    "<translate:ustxp.exportclean.source>", new IOException(filePath), false);
            }
        }

        static UTrack CleanTrack(UTrack source) {
            var track = new UTrack {
                TrackName = source.TrackName, TrackColor = source.TrackColor,
                Mute = source.Mute, Solo = source.Solo, Volume = source.Volume, Pan = source.Pan,
                Singer = source.Singer, Phonemizer = source.Phonemizer, RendererSettings = source.RendererSettings,
                VoiceColorExp = source.VoiceColorExp, TrackExpressions = source.TrackExpressions,
                ExpressionGraph = source.ExpressionGraph,
                VstSlots = null!, // Serialization-only. Even an empty list emits a non-USTX key.
            };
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

        /// <summary>
        /// 保存序列化（W27 第 1 + 4 件）：
        /// - 有未知键 ⇒ 序列化 → 树 → 把未知键补回 → 剪空集合 → 文本（慢路径，键值原样保留）；
        /// - 无未知键 ⇒ 只做"剪空集合"（噪音清理），零额外解析。
        /// </summary>
        internal static string SerializeForSave(UProject project) {
            string text = Yaml.DefaultSerializer.Serialize(project);
            if (!UstxYaml.HasAnyUnknown(project)) {
                return text;   // W27 裁决 b：本轮不做噪音剪枝（7 行/151 B 不值得冒数据完整性风险）
            }
            var tree = UstxYaml.ParseTree(text);
            UstxYaml.MergeAll(tree, project);
            return UstxYaml.SerializeTree(tree);
        }

        /// <summary>
        /// 噪音清理（W27 第 4 件）：**纯文本**剪掉 `key: []` / `key: {}` / `key: null` 这类空值行。
        /// 不重新序列化 ⇒ 与主序列化器的格式（含 FlowEmitter 的行内短数组）完全一致、零漂移
        /// （实测：走"解析成树再序列化"会把 301 行变成 347 行）。
        /// </summary>
        /// <summary>
        /// Plus-specific format migrations. Called when ustxpVersion is behind.
        /// </summary>
        private static void RunPlusMigrations(UProject project, Version fromVersion) {
            // v1.0 → future: add Plus migrations here
        }
    }
}
