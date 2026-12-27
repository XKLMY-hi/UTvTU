using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.UTVocal;

internal sealed class UTVEngine21 : IUTVEngine {
    // Persisted IDs 1..3, uvx and uvi remain readable but the 2.1 worker cannot synthesize them.
    public UTVEngineCapabilities Capabilities { get; } = new("2.1", 32, 60, true,
        [Format.Ustx.DYN, Format.Ustx.PITD, Format.Ustx.TENC, Format.Ustx.GENC, Format.Ustx.BREC],
        ["uvc", "uvs", "uvl", "uvt", "uve", "uvp", "uvg", "uvb"], [0, 4, 5],
        // Low / default / high. Legacy level 2 and the default both have zero effort offset.
        [1, 0, 3], (2, 0));

    public UTVEngineStatus Inspect() => UTVRuntime.Inspect();
    public Task PrepareAsync(CancellationToken token) => UTVRuntime.PrepareAsync(token);
    public UTVPhraseProblem? InspectPhrase(RenderPhrase phrase) => HostGrid.Inspect(phrase, out _, out _);

    sealed record Parameters(int Format, byte[] Color);
    public byte[] DecodeVoice(byte[] payload) {
        var data = JsonSerializer.Deserialize<Parameters>(payload);
        if (data is not { Format: 1, Color.Length: 6636 } || !data.Color.AsSpan().StartsWith("UTVA\u0002\u0001"u8)
            || !SHA256.HashData(data.Color.AsSpan(0, 6604)).AsSpan().SequenceEqual(data.Color.AsSpan(6604)))
            throw new InvalidDataException("Invalid UTVocal 2.1 parameters");
        return data.Color;
    }

    public byte[] EncodeVoice(byte[] parameters) => JsonSerializer.SerializeToUtf8Bytes(new Parameters(1, parameters));

    public Task<List<ExtractedVoice>> ExtractAsync(string source, VoiceGroup[] groups, Action<string> log, CancellationToken token) =>
        UTVImport.Extract21Async(source, groups, log, token);

    public RenderResult Layout(RenderPhrase phrase) => new() {
        positionMs = phrase.positionMs,
        leadingMs = Math.Max(250, phrase.leadingMs),
        estimatedLengthMs = phrase.durationMs + Math.Max(250, phrase.leadingMs),
    };

    public RenderResult Render(RenderPhrase phrase, CancellationToken token) {
        var audio = UTVRuntime.Run(phrase, token, (bridge, ids) => bridge.Render(ids, bridge.WithPitchEdits(), token));
        var layout = Layout(phrase);
        UTVRenderer.Align(layout, audio, SignalChain.AudioSettings.SampleRate);
        return layout;
    }

    public RenderPitchResult Preview(RenderPhrase phrase, CancellationToken token) =>
        UTVRuntime.Run(phrase, token, (bridge, _) => bridge.Preview, bindVoices: false);
}
