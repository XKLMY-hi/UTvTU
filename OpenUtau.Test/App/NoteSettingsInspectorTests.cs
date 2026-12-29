using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using ReactiveUI;
using Xunit;

namespace OpenUtau.Test.App;

public partial class UTVocalTests {
    [AvaloniaFact]
    public void NoteInspectorReflectsReopenedHistoryWithoutRecordingRefreshAsANewEdit() {
        if (!OperatingSystem.IsWindows()) return;
        using var dispatcher = TestSupport.DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        var folder = Directory.CreateTempSubdirectory("utv-properties-");
        var doc = DocManager.Inst;
        var previous = doc.Project;
        var window = new Window { Width = 320, Height = 660 };
        try {
            var p = Ustx.Create();
            var voice = new UVoicePart { trackNo = 0, Duration = 1920 };
            var initial = p.CreateNote(60, 0, 240);
            initial.lyric = "first";
            initial.vibrato = new UVibrato { length = 25, @in = 15, @out = 45 };
            voice.notes.Add(initial);
            p.parts.Add(voice);
            doc.ExecuteCmd(new LoadProjectNotification(p));
            doc.StartUndoGroup("tune", true);
            doc.ExecuteCmd(new ChangeNoteTuningCommand(voice, initial, 34));
            doc.ExecuteCmd(new VibratoFadeOutCommand(voice, initial, 95));
            doc.ExecuteCmd(new ChangeNoteLyricCommand(voice, initial, "second"));
            doc.EndUndoGroup();
            string path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "song"), p);
            Formats.LoadProject([path]);
            var part = Assert.IsType<UVoicePart>(Assert.Single(doc.Project.parts));
            var note = Assert.Single(part.notes);
            var inspector = new NotePropertiesControl();
            using var view = (NotePropertiesViewModel)inspector.DataContext!;
            window.Content = inspector;
            window.Show();
            doc.ExecuteCmd(new LoadPartNotification(part, doc.Project, 0));
            var selection = new NoteSelectionViewModel();
            selection.Add(note);
            MessageBus.Current.SendMessage(new NotesSelectionEvent(selection));
            void Check(int tuning, float fadeIn, float fadeOut, string lyric, int undo) {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.Equal((tuning, fadeIn, fadeOut, lyric), (view.Tuning, view.VibratoIn, view.VibratoOut, view.Lyric));
                Assert.Equal((undo, 1 - undo, 0), doc.GetUtvCopyCounts());
                Assert.False(doc.HasOpenUndoGroup);
            }
            Check(34, 5, 95, "second", 1);
            doc.Undo();
            Check(0, 15, 45, "first", 0);
            doc.Redo();
            Check(34, 5, 95, "second", 1);
        } finally {
            window.Close();
            doc.ExecuteCmd(new LoadProjectNotification(previous));
            folder.Delete(true);
        }
    }
}
