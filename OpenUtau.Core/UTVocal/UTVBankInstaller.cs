using System;
using System.IO;
using System.Collections.Generic;

namespace OpenUtau.Core.UTVocal;

/// <summary>Preserve the original file name (the project singer ID) and the exact package payload.</summary>
public static class UTVBankInstaller {
    public const string Extension = ".utvocal";

    public static bool IsPackage(string path) =>
        string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase);

    // Singer IDs are based on filenames across the entire search path. A second copy in
    // a higher-priority root would silently change the sound of existing projects.
    public static void CheckRoots(IEnumerable<string> roots, string fileName, string? source = null) {
        foreach (string root in roots) {
            var existing = Path.GetFullPath(Path.Combine(root, Path.GetFileName(fileName)));
            if (!string.Equals(existing, source, StringComparison.OrdinalIgnoreCase))
                UTVSinger.CheckAvailable(existing);
        }
    }

    public static string Install(string path, string directory, IEnumerable<string>? roots = null) {
        var source = Path.GetFullPath(path);
        if (!IsPackage(source) || string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(source)))
            throw new InvalidDataException("Expected a named .utvocal file.");
        var root = Path.GetFullPath(directory);
        var target = Path.Combine(root, Path.GetFileName(source));
        if (roots != null) {
            CheckRoots(roots, source, source);
            foreach (var rootPath in roots) {
                if (!string.Equals(Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetDirectoryName(source), StringComparison.OrdinalIgnoreCase)) continue;
                _ = new UTVSinger(source);
                return source;
            }
        }
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) {
            _ = new UTVSinger(source);
            return source;
        }

        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > 18 * 1024 * 1024)
            throw new InvalidDataException("Invalid UTVocal package size.");
        Directory.CreateDirectory(root);
        UTVSinger.CheckAvailable(target);
        var temp = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
        bool staged = false;
        try {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                staged = true;
                input.CopyTo(output);
            }
            // Validate the actual staged file, including engine version and all voices, before discovery.
            _ = new UTVSinger(temp);
            File.Move(temp, target, overwrite: false);
            staged = false;
            return target;
        } finally {
            if (staged) File.Delete(temp);
        }
    }
}
