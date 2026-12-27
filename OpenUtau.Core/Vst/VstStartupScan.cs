using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core.Vst;

public enum Vst3ScanIssue { Metadata, ModuleLoad, Timeout, Interrupted, Bridge, FileAccess, TooLarge }

public partial class VstPluginRegistry {
    internal sealed record StartupIndex(Dictionary<string, VstPluginEntry> Entries,
        Dictionary<string, string> Stamps, int Inspected, int Reused, int Failed) {
        public required IReadOnlyDictionary<string, Vst3ScanIssue> Issues { get; init; }
        public string[] UnavailableVst3 => Issues.Keys.ToArray();
    }

    public IReadOnlyDictionary<string, Vst3ScanIssue> ScanIssues { get; private set; } =
        new Dictionary<string, Vst3ScanIssue>();
    public IReadOnlyList<string> UnavailableVst3 => ScanIssues.Keys.ToArray();
    const string UnavailablePrefix = "unavailable-v2:";

    // Both the automatic check and manual scan build a private index. Playback, track headers
    // and open plug-in pickers can keep reading the previous complete dictionary during a scan.
    readonly SemaphoreSlim scanGate = new(1, 1);

    static string[] SearchRoots() => DefaultVst3Paths.Concat(DefaultVst2Paths)
        .Concat(Preferences.Default.VstScanPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public void ScanAll() {
        if (!_scanned) ScanSynchronously(force: false);
    }

    public void Rescan() => ScanSynchronously(force: true);

    void ScanSynchronously(bool force) {
        if (!OperatingSystem.IsWindows()) return;
        scanGate.Wait();
        try {
            if (!force && _scanned) return;
            var timer = Stopwatch.StartNew();
            var stamps = new Dictionary<string, string>(Preferences.Default.VstScanStamps, StringComparer.OrdinalIgnoreCase);
            var result = BuildIndex(SearchRoots(), _entries.Values, stamps, CancellationToken.None, force);
            PublishIndex(result, stamps, timer, manual: true);
        } finally {
            scanGate.Release();
        }
    }

    public Task RefreshAtStartupAsync(CancellationToken token) => ScanAsync(false, token);
    public Task RescanAsync(CancellationToken token) => ScanAsync(true, token);

    async Task ScanAsync(bool force, CancellationToken token) {
        if (!OperatingSystem.IsWindows()) return;
        await scanGate.WaitAsync(token);
        try {
            var timer = Stopwatch.StartNew();
            var roots = SearchRoots();
            var previous = _entries.Values.ToArray();
            var stamps = new Dictionary<string, string>(Preferences.Default.VstScanStamps, StringComparer.OrdinalIgnoreCase);
            var result = await Task.Run(() => BuildIndex(roots, previous, stamps, token, force), token);
            token.ThrowIfCancellationRequested();
            PublishIndex(result, stamps, timer, manual: force);
        } finally {
            scanGate.Release();
        }
    }

    void PublishIndex(StartupIndex result, Dictionary<string, string> stamps, Stopwatch timer, bool manual) {
        int oldCount = Count;
        _entries = result.Entries;
        ScanIssues = result.Issues;
        _scanned = true;
        LastScanSummary = $"[VST] {(manual ? "Rescan" : "Startup")}: {Count} plugins ({EffectCount} effects, " +
            $"{Instruments.Count} instruments), {result.Inspected} inspected, {result.Reused} reused, " +
            $"{result.Failed} failed in {timer.ElapsedMilliseconds} ms" +
            (ProbeAvailable ? "" : $" | vst_probe missing: {ProbeExePath}");
        Log.Information(LastScanSummary);
        if (result.Inspected == 0 && stamps.Count == result.Stamps.Count &&
            oldCount == Count && result.Stamps.All(pair => stamps.GetValueOrDefault(pair.Key) == pair.Value))
            return;
        var prefs = Preferences.Default;
        prefs.VstCachedPlugins = result.Entries.Values.Select(ToCache).ToList();
        prefs.VstScanStamps = result.Stamps;
        Preferences.Save();
    }

    static string Stamp(string path) {
        var file = new FileInfo(path);
        return file.Exists ? $"{file.Length}:{file.LastWriteTimeUtc.Ticks}" : "-";
    }

    static string Fingerprint(FileSystemInfo candidate) {
        if (candidate is not DirectoryInfo) return Stamp(candidate.FullName);
        string contents = Path.Combine(candidate.FullName, "Contents");
        string info = Stamp(Path.Combine(contents, "Resources", "moduleinfo.json"));
        string? binary = FindInnerVst3Binary(contents);
        return $"bundle:{info}:{binary}:{(binary == null ? "-" : Stamp(binary))}";
    }

    static bool CachedFailure(string? cached, string stamp, out Vst3ScanIssue issue) {
        issue = Vst3ScanIssue.Metadata;
        if (string.IsNullOrEmpty(cached)) return false;
        string key = UnavailablePrefix + stamp;
        if (cached == key) return true; // Existing failures remain quarantined until a manual retry.
        return cached.StartsWith(key + "|", StringComparison.Ordinal) &&
            Enum.TryParse(cached.AsSpan(key.Length + 1), out issue) && Enum.IsDefined(issue);
    }

    internal static StartupIndex BuildIndex(IEnumerable<string> roots, IEnumerable<VstPluginEntry> previous,
        IReadOnlyDictionary<string, string> stamps, CancellationToken token, bool force = false,
        Func<string, string?>? probeVst3 = null) {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var old = previous.ToLookup(x => x.Path, comparer);
        var next = new Dictionary<string, VstPluginEntry>();
        var files = new Dictionary<string, string>(comparer);
        var visited = new HashSet<string>(comparer);
        var issues = new SortedDictionary<string, Vst3ScanIssue>(comparer);
        int inspected = 0, reused = 0, failed = 0;

        void Keep(string path) {
            foreach (var entry in old[path]) next[entry.Uid] = entry;
        }

        void Inspect(FileSystemInfo item) {
            string path = item.FullName;
            if (files.ContainsKey(path)) return;
            bool vst3 = item.Extension.Equals(".vst3", StringComparison.OrdinalIgnoreCase);
            try {
                string stamp = Fingerprint(item);
                // Older scans stamped even VST3s they skipped based on size. Revisit those
                // once. Keep current failures until an update or an explicit retry.
                if (!force && stamps.TryGetValue(path, out var cached)) {
                    if (cached == stamp && (!vst3 || old.Contains(path))) {
                        Keep(path);
                        files[path] = stamp;
                        reused++;
                        return;
                    }
                    if (vst3 && !old.Contains(path) && CachedFailure(cached, stamp, out var reason)) {
                        issues[path] = reason;
                        files[path] = cached;
                        reused++;
                        return;
                    }
                }
                inspected++;
                var issue = Vst3ScanIssue.Metadata;
                string? InspectModule(string binary) => VstProbeProcess.ProbeVst3(binary, token, out issue);
                var worker = new VstPluginRegistry(probeVst3 ?? InspectModule);
                if (item is DirectoryInfo) worker.ScanVst3Bundle(path);
                else if (vst3) worker.ScanVst3SingleFile(path);
                // A manual scan preserves the legacy metadata fallback for newly found VST2 files.
                else if (force && !old.Contains(path)) worker.ScanVst2Dll(path, token);
                else if (VstProbeProcess.ProbeVst2(path, token) is { } plugin)
                    worker._entries[plugin.Uid] = plugin;
                token.ThrowIfCancellationRequested();
                if (worker.Count == 0) {
                    // An unavailable probe must never replace a working registration.
                    failed++;
                    Keep(path);
                    if (vst3) issues[path] = issue;
                    // A missing bridge is an installation problem. Repairing the host
                    // must allow a new probe even when no plug-in file changed.
                    if (ProbeAvailable && !old.Contains(path) && issue != Vst3ScanIssue.Bridge)
                        files[path] = vst3 ? UnavailablePrefix + stamp + "|" + issue : stamp;
                    return;
                }
                foreach (var entry in worker._entries.Values) next[entry.Uid] = entry;
                files[path] = stamp;
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                failed++;
                Keep(path);
                if (vst3) issues[path] = ex is IOException or UnauthorizedAccessException
                    ? Vst3ScanIssue.FileAccess : Vst3ScanIssue.Metadata;
                Log.Warning(ex, "[VST] Could not inspect {Plugin}", path);
            }
        }

        var pending = new Stack<DirectoryInfo>();
        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r))) {
            try { pending.Push(new DirectoryInfo(root)); }
            catch (ArgumentException ex) { Log.Warning(ex, "[VST] Invalid search path {Path}", root); }
        }
        while (pending.TryPop(out var dir)) {
            token.ThrowIfCancellationRequested();
            if (!visited.Add(dir.FullName)) continue;
            try {
                foreach (var item in dir.EnumerateFileSystemInfos()) {
                    token.ThrowIfCancellationRequested();
                    if (item.Extension.Equals(".vst3", StringComparison.OrdinalIgnoreCase)) Inspect(item);
                    else if (item is DirectoryInfo child) {
                        if (!child.Attributes.HasFlag(FileAttributes.ReparsePoint)) pending.Push(child);
                    } else if (item.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)) Inspect(item);
                }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                // Missing standard folders are normal. Keep cached plugins on disconnected drives.
                string prefix = Path.TrimEndingDirectorySeparator(dir.FullName) + Path.DirectorySeparatorChar;
                foreach (var group in old.Where(g => g.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) {
                    Keep(group.Key);
                    if (stamps.TryGetValue(group.Key, out var stamp)) files[group.Key] = stamp;
                }
                if (ex is not DirectoryNotFoundException) Log.Warning(ex, "[VST] Cannot read {Path}", dir.FullName);
            }
        }
        return new StartupIndex(next, files, inspected, reused, failed) {
            Issues = issues,
        };
    }
}
