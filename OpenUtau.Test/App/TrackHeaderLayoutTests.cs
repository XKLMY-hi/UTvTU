using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Test.App {
    // Real geometry across all supported track heights, including projects
    // with a panel width smaller than the current preference minimum.
    public class TrackHeaderLayoutTests {
        static void Pump() => Dispatcher.UIThread.RunJobs();

        internal static (WindowEx win, TrackHeaderCanvas canvas, TrackHeader header, ObservableCollection<UTrack> items) Setup(double trackHeight, double width = 240, UTrack? track = null) {
            track ??= new UTrack { TrackNo = 0, TrackName = "Lead" };
            // 两个 DirectProperty 的 CLR setter 是私有的（生产里由 MainWindow 的 XAML 绑定驱动）
            // ⇒ 测试同样走绑定，走的是产品同一条赋值路径。
            var canvas = new TrackHeaderCanvas();
            canvas.Bind(TrackHeaderCanvas.TrackHeightProperty, Observable.Return(trackHeight));
            canvas.Bind(TrackHeaderCanvas.TrackOffsetProperty, Observable.Return(0.0));
            var items = new ObservableCollection<UTrack>();
            canvas.Items = items;   // 先给**空**集合：控件在订阅集合变更后才对"新增"建轨头
            items.Add(track);
            var win = new WindowEx { Width = width, Height = trackHeight + 20, Content = canvas };
            win.Classes.Set("no-motion", true);
            win.Show();
            win.Measure(new Size(width, trackHeight + 20));
            win.Arrange(new Rect(0, 0, width, trackHeight + 20));
            Pump();
            win.UpdateLayout();
            var header = canvas.GetVisualDescendants().OfType<TrackHeader>().Single();
            return (win, canvas, header, items);
        }

        [AvaloniaTheory]
        [InlineData(42, 160)]
        [InlineData(42, 264)]
        [InlineData(63, 200)]
        [InlineData(84, 264)]
        [InlineData(105, 200)]
        [InlineData(126, 264)]
        [InlineData(147, 420)]
        public void ChannelControlsStayOnTheFirstRowAndMenusCoverCollapsedTools(int height, int width) {
            var (win, _, header, items) = Setup(height, width);
            Rect Box(Control c) => new(c.TranslatePoint(default, header)!.Value, c.Bounds.Size);
            try {
                Control[] controls = [header.TrackNumber, header.TrackNameButton, header.VolumeReadout,
                    header.MuteButton, header.SoloButton, header.OverflowButton, header.PeakMeter];
                double right = 0;
                foreach (var control in controls) {
                    var box = Box(control);
                    Assert.True(control.IsEffectivelyVisible && box.Width >= 6 && box.Height >= 14, $"{control.Name} {box}");
                    Assert.True(box.Left >= right, $"{control.Name} left {box.Left} overlaps {right}");
                    right = box.Right;
                }
                Assert.Equal(height >= 63, header.SingerButton.IsEffectivelyVisible);
                Assert.Equal(height >= 63, header.VolumeSlider.IsEffectivelyVisible);
                Assert.Equal(height >= 63, header.FxButton.IsEffectivelyVisible);
                Assert.Equal(height > 84, header.PanSlider.IsEffectivelyVisible);
                Assert.Equal(height > 84, header.RendererButton.IsEffectivelyVisible);
                Assert.Equal(height > 84, header.PhonemizerButton.IsEffectivelyVisible);
                if (height > 84) Assert.True(header.RendererButton.Bounds.Width > 0);
                Assert.Equal(width > 214, header.SourceSymbol.IsEffectivelyVisible);
                if (width > 214) {
                    Assert.NotNull(header.SymbolImage.Data);
                    var icon = Box(header.SourceSymbol);
                    var name = Box(header.TrackNameButton);
                    var level = Box(header.PeakMeter);
                    Assert.Equal(4, header.TrackColorBar.Width);
                    Assert.Equal(7, level.Width);
                    Assert.Equal(6, header.Bounds.Width - level.Right, 1);
                    Assert.Equal(new Size(26, 25), header.MuteButton.Bounds.Size);
                    Assert.Equal(6, Box(header.SoloButton).Left - Box(header.MuteButton).Right, 1);
                    Assert.Equal(new CornerRadius(5), header.MuteButton.CornerRadius);
                    if (height < 63) {
                        Assert.True(icon.Left >= Box(header.TrackNumber).Right && icon.Right <= name.Left);
                    } else {
                        Assert.True(icon.Top >= name.Bottom + 6);
                        Assert.True(icon.Right <= Box(header.SingerButton).Left);
                        Assert.Equal(9, level.Top, 1);
                        var thumb = header.VolumeSlider.GetVisualDescendants().OfType<Thumb>().Single();
                        Assert.Equal(new Size(7, 13), thumb.Bounds.Size);
                        Assert.True(Box(header.VolumeSlider).Left >= Box(header.SingerButton).Right + 9);
                    }
                }
                Assert.Null(header.HeaderContent.ContextMenu);
                header.OverflowButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                var more = Assert.IsType<ContextMenu>(header.HeaderContent.ContextMenu);
                Pump();
                Assert.True(more.IsOpen);
                foreach (string key in new[] { "tracks.selectsinger", "tracks.selectrenderer", "studio.track.phone",
                    "tracks.tracksettings", "studio.track.pan", "tracks.mixfx", "studio.track.midiHere", "studio.track.audioHere" }) {
                    Assert.Single(more.Items.OfType<MenuItem>().Where(m => m.IsVisible &&
                        m.Header?.ToString() == OpenUtau.App.ThemeManager.GetString(key)));
                }
                if (height <= 84) {
                    var phone = more.Items.OfType<MenuItem>().Single(m =>
                        m.Header?.ToString() == OpenUtau.App.ThemeManager.GetString("studio.track.phone"));
                    phone.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                    Pump();
                    var picker = Assert.IsType<ContextMenu>(header.PhonemizerButton.Tag);
                    Assert.True(picker.IsOpen);
                    picker.Close();
                }
                more.Close();
            } finally {
                items.Clear();
                Pump();
                win.Close();
            }
        }

        [AvaloniaFact]
        public void ZoomAtFractionalScrollKeepsHeaderAlignedAndDoesNotReparentControls() {
            var (win, canvas, header, items) = Setup(105, 264);
            try {
                var rail = header.MuteButton.Parent;
                var first = new System.Reactive.Subjects.BehaviorSubject<double>(.4);
                var heights = new System.Reactive.Subjects.BehaviorSubject<double>(105);
                using var scroll = canvas.Bind(TrackHeaderCanvas.TrackOffsetProperty, first);
                using var zoom = canvas.Bind(TrackHeaderCanvas.TrackHeightProperty, heights);
                foreach (var height in new[] { 42, 84, 126, 105 }) {
                    heights.OnNext(height);
                    Pump();
                    win.UpdateLayout();
                    Assert.Equal(-.4 * height, Canvas.GetTop(header), 5);
                    Assert.Same(rail, header.MuteButton.Parent);
                    Assert.Equal(height, header.Bounds.Height);
                }
            } finally {
                items.Clear();
                Pump();
                win.Close();
            }
        }

        [Fact]
        public void SourceSymbolsMatchTheOriginalSvgPaths() {
            var root = FindRepoRoot();
            string html = File.ReadAllText(Path.Combine(root, "docs", "design", "studio-workbench", "index.html"));
            string icons = File.ReadAllText(Path.Combine(root, "OpenUtau", "Assets", "NextShell.axaml"));
            foreach (var name in new[] { "mic-vocal", "piano", "audio-lines", "rows-3", "plus", "ellipsis", "settings-2", "triangle-alert", "chevron-down" }) {
                var prefix = $"<symbol id=\"ut-{name}\"";
                var symbol = html[html.IndexOf(prefix, StringComparison.Ordinal)..].Split("</symbol>")[0];
                var data = symbol.Split("<path d=\"")[1].Split('"')[0];
                var box = symbol.Split("viewBox=\"")[1].Split('"')[0];
                Assert.Contains($"ut-{name} · viewBox=\"{box}\"", icons);
                Assert.Contains($"x:Key=\"next-icon-track-{name}\">{data}</StreamGeometry>", icons);
            }
        }

        /// <summary>
        /// **永久契约（W33 裁决第 2 条）**：卡片内所有子元素必须完全落在卡片内 ——
        /// `Bounds.Bottom ≤ 卡片高` 且 `Bounds.Right ≤ 卡片宽`，**任意轨道高（含 TrackHeightMin）
        /// 与任意面板宽**都成立。它比"某个按钮可见"更能防住以后的重排：这次"渲染器恒显
        /// ⇒ 纵向溢出 22px"正是被旧的按高裁剪顺手遮住的，只看某个按钮可见根本发现不了。
        /// 用 `TranslatePoint` 把子元素矩形换算到卡片坐标系再比（不能假设同一父级）。
        /// </summary>
        [AvaloniaTheory]
        // 全卡片契约：设计"放得下三行"的高度区间（标准 105 / 最高 147），含窄列
        [InlineData(105, 240, false)]
        [InlineData(105, 160, false)]
        [InlineData(147, 300, false)]
        // Control refactor: avatar and action rail must also fit, including the smallest cards.
        [InlineData(42, 160, false)]
        [InlineData(42, 240, false)]
        [InlineData(63, 160, false)]
        [InlineData(64, 200, false)]
        [InlineData(85, 200, false)]
        [InlineData(96, 200, false)]
        [InlineData(84, 200, false)]
        public void EveryChild_StaysInsideTheCard(double trackHeight, double width, bool contentColumnOnly) {
            var (win, _, header, items) = Setup(trackHeight, width);
            try {
                var card = header.FindControl<Border>("MainCard");
                var content = header.FindControl<StackPanel>("ContentRows");
                Assert.NotNull(card);
                Assert.NotNull(content);
                var cardSize = card!.Bounds.Size;
                Assert.True(cardSize.Width > 0 && cardSize.Height > 0, "卡片必须被布局");
                Visual scope = contentColumnOnly ? (Visual)content! : header;
                var offenders = new System.Collections.Generic.List<string>();
                foreach (var child in scope.GetVisualDescendants().OfType<Control>()) {
                    if (!child.IsVisible) {
                        continue;
                    }
                    // 跳过"包住整张卡片"的容器（Border 的模板 ContentPresenter = 卡片外扩描边，
                    // 不是内容溢出）
                    var originProbe = child.TranslatePoint(new Point(0, 0), card);
                    if (originProbe == null) {
                        continue;
                    }
                    if (new Rect(originProbe.Value, child.Bounds.Size).Contains(new Rect(default, cardSize))) {
                        continue;
                    }
                    var origin = child.TranslatePoint(new Point(0, 0), card);
                    if (origin == null) {
                        continue;
                    }
                    var rect = new Rect(origin.Value, child.Bounds.Size);
                    if (rect.Bottom > cardSize.Height + 1 || rect.Right > cardSize.Width + 1) {
                        offenders.Add($"{child.GetType().Name}({child.Name}) rect={rect} card={cardSize}");
                    }
                }
                Assert.True(offenders.Count == 0,
                    $"轨道高 {trackHeight} / 宽 {width} 下卡片内有溢出：\n" + string.Join("\n", offenders));
            } finally {
                items.Clear();
                Pump();
                win.Close();
            }
        }

        static string FindRepoRoot() {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "OpenUtau.sln"))) {
                dir = dir.Parent;
            }
            Assert.NotNull(dir);
            return dir!.FullName;
        }
    }
}
