#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
    public void ConfiguredSingleFileSynthIsProbedOnce() {
        var source = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH");
        var uid = Environment.GetEnvironmentVariable("UTVTU_TEST_SYNTH_UID");
        if (!File.Exists(source) || string.IsNullOrEmpty(uid))
            Assert.Skip("Configure a single-file VST3 instrument and class ID.");
        var vendor = root.CreateSubdirectory("vendor");
        File.Copy(source, Path.Combine(vendor.FullName, Path.GetFileName(source)));
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var first = Scan();
        long cold = timer.ElapsedMilliseconds;
        Assert.Equal(1, first.Inspected);
        Assert.True(first.Entries.ContainsKey(uid));
        timer.Restart();
        var second = Scan(first);
        Console.WriteLine($"VST startup: cold {cold} ms, warm {timer.Elapsed.TotalMilliseconds:F2} ms");
        Assert.Equal(0, second.Inspected);
        Assert.Equal(1, second.Reused);
        Assert.Same(first.Entries[uid], second.Entries[uid]);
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
    public void ExplicitScanRefreshesNestedPluginsWithoutInvalidatingReadersOrWarmStamps() {
        var info = Bundle("Echo", "abcd");
        var first = Scan();
        var entries = first.Entries.Values;
        var timestamp = File.GetLastWriteTimeUtc(info);
        File.WriteAllText(info, File.ReadAllText(info).Replace("Echo", "Room"));
        File.SetLastWriteTimeUtc(info, timestamp);
        var refresh = VstPluginRegistry.BuildIndex([root.FullName], entries, first.Stamps,
            CancellationToken.None, force: true);
        Assert.Equal(1, refresh.Inspected);
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, plugin => plugin.Name == "Echo");
        Assert.Contains(refresh.Entries.Values, plugin => plugin.Name == "Room");
        Assert.Equal(0, Scan(refresh).Inspected);
        File.WriteAllText(info, "{}");
        var failed = VstPluginRegistry.BuildIndex([root.FullName], refresh.Entries.Values, refresh.Stamps,
            CancellationToken.None, force: true);
        Assert.Equal(1, failed.Failed);
        Assert.Contains(failed.Entries.Values, plugin => plugin.Name == "Room");
        Assert.Equal(1, Scan(failed).Inspected);
    }

    [Fact]
    public void BigSamplersSkippedByOldScansAreRetriedOnceAndCachedByClass() {
        string path = Path.Combine(root.FullName, "Sampler.vst3");
        using (var file = File.Create(path)) file.SetLength(101L * 1024 * 1024);
        var info = new FileInfo(path);
        var stamps = new Dictionary<string, string> { [path] = $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" };
        int probes = 0;
        string Probe(string candidate) {
            probes++;
            Assert.Equal(path, candidate);
            return """
                {"classes":[{"category":"Audio Module Class","cid":"ABCD","name":"Keys","subs":["Instrument"]},
                            {"category":"Audio Module Class","cid":"EF01","name":"Room","subs":["Fx"]}]}
                """;
        }
        var first = VstPluginRegistry.BuildIndex([root.FullName], [], stamps, default, probeVst3: Probe);
        Assert.Equal(1, probes);
        Assert.Equal(VstPluginRole.Instrument, first.Entries["vst3:abcd"].Role);
        Assert.True(first.Entries["vst3:ef01"].IsEffect);
        Assert.Empty(first.UnavailableVst3);
        var warm = Scan(first);
        Assert.Equal(0, warm.Inspected);
        Assert.Equal(2, warm.Entries.Count);
        var failed = VstPluginRegistry.BuildIndex([root.FullName], first.Entries.Values, first.Stamps,
            default, force: true, probeVst3: _ => null);
        Assert.Equal(path, Assert.Single(failed.UnavailableVst3));
        Assert.Equal(2, failed.Entries.Count);
    }

    [Fact]
    public void UnavailablePluginsRemainVisibleAndCanBeRetriedWithoutAnUpdate() {
        string path = Path.Combine(root.FullName, "Broken.vst3");
        File.WriteAllText(path, "plugin");
        var failed = VstPluginRegistry.BuildIndex([root.FullName], [], new Dictionary<string,string>(),
            default, probeVst3: _ => null);
        Assert.Equal(path, Assert.Single(failed.UnavailableVst3));
        Assert.Empty(failed.Entries);
        if (VstPluginRegistry.ProbeAvailable) {
            var next = Scan(failed);
            Assert.Equal(0, next.Inspected);
            Assert.Equal(path, Assert.Single(next.UnavailableVst3));
        }
        var restored = VstPluginRegistry.BuildIndex([root.FullName], [], failed.Stamps, default,
            force: true, probeVst3: _ => """
                {"classes":[{"category":"Audio Module Class","cid":"ABCD","name":"Keys","subs":["Instrument"]}]}
                """);
        Assert.Empty(restored.UnavailableVst3);
        Assert.Equal("Keys", Assert.Single(restored.Entries.Values).Name);
    }

    [Theory]
    [InlineData("""{"error":"vst_probe failed"}""", Vst3ScanIssue.ModuleLoad)]
    [InlineData("""{"error":"no vst_probe export"}""", Vst3ScanIssue.Bridge)]
    [InlineData("""{"error":"vst_bridge.dll not found"}""", Vst3ScanIssue.Bridge)]
    [InlineData("""{"error":"file not found"}""", Vst3ScanIssue.FileAccess)]
    [InlineData("""{"error":"metadata too large"}""", Vst3ScanIssue.TooLarge)]
    [InlineData("""{"error":"private plugin output"}""", Vst3ScanIssue.Interrupted)]
    [InlineData("partial JSON", Vst3ScanIssue.Interrupted)]
    [InlineData(null, Vst3ScanIssue.Interrupted)]
    public void FailureDetailsUseOnlyRecognizedCodes(string? reply, Vst3ScanIssue issue) =>
        Assert.Equal(issue, VstProbeProcess.IdentifyFailure(reply));

    [Fact]
    public void FailedModuleLoadSurvivesCachedStartupAndLegacyFailuresStayIsolated() {
        if (!OperatingSystem.IsWindows()) return;
        string path = Path.Combine(root.FullName, "测试音源.vst3");
        File.WriteAllText(path, "invalid VST3");
        var first = Scan();
        Assert.Equal(Vst3ScanIssue.ModuleLoad, first.Issues[path]);
        var warm = Scan(first);
        Assert.Equal(0, warm.Inspected);
        Assert.Equal(Vst3ScanIssue.ModuleLoad, warm.Issues[path]);
        string code = first.Stamps[path];
        first.Stamps[path] = code[..code.LastIndexOf('|')];
        var legacy = Scan(first);
        Assert.Equal(0, legacy.Inspected);
        Assert.Equal(Vst3ScanIssue.Metadata, legacy.Issues[path]);
        first.Stamps[path] += "|Timeout";
        var slow = Scan(first);
        Assert.Equal(0, slow.Inspected);
        Assert.Equal(Vst3ScanIssue.Timeout, slow.Issues[path]);
        File.AppendAllText(path, " changed");
        Assert.Equal(1, Scan(slow).Inspected);
    }

    [Fact]
    public async Task MultiClassMetadataPreservesTheLastInstrumentAndUnicodeNames() {
        string path = Path.Combine(root.FullName, "Collection.vst3");
        File.WriteAllText(path, "factory");
        var data = System.Text.Json.JsonSerializer.Serialize(new {
            classes = Enumerable.Range(0, 160).Select(i => new {
                category = "Audio Module Class", cid = i.ToString("X32"), name = "乐器 " + i,
                subs = new[] { "Instrument" },
            }),
        }, new System.Text.Json.JsonSerializerOptions {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
        });
        Assert.Contains("乐器", data);
        Assert.InRange(data.Length, 8193, 65536);
        var buffer = VstProbeProtocol.CreateBuffer();
        System.Text.Encoding.UTF8.GetBytes(data).CopyTo(buffer, 0);
        using var pipe = new MemoryStream();
        Assert.True(VstProbeProtocol.TryWriteMetadata(buffer, pipe));
        pipe.Position = 0;
        using var input = new StreamReader(pipe);
        var reply = await VstProbeProcess.ReadBoundedAsync(input, default);
        var result = VstPluginRegistry.BuildIndex([root.FullName], [], new Dictionary<string,string>(),
            default, probeVst3: _ => reply);
        Assert.Empty(result.Issues);
        Assert.Equal(160, result.Entries.Count);
        Assert.Equal("乐器 159", result.Entries[$"vst3:{159:x32}"].Name);
    }

    [Fact]
    public async Task ProbeDrainsPipesButNeverAcceptsOversizedResults() {
        var native = VstProbeProtocol.CreateBuffer();
        Array.Fill(native, (byte)'a', 0, 65536);
        using var pipe = new MemoryStream();
        Assert.True(VstProbeProtocol.TryWriteMetadata(native, pipe));
        Assert.Equal(65536L, pipe.Length);
        native[65536] = (byte)'x'; // An overlong reply ends in the sentinel byte.
        Assert.False(VstProbeProtocol.TryWriteMetadata(native, pipe));
        Assert.Equal(65536L, pipe.Length);
        string large = new string('a', 65536);
        using var good = new StringReader(large);
        Assert.Equal(large, await VstProbeProcess.ReadBoundedAsync(good, default));
        using var oversized = new StringReader(large + "x" + large);
        Assert.Null(await VstProbeProcess.ReadBoundedAsync(oversized, default));
        Assert.Equal(-1, oversized.Peek());
    }

    [Fact]
    public void ClosingDuringTheLastProbeDoesNotPublishItsIndex() {
        using var stop = new CancellationTokenSource();
        File.WriteAllText(Path.Combine(root.FullName, "Synth.vst3"), "plugin");
        Assert.Throws<OperationCanceledException>(() =>
            VstPluginRegistry.BuildIndex([root.FullName], [], new Dictionary<string,string>(), stop.Token,
                probeVst3: _ => { stop.Cancel(); return null; }));
        Assert.Throws<OperationCanceledException>(() => VstProbeProcess.ProbeVst3("unused", stop.Token));
    }

    [Fact]
    public void CancelStopsBeforeEnumeration() {
        Assert.Throws<OperationCanceledException>(() => VstPluginRegistry.BuildIndex(new[] { root.FullName },
            Array.Empty<VstPluginEntry>(), new Dictionary<string,string>(), new CancellationToken(true)));
    }

    public void Dispose() => root.Delete(true);
}
