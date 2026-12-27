using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Api;
using OpenUtau.Classic;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Lib;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Core {
    public struct ValidateOptions {
        public bool SkipTiming;
        public UPart Part;
        public bool SkipPhonemizer;
        public bool SkipPhoneme;
    }

    public class DocManager : SingletonBase<DocManager> {
        DocManager() {
            Project = new UProject();
        }

        private Thread mainThread;
        private TaskScheduler mainScheduler;

        public int playPosTick = 0;
        public int rangeStartTick = 0;
        public int rangeEndTick = 0;

        public TaskScheduler MainScheduler => mainScheduler;
        long documentRevision;
        public Pipeline.DocRevision Revision => new(Interlocked.Read(ref documentRevision));
        internal Pipeline.PhraseSourceBuilder PhraseBuilder { get; private set; }
        public Action<Action> PostOnUIThread { get; set; }
        public Plugin[] Plugins { get; private set; }
        public PhonemizerFactory[] PhonemizerFactories { get; private set; }
        public UProject Project { get; private set; }
        public bool HasOpenUndoGroup => undoGroup != null;
        public List<UPart>? PartsClipboard { get; set; }
        public List<UNote>? NotesClipboard { get; set; }
        public CurveSelection? CurvesClipboard { get; set; }
        internal PhonemizerRunner PhonemizerRunner { get; private set; }
        public List<Type> ExternalBatchEditTypes { get; private set; } = new List<Type>();

        public void Initialize(Thread mainThread, TaskScheduler mainScheduler) => Initialize(mainThread, mainScheduler, false);

        public void Initialize(Thread mainThread, TaskScheduler mainScheduler, bool asyncPhraseBuilds) {
            AppDomain.CurrentDomain.UnhandledException += new UnhandledExceptionEventHandler((sender, args) => {
                CrashSave();
            });
            SearchAllPlugins();
            SearchAllLegacyPlugins();
            this.mainThread = mainThread;
            this.mainScheduler = mainScheduler;
            PhonemizerRunner = new PhonemizerRunner(mainScheduler);
            PhraseBuilder?.Dispose();
            PhraseBuilder = asyncPhraseBuilds ? new Pipeline.PhraseSourceBuilder(mainScheduler) : null;
            _ = ReloadJsPhonemizersAsync();
        }

        public void SearchAllLegacyPlugins() {
            try {
                var stopWatch = Stopwatch.StartNew();
                Plugins = PluginLoader.LoadAll(PathManager.Inst.PluginsPath);
                stopWatch.Stop();
                Log.Information($"Search all legacy plugins: {stopWatch.Elapsed}");
            } catch (Exception e) {
                Log.Error(e, "Failed to search legacy plugins.");
                Plugins = new Plugin[0];
            }
        }

        public void SearchAllPlugins() {
            const string kBuiltin = "OpenUtau.Plugin.Builtin.dll";
            var stopWatch = Stopwatch.StartNew();
            var files = new List<string>();
            try {
                files.Add(Path.Combine(Path.GetDirectoryName(AppContext.BaseDirectory), kBuiltin));
                Directory.CreateDirectory(PathManager.Inst.PluginsPath);
                string oldBuiltin = Path.Combine(PathManager.Inst.PluginsPath, kBuiltin);
                if (File.Exists(oldBuiltin)) {
                    File.Delete(oldBuiltin);
                }
                SearchPluginInternal(PathManager.Inst.PluginsPath, files);
            } catch (Exception e) {
                Log.Error(e, "Failed to search plugins.");
            }
            foreach (var file in files) {
                Assembly assembly;
                try {
                    if (!LibraryLoader.IsManagedAssembly(file)) {
                        Log.Information($"Skipping {file}");
                        continue;
                    }
                    assembly = Assembly.LoadFile(file);
                    foreach (var type in assembly.GetExportedTypes()) {
                        if (!type.IsAbstract && type.IsSubclassOf(typeof(Phonemizer))) {
                            PhonemizerFactory.Get(type);
                        }
                        if (Path.GetFileName(file) != kBuiltin
                            && typeof(BatchEdit).IsAssignableFrom(type)
                            && !type.IsInterface
                            && !type.IsAbstract
                            && type.GetConstructor(Type.EmptyTypes) != null) {
                            ExternalBatchEditTypes.Add(type);
                        }
                    }
                } catch (Exception e) {
                    Log.Warning(e, $"Failed to load {file}.");
                    continue;
                }
            }
            foreach (var type in GetType().Assembly.GetExportedTypes()) {
                if (!type.IsAbstract && type.IsSubclassOf(typeof(Phonemizer))) {
                    PhonemizerFactory.Get(type);
                }
            }
            PhonemizerFactory.BuildList();
            stopWatch.Stop();
            Log.Information($"Search all plugins: {stopWatch.Elapsed}");
        }
        readonly SemaphoreSlim packageReloadGate = new(1, 1);
        int packageReloadGeneration;
        public Task ReloadJsPhonemizersAsync() {
            int generation = Interlocked.Increment(ref packageReloadGeneration);
            return Task.Run(async () => {
                await packageReloadGate.WaitAsync().ConfigureAwait(false);
                try {
                    if (generation != Volatile.Read(ref packageReloadGeneration)) return;
                    Js.JsPhonemizerFactory.RegisterInstalled();
                    void Apply() {
                        if (generation != Volatile.Read(ref packageReloadGeneration)) return;
                        PhonemizerFactory.BuildList();
                        bool affected = false;
                        foreach (var track in Project.tracks) {
                            string id = track.Phonemizer.Id.StartsWith("js:") ? track.Phonemizer.Id : track.phonemizer;
                            if (id?.StartsWith("js:") == true && PhonemizerFactory.Get(id) is { } factory) {
                                track.Phonemizer = factory.Create(); affected = true;
                            }
                        }
                        affected |= Project.parts.OfType<UVoicePart>().Any(part => part.notes.Any(note => note.PhonemizerOverride?.StartsWith("js:") == true));
                        if (affected) foreach (var part in Project.parts.OfType<UVoicePart>()) part.ResetOverridePhonemizers();
                        if (affected) { Project.ValidateFull(); ExecuteCmd(new PreRenderNotification()); }
                        Publish(new PackagesChangedNotification { PhonemizersReloaded = true });
                    }
                    if (PostOnUIThread != null) PostOnUIThread(Apply);
                    else if (mainScheduler != null) _ = Task.Factory.StartNew(Apply, CancellationToken.None, TaskCreationOptions.None, mainScheduler);
                    else Apply();
                } catch (Exception e) { Log.Error(e, "Failed to reload JavaScript phonemizers."); }
                finally { packageReloadGate.Release(); }
            });
        }

        private void SearchPluginInternal(string path, List<string> result) {
            if (Directory.EnumerateFiles(path, "plugin.txt", SearchOption.TopDirectoryOnly).Any()) {
                return;
            }
            result.AddRange(Directory.EnumerateFiles(path, "*.dll", SearchOption.TopDirectoryOnly));
            var directories = Directory.EnumerateDirectories(path, "*", SearchOption.TopDirectoryOnly);
            foreach (var directory in directories) {
                SearchPluginInternal(directory, result);
            }
        }

        #region Command Queue

        readonly Deque<UCommandGroup> undoQueue = new Deque<UCommandGroup>();
        readonly Deque<UCommandGroup> redoQueue = new Deque<UCommandGroup>();
        UCommandGroup? undoGroup = null;
        UCommandGroup? savedPoint = null;
        UCommandGroup? autosavedPoint = null;
        public bool Recovered { get; set; } = false; // Flag to not overwrite backup file
        public bool EnableUtvRecovery { get; set; }
        bool modifiedOutsideHistory;

        public bool ChangesSaved {
            get {
                return (Project.Saved || (Project.tracks.Count <= 1 && Project.parts.Count == 0)) &&
                    (undoQueue.Count > 0 && savedPoint == undoQueue.Last() || undoQueue.Count == 0 && savedPoint == null) &&
                    !Recovered && !modifiedOutsideHistory && (undoGroup == null || undoGroup.Commands.Count == 0);
            }
        }

        // Start recording before the user picks a file format. A plain project's
        // recorder is scoped to this load and never enables UTV recovery or changes USTXP.
        internal Format.UtvHistory CopyHistory { get; private set; } = new();

        // Only an explicitly confirmed save may stop at an unsupported gesture.
        public (int Undo, int Redo, int Omitted) GetUtvCopyCounts() {
            int undo = undoQueue.Reverse().TakeWhile(CopyHistory.CanPersist).Count();
            int redo = redoQueue.Reverse().TakeWhile(CopyHistory.CanPersist).Count();
            int omitted = undoQueue.Count + redoQueue.Count - undo - redo;
            return (undo, redo, omitted);
        }

        internal Format.UtvHistory.Document CaptureUtvHistory(UProject project, Format.UtvHistory history, bool allowPartial = false) {
            if (Project != project || HasOpenUndoGroup) throw new InvalidOperationException("Finish the active gesture before saving UTV history.");
            if (allowPartial) {
                var (undo,redo,_) = GetUtvCopyCounts();
                return history.Capture(project,undoQueue.Skip(undoQueue.Count - undo)
                    .Concat(redoQueue.Reverse().Take(redo)).ToArray(),undo);
            }
            return history.Capture(project, undoQueue.Concat(redoQueue.Reverse()).ToArray(), undoQueue.Count);
        }

        public UCommandGroup? ActiveUndoGroup => undoGroup;

        /// <summary>
        /// 标记工程已修改——混音台推子/声像/Mute/Solo、MixFx 滑杆等**直接改模型**
        /// （不进 undo 队列）的路径必须调用：否则 ChangesSaved 误判 true →
        /// 退出不提示保存、30s autosave 跳过 → 静默丢 mixer 改动。
        /// </summary>
        public void MarkProjectModified() {
            if (Project == null) return;
            Format.UtvProject.InvalidateRecovery(Project);
            modifiedOutsideHistory = true;
            Project.Saved = false;
            // 哨兵：使 autosave 跳过条件（undoQueue.LastOrDefault() == autosavedPoint）失效
            autosavedPoint = new UCommandGroup(null, false);
        }


        private void CrashSave() {
            try {
                if (Project == null) {
                    Log.Warning("Crash save project is null.");
                    return;
                }
                bool untitled = string.IsNullOrEmpty(Project.FilePath);
                if (untitled) {
                    Directory.CreateDirectory(PathManager.Inst.BackupsPath);
                }
                string dir = untitled
                    ? PathManager.Inst.BackupsPath
                    : Path.GetDirectoryName(Project.FilePath);
                string filename = untitled
                    ? "Untitled"
                    : Path.GetFileNameWithoutExtension(Project.FilePath);
                string backup = Path.Join(dir, filename + "-backup.ustxp");
                Log.Information($"Saving backup {backup}.");
                if (Format.Ustxp.TryAutoSave(backup, Project)) {
                    Log.Information($"Saved backup {backup}.");
                } else {
                    Log.Warning("Backup was not persisted: {Path}", backup);
                }
            } catch (Exception e) {
                Log.Error(e, "Save backup failed.");
            }
        }

        public void AutoSave(Action? onBackupFile = null) {
            if (Project == null) {
                return;
            }
            // A live drag can still roll back. Back up only completed UTV gestures.
            if (HasOpenUndoGroup && (EnableUtvRecovery || Format.UtvHistory.For(Project) != null)) return;
            if (EnableUtvRecovery && Format.UtvProject.HasCurrentRecovery(Project)) return;
            if (undoQueue.LastOrDefault() == autosavedPoint && (undoGroup == null || undoGroup.Commands.Count == 0)) {
                Log.Information("Autosave skipped.");
                return;
            }
            try {
                bool untitled = string.IsNullOrEmpty(Project.FilePath);
                if (untitled) {
                    Directory.CreateDirectory(PathManager.Inst.BackupsPath);
                }
                string dir = untitled
                    ? PathManager.Inst.BackupsPath
                    : Path.GetDirectoryName(Project.FilePath);
                string filename = untitled
                    ? "Untitled"
                    : Path.GetFileNameWithoutExtension(Project.FilePath);

                if (filename.EndsWith("-autosave", StringComparison.OrdinalIgnoreCase) &&
                        Path.GetExtension(Project.FilePath).Equals(".ustxp", StringComparison.OrdinalIgnoreCase)) {
                    onBackupFile?.Invoke();
                    return;
                }
                string backup = Path.Join(dir, filename + "-autosave.ustxp");
                Log.Information($"Autosave {backup}.");
                if (Format.Ustxp.TryAutoSave(backup, Project)) {
                    Log.Information($"Autosaved {backup}.");
                    autosavedPoint = undoQueue.LastOrDefault();
                } else {
                    Log.Warning("Autosave was not persisted; will retry: {Path}", backup);
                }
            } catch (Exception e) {
                Log.Error(e, "Autosave failed.");
            }
        }

        /// <summary>
        /// 命令统一入口。**命令层统一锚定所属线程**：非主线程调用一律经
        /// <see cref="PostOnUIThread"/> 投递回 UI 线程，而不是让每个调用点自己包一层
        /// 调度（上游 832aea2c 是在 7 处渲染回调里逐点包 <c>Task.StartNew(MainScheduler)</c>；
        /// 那种做法漏一处就复发，且 MainScheduler 为 null 时 StartNew 会直接抛，
        /// 故此处保留我们的集中口径，只补"投递通道缺失"这一个缺口）。
        /// </summary>
        public void ExecuteCmd(UCommand cmd) {
            if (mainThread != Thread.CurrentThread) {
                if (!(cmd is ProgressBarNotification or PhraseRenderStateNotification or RebuildPhraseBlocksNotification)) {
                    Log.Warning($"{cmd} not on main thread");
                }
                if (PostOnUIThread != null) {
                    PostOnUIThread(() => ExecuteCmd(cmd));
                } else {
                    // 无头/测试宿主/启动早期可能还没装投递通道：就地执行，绝不 NRE。
                    Log.Warning("PostOnUIThread is not set; executing the command inline.");
                    ExecuteCmdCore(cmd);
                }
                return;
            }
            ExecuteCmdCore(cmd);
        }

        private void ExecuteCmdCore(UCommand cmd) {
            if (cmd is not UNotification && cmd.AffectsSynthesis) {
                Interlocked.Increment(ref documentRevision);
                Pipeline.DocumentSnapshotStore.Inst.ForgetAll();
                Pipeline.DocumentSnapshotStore.Inst.SetRevision(Revision);
            }
            if (cmd is UNotification) {
                if (cmd is SaveProjectNotification saveProjectNotif) {
                    if (undoGroup != null) EndUndoGroup();
                    string path = string.IsNullOrEmpty(saveProjectNotif.Path) ? Project.FilePath : saveProjectNotif.Path;
                    if (string.Equals(Path.GetExtension(path), ".utv", StringComparison.OrdinalIgnoreCase)) {
                        try {
                            if (string.Equals(path,Project.FilePath,StringComparison.OrdinalIgnoreCase)) {
                                Format.UtvProject.SaveExisting(path,Project,allowPartialHistory:saveProjectNotif.AllowPartialHistory);
                            } else {
                                Format.UtvProject.SaveAs(path,Project,saveProjectNotif.AllowPartialHistory,saveProjectNotif.Overwrite);
                            }
                            Recovered = false;
                            if (!string.IsNullOrEmpty(Preferences.Default.RecoveryPath)) {
                                Preferences.Default.RecoveryPath = string.Empty;
                                Preferences.TrySave();
                            }
                        } catch (Exception ex) {
                            ExecuteCmd(new ErrorMessageNotification(ex));
                            return;
                        }
                    } else {
                        if (!Format.Ustxp.Save(path,Project)) return;
                        Format.UtvProject.Detach(Project);
                    }
                    savedPoint = undoQueue.LastOrDefault();
                    saveProjectNotif.Path = Project.FilePath;
                    modifiedOutsideHistory = false;
                    saveProjectNotif.Succeeded = true;
                } else if (cmd is LoadProjectNotification notification) {
                    pendingVstEdits.Clear();
                    if (EnableUtvRecovery && Project != null && Project != notification.project)
                        Format.UtvProject.CloseRecovery(Project);
                    Pipeline.DocumentSnapshotStore.Inst.ForgetAll();
                    undoQueue.Clear();
                    redoQueue.Clear();
                    undoGroup = null;
                    savedPoint = null;
                    autosavedPoint = null;
                    Project = notification.project;
                    Recovered = notification.FromRecovery;
                    modifiedOutsideHistory = false;
                    CopyHistory = Format.UtvHistory.For(Project) ?? new Format.UtvHistory();
                    if (Format.UtvHistory.For(Project) is { } history) {
                        foreach (var group in history.Groups.Take(history.Cursor)) undoQueue.AddToBack(group);
                        foreach (var group in history.Groups.Skip(history.Cursor).Reverse()) redoQueue.AddToBack(group);
                        savedPoint = undoQueue.LastOrDefault();
                    }
                    playPosTick = 0;
                    rangeStartTick = 0;
                    rangeEndTick = 0;
                } else if (cmd is SetPlayPosTickNotification setPlayPosTickNotif) {
                    playPosTick = setPlayPosTickNotif.playPosTick;
                } else if (cmd is SetRangeSelectionNotification setRange) {
                    rangeStartTick = setRange.startTick;
                    rangeEndTick = setRange.endTick;
                } else if (cmd is SingersChangedNotification) {
                    SingerManager.Inst.SearchAllSingers();
                } else if (cmd is PackagesChangedNotification packages && !packages.PhonemizersReloaded) {
                    _ = ReloadJsPhonemizersAsync();
                    return;
                } else if (cmd is ValidateProjectNotification) {
                    Project.ValidateFull();
                } else if (cmd is SingersRefreshedNotification || cmd is OtoChangedNotification) {
                    foreach (var track in Project.tracks) {
                        track.OnSingerRefreshed();
                    }
                    Project.ValidateFull();
                    if (cmd is OtoChangedNotification) {
                        ExecuteCmd(new PreRenderNotification());
                    }
                }
                Publish(cmd);
                if (!cmd.Silent) {
                    Log.Information($"Publish notification {cmd}");
                }
                return;
            }
            if (undoGroup == null) {
                Log.Error($"No active UndoGroup {cmd}");
                return;
            }
            // Subscribers may finish the gesture or load another project while
            // handling Publish. Keep the command's validation tied to its owner.
            var commandGroup = undoGroup;
            var commandProject = Project;
            commandGroup.Commands.Add(cmd);
            lock (commandProject) {
                CopyHistory.Execute(cmd);
            }
            if (!cmd.Silent) {
                Log.Information($"ExecuteCmd {cmd}");
            }
            Publish(cmd);
            if (ReferenceEquals(commandProject, Project) && !commandGroup.DeferValidate && cmd.AffectsSynthesis) {
                commandProject.Validate(cmd.ValidateOptions);
            }
        }

        readonly Queue<Action> pendingVstEdits = new();
        internal void RecordVstEdit(Action edit) {
            if (HasOpenUndoGroup) pendingVstEdits.Enqueue(edit);
            else edit();
        }

        public void StartUndoGroup(string? nameKey = null, bool deferValidate = false) {
            if (undoGroup != null) {
                Log.Error("undoGroup already started");
                EndUndoGroup();
            }
            undoGroup = new UCommandGroup(nameKey, deferValidate);
            Log.Information("undoGroup started");
        }

        public void EndUndoGroup() {
            if (undoGroup == null) {
                Log.Error("No active undoGroup to end.");
                return;
            }
            if (undoGroup.Commands.Count > 0) {
                CopyHistory.CompleteGesture(undoGroup);
                undoQueue.AddToBack(undoGroup);
                redoQueue.Clear();
            }
            while (undoQueue.Count > Util.Preferences.Default.UndoLimit) {
                var retired = undoQueue.RemoveFromFront();
                Format.UtvHistory.For(Project)?.RetireAppliedGroup(retired);
            }
            bool affectsSynthesis = undoGroup.Commands.Any(cmd => cmd.AffectsSynthesis);
            if (undoGroup.DeferValidate && affectsSynthesis) {
                Project.ValidateFull();
            }
            if (Format.UtvHistory.For(Project) == null)
                undoGroup.Merge();
            var finished = undoGroup;
            undoGroup = null;
            if (EnableUtvRecovery && finished.Commands.Count > 0)
                Format.UtvProject.RecordRecovery(Project,finished,"edit",undoQueue.Count);
            Log.Information("undoGroup ended");
            Publish(new CommandHistoryChangedNotification());
            if (affectsSynthesis) ExecuteCmd(new PreRenderNotification());
            while (!HasOpenUndoGroup && pendingVstEdits.TryDequeue(out var edit)) edit();
        }

        public void RollBackUndoGroup() {
            if (undoGroup == null) {
                Log.Error("No active undoGroup to rollback.");
                return;
            }
            for (int i = undoGroup.Commands.Count - 1; i >= 0; i--) {
                var cmd = undoGroup.Commands[i];
                cmd.Unexecute();
                if (i == 0 && undoGroup.Commands.Any(c => c.AffectsSynthesis)) {
                    Project.ValidateFull();
                }
                Publish(cmd, true);
            }
            undoGroup.Commands.Clear();
        }

        public void Undo() {
            if (undoGroup != null) EndUndoGroup();
            if (undoQueue.Count == 0) {
                return;
            }
            var group = undoQueue.RemoveFromBack();
            if (group.Commands.Any(c => c.AffectsSynthesis)) {
                Interlocked.Increment(ref documentRevision);
                Pipeline.DocumentSnapshotStore.Inst.ForgetAll();
                Pipeline.DocumentSnapshotStore.Inst.SetRevision(Revision);
            }
            for (int i = group.Commands.Count - 1; i >= 0; i--) {
                var cmd = group.Commands[i];
                cmd.Unexecute();
                if (i == 0 && group.Commands.Any(c => c.AffectsSynthesis)) {
                    Project.ValidateFull();
                }
                Publish(cmd, true);
            }
            redoQueue.AddToBack(group);
            if (EnableUtvRecovery) Format.UtvProject.RecordRecovery(Project,group,"undo",undoQueue.Count);
            Publish(new CommandHistoryChangedNotification());
            if (group.Commands.Any(c => c.AffectsSynthesis)) ExecuteCmd(new PreRenderNotification());
        }

        public void Redo() {
            if (undoGroup != null) EndUndoGroup();
            if (redoQueue.Count == 0) {
                return;
            }
            var group = redoQueue.RemoveFromBack();
            if (group.Commands.Any(c => c.AffectsSynthesis)) {
                Interlocked.Increment(ref documentRevision);
                Pipeline.DocumentSnapshotStore.Inst.ForgetAll();
                Pipeline.DocumentSnapshotStore.Inst.SetRevision(Revision);
            }
            for (var i = 0; i < group.Commands.Count; i++) {
                var cmd = group.Commands[i];
                cmd.Execute();
                if (i == group.Commands.Count - 1 && group.Commands.Any(c => c.AffectsSynthesis)) {
                    Project.ValidateFull();
                }
                Publish(cmd);
            }
            undoQueue.AddToBack(group);
            if (EnableUtvRecovery) Format.UtvProject.RecordRecovery(Project,group,"redo",undoQueue.Count);
            Publish(new CommandHistoryChangedNotification());
            if (group.Commands.Any(c => c.AffectsSynthesis)) ExecuteCmd(new PreRenderNotification());
        }

        public bool GetUndoState(out string? key) {
            key = null;
            if (undoGroup?.Commands.Count > 0) {
                key = undoGroup.NameKey;
                return true;
            } else if (undoQueue.Count > 0) {
                key = undoQueue.Last().NameKey;
                return true;
            } else {
                return false;
            }
        }
        public bool GetRedoState(out string? key) {
            key = null;
            if (undoGroup?.Commands.Count > 0) return false;
            if (redoQueue.Count > 0) {
                key = redoQueue.Last().NameKey;
                return true;
            } else {
                return false;
            }
        }

        # endregion

        # region Command Subscribers

        private readonly object lockObj = new object();
        private readonly List<ICmdSubscriber> subscribers = new List<ICmdSubscriber>();

        public void AddSubscriber(ICmdSubscriber sub) {
            lock (lockObj) {
                if (!subscribers.Contains(sub)) {
                    subscribers.Add(sub);
                }
            }
        }

        public void RemoveSubscriber(ICmdSubscriber sub) {
            lock (lockObj) {
                if (subscribers.Contains(sub)) {
                    subscribers.Remove(sub);
                }
            }
        }

        private void Publish(UCommand cmd, bool isUndo = false) {
            if (cmd is LoadProjectNotification || cmd is TrackCommand) {
                TrackMixCommands.RefreshMuted(Project.tracks);
            }
            ICmdSubscriber[] snapshot;
            lock (lockObj) snapshot = subscribers.ToArray();
            // Track/view rebuilding can subscribe or dispose while receiving this command.
            foreach (var sub in snapshot) sub.OnNext(cmd, isUndo);
            if (cmd is TrackMixCommand mix) {
                // Notify the audio engine and views on execute AND undo/redo.
                foreach (var track in mix.Tracks) {
                    if (mix.Property is TrackMixProperty.Volume or TrackMixProperty.Mute or TrackMixProperty.Solo) {
                        Publish(new VolumeChangeNotification(track.TrackNo, track.Muted ? -24 : track.Volume));
                    } else if (mix.Property == TrackMixProperty.Pan) {
                        Publish(new PanChangeNotification(track.TrackNo, track.Pan * 100));
                    }
                }
                Publish(new TrackMixChangedNotification(Project, mix.Tracks), isUndo);
            } else if (cmd is TrackCommand) {
                foreach (var track in Project.tracks) {
                    Publish(new VolumeChangeNotification(track.TrackNo, track.Muted ? -24 : track.Volume));
                }
                Publish(new TrackMixChangedNotification(Project, Project.tracks.ToArray()), isUndo);
            }
        }

        #endregion
    }
}
