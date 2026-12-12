using System;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using OpenUtau.App.Controls;
using OpenUtau.App.Editing;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.Ustx;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Util;
using UTvTU.Next.Editor;
using static OpenUtau.App.ThemeManager;

namespace OpenUtau.App;

internal sealed class NextEditorHost : ICmdSubscriber {
    readonly NextProjectSession session = new();
    readonly DocManager doc = DocManager.Inst;
    readonly DispatcherTimer autosave = new() { Interval = TimeSpan.FromSeconds(30) };
    readonly bool previousRecovery;
    PianoRoll? piano;
    MixerControl? mixer;
    PlaybackViewModel? playback;
    UVoicePart? selected;
    bool updatePending;
    public EditorWindow Window { get; }

    public NextEditorHost(string[]? paths, bool demo) {
        previousRecovery = doc.EnableUtvRecovery;
        session.Load(paths, demo);
        Window = new EditorWindow(session, Handle, GetString) { PickSinger = PickSinger };
        Window.OpenSingers = () => OpenTool("singers");
        Window.AddTool("menu.tools.singers", Window.OpenSingers);
        Window.AddTool("prefs.caption", () => OpenTool("preferences"));
        Window.AddTool("next.render", () => OpenTool("render"), true);
        Window.Navigate = Navigate;
        Window.CreatePart = CreatePart;
        Window.FinishInput = () => piano?.CancelActiveInput();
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
            DisposePages();
            PlaybackManager.Inst.StopPlayback();
            UtvProject.CloseRecovery(doc.Project);
            doc.EnableUtvRecovery = previousRecovery;
        };
    }

    async Task PickSinger(int index) {
        var project = doc.Project;
        if (index < 0 || index >= project.tracks.Count) return;
        var track = project.tracks[index];
        try {
            using var model = new SingerPickerViewModel(track.Singer);
            var picker = new SingerPicker { DataContext = model };
            var dialog = new NextToolWindow(Window) {
                Title = GetString("command.track.singer"), Width = 430, Height = 540,
                MinWidth = 340, MinHeight = 360, Content = picker
            };
            USinger? chosen = null;
            bool apply = false, manage = false;
            picker.Chosen += singer => { chosen = singer; apply = true; dialog.Close(); };
            picker.ClearRequested += () => { apply = true; dialog.Close(); };
            picker.CloseRequested += dialog.Close;
            picker.ManageRequested += () => { manage = true; dialog.Close(); };
            dialog.Opened += (_, _) => { model.Open(); picker.FocusSearch(); };
            await dialog.ShowDialog(Window);
            if (manage) Window.OpenSingers?.Invoke();
            if (!apply || !ReferenceEquals(project, doc.Project) || !project.tracks.Contains(track)) return;
            // Keep the singer, phonemizer and renderer changes in the same undo group.
            using var header = new TrackHeaderViewModel(track);
            using var command = header.SelectSingerCommand.Execute(chosen!).Subscribe();
        } catch (Exception error) {
            if (Window.IsVisible) await Report(error);
        }
    }

    internal async void OpenTool(string tool) {
        try {
            if (tool == "preferences") {
                await new NextSettingsWindow(Window).ShowDialog(Window);
            } else if (tool == "singers") {
                await new SingersDialog { DataContext = new SingersViewModel() }.ShowDialog(Window);
            } else {
                PlaybackManager.Inst.StopPlayback();
                await new RenderWindow().ShowDialog(Window);
            }
            if (Window.IsVisible) Window.UpdateSession();
        } catch (Exception error) {
            if (Window.IsVisible) await Report(error);
        }
    }

    void DisposePages() {
        selected = null;
        piano?.Dispose();
        piano = null;
        playback?.Dispose();
        playback = null;
        mixer?.Shutdown();
        mixer = null;
    }

    void Navigate(EditorPage page, int? index) {
        try {
            piano?.CancelActiveInput();
            if (page == EditorPage.Arrangement) {
                Window.ShowPage(page);
            } else if (page == EditorPage.Mixer) {
                Window.ShowPage(page, mixer ??= new MixerControl());
            } else {
                var project = doc.Project;
                var part = index.HasValue ? project.parts.ElementAtOrDefault(index.Value) as UVoicePart :
                    selected != null && project.parts.Contains(selected) ? selected :
                    project.parts.OfType<UVoicePart>().FirstOrDefault(p => p.position <= doc.playPosTick && p.End > doc.playPosTick)
                    ?? project.parts.OfType<UVoicePart>().FirstOrDefault();
                if (part == null) {
                    _ = EditorPrompt.Show(Window, GetString, GetString("view.pianoroll"),
                        GetString("view.pianoroll.selectpart"), PromptKind.Notice);
                    return;
                }
                if (piano == null) {
                    playback = new PlaybackViewModel();
                    var model = new PianoRollViewModel { PlaybackViewModel = playback };
                    try {
                        piano = new PianoRoll(model);
                        piano.InitializePianoRollWindowAsync();
                    } catch {
                        if (piano == null) model.Dispose();
                        DisposePages();
                        throw;
                    }
                }
                selected = part;
                Window.ShowPage(page, piano);
                doc.ExecuteCmd(new LoadPartNotification(part, project, part.position));
                piano.AttachExpressions();
                piano.Focus();
            }
        } catch (Exception error) {
            Window.ShowPage(EditorPage.Arrangement);
            _ = Report(error);
        }
    }

    void CreatePart(int track, int tick) {
        var project = doc.Project;
        if (track < 0 || track >= project.tracks.Count || doc.HasOpenUndoGroup) return;
        var axis = project.timeAxis;
        axis.TickPosToBarBeat(tick, out int bar, out _, out _);
        int start = axis.BarBeatToTickPos(bar, 0);
        var lane = project.parts.Where(p => p.trackNo == track).ToArray();
        start = Math.Max(start, lane.Where(p => p.End <= tick).Select(p => p.End).DefaultIfEmpty(0).Max());
        if (lane.Any(p => p.position <= tick && tick < p.End)) {
            start = lane.Max(p => p.End);
            axis.TickPosToBarBeat(start, out bar, out _, out _);
        }
        int end = Math.Min(axis.BarBeatToTickPos(bar + 4, 0),
            lane.Where(p => p.position > start).Select(p => p.position).DefaultIfEmpty(int.MaxValue).Min());
        if (end <= start) return;
        var part = new UVoicePart { trackNo = track, position = start, Duration = end - start };
        using (var gesture = new DocumentEditGesture(project, "command.part.add")) {
            if (!gesture.Execute(new AddPartCommand(project, part))) return;
        }
        Navigate(EditorPage.Piano, project.parts.IndexOf(part));
    }

    void Remember() {
        if (!string.IsNullOrEmpty(doc.Project.FilePath)) Preferences.AddRecentFileIfEnabled(doc.Project.FilePath);
    }

    public void OnNext(UCommand cmd, bool isUndo) {
        if (cmd is not UNotification || cmd is SeekPlayPosTickNotification or LoadPartNotification) {
            if (updatePending) return;
            updatePending = true;
            Dispatcher.UIThread.Post(() => {
                updatePending = false;
                if (!Window.IsVisible) return;
                if (Window.CurrentPage == EditorPage.Piano && (selected == null || !doc.Project.parts.Contains(selected))) {
                    Navigate(EditorPage.Arrangement, null);
                }
                Window.UpdateSession();
            });
        }
        if (cmd is ErrorMessageNotification error) {
            Dispatcher.UIThread.Post(async () => {
                if (Window.IsVisible) await Report(error.e);
            });
        }
    }

    Task Report(Exception error) {
        Serilog.Log.Error(error, "NEXT editor operation failed");
        return EditorPrompt.Show(Window, GetString, GetString("errors.caption"), error.Message, PromptKind.Notice);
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
                var answer = await EditorPrompt.Show(Window, GetString, GetString("dialogs.exitsave.message"), GetString("dialogs.exitsave.caption"),
                    PromptKind.SaveChanges);
                if (answer != Decision.No &&
                    (answer != Decision.Yes || !await Save(false) || session.Dirty)) return false;
            }
            if (action != FileAction.Close) {
                session.Load(paths);
                DisposePages();
                Remember();
            }
            return true;
        } catch (Exception error) {
            await Report(error);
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
        if (overwrite && (await EditorPrompt.Show(Window, GetString, string.Format(GetString("project.replace"), file),
                GetString("menu.file.saveas"), PromptKind.Confirm) != Decision.Yes || !Current())) return false;
        bool partial = false;
        if (IsUtv(file)) {
            var counts = doc.GetUtvCopyCounts();
            partial = counts.Omitted > 0;
            if (partial) {
                var warning = string.Format(GetString("utv.save.partial"), counts.Omitted, counts.Undo, counts.Redo);
                if (await EditorPrompt.Show(Window, GetString, warning, "UTV", PromptKind.Confirm) != Decision.Yes ||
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
