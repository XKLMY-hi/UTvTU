using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.UTVocal;
using Xunit;

namespace OpenUtau.Test.App;

public partial class UTVocalTests(ITestOutputHelper measurement) {
    [Fact]
    public void InstalledRuntimeTakesPriorityAndDoesNotRequireDevelopmentFiles() {
        var directory = Directory.CreateTempSubdirectory("utv-install-");
        try {
            var app = directory.FullName;
            var dev = Path.Combine(app, "development");
            File.WriteAllText(Path.Combine(app, "utvocal.home"), dev);
            UTVRuntimeFiles Files(string home = null) => UTVRuntimeFiles.Resolve(app, home, "CUDA");
            Assert.Equal(dev, Files().Root);
            Assert.Equal(app, Files(app).Root);
            Assert.Throws<InvalidOperationException>(() => Files("relative"));
            Assert.Equal("cuda", Files().Device);
            Assert.False(Files().Inspect().CanRender);
            var bundle = Path.Combine(app, "UTVocal21");
            Directory.CreateDirectory(Path.Combine(bundle, "engine"));
            File.WriteAllBytes(Path.Combine(bundle, "engine", "python.exe"), []);
            var files = Files("relative");
            Assert.Equal("cpu", files.Device);
            Assert.True(files.Bundled);
            Assert.False(files.Inspect().CanRender);
            Assert.False(files.Inspect().CanConvert);
            File.WriteAllText(Path.Combine(bundle, "worker.py"), "");
            Assert.True(files.Inspect().CanRender);
            Assert.Contains("convert.py", files.Inspect().ConversionProblem);
            File.WriteAllText(Path.Combine(bundle, "convert.py"), "");
            Assert.True(files.Inspect().CanConvert);
            Assert.Null(files.Inspect().Problem);
        } finally { directory.Delete(true); }
    }

    static string FutureBank(DirectoryInfo directory) {
        var path = UTVSinger.Save(directory.FullName, "test", "test", "", Pixel(), Pixel(),
            [new ExtractedVoice("Soft", Parameter(1))], false);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update)) {
            var entry = zip.GetEntry("singer.json");
            BankInfo info;
            using (var input = entry.Open()) info = JsonSerializer.Deserialize<BankInfo>(input);
            entry.Delete();
            using var output = zip.CreateEntry("singer.json").Open();
            JsonSerializer.Serialize(output, info with { Version = "test" });
        }
        return path;
    }

    [Fact]
    public void MissingEngineNeverFallsBackToAnIncompatibleDecoder() {
        Assert.False(UTVEngines.Inspect("3.0").CanRender);
        Assert.False(UTVEngines.Inspect("3.0").CanConvert);
        var directory = Directory.CreateTempSubdirectory("utv-version-");
        try {
            var path = FutureBank(directory);
            Assert.Throws<NotSupportedException>(() => new UTVSinger(path));
            // This fake is confined to the test instance. It never registers in the application catalog.
            var fake = new TestEngine();
            var singer = new UTVSinger(path, version => {
                Assert.Equal("test", version);
                return fake;
            });
            Assert.Equal(new byte[] { 42 }, Assert.Single(singer.Voices));
            using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
            var phrase = OneNote(singer);
            var renderer = Assert.IsType<UTVRenderer>(phrase.renderer);
            Assert.Same(fake.Capabilities, renderer.Capabilities);
            Assert.True(renderer.SupportsExpression(UTVControls.ByName["uvt"]));
            Assert.False(renderer.SupportsExpression(UTVControls.ByName["uvs"]));
            var project = Ustx.Create();
            var track = project.tracks[0];
            track.Singer = singer;
            track.RendererSettings.Renderer = renderer;
            var extra = new UExpressionDescriptor("Track only", "trkx", 0, 100, 0);
            Assert.False(renderer.SupportsExpression(extra));
            extra.type = UExpressionType.Curve;
            track.TrackExpressions.Add(extra);
            var supported = track.GetSupportedExps(project);
            Assert.Same(extra, Assert.Single(supported, d => d.abbr == "trkx"));
            Assert.DoesNotContain(supported, d => d.abbr == "uvs");
            Assert.Equal(321, renderer.Layout(phrase).leadingMs);
            Assert.Equal(72f, Assert.Single(renderer.LoadRenderedPitch(phrase).tones));
        } finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VocalCurveLanesFollowTheTrackFromDrawingToSynthesis(bool overridesProject) {
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var directory = Directory.CreateTempSubdirectory("utv-track-curve-");
        try {
            var engine = new TestEngine();
            var singer = new UTVSinger(FutureBank(directory), _ => engine);
            var project = Ustx.Create();
            var track = project.tracks[0];
            if (overridesProject)
                project.expressions.Add("trkx", new("Global shape", "trkx", -5, 5, 0) { type = UExpressionType.Curve });
            var local = new UExpressionDescriptor("Local shape", "trkx", -40, 80, 13) { type = UExpressionType.Curve };
            track.TrackExpressions.Add(local);
            var baseline = OneNote(singer, existing: project);
            var part = Assert.IsType<UVoicePart>(Assert.Single(project.parts));
            Assert.Same(local, engine.Capabilities.CurveLanes(project, track).Last());
            Assert.All(Assert.Single(baseline.curves).Item2, v => Assert.Equal(13f, v));
            var stroke = new SetCurveCommand(project, part, "trkx", 90, 103, 0, 0);
            stroke.Execute();
            var line = Assert.Single(part.curves);
            Assert.Same(local, line.descriptor);
            Assert.Equal(80, line.Sample(90));
            var snapshot = OpenUtau.Core.Pipeline.PhraseSource.FromPart(project, track, part, 0);
            Assert.Equal(13, snapshot.CurveDefaults["trkx"]);
            var drawn = Assert.Single(snapshot.BuildPhrases());
            var samples = Assert.Single(drawn.curves);
            Assert.Equal("trkx", samples.Item1);
            Assert.Contains(80f, samples.Item2);
            Assert.NotEqual(baseline.hash, drawn.hash);
            Assert.False(stroke.CanMerge([stroke, new SetCurveCommand(project, part, "dyn", 90, 10, 0, 0)]));
            var merged = stroke.Merge([stroke]);
            merged.Unexecute();
            part.curves.Clear();
            merged.Execute();
            Assert.Same(local, Assert.Single(part.curves).descriptor);
            Assert.Equal(80, part.curves[0].Sample(90));
        } finally { directory.Delete(true); }
    }

    sealed class TestEngine(string version = "test") : IUTVEngine {
        public UTVEngineCapabilities Capabilities { get; init; } = new(version, 1, 60, true, ["dyn", "pitd", "trkx"], ["uvt"], [0]);
        public UTVEngineStatus Inspect() => new(false, "", null, null);
        public UTVPhraseProblem InspectPhrase(RenderPhrase phrase) => null;
        public byte[] DecodeVoice(byte[] payload) => [42];
        public byte[] EncodeVoice(byte[] parameters) => throw new NotSupportedException();
        public Task<List<ExtractedVoice>> ExtractAsync(string source, VoiceGroup[] groups, Action<string> log, CancellationToken token) =>
            throw new NotSupportedException();
        public RenderResult Layout(RenderPhrase phrase) => new() { leadingMs = 321, estimatedLengthMs = 821 };
        public RenderResult Render(RenderPhrase phrase, CancellationToken token) => new() { samples = [0.5f] };
        public Func<RenderPhrase, RenderPitchResult> PreviewPitch { get; init; }
        public RenderPitchResult Preview(RenderPhrase phrase, CancellationToken token) => PreviewPitch?.Invoke(phrase) ?? new() {
            tones = [72f], ticks = [100f], voiced = [true],
        };
    }

    internal static RenderPhrase OneNote(UTVSinger singer, int ticks = 480, int voice = 0,
            Action<UNote> change = null, UProject existing = null) {
        var project = existing ?? Ustx.Create();
        var track = project.tracks[0];
        track.Singer = singer;
        track.RendererSettings.Validate(track);
        var part = new UVoicePart { trackNo = 0, position = 480, Duration = Math.Max(ticks, 1920) };
        project.parts.Add(part);
        var note = project.CreateNote(60, 0, ticks);
        note.lyric = "あ";
        note.ExtendedDuration = ticks;
        // Simulate loading an existing project after switching to a bank with fewer voices.
        // The current bank's choice control would clamp the old index before the test begins.
        if (voice != 0) note.phonemeExpressions.Add(new UExpression("uvc") { value = voice, index = 0 });
        change?.Invoke(note);
        part.notes.Add(note);
        var phone = new UPhoneme { position = 0, phoneme = note.lyric, Parent = note };
        part.phonemes.Add(phone);
        phone.Validate(new ValidateOptions(), project, track, part, note);
        Assert.False(phone.Error);
        return Assert.Single(OpenUtau.Core.Pipeline.PhraseSource.FromPart(project, track, part, 0).BuildPhrases());
    }

    [Fact]
    public void CancellationAndUnsupportedLengthAreRejectedBeforeWorkerStartup() {
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var directory = Directory.CreateTempSubdirectory("utv-check-");
        try {
            var singer = new UTVSinger(UTVSinger.Save(directory.FullName, "test", "test", "", Pixel(), Pixel(),
                [new ExtractedVoice("Soft", Parameter(1))], false));
            var longPhrase = OneNote(singer, 60 * 2 * 480 + 480);
            var part = new UVoicePart();
            part.renderPhrases.Add(longPhrase);
            var issue = Assert.IsType<UTVPhraseProblem>(singer.FirstProblem(part));
            Assert.Equal((UTVProblemKind.Duration, 0, 480, 60), (issue.Kind, issue.NoteIndex, issue.ProjectTick, issue.Detail));
            Assert.Same(issue, singer.FirstProblem(part));
            part.renderPhrases[0] = OneNote(singer, 60 * 2 * 480);
            Assert.Null(singer.FirstProblem(part));
            part.renderPhrases[0] = OneNote(singer, voice: 4);
            issue = Assert.IsType<UTVPhraseProblem>(singer.FirstProblem(part));
            Assert.Equal((UTVProblemKind.MissingVoice, 5), (issue.Kind, issue.Detail));
            Assert.Throws<InvalidDataException>(() => new HostGrid(part.renderPhrases[0]));
            var renderer = new UTVRenderer();
            Assert.Throws<OperationCanceledException>(() => renderer.LoadRenderedPitch(longPhrase, new CancellationToken(true)));
            Assert.Throws<InvalidDataException>(() => renderer.LoadRenderedPitch(longPhrase));
        } finally { directory.Delete(true); }
    }

    [Fact]
    public async Task LocalModelPreviewsAndSingsOneSyllable() {
        var path = Environment.GetEnvironmentVariable("UTVOCAL_TEST_VOICE");
        if (string.IsNullOrWhiteSpace(path)) Assert.Skip("Set UTVOCAL_TEST_VOICE to a local .uv21 file for the model integration test.");
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var directory = Directory.CreateTempSubdirectory("utv-model-");
        try {
            var singer = new UTVSinger(UTVSinger.Save(directory.FullName, "test", "test", "", Pixel(), Pixel(),
                [new ExtractedVoice("Voice", File.ReadAllBytes(path))], false));
            var phrase = OneNote(singer);
            var renderer = Assert.IsType<UTVRenderer>(phrase.renderer);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => singer.PrepareAsync(new CancellationToken(true)));
            var watch = Stopwatch.StartNew();
            await Task.WhenAll(singer.PrepareAsync(cts.Token), singer.PrepareAsync(cts.Token));
            double prepareMs = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            var pitch = renderer.LoadRenderedPitch(phrase, cts.Token);
            var pitchMs = watch.Elapsed.TotalMilliseconds;
            Assert.Contains(true, pitch.voiced);
            Assert.Equal(pitch.ticks.Length, pitch.tones.Length);
            watch.Restart();
            var result = await renderer.Render(phrase, new Progress(phrase.phones.Length), 0, cts);
            var renderMs = watch.Elapsed.TotalMilliseconds;
            measurement.WriteLine(FormattableString.Invariant(
                $"UTVocal prepare={prepareMs:F2}ms preview={pitchMs:F2}ms synthesis={renderMs:F2}ms samples={result.samples.Length} peak={result.samples.Max(s => Math.Abs(s)):F5}"));
            Assert.All(result.samples, sample => Assert.True(float.IsFinite(sample)));
            Assert.Contains(result.samples, sample => Math.Abs(sample) > .0001f);
            Assert.Equal(renderer.Layout(phrase).leadingMs, result.leadingMs);
        } finally { directory.Delete(true); }
    }
}
