using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Util;
using Serilog;
using Xunit;

namespace OpenUtau.Test.Classic {
    public class RendererProcessCancellationTests {
        [Fact]
        public async Task CancellingAnExternalRendererStopsItBeforeItsTimeout() {
            if (!OperatingSystem.IsWindows()) return;
            using var cancellation = new CancellationTokenSource();
            // Simulate a UI cancellation independently of a saturated renderer pool.
            // A thread-pool timer can otherwise run after the renderer's own timeout.
            using var started = new ManualResetEventSlim();
            var cancel = Task.Factory.StartNew(() => {
                started.Wait();
                Thread.Sleep(150);
                cancellation.Cancel();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try {
                var elapsed = Stopwatch.StartNew();
                started.Set();
                Assert.ThrowsAny<OperationCanceledException>(() => ProcessRunner.Run(
                    Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1", Log.Logger,
                    timeoutMs: 5000, cancellation: cancellation.Token, background: true));
                Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(3));
            } finally {
                started.Set();
                await cancel;
            }
        }

        [Fact]
        public void TimedOutRendererReportsFailureInsteadOfPublishingPartialOutput() {
            if (!OperatingSystem.IsWindows()) return;
            Assert.Throws<TimeoutException>(() => ProcessRunner.Run(
                Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1", Log.Logger, timeoutMs: 100));
        }
    }
}
