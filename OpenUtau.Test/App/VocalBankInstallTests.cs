using System;
using System.IO;
using OpenUtau.App;
using OpenUtau.Core.UTVocal;
using Xunit;

namespace OpenUtau.Test.App;

public partial class UTVocalTests {
    internal static UTVSinger CreateWorkspaceBank(string folder) =>
        new(UTVSinger.Save(folder, "Sora", "Sky", "Voice", Pixel(), Pixel(),
            [new ExtractedVoice("Warm", Parameter(1))], false));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VocalInstallKeepsStableIdsOriginalBytesAndNeverOverwrites(bool protectedBank) {
        if (protectedBank && !OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("utv-install-");
        try {
            var source = UTVSinger.Save(folder.FullName, "Sora", "Sky", "Voice", Pixel(), Pixel(),
                [new ExtractedVoice("Warm", Parameter(1))], protectedBank);
            var library = Path.Combine(folder.FullName, "Singers");
            var file = UTVBankInstaller.Install(source, library);
            var discovered = Assert.Single(UTVSinger.Discover([library]));
            Assert.Equal("UTVocal/Sora.utvocal", discovered.Id);
            Assert.Equal("Sky", discovered.Name);
            Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(file));
            Assert.Equal(file, UTVBankInstaller.Install(file, library));
            Assert.Throws<IOException>(() => UTVBankInstaller.Install(source, library));
            var extra = Path.Combine(folder.FullName, "Extra");
            Assert.Throws<IOException>(() => UTVBankInstaller.Install(source, extra, [library, extra]));
            Assert.Equal(file, UTVBankInstaller.Install(file, extra, [library, extra]));
            Assert.False(Directory.Exists(extra));
            Assert.Single(Directory.GetFiles(library));
            Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(file));
        } finally {
            folder.Delete(true);
        }
    }

    [Fact]
    public void VocalInstallRejectsMalformedBanksBeforePublishingAndLeavesOriginalAlone() {
        var folder = Directory.CreateTempSubdirectory("utv-install-");
        try {
            var source = Path.Combine(folder.FullName, "bad.UTVOCAL");
            var library = Path.Combine(folder.FullName, "Singers");
            File.WriteAllText(source, "invalid");
            Assert.True(UTVBankInstaller.IsPackage(source));
            Assert.Contains("*.utvocal", FilePicker.ArchiveFiles.Patterns!);
            Assert.Throws<InvalidDataException>(() => UTVBankInstaller.Install(source, library));
            Assert.Empty(Directory.GetFiles(library));
            Assert.Equal("invalid", File.ReadAllText(source));
            Assert.Throws<InvalidDataException>(() => UTVBankInstaller.Install(source + ".zip", library));
        } finally {
            folder.Delete(true);
        }
    }
}
