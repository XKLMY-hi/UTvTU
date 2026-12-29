using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Format {
    public static partial class UtvProject {
        const int RecoveryMagic = 0x55545231;
        const int MaxDeltas = 64;
        sealed class RecoveryLog {
            internal required string Path;
            internal int Count;
            internal int Cursor;
            internal bool Current;
            internal bool Partial;
            internal RecoveryWriter? Writer;
        }

        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UProject,RecoveryLog> logs = new();

        // Separate checkpoints stay writable if the per-edit database is
        // locked, the project drive is read-only or the source is an import.
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UProject,RecoveryLog> checkpoints = new();

        static bool Current(RecoveryLog log) =>
            log.Current && Preferences.Default.RecoveryPath == log.Path &&
            log.Writer?.Flush() != false && File.Exists(log.Path);
        internal static bool HasCurrentRecovery(UProject p) =>
            (logs.TryGetValue(p,out var log) && Current(log)) ||
            (checkpoints.TryGetValue(p,out var check) && Current(check));

        internal static void InvalidateRecovery(UProject p) {
            if (logs.TryGetValue(p,out var log)) log.Current = false;
            if (checkpoints.TryGetValue(p,out var check)) check.Current = false;
        }

        public static void CloseRecovery(UProject p) {
            if (logs.TryGetValue(p,out var log)) { logs.Remove(p); Release(log); }
            if (checkpoints.TryGetValue(p,out var check)) { checkpoints.Remove(p); Release(check); }
        }

        static void Release(RecoveryLog log) {
            log.Writer?.Flush();
            if (Preferences.Default.RecoveryPath == log.Path) {
                Preferences.Default.RecoveryPath = string.Empty;
                if (!Preferences.TrySave()) {
                    Preferences.Default.RecoveryPath = log.Path;
                    return;
                }
            }
            try { File.Delete(log.Path); }
            catch (Exception ex) { Log.Warning(ex,"Unable to remove UTV recovery file"); }
        }

        internal static void RecordRecovery(UProject p,UCommandGroup group,string action,int cursor) {
            if (!OperatingSystem.IsWindows()) return;
            if (checkpoints.TryGetValue(p,out var check)) check.Current = false;
            files.TryGetValue(p,out var file);
            var directory = file == null ? PathManager.Inst.BackupsPath : Path.GetDirectoryName(file.Path)!;
            var log = logs.GetValue(p,_ => new RecoveryLog {
                Path = Path.Combine(directory, ".recovery-" + Id() + ".utv")
            });
            WriteRecovery(p, log, group, action, cursor);
        }

        internal static bool TryCheckpoint(UProject p) {
            if (!OperatingSystem.IsWindows() || p != DocManager.Inst.Project || DocManager.Inst.HasOpenUndoGroup) return false;
            var log = checkpoints.GetValue(p, _ => new RecoveryLog {
                Path = Path.Combine(PathManager.Inst.BackupsPath, ".checkpoint-" + Id() + ".utv")
            });
            return WriteRecovery(p, log, null, "checkpoint", DocManager.Inst.GetUtvCopyCounts().Undo);
        }

        static bool WriteRecovery(UProject p, RecoveryLog log, UCommandGroup? group, string action, int cursor) {
            files.TryGetValue(p,out var file);
            string directory = Path.GetDirectoryName(log.Path)!;
            try {
                var manager = DocManager.Inst;
                var gesture = group == null ? null : manager.CopyHistory.Delta(group);
                var range = manager.GetUtvCopyCounts();
                bool partial = range.Omitted > 0;
                // The recovery cursor is relative to the replayable suffix. A gap
                // changes the baseline once, then later gestures can append deltas.
                if (partial) cursor = range.Undo;
                int retired = action == "edit" ? log.Cursor + 1 - cursor : 0;
                bool reset = partial != log.Partial || !log.Current || log.Count >= MaxDeltas || gesture == null ||
                    cursor != log.Cursor + (action == "undo" ? -1 : 1) - retired ||
                    retired < 0 || log.Writer?.Failed == true || !File.Exists(log.Path);
                log.Current = false;
                if (!reset) {
                    string payload = action == "edit"
                        ? JsonSerializer.Serialize(new UtvHistory.RecoveryEdit(gesture!.Name,gesture.Steps,retired))
                        : action;
                    if (manager.BackgroundUtvRecovery) {
                        string path = log.Path;
                        log.Writer ??= new RecoveryWriter((first, rows) => AppendRecovery(path, first, rows));
                        // The previous batch may have failed while serializing.
                        reset = !log.Writer.Enqueue(log.Count + 1, payload);
                    } else if (log.Writer?.Flush() == false) {
                        reset = true;
                    } else {
                        AppendRecovery(log.Path, log.Count + 1, [payload]);
                    }
                }
                if (reset) {
                    log.Writer?.Flush();
                    log.Writer = null;
                    var (body,audio) = file == null ? NewSnapshot(p,null,partial,recovery:true)
                        : Snapshot(file,p,partial,recovery:true);
                    Directory.CreateDirectory(directory);
                    audio.Publish(directory);
                    using var db = new Database(log.Path,6);
                    db.Run("PRAGMA trusted_schema=OFF");
                    db.Run("PRAGMA synchronous=FULL");
                    db.Run("BEGIN IMMEDIATE");
                    db.Run($"PRAGMA application_id={RecoveryMagic}");
                    db.Run("PRAGMA user_version=1");
                    db.Run("CREATE TABLE IF NOT EXISTS recovery(seq INTEGER PRIMARY KEY, payload TEXT NOT NULL)");
                    db.Run("DELETE FROM recovery");
                    db.Run("INSERT INTO recovery VALUES(0,?1)",body);
                    db.Run("COMMIT");
                    log.Partial = partial;
                }
                log.Count = reset ? 0 : log.Count+1;
                log.Cursor = cursor;
                if (Preferences.Default.RecoveryPath != log.Path) {
                    string previous = Preferences.Default.RecoveryPath;
                    Preferences.Default.RecoveryPath = log.Path;
                    if (!Preferences.TrySave()) {
                        Preferences.Default.RecoveryPath = previous;
                        throw new IOException("Failed to publish UTV recovery path.");
                    }
                }
                log.Current = true;
                return true;
            } catch (Exception ex) {
                log.Current = false;
                Log.Warning(ex,"UTV recovery write failed for {Action}, retaining last valid copy", action);
                return false;
            }
        }

        static UProject ReadRecovery(Database db,string file) {
            if (db.Read("PRAGMA user_version") != "1" ||
                    !int.TryParse(db.Read("SELECT count(*) FROM recovery"),out int count) ||
                    count < 1 || count > MaxDeltas+1)
                throw new InvalidDataException("Invalid UTV recovery log.");
            var p = LoadBody(file,db.Read("SELECT payload FROM recovery WHERE seq=0"),"");
            var history = UtvHistory.For(p)!;
            for (int i=1; i<count; i++)
                history.Recover(p,db.Read("SELECT payload FROM recovery WHERE seq=?1",i.ToString()));
            // Recovery is a detached copy. Never write through to the original or the log.
            files.Remove(p);
            p.FilePath = string.Empty;
            p.Saved = false;
            return p;
        }
    }

    internal sealed partial class UtvHistory {
        internal sealed record RecoveryEdit(string? Name, Step[] Steps, int Retired = 0);
        internal Gesture? Delta(UCommandGroup group) =>
            completed.TryGetValue(group,out var gesture) && gesture.Steps.All(s =>
                s.Import == null && s.Parameters?.Any(e => e.Slot != null) != true && s.Track == null && s.Membership == null && s.Voice == null && s.Insert == null && s.Takes == null)
                ? gesture : null;

        internal void Recover(UProject p,string payload) {
            if (payload == "undo" && Cursor > 0) {
                var group = Groups[--Cursor];
                if (Delta(group) == null) throw new InvalidDataException("Invalid recovery undo.");
                foreach (var cmd in group.Commands.AsEnumerable().Reverse()) cmd.Unexecute();
            } else if (payload == "redo" && Cursor < Groups.Length) {
                var group = Groups[Cursor++];
                if (Delta(group) == null) throw new InvalidDataException("Invalid recovery redo.");
                foreach (var cmd in group.Commands) cmd.Execute();
            } else {
                var edit = JsonSerializer.Deserialize<RecoveryEdit>(payload)
                    ?? throw new InvalidDataException("Missing recovery gesture.");
                if (edit.Retired < 0 || edit.Retired > Cursor+1)
                    throw new InvalidDataException("Invalid recovery history limit.");
                var gesture = new Gesture(edit.Name,edit.Steps);
                // Reuse the history validator against the exact pre-edit state, including stable IDs.
                var state = Capture(p,Array.Empty<UCommandGroup>(),0);
                var replay = Bind(p,state with { Version=MaxHistoryVersion, Groups=new[] { gesture } },this);
                var group = replay.Groups.Single();
                if (replay.Delta(group) == null) throw new InvalidDataException("Expected a recovery snapshot.");
                completed.Add(group,gesture);
                Groups = Groups.Take(Cursor).Append(group).Skip(edit.Retired).ToArray();
                Cursor = Groups.Length;
                foreach (var cmd in group.Commands) cmd.Execute();
            }
            p.ValidateFull();
        }
    }
}
