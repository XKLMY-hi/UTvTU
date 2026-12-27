using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;

namespace OpenUtau.Core.UTVocal;

/// <summary>What the host can actually offer on a track. Keys are stable project IDs, not UI indices.</summary>
public sealed class UTVEngineCapabilities {
    public string Version { get; }
    public string DisplayName => "UTVocal " + Version;
    public int MaxVoices { get; }
    public int MaxPhraseSeconds { get; }
    public bool SupportsPitchPreview { get; }
    public IReadOnlyList<string> CurveKeys { get; }
    public IReadOnlyList<string> NoteKeys { get; }
    public IReadOnlyList<int> StyleIds { get; }
    public IReadOnlyList<int> LevelIds { get; }
    readonly Dictionary<int, int> levelAliases;
    public int DisplayLevel(int stored) => levelAliases.GetValueOrDefault(stored, stored);

    internal UTVEngineCapabilities(string version, int maxVoices, int maxPhraseSeconds, bool supportsPitchPreview,
            string[] curveKeys, string[] noteKeys, int[] styleIds, int[]? levelIds = null,
            params (int Stored, int Visible)[] aliases) {
        Version = version;
        MaxVoices = maxVoices;
        MaxPhraseSeconds = maxPhraseSeconds;
        SupportsPitchPreview = supportsPitchPreview;
        CurveKeys = Array.AsReadOnly(curveKeys);
        NoteKeys = Array.AsReadOnly(noteKeys);
        StyleIds = Array.AsReadOnly(styleIds);
        LevelIds = Array.AsReadOnly(levelIds ?? [0, 1, 2, 3]);
        levelAliases = aliases.ToDictionary(alias => alias.Stored, alias => alias.Visible);
    }
}

/// <summary>Locations refer to the immutable phrase snapshot. Check both index and project tick
/// against the currently open part before changing the selection.</summary>
public enum UTVProblemKind { NoteGroup, Duration, MissingVoice }
public sealed record UTVPhraseProblem(UTVProblemKind Kind, int NoteIndex, int ProjectTick, int Detail = 0);

/// <summary>File checks only. A successful protocol handshake is still required at synthesis time.</summary>
public sealed record UTVEngineStatus(bool IsBundled, string Device, string? RenderProblem, string? ConversionProblem) {
    public bool CanRender => RenderProblem == null;
    public bool CanConvert => ConversionProblem == null;
    public string? Problem => RenderProblem ?? ConversionProblem;
}

/// <summary>
/// Version boundary for the editor. Engine-specific model files, parameter bytes, clocks
/// and worker protocols do not cross into the workspace or mutate project notes.
/// </summary>
internal interface IUTVEngine {
    UTVEngineCapabilities Capabilities { get; }
    UTVEngineStatus Inspect();
    // Optional. The editor supplies no project data or voice bytes during model warm-up.
    Task PrepareAsync(CancellationToken token) => Task.CompletedTask;
    UTVPhraseProblem? InspectPhrase(RenderPhrase phrase);
    byte[] DecodeVoice(byte[] payload);
    byte[] EncodeVoice(byte[] parameters);
    Task<List<ExtractedVoice>> ExtractAsync(string source, VoiceGroup[] groups, Action<string> log, CancellationToken token);
    RenderResult Layout(RenderPhrase phrase);
    RenderResult Render(RenderPhrase phrase, CancellationToken token);
    RenderPitchResult Preview(RenderPhrase phrase, CancellationToken token);
}

/// <summary>Trusted built-ins only. Singer metadata can select a version but never a program or assembly.</summary>
public static class UTVEngines {
    static readonly IUTVEngine[] installed = [new UTVEngine21()];
    internal static IUTVEngine DefaultEngine => installed[0];
    public static UTVEngineCapabilities Default => DefaultEngine.Capabilities;
    public static IReadOnlyList<UTVEngineCapabilities> Available { get; } =
        Array.AsReadOnly(installed.Select(engine => engine.Capabilities).ToArray());

    internal static IUTVEngine Resolve(string version) =>
        installed.FirstOrDefault(engine => engine.Capabilities.Version == version)
            ?? throw new NotSupportedException($"Unsupported UTVocal engine version: {version}");

    public static UTVEngineStatus Inspect() => DefaultEngine.Inspect();
    public static UTVEngineStatus Inspect(string version) {
        var engine = installed.FirstOrDefault(candidate => candidate.Capabilities.Version == version);
        if (engine != null) return engine.Inspect();
        string problem = $"Unsupported UTVocal engine version: {version}";
        return new UTVEngineStatus(false, "", problem, problem);
    }
}
