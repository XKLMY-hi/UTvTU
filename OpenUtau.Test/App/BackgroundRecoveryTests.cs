using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Test.App {
    public partial class RecoveryPersistenceTests {
        [Fact]
        public void BusyWriterKeepsIndependentRowsAndDoesNotHoldTheProducerLock() {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var batches = new List<(int Index, string[] Rows)>();
            var writer = new UtvProject.RecoveryWriter((index, rows) => {
                if (index == 1) {
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                }
                batches.Add((index, rows));
            });
            try {
                Assert.True(writer.Enqueue(1, "A"));
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                Assert.True(writer.Enqueue(2, "B"));
                Assert.True(writer.Enqueue(3, "undo"));
                Assert.True(writer.Enqueue(4, "redo"));
                Assert.True(writer.Enqueue(5, "undo"));
                Assert.True(writer.Enqueue(6, "C"));
            } finally {
                release.Set();
                Assert.True(writer.Flush());
            }
            Assert.Equal(2, batches.Count);
            Assert.Equal(1, batches[0].Index);
            Assert.Equal("A", Assert.Single(batches[0].Rows));
            Assert.Equal(2, batches[1].Index);
            Assert.Equal(["B", "undo", "redo", "undo", "C"], batches[1].Rows);
            Assert.True(writer.Enqueue(7, "D"));
            Assert.True(writer.Flush());
            Assert.Equal(7, batches[2].Index);
        }

        [Fact]
        public void FailedWriterDoesNotAcknowledgeNewRows() {
            var writer = new UtvProject.RecoveryWriter((_, _) => throw new IOException("Drive unavailable."));
            Assert.True(writer.Enqueue(1, "A"));
            Assert.False(writer.Flush());
            Assert.True(writer.Failed);
            Assert.False(writer.Enqueue(2, "B"));
        }

        [Fact]
        public void BackgroundRecoveryRetainsGestureBoundariesAcrossRolloverAndProjectSwitch() {
            if (!OperatingSystem.IsWindows()) return;
            var doc = DocManager.Inst;
            var prior = (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery);
            var project = Project();
            doc.ExecuteCmd(new LoadProjectNotification(project));
            doc.EnableUtvRecovery = doc.BackgroundUtvRecovery = true;
            Preferences.Default.UndoLimit = 128;
            void Edit(int i) {
                doc.StartUndoGroup();
                doc.ExecuteCmd(TrackMixCommands.Volume(project.tracks[0], -i / 10.0));
                doc.EndUndoGroup();
            }
            try {
                Edit(1);
                string path = Preferences.Default.RecoveryPath;
                for (int i = 2; i <= 70; ++i) Edit(i);
                doc.Undo();
                doc.Redo();
                doc.Undo();
                var copy = UtvProject.OpenCopy(path);
                Assert.Equal(-6.9, copy.tracks[0].Volume, 4);
                Assert.Equal(70, UtvHistory.For(copy)!.Groups.Length);
                Assert.Equal(69, UtvHistory.For(copy)!.Cursor);
                using (var db = new UtvProject.Database(path, 1)) {
                    Assert.Equal("8", db.Read("SELECT count(*) FROM recovery"));
                    Assert.Equal("redo", db.Read("SELECT payload FROM recovery WHERE seq=6"));
                }
                Edit(88);
                Assert.True(UtvProject.HasCurrentRecovery(project));
                copy = UtvProject.OpenCopy(path);
                Assert.Equal(-8.8, copy.tracks[0].Volume, 4);
                Assert.Equal(70, UtvHistory.For(copy)!.Groups.Length);
                Assert.Equal(70, UtvHistory.For(copy)!.Cursor);
                Edit(94);
                doc.ExecuteCmd(new LoadProjectNotification(copy));
                Assert.False(File.Exists(path));
                Assert.Empty(Preferences.Default.RecoveryPath);
                doc.Undo();
                Assert.Equal(-6.9, doc.Project.tracks[0].Volume, 4);
                Assert.NotEqual(path, Preferences.Default.RecoveryPath);
                Assert.False(File.Exists(path));
            } finally {
                UtvProject.CloseRecovery(doc.Project);
                (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery) = prior;
            }
        }

        [Fact]
        public void DesktopRecoveryBurstTimings() {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("UTVTU_TEST_RECOVERY_TIMING") != "1")
                return;
            var doc = DocManager.Inst;
            var prior = (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery);
            try {
                foreach (bool queued in new[] { false, true }) {
                    var p = Project();
                    doc.ExecuteCmd(new LoadProjectNotification(p));
                    doc.EnableUtvRecovery = true;
                    doc.BackgroundUtvRecovery = queued;
                    void Move(int i) {
                        doc.StartUndoGroup();
                        doc.ExecuteCmd(TrackMixCommands.Volume(p.tracks[0], -i));
                        doc.EndUndoGroup();
                    }
                    Move(1);
                    Move(2);
                    Assert.True(UtvProject.HasCurrentRecovery(p));
                    double[] costs = new double[16];
                    var start = Stopwatch.GetTimestamp();
                    for (int i = 0; i < costs.Length; i++) {
                        var gesture = Stopwatch.GetTimestamp();
                        Move(i + 3);
                        costs[i] = Stopwatch.GetElapsedTime(gesture).TotalMilliseconds;
                    }
                    double ui = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Assert.True(UtvProject.HasCurrentRecovery(p));
                    double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Array.Sort(costs);
                    TestContext.Current.TestOutputHelper!.WriteLine(
                        $"UTV burst, queued={queued}, n={costs.Length}, UI={ui:F3}ms, p50={costs[7]:F3}ms, max={costs[^1]:F3}ms, committed={elapsed:F3}ms");
                    var loaded = UtvProject.OpenCopy(Preferences.Default.RecoveryPath);
                    Assert.Equal(-18, loaded.tracks[0].Volume);
                    Assert.Equal(18, UtvHistory.For(loaded)!.Groups.Length);
                }
            } finally {
                UtvProject.CloseRecovery(doc.Project);
                (doc.EnableUtvRecovery, doc.BackgroundUtvRecovery) = prior;
            }
        }
    }
}
