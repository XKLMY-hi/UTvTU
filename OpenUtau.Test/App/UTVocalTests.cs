using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using Avalonia.Headless.XUnit;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.UTVocal;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.App.Controls;
using Avalonia.VisualTree;
using Avalonia.Controls;

namespace OpenUtau.Test.App;

[Collection("WorkspaceSession")]
public partial class UTVocalTests {
    static byte[] Parameter(byte value) {
        byte[] data=new byte[6636];
        "UTVA\u0002\u0001"u8.CopyTo(data);
        data[20]=value;
        SHA256.HashData(data.AsSpan(0,6604)).CopyTo(data,6604);
        return data;
    }

    static byte[] Pixel()=>Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BankRoundTrip(bool protect) {
        if(protect && !OperatingSystem.IsWindows()) return;
        var dir=Directory.CreateTempSubdirectory("UTV-test-");
        try {
            var voices=new[]{new ExtractedVoice("Soft",Parameter(2)),new ExtractedVoice("Cute",Parameter(3))};
            string Save()=>UTVSinger.Save(dir.FullName,"原名","显示名","説明",Pixel(),Pixel(),voices,protect);
            var file=Save();
            Assert.Equal("原名.utvocal",Path.GetFileName(file));
            Assert.Throws<IOException>(()=>Save());
            var singer=Assert.IsType<UTVSinger>(Assert.Single(UTVSinger.Discover(new[]{dir.FullName})));
            Assert.True(singer.Found && singer.Loaded);
            Assert.Equal("显示名",singer.Name);
            Assert.Equal("説明",singer.OtherInfo);
            Assert.Equal(Pixel(),singer.LoadPortrait());
            Assert.Equal(Pixel(),singer.AvatarData);
            Assert.Equal(new[]{"Soft","Cute"},singer.VoiceSelector.options);
            Assert.Equal(voices[1].Data,singer.Voices[1]);
            using var archive=ZipFile.OpenRead(file);
            Assert.Equal(5,archive.Entries.Count);
            foreach(var v in singer.Info.Voices) {
                Assert.EndsWith(protect?".utx":".uts",v.Parameters);
                using var reader=new StreamReader(archive.GetEntry(v.Parameters)!.Open());
                Assert.Equal(!protect,reader.ReadToEnd().Contains("\"Color\""));
            }
        } finally { dir.Delete(true); }
    }

    [Fact]
    public void HostKeepsVowelOnTheNoteDespiteVariableLead() {
        var layout=new RenderResult{positionMs=0,leadingMs=250};
        var actual=new RenderResult{positionMs=0,leadingMs=4031*1000d/44100,samples=new float[224531]};
        actual.samples[4031]=1;
        UTVRenderer.Align(layout,actual,44100);
        Assert.Equal(231525,layout.samples.Length);
        Assert.Equal(1,layout.samples[11025]);
    }

    [Fact]
    public void InvalidVoiceDoesNotPublishPartialBank() {
        var dir=Directory.CreateTempSubdirectory("UTV-test-");
        try {
            var data=Parameter(1);
            data[7]++;
            Assert.Throws<InvalidDataException>(()=>UTVSinger.Save(dir.FullName,"sample","sample","",
                Pixel(),Pixel(),[new ExtractedVoice("v",data)],false));
            Assert.Empty(dir.GetFiles());
        } finally { dir.Delete(true); }
    }

    [AvaloniaFact]
    public void PickerAndControls() {
        var dir=Directory.CreateTempSubdirectory("UTV-test-");
        try {
            var singer=new UTVSinger(UTVSinger.Save(dir.FullName,"sample","sample","",Pixel(),Pixel(),
                [new ExtractedVoice("Soft",Parameter(1)),new ExtractedVoice("Cute",Parameter(2))],false));
            using var picker=new SingerPickerViewModel(null,()=>new USinger[]{singer,new ClassicStub()},[],[],()=>{});
            picker.SetTypeFilter(USingerType.UTVocal);
            Assert.True(Assert.Single(picker.Rows).IsUTV);
            Assert.Contains(picker.TypeFilters,x=>x.Label=="UTVocal");
            Assert.Equal("UTVOCAL",Renderers.GetDefaultRenderer(singer.SingerType));
            Assert.DoesNotContain("UTVOCAL",Renderers.GetSupportedRenderers(USingerType.Classic));
            var renderer=Assert.IsType<UTVRenderer>(Renderers.CreateRenderer("UTVOCAL"));
            Assert.All(UTVControls.ByName.Values, d =>
                Assert.Equal(d.abbr is not ("uvx" or "uvi"), renderer.SupportsExpression(d)));
            Assert.Equal(new[] { 0, 4, 5 }, singer.Capabilities.StyleIds);
            Assert.Equal(new[] { "dyn", "pitd", "tenc", "genc", "brec" }, singer.Capabilities.CurveKeys);
            var note=new UNote();
            note.phonemeExpressions.Add(new UExpression(UTVControls.ByName["uvs"]){value=3,index=0});
            note.phonemeExpressions.Add(new UExpression(singer.VoiceSelector){value=1,index=0});
            Assert.Equal(3,UTVControls.From(note).Style);
            Assert.Equal(1,UTVControls.From(note).Voice);
        } finally { dir.Delete(true); }
    }
    [Fact]
    public void CurvesAddToNotesAndClampAtBothEnds() {
        var renderer=new UTVRenderer();
        var project = Ustx.Create();
        foreach (var key in new[] { Ustx.DYN, Ustx.PITD, Ustx.TENC, Ustx.GENC, Ustx.BREC }) {
            var lane = project.expressions[key];
            Assert.Equal(UExpressionType.Curve, lane.type);
            Assert.True(renderer.SupportsExpression(lane), key);
            // A note field reusing the same string is not a supported curve.
            Assert.False(renderer.SupportsExpression(new UExpressionDescriptor(key, key, -100, 100, 0)));
        }
        Assert.Equal(.55,Bridge.Blend(30,[0,50],.5),6);
        Assert.Equal(1,Bridge.Blend(80,[0,50],12));
        Assert.Equal(-1,Bridge.Blend(-80,[-50,0],-1));
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void DynamicsClipExcessPreutteranceOnTheOutputClock(int rate) {
        var phrase=(RenderPhrase)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RenderPhrase));
        var project=Ustx.Create();
        project.timeAxis.BuildSegments(project);
        void Field(string name,object value)=>typeof(RenderPhrase).GetField(name)!.SetValue(phrase,value);
        Field("timeAxis",project.timeAxis);
        Field("leading",120);
        Field("dynamics",Enumerable.Repeat(.5f,25).Concat(Enumerable.Repeat(1f,64)).ToArray());
        var output=new RenderResult {leadingMs=10,samples=Enumerable.Repeat(1f,rate/10).ToArray()};
        Renderers.ApplyDynamics(phrase,output,rate);
        Assert.Equal(.5f,output.samples[0]);
        Assert.Equal(.5f,output.samples[rate/100],2);
        Assert.Equal(1f,output.samples[^1]);
    }

    [AvaloniaFact]
    public void VocalLanesDoNotOverwriteProjectShortcuts() {
        using var dispatcher=OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
        var before=DocManager.Inst.Project;
        var project=Ustx.Create();
        var window=new Window();
        try {
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            var selector=new ExpSelector {Index=2};
            using var vm=(ExpSelectorViewModel)selector.DataContext!;
            window.Content=selector;
            window.Show();
            var original=project.expSelectors.ToArray();
            var lanes = UTVEngines.Default.CurveLanes(project, project.tracks[0]).ToArray();
            vm.SetVocalLayout(true, lanes);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("tenc",vm.Abbr);
            Assert.Equal(5,vm.Descriptors.Count);
            var local = new UExpressionDescriptor("Local shape", "trkx", -40, 80, 13) { type = UExpressionType.Curve };
            project.tracks[0].TrackExpressions.Add(local);
            var schema = new UTVEngineCapabilities("test", 1, 60, false,
                ["dyn", "unavailable", "pitd", "trkx"], new string[0], []);
            vm.SetVocalLayout(true, schema.CurveLanes(project, project.tracks[0]).ToArray());
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Same(local, vm.Descriptor);
            Assert.Equal(3, vm.Descriptors.Count);
            vm.SetVocalLayout(false,[]);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(original[2],vm.Abbr);
            Assert.Equal(original,project.expSelectors);
        } finally {
            window.Close();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(before));
        }
    }

    [Theory]
    [InlineData(-96)]
    [InlineData(0)]
    [InlineData(240)]
    public void PhonemeOffsetsAndFadesReachTheRenderGrid(int offset) {
        using var dispatcher=OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
        var dir=Directory.CreateTempSubdirectory("UTV-grid-");
        try {
            var project=Ustx.Create();
            var track=project.tracks[0];
            track.Singer=new UTVSinger(UTVSinger.Save(dir.FullName,"test","test","",Pixel(),Pixel(),
                [new ExtractedVoice("Default",Parameter(1))],false));
            track.RendererSettings.Renderer=new UTVRenderer();
            var part=new UVoicePart {trackNo=0,position=480,Duration=1920};
            project.parts.Add(part);
            var note=project.CreateNote(60,0,480);
            note.lyric="a";
            note.ExtendedDuration=480;
            part.notes.Add(note);
            var phone=new UPhoneme {position=offset,phoneme="a",Parent=note,
                attackTimeDelta=45,releaseTimeDelta=15};
            part.phonemes.Add(phone);
            phone.Validate(new ValidateOptions(),project,track,part,note);
            Assert.False(phone.Error);
            var phrase=Assert.Single(OpenUtau.Core.Pipeline.PhraseSource.FromPart(project,track,part,0).BuildPhrases());
            var grid=new HostGrid(phrase);
            Assert.Equal((long)Math.Round(phone.PositionMs*48),grid.Origin);
            Assert.Equal(0L,grid.Score["notes"][0]["start"].GetValue<long>());
            Assert.Equal((long)Math.Round(phone.EndMs*48)-grid.Origin,grid.Score["notes"][0]["end"].GetValue<long>());
            var p=Assert.Single(phrase.phones);
            Assert.True(p.attackEdited && p.releaseEdited);
            var samples=Enumerable.Repeat(1f,grid.Length).ToArray();
            Bridge.ApplyFades(samples,0,samples.Length,p.envelope,false,false);
            Assert.True(samples.All(x=>x==1f));
            Bridge.ApplyFades(samples,0,samples.Length,p.envelope,p.attackEdited,p.releaseEdited);
            Assert.Equal(.5f,samples[1200],3);
            Assert.Equal(1f,samples[grid.Length/2]);
            Assert.Equal(.5f,samples[^1200],3);
        } finally { dir.Delete(true); }
    }

    sealed class Shell : Window,IWorkspaceToolHost {
        public readonly OpenUtau.App.Views.WorkspaceDialogHost Host=new();
        public void PresentTool(WorkspaceToolView tool)=>Host.Push(tool);
    }

    [AvaloniaFact]
    public void ConverterUsesWorkspaceAndClosesWithHost() {
        var shell=new Shell {Width=1000,Height=660};
        shell.Content=shell.Host;
        try {
            shell.Show();
            var converter=new UTVConvertDialog(new ClassicStub());
            var session=converter.ShowDialog(shell);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(shell.Host.IsBlocking);
            Assert.Same(shell,converter.WindowHost);
            Assert.Same(shell,TopLevel.GetTopLevel(converter));
            Assert.Contains(converter.GetVisualDescendants().OfType<Button>(),b=>b.Classes.Contains("primary"));
            shell.Host.CloseTop();
            Assert.True(session.IsCompletedSuccessfully && converter.IsClosed);
        } finally { shell.Close(); }
    }

    [AvaloniaFact]
    public void ConversionFormOffersSeparateImagesAndMapping() {
        var dialog=new UTVConvertDialog(new ClassicStub());
        try {
            dialog.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(2,dialog.GetVisualDescendants().OfType<Image>().Count());
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == UTVEngines.Default.DisplayName);
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<ComboBox>(), x => !x.IsEnabled && x.SelectedItem is "UTVocal 2.1");
            Assert.Contains(dialog.GetVisualDescendants().OfType<CheckBox>(),x=>x.IsChecked==false);
        } finally { dialog.Close(); }
    }

    [Fact]
    public void ReopenVoiceAndStyle() {
        using var dispatcher=OpenUtau.Test.TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel:true,installScheduler:false);
        var dir=Directory.CreateTempSubdirectory("UTV-project-");
        var singer=new UTVSinger(UTVSinger.Save(dir.FullName,Guid.NewGuid().ToString(),"sample","",Pixel(),Pixel(),
            [new ExtractedVoice("Soft",Parameter(1)),new ExtractedVoice("Cute",Parameter(2))],false));
        SingerManager.Inst.Singers.Add(singer.Id,singer);
        try {
            var p=OpenUtau.Core.Format.Ustx.Create();
            var track=p.tracks[0];
            track.Singer=singer;
            track.RendererSettings=new URenderSettings{renderer=Renderers.UTVOCAL};
            track.RendererSettings.Validate(track);
            var part=new UVoicePart{trackNo=0,Duration=1920};
            var note=p.CreateNote(60,0,480);
            var edit=new SetNotesSameExpressionCommand(p,track,part,[note],"uvt",65);
            edit.Execute();
            Assert.Equal(65,UTVControls.From(note).Tension);
            edit.Unexecute();
            Assert.Equal(0,UTVControls.From(note).Tension);
            edit.Execute();
            note.phonemeExpressions.Add(new UExpression(UTVControls.ByName["uvs"]){value=2,index=0});
            note.phonemeExpressions.Add(new UExpression(singer.VoiceSelector){value=1,index=0});
            part.notes.Add(note);
            p.parts.Add(part);
            string path=UtvProject.CreateCopy(Path.Combine(dir.FullName, "test"), p);
            var restored=UtvProject.OpenCopy(path);
            Assert.Equal(singer.Id,restored.tracks[0].Singer.Id);
            var result=UTVControls.From(Assert.Single(Assert.Single(restored.parts.OfType<UVoicePart>()).notes));
            Assert.Equal(65,result.Tension);
            Assert.Equal(2,result.Style);
            Assert.Equal(1,result.Voice);
            var manifest = UtvProject.CreateCopy(Path.Combine(dir.FullName, "native"), p);
            var native = UtvProject.OpenCopy(manifest);
            var reloaded = Assert.Single(Assert.Single(native.parts.OfType<UVoicePart>()).notes);
            Assert.Equal(result, UTVControls.From(reloaded));
            Assert.IsType<UTVSinger>(native.tracks[0].Singer);
        } finally {
            SingerManager.Inst.Singers.Remove(singer.Id);
            dir.Delete(true);
        }
    }
    sealed class ClassicStub : USinger {
        public ClassicStub(string location = null) { found = true; Location = location; }
        public override string Location { get; }
        public override string Id=>"classic";
        public override string Name=>"classic";
        public override USingerType SingerType=>USingerType.Classic;
    }
}
