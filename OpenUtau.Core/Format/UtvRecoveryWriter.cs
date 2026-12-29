using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Serilog;

namespace OpenUtau.Core.Format {
    public static partial class UtvProject {
        // A log has one producer (the editor) and at most one writer. Only
        // serialized text crosses threads. Never use a live project, a command
        // or Preferences here. MaxDeltas bounds the queue between baselines.
        internal sealed class RecoveryWriter {
            readonly object gate = new();
            readonly Action<int, string[]> append;
            readonly List<string> pending = new();
            int first;
            Task? worker;
            volatile bool failed;

            internal RecoveryWriter(Action<int, string[]> append) => this.append = append;
            internal bool Failed => failed;

            internal bool Enqueue(int index, string payload) {
                lock (gate) {
                    if (failed) return false;
                    if (pending.Count == 0) first = index;
                    else if (index != first + pending.Count)
                        throw new InvalidOperationException("Out of order UTV recovery edit.");
                    pending.Add(payload);
                    worker ??= Task.Run(Drain);
                    return true;
                }
            }

            void Drain() {
                try {
                    while (true) {
                        string[] rows;
                        int index;
                        lock (gate) {
                            if (pending.Count == 0) {
                                worker = null;
                                return;
                            }
                            index = first;
                            rows = pending.ToArray();
                            pending.Clear();
                        }
                        append(index, rows);
                    }
                } catch (Exception ex) {
                    lock (gate) {
                        failed = true;
                        pending.Clear();
                    }
                    Log.Warning(ex, "UTV recovery append failed. The next edit or checkpoint will write a new baseline.");
                }
            }

            // Do not wait under the queue lock. The producer calls this before
            // replacing/reading/removing the log and at autosave/crash barriers.
            internal bool Flush() {
                Task? current;
                lock (gate) current = worker;
                current?.GetAwaiter().GetResult();
                return !failed;
            }
        }

        static void AppendRecovery(string path, int first, string[] rows) {
            // Do not create a new database if the drive or log disappears.
            using var db = new Database(path, 2);
            db.Run("PRAGMA trusted_schema=OFF");
            db.Run("PRAGMA synchronous=FULL");
            db.Run("BEGIN IMMEDIATE");
            if (db.Read("PRAGMA application_id") != RecoveryMagic.ToString() ||
                    db.Read("PRAGMA user_version") != RecoveryVersion.ToString() ||
                    db.Read("SELECT count(*) FROM recovery") != first.ToString())
                throw new IOException("UTV recovery log changed during editing.");
            foreach (string row in rows)
                db.Run("INSERT INTO recovery VALUES(?1,?2)", (first++).ToString(), row);
            db.Run("COMMIT");
        }

        static void FlushRecoveryReader(string path) {
            if (!Path.GetFileName(path).StartsWith(".recovery-", StringComparison.OrdinalIgnoreCase)) return;
            string absolute = Path.GetFullPath(path);
            foreach (var entry in logs) {
                if (entry.Value.Writer != null &&
                        string.Equals(Path.GetFullPath(entry.Value.Path), absolute, StringComparison.OrdinalIgnoreCase)) {
                    // On error OpenCopy still offers the last committed version.
                    entry.Value.Writer?.Flush();
                    break;
                }
            }
        }
    }
}
