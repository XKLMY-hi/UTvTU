using System;
using System.IO;
using System.Runtime.InteropServices;

namespace OpenUtau.Core.Vst {
    // Used by an isolated render worker on its owning thread. No native handle enters playback.
    internal sealed class NativeInstrument : IVstInstrumentProcessor, IDisposable {
        [StructLayout(LayoutKind.Sequential)]
        struct NoteEvent {
            public int Offset, Id, On, Key;
            public float Velocity;
            public int Channel, Bus;
        }

        [DllImport("vst_bridge", CallingConvention = CallingConvention.Cdecl)]
        static extern int vst_setup_instrument(IntPtr handle, double rate, int frames, int offline);
        [DllImport("vst_bridge", CallingConvention = CallingConvention.Cdecl)]
        static extern int vst_bus_channels(IntPtr handle, int media, int direction, int index);
        [DllImport("vst_bridge", CallingConvention = CallingConvention.Cdecl)]
        static extern int vst_render_notes(IntPtr handle, [In] NoteEvent[] events, int count,
            [Out] float[] output, int frames, long position);
        [DllImport("vst_bridge", CallingConvention = CallingConvention.Cdecl)]
        static extern int vst_render_notes_context(IntPtr handle, [In] NoteEvent[] events, int count,
            [Out] float[] output, int frames, long position, double quarters, double tempo, int numerator, int denominator);

        IntPtr handle;
        readonly NoteEvent[] buffer = new NoteEvent[4096];
        readonly float[] audio;
        InstrumentClock? clock;
        internal int LatencyFrames => Math.Max(0, VstBridge.GetLatencySamples(handle));
        internal void SetClock(InstrumentClock next) {
            if (next.Rate != InstrumentRender.Rate || next.Changes.Length == 0) throw new InvalidDataException();
            clock = next;
        }
        internal int InputBuses { get; }
        internal int OutputBuses { get; }
        internal int EventBuses { get; }

        internal NativeInstrument(string path, string uid, int rate, int frames, byte[]? state, bool offline,
                InstrumentClock? clock = null) {
            if (!uid.StartsWith("vst3:",StringComparison.Ordinal) || uid.Length != 37 || frames <= 0)
                throw new ArgumentException("Invalid VST3 class or block size.");
            audio = new float[checked(frames*2)];
            if (clock != null && (clock.Rate != rate || clock.Changes.Length == 0))
                throw new ArgumentException("Invalid instrument clock.", nameof(clock));
            this.clock = clock;
            handle = VstBridge.vst_load_class(path,uid.Substring(5));
            if (handle == IntPtr.Zero) throw new InvalidOperationException(VstBridge.LastError());
            try {
                if (state is { Length: > 0 } && !VstBridge.RestoreState(handle,state))
                    throw new InvalidDataException("Instrument rejected its saved state.");
                if (vst_setup_instrument(handle,rate,frames,offline ? 1 : 0) != 0)
                    throw new InvalidOperationException(VstBridge.LastError() ?? "Instrument setup failed.");
                InputBuses = vst_bus_channels(handle,0,0,-1);
                OutputBuses = vst_bus_channels(handle,0,1,-1);
                EventBuses = vst_bus_channels(handle,1,0,-1);
                if (!VstBridge.Activate(handle,true)) throw new InvalidOperationException("Instrument activation failed.");
            } catch {
                Dispose();
                throw;
            }
        }

        public void Process(long samplePosition,int frames,ReadOnlySpan<InstrumentEvent> events,
                ReadOnlySpan<InstrumentAudioBus> inputs,ReadOnlySpan<InstrumentAudioBus> outputs) {
            if (!inputs.IsEmpty || outputs.Length != 1 || outputs[0].Channels.Length != 2 ||
                    events.Length > buffer.Length || frames <= 0 || frames > audio.Length/2)
                throw new ArgumentException("Expected a stereo instrument output and at most 4096 events.");
            var channels = outputs[0].Channels;
            if (channels[0].Length < frames || channels[1].Length < frames)
                throw new ArgumentException("Insufficient output buffer.");
            int cursor = 0;
            for (int start = 0; start < frames;) {
                int size = frames - start;
                var context = clock?.At(samplePosition + start, ref size);
                if (size <= 0) throw new InvalidOperationException("Invalid instrument timeline.");
                int count = 0;
                while (cursor < events.Length && events[cursor].Offset < start + size) {
                    var e = events[cursor++];
                    buffer[count++] = new NoteEvent { Offset=e.Offset-start, Id=e.Id, On=e.On ? 1 : 0,
                        Key=e.Key, Velocity=e.Velocity, Channel=e.Channel, Bus=e.Bus };
                }
                int error = context is { } c
                    ? vst_render_notes_context(handle, buffer, count, audio, size, c.SamplePosition, c.QuarterNotes,
                        c.Tempo, c.Numerator, c.Denominator)
                    : vst_render_notes(handle, buffer, count, audio, size, samplePosition + start);
                if (error != 0) throw new InvalidOperationException(VstBridge.LastError() ?? "Instrument processing failed.");
                for (int i = 0; i < size; i++) {
                    channels[0][start+i] = audio[2*i];
                    channels[1][start+i] = audio[2*i+1];
                }
                start += size;
            }
            if (cursor != events.Length) throw new ArgumentOutOfRangeException(nameof(events));
        }

        internal bool OpenEditor() => VstBridge.OpenEditorWindow(handle);
        internal void CloseEditor() => VstBridge.CloseEditor(handle);
        internal byte[]? SaveState() => VstBridge.SaveState(handle);
        public void ResetVoices() {
            if (!VstBridge.Activate(handle,false) || !VstBridge.Activate(handle,true))
                throw new InvalidOperationException("Instrument reset failed.");
        }
        public void Dispose() {
            if (handle == IntPtr.Zero) return;
            CloseEditor();
            VstBridge.Activate(handle,false);
            VstBridge.Unload(handle);
            handle = IntPtr.Zero;
        }
    }
}
