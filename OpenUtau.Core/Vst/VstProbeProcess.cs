using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace OpenUtau.Core.Vst {
    /// <summary>
    /// Launches vst_probe.exe in a subprocess so that VST DLL code crashes
    /// (DllMain / VSTPluginMain / AEffect access violations) don't bring down
    /// the main OpenUTAU process.  stdout JSON is parsed and returned.
    /// </summary>
    internal static class VstProbeProcess {
        private static string? _exePath;

        /// <summary>探针可执行文件路径（诊断与日志用；不含存在性判断）。</summary>
        public static string ExePath => GetExePath();

        /// <summary>
        /// 探针是否可用（W12）：缺 vst_probe.exe 时**单文件 .vst3** 与**老式 bundle 回退**都不可用
        /// —— 这是"环境问题"，必须能与"插件解析失败"区分开（否则会被当成"没有插件"）。
        /// </summary>
        public static bool IsAvailable => File.Exists(GetExePath());

        static string GetExePath() {
            if (_exePath != null && File.Exists(_exePath)) return _exePath;
            var dir = Path.GetDirectoryName(typeof(VstProbeProcess).Assembly.Location) ?? ".";
            // 1) 独立子目录（发布布局：self-contained vst_probe——与主程序运行时隔离，
            //    避免 framework-dependent 探针被同目录 hostfxr 干扰而无法启动）
            _exePath = Path.Combine(dir, "vst_probe", "vst_probe.exe");
            if (File.Exists(_exePath)) return _exePath;
            // 2) 顶层（旧发布布局）
            _exePath = Path.Combine(dir, "vst_probe.exe");
            if (File.Exists(_exePath)) return _exePath;
            // 3) runtimes/win-x64/native（dev layout）
            _exePath = Path.Combine(dir, "runtimes", "win-x64", "native", "vst_probe.exe");
            return _exePath;
        }

        // Drain both pipes before waiting for exit. A full pipe must not turn a
        // multi-class factory or a noisy plug-in into a false timeout.
        internal static async Task<string?> ReadBoundedAsync(TextReader source, CancellationToken token) {
            const int limit = VstProbeProtocol.MetadataLimit;
            var text = new StringBuilder();
            var chunk = new char[2048];
            bool overflow = false;
            while (true) {
                int count = await source.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false);
                if (count == 0) return overflow ? null : text.ToString();
                if (text.Length + count > limit) overflow = true;
                if (!overflow) text.Append(chunk, 0, count);
            }
        }

        // Only known codes cross the process boundary. Raw DLL output can contain
        // private paths, localized error messages or unrelated console text.
        internal static Vst3ScanIssue IdentifyFailure(string? output) {
            if (!string.IsNullOrWhiteSpace(output)) {
                try {
                    using var reply = JsonDocument.Parse(output);
                    if (reply.RootElement.ValueKind == JsonValueKind.Object &&
                        reply.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String) {
                        return error.GetString() switch {
                            "vst_probe failed" => Vst3ScanIssue.ModuleLoad,
                            "vst_bridge.dll not found" or "no vst_probe export" => Vst3ScanIssue.Bridge,
                            "file not found" => Vst3ScanIssue.FileAccess,
                            "metadata too large" => Vst3ScanIssue.TooLarge,
                            _ => Vst3ScanIssue.Interrupted,
                        };
                    }
                } catch (JsonException) { }
            }
            return Vst3ScanIssue.Interrupted;
        }

        static string? Run(string path, bool vst3, CancellationToken token, out Vst3ScanIssue issue) {
            issue = Vst3ScanIssue.Interrupted;
            token.ThrowIfCancellationRequested();
            if (!OS.IsWindows()) return null;
            var exe = GetExePath();
            if (!File.Exists(exe)) {
                Log.Warning("[VstProbe] exe not found: {Path}", exe);
                return null;
            }
            using var process = new Process {
                StartInfo = new ProcessStartInfo(exe) {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                },
            };
            if (vst3) {
                process.StartInfo.StandardOutputEncoding = Encoding.UTF8;
                process.StartInfo.ArgumentList.Add("--vst3");
            }
            process.StartInfo.ArgumentList.Add(path);
            // Some large VST3 samplers take several seconds just to return factory metadata.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(vst3 ? 15 : 5));
            if (!process.Start()) return null;
            try {
                var stdout = ReadBoundedAsync(process.StandardOutput, deadline.Token);
                var stderr = ReadBoundedAsync(process.StandardError, deadline.Token);
                Task.WhenAll(stdout, stderr, process.WaitForExitAsync(deadline.Token))
                    .WaitAsync(deadline.Token).GetAwaiter().GetResult();
                string? result = stdout.GetAwaiter().GetResult();
                if (result == null) {
                    issue = Vst3ScanIssue.TooLarge;
                    Log.Warning("[VstProbe] Oversized metadata from {Plugin}", path);
                    return null;
                }
                if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(result)) {
                    if (vst3) {
                        issue = IdentifyFailure(result);
                        Log.Warning("[VstProbe] {Plugin} returned {Issue} (exit {Code})", path, issue, process.ExitCode);
                    }
                    return null;
                }
                issue = Vst3ScanIssue.Metadata;
                return result;
            } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
                issue = Vst3ScanIssue.Timeout;
                Log.Warning("[VstProbe] Timed out probing {Plugin}", path);
                return null;
            } finally {
                if (!process.HasExited) {
                    try {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(1000);
                    } catch (Exception e) {
                        Log.Warning(e, "[VstProbe] Could not stop probe for {Plugin}", path);
                    }
                }
            }
        }

        public static VstPluginEntry? ProbeVst2(string dllPath, CancellationToken token = default) {
            try {
                var stdout = Run(dllPath, false, token, out _);
                if (stdout == null) return null;
                using var doc = JsonDocument.Parse(stdout);
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out _)) return null;

                string name = root.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (!root.TryGetProperty("isEffect", out var ie)) return null;
                bool isEffect = ie.GetBoolean();

                string dllName = Path.GetFileNameWithoutExtension(dllPath);
                string uid = VstPluginRegistry.BuildVst2Uid(dllName);
                return new VstPluginEntry {
                    Uid = uid, Name = name.Length > 0 ? name : dllName,
                    Vendor = "", Path = dllPath,
                    Type = VstPluginType.VST2,
                    SubCategories = new System.Collections.Generic.List<string>(),
                    IsEffect = isEffect,
                };
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                Log.Warning($"[VstProbe] Subprocess failed for '{dllPath}': {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Probe a single-file .vst3 DLL in a subprocess (delegates to
        /// vst_bridge.dll's vst_probe).  Returns the raw factory-metadata JSON
        /// (same format as the old in-process probe), or null on failure —
        /// a crashing plugin DLL only kills the subprocess, not OpenUTAU.
        /// </summary>
        public static string? ProbeVst3(string dllPath, CancellationToken token = default) =>
            ProbeVst3(dllPath, token, out _);

        internal static string? ProbeVst3(string dllPath, CancellationToken token, out Vst3ScanIssue issue) {
            issue = Vst3ScanIssue.Interrupted;
            try {
                var stdout = Run(dllPath, true, token, out issue);
                if (stdout == null) return null;
                using var doc = JsonDocument.Parse(stdout);
                if (doc.RootElement.TryGetProperty("error", out _)) return null;
                return stdout;
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                Log.Warning($"[VstProbe] Subprocess failed for '{dllPath}': {ex.Message}");
                return null;
            }
        }
    }
}
