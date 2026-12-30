using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia.Threading;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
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
    /// 工作区偏好设置。左侧搜索和导航，右侧按任务分组。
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

        readonly WorkspaceMotion sectionMotion;

        public PreferencesView() {
            InitializeComponent();
            sectionMotion = new(SettingsScroll, MotionKind.Detail);
            NewVstPath.TextChanged += (_, _) => InvalidVstPath.IsVisible = false;
            SettingsSearch.TextChanged += OnSettingsSearchChanged;
            MidiInput.DropDownOpened += (_, _) => LoadMidiInputs();
            MidiInput.SelectionChanged += (_, _) => {
                if (loadingInputs || ViewModel == null || MidiInput.SelectedIndex < 0 ||
                    MidiInput.SelectedItem is not string name) return;
                Preferences.Default.MidiInput = MidiInput.SelectedIndex == 0 ? string.Empty : name;
                MidiUnavailable.IsVisible = false;
                Preferences.Save();
            };
        }

        /// <summary>挂载即开始监听插件库变更（另一侧改了扫描路径时同步过来）。</summary>
        protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            int generation = ++attachmentGeneration;
            if (PagePlugins.IsVisible) ObserveBrowser((Host?.DataContext as MainWindowViewModel)?.PluginBrowser);
            vstLibrarySubscription?.Dispose();
            vstLibrarySubscription = ReactiveUI.MessageBus.Current
                .Listen<VstLibraryChangedNotification>()
                .Subscribe(_ => {
                    var session = activeSession;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => {
                        if (generation == attachmentGeneration && ReferenceEquals(session, ViewModel)) {
                            session?.SyncVstScanPathsFromStore();
                            if (PagePlugins.IsVisible) UpdatePluginPage();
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
            ObserveBrowser(null);
        }

        protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change) {
            if (change.Property == DataContextProperty) activeSession = change.NewValue as PreferencesViewModel;
            base.OnPropertyChanged(change);
            if (change.Property == DataContextProperty && change.OldValue is PreferencesViewModel old &&
                !ReferenceEquals(old, change.NewValue)) old.Dispose();
        }

        public void ReleaseSession() {
            sectionMotion.Finish();
            ++inspectionGeneration;
            RestoreDisclosures();
            ObserveBrowser(null);
            KnownPlugins.ItemsSource = null;
            NewVstPath.Text = string.Empty;
            InvalidVstPath.IsVisible = false;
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

        // One route list keeps navigation, search, and workspace shortcuts in sync.
        bool loadingInputs;
        void LoadMidiInputs() {
            if (ViewModel == null) return;
            var inputs = PerformanceDefaults.Inputs(out var error);
            string selected = Preferences.Default.MidiInput;
            int index = PerformanceDefaults.FindInput(inputs, selected);
            bool missing = index == 0 && !string.IsNullOrEmpty(selected);
            if (missing) {
                index = inputs.Count;
                inputs.Add(selected);
            }
            loadingInputs = true;
            try {
                MidiInput.ItemsSource = inputs;
                MidiInput.SelectedIndex = index;
                MidiUnavailable.IsVisible = missing || error != null;
            } finally { loadingInputs = false; }
        }

        private (Button Nav, Control Page, string Label)[] Categories() => new[] {
            (NavAudio, (Control)PageAudio, "prefs.nav.audio"),
            (NavLibrary, PageLibrary, "prefs.nav.library"),
            (NavPlayback, PagePlayback, "prefs.next.playback"),
            (NavAppearance, PageAppearance, "prefs.next.appearance"),
            (NavEditor, PageEditor, "prefs.next.editor"),
            (NavRender, PageRender, "prefs.next.render"),
            (NavGeneral, PageGeneral, "prefs.next.general"),
            (NavPlugins, PagePlugins, "prefs.next.plugins"),
            (NavShortcuts, PageShortcuts, "shortcut.caption"),
            (NavAbout, PageAbout, "prefs.nav.about"),
        };

        public void ShowDefaultPage() => Navigate(NavAudio);
        internal void ShowEngines() => Navigate(NavGeneral);
        internal void ShowPlugIns() => Navigate(NavPlugins);
        public void ShowShortcuts() => Navigate(NavShortcuts);

        private void Navigate(Button target) {
            SettingsSearch.Text = "";
            ShowPage(target);
        }

        private void OnNavClicked(object? sender, RoutedEventArgs e) {
            if (sender is Button button) ShowPage(button);
        }

        private void ShowPage(Button selected) {
            var terms = SearchTerms();
            bool transition = !selected.Classes.Contains("selected") && terms.Length == 0 && IsEffectivelyVisible;
            SettingsScroll.Offset = default;
            SettingsNoResults.IsVisible = false;
            SettingsHeader.IsVisible = true;
            foreach (var (nav, page, label) in Categories()) {
                bool active = nav == selected;
                page.IsVisible = active;
                nav.Classes.Set("selected", active);
                if (!active) continue;
                PageDescription[!TextBlock.TextProperty] = new DynamicResourceExtension("prefs.description." + nav.Tag);
                PageHeading[!TextBlock.TextProperty] = new DynamicResourceExtension(label);
            }
            if (PageAudio.IsVisible) LoadMidiInputs();
            if (PageGeneral.IsVisible) _ = CheckRuntimeAsync();
            if (PagePlugins.IsVisible) {
                ObserveBrowser((Host?.DataContext as MainWindowViewModel)?.PluginBrowser);
                if (activeBrowser == null) UpdatePluginPage();
            } else {
                ObserveBrowser(null);
            }
            if (PageShortcuts.IsVisible && PageShortcuts.Content == null)
                PageShortcuts.Content = new ShortcutOverviewWindow { Width = double.NaN };
            selected.BringIntoView();
            RevealResults(terms);
            if (transition) sectionMotion.Enter(MotionOrigin.Capture(this, source: selected));
            else sectionMotion.Finish();
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (!e.Handled && e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control) {
                SettingsSearch.Focus();
                SettingsSearch.SelectAll();
                e.Handled = true;
            } else if (!e.Handled && e.Key == Key.Escape && SettingsSearch.IsFocused &&
                       !string.IsNullOrEmpty(SettingsSearch.Text)) {
                SettingsSearch.Text = "";
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        // Only restore groups we opened for the search. Manual disclosure is per workspace.
        readonly List<Expander> searchOpened = new();
        int searchGeneration;

        void RestoreDisclosures() {
            ++searchGeneration;
            foreach (var item in searchOpened) item.IsExpanded = false;
            searchOpened.Clear();
        }

        string[] SearchTerms() => (SettingsSearch.Text ?? "").Split(' ',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        static string? Caption(Control control) => control switch {
            Expander { Header: string header } => header,
            TextBlock text => text.Text,
            ContentControl { Content: string caption } => caption,
            Button button => Avalonia.Automation.AutomationProperties.GetName(button),
            _ => null,
        };

        // Logical children remain searchable while their expander has no visible presenter.
        static bool Matches(Control page, string label, string[] terms) {
            string labels = ThemeManager.GetString(label) + " " + string.Join(" ",
                page.GetLogicalDescendants().OfType<Control>().Select(Caption).Where(s => !string.IsNullOrWhiteSpace(s)));
            return terms.All(term => labels.Contains(term, StringComparison.CurrentCultureIgnoreCase));
        }

        void RevealResults(string[] terms) {
            RestoreDisclosures();
            if (terms.Length == 0) return;
            var page = Categories().FirstOrDefault(c => c.Page.IsVisible).Page;
            if (page == null) return;
            Control? target = null;
            int best = 0;
            foreach (var control in page.GetLogicalDescendants().OfType<Control>()) {
                if (Caption(control) is not { Length: > 0 } caption) continue;
                int score = terms.Count(t => caption.Contains(t, StringComparison.CurrentCultureIgnoreCase));
                if (score == 0) continue;
                var group = control as Expander ?? control.GetLogicalAncestors().OfType<Expander>().FirstOrDefault();
                if (group is { IsExpanded: false }) {
                    group.IsExpanded = true;
                    searchOpened.Add(group);
                }
                if (score <= best) continue;
                best = score;
                target = control;
            }
            if (target == null) return;
            int request = searchGeneration;
            Dispatcher.UIThread.Post(() => {
                if (request != searchGeneration || !target.IsEffectivelyVisible) return;
                // Do not focus the hit. The next keystroke must stay in the search field.
                target.BringIntoView();
            }, DispatcherPriority.Loaded);
        }

        private void OnSettingsSearchChanged(object? sender, TextChangedEventArgs e) {
            var terms = SearchTerms();
            var categories = Categories();
            Button? firstMatch = null, selectedMatch = null;
            foreach (var (nav, page, label) in categories) {
                nav.IsVisible = terms.Length == 0 || Matches(page, label, terms);
                if (!nav.IsVisible) continue;
                firstMatch ??= nav;
                if (nav.Classes.Contains("selected")) selectedMatch = nav;
            }
            SettingsNoResults.IsVisible = firstMatch == null;
            SettingsHeader.IsVisible = firstMatch != null;
            if (firstMatch == null) {
                RestoreDisclosures();
                foreach (var (_, page, _) in categories) page.IsVisible = false;
                SettingsScroll.Offset = default;
            } else if (selectedMatch == null || !categories.Any(c => c.Page.IsVisible)) {
                ShowPage(selectedMatch ?? firstMatch);
            } else {
                RevealResults(terms);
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
            string? path = await Host.PickFolder("prefs.paths.addlsinger");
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
            string? path = await FilePicker.OpenFolder(Host, "prefs.paths.samples", session?.SamplesPath);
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
