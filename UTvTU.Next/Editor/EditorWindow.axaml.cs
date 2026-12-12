using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using UTvTU.Next.Controls;
using static UTvTU.Next.Controls.NextControls;

namespace UTvTU.Next.Editor;

public enum EditorPage { Arrangement, Piano, Mixer }

public partial class EditorWindow : Window {
    readonly IProjectSession session;
    readonly Func<FileAction, Task<bool>> files;
    readonly Func<string, string> text;
    readonly ArrangementLayer bars, parts;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    readonly TextBlock play = Label("▶", 15, ink: "Next.OnPrimary");
    readonly TextBlock zoom = Label("100%", 13);
    Arrangement song = null!;
    bool busy, closing;
    public EditorPage CurrentPage { get; private set; }
    public Action<EditorPage, int?>? Navigate { get; set; }
    public Action<int, int>? CreatePart { get; set; }
    public Action? FinishInput { get; set; }
    public Action? OpenSingers { get; set; }
    public Func<int, Task>? PickSinger { get; init; }

    public void AddTool(string key, Action open, bool primary = false) {
        var title = text(key);
        var label = Label(title, 13, FontWeight.SemiBold, primary ? "Next.OnPrimary" : "Next.Ink");
        Tools.Children.Add(ActionButton(title, label, 90, 32, () => {
            if (busy) return;
            FinishInput?.Invoke();
            open();
        }, 9, primary ? ButtonKind.Primary : ButtonKind.Standard));
    }
    string caption = "";
    double scale = .065;

    public EditorWindow(IProjectSession session, Func<FileAction, Task<bool>> files, Func<string, string> text) {
        this.session = session;
        this.files = files;
        this.text = text;
        InitializeComponent();
        bars = new ArrangementLayer(session, true);
        parts = new ArrangementLayer(session, false);
        Ruler.Content = bars;
        Lanes.Children.Insert(0, parts);
        AddHandler(KeyDownEvent, (_, e) => {
            if (CurrentPage == EditorPage.Piano && e.Key == Key.Space)
                Dispatcher.UIThread.Post(() => { if (IsVisible) Tick(); });
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Lanes.DoubleTapped += (_, e) => {
            if (busy || CurrentPage != EditorPage.Arrangement) return;
            var at = e.GetPosition(Lanes);
            int track = (int)(at.Y / ArrangementLayer.Lane);
            if (track >= song.Tracks.Count) return;
            int tick = (int)(at.X / scale);
            for (int i = song.Clips.Count - 1; i >= 0; i--) {
                var clip = song.Clips[i];
                if (clip.Track != track || tick < clip.Position || tick >= clip.Position + clip.Duration) continue;
                if (!clip.Audio) Navigate?.Invoke(EditorPage.Piano, i);
                return;
            }
            CreatePart?.Invoke(track, tick);
        };
        Timeline.ScrollChanged += (_, _) => Sync();
        Timeline.SizeChanged += (_, _) => LayoutSong();
        Strips.PointerWheelChanged += (_, e) => {
            Timeline.Offset = new Vector(Timeline.Offset.X, Timeline.Offset.Y - e.Delta.Y * 64);
            e.Handled = true;
        };
        Ruler.PointerPressed += (_, e) => {
            if (!busy && e.GetCurrentPoint(bars).Properties.IsLeftButtonPressed) {
                session.Seek(Math.Max(0, (int)(e.GetPosition(bars).X / scale)));
                Tick();
            }
        };
        void FileButton(string key, FileAction action) =>
            Files.Children.Add(ActionButton(text(key), Label(text(key), 13), 84, 34, () => Request(action)));
        FileButton("menu.file.new", FileAction.New);
        FileButton("menu.file.open", FileAction.Open);
        FileButton("menu.file.save", FileAction.Save);
        FileButton("menu.file.saveas", FileAction.SaveAs);
        Button Tool(string key, string geometry, Action action) {
            var icon = new Avalonia.Controls.Shapes.Path {
                [!Avalonia.Controls.Shapes.Path.DataProperty] = new DynamicResourceExtension("next-icon-" + geometry),
                [!Avalonia.Controls.Shapes.Path.FillProperty] = new DynamicResourceExtension("Next.Ink"),
                Width = 18, Height = 18, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center
            };
            var button = ActionButton(text(key), icon, 38, 34, action);
            ToolTip.SetTip(button, text(key));
            return button;
        }
        History.Children.Add(Tool("menu.edit.undo", "undo", () => Change(Edit.Undo)));
        History.Children.Add(Tool("menu.edit.redo", "redo", () => Change(Edit.Redo)));
        Playback.Children.Add(ActionButton(text("command.playback.playpause"), play, 50, 34, Toggle, kind: ButtonKind.Primary));
        Playback.Children.Add(Tool("next.stop", "stop", () => { session.Stop(); Tick(); }));
        Zoom.Children.Add(Tool("singers.otoview.zoomout", "zoom-out", () => ResizeScale(scale / 1.25)));
        Zoom.Children.Add(ActionButton(text("next.resetZoom"), zoom, 62, 34, () => ResizeScale(.065), kind: ButtonKind.Plain));
        Zoom.Children.Add(Tool("singers.otoview.zoomin", "zoom-in", () => ResizeScale(scale * 1.25)));
        timer.Tick += (_, _) => Tick();
        Closed += (_, _) => timer.Stop();
        Closing += (_, e) => {
            if (closing) return;
            if (busy || session.Dirty) {
                e.Cancel = true;
                if (!busy) Dispatcher.UIThread.Post(() => Request(FileAction.Close));
            }
        };
        Refresh();
        DrawTabs();
    }

    void DrawTabs() {
        Tabs.Children.Clear();
        PartActions.Children.Clear();
        void Tab(EditorPage page, string key) {
            var title = text(key);
            bool selected = CurrentPage == page;
            var button = ActionButton(title, Label(title, 13, FontWeight.SemiBold, selected ? "Next.OnPrimary" : "Next.Ink"),
                118, 32, () => { if (!busy && CurrentPage != page) Navigate?.Invoke(page, null); },
                9, selected ? ButtonKind.Primary : ButtonKind.Plain);
            Tabs.Children.Add(button);
        }
        Tab(EditorPage.Arrangement, "view.workspace");
        Tab(EditorPage.Piano, "view.pianoroll");
        Tab(EditorPage.Mixer, "view.mixer");
        if (CurrentPage == EditorPage.Arrangement) {
            var title = text("command.part.add");
            PartActions.Children.Add(ActionButton(title, Label("＋  " + title, 13), 140, 32,
                () => CreatePart?.Invoke(0, session.Position().Tick)));
        }
    }

    public void ShowPage(EditorPage page, Control? panel = null) {
        CurrentPage = page;
        Workspace.Child = panel;
        Workspace.IsVisible = panel != null;
        ArrangementView.IsVisible = panel == null;
        Zoom.IsVisible = panel == null;
        if (panel == null) Refresh();
        else Tick();
        DrawTabs();
        panel?.Focus();
    }

    public void UpdateSession() {
        Title = Caption.Text = (session.Dirty ? "●  " : "") + caption;
        Tick();
    }

    void Toggle() { session.PlayPause(); Tick(); }

    void Tick() {
        var pos = session.Position();
        Clock.Text = $"{pos.Bar + 1:000}.{pos.Beat + 1:00}.{pos.Remainder:000}    {TimeSpan.FromMilliseconds(pos.Milliseconds):hh\\:mm\\:ss\\.fff}    {pos.Bpm:0.#} BPM    {pos.Beats}/{pos.Unit}";
        Head.RenderTransform = new TranslateTransform(pos.Tick * scale, 0);
        play.Text = pos.Playing ? "Ⅱ" : "▶";
        if (pos.Playing) timer.Start();
        else timer.Stop();
    }

    public async void Request(FileAction action) {
        if (busy || closing) return;
        busy = true;
        try {
            FinishInput?.Invoke();
            if (!await files(action)) { UpdateSession(); return; }
            if (action == FileAction.Close) {
                closing = true;
                Close();
                return;
            }
            if (action is FileAction.New or FileAction.Open) {
                Timeline.Offset = default;
                ShowPage(EditorPage.Arrangement);
            } else Refresh();
        } finally { busy = false; }
    }

    async void ChooseSinger(int track) {
        if (busy || PickSinger == null) return;
        busy = true;
        try {
            await PickSinger(track);
            if (IsVisible) Refresh();
        } finally { busy = false; }
    }

    void Change(Edit edit, int track = -1) {
        if (busy) return;
        FinishInput?.Invoke();
        session.Execute(edit, track);
        Refresh();
    }

    void Refresh() {
        song = session.Snapshot();
        caption = song.Title + "    ·    UTvTU NEXT";
        Title = Caption.Text = (session.Dirty ? "●  " : "") + caption;
        Count.Text = string.Format(text("mixer.tracks"), song.Tracks.Count);
        Status.Text = "NEXT   /   PREVIEW      ·      " + text("command.playback.playpause") + "   Space     /     " +
            text("menu.file.save") + "   Ctrl + S";
        Headers.Children.Clear();
        for (int i = 0; i < song.Tracks.Count; i++) {
            int index = i;
            var track = song.Tracks[i];
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,34,34"), Margin = new Thickness(12,0,6,0) };
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
            info.Children.Add(Label($"{index + 1:00}   {track.Name}", 14, FontWeight.SemiBold));
            var singer = string.IsNullOrEmpty(track.Singer) ? text("next.searchSinger") : track.Singer;
            var picker = ActionButton(text("command.track.singer"), Label(singer + "  ▾", 12, ink: "Next.StudioMuted"),
                double.NaN, 26, () => ChooseSinger(index), 6, ButtonKind.Plain);
            picker.HorizontalContentAlignment = HorizontalAlignment.Left;
            info.Children.Add(picker);
            row.Children.Add(info);
            void Switch(int column, string key, string symbol, bool active, Edit edit) {
                var b = ActionButton(text(key), Label(symbol, 12, FontWeight.Bold, active ? "Next.OnPrimary" : "Next.Ink"),
                    30, 30, () => Change(edit, index), 8, active ? ButtonKind.Primary : ButtonKind.Standard);
                Grid.SetColumn(b, column);
                row.Children.Add(b);
            }
            Switch(1, "tracks.mute", "M", track.Mute, Edit.Mute);
            Switch(2, "tracks.solo", "S", track.Solo, Edit.Solo);
            Headers.Children.Add(new Border { Height = ArrangementLayer.Lane - 2, Child = row, CornerRadius = new CornerRadius(6),
                [!Border.BackgroundProperty] = new DynamicResourceExtension("Next.StudioPanel") });
        }
        var add = text("command.track.add");
        Headers.Children.Add(ActionButton(add, Label("＋  " + add, 13), double.NaN, 44, () => Change(Edit.AddTrack)));
        LayoutSong();
    }

    void ResizeScale(double value) {
        double tick = Timeline.Offset.X / scale;
        scale = Math.Clamp(value, .01625, .26);
        zoom.Text = $"{scale / .065:P0}";
        LayoutSong();
        Timeline.Offset = new Vector(tick * scale, Timeline.Offset.Y);
    }

    void LayoutSong() {
        if (song == null) return;
        bars.Song = parts.Song = song;
        bars.Scale = parts.Scale = scale;
        bars.Width = Lanes.Width = Math.Max(Timeline.Bounds.Width, Math.Max(session.BarStart(16), song.EndTick + 1920d) * scale);
        Lanes.Height = Math.Max(Timeline.Bounds.Height, (song.Tracks.Count + 1) * ArrangementLayer.Lane);
        Sync();
        Tick();
    }

    void Sync() {
        Strips.Offset = new Vector(0, Timeline.Offset.Y);
        Ruler.Offset = new Vector(Timeline.Offset.X, 0);
        bars.Viewport = parts.Viewport = new Rect(Timeline.Offset.X, Timeline.Offset.Y, Timeline.Bounds.Width, Timeline.Bounds.Height);
        bars.InvalidateVisual();
        parts.InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e) {
        if (busy || e.Handled) return;
        if (e.KeyModifiers == KeyModifiers.Control) {
            switch (e.Key) {
                case Key.M: Navigate?.Invoke(EditorPage.Mixer, null); break;
                case Key.N: Request(FileAction.New); break;
                case Key.O: Request(FileAction.Open); break;
                case Key.S: Request(FileAction.Save); break;
                case Key.Z: Change(Edit.Undo); break;
                case Key.Y: Change(Edit.Redo); break;
                default: base.OnKeyDown(e); return;
            }
        } else if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.S) {
            Request(FileAction.SaveAs);
        } else if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.Space) Toggle();
        else { base.OnKeyDown(e); return; }
        e.Handled = true;
    }
}
