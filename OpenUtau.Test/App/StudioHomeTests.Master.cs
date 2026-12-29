using System;
using System.IO;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    [AvaloniaFact]
    public void MasterFaderEditsOneProjectAndOneGestureSurvivesUtv() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        Doc.ExecuteCmd(new LoadProjectNotification(project));
        var control = new MasterStrip();
        var fader = control.FaderBox;
        MixerGeometryTests.InWindow(control, 200, 880, window => {
            Point At(double y) => fader.TranslatePoint(new Point(33, fader.Bounds.Height * y), window)!.Value;
            window.MouseMove(At(.75));
            window.MouseDown(At(.75), MouseButton.Left);
            window.MouseMove(At(.82));
            window.MouseMove(At(.91));
            Assert.True(fader.IsDragging);
            Assert.True(Doc.HasOpenUndoGroup);
            Assert.Equal(fader.Value, project.Master.Position);
            Assert.Equal(project.Master.Gain, PlaybackManager.Inst.ExportMasterGain);
            window.MouseUp(At(.91), MouseButton.Left);
            Assert.False(Doc.HasOpenUndoGroup);
            Assert.Equal((1, 0, 0), Doc.GetUtvCopyCounts());
            var result = project.Master;
            Assert.InRange(result.Position, -24, -16);
            Doc.Undo();
            Assert.Equal(0, fader.Value);
            Assert.Equal(1, PlaybackManager.Inst.ExportMasterGain);
            Doc.Redo();
            Assert.Equal(result.Position, fader.Value);
            control.VolumeField.BeginEdit();
            Assert.True(control.VolumeField.CommitEdit());
            Assert.Equal(result, project.Master);
            Assert.Equal((1, 0, 0), Doc.GetUtvCopyCounts());
            control.VolumeField.BeginEdit();
            control.VolumeField.Editor.Text = "-24";
            Assert.True(control.VolumeField.CommitEdit());
            Assert.Equal(-20, fader.Value);
            Assert.Equal("-24.0 dB", control.VolumeField.Readout.Text);
            Assert.Equal(Math.Pow(10, -24.0 / 20), PlaybackManager.Inst.ExportMasterGain, 6);
            Click(control.MuteBtn);
            Assert.Equal(-20, fader.Value);
            Assert.Equal(0, PlaybackManager.Inst.ExportMasterGain);
            Assert.Equal((3, 0, 0), Doc.GetUtvCopyCounts());
            string path = Path.Combine(folder.FullName, "master.utv");
            Doc.ExecuteCmd(new SaveProjectNotification(path));
            control.VolumeField.BeginEdit();
            control.VolumeField.Editor.Text = "12";
            Doc.ExecuteCmd(new LoadProjectNotification(new UProject { Saved = true }));
            Assert.False(control.VolumeField.IsEditing);
            Assert.Equal(1, PlaybackManager.Inst.ExportMasterGain);
            Assert.Equal(0, fader.Value);
            Assert.False(control.MuteBtn.Classes.Contains("muteOn"));
            Formats.LoadProject([path]);
            Assert.Equal(0, PlaybackManager.Inst.ExportMasterGain);
            Assert.Equal(-20, fader.Value);
            Assert.True(control.MuteBtn.Classes.Contains("muteOn"));
            Doc.Undo();
            Assert.Equal(Math.Pow(10, -24.0 / 20), PlaybackManager.Inst.ExportMasterGain, 6);
            Doc.Undo();
            Assert.Equal(result.Position, fader.Value);
            Doc.Undo();
            Assert.Equal(0, fader.Value);

            window.MouseDown(At(.65), MouseButton.Left);
            Assert.True(fader.IsDragging);
            var other = new UProject { Saved = true };
            Doc.ExecuteCmd(new LoadProjectNotification(other));
            window.MouseMove(At(.75));
            window.MouseUp(At(.75), MouseButton.Left);
            Assert.False(fader.IsDragging);
            Assert.Equal(default, other.Master);
            Assert.Equal((0, 0, 0), Doc.GetUtvCopyCounts());
            Assert.False(Doc.HasOpenUndoGroup);
        });
        Assert.DoesNotContain(control, Subscribers());

        static System.Collections.Generic.IEnumerable<ICmdSubscriber> Subscribers() =>
            (System.Collections.Generic.IEnumerable<ICmdSubscriber>)typeof(DocManager)
                .GetField("subscribers", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(Doc)!;
    }
}
