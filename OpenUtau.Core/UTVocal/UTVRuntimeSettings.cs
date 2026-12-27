using System;
using System.IO;

namespace OpenUtau.Core.UTVocal;

/// <summary>Per-user, per-engine setting outside the project, installation and roaming preferences.</summary>
internal sealed record UTVRuntimeSettings(string LocalAppData) {
    string ConfigPath(string version) {
        // Resolve the trusted built-in before using its own version as a path segment.
        string id = UTVEngines.Resolve(version).Capabilities.Version;
        if (!Path.IsPathFullyQualified(LocalAppData))
            throw new InvalidOperationException("Local application data directory is unavailable.");
        return Path.Combine(LocalAppData, "UTvTU", "UTVocal", id, "runtime.home");
    }

    internal string? Read(string version) {
        string path = ConfigPath(version);
        if (!File.Exists(path)) return null;
        try {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(input);
            return reader.ReadToEnd().Trim();
        } catch (FileNotFoundException) {
            return null; // Cleared in another running instance.
        }
    }

    internal void Save(string version, string? directory) {
        string path = ConfigPath(version);
        if (directory == null) {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("Select an absolute UTVocal runtime directory.", nameof(directory));
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        var files = UTVRuntimeFiles.FromHome(root, null, UTVRuntimeSource.User);
        if (files.Inspect().Problem is string problem) throw new InvalidDataException(problem);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            File.WriteAllText(staging, root);
            File.Move(staging, path, overwrite: true);
        } finally {
            File.Delete(staging);
        }
    }
}
