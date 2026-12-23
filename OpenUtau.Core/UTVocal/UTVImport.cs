using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Collections.Generic;
using System.Linq;

namespace OpenUtau.Core.UTVocal;

public sealed record VoiceGroup(string Name,string Directory,string Prefix,string Suffix);

public static class UTVImport {
    public static async Task<List<ExtractedVoice>> ExtractAsync(string source,VoiceGroup[] groups,
            Action<string> log,CancellationToken token) {
        if (groups.Length is <1 or >32 || groups.Any(g=>string.IsNullOrWhiteSpace(g.Name))
            || groups.Select(g=>g.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=groups.Length
            || groups.DistinctBy(g=>(g.Directory,g.Prefix,g.Suffix)).Count()!=groups.Length)
            throw new ArgumentException("Invalid voice groups");
        var start=new ProcessStartInfo(UTVRuntime.Python) {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardInput=true,
            StandardOutputEncoding=Encoding.UTF8,StandardInputEncoding=new UTF8Encoding(false),
            ArgumentList={"-I","-B","-u","-X","utf8",UTVRuntime.Script("convert")}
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
                else result.Add(new ExtractedVoice(groups[result.Count].Name,row.GetProperty("color").GetBytesFromBase64()));
            }
            await child.WaitForExitAsync(token);
            token.ThrowIfCancellationRequested();
            if(child.ExitCode!=0 || result.Count!=groups.Length) throw new IOException("UTVocal · "+child.ExitCode);
            return result;
        } finally { Stop(); }
    }
}
