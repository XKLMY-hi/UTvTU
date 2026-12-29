using System;
using System.Collections.Generic;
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
        const int RecoveryVersion = 2; // Adds note images to insertion gestures. Version 1 remains readable.
        // Only the first continuous gesture after loading or saving a native file can
        // start from its immutable body. Its note identities predate any new insertion.
        sealed record RecoveryBase(int Cursor, HashSet<Guid> KnownNotes);

        static void RememberRecoveryBase(EditingFile file, bool partial) {
            var manager = DocManager.Inst;
            file.Baseline = partial ? null :
                new RecoveryBase(manager.GetUtvCopyCounts().Undo, manager.CopyHistory.KnownNoteIds());
        }

        sealed class RecoveryLog {
            internal required string Path;
            internal int Count;
            internal int Cursor;
            internal bool Current;
            internal bool Partial;
            internal RecoveryWriter? Writer;
            internal HashSet<Guid> KnownNotes = new();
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
            if (files.TryGetValue(p, out var file)) file.Baseline = null;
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
            var baseline = file?.Baseline;
            if (file != null) file.Baseline = null;
            WriteRecovery(p, log, group, action, cursor, baseline);
        }

        internal static bool TryCheckpoint(UProject p) {
            if (!OperatingSystem.IsWindows() || p != DocManager.Inst.Project || DocManager.Inst.HasOpenUndoGroup) return false;
            var log = checkpoints.GetValue(p, _ => new RecoveryLog {
                Path = Path.Combine(PathManager.Inst.BackupsPath, ".checkpoint-" + Id() + ".utv")
            });
            return WriteRecovery(p, log, null, "checkpoint", DocManager.Inst.GetUtvCopyCounts().Undo);
        }

        static bool WriteRecovery(UProject p, RecoveryLog log, UCommandGroup? group, string action, int cursor,
                RecoveryBase? baseline = null) {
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
                if (partial || !p.Saved || file == null || log.Current || log.Count != 0) baseline = null;
                if (baseline != null) {
                    log.Cursor = baseline.Cursor;
                    log.KnownNotes = baseline.KnownNotes;
                }
                int retired = action == "edit" ? log.Cursor + 1 - cursor : 0;
                bool canAppend = log.Current && partial == log.Partial && log.Count < MaxDeltas &&
                    log.Writer?.Failed != true && File.Exists(log.Path);
                bool reset = (baseline == null && !canAppend) || gesture == null || retired < 0 ||
                    cursor != log.Cursor + (action == "undo" ? -1 : 1) - retired;
                log.Current = false;
                UtvHistory.RecoveryEdit? edit = null;
                if (!reset && action == "edit") {
                    edit = manager.CopyHistory.DescribeRecovery(p, group!, gesture!, retired, log.KnownNotes);
                    reset = edit == null;
                }
                string payload = edit == null ? action : JsonSerializer.Serialize(edit);
                if (!reset && baseline == null) {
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
                if (reset || baseline != null) {
                    log.Writer?.Flush();
                    log.Writer = null;
                    Directory.CreateDirectory(directory);
                    string body;
                    if (reset) {
                        AudioPlan audio;
                        (body, audio) = file == null ? NewSnapshot(p,null,partial,recovery:true)
                            : Snapshot(file,p,partial,recovery:true);
                        audio.Publish(directory);
                    } else {
                        // The recovery file lives beside the saved manifest, sharing its
                        // relative media paths. Copy the body, never refer back to the file.
                        body = file!.Body;
                    }
                    using var db = new Database(log.Path,6);
                    db.Run("PRAGMA trusted_schema=OFF");
                    db.Run("PRAGMA synchronous=FULL");
                    db.Run("BEGIN IMMEDIATE");
                    db.Run($"PRAGMA application_id={RecoveryMagic}");
                    db.Run($"PRAGMA user_version={RecoveryVersion}");
                    db.Run("CREATE TABLE IF NOT EXISTS recovery(seq INTEGER PRIMARY KEY, payload TEXT NOT NULL)");
                    db.Run("DELETE FROM recovery");
                    db.Run("INSERT INTO recovery VALUES(0,?1)",body);
                    // Both rows must become durable before publishing the recovery path.
                    if (!reset) db.Run("INSERT INTO recovery VALUES(1,?1)", payload);
                    db.Run("COMMIT");
                    log.Partial = partial;
                    if (reset && group != null) log.KnownNotes = manager.CopyHistory.KnownNoteIds();
                }
                if (!reset && edit?.Added != null) {
                    foreach (var image in edit.Added) log.KnownNotes.Add(image.Id);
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
            var version = db.Read("PRAGMA user_version");
            if (version != "1" && version != RecoveryVersion.ToString() ||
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
        internal sealed record RecoveryEdit(string? Name, Step[] Steps, int Retired = 0, DetachedNote[]? Added = null);

        // A membership change to an existing object can cross a branch or a deletion.
        // Checkpoint in that case so earlier undo commands keep the very same note object.
        internal HashSet<Guid> KnownNoteIds() => notes.Values.ToHashSet();

        internal RecoveryEdit? DescribeRecovery(UProject p, UCommandGroup group, Gesture gesture,
                int retired, HashSet<Guid> known) {
            var edit = new RecoveryEdit(gesture.Name, gesture.Steps, retired);
            if (!gesture.Steps.Any(s => s.Insert == true)) return edit;
            var images = new List<DetachedNote>();
            var targets = gesture.Steps.Where(s => s.Insert == true).SelectMany(s => s.Notes).ToArray();
            // The value and duration at the end of a pencil drag may differ from the insertion.
            // Richer edits to the new note (pitch, voice, etc.) use the normal full snapshot.
            var pending = new Dictionary<Guid, Change>();
            foreach (var target in targets)
                if (known.Contains(target.Id) || !pending.TryAdd(target.Id, target)) return null;
            if (gesture.Steps.Any(s => s.Parameters?.Any(e => e.Target.Note is Guid id && pending.ContainsKey(id)) == true))
                return null;
            var vibrato = new Dictionary<Guid, float>();
            foreach (var step in gesture.Steps)
                foreach (var change in step.Notes)
                    if (change.BeforeVibrato is float length) vibrato.TryAdd(change.Id, length);
            foreach (var add in group.Commands.OfType<AddNoteCommand>()) {
                foreach (var note in add.Notes) {
                    var id = NoteId(note);
                    if (!pending.Remove(id, out var start) || start.BeforeTicks is not > 0) return null;
                    var image = note.Clone();
                    image.position = start.Before.Tick;
                    image.duration = start.BeforeTicks.Value;
                    image.tone = start.Before.Pitch;
                    image.lyric = start.Before.Lyric;
                    if (vibrato.TryGetValue(id, out var original)) image.vibrato.length = original;
                    image.BeforeSave(p, p.tracks[add.Part.trackNo], add.Part);
                    images.Add(new DetachedNote(PartId(add.Part), id, UstxYaml.SerializeTree(NoteTree(image))));
                }
            }
            if (pending.Count != 0) return null;
            return edit with { Added = images.ToArray() };
        }

        void ValidateIntroductions(RecoveryEdit edit) {
            var added = edit.Added ?? [];
            var expected = new HashSet<(Guid Part, Guid Id)>();
            foreach (var step in edit.Steps.Where(s => s.Insert == true))
                foreach (var note in step.Notes)
                    if (!expected.Add((step.Part, note.Id))) throw new InvalidDataException("Duplicate inserted UTV note.");
            if (added.Length != expected.Count ||
                    added.Any(item => item == null || item.Id == Guid.Empty || !expected.Remove((item.Part, item.Id))))
                throw new InvalidDataException("Invalid inserted UTV note images.");
            if (added.Length > 0) {
                var known = KnownNoteIds();
                if (added.Any(item => known.Contains(item.Id))) throw new InvalidDataException("Reused UTV note identity.");
            }
        }

        internal Gesture? Delta(UCommandGroup group) =>
            completed.TryGetValue(group,out var gesture) && gesture.Steps.All(s =>
                s.Import == null && s.Parameters?.Any(e => e.Slot != null) != true && s.Track == null && s.Membership == null && s.Voice == null && s.Takes == null)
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
                if (edit.Steps == null || edit.Steps.Length == 0 ||
                        edit.Steps.Any(s => s?.Notes == null || s.Notes.Any(n => n == null)))
                    throw new InvalidDataException("Invalid UTV recovery steps.");
                ValidateIntroductions(edit);
                var gesture = new Gesture(edit.Name,edit.Steps);
                // Reuse the history validator against the exact pre-edit state, including stable IDs.
                var state = Capture(p,Array.Empty<UCommandGroup>(),0);
                var replay = Bind(p,state with {
                    Version = MaxHistoryVersion, Groups = [gesture], Detached = edit.Added
                },this);
                var group = replay.Groups.Single();
                if (replay.Delta(group) == null) throw new InvalidDataException("Expected a recovery snapshot.");
                // Bind created the notes once. Later rows and the final Save As must identify the
                // very same objects, including notes currently held only by undo or redo.
                if (edit.Added != null) {
                    foreach (var (note, id) in replay.notes)
                        if (!notes.ContainsKey(note)) notes.Add(note, id);
                }
                completed.Add(group,gesture);
                Groups = Groups.Take(Cursor).Append(group).Skip(edit.Retired).ToArray();
                Cursor = Groups.Length;
                foreach (var cmd in group.Commands) cmd.Execute();
            }
            p.ValidateFull();
        }
    }
}
