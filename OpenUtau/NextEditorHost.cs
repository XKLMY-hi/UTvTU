using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Util;
using UTvTU.Next.Editor;
using static OpenUtau.App.Views.MessageBox;
using static OpenUtau.App.ThemeManager;

namespace OpenUtau.App;

internal sealed class NextEditorHost : ICmdSubscriber {
    readonly NextProjectSession session = new();
    readonly DocManager doc = DocManager.Inst;
    readonly DispatcherTimer autosave = new() { Interval = TimeSpan.FromSeconds(30) };
    readonly bool previousRecovery;
    public EditorWindow Window { get; }

    public NextEditorHost(string[]? paths, bool demo) {
        previousRecovery = doc.EnableUtvRecovery;
        session.Load(paths, demo);
        Window = new EditorWindow(session, Handle, GetString);
        autosave.Tick += (_, _) => doc.AutoSave();
        Window.Opened += (_, _) => {
            doc.EnableUtvRecovery = true;
            doc.AddSubscriber(this);
            autosave.Start();
            Remember();
        };
        Window.Closed += (_, _) => {
            autosave.Stop();
            doc.RemoveSubscriber(this);
            PlaybackManager.Inst.StopPlayback();
            UtvProject.CloseRecovery(doc.Project);
            doc.EnableUtvRecovery = previousRecovery;
        };
    }

    void Remember() {
        if (!string.IsNullOrEmpty(doc.Project.FilePath)) Preferences.AddRecentFileIfEnabled(doc.Project.FilePath);
    }

    public void OnNext(UCommand cmd, bool isUndo) {
        if (cmd is ErrorMessageNotification error) {
            Dispatcher.UIThread.Post(async () => {
                if (Window.IsVisible) await ShowError(Window, error.e);
            });
        }
    }

    async Task<bool> Handle(FileAction action) {
        try {
            if (action is FileAction.Save or FileAction.SaveAs) return await Save(action == FileAction.SaveAs);
            string[]? paths = null;
            if (action == FileAction.Open) {
                paths = await FilePicker.OpenFilesAboutProject(Window, "menu.file.open", FilePicker.ProjectFiles,
                    FilePicker.UTV, FilePicker.USTXP, FilePicker.USTX, FilePicker.VSQX, FilePicker.UST,
                    FilePicker.MIDI, FilePicker.UFDATA, FilePicker.MUSICXML, FilePicker.SVP);
                if (paths == null || paths.Length == 0) return false;
            }
            if (session.Dirty) {
                var answer = await Show(Window, GetString("dialogs.exitsave.message"), GetString("dialogs.exitsave.caption"),
                    MessageBoxButtons.YesNoCancel);
                if (answer != MessageBoxResult.No &&
                    (answer != MessageBoxResult.Yes || !await Save(false) || session.Dirty)) return false;
            }
            if (action != FileAction.Close) {
                session.Load(paths);
                Remember();
            }
            return true;
        } catch (Exception error) {
            await ShowError(Window, error);
            return false;
        }
    }

    async Task<bool> Save(bool saveAs) {
        var project = doc.Project;
        bool Current() => ReferenceEquals(project, doc.Project) && !doc.HasOpenUndoGroup && Window.IsVisible;
        var file = project.FilePath;
        bool IsUtv(string path) => string.Equals(Path.GetExtension(path), ".utv", StringComparison.OrdinalIgnoreCase);
        if (saveAs || string.IsNullOrEmpty(file) || !(IsUtv(file) || Ustxp.IsUstxpFile(file))) {
            file = await FilePicker.SaveProjectAs(Window);
        }
        if (!Current() || string.IsNullOrEmpty(file)) return false;
        bool overwrite = !string.Equals(file, project.FilePath, StringComparison.OrdinalIgnoreCase) && File.Exists(file);
        if (overwrite && (await Show(Window, string.Format(GetString("project.replace"), file),
                GetString("menu.file.saveas"), MessageBoxButtons.YesNo) != MessageBoxResult.Yes || !Current())) return false;
        bool partial = false;
        if (IsUtv(file)) {
            var counts = doc.GetUtvCopyCounts();
            partial = counts.Omitted > 0;
            if (partial) {
                var warning = string.Format(GetString("utv.save.partial"), counts.Omitted, counts.Undo, counts.Redo);
                if (await Show(Window, warning, "UTV", MessageBoxButtons.YesNo) != MessageBoxResult.Yes ||
                    !Current() || counts != doc.GetUtvCopyCounts()) return false;
            }
        }
        if (!session.Save(file, partial, overwrite)) return false;
        Remember();
        Preferences.Default.RecentOpenProjectDirectory = Path.GetDirectoryName(file)!;
        Preferences.TrySave();
        return true;
    }
}
