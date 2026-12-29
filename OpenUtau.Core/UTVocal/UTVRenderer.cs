using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.UTVocal;

public sealed class UTVRenderer : IRenderer {
    public USingerType SingerType => USingerType.UTVocal;
    internal UTVEngineCapabilities Capabilities { get; }
    public UTVRenderer() : this(UTVEngines.Default) { }
    internal UTVRenderer(UTVEngineCapabilities capabilities) => Capabilities = capabilities;
    public bool SupportsRenderPitch => Capabilities.SupportsPitchPreview;
    public bool SupportsExpression(UExpressionDescriptor d) =>
        d.type == UExpressionType.Curve ? Capabilities.CurveKeys.Contains(d.abbr) : Capabilities.NoteKeys.Contains(d.abbr);
    public override string ToString() => Renderers.UTVOCAL;
    public UExpressionDescriptor[] GetSuggestedExpressions(USinger singer, URenderSettings settings) => [];

    static IUTVEngine Engine(RenderPhrase phrase) => (phrase.singer as UTVSinger)?.Engine
        ?? throw new InvalidOperationException("A UTVocal singer is required.");

    public RenderResult Layout(RenderPhrase phrase) => Engine(phrase).Layout(phrase);

    public Task<RenderResult> Render(RenderPhrase phrase, Render.Progress progress, int trackNo,
            CancellationTokenSource cancellation, bool isPreRender = false) {
        var token = cancellation.Token;
        return Task.Run(() => {
            var engine = Engine(phrase);
            progress.Complete(0, engine.Capabilities.DisplayName);
            var result = engine.Render(phrase, token);
            token.ThrowIfCancellationRequested();
            progress.Complete(phrase.phones.Length, engine.Capabilities.DisplayName);
            return result;
        }, token);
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
        LoadRenderedPitch(phrase, CancellationToken.None);
    public RenderPitchResult LoadRenderedPitch(RenderPhrase phrase, CancellationToken token) {
        var engine = Engine(phrase);
        if (!engine.Capabilities.SupportsPitchPreview)
            throw new NotSupportedException(engine.Capabilities.DisplayName + " does not provide pitch preview.");
        return engine.Preview(phrase, token);
    }
}
