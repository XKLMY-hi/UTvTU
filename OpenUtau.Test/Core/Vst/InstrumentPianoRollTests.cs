using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.Core.Vst;

[Collection("WorkspaceSession")]
public class InstrumentPianoRollTests {
    [AvaloniaFact]
    public void DrawChordsMoveResizeVelocityEraseAndPlayKeysWithoutOpeningAPlugin() {
        var draft = new InstrumentDraft(null);
        var piano = new InstrumentPianoRoll();
        piano.Initialize(draft, new UProject(), 480);
        var keys = new List<(int Key, bool Pressed)>();
        piano.KeyPlayed += (key, down) => keys.Add((key, down));
        var window = new Window { Width = 740, Height = 370, Content = piano };
        try {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            void Drag(Point start, Point end, MouseButton button = MouseButton.Left) {
                window.MouseMove(start);
                window.MouseDown(start, button);
                window.MouseMove(end);
                window.MouseUp(end, button);
                Dispatcher.UIThread.RunJobs();
            }
            Drag(new Point(60, 150), new Point(106, 150));
            var first = Assert.Single(draft.Notes);
            Assert.Equal(0, first.Tick);
            Assert.Equal(360, first.Length);
            Drag(new Point(60, 184), new Point(106, 184));
            Assert.Equal(2, draft.Notes.Count);
            Assert.Equal(first.Key - 2, draft.Notes[1].Key);
            var start = piano.NoteRect(first).Center;
            int key = first.Key;
            Drag(start, start + new Vector(24, -17));
            Assert.Equal((120, key + 1), (first.Tick, first.Key));
            var edge = new Point(piano.NoteRect(first).Right - 1, piano.NoteRect(first).Center.Y);
            Drag(edge, edge + new Vector(24, 0));
            Assert.Equal(480, first.Length);
            var velocity = new Point(piano.NoteRect(first).X + 2, piano.Bounds.Height - 20);
            Drag(velocity, velocity - new Vector(0, 5));
            Assert.True(first.Velocity > 100);
            Drag(piano.NoteRect(first).Center, piano.NoteRect(first).Center, MouseButton.Right);
            Assert.Single(draft.Notes);
            draft.Undo();
            Assert.Equal(2, draft.Notes.Count);
            Drag(new Point(24, 150), new Point(24, 167));
            Assert.Equal(new[] { (key, true), (key, false), (key - 1, true), (key - 1, false) }, keys);
        } finally { window.Close(); }
    }
}
