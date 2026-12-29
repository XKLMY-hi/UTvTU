using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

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
    public IReadOnlyList<UTVNoteParameter> NoteParameters { get; }
    public IReadOnlyList<int> StyleIds { get; }
    public IReadOnlyList<int> LevelIds { get; }
    readonly Dictionary<int, int> levelAliases;
    public int DisplayLevel(int stored) => levelAliases.GetValueOrDefault(stored, stored);

    // The 2.1 bridge has a fixed binary record. Adapters that supply their own descriptors
    // use a compact snapshot of exactly the inputs they declared, in declaration order.
    internal bool FixedNoteLayout { get; }

    internal UTVEngineCapabilities(string version, int maxVoices, int maxPhraseSeconds, bool supportsPitchPreview,
            string[] curveKeys, string[] noteKeys, int[] styleIds, int[]? levelIds = null,
            params (int Stored, int Visible)[] aliases)
        : this(version, maxVoices, maxPhraseSeconds, supportsPitchPreview, curveKeys,
            noteKeys.Select(key => UTVControls.TryStorageDescriptor(key, out var d) ? d :
                throw new ArgumentException("Unknown fixed UTVocal control.", nameof(noteKeys))).ToArray(),
            styleIds, levelIds, aliases) {
        FixedNoteLayout = true;
    }

    internal UTVEngineCapabilities(string version, int maxVoices, int maxPhraseSeconds, bool supportsPitchPreview,
            string[] curveKeys, UExpressionDescriptor[] controls, int[] styleIds, int[]? levelIds = null,
            params (int Stored, int Visible)[] aliases) {
        if (string.IsNullOrWhiteSpace(version) || version.Length > 32 || maxVoices < 1 || maxPhraseSeconds < 1)
            throw new ArgumentException("Invalid UTVocal engine identity or limits.");
        Version = version;
        MaxVoices = maxVoices;
        MaxPhraseSeconds = maxPhraseSeconds;
        SupportsPitchPreview = supportsPitchPreview;
        NoteParameters = Array.AsReadOnly(controls.Select(d => new UTVNoteParameter(d)).ToArray());
        NoteKeys = Array.AsReadOnly(NoteParameters.Select(p => p.Key).ToArray());
        CurveKeys = Array.AsReadOnly(curveKeys.ToArray());
        if (CurveKeys.Any(string.IsNullOrWhiteSpace) ||
                CurveKeys.Concat(NoteKeys).Distinct(StringComparer.Ordinal).Count() != NoteKeys.Count + CurveKeys.Count)
            throw new ArgumentException("UTVocal note and curve IDs must be unique.");

        IReadOnlyList<int> Visible(string key, int[]? ids) {
            var parameter = NoteParameters.SingleOrDefault(p => p.Key == key);
            if (parameter == null) return Array.Empty<int>();
            ids ??= Enumerable.Range(0, parameter.Options.Count).ToArray();
            if (ids.Length == 0 || ids.Distinct().Count() != ids.Length ||
                    ids.Any(i => (uint)i >= parameter.Options.Count))
                throw new ArgumentException("Invalid UTVocal choice IDs for " + key);
            return Array.AsReadOnly(ids.ToArray());
        }
        StyleIds = Visible("uvs", styleIds);
        LevelIds = Visible("uvl", levelIds);
        levelAliases = aliases.ToDictionary(alias => alias.Stored, alias => alias.Visible);
        if (levelAliases.Any(a => !LevelIds.Contains(a.Value) || LevelIds.Contains(a.Key) ||
                (uint)a.Key >= NoteParameters.Single(p => p.Key == "uvl").Options.Count))
            throw new ArgumentException("Invalid UTVocal level alias.");
    }

    public IEnumerable<UExpressionDescriptor> CurveLanes(UProject project, UTrack track) {
        foreach (var key in CurveKeys) {
            if (track.TryGetExpDescriptor(project, key, out var d) && d.type == UExpressionType.Curve)
                yield return d;
        }
    }

    internal UTVNoteValue[]? Capture(UNote note) {
        if (FixedNoteLayout || NoteParameters.Count == 0) return null;
        var values = new UTVNoteValue[NoteParameters.Count];
        for (int i = 0; i < values.Length; i++) {
            var spec = NoteParameters[i];
            values[i] = new(spec.Key, UTVControls.Read(note, spec.Key), spec.DefaultValue);
        }
        return values;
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
