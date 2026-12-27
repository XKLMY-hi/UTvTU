using System.Text.Json.Nodes;
using System.Text.Json;
using System.Runtime.InteropServices;
using OpenUtau.Core.Render;
using OpenUtau.Core.SignalChain;
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using NWaves.Signals;

namespace OpenUtau.Core.UTVocal;

internal sealed class Bridge {
    readonly SingerProcess worker;
    readonly RenderPhrase phrase;
    readonly HostGrid grid;
    readonly object score;
    readonly Reply basis;
    readonly JsonObject plan;
    readonly int lead;
    public readonly RenderPitchResult Preview;

    public Bridge(SingerProcess worker, RenderPhrase phrase, HostGrid grid) {
        this.worker = worker;
        this.phrase = phrase;
        this.grid = grid;
        score = new {
            duration_ms = grid.Length/48d,
            notes = grid.Score["notes"].AsArray().Select(n => new {
                lyric=n["lyric"].GetValue<string>(), midi=n["midi"].GetValue<int>(),
                start_ms=n["start"].GetValue<long>()/48d, end_ms=n["end"].GetValue<long>()/48d
            }).ToArray()
        };
        basis = worker.Plan(score);
        plan = JsonNode.Parse(basis.Header.GetProperty("trajectory").GetRawText()).AsObject();
        plan["samples"] = grid.Length;
        lead = plan["lead"].GetValue<int>();
        Preview = grid.Preview(new JsonObject {
            ["plan"]=plan.DeepClone(),
            ["editable"]=JsonNode.Parse(basis.Header.GetProperty("editable").GetRawText())
        });
    }

    object Controls(int count) {
        var ids = phrase.phones.Select(p=>p.noteIndex).ToHashSet();
        var notes = phrase.notes.Where(n=>ids.Contains(n.noteIndex)).ToArray();
        var flags = new List<object>();
        var effort = new List<float>();
        var expressions = new Dictionary<string,List<double[]>>();
        // Sample the host's five-tick lanes on the same clock as automatic pitch.
        var lanes = new[] { phrase.tension, phrase.gender, phrase.breathiness };
        for (int j=0;j<lanes.Length;j++)
            if (lanes[j] != null && !lanes[j].Any(x=>x!=0)) lanes[j]=null;
        int cursor=0;
        for(int i=0;i<notes.Length;i++) {
            var n=notes[i];
            var v=n.vocal;
            if (v.Style is 4 or 5)
                flags.Add(new {note=i,style=v.Style==4?"belt":"breathy",amount=0.75});
            float layer = v.Layer switch {1=>-0.75f,3=>0.75f,_=>0};
            effort.Add(Math.Clamp(layer+v.Effort/100f,-1,1));
            double start=grid.Score["notes"][i]["start"].GetValue<long>()/48d;
            double end=grid.Score["notes"][i]["end"].GetValue<long>()/48d;
            int first=cursor;
            while(cursor<Preview.ticks.Length && FrameMs(cursor)<end) cursor++;
            double FrameMs(int frame) => (frame+.5)*5 - lead/48d;
            void Point(string key,float val,float[] lane=null) {
                if(!expressions.TryGetValue(key,out var list)) expressions[key]=list=new();
                // Keep a short ramp at note boundaries, even on very short notes.
                double last=end-Math.Min(4,(end-start)/2);
                if (lane==null) {
                    list.Add([start,val/100d]);
                    list.Add([last,val/100d]);
                    return;
                }
                double Value(double ms) {
                    double tick=phrase.timeAxis.MsPosToNonExactTickPos(grid.Origin/48d+ms)-phrase.position;
                    return Blend(val,lane,(tick+phrase.leading)/5d);
                }
                list.Add([start,Value(start)]);
                for(int j=first;j<cursor;j++) {
                    double ms=FrameMs(j);
                    if(ms>start && ms<last) list.Add([ms,Value(ms)]);
                }
                list.Add([last,Value(last)]);
            }
            Point("pressure",v.Pressure); Point("gender",v.Gender,lanes[1]);
            Point("tension",v.Tension,lanes[0]); Point("breath",v.Breath,lanes[2]);
        }
        var shares=notes.Select(n=>{
            if((uint)n.vocal.Voice>=count) throw new InvalidDataException("Unknown UTVocal voice");
            var row=new float[count];
            row[n.vocal.Voice]=1;
            return row;
        }).ToArray();
        return new {flags,effort,shares,expressions=expressions.Where(kv=>kv.Value.Any(p=>p[1]!=0))
            .ToDictionary(kv=>kv.Key,kv=>kv.Value)};
    }

    internal static double Blend(float value,float[] lane,double position) {
        position=Math.Clamp(position,0,lane.Length-1);
        int lo=(int)position, hi=Math.Min(lo+1,lane.Length-1);
        double offset=lane[lo]+(lane[hi]-lane[lo])*(position-lo);
        return Math.Clamp((value+offset)/100d,-1,1);
    }

    public Reply WithPitchEdits() {
        // A flat note leaves the expert in control. Use absolute host pitch only
        // where tuning, vibrato, a pitch bend, PITD or a graph changed it.
        int note=0;
        bool Take(int i) {
            if(i>=Preview.ticks.Length || !Preview.voiced[i]) return false;
            int k=Math.Clamp((int)Math.Round((Preview.ticks[i]+phrase.leading)/5d),0,phrase.pitches.Length-1);
            int tick=k*5-phrase.leading;
            while(note+1<phrase.notes.Length && tick>=phrase.notes[note+1].position) note++;
            return Math.Abs(phrase.pitches[k]-phrase.notes[note].tone*100)>0.01 ||
                Math.Abs(phrase.pitches[k]-phrase.pitchesBeforeDeviation[k])>0.01;
        }
        return Edit(Take);
    }
    // Convert only selected, voiced host frames to absolute targets. No second PITD pass.
    Reply Edit(Func<int,bool> Take) {
        double[] final = grid.Final(plan)["cents_from_A4"].Deserialize<double[]>();
        var edits = new List<object>();
        for (int i=0; i<final.Length;) {
            if(!Take(i)){i++; continue;}
            int start = i++;
            while(Take(i)) i++;
            edits.Add(new {frame=start, cents_from_A4=final[start..i]});
        }
        return edits.Count==0 ? basis : worker.Plan(score, new {edits}, basis.Id("plan"));
    }

    // The decoder already shapes unedited onsets and tails. Apply only
    // user-drawn ramps, before resampling, on the native 48 kHz clock.
    internal static void ApplyFades(float[] pcm, int origin, int stop,
            System.Numerics.Vector2[] envelope, bool attack, bool release) {
        if ((!attack && !release) || envelope.Length != 5) return;
        int At(int point) => origin + (int)Math.Round(envelope[point].X * 48d);
        int first=Math.Max(0,origin), last=Math.Min(stop,pcm.Length);
        if (attack) {
            int a=At(0), b=At(1);
            if (b>a) {
                for (int i=Math.Max(0,a);i<Math.Min(last,b);i++)
                    pcm[i]*=(float)(i-a)/(b-a);
            }
        }
        if (release) {
            int a=At(3), b=At(4);
            if (b>a) {
                for (int i=Math.Max(first,a);i<last;i++)
                    pcm[i]*=Math.Max(0f,(float)(b-i)/(b-a));
            }
        }
    }

    public RenderResult Render(string[] voices, Reply? edited=null, CancellationToken cancel=default) {
        cancel.ThrowIfCancellationRequested();
        if (edited != null && edited.Header.GetProperty("trajectory").GetProperty("score").GetString()
            != plan["score"].GetValue<string>()) throw new InvalidDataException("Stale score");
        var result = worker.Render(edited ?? basis,voices,Controls(voices.Length));
        cancel.ThrowIfCancellationRequested();
        var raw = MemoryMarshal.Cast<byte,float>(result.Samples).ToArray();
        if (result.Header.GetProperty("lead").GetInt32()!=lead || raw.Length!=grid.Length+lead
            || raw.Any(x=>!float.IsFinite(x))) throw new InvalidDataException("PCM clock");
        foreach (var phone in phrase.phones) {
            int Sample(double ms) => checked((int)(Math.Round(ms*48)-grid.Origin+lead));
            ApplyFades(raw,Sample(phone.positionMs),Sample(phone.endMs),
                phone.envelope,phone.attackEdited,phone.releaseEdited);
        }
        int rate = AudioSettings.SampleRate;
        long first = HostGrid.Output(grid.Origin-lead,rate);
        int length = checked((int)(HostGrid.Output(grid.Origin+grid.Length,rate)-first));
        var pcm = rate==48000 ? raw :
            NWaves.Operations.Operation.Resample(new DiscreteSignal(48000,raw),rate).Samples;
        if(Math.Abs(length-pcm.Length)>1) throw new InvalidDataException("Resample length");
        Array.Resize(ref pcm,length);
        var audio = grid.Audio(new JsonObject {
            ["rate"]=rate, ["origin"]=first, ["lead"]=HostGrid.Output(grid.Origin,rate)-first,
            ["native_lead"]=lead, ["native_samples"]=raw.Length
        },pcm,rate,lead);
        Renderers.ApplyDynamics(phrase,audio,rate);
        cancel.ThrowIfCancellationRequested();
        return audio;
    }
}
