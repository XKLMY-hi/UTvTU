using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using OpenUtau.App;
using OpenUtau.App.Controls;
using OpenUtau.Core.Theming;
using OpenUtau.Theming;
using Xunit;

namespace OpenUtau.Test.App {
    /// <summary>Exercise the actual compact editor rules against the full application theme.</summary>
    [Collection("Theme")]
    public class ButtonMetricsLayoutTests {
        static void SyncPool() =>
            ColorPool.Initialize(ColorPool.DefaultSeed, Md3SchemeVariant.TonalSpot, ThemeManager.IsDarkMode);

        static void Layout(Window win, double width, double height) {
            win.Measure(new Size(width, height));
            win.Arrange(new Rect(0, 0, width, height));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            win.UpdateLayout();
        }

        // ══════════════ 通用规则：MinHeight=40 顶小按钮 / 类型选择器精确匹配 ══════════════

        [AvaloniaFact]
        public void GeneralRule_SmallButtonsArePushedToThemeMinHeight_ButToggleButtonIsNot() {
            SyncPool();
            var bare = new Button { Height = 20, Width = 40 };                  // 无本地样式
            var toggle = new ToggleButton { Height = 20, Width = 40 };          // 派生自 Button
            var win = new WindowEx {
                Width = 200, Height = 200,
                Content = new StackPanel { Spacing = 8, Children = { bare, toggle } },
            };
            win.Show();
            Layout(win, 200, 200);
            try {
                // 小 Button 被主题 MinHeight=40 顶高（这正是 W10 的结论）
                Assert.Equal(40, bare.Bounds.Height);
                // ToggleButton 既不吃 Button 主题的 MinHeight，也不吃应用级 Margin
                // （Avalonia 类型选择器精确匹配）⇒ 保持 20、竖向 margin 为 0
                Assert.Equal(20, toggle.Bounds.Height);
                Assert.Equal(0, toggle.Margin.Top);
                // 应用级 `Button { Margin: 0,4 }` 给普通 Button 外加 8px 竖向 margin
                Assert.Equal(4, bare.Margin.Top);
            } finally {
                win.Close();
            }
        }

        [AvaloniaTheory]
        // The 25px dock controls in studio-workbench/index.html sit in a shorter
        // strip than the library. Selection and keyboard focus must not resize either.
        [InlineData("viewTab", 25, 4, 4)]
        [InlineData("libTab", 30, 6, 4)]
        public void StudioTabsUseOneHeightInNormalAndSelectedStates(string className, int height, int radius, int count) {
            SyncPool();
            var window = new WindowEx { Width = 500, Height = 200 };
            foreach (var file in new[] { "WorkspaceShell", "FrontendShell" }) {
                window.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://OpenUtau/")) {
                    Source = new Uri($"avares://OpenUtau/Styles/{file}.axaml"),
                });
            }
            var buttons = new StackPanel { Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center, Spacing = 6 };
            for (int i = 0; i < count; i++) {
                buttons.Children.Add(new Button { Classes = { className }, Content = $"Tab {i}" });
            }
            window.Content = new Border { Height = 40, Child = buttons };
            window.Show();
            try {
                var first = (Button)buttons.Children[0];
                first.Focus();
                for (int selected = 0; selected < count; selected++) {
                    for (int i = 0; i < count; i++) buttons.Children[i].Classes.Set("selected", i == selected);
                    Layout(window, 500, 200);
                    Assert.Equal(height, buttons.Bounds.Height);
                    foreach (Button tab in buttons.Children) {
                        Assert.Equal(height, tab.Bounds.Height);
                        Assert.Equal(height, tab.MinHeight);
                        Assert.Equal(new Thickness(0), tab.Margin);
                        Assert.Equal(new CornerRadius(radius), tab.CornerRadius);
                        Assert.True(tab.Focusable);
                    }
                    Assert.Same(first, window.FocusManager!.GetFocusedElement());
                }
            } finally {
                window.Close();
            }
        }
    }
}
