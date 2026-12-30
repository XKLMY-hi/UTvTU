using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    /// <summary>Desktop UTV project with a SQLite manifest and content-addressed media.</summary>
    public static partial class UtvProject {
        const int Magic = 0x55545631;
        const string LegacyExtensionKey = "utvtu_desktop_v1";
        const string ExtensionKey = "utvtu_desktop_v2";
        static string Id() => Guid.NewGuid().ToString();
        static string Digest(JsonObject body) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString())));

        public static string ConvertUstxp(string source,string directory,out string report) =>
            MigrateUstxp(source, directory, false, out report);

        public static string ConvertUstxpFile(string source, string destination, out string report) =>
            MigrateUstxp(source, destination, true, out report);

        static string MigrateUstxp(string source,string destination,bool singleFile,out string report) {
            source = Path.GetFullPath(source);
            if (!string.Equals(Path.GetExtension(source),".ustxp",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Select a USTXP project.");
            var bytes = File.ReadAllBytes(source);
            var text = new UTF8Encoding(false,true).GetString(bytes).TrimStart((char)0xfeff);
            var project = UstxCompatibility.ReadForMigration(text, source, out var tree);
            string? VersionOf(string key) => tree.Children.TryGetValue(key,out var node) ? node.ToString() : null;
            var fields = new List<string>();
            void NoteFields(IUnknownYamlHolder owner,string path) {
                if (owner.Unknown != null) fields.AddRange(owner.Unknown.Entries.Keys.Select(k => path + "." + k));
            }
            NoteFields(project,"project");
            for (int i=0;i<project.tracks.Count;i++) NoteFields(project.tracks[i],$"tracks[{i}]");
            for (int i=0;i<project.parts.Count;i++) {
                var part=project.parts[i];
                NoteFields(part,$"parts[{i}]");
                if (part is UVoicePart voice) {
                    int j=0;
                    foreach (var note in voice.notes) NoteFields(note,$"parts[{i}].notes[{j++}]");
                }
            }
            report = $"USTX {VersionOf("ustx_version")}, USTXP {VersionOf("ustxp_version") ?? "—"}";
            if (fields.Count > 0) report += "\n" + string.Join(", ",fields);
            var migration = new JsonObject {
                ["ustx_version"]=VersionOf("ustx_version"), ["ustxp_version"]=VersionOf("ustxp_version"),
                ["desktop_extension_fields"]=JsonSerializer.SerializeToNode(fields),
                ["format"]="ustxp", ["source_sha256"]=Convert.ToHexString(SHA256.HashData(bytes)),
                ["original_base64"]=Convert.ToBase64String(bytes)
            };
            return singleFile ? WriteDetached(destination, project, migration, false)
                : CreateCopy(destination, project, migration);
        }
        public static string CreateCopy(string directory, UProject project) => CreateCopy(directory,project,false);

        public static string CreateCopy(string directory, UProject project, bool allowPartialHistory) {
            JsonNode? provenance = files.TryGetValue(project,out var owner) ?
                JsonNode.Parse(owner.Body)?[ExtensionKey]?["migration"]?.DeepClone() : null;
            return CreateCopy(directory,project,provenance,allowPartialHistory);
        }
        static string CreateCopy(string directory, UProject project, JsonNode? provenance, bool allowPartialHistory = false) {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("UTV requires Windows SQLite.");
            directory = Path.GetFullPath(directory);
            if (Directory.Exists(directory) || File.Exists(directory)) throw new IOException("Choose a new project directory.");
            var (body,audio) = NewSnapshot(project,provenance,allowPartialHistory);
            var stage = Path.Combine(Path.GetDirectoryName(directory)!, ".utv-" + Id());
            Directory.CreateDirectory(stage);
            try {
                Directory.CreateDirectory(Path.Combine(stage, "media"));
                audio.Publish(stage);
                WriteDatabase(Path.Combine(stage,"project.utv"),Id(),body,project);
                Directory.Move(stage, directory);
            } finally {
                if (Directory.Exists(stage)) Directory.Delete(stage, true);
            }
            return Path.Combine(directory, "project.utv");
        }

        // The launch screen reads only this small, optional index, never the history or media.
        public static (string Name, int Template, string Jpeg)? ReadAlbum(string path) => ReadAlbum(path, out _);

        public readonly record struct AlbumStats(int Tracks, double Bpm, int Beats, int Unit);

        public static (string Name, int Template, string Jpeg)? ReadAlbum(string path, out AlbumStats? stats) {
            stats = null;
            if (!path.EndsWith(".utv", StringComparison.OrdinalIgnoreCase)) return null;
            try {
                using var db = new Database(path, 1);
                db.Run("PRAGMA trusted_schema=OFF");
                var json = db.Read("SELECT data FROM album_preview WHERE length(data) <= 524288 LIMIT 1");
                using var doc = JsonDocument.Parse(json);
                var value = doc.RootElement;
                var art = (value.GetProperty("name").GetString() ?? "",
                    value.GetProperty("template").GetInt32(), value.GetProperty("coverJpeg").GetString() ?? "");
                // A missing or damaged optional summary must not suppress a valid older cover.
                if (value.TryGetProperty("score", out var score) && score.ValueKind == JsonValueKind.Object &&
                        score.TryGetProperty("tracks", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out int tracks) &&
                        score.TryGetProperty("bpm", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetDouble(out double bpm) &&
                        score.TryGetProperty("beats", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out int beats) &&
                        score.TryGetProperty("unit", out var u) && u.ValueKind == JsonValueKind.Number && u.TryGetInt32(out int unit) &&
                        tracks >= 0 && double.IsFinite(bpm) && bpm > 0 && beats > 0 && unit > 0) {
                    stats = new AlbumStats(tracks, bpm, beats, unit);
                }
                return art;
            } catch (Exception e) when (e is IOException or InvalidDataException or JsonException or
                InvalidOperationException or KeyNotFoundException or FormatException) {
                return null;
            }
        }

        static void WriteDatabase(string path,string revision,string body,UProject project) {
            using (var db = new Database(path, 6)) {
                // Header pragmas also write the file. Share a single durable
                // transaction with the schema and first revision, especially
                // on removable drives where each extra flush is expensive.
                db.Run("PRAGMA synchronous=FULL");
                db.Run("BEGIN IMMEDIATE");
                db.Run($"PRAGMA application_id={Magic};");
                db.Run("PRAGMA user_version=3");
                WriteAlbumPreview(db, project);
                db.Run("CREATE TABLE revision(id TEXT PRIMARY KEY,label TEXT,ops TEXT,body TEXT)");
                db.Run("CREATE TABLE timeline(pos INTEGER PRIMARY KEY,id TEXT UNIQUE)");
                db.Run("CREATE TABLE head(cursor INTEGER,saved TEXT)");
                db.Run("INSERT INTO revision VALUES(?1,'Desktop copy','[]',?2)", revision, body);
                db.Run("INSERT INTO timeline VALUES(0,?1)", revision);
                db.Run("INSERT INTO head VALUES(0,?1)", revision);
                db.Run("COMMIT");
            }
        }

        // The desktop payload and undo steps preserve the fader position. Other
        // UTV readers use the actual dB value, including the silent bottom stop.
        static void WriteTrackMix(UTrack track, JsonObject channel) {
            channel["volume_db"] = ChannelFader.EditDb(track.Volume);
            channel["pan"] = track.Pan;
            channel["mute"] = track.Mute || track.Volume <= ChannelFader.Minimum;
            channel["solo"] = track.Solo;
        }

        static (string, AudioPlan) NewSnapshot(UProject project, JsonNode? provenance, bool allowPartialHistory, bool recovery = false) {
            if (project.parts.Any(p => p is not (UVoicePart or UWavePart)))
                throw new NotSupportedException("This part type cannot be saved as UTV.");
            var manager = DocManager.Inst;
            var session = ReferenceEquals(project, manager.Project) ? manager.CopyHistory : UtvHistory.For(project);
            var history = session == null
                ? (session = new UtvHistory()).Capture(project, Array.Empty<UCommandGroup>(), 0)
                : manager.CaptureUtvHistory(project, session, allowPartialHistory);
            string root = Id();
            var tracks = new Dictionary<string, object>();
            var clips = new Dictionary<string, object>();
            var sources = new Dictionary<string, object>();
            var channels = new Dictionary<string, object> { [root] = new { role = "master" } };
            var routes = new Dictionary<string, object>();
            var order = project.tracks.Select(t => session!.TrackId(t).ToString()).ToArray();
            for (int i = 0; i < order.Length; i++) {
                var t = project.tracks[i];
                string channel = Id();
                tracks.Add(order[i], new { name = t.TrackName, channel });
                var row = new JsonObject { ["role"] = "track" };
                WriteTrackMix(t, row);
                channels.Add(channel, row);
                routes.Add(Id(), new { source = channel, target = root, role = "output" });
            }
            foreach (var part in project.parts.OfType<UVoicePart>()) {
                string source = session?.PartId(part).ToString() ?? Id();
                clips.Add(session!.VoiceClipId(Guid.Parse(source)).ToString(), new { source, track = order[part.trackNo], anchor = "beat", tick = part.position });
                sources.Add(source, new { kind = "singing", events = Array.Empty<object>(), notes = part.notes.Select(n =>
                    new { id = session?.NoteId(n).ToString() ?? Id(), tick = n.position, length = n.duration, pitch = n.tone, lyric = n.lyric }).ToArray() });
            }
            var body = JsonSerializer.SerializeToNode(new { schema = 3, id = Id(), ppq = project.resolution,
                tempos = project.tempos.Select(t => new double[] { t.position, t.bpm }),
                meters = project.timeSignatures.Select(m => new[] { project.timeAxis.BarBeatToTickPos(m.barPosition, 0), m.beatPerBar, m.beatUnit }),
                tracks, clips, sources, order, resources = new JsonObject(), automation = new JsonObject(),
                mixer = new { master = root, channels, routes, devices = new JsonObject() } })!.AsObject();
            WriteAutomation(project,body);
            WriteBuses(project, body);
            WriteMaster(project, body, history.Version);
            var audio = ProjectAudio(project,session!,history,body);
            var extension = new JsonObject {
                ["projection"] = Digest(body), ["wave_ids"] = WaveIds(project,session!),
                ["retained_waves"] = JsonSerializer.SerializeToNode(audio.Dormant),
                ["retained_tracks"] = JsonSerializer.SerializeToNode(session!.InactiveTracks(project,history)),
                ["migration"] = provenance, ["history"] = JsonSerializer.SerializeToNode(history),
            };
            WritePayload(extension, project, audio.Paths, recovery);
            body[ExtensionKey] = extension;
            WriteHarmony(project, body[ExtensionKey]!.AsObject(), history.Version);
            return (body.ToJsonString(),audio);
        }

        // Publish the manifest last. Keep the old session and recovery log on failure.
        internal static void SaveAs(string path,UProject project,bool allowPartialHistory,
                bool overwrite,Action? beforePublish = null) {
            path = Path.GetFullPath(path);
            if (!IsProject(path)) throw new InvalidDataException("Expected a UTV project file.");
            if (File.Exists(path) && !overwrite) throw new IOException("Project already exists.");
            if (HasSidecar(path))
                throw new IOException("This project has a pending SQLite transaction. Open it before replacing it.");
            var (body,audio) = files.TryGetValue(project,out var previous)
                ? Snapshot(previous,project,allowPartialHistory)
                : NewSnapshot(project,null,allowPartialHistory);
            var next = new EditingFile { Path=path, Body=body, Revision=Id() };
            audio.Publish(Path.GetDirectoryName(path)!);
            Util.AtomicFile.Write(path,temp => {
                WriteDatabase(temp,next.Revision,body,project);
                beforePublish?.Invoke();
            },overwrite);
            CloseRecovery(project);
            files.AddOrUpdate(project,next);
            UtvHistory.Adopt(project,DocManager.Inst.CopyHistory);
            project.PreserveMissingRendererSettings = true;
            project.PreserveUnboundExpressions = true;
            project.FilePath = path;
            ApplyMediaPaths(next,audio,project);
            project.Saved = true;
            RememberRecoveryBase(next, allowPartialHistory);
        }

        internal static void Detach(UProject project) {
            CloseRecovery(project);
            files.Remove(project);
            UtvHistory.Detach(project);
        }

        // Same stable sort as UProject.BeforeSave uses for the serialized wave_parts sequence.
        static JsonNode? WaveIds(UProject project, UtvHistory session) =>
            JsonSerializer.SerializeToNode(project.parts.OfType<UWavePart>().OrderBy(w => w.trackNo)
                .ThenBy(w => w.position).Select(w => session.WaveId(w)));

        sealed class AudioPlan {
            internal readonly Dictionary<UWavePart,string> Paths = new();
            internal readonly Dictionary<string,string> Files = new();
            internal readonly List<UtvHistory.Dormant> Dormant = new();
            internal void Publish(string directory) {
                string media = Path.Combine(directory,"media");
                if (Files.Count > 0) Directory.CreateDirectory(media);
                foreach (var pair in Files) {
                    var destination = Path.Combine(media,pair.Key);
                    if (File.Exists(destination)) {
                        // The source was just verified under this same content key.
                        if (string.Equals(destination, pair.Value, StringComparison.OrdinalIgnoreCase)) continue;
                        using var existing = File.OpenRead(destination);
                        if (Hash(existing) != pair.Key) throw new InvalidDataException("Embedded media checksum mismatch.");
                        continue;
                    }
                    string temporary = Path.Combine(media,".import-" + Id());
                    try {
                        File.Copy(pair.Value,temporary);
                        using (var copy = File.OpenRead(temporary))
                            if (Hash(copy) != pair.Key) throw new IOException("Media changed while copying.");
                        File.Move(temporary,destination);
                    } finally { if (File.Exists(temporary)) File.Delete(temporary); }
                }
            }
        }
        static string Hash(Stream stream) => Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();

        static string ReadMediaHash(string path) {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[12];
            if (stream.ReadAtLeast(header, 12, throwOnEndOfStream: false) < 12)
                throw new InvalidDataException("Incomplete audio header.");
            if (header[..4].SequenceEqual("RIFF"u8)) {
                if (!header[8..].SequenceEqual("WAVE"u8)) throw new InvalidDataException("Not WAVE audio.");
            } else {
                // Require the same extension-free detection as a relocated project.
                // The original bytes are embedded, never re-encoded to another codec.
                using var probe = Wave.OpenEmbedded(path);
                if (probe.WaveFormat.Channels < 1 || probe.TotalTime <= TimeSpan.Zero)
                    throw new InvalidDataException("Empty audio stream.");
            }
            stream.Position = 0;
            return Hash(stream);
        }

        static AudioPlan ProjectAudio(UProject project,UtvHistory session,UtvHistory.Document history,JsonObject body) {
            var plan = new AudioPlan();
            var clips = body["clips"]!.AsObject();
            var sources = body["sources"]!.AsObject();
            var resources = body["resources"]!.AsObject();
            var order = body["order"]!.AsArray();
            var sourceIds = sources.Where(pair => (string?)pair.Value?["kind"] == "audio").ToDictionary(
                pair => (string)resources[(string)pair.Value!["resource"]!]!["sha256"]!,pair => pair.Key);
            var active = project.parts.OfType<UWavePart>().ToHashSet();
            var retained = session.Retained(project,history).Select(pair => pair.Wave);
            var liveIds = active.Select(w => session.WaveId(w).ToString()).ToHashSet();
            foreach (var key in clips.Where(c => !liveIds.Contains(c.Key)).Select(c => c.Key).ToArray()) {
                string source = (string)clips[key]!["source"]!;
                if ((string?)sources[source]?["kind"] == "audio") clips.Remove(key);
                else if ((string?)sources[source]?["kind"] == "midi" && sources[source]?["utvtu_instance"] != null) {
                    clips.Remove(key);
                    sources.Remove(source);
                }
            }
            var hashByPath = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            string? mediaDirectory = files.TryGetValue(project,out var owner)
                ? Path.Combine(Path.GetDirectoryName(owner.Path)!,"media") : null;
            HashSet<string?>? knownHashes = null;
            foreach (var wave in active.Concat(retained)) {
                var id = session.WaveId(wave);
                if (wave.IsLiveInstrument) {
                    plan.Paths.Add(wave, string.Empty);
                    if (!active.Contains(wave)) {
                        plan.Dormant.Add(UtvHistory.Dormant.Capture(id, string.Empty, wave));
                        continue;
                    }
                    var instrument = wave.instrument!;
                    string midi = (string?)clips[id.ToString()]?["source"] ?? Id();
                    var previous = sources[midi]?["notes"]?.AsArray();
                    // Project the editable MIDI to the framework too. State belongs to
                    // the desktop snapshot, never to a fabricated audio resource.
                    sources[midi] = JsonSerializer.SerializeToNode(new {
                        kind = "midi", utvtu_instance = instrument.InstanceId, events = Array.Empty<object>(),
                        notes = instrument.Notes.Select((note, index) => new {
                            id = previous != null && index < previous.Count ? (string)previous[index]!["id"]! : Id(),
                            tick = note.Tick, length = note.Length, pitch = note.Key,
                            velocity = note.Velocity, channel = note.Channel - 1,
                        }).ToArray(),
                    });
                    Arrange(id, wave, midi);
                    continue;
                }
                if (string.IsNullOrWhiteSpace(wave.FilePath)) throw new NotSupportedException("Audio has no source reference.");
                string path = Path.GetFullPath(wave.FilePath);
                if (!hashByPath.TryGetValue(path, out var hash)) {
                    string name = Path.GetFileName(path);
                    bool managed = mediaDirectory != null && name.Length == 64 && name.All(Uri.IsHexDigit) &&
                        string.Equals(Path.GetDirectoryName(path),mediaDirectory,StringComparison.OrdinalIgnoreCase);
                    if (File.Exists(path)) {
                        hash = ReadMediaHash(path);
                        if (managed && name != hash) throw new InvalidDataException("Embedded media changed.");
                        plan.Files.TryAdd(hash,path);
                    } else {
                        if (!managed) throw new FileNotFoundException("Relink missing audio before embedding.",path);
                        knownHashes ??= JsonNode.Parse(owner!.Body)!["resources"]!.AsObject()
                            .Select(r => (string?)r.Value?["sha256"]).ToHashSet();
                        if (!knownHashes.Contains(name)) throw new FileNotFoundException("Unknown missing audio.",path);
                        hash = name;
                    }
                    hashByPath.Add(path,hash);
                }
                string relative = "media/" + hash;
                plan.Paths.Add(wave,relative);
                if (!sourceIds.TryGetValue(hash,out var source)) {
                    string resource = Id();
                    source = Id();
                    resources[resource] = JsonSerializer.SerializeToNode(new { mode="embedded",sha256=hash });
                    sources[source] = JsonSerializer.SerializeToNode(new { kind="audio",resource });
                    sourceIds.Add(hash,source);
                }
                if (active.Contains(wave)) Arrange(id, wave, source);
                else plan.Dormant.Add(UtvHistory.Dormant.Capture(id,hash,wave));
            }
            return plan;

            void Arrange(Guid id, UWavePart wave, string source) {
                var clip = clips[id.ToString()]?.AsObject() ?? new JsonObject();
                clip["source"]=source;
                clip["track"]=(string)order[wave.trackNo]!;
                clip["anchor"]="beat";
                clip["tick"]=wave.position;
                clip["skip_ticks"]=wave.skip;
                clip["trim_ticks"]=wave.trim;
                clip["fadein_ticks"]=wave.fadein;
                clip["fadeout_ticks"]=wave.fadeout;
                if (wave.audio == null) clip.Remove("utvtu_audio");
                else clip["utvtu_audio"] = JsonSerializer.SerializeToNode(wave.audio);
                if (clip.Parent == null) clips[id.ToString()]=clip;
            }
        }

        static JsonArray UpdateTrackOrder(UProject project,UtvHistory session,JsonObject body,JsonObject extension) {
            var order = body["order"]!.AsArray();
            var active = project.tracks.Select(track => session.TrackId(track).ToString()).ToArray();
            if (order.Select(x => (string)x!).SequenceEqual(active)) return order;
            var mixer = body["mixer"]!.AsObject();
            var tracks = body["tracks"]!.AsObject();
            var channels = mixer["channels"]!.AsObject();
            var routes = mixer["routes"]!.AsObject();
            var archived = extension["inactive_layout"]?.AsObject() ?? new JsonObject();
            if (archived.Parent == null) extension["inactive_layout"] = archived;
            if (body["automation"]!.AsObject().Any(e => e.Value is not JsonObject row || row[LaneKey] == null) || mixer["devices"]!.AsObject().Count != 0)
                throw new NotSupportedException("Track layout with framework automation or devices cannot be updated.");
            foreach (var id in order.Select(n => (string)n!).Except(active)) {
                var track = tracks[id]!;
                string channel = (string)track["channel"]!;
                var connections = routes.Where(r => (string?)r.Value?["source"] == channel ||
                    (string?)r.Value?["target"] == channel).ToArray();
                if (connections.Length != 1 || (string?)connections[0].Value?["target"] != (string?)mixer["master"] ||
                    (string?)connections[0].Value?["role"] != "output")
                    throw new NotSupportedException("Unsupported track routing.");
                var route = connections[0];
                archived[id] = new JsonObject { ["track"]=track.DeepClone(), ["channel"]=channels[channel]!.DeepClone(),
                    ["routeId"]=route.Key, ["route"]=route.Value!.DeepClone() };
                tracks.Remove(id);
                channels.Remove(channel);
                routes.Remove(route.Key);
            }
            foreach (var id in active.Where(id => !tracks.ContainsKey(id))) {
                if (archived[id] is JsonObject snapshot) {
                    tracks[id] = snapshot["track"]!.DeepClone();
                    channels[(string)tracks[id]!["channel"]!] = snapshot["channel"]!.DeepClone();
                    routes[(string)snapshot["routeId"]!] = snapshot["route"]!.DeepClone();
                    archived.Remove(id);
                } else {
                    string channel = Id();
                    tracks[id] = new JsonObject { ["channel"]=channel };
                    channels[channel] = new JsonObject { ["role"]="track" };
                    routes[Id()] = new JsonObject { ["source"]=channel, ["target"]=(string)mixer["master"]!, ["role"]="output" };
                }
            }
            order.Clear();
            foreach (var id in active) order.Add(id);
            return order;
        }

        static void ReconcileVoiceProjection(JsonObject body,JsonObject extension,UtvHistory.Document history,string[] activeTracks,UtvHistory session) {
            var sources = body["sources"]!.AsObject();
            var clips = body["clips"]!.AsObject();
            var retained = extension["inactive_voices"]?.AsObject() ?? new JsonObject();
            var hidden = (history.Inactive ?? Array.Empty<UtvHistory.SavedVoice>()).Select(v => v.Binding.Id.ToString()).ToHashSet();
            // An undone insertion can lose its redo group before the next save.
            var active = history.Parts.Select(p => p.Id.ToString()).ToHashSet();
            foreach (var id in sources.Where(s => (string?)s.Value?["kind"] == "singing" && !active.Contains(s.Key))
                    .Select(s => s.Key).ToArray()) {
                var clip = clips.Single(c => (string?)c.Value?["source"] == id);
                if (hidden.Contains(id)) {
                    retained[id] = new JsonObject { ["clipId"]=clip.Key, ["clip"]=clip.Value!.DeepClone(), ["source"]=sources[id]!.DeepClone() };
                } else if (sources[id]!.AsObject().Any(f => f.Key is not ("kind" or "events" or "notes")) ||
                        sources[id]!["events"]!.AsArray().Count != 0 ||
                        clip.Value!.AsObject().Any(f => f.Key is not ("source" or "track" or "anchor" or "tick")) ||
                        sources[id]!["notes"]!.AsArray().Any(n => n!.AsObject().Any(f => f.Key is not ("id" or "length" or "tick" or "pitch" or "lyric")))) {
                    throw new NotSupportedException("Cannot discard extended singing clip data.");
                }
                clips.Remove(clip.Key);
                sources.Remove(id);
            }
            foreach (var part in history.Parts.Where(p => !sources.ContainsKey(p.Id.ToString()))) {
                var id = part.Id.ToString();
                if (retained[id] is JsonObject entry) {
                    sources.Add(id,entry["source"]!.DeepClone());
                    clips.Add((string)entry["clipId"]!,entry["clip"]!.DeepClone());
                    retained.Remove(id);
                } else {
                    // A copy created while the track was absent has no active framework objects yet.
                    sources.Add(id,JsonSerializer.SerializeToNode(new { kind="singing", events=Array.Empty<object>(),
                        notes=part.Notes.Select(n => new {id=n.Id,tick=n.Value.Tick,length=n.Length,pitch=n.Value.Pitch,lyric=n.Value.Lyric}) }));
                    clips.Add(session.VoiceClipId(part.Id).ToString(),JsonSerializer.SerializeToNode(new { source=id,track=activeTracks[part.Track],anchor="beat",tick=part.Tick }));
                }
            }
            foreach (var part in history.Parts) {
                var clip = clips[session.VoiceClipId(part.Id).ToString()]!.AsObject();
                clip["tick"] = part.Tick;
                clip["track"] = activeTracks[part.Track];
            }
            foreach (var stale in retained.Select(k => k.Key).Except(hidden).ToArray()) retained.Remove(stale);
            if (retained.Count > 0 && retained.Parent == null) extension.Add("inactive_voices",retained);
        }

        sealed class EditingFile {
            public required string Path;
            public required string Body;
            public required string Revision;
            internal RecoveryBase? Baseline;
        }
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UProject, EditingFile> files = new();

        internal static void SaveExisting(string path, UProject project, Action? beforeCommit = null, bool allowPartialHistory = false) {
            if (!files.TryGetValue(project, out var file) || !string.Equals(file.Path,Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Save a new UTV copy before editing this file.");
            var (next,audio) = Snapshot(file,project,allowPartialHistory);
            Commit(file,next,audio,project,beforeCommit);
            CloseRecovery(project);
            project.Saved = true;
            RememberRecoveryBase(file, allowPartialHistory);
        }

        static (string, AudioPlan) Snapshot(EditingFile file,UProject project,bool allowPartialHistory = false,
                bool recovery = false, bool newIdentity = false) {
            var session = UtvHistory.For(project)!;
            var history = DocManager.Inst.CaptureUtvHistory(project,session,allowPartialHistory);
            var body = JsonNode.Parse(file.Body)!.AsObject();
            var extension = body[ExtensionKey]!.AsObject();
            body.Remove(ExtensionKey);
            if (newIdentity) body["id"] = Id();
            ReconcileVoiceProjection(body,extension,history,project.tracks.Select(t => session.TrackId(t).ToString()).ToArray(),session);
            foreach (var part in history.Parts) {
                var source = body["sources"]![part.Id.ToString()]!;
                var array = source["notes"]!.AsArray();
                var existing = array.ToDictionary(note => (string)note!["id"]!);
                var activeIds = part.Notes.Select(n => n.Id.ToString()).ToHashSet();
                foreach (var previous in existing.Where(k => !activeIds.Contains(k.Key))) {
                    if (previous.Value!.AsObject().Any(field => field.Key is not ("id" or "length" or "tick" or "pitch" or "lyric")))
                        throw new NotSupportedException("Cannot remove an extended framework note losslessly.");
                }
                array.Clear();
                foreach (var n in part.Notes) {
                    var id = n.Id.ToString();
                    var note = existing.GetValueOrDefault(id) ?? new JsonObject { ["id"] = id };
                    array.Add(note);
                    note["length"] = n.Length;
                    note["tick"] = n.Value.Tick;
                    note["pitch"] = n.Value.Pitch;
                    note["lyric"] = n.Value.Lyric;
                }
            }
            if (session.ImportedTiming || allowPartialHistory) {
                body["tempos"] = JsonSerializer.SerializeToNode(project.tempos.Select(t => new double[] { t.position, t.bpm }));
                body["meters"] = JsonSerializer.SerializeToNode(project.timeSignatures.Select(m =>
                    new[] { project.timeAxis.BarBeatToTickPos(m.barPosition, 0), m.beatPerBar, m.beatUnit }));
            }
            var previousBuses = DetachBuses(body);
            var order = UpdateTrackOrder(project,session,body,extension);
            for (int i = 0; i < order.Count; i++) {
                var track = project.tracks[i];
                var saved = body["tracks"]![(string)order[i]!]!;
                var channel = body["mixer"]!["channels"]![(string)saved["channel"]!]!;
                saved["name"] = track.TrackName;
                WriteTrackMix(track, channel.AsObject());
            }
            WriteAutomation(project,body);
            WriteBuses(project, body, previousBuses);
            WriteMaster(project, body, history.Version);
            var audio = ProjectAudio(project,session,history,body);
            UtvHistory.ValidateProjection(history,body);
            extension["projection"] = Digest(body);
            WritePayload(extension, project, audio.Paths, recovery);
            extension["retained_waves"] = JsonSerializer.SerializeToNode(audio.Dormant);
            extension["retained_tracks"] = JsonSerializer.SerializeToNode(session.InactiveTracks(project,history));
            extension["wave_ids"] = WaveIds(project,session);
            extension["history"] = JsonSerializer.SerializeToNode(history);
            body[ExtensionKey] = extension;
            WriteHarmony(project, body[ExtensionKey]!.AsObject(), history.Version);
            return (body.ToJsonString(),audio);
        }

        static void Commit(EditingFile file,string next,AudioPlan audio,UProject project,Action? beforeCommit) {
            using var db = new Database(file.Path,2);
            db.Run("PRAGMA trusted_schema=OFF");
            db.Run("BEGIN IMMEDIATE");
            if (db.Read("PRAGMA application_id") != Magic.ToString() || db.Read("PRAGMA user_version") != "3" ||
                db.Read("SELECT count(*) FROM timeline") != "1" ||
                db.Read("SELECT id FROM timeline JOIN head ON pos=cursor WHERE pos=0 AND id=saved") != file.Revision ||
                db.Read("SELECT body FROM revision WHERE id=?1",file.Revision) != file.Body)
                throw new IOException("This UTV was changed outside this session. Save to a new directory.");
            audio.Publish(Path.GetDirectoryName(file.Path)!);
            db.Run("UPDATE revision SET body=?1 WHERE id=?2",next,file.Revision);
            WriteAlbumPreview(db, project);
            beforeCommit?.Invoke();
            db.Run("COMMIT");
            file.Body = next;
            ApplyMediaPaths(file,audio,project);
        }

        static void ApplyMediaPaths(EditingFile file, AudioPlan audio, UProject project) {
            foreach (var pair in audio.Paths) {
                if (pair.Key.IsLiveInstrument) continue;
                var name = pair.Key.name;
                pair.Key.FilePath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file.Path)!,pair.Value));
                pair.Key.relativePath = pair.Value;
                pair.Key.name = name;
            }
            if (UtvHistory.For(project) is { } session) {
                session.BindMedia(file.Path, audio.Paths.Keys);
                session.PreviousFormatSource = null;
            }
        }

        public static UProject OpenCopy(string file) {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("UTV requires Windows SQLite.");
            FlushRecoveryReader(file);
            // Both named projects and recovery logs may have a hot rollback journal.
            // Let SQLite decide whether rollback is required, without creating a missing file.
            bool interrupted = File.Exists(file+"-journal");
            using var db = new Database(file, interrupted ? 2 : 1);
            db.Run("PRAGMA trusted_schema=OFF");
            db.Run("BEGIN");
            if (db.Read("PRAGMA application_id") == RecoveryMagic.ToString())
                return ReadRecovery(db, file);
            if (db.Read("PRAGMA application_id") != Magic.ToString() || db.Read("PRAGMA user_version") != "3")
                throw new InvalidDataException("Unsupported UTV format or version.");
            if (db.Read("SELECT count(*) FROM timeline") != "1" || db.Read("SELECT cursor FROM head") != "0")
                throw new NotSupportedException("This project contains framework revisions. Open it in the UTV framework.");
            var revision = db.Read("SELECT id FROM timeline JOIN head ON pos=cursor WHERE id=saved");
            var raw = db.Read("SELECT body FROM revision WHERE id=?1",revision);
            return LoadBody(file,raw,revision);
        }

        static UProject LoadBody(string file,string raw,string revision) {
            var body = JsonNode.Parse(raw)!.AsObject();
            var key = body.ContainsKey(ExtensionKey) ? ExtensionKey : LegacyExtensionKey;
            var ext = body[key]?.AsObject() ?? throw new NotSupportedException("This UTV has no desktop fidelity data. Open it in the UTV framework.");
            body.Remove(key);
            if ((string?)ext["projection"] != Digest(body))
                throw new NotSupportedException("The arrangement was changed by another editor. Its desktop snapshot is no longer current.");
            var history = key == LegacyExtensionKey ? null : ext["history"]?.Deserialize<UtvHistory.Document>()
                ?? throw new InvalidDataException("Missing UTV history.");
            var media = body["resources"]!.AsObject().Select(r => (string)r.Value!["sha256"]!).ToHashSet();
            var p = ReadPayload(ext, Path.GetFullPath(file), media, history);
            ReadAutomation(p, body, history?.Version ?? 0);
            ReadBuses(p, body, history?.Version ?? 0);
            ReadMaster(p, body, history?.Version ?? 0);
            ReadHarmony(p, ext, history?.Version ?? 0);
            if (history != null) UtvHistory.ValidateProjection(history, body);
            UtvHistory.Attach(p, history, body, ext["wave_ids"]?.Deserialize<Guid[]>(), ext["retained_waves"]?.Deserialize<UtvHistory.Dormant[]>(),ext["retained_tracks"]?.Deserialize<UtvHistory.SavedTrack[]>());
            var session = UtvHistory.For(p)!;
            session.BindMedia(file);
            if (revision.Length > 0 && (key == LegacyExtensionKey || !ext.ContainsKey("payload_version")))
                session.PreviousFormatSource = Path.GetFullPath(file);
            if (key == ExtensionKey) {
                p.FilePath = Path.GetFullPath(file);
                p.Saved = true;
                var fileState = new EditingFile { Path=p.FilePath, Body=raw, Revision=revision };
                if (revision.Length > 0 && history != null && session.PreviousFormatSource == null)
                    fileState.Baseline = new RecoveryBase(history.Cursor, session.KnownNoteIds());
                files.Add(p, fileState);
            } else {
                p.FilePath = string.Empty;
                p.Saved = false;
            }
            return p;
        }

        // Windows supplies this SQLite ABI. Bind text parameters and never interpolate project data into SQL.
        internal sealed class Database : IDisposable {
            const string Lib = "winsqlite3.dll";
            IntPtr handle;
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_open_v2(byte[] file,out IntPtr db,int flags,IntPtr vfs);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_close(IntPtr db);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_prepare_v2(IntPtr db,byte[] sql,int size,out IntPtr stmt,IntPtr tail);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_bind_text(IntPtr stmt,int index,byte[] value,int size,IntPtr destructor);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_step(IntPtr stmt);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_finalize(IntPtr stmt);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sqlite3_column_text(IntPtr stmt,int col);
            [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sqlite3_errmsg(IntPtr db);
            static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s+"\0");
            public Database(string file,int flags) {
                int rc=sqlite3_open_v2(Utf8(file),out handle,flags,IntPtr.Zero);
                if(rc!=0){Dispose();throw new IOException("Cannot open UTV database ("+rc+").");}
            }
            public void Dispose(){if(handle!=IntPtr.Zero){sqlite3_close(handle);handle=IntPtr.Zero;}}
            void Check(int rc){if(rc!=0)throw new InvalidDataException(Marshal.PtrToStringUTF8(sqlite3_errmsg(handle)));}
            string Execute(string sql,bool read,string[] args){
                Check(sqlite3_prepare_v2(handle,Utf8(sql),-1,out var stmt,IntPtr.Zero));
                try {
                    for(int i=0;i<args.Length;i++){
                        var bytes=Utf8(args[i]);
                        Check(sqlite3_bind_text(stmt,i+1,bytes,bytes.Length-1,new IntPtr(-1)));
                    }
                    int rc=sqlite3_step(stmt);
                    string result="";
                    if(read && rc==100){result=Marshal.PtrToStringUTF8(sqlite3_column_text(stmt,0))??"";rc=sqlite3_step(stmt);}
                    if(rc!=101)Check(rc);
                    return result;
                } finally {sqlite3_finalize(stmt);}
            }
            public void Run(string sql,params string[] args)=>Execute(sql,false,args);
            public string Read(string sql,params string[] args)=>Execute(sql,true,args);
        }
    }
}
