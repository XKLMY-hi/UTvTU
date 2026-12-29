using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using OpenUtau.App;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using OpenUtau.Core.Vst;
using OpenUtau.Test.TestSupport;
using OpenUtau.Theming;
using Xunit;

namespace OpenUtau.Test.App {
    /// <summary>
    /// W4（决策 B6）：素材库「效果器」页签 = 插件浏览器 + 插件扫描路径管理契约。
    ///
    /// 覆盖：空态 / 列表投影（只列效果器、类型徽标、按名排序）/ 搜索过滤与"未找到" /
    /// 路径增删往返（同一份 <c>Preferences.Default.VstScanPaths</c>）/ **两处同步**（广播 + 内容比对防环）/
    /// 拖拽负载与 W3 冻结契约一致 / 页签结构（源码契约）/ 新增键 EN+zh 成对。
    ///
    /// 插件来源用**测试接缝**注入假数据（不清真扫盘）：<c>PluginBrowserViewModel(pluginSource, rescanAction)</c>。
    /// </summary>
    [Collection("Theme")]   // 会切全局语言 / 改 Preferences.Default 字段，与其它全局态用例串行
    public class EffectsTabTests {
        /// <summary>与语言无关的键（路径示例），EN/zh 取值**应当相同**。</summary>
        static readonly string[] LanguageNeutralKeys = { "sidebar.effects.paths.watermark" };

        /// <summary>W4 新增的字符串键（mx-lib 区块）＋ W11 一键标准路径键（mx-paths 区块）。</summary>
        static readonly string[] NewKeys = {
            "sidebar.effects.search", "sidebar.effects.countlabel", "sidebar.effects.scanning",
            "sidebar.effects.empty", "sidebar.effects.nomatch", "sidebar.effects.paths",
            "sidebar.effects.paths.manage", "sidebar.effects.paths.watermark", "sidebar.effects.paths.hint",
            "sidebar.effects.addstandard",
        };

        static VstPluginInfo Info(string uid, string name, string vendor, VstPluginType type, bool isEffect = true) =>
            new VstPluginInfo {
                PluginUid = uid, PluginName = name, Vendor = vendor, PluginPath = $@"C:\Plugins\{name}.dll",
                PluginType = type, IsEffect = isEffect,
            };

        /// <summary>三个插件：两个效果器（VST3/VST2）+ 一个乐器（不该出现在效果器页签）。</summary>
        static List<VstPluginInfo> SamplePlugins() => new() {
            Info("uid-ott", "OTT", "Xfer Records", VstPluginType.VST3),
            Info("uid-reaeq", "ReaEQ", "Cockos", VstPluginType.VST2),
            Info("uid-serum", "Serum", "Xfer Records", VstPluginType.VST3, isEffect: false),
        };

        static PluginBrowserViewModel Browser(IReadOnlyList<VstPluginInfo> plugins = null, Action rescan = null) =>
            new PluginBrowserViewModel(() => plugins ?? SamplePlugins(), rescan);

        [AvaloniaFact]
        public async Task StartupCheckSharesTheScanAndPublishesEvenIfTheLibraryWasEmpty() {
            var source = new List<VstPluginInfo>();
            int manual = 0;
            using var vm = Browser(source, () => manual++);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = vm.RefreshAtStartupAsync(token => finish.Task.WaitAsync(token));
            Assert.True(vm.IsScanning);
            Assert.False(vm.NoInstruments);
            Assert.False(vm.ShowNoPlugins);
            Assert.Same(pending, vm.RescanInBackgroundAsync());
            Assert.Same(pending, vm.RefreshAtStartupAsync());
            source.AddRange(SamplePlugins());
            finish.SetResult();
            await pending;
            Assert.Null(vm.PendingScan);
            Assert.Equal(6, vm.InstrumentCount);
            Assert.Equal(2, vm.PluginCount);
            Assert.Equal(0, manual);
            await vm.RescanInBackgroundAsync();
            Assert.Equal(1, manual);
        }

        [AvaloniaFact]
        public async Task WorkspaceDisposalCancelsTheStartupProbeWithoutLosingCachedResults() {
            var source = SamplePlugins();
            using var vm = Browser(source);
            var pending = vm.RefreshAtStartupAsync(token => Task.Delay(System.Threading.Timeout.Infinite, token));
            Assert.True(vm.IsScanning);
            Assert.Equal(6, vm.InstrumentCount);
            source.Clear();
            vm.Dispose();
            await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(vm.IsScanning);
            Assert.Equal(6, vm.InstrumentCount);
            Assert.Equal(2, vm.PluginCount);
        }

        [AvaloniaFact]
        public void InstrumentsHaveIndependentSearchAndFollowTheSameScan() {
            var source = SamplePlugins();
            source.Add(Info("legacy", "Old Synth", "Maker", VstPluginType.VST2, isEffect: false));
            using var browser = Browser(source);
            Assert.Equal(6, browser.Instruments.Count);
            Assert.Equal(BuiltinInstruments.Piano, browser.Instruments[0].Uid);
            Assert.Equal("uid-serum", browser.Instruments[5].Uid);
            Assert.Equal("VST3i", browser.Instruments[5].Badge);
            browser.SearchText = "cockos";
            browser.InstrumentSearch = " xFeR ";
            Assert.Single(browser.Instruments);
            Assert.Equal("uid-reaeq", Assert.Single(browser.Plugins).Uid);
            browser.InstrumentSearch = "missing";
            Assert.True(browser.NoInstrumentMatch);
            Assert.Equal(6, browser.InstrumentCount);
            Assert.Empty(browser.Instruments);
            Assert.False(browser.NoInstruments);
            source.RemoveAll(p => !p.IsEffect);
            browser.RefreshPlugins();
            Assert.Equal(5, browser.InstrumentCount);
            Assert.False(browser.NoInstruments);
            Assert.True(browser.NoInstrumentMatch);
            browser.InstrumentSearch = "UTvTU";
            Assert.Equal(5, browser.Instruments.Count);
            Assert.False(browser.NoInstrumentMatch);
            Assert.Single(browser.Plugins);
        }

        [Fact]
        public void FrozenPartsKeepTheSourceEditorAndCannotReplaceTheirWave() {
            var context = new PartsContextMenuArgs { Part = new OpenUtau.Core.Ustx.UWavePart() };
            Assert.True(context.CanReplaceAudio);
            Assert.False(context.IsInstrument);
            context.Part = new OpenUtau.Core.Ustx.UWavePart { instrument = new OpenUtau.Core.Ustx.UInstrumentClip() };
            Assert.True(context.IsInstrument);
            Assert.False(context.CanReplaceAudio);
            Assert.True(context.IsWavePart);
        }

        static WindowEx Host(Control content) {
            var win = new WindowEx { Width = 400, Height = 600, Content = content };
            win.Show();
            win.Measure(new Size(400, 600));
            win.Arrange(new Rect(0, 0, 400, 600));
            Dispatcher.UIThread.RunJobs();
            return win;
        }

        // ── 列表投影 ────────────────────────────────────────────────────────

        [AvaloniaFact]
        public void EffectPickerHasIndependentSearchAndRejectsAReplacedTarget() {
            using var vm = Browser();
            vm.SearchText = "ReaEQ";
            string loaded = "";
            var picker = new EffectPicker(vm, uid => { loaded = uid; return true; }, null);
            var window = Host(picker);
            try {
                var search = picker.FindControl<TextBox>("Search")!;
                var list = picker.FindControl<ListBox>("Choices")!;
                Assert.Equal(2, list.ItemCount);
                Assert.False(picker.FindControl<Button>("LoadEffect")!.IsEnabled);
                search.Text = "serum";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, list.ItemCount);
                Assert.True(picker.FindControl<TextBlock>("Notice")!.IsVisible);
                search.Text = " xfer ";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("uid-ott", Assert.IsType<VstPluginItem>(Assert.Single(list.Items)).Uid);
                search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                Assert.Equal("uid-ott", loaded);
                Assert.True(picker.IsClosed);
                Assert.Equal("ReaEQ", Assert.Single(vm.Plugins).Name);
                Assert.Equal("ReaEQ", vm.SearchText);
            } finally { window.Close(); }

            var stale = new EffectPicker(vm, _ => false, null);
            window = Host(stale);
            try {
                stale.FindControl<ListBox>("Choices")!.SelectedIndex = 1;
                var load = stale.FindControl<Button>("LoadEffect")!;
                load.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.False(stale.IsClosed);
                Assert.False(load.IsEnabled);
                Assert.Equal(ThemeManager.GetString("vsteditor.stale"), stale.FindControl<TextBlock>("Notice")!.Text);
            } finally { window.Close(); }
        }

        [AvaloniaFact]
        public async Task EffectPickerAndLibraryShareOneBackgroundScanEvenIfThePickerCloses() {
            var plugins = SamplePlugins();
            using var gate = new System.Threading.ManualResetEventSlim(false);
            int scans = 0;
            using var vm = Browser(plugins, () => {
                System.Threading.Interlocked.Increment(ref scans);
                if (!gate.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                plugins.Add(Info("uid-new", "New", "Fresh", VstPluginType.VST3));
            });
            var picker = new EffectPicker(vm, _ => true, null);
            var window = Host(picker);
            try {
                var scan = picker.FindControl<Button>("Scan")!;
                scan.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.True(vm.IsScanning);
                Assert.False(scan.IsEnabled);
                Assert.False(picker.FindControl<ListBox>("Choices")!.IsEnabled);
                var pending = vm.RescanInBackgroundAsync();
                picker.Close();
                gate.Set();
                await pending;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, scans);
                Assert.Equal(3, vm.PluginCount);
                Assert.Contains(vm.Plugins, x => x.Uid == "uid-new");
            } finally {
                gate.Set();
                window.Close();
            }
        }

        [AvaloniaFact]
        public void Browser_ListsEffectsOnly_WithBadgesAndNameOrder() {
            using var vm = Browser();
            Assert.Equal(2, vm.Plugins.Count);                      // 乐器被滤掉
            Assert.Equal(new[] { "OTT", "ReaEQ" }, vm.Plugins.Select(p => p.Name));   // 按名排序
            Assert.Equal(new[] { "VST3", "VST2" }, vm.Plugins.Select(p => p.Badge));
            Assert.Equal("uid-ott", vm.Plugins[0].Uid);             // 拖拽负载就是它
            Assert.Equal("Xfer Records", vm.Plugins[0].Vendor);
            Assert.True(vm.Plugins[0].HasVendor);
            Assert.True(vm.HasPlugins);
            Assert.False(vm.ShowNoPlugins);
            Assert.False(vm.ShowNoMatch);
            Assert.True(vm.ShowCount);
            Assert.Equal(2, vm.PluginCount);
        }

        [AvaloniaFact]
        public void Browser_EmptySource_ShowsEmptyState() {
            using var vm = Browser(new List<VstPluginInfo>());
            Assert.Empty(vm.Plugins);
            Assert.True(vm.ShowNoPlugins);
            Assert.False(vm.HasPlugins);
            Assert.False(vm.ShowCount);
            Assert.False(vm.ShowNoMatch);
            Assert.Equal(0, vm.PluginCount);
        }

        [AvaloniaFact]
        public void Browser_BadgeMapping_MatchesChainPanelConvention() {
            // 与 VstPluginSlot.PluginTypeDisplay 同口径（链面板徽标）
            Assert.Equal("VST3", PluginBrowserViewModel.BadgeFor(VstPluginType.VST3, true));
            Assert.Equal("VST2", PluginBrowserViewModel.BadgeFor(VstPluginType.VST2, true));
            Assert.Equal("VST3i", PluginBrowserViewModel.BadgeFor(VstPluginType.VST3, false));
            Assert.Equal("VST2i", PluginBrowserViewModel.BadgeFor(VstPluginType.VST2, false));
        }

        [AvaloniaFact]
        public void Browser_SearchFiltersByNameVendorAndBadge() {
            using var vm = Browser();
            vm.SearchText = "rea";
            Assert.Single(vm.Plugins);
            Assert.Equal("ReaEQ", vm.Plugins[0].Name);
            Assert.False(vm.ShowNoMatch);

            vm.SearchText = "xfer";                                 // 厂商命中：两个都是 Xfer，但乐器已滤掉
            Assert.Single(vm.Plugins);

            vm.SearchText = "vst2";                                 // 徽标命中
            Assert.Equal("ReaEQ", vm.Plugins[0].Name);

            vm.SearchText = "zzz";
            Assert.Empty(vm.Plugins);
            Assert.True(vm.ShowNoMatch);                            // 「未找到」提示
            Assert.False(vm.ShowNoPlugins);                          // 但空态不该出现
            Assert.True(vm.HasPlugins);

            vm.SearchText = string.Empty;
            Assert.Equal(2, vm.Plugins.Count);
            Assert.False(vm.ShowNoMatch);
        }

        [AvaloniaFact]
        public async Task Browser_RescanRefreshesListAndPublishes() {
            var plugins = SamplePlugins();
            bool scanned = false;
            using var vm = new PluginBrowserViewModel(
                () => plugins,
                () => {
                    scanned = true;
                    plugins.Add(Info("uid-new", "AmpVerb", "Acme", VstPluginType.VST3));   // 扫描后多了一个
                });
            int notifications = 0;
            using var sub = ReactiveUI.MessageBus.Current
                .Listen<VstLibraryChangedNotification>()
                .Subscribe(_ => notifications++);

            Assert.Equal(2, vm.Plugins.Count);
            await vm.RescanInBackgroundAsync();          // 扫描在后台，续体回 UI 线程刷新

            Assert.True(scanned, "重扫动作应被调用");
            Assert.Equal(3, vm.Plugins.Count);           // 新插件出现在列表里
            Assert.Equal("AmpVerb", vm.Plugins[0].Name);
            Assert.Equal(1, notifications);              // 恰好广播一次
            Assert.False(vm.IsScanning);
        }

        // ── 路径管理 + 两处同步 ─────────────────────────────────────────────

        [AvaloniaFact]
        public void Browser_ScanPaths_AddRemoveRoundTripsThroughPreferences() {
            List<string> backup = Preferences.Default.VstScanPaths?.ToList() ?? new List<string>();
            try {
                Preferences.Default.VstScanPaths = new List<string>();
                using var vm = Browser();

                Assert.Empty(vm.ScanPaths);
                Assert.True(vm.AddScanPath(@"  C:\Fake\A  "));       // 去空白后写入
                Assert.Equal(new[] { @"C:\Fake\A" }, vm.ScanPaths);
                Assert.Equal(new[] { @"C:\Fake\A" }, Preferences.Default.VstScanPaths);   // 同一份存储

                Assert.False(vm.AddScanPath(@"C:\Fake\A"));          // 重复不加
                Assert.Single(vm.ScanPaths);

                vm.NewPath = @"C:\Fake\B";
                Assert.True(vm.AddPathFromInput());
                Assert.Equal(string.Empty, vm.NewPath);              // 成功后清空输入
                Assert.Equal(2, vm.ScanPaths.Count);

                Assert.True(vm.RemoveScanPath(@"C:\Fake\A"));
                Assert.Equal(new[] { @"C:\Fake\B" }, vm.ScanPaths);
                Assert.Equal(new[] { @"C:\Fake\B" }, Preferences.Default.VstScanPaths);
                Assert.False(vm.RemoveScanPath(@"C:\Fake\A"));       // 已不在，返回 false
            } finally {
                Preferences.Default.VstScanPaths = backup;
                Preferences.Save();
            }
        }

        /// <summary>
        /// 两处同步（方向一）：素材库改动 → 广播 → 另一侧（此处用第二个浏览 VM 代表"偏好设置那一处"的监听端）
        /// 即时跟随；内容一致时不产生回环（用计数式断言证明"各发一次"）。
        /// </summary>
        [AvaloniaFact]
        public void Browser_ChangeBroadcasts_AndOtherSideFollows() {
            List<string> backup = Preferences.Default.VstScanPaths?.ToList() ?? new List<string>();
            try {
                Preferences.Default.VstScanPaths = new List<string>();
                using var library = Browser();      // 素材库页签
                using var other = Browser();        // 代表"偏好设置"侧的监听端（同一份存储 + 同一广播）

                int received = 0;
                using var sub = ReactiveUI.MessageBus.Current
                    .Listen<VstLibraryChangedNotification>()
                    .Subscribe(_ => received++);

                Assert.True(library.AddScanPath(@"C:\Fake\Shared"));
                Assert.Equal(1, received);                                  // 恰好一条广播
                Assert.Equal(new[] { @"C:\Fake\Shared" }, other.ScanPaths); // 另一侧已跟上（同一 UI 线程内同步完成）

                // 反向：外部（偏好设置）改了存储 + 广播 → 素材库跟随
                Preferences.Default.VstScanPaths = new List<string> { @"C:\Fake\Shared", @"C:\Fake\External" };
                VstLibraryChangedNotification.Publish(VstLibraryChangedNotification.SourcePreferences);
                Assert.Equal(2, library.ScanPaths.Count);
                Assert.Equal(2, received);                                  // 自己发的广播不会被自己再发一次（防环）
            } finally {
                Preferences.Default.VstScanPaths = backup;
                Preferences.Save();
            }
        }

        /// <summary>
        /// 两处同步（方向二 / 真视图）：<c>PreferencesView</c> 挂载后监听广播，
        /// 素材库改动 → 该页的路径列表自动重载（直接走视图的订阅与重载方法，不点按钮）。
        /// </summary>
        [AvaloniaFact]
        public void PreferencesView_ReloadsScanPaths_WhenLibraryChanges() {
            List<string> backup = Preferences.Default.VstScanPaths?.ToList() ?? new List<string>();
            try {
                Preferences.Default.VstScanPaths = new List<string> { @"C:\Fake\Old" };
                var preferences = new PreferencesViewModel();
                var view = new PreferencesView { DataContext = preferences };
                var win = Host(view);
                try {
                    Assert.Equal(new[] { @"C:\Fake\Old" }, preferences.VstScanPaths);

                    using var library = Browser();
                    Assert.True(library.AddScanPath(@"C:\Fake\New"));
                    Dispatcher.UIThread.RunJobs();      // 视图侧用 Post 编组，跑空队列

                    Assert.Equal(new[] { @"C:\Fake\Old", @"C:\Fake\New" }, preferences.VstScanPaths);
                } finally {
                    win.Close();
                }
            } finally {
                Preferences.Default.VstScanPaths = backup;
                Preferences.Save();
            }
        }

        // ── 拖拽负载（与 W3 冻结契约一致） ──────────────────────────────────

        [AvaloniaFact]
        public void PluginDragData_UsesFrozenFxChainContract() {
            using var vm = Browser();
            VstPluginItem item = vm.Plugins[0];

            DataTransfer data = PluginBrowserViewModel.CreatePluginDragData(item);
            Assert.Equal("OpenUtau.FxChainItem", FxChainDragData.FormatName);
            string payload = data.TryGetValue(FxChainDragData.Format);
            Assert.Equal("uid-ott", payload);                       // 负载 = 插件 UID
            Assert.Equal(FxChainDragData.VstPayload(item.Uid), payload);
            Assert.Null(FxChainDragData.BuiltInOf(payload));         // VST 负载不是内置负载
        }

        [AvaloniaFact]
        public void PluginDragData_BuiltInPayload_Untouched() {
            // 素材库只发起 VST 负载；内置负载仍由 W3 的契约提供（回归保护）
            string builtIn = FxChainDragData.BuiltInPayload(MixFxModule.Eq);
            Assert.StartsWith(FxChainDragData.BuiltInPrefix, builtIn);
            Assert.Equal("eq", FxChainDragData.BuiltInOf(builtIn)!.Id);
        }

        // ── 页签结构（源码契约，与 MainWindowShellTests 同款做法） ──────────

        [AvaloniaFact]
        public void MainWindow_EffectsTab_HasPluginBrowserStructure() {
            string xaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Views", "MainWindow.axaml"));

            // 四页签外壳保持不变（MainWindowShellTests 也断言这些名字）
            Assert.Contains("x:Name=\"VstPanel\"", xaml);
            Assert.Contains("x:Name=\"EffectsTab\"", xaml);
            Assert.Contains("{DynamicResource sidebar.effects}", xaml);

            // 浏览器：统一搜索框 + 列表 + 空态/未找到 + 路径管理 + 拖拽源
            var search = System.Xml.Linq.XDocument.Parse(xaml).Descendants().Single(e =>
                e.Name.LocalName == "TextBox" && e.Attribute("{http://schemas.microsoft.com/winfx/2006/xaml}Name")?.Value == "PluginSearchBox");
            Assert.Equal("studioSearch", search.Attribute("Classes")?.Value);
            Assert.Equal("{DynamicResource sidebar.effects.search}", search.Attribute("PlaceholderText")?.Value);
            Assert.Contains("ItemsSource=\"{Binding Plugins}\"", xaml);
            Assert.Contains("DataContext=\"{Binding PluginBrowser}\"", xaml);
            Assert.Contains("{Binding ShowNoPlugins}", xaml);
            Assert.Contains("{Binding ShowNoMatch}", xaml);
            Assert.DoesNotContain("x:Name=\"VstPathManager\"", xaml);
            Assert.DoesNotContain("x:Name=\"LibraryNewVstPath\"", xaml);
            Assert.Contains("x:DataType=\"vm:VstPluginItem\"", xaml);
            Assert.Contains("Height=\"46\"", xaml);                          // 列表项 46 高（圆角 6 来自 sideItem）
            Assert.Contains("Classes=\"sideItem\"", xaml);
            Assert.Contains("PointerPressed=\"OnPluginPointerPressed\"", xaml);
            Assert.Contains("PointerMoved=\"OnPluginPointerMoved\"", xaml);

            // 处理器都在代码后置
            string code = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Views", "MainWindow.axaml"));
            Assert.Contains("Click=\"OnRescanVstFromLibrary\"", code);
            // Both the effects and instrument browsers use the same plug-in settings page.
            Assert.True(code.Split("Click=\"OnInstrumentSettings\"").Length >= 3);
            // W11：空态一键加标准路径（同一键在偏好设置 VST 页也有入口）
            Assert.Contains("Click=\"OnAddStandardVstPathsFromLibrary\"", code);
            Assert.Contains("{DynamicResource sidebar.effects.addstandard}", code);
            string prefsXaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Views", "PreferencesView.axaml"));
            Assert.Contains("Click=\"OnAddStandardVstPaths\"", prefsXaml);
            Assert.Contains("{DynamicResource sidebar.effects.addstandard}", prefsXaml);
        }

        // ── W11：标准扫描路径播种 + 一键添加 ───────────────────────────────

        /// <summary>
        /// 假的取目录提供者：把 SpecialFolder 映射到临时目录树；
        /// 只建两个标准目录（CommonFiles\VST3、ProgramFiles\Common Files\VST3），
        /// 故意**不建** LocalApplicationData/ProgramFilesX86 那两个 ⇒ 可验证"只播种存在的目录"。
        /// </summary>
        sealed class FakeFolders : IDisposable {
            readonly string root = Path.Combine(Path.GetTempPath(), "utvtu-w11-" + Guid.NewGuid().ToString("N"));

            public FakeFolders() {
                Directory.CreateDirectory(Path.Combine(root, "CommonFiles", "VST3"));
                Directory.CreateDirectory(Path.Combine(root, "ProgramFiles", "Common Files", "VST3"));
            }

            public string Get(Environment.SpecialFolder folder) => folder switch {
                Environment.SpecialFolder.CommonProgramFiles => Path.Combine(root, "CommonFiles"),
                Environment.SpecialFolder.ProgramFiles => Path.Combine(root, "ProgramFiles"),
                Environment.SpecialFolder.ProgramFilesX86 => Path.Combine(root, "MissingX86"),
                Environment.SpecialFolder.LocalApplicationData => Path.Combine(root, "LocalAppData"),
                Environment.SpecialFolder.UserProfile => Path.Combine(root, "User"),
                _ => Path.Combine(root, "Other"),
            };

            public void Dispose() {
                try { Directory.Delete(root, true); } catch { /* 清理失败无所谓 */ }
            }
        }

        /// <summary>备份/恢复全局 Preferences 的两个字段（用例会写 Preferences.Default 并 Save）。</summary>
        static void WithVstPathPrefs(Action body) {
            List<string> paths = Preferences.Default.VstScanPaths?.ToList() ?? new List<string>();
            bool seeded = Preferences.Default.VstScanPathsSeeded;
            try {
                body();
            } finally {
                Preferences.Default.VstScanPaths = paths;
                Preferences.Default.VstScanPathsSeeded = seeded;
                Preferences.Save();
            }
        }

        [AvaloniaFact]
        public void StandardPaths_AreChosenPerPlatform() {
            using var folders = new FakeFolders();
            string root = folders.Get(Environment.SpecialFolder.CommonProgramFiles);
            root = Path.GetDirectoryName(root)!;      // ...\<root>\CommonFiles → <root>

            var windows = Preferences.StandardVstScanPaths(Preferences.VstPathPlatform.Windows, folders.Get);
            Assert.Equal(4, windows.Count);                                   // 四个候选（存在与否由播种阶段判）
            Assert.Contains(Path.Combine(root, "CommonFiles", "VST3"), windows);
            Assert.Contains(Path.Combine(root, "ProgramFiles", "Common Files", "VST3"), windows);
            Assert.Contains(Path.Combine(root, "LocalAppData", "Programs", "Common", "VST3"), windows);

            var mac = Preferences.StandardVstScanPaths(Preferences.VstPathPlatform.MacOS, folders.Get);
            Assert.Contains("/Library/Audio/Plug-Ins/VST3", mac);
            Assert.Contains(Path.Combine(root, "User", "Library", "Audio", "Plug-Ins", "VST3"), mac);

            var linux = Preferences.StandardVstScanPaths(Preferences.VstPathPlatform.Linux, folders.Get);
            Assert.Contains(Path.Combine(root, "User", ".vst3"), linux);
            Assert.Contains("/usr/lib/vst3", linux);

            // 平台判定本身：本机是 Windows
            Assert.Equal(Preferences.VstPathPlatform.Windows, Preferences.CurrentVstPathPlatform());
        }

        [AvaloniaFact]
        public void SeedStandardPaths_IsIdempotent_AndDoesNotResurrect() {
            WithVstPathPrefs(() => {
                using var folders = new FakeFolders();
                Preferences.Default.VstScanPaths = new List<string>();
                Preferences.Default.VstScanPathsSeeded = false;

                int added = Preferences.SeedStandardVstScanPathsOnce(Preferences.VstPathPlatform.Windows, folders.Get);
                Assert.Equal(2, added);                                       // 只加真实存在的两个目录
                List<string> afterFirst = Preferences.Default.VstScanPaths.ToList();
                Assert.Equal(2, afterFirst.Count);
                Assert.True(Preferences.Default.VstScanPathsSeeded);

                // 幂等：再播种一次不重复
                Assert.Equal(-1, Preferences.SeedStandardVstScanPathsOnce(Preferences.VstPathPlatform.Windows, folders.Get));
                Assert.Equal(afterFirst, Preferences.Default.VstScanPaths.ToList());

                // 用户删掉标准路径 ⇒ 不复活（"已播种"标记已置位）
                Preferences.Default.VstScanPaths.Clear();
                Assert.Equal(-1, Preferences.SeedStandardVstScanPathsOnce(Preferences.VstPathPlatform.Windows, folders.Get));
                Assert.Empty(Preferences.Default.VstScanPaths);

                // 用户主动点按钮 ⇒ 不受标记限制，可以加回来
                Assert.Equal(2, Preferences.AddStandardVstScanPaths(Preferences.VstPathPlatform.Windows, folders.Get));
                Assert.Equal(2, Preferences.Default.VstScanPaths.Count);
            });
        }

        [AvaloniaFact]
        public void AddStandardPaths_SkipsMissingDirectories_AndDedupes() {
            WithVstPathPrefs(() => {
                using var folders = new FakeFolders();
                Preferences.Default.VstScanPaths = new List<string>();
                Assert.Equal(2, Preferences.AddStandardVstScanPaths(Preferences.VstPathPlatform.Windows, folders.Get));
                Assert.Equal(0, Preferences.AddStandardVstScanPaths(Preferences.VstPathPlatform.Windows, folders.Get)); // 已在列表里
            });
        }

        /// <summary>
        /// 空表 ⇒ 播种 + 自动首扫（且只扫一次）；缓存已有插件 ⇒ **不扫**（返回 null，无后台残留）。
        /// W12：`EnsureFirstScan` 返回首扫任务，用例 await 它 —— 不留"扫描还在跑、用例已结束"的窗口。
        /// </summary>
        [AvaloniaFact]
        public async Task Browser_EnsureFirstScan_SeedsAndScansOnlyWhenEmpty() {
            List<string> backupPaths = Preferences.Default.VstScanPaths?.ToList() ?? new List<string>();
            bool backupSeeded = Preferences.Default.VstScanPathsSeeded;
            try {
                using var folders = new FakeFolders();
                Preferences.Default.VstScanPaths = new List<string>();
                Preferences.Default.VstScanPathsSeeded = false;

                var plugins = new List<VstPluginInfo>();
                int scans = 0;
                using var vm = new PluginBrowserViewModel(
                    () => plugins,
                    () => {
                        scans++;
                        plugins.Add(Info("uid-a", "Amp", "Acme", VstPluginType.VST3));   // 首扫后有了
                    });
                Assert.Empty(vm.Plugins);
                await vm.EnsureFirstScan(Preferences.VstPathPlatform.Windows, folders.Get);
                Assert.Null(vm.EnsureFirstScan(Preferences.VstPathPlatform.Windows, folders.Get));   // 幂等：第二次不再触发（返回 null）

                Assert.Equal(1, scans);
                Assert.Equal(2, vm.ScanPaths.Count);        // 播种的标准路径进了页面列表
                Assert.Equal(2, Preferences.Default.VstScanPaths.Count);
                Assert.Single(vm.Plugins);                  // 首扫结果落到列表
                Assert.False(vm.IsScanning);

                // 缓存里已有插件：不再自动扫（返回 null 即"没触发扫描"）
                int scans2 = 0;
                using var cached = new PluginBrowserViewModel(() => SamplePlugins(), () => scans2++);
                Task? triggered = cached.EnsureFirstScan(Preferences.VstPathPlatform.Windows, folders.Get);
                Assert.Null(triggered);
                Assert.Equal(0, scans2);
                Assert.Equal(2, cached.Plugins.Count);      // 缓存里的插件照常显示
            } finally {
                Preferences.Default.VstScanPaths = backupPaths;
                Preferences.Default.VstScanPathsSeeded = backupSeeded;
                Preferences.Save();
            }
        }

        [AvaloniaFact]
        public async Task Browser_AddStandardPathsAndScan_AddsAndScans() {
            List<string> backupPaths = Preferences.Default.VstScanPaths?.ToList() ?? new List<string>();
            bool backupSeeded = Preferences.Default.VstScanPathsSeeded;
            try {
                using var folders = new FakeFolders();
                Preferences.Default.VstScanPaths = new List<string>();
                Preferences.Default.VstScanPathsSeeded = false;

                int scans = 0;
                using var vm = new PluginBrowserViewModel(() => SamplePlugins(), () => scans++);
                int added = await vm.AddStandardPathsAndScanAsync(Preferences.VstPathPlatform.Windows, folders.Get);

                Assert.Equal(2, added);                                     // 两个存在的标准目录
                Assert.Equal(1, scans);                                     // 顺带重扫
                Assert.Equal(2, vm.ScanPaths.Count);                        // 页面列表跟着更新
                Assert.Equal(2, Preferences.Default.VstScanPaths.Count);    // 唯一存储
                Assert.False(Preferences.Default.VstScanPathsSeeded);       // 用户主动添加不置"已播种"标记
            } finally {
                Preferences.Default.VstScanPaths = backupPaths;
                Preferences.Default.VstScanPathsSeeded = backupSeeded;
                Preferences.Save();
            }
        }

        // ── 文案（W12：直接读资源字典，不再动进程级语言状态）────────────────

        /// <summary>
        /// 新增键在 EN / zh 两侧都存在且取值不同（取值相同 ⇒ 该键在 zh 缺失、回退成了英文）。
        /// **不调用 App.SetLanguage**：语言是进程级全局状态，切换窗口期会污染并行用例（集成树里
        /// 那次"Light 偶发失败"最可能的来源）。直接加载两份字典还顺带断言**键集完全一致**。
        /// </summary>
        [AvaloniaFact]
        public void EffectsTab_NewKeys_ResolveInBothLanguages() {
            ResourceDictionary enDict = StringDictionaryProbe.English();
            ResourceDictionary zhDict = StringDictionaryProbe.Chinese();

            // 两个语言文件的键集必须完全一致（新增/漏翻会立刻暴露）
            var enKeys = StringDictionaryProbe.Keys(enDict);
            var zhKeys = StringDictionaryProbe.Keys(zhDict);
            var missingInZh = enKeys.Except(zhKeys).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var missingInEn = zhKeys.Except(enKeys).OrderBy(k => k, StringComparer.Ordinal).ToList();
            Assert.True(missingInZh.Count == 0, "zh 缺键：" + string.Join(", ", missingInZh));
            Assert.True(missingInEn.Count == 0, "en 缺键：" + string.Join(", ", missingInEn));

            foreach (string key in NewKeys) {
                string? en = StringDictionaryProbe.Value(enDict, key);
                string? zh = StringDictionaryProbe.Value(zhDict, key);
                Assert.False(string.IsNullOrWhiteSpace(en), $"EN 缺键/空值：{key}");
                Assert.False(string.IsNullOrWhiteSpace(zh), $"zh-CN 缺键/空值：{key}");
                if (LanguageNeutralKeys.Contains(key)) {
                    Assert.Equal(en, zh);      // 路径示例：两语相同（有意为之）
                } else {
                    Assert.NotEqual(en, zh);
                }
            }
        }

        /// <summary>复用既有键（不新增平行文案）：路径管理按钮与重扫按钮沿用偏好设置那套。</summary>
        [AvaloniaFact]
        public void EffectsTab_ReusesPreferenceKeys() {
            ResourceDictionary en = StringDictionaryProbe.English();
            ResourceDictionary zh = StringDictionaryProbe.Chinese();
            foreach (string key in new[] { "prefs.vst.add", "prefs.vst.remove", "prefs.vst.rescan", "prefs.vst.scanpaths" }) {
                Assert.False(string.IsNullOrWhiteSpace(StringDictionaryProbe.Value(en, key)), $"EN 缺键：{key}");
                Assert.False(string.IsNullOrWhiteSpace(StringDictionaryProbe.Value(zh, key)), $"zh 缺键：{key}");
            }
        }
    }
}
