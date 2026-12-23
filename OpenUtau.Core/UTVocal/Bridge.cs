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

    public Bridge(SingerProcess worker, RenderPhrase phrase) {
        this.worker = worker;
        this.phrase = phrase;
        grid = new HostGrid(phrase);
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
        for(int i=0;i<notes.Length;i++) {
            var n=notes[i];
            var v=n.vocal;
            if (v.Style is 4 or 5)
                flags.Add(new {note=i,style=v.Style==4?"belt":"breathy",amount=0.75});
            float layer = v.Layer switch {1=>-0.75f,3=>0.75f,_=>0};
            effort.Add(Math.Clamp(layer+v.Effort/100f,-1,1));
            double start=grid.Score["notes"][i]["start"].GetValue<long>()/48d;
            double end=grid.Score["notes"][i]["end"].GetValue<long>()/48d;
            void Point(string key,float val) {
                if(!expressions.TryGetValue(key,out var list)) expressions[key]=list=new();
                list.Add([start,val/100d]);
                list.Add([end-Math.Min(4,(end-start)/2),val/100d]);
            }
            Point("pressure",v.Pressure); Point("gender",v.Gender);
            Point("tension",v.Tension); Point("breath",v.Breath);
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

    public Reply WithPitchEdits() {
        bool Take(int i) {
            if(i>=Preview.ticks.Length || !Preview.voiced[i]) return false;
            int k=Math.Clamp((int)Math.Round((Preview.ticks[i]+phrase.leading)/5d),0,phrase.pitches.Length-1);
            return Math.Abs(phrase.pitches[k]-phrase.pitchesBeforeDeviation[k])>0.01;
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

    public RenderResult Render(string[] voices, Reply? edited=null, CancellationToken cancel=default) {
        cancel.ThrowIfCancellationRequested();
        if (edited != null && edited.Header.GetProperty("trajectory").GetProperty("score").GetString()
            != plan["score"].GetValue<string>()) throw new InvalidDataException("Stale score");
        var result = worker.Render(edited ?? basis,voices,Controls(voices.Length));
        cancel.ThrowIfCancellationRequested();
        var raw = MemoryMarshal.Cast<byte,float>(result.Samples).ToArray();
        if (result.Header.GetProperty("lead").GetInt32()!=lead || raw.Length!=grid.Length+lead
            || raw.Any(x=>!float.IsFinite(x))) throw new InvalidDataException("PCM clock");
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
        if (phrase.dynamics!=null && rate!=44100) throw new NotSupportedException("Host DYN clock");
        Renderers.ApplyDynamics(phrase,audio);
        cancel.ThrowIfCancellationRequested();
        return audio;
    }
}
