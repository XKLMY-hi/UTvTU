using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.UTVocal;

public static class UTVRuntime {
    // Only local installation configuration may select executable code.
    static string Bundle => Path.Combine(AppContext.BaseDirectory, "UTVocal21");
    static bool Bundled => File.Exists(Path.Combine(Bundle, "engine", "python.exe"));
    public static string Root {
        get {
            if (Bundled) return Bundle;
            var config=Path.Combine(AppContext.BaseDirectory,"utvocal.home");
            var path=Environment.GetEnvironmentVariable("UTVOCAL_HOME") ??
                (File.Exists(config)?File.ReadAllText(config).Trim():null);
            if(string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                throw new InvalidOperationException("UTVocal 2.1: set UTVOCAL_HOME or install utvocal.home.");
            return path;
        }
    }
    public static string Python => Bundled ? Path.Combine(Bundle,"engine","python.exe") : Path.Combine(Root,".venv","Scripts","python.exe");
    public static string Script(string name) => Bundled ? Path.Combine(Bundle, name + ".py") : Path.Combine(Root,"private","gen2","editor","utvtu21",name+".py");
    static readonly object gate = new();
    static SingerProcess? process;
    static UTVRuntime() {
        AppDomain.CurrentDomain.ProcessExit += (_,_) => process?.Abort();
    }
    static SingerProcess Start() {
        string device=Bundled ? "cpu" : Environment.GetEnvironmentVariable("UTVOCAL_DEVICE")??"auto";
        if(device!="auto") return new SingerProcess(Python,Script("worker"),device);
        try { return new SingerProcess(Python,Script("worker"),"cuda"); }
        catch(Exception ex) {
            Serilog.Log.Warning(ex,"UTVocal CUDA unavailable, retrying CPU");
            return new SingerProcess(Python,Script("worker"),"cpu");
        }
    }
    internal static T Run<T>(RenderPhrase phrase,CancellationToken token,Func<Bridge,string[],T> work) {
        lock(gate) {
            token.ThrowIfCancellationRequested();
            var bank=(UTVSinger)phrase.singer;
            var worker=process??=Start();
            try {
                using var cancel=token.Register(worker.Abort);
                var voice=Array.ConvertAll(bank.Voices,x=>worker.Bind(x));
                var result=work(new Bridge(worker,phrase),voice);
                token.ThrowIfCancellationRequested();
                return result;
            } catch {
                process=null;
                worker.Dispose();
                token.ThrowIfCancellationRequested();
                throw;
            }
        }
    }
}

public sealed class UTVRenderer : IRenderer {
    public USingerType SingerType => USingerType.UTVocal;
    public bool SupportsRenderPitch => true;
    public bool SupportsExpression(UExpressionDescriptor d) =>
        d.abbr is "uvc" or Format.Ustx.DYN or Format.Ustx.PITD or Format.Ustx.TENC or Format.Ustx.GENC or Format.Ustx.BREC || UTVControls.ByName.ContainsKey(d.abbr);
    public override string ToString() => Renderers.UTVOCAL;
    public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer,URenderSettings settings) => [];
    public RenderResult Layout(RenderPhrase p) => new() {
        positionMs=p.positionMs,leadingMs=Math.Max(250,p.leadingMs),
        estimatedLengthMs=p.durationMs+Math.Max(250,p.leadingMs)
    };
    public Task<RenderResult> Render(RenderPhrase phrase,Render.Progress progress,int trackNo,
            CancellationTokenSource cancellation,bool isPreRender=false) {
        var token=cancellation.Token;
        return Task.Run(()=>{
            progress.Complete(0,"UTVocal 2.1");
            var audio=UTVRuntime.Run(phrase,token,(bridge,id)=>bridge.Render(id,bridge.WithPitchEdits(),token));
            var layout=Layout(phrase);
            Align(layout,audio,SignalChain.AudioSettings.SampleRate);
            progress.Complete(phrase.phones.Length,"UTVocal 2.1");
            return layout;
        },token);
    }
    // The host allocates a WaveSource at Layout time. It retains only samples after render.
    internal static void Align(RenderResult layout, RenderResult audio, int rate) {
        int pad=checked((int)Math.Round((audio.positionMs-audio.leadingMs-
            (layout.positionMs-layout.leadingMs))*rate/1000));
        if (pad < 0) throw new InvalidOperationException("UTVocal preutterance exceeds reserved time");
        layout.samples=new float[checked(pad+audio.samples.Length)];
        audio.samples.CopyTo(layout.samples,pad);
    }
    public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase) =>
        UTVRuntime.Run(phrase,CancellationToken.None,(b,_)=>b.Preview);
}
