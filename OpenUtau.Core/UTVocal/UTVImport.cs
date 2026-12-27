using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Collections.Generic;

namespace OpenUtau.Core.UTVocal;

public sealed record VoiceGroup(string Name,string Directory,string Prefix,string Suffix);

public enum VoiceGroupError { Count, Name, Duplicate }
public sealed record VoiceGroupIssue(VoiceGroupError Error, int Row);

public static class UTVImport {
    /// <summary>Returns a one-based row, shared by interactive validation and the import boundary.</summary>
    public static VoiceGroupIssue? CheckGroups(IReadOnlyList<VoiceGroup> groups, UTVEngineCapabilities capabilities) {
        if (groups.Count < 1 || groups.Count > capabilities.MaxVoices)
            return new VoiceGroupIssue(VoiceGroupError.Count, groups.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mappings = new HashSet<(string, string, string)>();
        for (int i = 0; i < groups.Count; ++i) {
            var group = groups[i];
            string name = group.Name.Trim();
            if (name.Length is 0 or > 80) return new VoiceGroupIssue(VoiceGroupError.Name, i + 1);
            string folder = group.Directory.Replace('/', '\\').TrimEnd('\\').ToUpperInvariant();
            if (!names.Add(name) || !mappings.Add((folder, group.Prefix, group.Suffix)))
                return new VoiceGroupIssue(VoiceGroupError.Duplicate, i + 1);
        }
        return null;
    }

    public static async Task<List<ExtractedVoice>> ExtractAsync(string source,VoiceGroup[] groups,
            Action<string> log,CancellationToken token) =>
        await ExtractAsync(UTVEngines.Default.Version, source, groups, log, token);

    public static Task<List<ExtractedVoice>> ExtractAsync(string version, string source, VoiceGroup[] groups,
            Action<string> log, CancellationToken token) {
        var engine = UTVEngines.Resolve(version);
        token.ThrowIfCancellationRequested();
        if (CheckGroups(groups, engine.Capabilities) is { } issue)
            throw new ArgumentException($"Invalid voice group {issue.Row}: {issue.Error}", nameof(groups));
        return engine.ExtractAsync(source, groups, log, token);
    }

    internal static async Task<List<ExtractedVoice>> Extract21Async(string source, VoiceGroup[] groups,
            Action<string> log, CancellationToken token) {
        var files = UTVRuntime.Files;
        if (files.Inspect().ConversionProblem is string problem) throw new InvalidOperationException(problem);
        token.ThrowIfCancellationRequested();
        var start=new ProcessStartInfo(files.Python) {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardInput=true,
            StandardOutputEncoding=Encoding.UTF8,StandardInputEncoding=new UTF8Encoding(false),
            ArgumentList={"-I","-B","-u","-X","utf8",files.Script("convert")}
        };
        using var child=Process.Start(start) ?? throw new IOException("UTVocal worker");
        void Stop() { try { if(!child.HasExited) child.Kill(true); } catch(InvalidOperationException){} }
        using var registration=token.Register(Stop);
        var result=new List<ExtractedVoice>();
        try {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new {root=source,groups},new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            child.StandardInput.Close();
            while (await child.StandardOutput.ReadLineAsync(token) is string line) {
                using var json=JsonDocument.Parse(line);
                var row=json.RootElement;
                if(row.TryGetProperty("log",out var msg)) log(msg.GetString()??"");
                else if (result.Count >= groups.Length)
                    throw new InvalidDataException("UTVocal converter returned extra voices.");
                else result.Add(new ExtractedVoice(groups[result.Count].Name,row.GetProperty("color").GetBytesFromBase64()));
            }
            await child.WaitForExitAsync(token);
            token.ThrowIfCancellationRequested();
            if(child.ExitCode!=0 || result.Count!=groups.Length) throw new IOException("UTVocal · "+child.ExitCode);
            return result;
        } catch (Exception) when (token.IsCancellationRequested) {
            throw new OperationCanceledException(token);
        } finally { Stop(); }
    }
}
