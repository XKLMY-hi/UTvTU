using System;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Vst;

public class RecordClockTests {
    sealed class Backing : ISignalSource {
        internal bool Ready;
        internal int Samples;
        public bool IsReady(int position, int count) => Ready;
        public int Mix(int position, float[] buffer, int index, int count) {
            Samples += count;
            Array.Fill(buffer, .25f, index, count);
            return position + count;
        }
    }

    [Fact]
    public void OneBarOfSixEightIsThreeQuartersAndNeverEatsTheFirstBackingSample() {
        var project = Format.Ustx.Create();
        project.timeSignatures[0].beatPerBar = 6;
        project.timeSignatures[0].beatUnit = 8;
        project.tempos[0].bpm = 120;
        project.timeAxis.BuildSegments(project);
        var clock = new RecordClock(project, 0, true, false);
        var backing = new Backing();
        var master = new MasterAdapter(backing);
        var source = new RecordOutput(master, master, clock);
        Assert.Null(clock.Now);
        Assert.Equal(66150, clock.LeadFrames);
        var buffer = new float[1028];
        source.Read(buffer, 2, 1024);
        source.Poll(512 * sizeof(float));
        Assert.Null(clock.Now);
        backing.Ready = true;
        int samples = clock.LeadFrames * 2;
        for (int i = 0; i < samples - 12;) {
            int n = Math.Min(1024, samples - 12 - i);
            Assert.Equal(n, source.Read(buffer, 2, n));
            i += n;
        }
        Assert.Equal(0, backing.Samples);
        Array.Fill(buffer, -1f);
        Assert.Equal(24, source.Read(buffer, 2, 24));
        Assert.Equal(12, backing.Samples);
        Assert.Equal(-1f, buffer[1]);
        Assert.Equal(0f, buffer[13]);
        Assert.Equal(.25f, buffer[14]);
        Assert.Equal(-1f, buffer[26]);
        source.Poll((512 + clock.LeadFrames + 6) * sizeof(float));
        Assert.InRange(clock.Now!.Value, .13, .14);
        backing.Ready = false;
        source.Read(buffer, 2, 1024);
        source.Poll((1024 + clock.LeadFrames + 6) * sizeof(float));
        Assert.Null(clock.Now);
        backing.Ready = true;
        source.Read(buffer, 2, 882);
        source.Poll((1024 + clock.LeadFrames + 447) * sizeof(float));
        Assert.InRange(clock.Now!.Value, 10.13, 10.14);
    }

    [Fact]
    public void EmptyRecordRangeIsTemporaryAndDoesNotWeakenSavedClipValidation() {
        var project = Format.Ustx.Create();
        var draft = new UWavePart {
            position = 120, trackNo = 2, skip = 40,
            instrument = new UInstrumentClip { Live = true, PluginUid = BuiltinInstruments.Piano },
        };
        var input = draft.ForRecording(3600);
        Assert.Equal(3480, input.Duration);
        Assert.Equal(40, input.skip);
        Assert.Empty(input.instrument!.Notes);
        Assert.Equal(0, draft.Duration);
        Assert.Throws<System.IO.InvalidDataException>(() => draft.Load(project));
    }
}
