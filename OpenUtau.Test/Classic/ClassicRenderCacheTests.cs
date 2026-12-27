using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Classic;
using Xunit;

namespace OpenUtau.Test.Classic {
    public class ClassicRenderCacheTests {
        static string NewPath() => Path.Combine(Path.GetTempPath(), "utvtu-cache-" + Guid.NewGuid().ToString("N") + ".wav");
        static void WriteWave(string path, float[] samples) {
            using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, 1));
            writer.WriteSamples(samples, 0, samples.Length);
        }

        [Fact]
        public async Task AnotherGenerationWaitsForTheWriterInsteadOfReadingItsPartialHeader() {
            string path = NewPath();
            var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            var expected = new float[] { .1f, -.2f, .3f };
            int renders = 0;
            // Both calls deliberately block. Keep the writer and the reader off the pool
            // used for phonemization and let the test runner yield while each starts.
            static Task<float[]> RunGeneration(Func<float[]> action) => Task.Factory.StartNew(
                action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var first = RunGeneration(() => ClassicRenderCache.GetOrRender(path, CancellationToken.None, () => {
                Interlocked.Increment(ref renders);
                File.WriteAllBytes(path, new byte[] { 1, 2 });
                written.SetResult();
                release.Wait();
                WriteWave(path, expected);
                return expected;
            }));
            Task<float[]> second = null;
            var timeout = TimeSpan.FromSeconds(10);
            try {
                await written.Task.WaitAsync(timeout);
                second = RunGeneration(() => {
                    reading.SetResult();
                    return ClassicRenderCache.GetOrRender(path, CancellationToken.None, () => {
                        Interlocked.Increment(ref renders);
                        return Array.Empty<float>();
                    });
                });
                await reading.Task.WaitAsync(timeout);
                await Task.WhenAny(second, Task.Delay(75));
                Assert.False(second.IsCompleted, "The reader must wait while only the partial header exists.");
                Assert.Equal(1, Volatile.Read(ref renders));
                release.Set();
                Assert.Equal(expected, await first.WaitAsync(timeout));
                Assert.Equal(expected, await second.WaitAsync(timeout));
                Assert.Equal(1, renders);
            } finally {
                release.Set();
                try {
                    await Task.WhenAll(first, (Task)second ?? Task.CompletedTask).WaitAsync(timeout);
                } finally { File.Delete(path); }
            }
        }

        [Fact]
        public void CancelledWriterRemovesItsIncompleteCache() {
            string path = NewPath();
            using var cancellation = new CancellationTokenSource();
            try {
                Assert.ThrowsAny<OperationCanceledException>(() => ClassicRenderCache.GetOrRender(path, cancellation.Token, () => {
                    File.WriteAllBytes(path, new byte[] { 1, 2 });
                    cancellation.Cancel();
                    return new float[] { 1 };
                }));
                Assert.False(File.Exists(path));
            } finally { File.Delete(path); }
        }

        [Fact]
        public void ExistingIncompleteCacheIsRebuilt() {
            string path = NewPath();
            var expected = new float[] { .25f };
            try {
                File.WriteAllBytes(path, new byte[] { 1, 2 });
                Assert.Equal(expected, ClassicRenderCache.GetOrRender(path, CancellationToken.None, () => {
                    WriteWave(path, expected);
                    return expected;
                }));
                Assert.Equal(expected, ClassicRenderCache.GetOrRender(path, CancellationToken.None,
                    () => throw new InvalidOperationException("Completed cache must be reused")));
            } finally { File.Delete(path); }
        }
    }
}
