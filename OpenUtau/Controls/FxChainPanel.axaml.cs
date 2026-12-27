using Avalonia.VisualTree;
using System;
using System.Threading;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Serilog;

namespace OpenUtau.App.Controls {
    /// <summary>
    /// 统一横向效果器机架——主编辑器与混音台共用的底部编辑界面，**可独立实例化并 headless 测试**：
    /// 不依赖真实窗口、不依赖音频设备（编辑器派发走可注入的 <see cref="IFxChainEditorLauncher"/>）。
    ///
    /// 数据流（冻结契约 §1.1）：
    /// · 宿主把"当前选中轨道"送进来 —— 直接赋 <see cref="Track"/>，或
    ///   <see cref="BindSelection"/> 接一条 <c>IObservable&lt;UTrack?&gt;</c>
    ///   （集成时 = <c>mixerViewModel.WhenAnyValue(x =&gt; x.SelectedTrack)</c>）；
    /// · 面板**不写** <c>MixerViewModel</c>；一切模型变更由 VM 走 <c>DocManager.ExecuteCmd</c>。
    /// </summary>
    public partial class FxChainPanel : UserControl, IDisposable {
        /// <summary>当前选中轨道（面板显示它的链）。</summary>
        public static readonly StyledProperty<UTrack?> TrackProperty =
            AvaloniaProperty.Register<FxChainPanel, UTrack?>(nameof(Track));

        IDisposable? selectionSub;
        int selectionVersion;
        bool shutdown;
        internal int SelectionVersion => selectionVersion;
        internal bool IsSelectionCurrent(int version) => !shutdown && version == selectionVersion;

        public FxChainPanel() {
            InitializeComponent();
            ViewModel = new FxChainViewModel { Launcher = new FxChainEditorLauncher(this) };
            DataContext = ViewModel;
            // 素材库「效果器」页签（W4）按 FxChainDragData.Format 拖入
            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragOverEvent, OnDragOver);
            AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
            AddHandler(DragDrop.DropEvent, OnDrop);
        }

        /// <summary>面板 ViewModel（测试与宿主都从这里读链行）。</summary>
        public FxChainViewModel ViewModel { get; }

        internal void SelectSlot(int index) {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => {
                if (shutdown || !IsVisible) return;
                if (index >= ViewModel.Rows.Count) {
                    OnAddClick(AddButton, new RoutedEventArgs());
                } else if (RackScroll.GetVisualDescendants().OfType<ListBox>().FirstOrDefault() is { } list) {
                    list.SelectedIndex = index;
                }
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }

        void OnOpenPlugin(object? sender, RoutedEventArgs e) {
            if (sender is Button { DataContext: FxChainRowViewModel { IsBuiltIn: false } row }) row.Activate();
        }

        void OnSlotDoubleTapped(object? sender, TappedEventArgs e) {
            if (sender is Control { DataContext: FxChainRowViewModel { IsBuiltIn: false } row }) {
                row.Activate();
                e.Handled = true;
            }
        }

        void OnEffectListKeyDown(object? sender, KeyEventArgs e) {
            if (e.Handled || sender is not ListBox { SelectedItem: FxChainRowViewModel row } || e.Source is Button) return;
            if (e.Key == Key.Enter && !row.IsBuiltIn) {
                row.Activate();
                e.Handled = true;
            } else if (e.KeyModifiers.HasFlag(KeyModifiers.Alt) && e.Key is Key.Left or Key.Right) {
                row.RequestMove(e.Key == Key.Left ? -1 : 1);
                e.Handled = true;
            }
        }

        void OnSlotMenu(object? sender, RoutedEventArgs e) {
            if (sender is not Button { DataContext: FxChainRowViewModel row } button) return;
            var menu = new MenuFlyout();
            if (!row.IsBuiltIn) {
                var replace = new MenuItem { Header = ThemeManager.GetString("rack.replace") };
                replace.Click += (_, _) => row.RequestReplacement();
                menu.Items.Add(replace);
            }
            menu.Items.Add(new MenuItem { Header = ThemeManager.GetString("rack.left"),
                Command = row.MoveUpCommand, IsEnabled = row.Order > 1 });
            menu.Items.Add(new MenuItem { Header = ThemeManager.GetString("rack.right"),
                Command = row.MoveDownCommand, IsEnabled = row.Order < ViewModel.Rows.Count });
            menu.Items.Add(new MenuItem { Header = ThemeManager.GetString("fxchain.remove.tip"), Command = row.RemoveCommand });
            menu.ShowAt(button);
        }

        internal void UseMixerLayout() {
            // 用同一个效果链模型和编辑器，仅实例化当前行的参数面板。
            RackScroll.HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
            RackScroll.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
            RackScroll.Content = new ContentControl {
                ContentTemplate = (Avalonia.Controls.Templates.IDataTemplate)Resources["MixerRack"]!,
                Content = ViewModel,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            };
        }

        /// <summary>当前选中轨道。</summary>
        public UTrack? Track {
            get => GetValue(TrackProperty);
            set => SetValue(TrackProperty, value);
        }

        /// <summary>
        /// 冻结契约接线口：把宿主（W1 <c>MixerViewModel</c>）的选中轨道流送进来。
        /// 传 null 也可（面板显示"未选择轨道"）。
        /// <c>Track</c> 是 <c>StyledProperty</c>（绑定 / 布局有 UI 线程亲缘）⇒ 宿主若从
        /// 后台线程推值（例如在异步任务里改选中态），这里编组回 UI 线程。
        ///
        /// 判据**不用** <c>Dispatcher.UIThread.CheckAccess()</c>：它在 headless 测试宿主下会误判为
        /// true（实测：命令在测试线程内联派发时它仍返回 true，于是没编组、直接崩在
        /// <c>SetValue</c> → <c>Dispatcher.VerifyAccess</c>）。改为锚定**订阅建立时的线程**
        /// （宿主在 UI 线程构造面板并接线），跨线程一律 Post。
        /// </summary>
        public void BindSelection(IObservable<UTrack?> selection) {
            if (shutdown) return;
            int version = ++selectionVersion;
            selectionSub?.Dispose();
            var owner = Thread.CurrentThread;
            selectionSub = selection.Subscribe(t => {
                var document = DocManager.Inst.Project;
                bool documentTrack = t != null && document.tracks.Contains(t);
                void ApplySelection() {
                    if (IsSelectionCurrent(version) && ReferenceEquals(document, DocManager.Inst.Project) &&
                        (!documentTrack || document.tracks.Contains(t!))) Track = t;
                }
                if (Thread.CurrentThread == owner) {
                    ApplySelection();
                } else {
                    Dispatcher.UIThread.Post(ApplySelection);
                }
            });
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (!shutdown && change.Property == TrackProperty) {
                ViewModel.Attach(Track);
            }
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            // 视图切换时面板会被 reparent：订阅随挂载启停（防重复订阅 + 防孤儿监听）
            ViewModel.Subscribe();
        }

        /// <summary>Final host shutdown. Temporary reparenting only calls Unsubscribe.</summary>
        public void Shutdown() {
            if (shutdown) return;
            shutdown = true;
            selectionVersion++;
            selectionSub?.Dispose();
            selectionSub = null;
            ViewModel.Dispose();
        }

        public void Dispose() => Shutdown();

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            ViewModel.Unsubscribe();
            base.OnDetachedFromVisualTree(e);
        }

        // ══════════════════ 「＋」：加内置模块 / 浏览插件 ══════════════════

        void OnAddClick(object? sender, RoutedEventArgs e) {
            int version = selectionVersion;
            var target = ViewModel.CaptureTarget();
            if (target == null || !target.IsCurrent) return;
            var flyout = new MenuFlyout();
            foreach (var descriptor in FxChainCatalog.BuiltIns) {
                var module = descriptor.Module;
                var item = new MenuItem { Header = ThemeManager.GetString(descriptor.NameKey) };
                item.Click += (_, _) => {
                    if (IsSelectionCurrent(version)) ViewModel.AddBuiltIn(target, module);
                };
                flyout.Items.Add(item);
            }
            if (OperatingSystem.IsWindows()) {
                var browse = new MenuItem { Header = ThemeManager.GetString("fxchain.addvst") };
                browse.Click += (_, _) => {
                    if (IsSelectionCurrent(version)) ViewModel.BrowseVst(target);
                };
                flyout.Items.Add(browse);
            }
            flyout.ShowAt(AddButton);
        }

        // ══════════════════ 素材库拖入 ══════════════════

        void OnDragOver(object? sender, DragEventArgs e) {
            bool accept = !shutdown && ViewModel.CaptureTarget()?.CanExecute == true && FxChainDragData.Read(e) != null;
            e.DragEffects = accept ? DragDropEffects.Copy : DragDropEffects.None;
            ((IPseudoClasses)ChainRoot.Classes).Set("dragover", accept);
            e.Handled = true;
        }

        void OnDragLeave(object? sender, RoutedEventArgs e) =>
            ((IPseudoClasses)ChainRoot.Classes).Set("dragover", false);

        void OnDrop(object? sender, DragEventArgs e) {
            string? payload = FxChainDragData.Read(e);
            if (payload != null && ViewModel.DropPayload(payload)) {
                e.DragEffects = DragDropEffects.Copy;
            }
            ((IPseudoClasses)ChainRoot.Classes).Set("dragover", false);
            e.Handled = true;
        }
    }

    /// <summary>
    /// 默认派发端（B5）：
    /// · 内置伪插件 → <see cref="MixFxDialog.Open"/>（既有非模态三面板弹层；每轨单窗）；
    /// · VST → **原生 GUI 窗口**（<c>VstEffect.OpenNativeEditorAsync</c>，B5「不做自绘参数界面」）；
    ///   打不开时退回既有 <see cref="VstEditorWindow"/>（信息面板 + 手动"打开 GUI"重试）作为诊断兜底；
    /// · 浏览插件 → 既有选择器（从 TrackEffectRack 迁移，能力不丢）。
    /// </summary>
    public sealed class FxChainEditorLauncher : IFxChainEditorLauncher {
        readonly FxChainPanel panel;

        public FxChainEditorLauncher(FxChainPanel panel) => this.panel = panel;

        Window? OwnerWindow =>
            TopLevel.GetTopLevel(panel) as Window
            ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

        /// <summary>B5：内置三件套共用同一个内置编辑器弹层（MixFxDialog 自己保证每轨单窗 + 非模态）。</summary>
        public void OpenBuiltInEditor(UTrack track, MixFxModule module) {
            if (panel.ViewModel.CaptureTarget(track)?.IsCurrent != true) return;
            MixFxDialog.Open(OwnerWindow, track);
        }

        /// <summary>B5：VST → 插件原生窗口。</summary>
        public void OpenVstEditor(UTrack track, int slotIndex) {
            if (OperatingSystem.IsWindows()) _ = OpenVstEditorAsync(track, slotIndex);
        }

        async System.Threading.Tasks.Task OpenVstEditorAsync(UTrack track, int slotIndex) {
            var target = panel.ViewModel.CaptureTarget(track, slotIndex);
            int version = panel.SelectionVersion;
            bool Current() => panel.IsSelectionCurrent(version) && target?.IsCurrent == true;
            if (!Current()) return;
            var slot = SlotAt(track, slotIndex);
            if (slot == null || !slot.IsLoaded || slot.Entry == null) {
                return;
            }
            // 共享实例：没有就现加载（原生调用走异步路径，不卡 UI 线程）
            var fx = VstPluginManager.Inst.GetEffect(track, slotIndex)
                     ?? await VstPluginManager.Inst.LoadEffectAsync(track, slot);
            if (!Current()) return;
            if (fx == null) {
                OnUi(() => {
                    if (Current()) ShowInfo($"{ThemeManager.GetString("effects.error.load")}\n" +
                        $"{VstBridge.LastError() ?? ThemeManager.GetString("effects.error.unknown")}");
                });
                return;
            }
            bool opened = false;
            string? failure = null;
            try {
                var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow ?? OwnerWindow;
                opened = await fx.OpenNativeEditorAsync(owner?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
            } catch (Exception ex) {
                failure = ex.Message;
                Log.Error(ex, $"[FxChain] native editor failed for {fx.DisplayName}");
            }
            if (!opened) {
                // 原生 GUI 打不开：退回诊断窗（不丢"打开 GUI / 看插件信息"的能力）
                // await 之后的续体正常回到 UI 上下文；这里仍显式编组一次，
                // 以便将来允许从后台线程调用而不用逐个补编组。
                OnUi(() => {
                    bool SameEffect() => Current() && ReferenceEquals(fx, VstPluginManager.Inst.GetEffect(track, slotIndex));
                    if (SameEffect()) new VstEditorWindow(fx, SameEffect, failure).Show(OwnerWindow);
                });
            }
        }

        readonly UiThreadAffinity affinity = new UiThreadAffinity();

        /// <summary>
        /// UI 线程编组（本派发端接触的全是窗口/控件）。
        /// 判据用 `UiThreadAffinity`（锚定**本控件构造时所属线程**）而非 `CheckAccess()`：
        /// 后者在 headless 测试宿主下会误判为 true（我们已因此踩过两次）。
        /// </summary>
        void OnUi(Action action) => affinity.Post(action);

        /// <summary>浏览并加载插件（从 TrackEffectRack.BrowsePlugin 迁移；选择结果走命令写槽）。</summary>
        public void BrowsePlugin(UTrack track, int slotIndex) {
            var target = panel.ViewModel.CaptureTarget(track, slotIndex);
            int version = panel.SelectionVersion;
            if (target == null || !target.IsCurrent || !panel.IsSelectionCurrent(version)) return;
            VstPluginRegistry.Inst.ScanAll();
            var effects = VstPluginRegistry.Inst.Effects;
            var instruments = VstPluginRegistry.Inst.All.Where(p => !p.IsEffect).ToList();

            if (effects.Count == 0) {
                string msg = ThemeManager.GetString("effects.noplugins");
                if (instruments.Count > 0) {
                    msg += $"\n\n{instruments.Count} {ThemeManager.GetString("effects.instruments.excluded")}";
                }
                msg += $"\n\n{ThemeManager.GetString("effects.addscanpaths")}";
                ShowInfo(msg);
                return;
            }

            var picker = new WorkspaceToolView {
                Title = ThemeManager.GetString("effects.selecteffect"),
                Width = 520, Height = 420,
            };
            var layout = new StackPanel { Margin = new Thickness(12), Spacing = 6 };

            layout.Children.Add(new TextBlock {
                Text = $"{effects.Count} {ThemeManager.GetString("effects.available")}" +
                       (instruments.Count > 0
                           ? $" ({instruments.Count} {ThemeManager.GetString("effects.instruments.filtered")})"
                           : ""),
                FontSize = 11, Opacity = 0.55,
            });

            var search = new TextBox {
                PlaceholderText = ThemeManager.GetString("effects.filter"), FontSize = 11,
            };
            layout.Children.Add(search);

            var list = new ListBox { ItemsSource = effects.ToList(), Height = 260 };
            layout.Children.Add(list);

            search.TextChanged += (_, _) => {
                string filter = search.Text?.ToLowerInvariant() ?? "";
                list.ItemsSource = string.IsNullOrEmpty(filter)
                    ? effects
                    : effects.Where(p => p.Name.ToLowerInvariant().Contains(filter)
                        || p.Vendor.ToLowerInvariant().Contains(filter)).ToList();
            };

            void Load(VstPluginEntry entry) {
                // 选择对话框留在命令外；写 UID + 异步加载进命令（可撤销）
                if (panel.IsSelectionCurrent(version)) panel.ViewModel.LoadPlugin(target, slotIndex, entry.Uid);
                picker.Close();
            }

            list.DoubleTapped += (_, _) => {
                if (list.SelectedItem is VstPluginEntry entry) {
                    Load(entry);
                }
            };

            var buttons = new StackPanel {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 8,
            };
            var load = new Button { Content = ThemeManager.GetString("effects.load"), Width = 64 };
            load.Click += (_, _) => {
                if (list.SelectedItem is VstPluginEntry entry) {
                    Load(entry);
                } else {
                    picker.Close();
                }
            };
            var cancel = new Button { Content = ThemeManager.GetString("effects.cancel"), Width = 64 };
            cancel.Click += (_, _) => picker.Close();
            buttons.Children.Add(load);
            buttons.Children.Add(cancel);
            layout.Children.Add(buttons);

            picker.Content = layout;
            var owner = OwnerWindow;
            if (owner != null) {
                picker.ShowDialog(owner);
            } else {
                picker.Show();
            }
        }

        static VstPluginSlot? SlotAt(UTrack track, int slotIndex) =>
            track.VstSlots != null && slotIndex >= 0 && slotIndex < track.VstSlots.Count
                ? track.VstSlots[slotIndex]
                : null;

        void ShowInfo(string text) {
            var window = new WorkspaceToolView {
                Title = ThemeManager.GetString("effects.info"),
                Width = 400, Height = 190,
            };
            var stack = new StackPanel { Margin = new Thickness(14), Spacing = 8 };
            stack.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
            var ok = new Button {
                Content = ThemeManager.GetString("effects.ok"), Width = 60,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            ok.Click += (_, _) => window.Close();
            stack.Children.Add(ok);
            window.Content = stack;
            var owner = OwnerWindow;
            if (owner != null) {
                window.ShowDialog(owner);
            } else {
                window.Show();
            }
        }
    }
}
