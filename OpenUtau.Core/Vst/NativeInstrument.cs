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

        IntPtr handle;
        readonly NoteEvent[] buffer = new NoteEvent[4096];
        readonly float[] audio;
        internal int InputBuses { get; }
        internal int OutputBuses { get; }
        internal int EventBuses { get; }

        internal NativeInstrument(string path, string uid, int rate, int frames, byte[]? state, bool offline) {
            if (!uid.StartsWith("vst3:",StringComparison.Ordinal) || uid.Length != 37 || frames <= 0)
                throw new ArgumentException("Invalid VST3 class or block size.");
            audio = new float[checked(frames*2)];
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
            for (int i=0;i<events.Length;i++) {
                var e = events[i];
                buffer[i] = new NoteEvent { Offset=e.Offset, Id=e.Id, On=e.On ? 1 : 0, Key=e.Key,
                    Velocity=e.Velocity, Channel=e.Channel, Bus=e.Bus };
            }
            if (vst_render_notes(handle,buffer,events.Length,audio,frames,samplePosition) != 0)
                throw new InvalidOperationException(VstBridge.LastError() ?? "Instrument processing failed.");
            for (int i=0;i<frames;i++) {
                channels[0][i] = audio[2*i];
                channels[1][i] = audio[2*i+1];
            }
        }

        internal byte[]? SaveState() => VstBridge.SaveState(handle);
        public void ResetVoices() {
            if (!VstBridge.Activate(handle,false) || !VstBridge.Activate(handle,true))
                throw new InvalidOperationException("Instrument reset failed.");
        }
        public void Dispose() {
            if (handle == IntPtr.Zero) return;
            VstBridge.Activate(handle,false);
            VstBridge.Unload(handle);
            handle = IntPtr.Zero;
        }
    }
}
