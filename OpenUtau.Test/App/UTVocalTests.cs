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

namespace OpenUtau.Test.App;

[Collection("WorkspaceSession")]
public class UTVocalTests {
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
            Assert.All(UTVControls.ByName.Values,d=>Assert.True(renderer.SupportsExpression(d)));
            var note=new UNote();
            note.phonemeExpressions.Add(new UExpression(UTVControls.ByName["uvs"]){value=3,index=0});
            note.phonemeExpressions.Add(new UExpression(singer.VoiceSelector){value=1,index=0});
            Assert.Equal(3,UTVControls.From(note).Style);
            Assert.Equal(1,UTVControls.From(note).Voice);
        } finally { dir.Delete(true); }
    }
    sealed class ClassicStub : USinger {
        public ClassicStub(){found=true;}
        public override string Id=>"classic";
        public override string Name=>"classic";
        public override USingerType SingerType=>USingerType.Classic;
    }
}
