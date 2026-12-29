using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Format;

internal sealed partial class UtvHistory {
    // Snapshot only verified, persisted references. Include clips reachable only through undo.
    // Save As replaces the root. A recovery copy keeps its own media even without a save path.
    internal sealed record Archive(string Directory, UWavePart[] Clips);
    internal Archive? Media { get; private set; }

    internal void BindMedia(string file, IEnumerable<UWavePart>? saved = null) {
        string root = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, "media");
        Media = new(root, (saved ?? waveIds.Keys).Where(w => !w.IsLiveInstrument).ToArray());
    }
}

public sealed record UtvMissingMedia(string Hash, string Name, int Active, int Retained);

/// <summary>Recover exact bytes next to a UTV without changing the project or its edit history.</summary>
public sealed class UtvMediaRepair {
    readonly UProject project;
    readonly UtvHistory.Archive archive;
    readonly Dictionary<string, UWavePart[]> groups;
    public IReadOnlyList<UtvMissingMedia> Missing { get; }
    public bool IsCurrent => ReferenceEquals(UtvHistory.For(project)?.Media, archive);

    // The status bar runs on the UI thread. Only a manual scan checks the filesystem.
    public static int OfflineCount(UProject project) => UtvHistory.For(project)?.Media?.Clips
        .Where(w => w.Missing).Select(w => w.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() ?? 0;

    public static UtvMediaRepair? Inspect(UProject project) =>
        UtvHistory.For(project)?.Media is { } archive ? new(project, archive) : null;

    UtvMediaRepair(UProject project, UtvHistory.Archive archive) {
        this.project = project;
        this.archive = archive;
        var active = project.parts.OfType<UWavePart>().ToHashSet();
        bool InStore(UWavePart wave) => !wave.IsLiveInstrument && !string.IsNullOrEmpty(wave.FilePath) &&
            string.Equals(Path.GetDirectoryName(wave.FilePath), archive.Directory, StringComparison.OrdinalIgnoreCase);
        var paths = archive.Clips.Where(InStore).Select(w => w.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = new List<UtvMissingMedia>();
        groups = new(StringComparer.OrdinalIgnoreCase);
        foreach (var clips in active.Concat(archive.Clips).Distinct().Where(w => paths.Contains(w.FilePath))
                .GroupBy(w => w.FilePath, StringComparer.OrdinalIgnoreCase)) {
            string hash = Path.GetFileName(clips.Key);
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) continue;
            if (File.Exists(clips.Key) && !clips.Any(w => w.Missing)) continue;
            int used = clips.Count(active.Contains);
            groups.Add(hash, clips.ToArray());
            missing.Add(new(hash, clips.First().name, used, clips.Count() - used));
        }
        Missing = missing.AsReadOnly();
    }

    public sealed record Result(int Matched, int Conflicts, int Unreadable,
        IReadOnlyList<UWavePart> Active, int DecodeErrors);

    public Task<Result> RepairAsync(IEnumerable<string> files, CancellationToken token = default) {
        var candidates = files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return Repair(() => candidates, token);
    }

    // Folder selection is deliberately shallow. Original names are hints only.
    public Task<Result> RepairFolderAsync(string directory, CancellationToken token = default) =>
        Repair(() => Directory.EnumerateFiles(directory, "*", new EnumerationOptions {
            RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint,
        }).Where(path => Path.GetExtension(path).ToLowerInvariant() is
            "" or ".wav" or ".wave" or ".mp3" or ".flac" or ".ogg" or ".opus" or ".aif" or ".aiff" or ".aifc"), token);

    async Task<Result> Repair(Func<IEnumerable<string>> candidates, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        if (!IsCurrent) throw new InvalidOperationException("The media location changed.");
        // No model access while matching or publishing. Resume on the editor thread to refresh clips.
        var (found, conflicts, unreadable) = await Task.Run(() => Match(candidates, token), token);
        if (!IsCurrent) throw new InvalidOperationException("The media location changed.");
        var active = new List<UWavePart>();
        var reloaded = new List<UWavePart>();
        foreach (var hash in found) {
            foreach (var clip in groups[hash]) {
                if (!string.Equals(clip.FilePath, Path.Combine(archive.Directory, hash), StringComparison.OrdinalIgnoreCase))
                    continue;
                if (project.parts.Contains(clip)) {
                    clip.Load(project);
                    active.Add(clip);
                } else if (clip.Peaks == null) clip.LoadRetained(project);
                else clip.Load(project);
                reloaded.Add(clip);
            }
        }
        int errors = await Task.Run(() => reloaded.Count(clip => clip.WaitForSamples(token) != null), token);
        return new(found.Count, conflicts, unreadable, active, errors);
    }

    (HashSet<string>, int, int) Match(Func<IEnumerable<string>> candidates, CancellationToken token) {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int conflicts = 0, unreadable = 0;
        var needed = new HashSet<string>(groups.Keys, StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(archive.Directory) && File.GetAttributes(archive.Directory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Refusing to publish into a redirected UTV media directory.");
        foreach (var hash in groups.Keys) {
            token.ThrowIfCancellationRequested();
            string destination = Path.Combine(archive.Directory, hash);
            if (!File.Exists(destination)) continue;
            // An exact manual restore only needs to be reloaded. Never replace a conflicting file.
            needed.Remove(hash);
            try {
                using var existing = File.OpenRead(destination);
                if (Fingerprint(existing, token).Equals(hash, StringComparison.OrdinalIgnoreCase)) found.Add(hash);
                else conflicts++;
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { unreadable++; }
        }
        if (needed.Count == 0) return (found, conflicts, unreadable);
        foreach (string path in candidates()) {
            token.ThrowIfCancellationRequested();
            FileStream source;
            string hash;
            try {
                source = File.OpenRead(path);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                unreadable++;
                continue;
            }
            using (source) {
                try { hash = Fingerprint(source, token); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    unreadable++;
                    continue;
                }
                if (!needed.TryGetValue(hash, out string? key)) continue;
                token.ThrowIfCancellationRequested();
                var directory = Directory.CreateDirectory(archive.Directory);
                if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Refusing to publish into a redirected UTV media directory.");
                string destination = Path.Combine(archive.Directory, key);
                // Keep the verified input handle open across the copy, and check the bytes being copied again.
                AtomicFile.Write(destination, temporary => {
                    source.Position = 0;
                    using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    if (Fingerprint(source, token, output) != hash) throw new IOException("Audio changed during recovery.");
                }, overwrite: false);
                found.Add(key);
                needed.Remove(key);
                if (needed.Count == 0) break;
            }
        }
        return (found, conflicts, unreadable);
    }

    static string Fingerprint(Stream input, CancellationToken token, Stream? copy = null) {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try {
            while (true) {
                token.ThrowIfCancellationRequested();
                int length = input.Read(buffer, 0, buffer.Length);
                if (length == 0) break;
                hash.AppendData(buffer, 0, length);
                copy?.Write(buffer, 0, length);
            }
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        } finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }
}
