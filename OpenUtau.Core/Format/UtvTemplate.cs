using System;
using System.IO;
using System.Linq;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Format;

public static partial class UtvProject {
    public const string Extension = ".utv";
    public static bool IsProject(string? path) =>
        string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase);

    static bool HasSidecar(string path) =>
        File.Exists(path + "-journal") || File.Exists(path + "-wal") || File.Exists(path + "-shm");

    // Template creation must not adopt a file, change recents, clear recovery,
    // inherit undo, or include the source recording and album artwork.
    public static void SaveTemplate(string path, UProject project, bool overwrite = false) {
        path = Path.GetFullPath(Path.ChangeExtension(path, Extension));
        if ((!string.IsNullOrWhiteSpace(project.FilePath) &&
             string.Equals(path, Path.GetFullPath(project.FilePath), StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(path, Preferences.Default.RecoveryPath, StringComparison.OrdinalIgnoreCase))
            throw new MessageCustomizableException("Choose a different name for the template.",
                "<translate:ustx.exportclean.source>", new IOException(path), false);

        var template = project.CloneAsTemplate();
        template.name = Path.GetFileNameWithoutExtension(path);
        template.key = project.key;
        // Native routing is deliberately absent from the exchange serializer.
        // Keep the studio setup, clearing temporary solos and song-specific lanes.
        template.MixBuses = new MixBusBank(project.MixBuses.Buses.Select(b => b with { Solo = false }).ToArray());
        template.tempos = project.tempos.Select(t => new UTempo(t.position, t.bpm)).ToList();
        template.timeSignatures = project.timeSignatures.Select(m =>
            new UTimeSignature(m.barPosition, m.beatPerBar, m.beatUnit)).ToList();
        template.timeAxis.BuildSegments(template);
        template.tracks = project.tracks.Select((track, index) => {
            var copy = Yaml.DefaultDeserializer.Deserialize<UTrack>(Yaml.DefaultSerializer.Serialize(track));
            copy.Unknown = track.Unknown?.Copy();
            copy.Singer = track.Singer;
            copy.Phonemizer = track.Phonemizer;
            copy.VoiceColorExp = track.VoiceColorExp;
            copy.Solo = false;
            copy.Routing = track.Routing;
            copy.TrackNo = index;
            return copy;
        }).ToList();
        WriteDetached(path, template, null, overwrite);
    }

    public static UProject OpenTemplate(string path) {
        if (!IsProject(path)) throw new InvalidDataException("Expected a UTV project template.");
        var project = OpenCopy(path);
        Detach(project);
        project.FilePath = string.Empty;
        project.Saved = false;
        return project;
    }

    // Save a separate file at the selected path, without changing the active
    // document, its saved point, the recovery log, or the media it references.
    public static string SaveCopy(string path, UProject project, bool allowPartialHistory = false) =>
        WriteDetached(path, project, null, false, allowPartialHistory);

    static string WriteDetached(string path, UProject project, System.Text.Json.Nodes.JsonNode? migration,
            bool overwrite, bool allowPartialHistory = false) {
        path = Path.GetFullPath(path);
        if (!IsProject(path) || (File.Exists(path) && !overwrite) || Directory.Exists(path) ||
            HasSidecar(path))
            throw new IOException("Choose an available UTV project file.");
        var (body, audio) = files.TryGetValue(project, out var previous)
            ? Snapshot(previous, project, allowPartialHistory, newIdentity: true)
            : NewSnapshot(project, migration, allowPartialHistory);
        string folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        audio.Publish(folder);
        AtomicFile.Write(path, temp => WriteDatabase(temp, Id(), body, project), overwrite);
        return path;
    }
}
