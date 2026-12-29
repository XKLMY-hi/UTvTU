using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    public enum ProjectFormats { Unknown, Vsq3, Vsq4, Ust, Ustx, Midi, Ufdata, Musicxml, Svp };

    public static class Formats {
        const string ustMatch = "[#SETTING]";
        const string ustxMatchJson = "\"ustxVersion\":";
        const string ustxMatchYaml = "ustx_version:";
        const string vsq3Match = VSQx.vsq3NameSpace;
        const string vsq4Match = VSQx.vsq4NameSpace;
        const string midiMatch = "MThd";
        const string ufdataMatch = "\"formatVersion\":";
        const string musicxmlMatch = "score-partwise";

        public static ProjectFormats DetectProjectFormat(string file) {
            if (UstxCompatibility.IsUstxpFile(file)) return ProjectFormats.Unknown;
            string extension = Path.GetExtension(file);
            if (extension.Equals(".svp", System.StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".sv2", System.StringComparison.OrdinalIgnoreCase)) return ProjectFormats.Svp;
            var lines = new List<string>();
            using (var reader = new StreamReader(file)) {
                for (int i = 0; i < 10 && !reader.EndOfStream; ++i) {
                    lines.Add(reader.ReadLine());
                }
            }
            string contents = string.Join("\n", lines);
            if (contents.Contains(ustMatch)) {
                return ProjectFormats.Ust;
            } else if (contents.Contains(ustxMatchJson) || contents.Contains(ustxMatchYaml)) {
                return ProjectFormats.Ustx;
            } else if (contents.Contains(vsq3Match)) {
                return ProjectFormats.Vsq3;
            } else if (contents.Contains(vsq4Match)) {
                return ProjectFormats.Vsq4;
            } else if (contents.Contains(midiMatch)) {
                return ProjectFormats.Midi;
            } else if (contents.Contains(ufdataMatch)) {
                return ProjectFormats.Ufdata;
            } else if (contents.Contains(musicxmlMatch)) {
                return ProjectFormats.Musicxml;
            } else {
                return ProjectFormats.Unknown;
            }
        }

        /// <summary>
        /// Read project from files to a new UProject object, used by LoadProject and ImportTracks.
        /// </summary>
        /// <param name="files">Names of the files to be loaded</param>
        public static UProject? ReadProject(string[] files){
            if (files.Length < 1) {
                return null;
            }
            if (files.Any(UstxCompatibility.IsUstxpFile))
                throw new MessageCustomizableException("Migrate this legacy file to UTV first.",
                    "<translate:utv.migrate.required>", new FileFormatException(files[0]), false);
            if (UtvProject.IsProject(files[0])) return UtvProject.OpenCopy(files[0]);
            if (UstxCompatibility.IsUstxFile(files[0])) {
                return UstxCompatibility.Load(files[0]);
            }
            ProjectFormats format = DetectProjectFormat(files[0]);
            UProject? project = null;
            switch (format) {
                case ProjectFormats.Ustx:
                    project = UstxCompatibility.Load(files[0]);
                    break;
                case ProjectFormats.Vsq3:
                case ProjectFormats.Vsq4:
                    project = VSQx.Load(files[0]);
                    break;
                case ProjectFormats.Ust:
                    project = Ust.Load(files);
                    break;
                case ProjectFormats.Midi:
                    project = MidiWriter.LoadProject(files[0]);
                    break;
                case ProjectFormats.Ufdata:
                    project = Ufdata.Load(files[0]);
                    break;
                case ProjectFormats.Musicxml:
                    project = MusicXML.LoadProject(files[0]);
                    break;
                case ProjectFormats.Svp:
                    project = SVP.Load(files[0]);
                    break;
                default:
                    throw new FileFormatException("Unknown file format");
            }
            return project;
        }

        /// <summary>
        /// Load project from files.
        /// </summary>
        /// <param name="files">Names of the files to be loaded</param>
        public static void LoadProject(string[] files) {
            UProject project = ReadProject(files);
            if (project != null) {
                bool detached = string.IsNullOrEmpty(project.FilePath) && !project.Saved &&
                    string.Equals(Path.GetExtension(files[0]), ".utv", System.StringComparison.OrdinalIgnoreCase);
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project) { FromRecovery = detached });
            }
        }


        /// <summary>
        /// Read multiple projects for importing tracks
        /// </summary>
        /// <param name="files">Names of the files to be loaded</param>
        /// <returns></returns>
        public static UProject[] ReadProjects(string[] files){
            if (files == null || files.Length < 1) {
                return new UProject[0];
            }
            return files
                .Select(file => ReadProject(new string[] { file }))
                .Where(p => p != null)
                .Cast<UProject>()
                .ToArray();
        }

        /// <summary>
        /// Load project from backup file.
        /// </summary>
        /// <param name="files">Names of the files to be loaded</param>
        public static void RecoveryProject(string[] files) {
            var project = ReadProject(files);
            if (project != null) {
                // A recovered copy must never save through to a log, backup, or guessed original path.
                // UTV recovery has already restored the step history. Keep that history attached.
                project.FilePath = string.Empty;
                project.Saved = false;
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project) { FromRecovery = true });
            }
        }

        /// <summary>
        /// Import tracks from files to the current existing editing project.
        /// </summary>
        /// <param name="project">The current existing editing project</param>
        /// <param name="loadedProjects">loaded project objects to be imported</param>
        /// <param name="importTempo">If set to true, the tempo of the imported project will be used</param>
        /// <exception cref="FileFormatException"></exception>
        public static void ImportTracks(UProject project, UProject[] loadedProjects, bool importTempo = true) {
            if (loadedProjects == null || loadedProjects.Length < 1) {
                return;
            }
            var manager = DocManager.Inst;
            if (manager.Project != project || manager.HasOpenUndoGroup)
                throw new System.InvalidOperationException("Finish the active edit before importing tracks.");
            var commands = PrepareImport(project, loadedProjects, importTempo);
            manager.StartUndoGroup("menu.file.importtracks", deferValidate:true);
            try {
                foreach (var command in commands) manager.ExecuteCmd(command);
                project.ValidateFull();
                manager.ActiveUndoGroup!.DeferValidate = false;
            } catch {
                manager.RollBackUndoGroup();
                throw;
            } finally {
                manager.EndUndoGroup();
            }
        }

        // Only fresh file loads are consumed here. Keep audio resolved against the source
        // project and give copied plugin instances distinct identities.
        static List<UCommand> PrepareImport(UProject project, UProject[] sources, bool importTempo) {
            if (sources.Contains(project) || sources.Distinct().Count() != sources.Length ||
                    sources.Any(p => p.parts.Any(part => (uint)part.trackNo >= (uint)p.tracks.Count)))
                throw new InvalidDataException("Invalid track import.");
            var commands = new List<UCommand>();
            var expressions = sources.SelectMany(p => p.expressions.Values)
                .Where(e => !project.expressions.ContainsKey(e.abbr)).DistinctBy(e => e.abbr)
                .Select(e => Yaml.DefaultSerializer.Serialize(e)).ToArray();
            if (importTempo || expressions.Length != 0) {
                var edit = new ImportEdit(importTempo ? ImportSettings.Read(project) : null,
                    importTempo ? ImportSettings.Read(sources[0]) : null, expressions);
                var timing = ImportSettings.Read(project);
                edit.Verify(ref timing, project.expressions.Keys.ToHashSet(), true);
                commands.Add(new ImportSettingsCommand(project, edit));
            }
            int offset = project.tracks.Count;
            foreach (var source in sources) {
                int index = offset;
                foreach (var track in source.tracks) {
                    track.TrackNo = index++;
                    foreach (var slot in track.VstSlots) slot.InstanceId = System.Guid.NewGuid();
                    commands.Add(new AddTrackCommand(project, track));
                }
                foreach (var part in source.parts) {
                    part.trackNo += offset;
                    if (part is UWavePart { instrument: { } clip }) clip.InstanceId = System.Guid.NewGuid();
                    commands.Add(new AddPartCommand(project, part));
                }
                offset = index;
            }
            return commands;
        }

        public static void OpenCombined(string[] files) {
            var sources = ReadProjects(files);
            if (sources.Length != files.Length || sources.Length < 2)
                throw new InvalidDataException("Expected multiple projects.");
            var project = Ustx.Create();
            project.tracks.Clear();
            foreach (var command in PrepareImport(project, sources, true)) command.Execute();
            project.ValidateFull();
            DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            DocManager.Inst.MarkProjectModified();
        }

        /// <summary>
        /// Import tracks from files to the current existing editing project.
        /// </summary>
        /// <param name="project">The current existing editing project</param>
        /// <param name="files">Names of the files to be imported</param>
        /// <param name="importTempo">If set to true, the tempo of the imported project will be used</param>
        /// <exception cref="FileFormatException"></exception>
        public static void ImportTracks(UProject project, string[] files, bool importTempo = true) {
            if (files == null || files.Length < 1) {
                return;
            }
            UProject[] loadedProjects = files
                .Select(file => ReadProject(new string[] { file }))
                .Where(p => p != null)
                .Cast<UProject>()
                .ToArray();
            ImportTracks(project, loadedProjects, importTempo);
        }
    }
}
