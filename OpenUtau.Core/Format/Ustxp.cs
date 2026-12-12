using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
        public static bool Save(string filePath, UProject project) {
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
        /// 「另存为纯净 .ustx」(W27 第 3 件)：写出**上游能直接读、且不含任何 Plus 专有字段**的文件。
        ///
        /// 用于"把我的工程交给原版用户/在原版里打开"这条唯一安全的交付路径。
        /// **它不解决"上游重存丢 Plus 字段"**——上游保存时依然会丢掉 VST 链等它不认识的键；
        /// 那需要侧车文件或容器化格式（审计 A+/B 方案），不在本轮范围。
        /// </summary>
        public static void ExportCleanUstx(string filePath, UProject project) {
            if (!filePath.EndsWith(LegacyExtension, StringComparison.OrdinalIgnoreCase)) {
                filePath = Path.ChangeExtension(filePath, LegacyExtension);
            }
            var clean = project.CloneAsTemplate();
            clean.FilePath = filePath;
            clean.ustxVersion = Ustx.kUstxVersion;
            clean.BeforeSave();
                   // 不能走 CloneAsTemplate()：那是"另存为模板"，会清空部件。这里保留全部内容，
            // 只在序列化后的树上摘掉 Plus 专有键（ustxp_version / 每轨 vst_slots、mix_fx）。
            project.BeforeSave();
            var tree = UstxYaml.ParseTree(Yaml.DefaultSerializer.Serialize(project));
            UstxYaml.RemoveKeys(tree, "ustxp_version");
            UstxYaml.RemoveKeysFromSequence(tree, "wave_parts", "instrument");
            UstxYaml.RemoveKeysFromSequence(tree, "tracks", "vst_slots", "mix_fx", "effect_rack");
            string text = UstxYaml.SerializeTree(tree);
            File.WriteAllText(filePath, text, Encoding.UTF8);
            project.Saved = true;
            Log.Information($"Exported clean .ustx (no Plus fields): {filePath}");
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
