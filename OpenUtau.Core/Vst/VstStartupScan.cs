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

public partial class VstPluginRegistry {
    internal sealed record StartupIndex(Dictionary<string, VstPluginEntry> Entries,
        Dictionary<string, string> Stamps, int Inspected, int Reused, int Failed);

    // Runs before the editor owns the registry. Never publish a partially scanned dictionary.
    public async Task RefreshAtStartupAsync(CancellationToken token) {
        if (!OperatingSystem.IsWindows()) return;
        var timer = Stopwatch.StartNew();
        var prefs = Preferences.Default;
        var roots = DefaultVst3Paths.Concat(DefaultVst2Paths).Concat(prefs.VstScanPaths)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var previous = _entries.Values.ToArray();
        var stamps = new Dictionary<string, string>(prefs.VstScanStamps, StringComparer.OrdinalIgnoreCase);
        var result = await Task.Run(() => BuildIndex(roots, previous, stamps, token), token);
        token.ThrowIfCancellationRequested();
        _entries = result.Entries;
        _scanned = true;
        LastScanSummary = $"[VST] Startup: {Count} plugins, {result.Inspected} inspected, " +
            $"{result.Reused} reused, {result.Failed} failed in {timer.ElapsedMilliseconds} ms";
        Log.Information(LastScanSummary);
        if (result.Inspected == 0 && stamps.Count == result.Stamps.Count &&
            previous.Length == Count && result.Stamps.All(pair => stamps.GetValueOrDefault(pair.Key) == pair.Value))
            return;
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

    internal static StartupIndex BuildIndex(IEnumerable<string> roots, IEnumerable<VstPluginEntry> previous,
        IReadOnlyDictionary<string, string> stamps, CancellationToken token) {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var old = previous.ToLookup(x => x.Path, comparer);
        var next = new Dictionary<string, VstPluginEntry>();
        var files = new Dictionary<string, string>(comparer);
        var visited = new HashSet<string>(comparer);
        int inspected = 0, reused = 0, failed = 0;

        void Keep(string path) {
            foreach (var entry in old[path]) next[entry.Uid] = entry;
        }

        void Inspect(FileSystemInfo item) {
            string path = item.FullName;
            if (files.ContainsKey(path)) return;
            try {
                string stamp = Fingerprint(item);
                if (stamps.TryGetValue(path, out var cached) && cached == stamp) {
                    Keep(path);
                    files[path] = stamp;
                    reused++;
                    return;
                }
                inspected++;
                var worker = new VstPluginRegistry(new Dictionary<string, VstPluginEntry>());
                if (item is DirectoryInfo) worker.ScanVst3Bundle(path);
                else if (item.Extension.Equals(".vst3", StringComparison.OrdinalIgnoreCase))
                    worker.ScanVst3SingleFile(path);
                else if (VstProbeProcess.ProbeVst2(path) is { } plugin)
                    worker._entries[plugin.Uid] = plugin;
                if (worker.Count == 0) {
                    // An unavailable probe must never replace a working registration.
                    failed++;
                    Keep(path);
                    if (ProbeAvailable && !old.Contains(path)) files[path] = stamp;
                    return;
                }
                foreach (var entry in worker._entries.Values) next[entry.Uid] = entry;
                files[path] = stamp;
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                failed++;
                Keep(path);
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
        return new StartupIndex(next, files, inspected, reused, failed);
    }
}
