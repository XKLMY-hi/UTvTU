using System.Threading;
using NAudio.Wave;

namespace OpenUtau.Audio {
    /// <summary>
    /// Wraps an ISampleProvider and tracks whether the audio callback thread
    /// is currently inside a Read call.  Used as a drain barrier (B1 race fix):
    /// after AudioOutput.Stop(), wait until InCallback == false to know the
    /// audio thread can no longer touch the previous signal chain / VST handles.
    /// Both output implementations (NAudio / MiniAudio) reach the provider only
    /// through Read, so this wrapper is effective without touching them.
    /// </summary>
    public sealed class CallbackTrackedSampleProvider : ISampleProvider {
        private readonly ISampleProvider inner;
        private int inCallback; // 0/1, written with Interlocked.Exchange

        public CallbackTrackedSampleProvider(ISampleProvider inner) {
            this.inner = inner;
        }

        public WaveFormat WaveFormat => inner.WaveFormat;

        // Set before the output is opened. A device may queue all its buffers
        // before the first frame plays, not just one engine processing block.
        public bool NeedsShortBuffer { get; internal init; }

        /// <summary>True while the audio callback thread is inside Read.</summary>
        public bool InCallback => Volatile.Read(ref inCallback) != 0;

        // Before the device owns the provider, the transport can prepare
        // one real block. Stop must wait for this read as well. RenderGate
        // protects the effect chain while the device still reports Stopped.
        internal void PreparePlayback(CancellationToken token = default) {
            if (inner is not Core.PlaybackOverlay playback) return;
            Interlocked.Exchange(ref inCallback, 1);
            try {
                using var gate = RenderGate.Enter();
                token.ThrowIfCancellationRequested();
                playback.PrepareStart();
            } finally {
                Interlocked.Exchange(ref inCallback, 0);
            }
        }

        public int Read(float[] buffer, int offset, int count) {
            Interlocked.Exchange(ref inCallback, 1);
            try {
                return inner.Read(buffer, offset, count);
            } finally {
                Interlocked.Exchange(ref inCallback, 0);
            }
        }
    }
}
