using System;
using System.IO;
using System.Linq;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using OpenUtau.App;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Test.App {
    /// <summary>
    /// S5 视图化契约（决策 A1/A2/A4/A5 + §11-S5）：
    /// 顶栏胶囊几何（容器 36 / 内边距 3；选项 30 / 左右 18 / 文字 11 semibold）；
    /// 工作台 / 钢琴卷帘 / 混音台**同格叠放**（切视图只翻可见性 ⇒ 不参与布局、无抖动）；
    /// 视图级「分离」+ 状态持久化；三条既有语义（Ctrl+M / 双击片段进卷帘 / 返回路径）各一条断言。
    /// 说明：headless 起不了 MainWindow（构造即拉 Updater/定时器），故窗口层用 XAML/源码契约 +
    /// 纯策略层（ViewSwitcherPolicy / ViewSwitcherState / MapGlobalShortcut）行为断言。
    /// </summary>
    [Collection("Theme")]   // 末条用例切全局语言，与其它主题/文案用例串行
    public class ViewSwitcherTests {
        private static string Xaml() =>
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Views", "MainWindow.axaml"));

        private static string WindowCode() =>
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Views", "MainWindow.axaml.cs"));

        [AvaloniaFact]
        public void EditorTabsAreInTheLowerPaneWithFocusAndDetachControls() {
            var root = System.Xml.Linq.XDocument.Parse(Xaml()).Root!;
            var name = System.Xml.Linq.XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml") + "Name";
            var dock = root.Descendants().Single(e => (string?)e.Attribute(name) == "StudioDockSurface");
            Assert.Equal("4", (string?)dock.Attribute("Grid.Row"));
            Assert.Equal("3", (string?)dock.Attribute("Grid.ColumnSpan"));
            var tabs = dock.Descendants().Single(e => (string?)e.Attribute(name) == "ShellDockBar");
            Assert.Equal("35", (string?)tabs.Attribute("Height"));
            foreach (string control in new[] { "ViewTabWorkspace", "ViewTabPianoRoll", "ViewTabMixer", "StudioFocusButton", "DetachViewButton" }) {
                var tab = tabs.Descendants().Single(e => (string?)e.Attribute(name) == control);
                Assert.NotNull(tab.Attribute("AutomationProperties.Name"));
                Assert.NotNull(tab.Attribute("Click"));
            }
            foreach (var tag in new[] { "workspace", "pianoroll", "mixer" }) {
                var tab = tabs.Descendants().Single(e => (string?)e.Attribute("Tag") == tag);
                Assert.Equal("OnViewTabClicked", (string?)tab.Attribute("Click"));
                Assert.True(ViewSwitcherPolicy.IsWorkView(Enum.Parse<AppSurface>(tag, true)));
            }
            Assert.Contains("{StaticResource next-icon-dock-focus}", Xaml());
            Assert.Contains("{StaticResource next-icon-mixer}", Xaml());
            Assert.Contains("{StaticResource next-icon-pianoroll}", Xaml());
        }

        [AvaloniaFact]
        public void EditorMixerAndTrackToolsShareOneRowBelowTheTimeline() {
            var root = System.Xml.Linq.XDocument.Parse(Xaml()).Root!;
            var name = System.Xml.Linq.XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml") + "Name";
            var dock = root.Descendants().Single(e => (string?)e.Attribute(name) == "StudioDockSurface");
            var splitter = root.Descendants().Single(e => (string?)e.Attribute(name) == "StudioDockSplitter");
            Assert.Equal("4", (string?)splitter.Attribute("PanelRow"));
            Assert.Equal("3", (string?)splitter.Attribute("Grid.Row"));
            var panel = dock.Descendants().Single(e => e.Name.LocalName == "Panel");
            Assert.Equal(4, panel.Elements().Count());
            foreach (string view in new[] { "PianoRoll", "Mixer", "Context", "Clip" })
                Assert.Contains(panel.Elements(), child => (string?)child.Attribute("IsVisible") == "{Binding ViewSwitcher.Show" + view + "}");
            Assert.Contains("IsVisible=\"{Binding ViewSwitcher.ShowTimeline}\"", Xaml());
            Assert.Contains("IsVisible=\"{Binding ViewSwitcher.ShowLibrary}\"", Xaml());
        }

        // ── 4. 视图切换：可见性互斥（最小可见性断言）───────────────────────

        [AvaloniaFact]
        public void ViewSwitcher_VisibilityIsExclusive() {
            var switcher = new ViewSwitcherState();
            Assert.True(switcher.ShowWorkspace);
            Assert.False(switcher.ShowPianoRoll);
            Assert.False(switcher.ShowMixer);
            // 素材库列：工作台与混音台可见（混音台里要能拖插件进链面板），卷帘不显示
            Assert.True(switcher.ShowLibrary);

            switcher.SwitchTo(AppSurface.PianoRoll);
            Assert.False(switcher.ShowWorkspace);
            Assert.True(switcher.ShowPianoRoll);
            Assert.False(switcher.ShowMixer);
            Assert.True(switcher.ShowLibrary);
            Assert.True(switcher.ShowTimeline);
            switcher.SetExpanded(true);
            Assert.False(switcher.ShowLibrary);
            Assert.False(switcher.ShowTimeline);
            switcher.ShowTool(true);
            Assert.False(switcher.ShowPianoRoll);
            Assert.True(switcher.ShowContext);
            switcher.ShowTool(false);
            Assert.True(switcher.ShowPianoRoll);
            switcher.SetExpanded(false);

            switcher.SwitchTo(AppSurface.Mixer);
            Assert.False(switcher.ShowWorkspace);
            Assert.False(switcher.ShowPianoRoll);
            Assert.True(switcher.ShowMixer);
            Assert.True(switcher.ShowLibrary);

            // 返回路径 = 顶栏胶囊「工作台」（A5：返回走顶栏）
            switcher.SwitchToWorkspace();
            Assert.True(switcher.ShowWorkspace);
            Assert.False(switcher.ShowPianoRoll);
            Assert.False(switcher.ShowMixer);
            Assert.True(switcher.ShowLibrary);

            // overlay 面不许混进工作区切换
            Assert.Throws<ArgumentOutOfRangeException>(() => switcher.SwitchTo(AppSurface.Welcome));
            Assert.Throws<ArgumentOutOfRangeException>(() => switcher.SwitchTo(AppSurface.Preferences));
        }

        [AvaloniaFact]
        public void ViewSwitcher_RaisesVisibilityNotifications() {
            var switcher = new ViewSwitcherState();
            var changed = new System.Collections.Generic.List<string>();
            switcher.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? string.Empty);
            switcher.SwitchTo(AppSurface.Mixer);
            Assert.Contains(nameof(ViewSwitcherState.CurrentView), changed);
            Assert.Contains(nameof(ViewSwitcherState.ShowWorkspace), changed);
            Assert.Contains(nameof(ViewSwitcherState.ShowPianoRoll), changed);
            Assert.Contains(nameof(ViewSwitcherState.ShowMixer), changed);
        }

        // ── 5. SetChromeForView 契约（视图名键 / 运输条 / 右侧组 / 胶囊 / 分离）─

        [AvaloniaFact]
        public void Chrome_ContractPerSurface() {
            var welcome = ViewSwitcherPolicy.ChromeFor(AppSurface.Welcome);
            Assert.Equal("view.welcome", welcome.TitleKey);
            Assert.False(welcome.ShowTransport);
            Assert.False(welcome.ShowViewSwitcher);
            Assert.False(welcome.ShowDetachButton);

            var prefs = ViewSwitcherPolicy.ChromeFor(AppSurface.Preferences);
            Assert.Equal("prefs.caption", prefs.TitleKey);
            Assert.False(prefs.ShowViewSwitcher);
            Assert.False(prefs.ShowDetachButton);

            var workspace = ViewSwitcherPolicy.ChromeFor(AppSurface.Workspace);
            Assert.Equal("view.workspace", workspace.TitleKey);
            Assert.True(workspace.ShowTransport);
            Assert.True(workspace.ShowViewSwitcher);
            Assert.False(workspace.ShowDetachButton);   // 工作台不可分离

            foreach (var surface in new[] { AppSurface.PianoRoll, AppSurface.Mixer }) {
                var chrome = ViewSwitcherPolicy.ChromeFor(surface);
                Assert.True(chrome.ShowTransport, $"{surface} 应保留运输组");
                Assert.True(chrome.ShowViewSwitcher, $"{surface} 应显示胶囊");
                Assert.True(chrome.ShowDetachButton, $"{surface} 应显示分离按钮（A5）");
            }
            Assert.Equal("view.pianoroll", ViewSwitcherPolicy.ChromeFor(AppSurface.PianoRoll).TitleKey);
            Assert.Equal("view.mixer", ViewSwitcherPolicy.ChromeFor(AppSurface.Mixer).TitleKey);

            // 运输组与右侧组已是两个独立轴（旧实现同一个布尔）
            Assert.NotEqual(ViewChromeForType().GetProperty("ShowTransport")!.Name,
                ViewChromeForType().GetProperty("ShowRightCluster")!.Name);
        }

        private static Type ViewChromeForType() => typeof(ViewChrome);

        [AvaloniaFact]
        public void Chrome_WiringExistsInWindow() {
            string xaml = Xaml();
            foreach (string name in new[] { "ScreenTitle", "TransportGroup", "TopRightCluster", "ViewSwitcherGroup" }) {
                Assert.Contains($"x:Name=\"{name}\"", xaml);
            }
            string code = WindowCode();
            Assert.Contains("private void SetChromeForView(ViewChrome chrome)", code);
            Assert.Contains("TransportGroup.IsVisible = !home && (page || chrome.ShowTransport);", code);
            Assert.Contains("TopRightCluster.IsVisible = !home && (page || chrome.ShowRightCluster);", code);
            Assert.Contains("ViewSwitcher.IsVisible = editing && chrome.ShowViewSwitcher;", code);
            Assert.Contains("DetachViewButton.IsVisible = editing && !viewModel.ViewSwitcher.ShowContext && !viewModel.ViewSwitcher.ShowClip && chrome.ShowDetachButton;", code);
        }

        // ── 6. 既有语义之一：Ctrl+M 开混音台 ───────────────────────────────

        [AvaloniaFact]
        public void CtrlM_OpensMixer() {
            // 键位映射（窗口与窗体共用的一张表）
            Assert.Equal(MainWindow.GlobalShortcut.ToggleMixer,
                MainWindow.MapGlobalShortcut(Key.M, KeyModifiers.Control, KeyModifiers.Control));
            Assert.Equal(MainWindow.GlobalShortcut.None,
                MainWindow.MapGlobalShortcut(Key.M, KeyModifiers.Shift, KeyModifiers.Control));
            Assert.Equal(MainWindow.GlobalShortcut.ToggleMixerAttachment,
                MainWindow.MapGlobalShortcut(Key.W, KeyModifiers.Control, KeyModifiers.Control));
            // 菜单里的 Ctrl+M 手势与处理器仍在（内部/外部两条入口）
            string xaml = Xaml();
            Assert.Contains("InputGesture=\"Ctrl+M\"", xaml);
            Assert.Contains("Click=\"OnMenuMixer\"", xaml);
            // Ctrl+M 的落点决策表
            Assert.Equal(MixerOpenAction.CreateEmbedded,
                ViewSwitcherPolicy.DecideMixerOpen(false, false, false, false));
            Assert.Equal(MixerOpenAction.CreateDetached,
                ViewSwitcherPolicy.DecideMixerOpen(false, false, true, false));
            Assert.Equal(MixerOpenAction.ActivateDetached,
                ViewSwitcherPolicy.DecideMixerOpen(true, true, false, false));
            Assert.Equal(MixerOpenAction.SwitchToMixerView,
                ViewSwitcherPolicy.DecideMixerOpen(true, false, false, false));
            Assert.Equal(MixerOpenAction.BackToWorkspace,
                ViewSwitcherPolicy.DecideMixerOpen(true, false, false, true));
            // 第二下 Ctrl+M 回工作台 = 胶囊状态互斥（同一条真值）
            var switcher = new ViewSwitcherState();
            switcher.SwitchTo(AppSurface.Mixer);
            Assert.True(switcher.ShowMixer);
            switcher.SwitchTo(AppSurface.Workspace);
            Assert.True(switcher.ShowWorkspace);
            Assert.Contains("case MixerOpenAction.BackToWorkspace:", WindowCode());
        }

        // ── 7. 既有语义之二：双击片段进卷帘（A5 进入方式不变）──────────────

        [AvaloniaFact]
        public void DoubleClickPart_EntersPianoRollView() {
            string xaml = Xaml();
            Assert.Contains("DoubleTapped=\"PartsCanvasDoubleTapped\"", xaml);
            // 双击 → 切到卷帘视图（不再靠 ShowPianoRoll 行展开）
            string code = WindowCode();
            Assert.Contains("public async void PartsCanvasDoubleTapped", code);
            Assert.Contains("SwitchToView(AppSurface.PianoRoll);", code);
            Assert.Contains("RequestView(view);", code);
            Assert.Contains("case AppSurface.PianoRoll:", code);
            // 顶栏与双击共用创建和打开路径；可用性由当前工程片段状态驱动。
            Assert.Contains("await OpenPianoRollPartAsync", code);
            Assert.Contains("IsEnabled=\"{Binding PianoRollNavigation.CanOpen}\"", xaml);
            Assert.True(ViewSwitcherPolicy.IsWorkView(AppSurface.PianoRoll));
        }

        // ── 8. 既有语义之三：返回路径走顶栏 ────────────────────────────────

        [AvaloniaFact]
        public void ReturnPath_GoesBackToWorkspace() {
            string xaml = Xaml();
            Assert.Contains("Click=\"OnViewTabClicked\"", xaml);
            string code = WindowCode();
            Assert.Contains("private void OnViewTabClicked", code);
            Assert.Contains("RequestView(view);", code);
            // 胶囊默认分支（含「工作台」标签）回工作台视图
            Assert.Contains("default:\n                    SwitchToView(AppSurface.Workspace);", code.Replace("\r\n", "\n"));
            // 分离当前视图后，视图区落回工作台（A5）；别的工作视图不受打扰
            Assert.Equal(AppSurface.Workspace, ViewSwitcherPolicy.ViewAfterDetach(AppSurface.PianoRoll, AppSurface.PianoRoll));
            Assert.Equal(AppSurface.Workspace, ViewSwitcherPolicy.ViewAfterDetach(AppSurface.Mixer, AppSurface.Mixer));
            Assert.Equal(AppSurface.Workspace, ViewSwitcherPolicy.ViewAfterDetach(AppSurface.Workspace, AppSurface.Workspace));
            Assert.Equal(AppSurface.Mixer, ViewSwitcherPolicy.ViewAfterDetach(AppSurface.PianoRoll, AppSurface.Mixer));
            Assert.Contains("SwitchAwayIfShowing(AppSurface.PianoRoll);", code);
            Assert.Contains("SwitchAwayIfShowing(AppSurface.Mixer);", code);
        }

        // ── 9. 视图级分离：按钮 + 状态持久化往返 ───────────────────────────

        [AvaloniaFact]
        public void DetachButton_IsViewScopedAndPersisted() {
            string xaml = Xaml();
            Assert.Contains("x:Name=\"DetachViewButton\"", xaml);
            Assert.Contains("{DynamicResource view.detach}", xaml);
            Assert.Contains("Click=\"OnDetachViewClicked\"", xaml);
            // 胶囊与分离按钮同属一个视图组（工作台视图里按钮由 chrome 隐藏）
            Assert.Contains("x:Name=\"ViewSwitcherGroup\"", xaml);

            // 分离状态读写往返：Preferences 里是同一份真值，分离窗口的落点由它决定
            bool oldMixer = Preferences.Default.DetachMixer;
            bool oldRoll = Preferences.Default.DetachPianoRoll;
            try {
                Preferences.Default.DetachPianoRoll = true;
                Assert.True(Preferences.Default.DetachPianoRoll);
                Preferences.Default.DetachPianoRoll = false;
                Assert.False(Preferences.Default.DetachPianoRoll);

                Preferences.Default.DetachMixer = true;
                Assert.Equal(MixerOpenAction.CreateDetached,
                    ViewSwitcherPolicy.DecideMixerOpen(false, false, Preferences.Default.DetachMixer, false));
                Preferences.Default.DetachMixer = false;
                Assert.Equal(MixerOpenAction.CreateEmbedded,
                    ViewSwitcherPolicy.DecideMixerOpen(false, false, Preferences.Default.DetachMixer, false));
            } finally {
                Preferences.Default.DetachMixer = oldMixer;
                Preferences.Default.DetachPianoRoll = oldRoll;
            }
        }

        [AvaloniaFact]
        public void DetachWiring_ReturnsControlToViewArea() {
            string code = WindowCode();
            // 用户关分离窗口 = 控件收回视图区（不复用旧 ForceClose→Shutdown 的生命周期）
            Assert.Contains("ReturnToHost = () => AttachMixerView();", code);
            Assert.Contains("ReturnToHost = () => AttachPianoRollView();", code);
            Assert.Contains("window.ReleaseControl();", code);
            Assert.Contains("MixerContainer.Content = mixerControl;", code);
            Assert.Contains("PianoRollContainer.Content = pianoRoll;", code);
            // VU 定时器 + 订阅的归宿只在退出期（挂载/分离/收回一律不碰控件生命周期）
            Assert.Contains("mixerControl?.Shutdown();", code);
            Assert.Contains("private void ShutdownDetachedViews()", code);
        }

        // ── 10. 新增字符串键 EN/zh 成对 ───────────────────────────────────

        [AvaloniaFact]
        public void NewStrings_ResolveInBothLanguages() {
            var en = new System.Collections.Generic.Dictionary<string, string>();
            // 会话语言是全局状态：跑完还原（优先还原偏好里的实际值，取不到才回落 en-US）
            string original = Preferences.Default.Language;
            try {
                OpenUtau.App.App.SetLanguage("en-US");
                foreach (string key in new[] { "view.pianoroll", "view.mixer", "view.detach" }) {
                    Assert.True(ThemeManager.TryGetString(key, out string value), $"EN 缺键：{key}");
                    Assert.NotEqual(key, value);
                    en[key] = value;
                }
                OpenUtau.App.App.SetLanguage("zh-CN");
                foreach (string key in new[] { "view.pianoroll", "view.mixer", "view.detach" }) {
                    Assert.True(ThemeManager.TryGetString(key, out string value), $"zh-CN 缺键：{key}");
                    Assert.NotEqual(en[key], value);   // 与英文不同 ⇒ zh 字典确有该键
                }
            } finally {
                OpenUtau.App.App.SetLanguage(string.IsNullOrWhiteSpace(original) ? "en-US" : original);
            }
        }
    }
}
