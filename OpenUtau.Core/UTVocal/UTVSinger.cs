using System;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Runtime.InteropServices;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.UTVocal;

public sealed record BankInfo(int Format, string Name, string Version, string Description,
    string Avatar, string Portrait, string Protection, string DefaultVoice, VoiceInfo[] Voices);
public sealed record VoiceInfo(string Id,string Name,string Parameters);
public sealed record ExtractedVoice(string Name,byte[] Data);

public sealed class UTVSinger : USinger {
    public override USingerType SingerType => USingerType.UTVocal;
    public override string Id => "UTVocal/" + Path.GetFileName(Package);
    public string Package { get; }
    public override string Location => Package;
    public override string BasePath => Path.GetDirectoryName(Package);
    public override string DefaultPhonemizer => typeof(DefaultPhonemizer).FullName;
    public override string Name => Info.Name;
    public override string Version => Info.Version;
    internal IUTVEngine Engine { get; }
    public UTVEngineCapabilities Capabilities => Engine.Capabilities;
    public System.Threading.Tasks.Task PrepareAsync(System.Threading.CancellationToken token = default) =>
        Engine.PrepareAsync(token);
    sealed record CheckedPhrase(UTVPhraseProblem? Problem);
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<Render.RenderPhrase, CheckedPhrase> checks = new();

    public UTVPhraseProblem? FirstProblem(UVoicePart part) {
        foreach (var phrase in part.GetRenderRequest().phrases) {
            // The previous bank can still have work in flight after a singer change.
            if (phrase.singer != this) continue;
            if (checks.GetValue(phrase, p => new CheckedPhrase(Engine.InspectPhrase(p))).Problem is { } issue)
                return issue;
        }
        return null;
    }

    public override string OtherInfo => Info.Description;
    public override byte[] AvatarData { get; }
    public override IList<USubbank> Subbanks => Array.Empty<USubbank>();
    public override IList<string> Errors => Array.Empty<string>();
    public override IList<string> SearchTerms => new[] { Name, "UTVocal" };
    public override bool TryGetOto(string alias, out UOto oto) {
        oto = UOto.OfDummy(alias);
        return !string.IsNullOrWhiteSpace(alias);
    }
    public BankInfo Info { get; }
    internal readonly byte[][] Voices;
    public UExpressionDescriptor VoiceSelector { get; }
    readonly Dictionary<string, UExpressionDescriptor> noteDescriptors;
    internal bool TryNoteParameter(string key, out UExpressionDescriptor descriptor) =>
        noteDescriptors.TryGetValue(key, out descriptor!);
    public override string Portrait => Package + "#portrait.png";
    public override float PortraitOpacity => 0.65f;
    public override int PortraitHeight => 600;
    readonly byte[] portrait;
    public override byte[] LoadPortrait() => portrait;
    internal readonly string Digest;

    static byte[] Read(ZipArchive zip, string name, int limit) {
        var e = zip.GetEntry(name) ?? throw new InvalidDataException(name);
        if (e.Length < 1 || e.Length > limit) throw new InvalidDataException(name);
        using var stream = e.Open();
        var bytes = new byte[(int)e.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException(name);
        return bytes;
    }
    public UTVSinger(string path) : this(path, UTVEngines.Resolve) { }

    internal UTVSinger(string path, Func<string, IUTVEngine> resolve) {
        Package = Path.GetFullPath(path);
        if (new FileInfo(path).Length > 18*1024*1024) throw new InvalidDataException("Oversized UTVocal package");
        using var zip = ZipFile.OpenRead(path);
        Info = JsonSerializer.Deserialize<BankInfo>(Read(zip,"singer.json",65536));
        if (Info is not {Format:1, Avatar:"avatar.png", Portrait:"portrait.png",
                Protection:"none" or "windows-user-v1", Voices.Length: >0}
            || string.IsNullOrWhiteSpace(Info.Version) || Info.Version.Length > 32
            || Info.Voices.Any(v => v == null)
            || string.IsNullOrWhiteSpace(Name) || Name.Length > 128 || OtherInfo == null ||
            zip.Entries.Count != 3+Info.Voices.Length || Info.DefaultVoice!=Info.Voices[0].Id ||
            Info.Voices.Select(v=>v.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=Info.Voices.Length)
            throw new InvalidDataException("Invalid UTVocal metadata");
        Engine = resolve(Info.Version);
        if (Engine.Capabilities.Version != Info.Version || Info.Voices.Length > Capabilities.MaxVoices)
            throw new InvalidDataException("UTVocal engine and voicebank do not match");
        AvatarData = Read(zip, Info.Avatar, 4*1024*1024);
        portrait = Read(zip, Info.Portrait, 12*1024*1024);
        foreach(var png in new[]{AvatarData,portrait}) {
            if (png.Length<24 || !png.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10}) ||
                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) is <1 or >4096 ||
                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) is <1 or >4096)
                throw new InvalidDataException("Expected PNG up to 4096 pixels");
        }
        Voices = Info.Voices.Select((v,i)=>{
            if(v.Id!=$"v{i:00}" || string.IsNullOrWhiteSpace(v.Name) || v.Name.Length>80 ||
                v.Parameters!="voices/"+v.Id+(Info.Protection=="none"?".uts":".utx"))
                throw new InvalidDataException("Invalid voice mapping");
            var raw=Read(zip,v.Parameters,65536);
            if (Info.Protection != "none") raw = LocalProtection.Transform(raw,false);
            return Engine.DecodeVoice(raw);
        }).ToArray();
        VoiceSelector=new UExpressionDescriptor("Voice","uvc",false,Info.Voices.Select(v=>v.Name).ToArray());
        noteDescriptors = Capabilities.NoteParameters.ToDictionary(p => p.Key, p => p.Bind(this), StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(System.Text.Encoding.UTF8.GetBytes(Version));
        foreach (var voice in Voices) {
            hash.AppendData(BitConverter.GetBytes(voice.Length));
            hash.AppendData(voice);
        }
        Digest = Convert.ToHexString(hash.GetHashAndReset());
        found = loaded = true;
    }

    public static string Target(string directory,string original) {
        var safe=string.Concat(original.Select(c=>Path.GetInvalidFileNameChars().Contains(c)?'_' : c)).Trim(' ','.');
        if(safe.Length==0) throw new ArgumentException("Missing singer name");
        return Path.Combine(directory,safe+".utvocal");
    }
    public static void CheckAvailable(string path) {
        if(File.Exists(path)) throw new IOException("Already exists: "+path);
    }

    public static string Save(string directory,string original,string name,string description,
            byte[] avatar,byte[] portrait,IReadOnlyList<ExtractedVoice> voices,bool encrypted, string? version = null) {
        var engine = version == null ? UTVEngines.DefaultEngine : UTVEngines.Resolve(version);
        string target = Target(directory,original);
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Missing singer name");
        Directory.CreateDirectory(directory);
        CheckAvailable(target);
        if(voices.Count < 1 || voices.Count > engine.Capabilities.MaxVoices) throw new ArgumentOutOfRangeException(nameof(voices));
        var info = new BankInfo(1,name.Trim(),engine.Capabilities.Version,description,"avatar.png","portrait.png",
            encrypted?"windows-user-v1":"none","v00",voices.Select((v,i)=>
                new VoiceInfo($"v{i:00}",v.Name.Trim(),$"voices/v{i:00}."+(encrypted?"utx":"uts"))).ToArray());
        var tmp = Path.Combine(directory,Guid.NewGuid().ToString("N")+".tmp");
        try {
            using (var z = ZipFile.Open(tmp,ZipArchiveMode.Create)) {
                void Write(string key,byte[] data) {
                    using var s = z.CreateEntry(key).Open();
                    s.Write(data);
                }
                Write("singer.json",JsonSerializer.SerializeToUtf8Bytes(info,new JsonSerializerOptions {
                    WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }));
                Write(info.Avatar,avatar);
                Write(info.Portrait,portrait);
                for(int i=0;i<voices.Count;i++) {
                    var raw=engine.EncodeVoice(voices[i].Data);
                    Write(info.Voices[i].Parameters, encrypted ? LocalProtection.Transform(raw,true) : raw);
                }
            }
            _ = new UTVSinger(tmp);
            File.Move(tmp,target,false);
            return target;
        } finally { File.Delete(tmp); }
    }

    public static IEnumerable<USinger> Discover(IEnumerable<string> roots) {
        foreach (var dir in roots.Distinct(StringComparer.OrdinalIgnoreCase)) {
            string[] paths;
            try { paths=Directory.GetFiles(dir,"*.utvocal"); }
            catch(Exception ex) { Log.Warning(ex,"Cannot enumerate UTVocal banks"); continue; }
            foreach (var file in paths) {
                UTVSinger bank;
                try { bank=new UTVSinger(file); }
                catch(Exception ex) { Log.Warning(ex,"Cannot load {File}",file); continue; }
                yield return bank;
            }
        }
    }
}

internal static class LocalProtection {
    [StructLayout(LayoutKind.Sequential)]
    struct Blob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll",SetLastError=true)]
    static extern bool CryptProtectData(ref Blob data,IntPtr desc,IntPtr entropy,IntPtr reserved,IntPtr prompt,int flags,out Blob output);
    [DllImport("crypt32.dll",SetLastError=true)]
    static extern bool CryptUnprotectData(ref Blob data,IntPtr desc,IntPtr entropy,IntPtr reserved,IntPtr prompt,int flags,out Blob output);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr data);
    internal static byte[] Transform(byte[] data,bool encrypt) {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var pin = GCHandle.Alloc(data,GCHandleType.Pinned);
        try {
            var input=new Blob { Size=data.Length,Data=pin.AddrOfPinnedObject() };
            Blob output;
            bool ok=encrypt ? CryptProtectData(ref input,0,0,0,0,1,out output)
                : CryptUnprotectData(ref input,0,0,0,0,1,out output);
            if(!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try {
                var result=new byte[output.Size];
                Marshal.Copy(output.Data,result,0,result.Length);
                return result;
            } finally { LocalFree(output.Data); }
        } finally { pin.Free(); }
    }
}
