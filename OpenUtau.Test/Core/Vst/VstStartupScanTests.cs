#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using OpenUtau.Core.Vst;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

public sealed class VstStartupScanTests : IDisposable {
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("utv-vst-start-");

    string Bundle(string name, string cid) {
        var resources = root.CreateSubdirectory(Path.Combine("vendor", name + ".vst3", "Contents", "Resources"));
        string info = Path.Combine(resources.FullName, "moduleinfo.json");
        File.WriteAllText(info, $$"""
            {"Classes":[{"Category":"Audio Module Class","CID":"{{cid}}","Name":"{{name}}","Sub Categories":["Fx"]},
                        {"Category":"Audio Module Class","CID":"{{cid}}1","Name":"Synth","Sub Categories":["Instrument"]}]}
            """);
        return info;
    }

    VstPluginRegistry.StartupIndex Scan(VstPluginRegistry.StartupIndex? last = null) =>
        VstPluginRegistry.BuildIndex(new[] { root.FullName, Path.Combine(root.FullName, "vendor") },
            last?.Entries.Values.AsEnumerable() ?? Array.Empty<VstPluginEntry>(),
            last?.Stamps ?? new Dictionary<string,string>(), CancellationToken.None);

    [Fact]
    public void NestedBundlesAreReusedRefreshedAndRemoved() {
        var info = Bundle("Echo", "1234");
        var first = Scan();
        Assert.Equal(1, first.Inspected);
        Assert.Equal(2, first.Entries.Count);
        var warm = Scan(first);
        Assert.Equal(0, warm.Inspected);
        Assert.Equal(1, warm.Reused);
        File.WriteAllText(info, File.ReadAllText(info).Replace("Echo", "Changed Echo"));
        Bundle("Chorus", "5678");
        var changed = Scan(warm);
        Assert.Equal(2, changed.Inspected);
        Assert.Equal(4, changed.Entries.Count);
        Assert.Contains(changed.Entries.Values, x => x.Name == "Changed Echo");
        Directory.Move(Path.Combine(root.FullName, "vendor", "Echo.vst3"), Path.Combine(root.FullName, "removed"));
        var removed = Scan(changed);
        Assert.Equal(2, removed.Entries.Count);
        Assert.Equal(1, removed.Reused);
    }

    [Fact]
    public void BrokenUpdateRetainsWorkingEntriesAndRetries() {
        var info = Bundle("Echo", "0123");
        var first = Scan();
        File.WriteAllText(info, "{}");
        var failed = Scan(first);
        Assert.Equal(1, failed.Failed);
        Assert.Equal(2, failed.Entries.Count);
        Assert.Equal(1, Scan(failed).Inspected);
    }

    [Fact]
    public void CancelStopsBeforeEnumeration() {
        Assert.Throws<OperationCanceledException>(() => VstPluginRegistry.BuildIndex(new[] { root.FullName },
            Array.Empty<VstPluginEntry>(), new Dictionary<string,string>(), new CancellationToken(true)));
    }

    public void Dispose() => root.Delete(true);
}
