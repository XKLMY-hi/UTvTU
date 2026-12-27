using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Platform.Storage;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Colors;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.App.Views {
    /// <summary>
    /// 全屏偏好设置（设计稿 6-Preferences）：左导航切页，右侧卡片式内容。
    ///
    /// - DataContext = <see cref="PreferencesViewModel"/>（设置项）
    /// - 检测到的音源列表由宿主把 <see cref="SidebarViewModel"/> 挂到 <c>SingerListHost</c>
    /// - 需要窗口级动作（文件夹 / 文件选择）时交给 <see cref="Host"/>（MainWindow）
    /// - 设置项与旧 PreferencesDialog **一一对应**（直接映射，绑定沿用同一个 VM）
    ///
    /// W4（决策 B6）：插件扫描路径**在素材库与偏好设置两处都有**。两处共用
    /// <c>Preferences.Default.VstScanPaths</c>（唯一存储，不新增平行字段）：一侧改动即写盘并广播
    /// <see cref="VstLibraryChangedNotification"/>，另一侧收到后按内容比对同步（相同则不动 ⇒ 防环）。
    /// 本视图在挂载期间监听广播，卸载即退订。
    /// </summary>
    public partial class PreferencesView : UserControl {
        /// <summary>宿主主窗口；由 MainWindow 注入。</summary>
        public MainWindow? Host { get; set; }

        private IDisposable? vstLibrarySubscription;
        int attachmentGeneration;
        volatile PreferencesViewModel? activeSession;

        public PreferencesView() {
            InitializeComponent();
            VstSettingsSection.IsVisible = OperatingSystem.IsWindows();
            SettingsSearch.TextChanged += OnSettingsSearchChanged;
        }

        /// <summary>挂载即开始监听插件库变更（另一侧改了扫描路径时同步过来）。</summary>
        protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            int generation = ++attachmentGeneration;
            vstLibrarySubscription?.Dispose();
            vstLibrarySubscription = ReactiveUI.MessageBus.Current
                .Listen<VstLibraryChangedNotification>()
                .Subscribe(_ => {
                    var session = activeSession;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => {
                        if (generation == attachmentGeneration && ReferenceEquals(session, ViewModel)) {
                            session?.SyncVstScanPathsFromStore();
                        }
                    });
                });
        }

        /// <summary>卸载即退订（避免实例被广播长期持有）。</summary>
        protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e) {
            base.OnDetachedFromVisualTree(e);
            ++attachmentGeneration;
            vstLibrarySubscription?.Dispose();
            vstLibrarySubscription = null;
        }

        protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change) {
            if (change.Property == DataContextProperty) activeSession = change.NewValue as PreferencesViewModel;
            base.OnPropertyChanged(change);
            if (change.Property == DataContextProperty && change.OldValue is PreferencesViewModel old &&
                !ReferenceEquals(old, change.NewValue)) old.Dispose();
        }

        public void ReleaseSession() {
            if (PageShortcuts.Content is WorkspaceToolView tool) tool.Close();
            PageShortcuts.Content = null;
            DataContext = null;
            SingersDataContext = null;
            Host = null;
        }

        /// <summary>
        /// 从唯一存储（<c>Preferences.Default.VstScanPaths</c>）重载本页的路径列表。
        /// 内容相同则不动；同步期间暂停存盘钩子，避免清空集合时覆盖唯一存储。
        /// </summary>
        public void SyncVstScanPathsFromStore() {
            PreferencesViewModel? vm = ViewModel;
            if (vm == null) {
                return;
            }
            vm.SyncVstScanPathsFromStore();
        }

        /// <summary>音源列表数据源。</summary>
        public object? SingersDataContext {
            get => SingerListHost.DataContext;
            set => SingerListHost.DataContext = value;
        }

        private PreferencesViewModel? ViewModel => DataContext as PreferencesViewModel;
        private Window? HostWindow => Host as Window;

        /// <summary>打开时定位到音频页（稿子的默认页）。</summary>
        public void ShowDefaultPage() {
            SettingsSearch.Text = "";
            ShowPage("audio", NavAudio);
        }
        internal void ShowPlugIns() {
            SettingsSearch.Text = "";
            ShowPage("general", NavGeneral);
            Avalonia.Threading.Dispatcher.UIThread.Post(() => {
                if (IsVisible && PageGeneral.IsVisible) VstSettingsSection.BringIntoView();
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }

        public void ShowShortcuts() {
            SettingsSearch.Text = "";
            ShowPage("shortcuts", NavShortcuts);
        }

        private void OnNavClicked(object? sender, RoutedEventArgs e) {
            if (sender is Button button) {
                ShowPage(button.Tag as string ?? "audio", button);
            }
        }

        private void ShowPage(string tag, Button selected) {
            SettingsScroll.Offset = default;
            PageDescription[!TextBlock.TextProperty] = new DynamicResourceExtension("prefs.description." + tag);
            // The page heading describes the selected configuration area, rather
            // than repeating the generic screen caption for every category.
            PageHeading[!TextBlock.TextProperty] = new DynamicResourceExtension(tag switch {
                "audio" => "prefs.nav.audio",
                "playback" => "prefs.next.playback",
                "library" => "prefs.nav.library",
                "appearance" => "prefs.next.appearance",
                "editor" => "prefs.next.editor",
                "general" => "prefs.next.general",
                "midi" => "prefs.nav.midi",
                "about" => "prefs.nav.about",
                "shortcuts" => "shortcut.caption",
                _ => "prefs.caption",
            });
            PageAudio.IsVisible = tag == "audio";
            PagePlayback.IsVisible = tag == "playback";
            PageLibrary.IsVisible = tag == "library";
            PageAppearance.IsVisible = tag == "appearance";
            PageEditor.IsVisible = tag == "editor";
            PageGeneral.IsVisible = tag == "general";
            PageMidi.IsVisible = tag == "midi";
            PageAbout.IsVisible = tag == "about";
            PageShortcuts.IsVisible = tag == "shortcuts";
            if (tag == "shortcuts" && PageShortcuts.Content == null) PageShortcuts.Content = new ShortcutOverviewWindow { Width = double.NaN };
            foreach (Button nav in new[] { NavAudio, NavLibrary, NavPlayback, NavAppearance, NavEditor, NavMidi, NavGeneral, NavShortcuts, NavAbout }) {
                nav.Classes.Set("selected", nav == selected);
            }
        }

        // Search the existing localized labels, rather than maintaining a second list
        // of settings. A match opens its category; the complete category remains editable.
        private void OnSettingsSearchChanged(object? sender, TextChangedEventArgs e) {
            string[] terms = (SettingsSearch.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var categories = new (Button Nav, Control Page)[] {
                (NavAudio, PageAudio), (NavLibrary, PageLibrary), (NavPlayback, PagePlayback),
                (NavAppearance, PageAppearance), (NavEditor, PageEditor), (NavMidi, PageMidi),
                (NavGeneral, PageGeneral), (NavShortcuts, PageShortcuts), (NavAbout, PageAbout),
            };
            Button? firstMatch = null;
            Button? selectedMatch = null;
            foreach (var (nav, page) in categories) {
                string labels = string.Join(" ", nav.GetLogicalDescendants().OfType<TextBlock>()
                    .Concat(page.GetLogicalDescendants().OfType<TextBlock>()).Select(t => t.Text));
                nav.IsVisible = terms.All(term => labels.Contains(term, StringComparison.CurrentCultureIgnoreCase));
                if (nav.IsVisible) {
                    firstMatch ??= nav;
                    if (nav.Classes.Contains("selected")) selectedMatch = nav;
                }
            }
            SettingsNoResults.IsVisible = firstMatch == null;
            SettingsHeader.IsVisible = firstMatch != null;
            if (firstMatch == null) {
                foreach (var (_, page) in categories) page.IsVisible = false;
            } else if (selectedMatch == null || !categories.Any(c => c.Page.IsVisible)) {
                var target = selectedMatch ?? firstMatch;
                ShowPage(target.Tag as string ?? "audio", target);
            }
        }

        // ── 底部操作条 ───────────────────────────────────────────
        private void OnResetAll(object? sender, RoutedEventArgs e) => Host?.ResetAllPreferences();

        /// <summary>关闭：落盘 + 重套主题/颜色池，然后退出偏好页。</summary>
        private void OnCloseClicked(object? sender, RoutedEventArgs e) => TryLeavePage();

        internal bool TryLeavePage() {
            if (!ApplyPreferences()) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(new MessageCustomizableException(
                    "Failed to save preferences.", $"<translate:errors.failed.save>: {PathManager.Inst.PrefsFilePath}",
                    new IOException("Preferences could not be persisted."))));
                return false;
            }
            Host?.HidePreferences();
            return true;
        }

        private static bool ApplyPreferences() {
            if (!Preferences.TrySave()) return false;
            App.SetTheme();
            return true;
        }

        // ── 路径（音源 / 伴奏库） ─────────────────────────────────
        private void OnOpenSingerFolder(object? sender, RoutedEventArgs e) {
            try {
                Directory.CreateDirectory(ViewModel!.SingerPath);
                OS.OpenFolder(ViewModel!.SingerPath);
            } catch (Exception ex) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(ex));
            }
        }

        private void OnOpenSamplesFolder(object? sender, RoutedEventArgs e) {
            try {
                if (Directory.Exists(ViewModel!.SamplesPath)) {
                    OS.OpenFolder(ViewModel!.SamplesPath);
                }
            } catch (Exception ex) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(ex));
            }
        }

        private void OnResetAddlSingersPath(object? sender, RoutedEventArgs e) => ViewModel!.SetAddlSingersPath(string.Empty);

        private void OnResetSamplesPath(object? sender, RoutedEventArgs e) => ViewModel!.SetSamplesPath(string.Empty);

        private async void OnChangeSingerFolder(object? sender, RoutedEventArgs e) {
            if (Host == null) {
                return;
            }
            var session = ViewModel;
            string? path = await Host.PickFolder(ThemeManager.GetString("prefs.paths.addlsinger"));
            if (!ReferenceEquals(session, ViewModel) || session?.IsDisposed != false) return;
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path)) {
                ViewModel!.SetAddlSingersPath(path!);
            }
        }

        private async void OnChangeSamplesFolder(object? sender, RoutedEventArgs e) {
            if (Host == null) {
                return;
            }
            var session = ViewModel;
            string? path = await Host.PickFolder(ThemeManager.GetString("prefs.paths.samples"));
            if (!ReferenceEquals(session, ViewModel) || session?.IsDisposed != false) return;
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path)) {
                ViewModel!.SetSamplesPath(path!);
            }
        }

        private async void OnReloadSingers(object? sender, RoutedEventArgs e) {
            if (Host == null || LoadingWindow.IsLoading()) {
                return;
            }
            var session = ViewModel;
            LoadingWindow.BeginLoading(Host);
            try {
                await Task.Run(() => SingerManager.Inst.SearchAllSingers());
                if (ReferenceEquals(session, ViewModel) && session?.IsDisposed == false) {
                    DocManager.Inst.ExecuteCmd(new SingersRefreshedNotification());
                }
            } catch (Exception ex) {
                Log.Error(ex, "Failed to reload singers from preferences.");
                if (ReferenceEquals(session, ViewModel) && session?.IsDisposed == false) {
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(ex));
                }
            } finally {
                LoadingWindow.EndLoading();
            }
        }

        // ── 自定义主题 ───────────────────────────────────────────
        private void OnEditCustomTheme(object? sender, RoutedEventArgs e) {
            if (ViewModel is not { ThemeEditable: true } vm || !CustomTheme.Themes.TryGetValue(vm.ThemeName, out var path)) return;
            try {
                ThemeEditorWindow.Show(path);
            } catch (Exception error) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(error));
            }
        }

        private void OnCreateCustomTheme(object? sender, RoutedEventArgs e) {
            if (HostWindow == null) {
                return;
            }
            var session = ViewModel;
            var owner = HostWindow;
            var dialog = new TypeInDialog {
                Title = ThemeManager.GetString("prefs.appearance.customtheme.create.title")
            };
            dialog.SetPrompt(ThemeManager.GetString("prefs.appearance.customtheme.create.prompt"));
            dialog.onFinish = s => {
                if (!ReferenceEquals(session, ViewModel) || session?.IsDisposed != false) return;
                if (string.IsNullOrWhiteSpace(s)) {
                    MessageBox.ShowModal(owner,
                        ThemeManager.GetString("prefs.appearance.customtheme.create.empty"),
                        ThemeManager.GetString("prefs.appearance.customtheme.create.title"));
                    return;
                }
                try {
                    var theme = new CustomTheme.ThemeYaml { Name = s.Trim(), IsDarkMode = ThemeManager.IsDarkMode };
                    if (theme.Name is "Light" or "Dark") theme.Name += " (NEXT)";
                    var path = Path.Combine(PathManager.Inst.ThemesPath, $"next-{Guid.NewGuid():N}.yaml");
                    using (var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write))) {
                        writer.Write(Yaml.DefaultSerializer.Serialize(theme));
                    }
                    session.RefreshThemes();
                    session.ThemeName = CustomTheme.Themes.Single(pair => pair.Value == path).Key;
                    OnEditCustomTheme(sender, e);
                } catch (Exception error) {
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(error));
                }
            };
            dialog.ShowDialog(owner);
        }

        // ── 外部工具路径（vLabeler / setParam / wine） ────────────
        private void OnResetVLabelerPath(object? sender, RoutedEventArgs e) => ViewModel!.SetVLabelerPath(string.Empty);

        private void OnResetSetParamPath(object? sender, RoutedEventArgs e) => ViewModel!.SetSetParamPath(string.Empty);

        private void OnResetUiFont(object? sender, RoutedEventArgs e) => ViewModel?.ResetUiFont();

        private async void OnSelectUiFont(object? sender, RoutedEventArgs e) {
            if (HostWindow == null) {
                return;
            }
            var session = ViewModel;
            var path = await FilePicker.OpenFile(HostWindow, "prefs.appearance.customfont.select", FilePicker.FontFiles);
            if (!ReferenceEquals(session, ViewModel) || session?.IsDisposed != false) return;
            if (!string.IsNullOrEmpty(path) && UiFontManager.IsSupportedFontPath(path)) {
                ViewModel!.SetUiFontPath(path!);
            }
        }

        private void OnResetWinePath(object? sender, RoutedEventArgs e) => ViewModel!.SetWinePath(string.Empty);

        private async void OnSelectVLabelerPath(object? sender, RoutedEventArgs e) {
            if (HostWindow == null) {
                return;
            }
            var session = ViewModel;
            var path = await FilePicker.OpenFile(HostWindow, "prefs.advanced.vlabelerpath", FilePicker.EXE);
            if (!ReferenceEquals(session, ViewModel) || session?.IsDisposed != false) return;
            if (!string.IsNullOrEmpty(path) && OS.AppExists(path)) {
                ViewModel!.SetVLabelerPath(path!);
            }
        }

        private async void OnSelectSetParamPath(object? sender, RoutedEventArgs e) {
            if (HostWindow == null) {
                return;
            }
            var session = ViewModel;
            var path = await FilePicker.OpenFile(HostWindow, "prefs.otoeditor.setparampath", FilePicker.EXE);
            if (!ReferenceEquals(session, ViewModel) || session?.IsDisposed != false) return;
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) {
                ViewModel!.SetSetParamPath(path!);
            }
        }

        private async void OnSelectWinePath(object? sender, RoutedEventArgs e) {
            if (HostWindow == null) {
                return;
            }
            var session = ViewModel;
            var path = await FilePicker.OpenFile(HostWindow, "prefs.advanced.winepath", FilePicker.UnixExecutable);
            if (!ReferenceEquals(session, ViewModel) || session?.IsDisposed != false) return;
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) {
                ViewModel!.SetWinePath(path!);
            }
        }

        private void OnDetectWinePath(object? sender, RoutedEventArgs e) {
            string[] wineNames = { "wine", "wine64", "wine32", "wine32on64" };
            string winePath = string.Empty;
            foreach (string wineName in wineNames) {
                winePath = OS.WhereIs(wineName);
                if (!string.IsNullOrEmpty(winePath)) {
                    break;
                }
            }
            if (!string.IsNullOrEmpty(winePath)) {
                ViewModel!.SetWinePath(winePath);
            }
        }

        // ── 效果器（VST 插件路径） ───────────────────────────────
        private void OnAddVstPath(object? sender, RoutedEventArgs e) {
            var path = NewVstPath.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(path)) {
                ViewModel!.AddVstScanPath(path!);
                NewVstPath.Text = string.Empty;
                // 广播：素材库「效果器」页签同一份数据即时同步
                VstLibraryChangedNotification.Publish(VstLibraryChangedNotification.SourcePreferences);
            }
        }

        private void OnRemoveVstPath(object? sender, RoutedEventArgs e) {
            if (VstPathsList.SelectedItem is string path) {
                ViewModel!.RemoveVstScanPath(path);
                VstLibraryChangedNotification.Publish(VstLibraryChangedNotification.SourcePreferences);
            }
        }

        private void OnRescanVstPlugins(object? sender, RoutedEventArgs e) {
            ViewModel!.RefreshVstPlugins();
            // 广播：素材库页签的列表面向同一注册表，重扫后一起刷新
            VstLibraryChangedNotification.Publish(VstLibraryChangedNotification.SourcePreferences);
        }

        /// <summary>
        /// W11：一键添加平台标准 VST3 扫描目录（幂等）+ 重扫。
        /// 与素材库「效果器」空态按钮走**同一份 Core 命令**（<c>Preferences.AddStandardVstScanPaths</c>）：
        /// 改完把本页列表从唯一存储重载，再广播给素材库侧，最后重扫刷新计数。
        /// </summary>
        private void OnAddStandardVstPaths(object? sender, RoutedEventArgs e) {
            Preferences.AddStandardVstScanPaths();
            SyncVstScanPathsFromStore();
            VstLibraryChangedNotification.Publish(VstLibraryChangedNotification.SourcePreferences);
            ViewModel!.RefreshVstPlugins();
        }

        private void OnOpenReadme(object? sender, RoutedEventArgs e) {
            string path = Path.Combine(PathManager.Inst.RootPath, "README.md");
            if (File.Exists(path)) {
                try {
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                    return;
                } catch (Exception ex) {
                    Log.Error(ex, "[Prefs] Failed to open README");
                }
            }
            OnOpenGithub(sender, e);
        }

        private void OnOpenGithub(object? sender, RoutedEventArgs e) {
            try {
                Process.Start(new ProcessStartInfo("https://github.com/XKLMY-hi/UTvTU") { UseShellExecute = true });
            } catch (Exception ex) {
                Log.Error(ex, "[Prefs] Failed to open GitHub");
            }
        }
    }
}
