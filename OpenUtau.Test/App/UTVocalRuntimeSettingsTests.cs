using System;
using System.IO;
using OpenUtau.Core.UTVocal;
using Xunit;

namespace OpenUtau.Test.App;

public partial class UTVocalTests {
    [Fact]
    public void OverrideRequiresCompleteRuntimeAndCannotOverrideBundledOrEnvironment() {
        var directory = Directory.CreateTempSubdirectory("utv-runtime-");
        try {
            string app = directory.FullName;
            var settings = new UTVRuntimeSettings(Path.Combine(app, "settings"));
            const string version = "2.1";
            string home = Path.Combine(app, "运行时 A");
            string dev = Path.Combine(app, "local development");
            void FileAt(string file) {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllBytes(file, []);
            }
            UTVRuntimeFiles Files(string environment = null) =>
                UTVRuntimeFiles.Resolve(app, environment, null, () => settings.Read(version));
            File.WriteAllText(Path.Combine(app, "utvocal.home"), app);
            Assert.Equal(UTVRuntimeSource.Config, Files().Source);
            Assert.Throws<ArgumentException>(() => settings.Save(version, "relative"));
            Assert.Throws<NotSupportedException>(() => settings.Save("../3.0", home));
            Assert.Throws<DirectoryNotFoundException>(() => settings.Save(version, home));
            FileAt(Path.Combine(home, "engine", "python.exe"));
            FileAt(Path.Combine(home, "worker.py"));
            Assert.Throws<InvalidDataException>(() => settings.Save(version, home));
            Assert.Null(settings.Read(version));
            FileAt(Path.Combine(home, "convert.py"));
            settings.Save(version, home);
            Assert.Equal(UTVRuntimeSource.User, Files().Source);
            Assert.Equal(home, Files().Root);
            Assert.Equal("cpu", Files().Device);
            Assert.False(Files().Inspect().IsBundled);
            FileAt(Path.Combine(dev, ".venv", "Scripts", "python.exe"));
            string scripts = Path.Combine(dev, "private", "gen2", "editor", "utvtu21");
            FileAt(Path.Combine(scripts, "worker.py"));
            Assert.Throws<InvalidDataException>(() => settings.Save(version, dev));
            Assert.Equal(home, settings.Read(version));
            FileAt(Path.Combine(scripts, "convert.py"));
            settings.Save(version, dev);
            Assert.Equal(dev, Files().Root);
            Assert.Equal("auto", Files().Device);
            Assert.Equal(UTVRuntimeSource.Environment, Files(home).Source);
            FileAt(Path.Combine(app, "UTVocal21", "engine", "python.exe"));
            Assert.Equal(UTVRuntimeSource.Bundled, Files(home).Source);
            Assert.True(Files(home).Inspect().IsBundled);
            settings.Save(version, null);
            Assert.Null(settings.Read(version));
            Assert.Empty(Directory.GetFiles(Path.Combine(app, "settings"), "*", SearchOption.AllDirectories));
        } finally { directory.Delete(true); }
    }
}
