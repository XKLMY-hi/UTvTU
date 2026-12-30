using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.ViewModels;
using ReactiveUI;
using Serilog;

namespace OpenUtau.App.Controls {
    interface IValueTip {
        void ShowValueTip();
        void HideValueTip();
        void UpdateValueTip(string text);
    }

    public partial class PianoRoll : UserControl, IValueTip, ICmdSubscriber, IDisposable {
        public MainWindow? MainWindow { get; set; }
        public PianoRollViewModel ViewModel;

        private readonly KeyModifiers cmdKey =
            OS.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        private KeyboardPlayState? keyboardPlayState;
        private NoteEditState? editState;
        private Window? inputWindow;
        private Point valueTipPointerPosition;
        private Control? lastNotesCanvas;
        private Point lastNotesCanvasPoint;
        private NoteSplitEditState? keyboardSplitState;
        private bool splitKeyHeld;
        private bool shouldOpenNotesContextMenu;

        private bool isSelectingRange;
        PlaybackManager.TimelineSeek? timelineSeek;
        private Point rangeSelectStartPoint = default;
        private const double RangeSelectThreshold = 5; // pixels
        IPointer? timelinePointer;
        Control? timelineControl;

        private ReactiveCommand<Unit, Unit>? lyricsDialogCommand;
        private ReactiveCommand<Unit, Unit>? noteDefaultsCommand;
        private ReactiveCommand<BatchEdit, Unit>? noteBatchEditCommand;

        private Window RootWindow => (Window)TopLevel.GetTopLevel(this)!;

        // 平滑滚动/缩放（上游 1c43dc2b，本仓适配版见 SmoothViewport）：
        // 一次滚轮步进沿 0.18s 的四次曲线滑过去，途中续接；"减少动效"时自动退化为立即设值。
        private readonly ValueGlide hScroll;
        private readonly ValueGlide vScroll;
        private readonly ZoomGlide xZoom;
        private readonly ZoomGlide yZoom;

        /// <summary>
        /// 表达式/曲线区（**行面板**，W20）。状态写 `Preferences.Default.PanelLayout` 的
        /// `PianoRollExpHeight` / `PianoRollExpCollapsed`，**不另开存储**
        /// （`PanelSlot.Width` 在行面板里承载的就是"高"）。
        /// </summary>
        public PanelSlot ExpPanel { get; } = new PanelSlot(
            "pianoroll-exp",
            Preferences.Default.PanelLayout.PianoRollExpHeight,
            ViewConstants.ExpHeightMin,
            ViewConstants.ExpHeightMax);

        private bool syncingExpPanel;

        // The embedded and detached editor share one inspector, selection
        // subscription and input session. Moving it is independent of ShowNoteParams.
        ContentControl? inspectorHost;
        internal void SetInspectorHost(ContentControl? target, Action? showLibrary = null) {
            if (ReferenceEquals(target, inspectorHost)) return;
            if (inspectorHost == null) NoteInspector.Child = null;
            else inspectorHost.Content = null;
            inspectorHost = target;
            InspectorContent.SetLibraryAction(showLibrary);
            if (target == null) {
                NoteInspector.Width = double.NaN;
                InspectorContent.Width = LocalInspectorWidth(Bounds.Width);
                NoteInspector.Child = InspectorContent;
            } else {
                NoteInspector.Width = 0;
                InspectorContent.Width = double.NaN;
                target.Content = InspectorContent;
            }
            compactInspector = false;
            UpdateInspector(Bounds.Width);
        }

        bool compactInspector;
        bool CompactLocal(double width) => inspectorHost == null && width > 0 && width < 700;
        void UpdateInspector(double width) {
            bool compact = CompactLocal(width);
            if (!compact) compactInspector = false;
            bool active = compact ? compactInspector : ViewModel.NotesViewModel.ShowNoteParams;
            NoteInspector.IsVisible = inspectorHost == null && active;
            InspectorSwitch.IsChecked = active;
            if (inspectorHost == null) InspectorContent.Width = LocalInspectorWidth(width);
        }

        void ToggleInspector(object? sender, RoutedEventArgs args) {
            if (CompactLocal(Bounds.Width)) {
                compactInspector = !compactInspector;
                UpdateInspector(Bounds.Width);
            } else {
                var notes = ViewModel.NotesViewModel;
                notes.ShowNoteParams = !notes.ShowNoteParams;
            }
        }

        void ToolbarScrolled(object? sender, ScrollChangedEventArgs args) {
            double room = EditorScroll.Viewport.Width + (EditorBack.IsVisible ? 40 : 0);
            bool overflow = EditorScroll.Extent.Width > room + .5 && room > 0;
            EditorBack.IsVisible = EditorNext.IsVisible = overflow;
            EditorBack.IsEnabled = EditorScroll.Offset.X > .5;
            EditorNext.IsEnabled = EditorScroll.Offset.X + EditorScroll.Viewport.Width < EditorScroll.Extent.Width - .5;
        }

        void PageToolbar(object? sender, RoutedEventArgs args) {
            double step = Math.Max(100, EditorScroll.Viewport.Width - 56);
            EditorScroll.Offset += new Vector(sender == EditorBack ? -step : step, 0);
        }

        void ToolWheel(object? sender, PointerWheelEventArgs args) {
            if (!EditorBack.IsVisible || args.Delta.Y == 0) return;
            EditorScroll.Offset += new Vector(-96 * args.Delta.Y, 0);
            args.Handled = true;
        }

        static double LocalInspectorWidth(double width) => Math.Clamp(Math.Round(width * .24), 272, 344);
        private void EditorSizeChanged(object? sender, SizeChangedEventArgs args) {
            UpdateInspector(args.NewSize.Width);
            UpdateRibbonHeight(args.NewSize.Height);
        }

        public PianoRoll(PianoRollViewModel model) {
            InitializeComponent();
            DataContext = ViewModel = model;
            SetupLyricRibbon();
            SetupSteps();
            messageSubs.Add(model.NotesViewModel.WhenAnyValue(vm => vm.ShowNoteParams)
                .Subscribe(_ => UpdateInspector(Bounds.Width)));
            InspectorContent.VocalPitchRequested += GenerateVocalPitch;
            messageSubs.Add(model.NotesViewModel.WhenAnyValue(vm => vm.Part)
                .Subscribe(_ => affinity.Post(RefreshVoice)));
            var smoothViewport = new SmoothViewport(this);
            hScroll = smoothViewport.Scroll(HScrollBar);
            vScroll = smoothViewport.Scroll(VScrollBar);
            xZoom = smoothViewport.Zoom((position, delta) => ViewModel.NotesViewModel.OnXZoomed(position, delta));
            yZoom = smoothViewport.Zoom((position, delta) => ViewModel.NotesViewModel.OnYZoomed(position, delta));
            VScaler.ZoomRequested += step => {
                yZoom.By(new Point(0, 0.5), 0.1 * step, true);
                LyricBox?.EndEdit();
            };
            // 编排区拖动卷帘视口指示条 ⇒ 同步卷帘滚动（上游 9caec1a6；只改视口，不入撤销栈）
            messageSubs.Add(MessageBus.Current.Listen<PianoRollViewportScrollEvent>()
                .Subscribe(e => {
                    ViewModel.NotesViewModel.TickOffset =
                        ViewModel.NotesViewModel.ClampTickOffset(e.TickOffset);
                }));
            SetupExpPanel();
            ValueTip.IsVisible = false;
            messageSubs.Add(model.WhenAnyValue(vm => vm.ToolIndex).Skip(1).Subscribe(_ => FinishNoteEdit()));
            SetPenToolIcon();
            penTool.AddHandler(PointerPressedEvent, OnToolButtonPointerPressed, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, true);
            this.LayoutUpdated += PianoRollLayoutUpdated;
        }

        public void InputCaptureLost(object? sender, PointerCaptureLostEventArgs args) {
            // Avalonia releases mouse capture on button-up; a two-phase preview remains editable.
            // Capture stolen by another control, window deactivation and detach still cancel it.
            if (ReferenceEquals(args.Source, editState?.control) &&
                !(editState is PitchCurveState { IsInAdjustingPhase: true } && args.Pointer.Captured == null)) FinishNoteEdit();
            if (ReferenceEquals(args.Source, keyboardPlayState?.Control)) FinishKeyboardPlay();
            if (ReferenceEquals(args.Source, timelineControl)) {
                timelineSeek = null;
                timelinePointer = null;
                timelineControl = null;
                isSelectingRange = false;
            }
        }

        void FinishNoteEdit() {
            var state = editState;
            editState = null; // Release capture may synchronously raise CaptureLost.
            state?.Cancel();
            Cursor = null;
        }

        void EndNoteEdit(IPointer pointer, Point point) {
            var state = editState;
            editState = null;
            state?.End(pointer, point);
            Cursor = null;
        }

        void FinishKeyboardPlay() {
            var state = keyboardPlayState;
            keyboardPlayState = null;
            state?.Cancel();
        }

        public void CancelActiveInput() {
            VelocityEditor.EndDrag();
            EndWordDrag();
            FinishNoteEdit();
            FinishKeyboardPlay();
            ReleaseSplitKey();
            isSelectingRange = false;
            var pointer = timelinePointer;
            var control = timelineControl;
            timelineSeek = null;
            timelinePointer = null;
            timelineControl = null;
            if (control != null && pointer?.Captured == control) pointer.Capture(null);
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
            base.OnAttachedToVisualTree(e);
            inputWindow = TopLevel.GetTopLevel(this) as Window;
            if (inputWindow != null) inputWindow.Deactivated += InputWindowDeactivated;
        }

        void InputWindowDeactivated(object? sender, EventArgs e) {
            CancelActiveInput();
            ReleaseTakeKeys();
        }
        void DetachInputWindow() {
            StopScoreTake(discard: true);
            if (inputWindow != null) inputWindow.Deactivated -= InputWindowDeactivated;
            inputWindow = null;
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            DetachInputWindow();
            CancelActiveInput();
            base.OnDetachedFromVisualTree(e);
        }

        private void PianoRollLayoutUpdated(object? sender, EventArgs e) {
            UpdatePortraitPosition();
        }

        /// <summary>
        /// 表达式面板接线（W20）：折叠态与既有的 `ShowExpressions`（L 键 / 齿轮 / 菜单）
        /// 是**同一个状态、双向同步** —— 否则会出现"面板折叠了但表达式视图还开着"两个各说各话的布尔。
        /// 持久化只写 `PanelLayout` 一对字段；拖动结束（DragCompleted）才落盘，拖动中只更新内存。
        /// </summary>
        private void SetupExpPanel() {
            // Target / IsVisible 必须绑在**本控件**上：XAML 里的 `{Binding ExpPanel.*}` 会解析到
            // DataContext（PianoRollViewModel）上，而槽在这里。
            ExpPanelSplitter.Bind(PanelSplitter.TargetProperty,
                new Avalonia.Data.Binding(nameof(PanelSlot.Width)) {
                    Source = ExpPanel,
                    Mode = Avalonia.Data.BindingMode.TwoWay,
                });
            ExpPanelSplitter.Bind(Visual.IsVisibleProperty,
                new Avalonia.Data.Binding($"!{nameof(PanelSlot.IsCollapsed)}") { Source = ExpPanel });
            ExpPanel.IsCollapsed = Preferences.Default.PanelLayout.PianoRollExpCollapsed;
            ViewModel.NotesViewModel.ShowExpressions = !ExpPanel.IsCollapsed;
            UpdateExpChevron();
            ExpRevealTab.IsVisible = ExpPanel.IsCollapsed;   // W34 ①：只在该面板折叠时出现在左下角
            ExpPanel.PropertyChanged += (_, e) => {
                if (e.PropertyName == nameof(PanelSlot.IsCollapsed)) {
                    UpdateExpChevron();
                    ExpRevealTab.IsVisible = ExpPanel.IsCollapsed;   // 展开后立刻隐藏
                }
                if (e.PropertyName != nameof(PanelSlot.IsCollapsed) || syncingExpPanel) {
                    return;
                }
                syncingExpPanel = true;
                try {
                    ViewModel.NotesViewModel.ShowExpressions = !ExpPanel.IsCollapsed;
                    PersistExpPanel();
                } finally {
                    syncingExpPanel = false;
                }
            };
            messageSubs.Add(ViewModel.NotesViewModel.WhenAnyValue(x => x.ShowExpressions)
                .Subscribe(show => {
                    if (syncingExpPanel || ExpPanel.IsCollapsed == !show) {
                        return;
                    }
                    syncingExpPanel = true;
                    try {
                        ExpPanel.IsCollapsed = !show;
                        PersistExpPanel();
                    } finally {
                        syncingExpPanel = false;
                    }
                }));
        }

        /// <summary>折叠处边缘标签的展开请求（W34 ①）：与顶部 chevron 共用同一条状态（含落盘）。</summary>
        private void OnExpRevealRequested(object? sender, EventArgs e) {
            ExpPanel.IsCollapsed = false;
        }

        private void UpdateExpChevron() {
            ExpChevronDown.IsVisible = !ExpPanel.IsCollapsed;
            ExpChevronUp.IsVisible = ExpPanel.IsCollapsed;
        }

        private void PersistExpPanel() {
            Preferences.Default.PanelLayout.PianoRollExpHeight = ExpPanel.Width;
            Preferences.Default.PanelLayout.PianoRollExpCollapsed = ExpPanel.IsCollapsed;
            Preferences.Save();
        }

        /// <summary>拖动表达式面板分隔条结束 ⇒ 落盘（拖动过程中只更新内存）。</summary>
        private void OnPanelSplitterDragCompleted(object? sender, EventArgs e) => PersistExpPanel();

        /// <summary>工具行上的折叠/展开入口（面板折叠后自身高度为 0，入口必须在面板外才点得回来）。</summary>
        private void OnExpPanelToggle(object? sender, RoutedEventArgs e) {
            ExpPanel.ToggleCollapse();
        }

        private readonly List<IDisposable> messageSubs = new List<IDisposable>();
        private bool disposed;

        /// <summary>
        /// **真正释放订阅**（W25）。此前 `PianoRoll` 一构造就 `AddSubscriber(this)` 且两处
        /// `MessageBus.Listen` 都不退订 ⇒ 卷帘被分离/重建（`DetachAndFlush` 路径）或 headless
        /// 用例反复构造时，订阅者会一直留在 DocManager 表里；当**别的**代码在后台线程加载工程时，
        /// 这些"已无主"的订阅者会被回调，撞上跨线程改绑定集合 ⇒ `Dispatcher.VerifyAccess` 崩溃。
        ///
        /// 释放面（三处，缺一不可）：
        /// 1. 控件自己（`ICmdSubscriber`）；2. 本控件发出的 `MessageBus` 订阅；
        /// 3. **可视树里各控件的 DataContext**（`ExpSelectorViewModel` ×10、`NotesViewModel`、
        ///    `CurveViewModel`… 它们各自订阅了 DocManager）+ 本控件的 `ViewModel`（`PianoRollViewModel`）。
        /// </summary>
        public void Unsubscribe() {
            if (disposed) {
                return;
            }
            disposed = true;
            HideSteps();
            voicePicker?.Hide();
            DetachInputWindow();
            CancelActiveInput();
            DocManager.Inst.RemoveSubscriber(this);
            foreach (var sub in messageSubs) {
                sub.Dispose();
            }
            messageSubs.Clear();
            this.LayoutUpdated -= PianoRollLayoutUpdated;
            lyricsDialogCommand?.Dispose();
            noteDefaultsCommand?.Dispose();
            SetInspectorHost(null);
            InspectorContent.VocalPitchRequested -= GenerateVocalPitch;
            noteBatchEditCommand?.Dispose();
            ViewModel?.Dispose();
            foreach (var control in this.GetVisualDescendants().OfType<Control>()) {
                switch (control.DataContext) {
                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                    case ICmdSubscriber subscriber:
                        DocManager.Inst.RemoveSubscriber(subscriber);
                        break;
                }
            }
        }

        public void Dispose() => Unsubscribe();

        private void UpdatePortraitPosition() {
            if (PortraitImage.DesiredSize.Width == 0 || PortraitCanvas.Bounds.Width == 0) return;
            // Position at top-right of row 3, with 100px margin from right
            Canvas.SetTop(PortraitImage, 0);
            Canvas.SetLeft(PortraitImage, PortraitCanvas.Bounds.Width - PortraitImage.DesiredSize.Width - 100);
        }

        async void GenerateVocalPitch(UVoicePart part) => await ReviewVocalPitchAsync(part, false);

        internal async Task ReviewVocalPitchAsync(UVoicePart part, bool allowAll) {
            var notes = ViewModel.NotesViewModel;
            var project = notes.Project;
            bool Here() => !disposed && notes.Part == part && project == DocManager.Inst.Project
                && project.parts.Contains(part) && (uint)part.trackNo < project.tracks.Count
                && !PlaybackManager.Inst.IsRecording && !DocManager.Inst.HasOpenUndoGroup;
            if (disposed || TopLevel.GetTopLevel(this) is not Window owner) return;
            try {
                if (MainWindow != null && !await MainWindow.PreparePitchEditAsync(this)) return;
                if (!Here() || project.tracks[part.trackNo].Singer is not OpenUtau.Core.UTVocal.UTVSinger singer
                        || !singer.Capabilities.SupportsPitchPreview) return;
                var selection = notes.Selection.ToHashSet();
                bool all = selection.Count == 0;
                if (all && (!allowAll || part.notes.Count == 0)) return;
                bool Current() => Here() && selection.SetEquals(notes.Selection);
                var edit = new OpenUtau.Core.UTVocal.FillVocalPitch(project, part, all ? part.notes : selection, points => {
                    if (disposed || notes.Part != part) return;
                    InspectorContent.ShowPitchResult(part, points);
                    if (points > 0) {
                        this.GetVisualDescendants().OfType<ExpSelector>()
                            .FirstOrDefault(item => item.DataContext is ExpSelectorViewModel { Abbr: OpenUtau.Core.Format.Ustx.PITD })
                            ?.SelectExp();
                    }
                });
                var dialog = new VocalPitchDialog(project, singer, edit, Current, all);
                await dialog.ShowDialog(owner);
            } catch (Exception error) {
                if (!disposed) await MessageBox.ShowError(owner, error);
            }
        }

        public void InitializePianoRollWindowAsync() {
            noteBatchEditCommand = ReactiveCommand.Create<BatchEdit>(async edit => {
                var NotesVm = ViewModel?.NotesViewModel;
                if (NotesVm == null || NotesVm.Part == null) {
                    return;
                }
                try {
                    if (edit is LoadRenderedPitch && ActiveVoiceTrack(NotesVm.Project, NotesVm.Part)?.Singer
                            is OpenUtau.Core.UTVocal.UTVSinger) {
                        await ReviewVocalPitchAsync(NotesVm.Part, true);
                        return;
                    }
                    if (edit.IsAsync) {
                        var mainWindow =
                            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
                            ?.MainWindow! as MainWindow;
                        var name = ThemeManager.GetString(edit.Name);
                        await MessageBox.ShowProcessing(RootWindow, $"{name} - ? / ?",
                            ThemeManager.GetString("pianoroll.menu.batch.running"),
                            (messageBox, cancellationToken) => {
                                edit.RunAsync(NotesVm.Project, NotesVm.Part,
                                    NotesVm.Selection.ToList(), DocManager.Inst,
                                    (current, total) => {
                                        messageBox.SetText($"{name}: {current} / {total}");
                                    }, cancellationToken);
                            },
                            (Task t) => {
                                var e = t.Exception;
                                if (t.IsFaulted && e != null) {
                                    if (e != null) {
                                        Log.Error(e, $"Failed to run Editing Macro");
                                        var customEx = new MessageCustomizableException("Failed to run editing macro", "<translate:errors.failed.runeditingmacro>", e);
                                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                                    }
                                    return;
                                }
                            }
                        );
                    } else {
                        edit.Run(NotesVm.Project, NotesVm.Part, NotesVm.Selection.ToList(),
                            DocManager.Inst);
                    }
                } catch (Exception e) {
                    var customEx = new MessageCustomizableException("Failed to run editing macro", "<translate:errors.failed.runeditingmacro>", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                }

            });
            ViewModel.NoteBatchEdits.AddRange(new List<BatchEdit>() {
                new LoadRenderedPitch(),
                new RefreshRealCurves(),
                new AddTailNote("-", "pianoroll.menu.notes.addtaildash"),
                new AddTailNote("R", "pianoroll.menu.notes.addtailrest"),
                new RemoveTailNote("-", "pianoroll.menu.notes.removetaildash"),
                new RemoveTailNote("R", "pianoroll.menu.notes.removetailrest"),
                new Transpose(12, "pianoroll.menu.notes.octaveup"),
                new Transpose(-12, "pianoroll.menu.notes.octavedown"),
                new AutoLegato(),
                new CommonnoteCopy(),
                new CommonnotePaste(),
                new FixOverlap(),
                new BakePitch(),
                new RandomizeTiming(),
                new RandomizePhonemeOffset()
            }.Select(edit => new MenuItemViewModel() {
                Header = ThemeManager.GetString(edit.Name),
                Command = noteBatchEditCommand,
                CommandParameter = edit,
            }));
            ViewModel.LyricBatchEdits.AddRange(new List<BatchEdit>() {
                new RomajiToHiragana(),
                new HiraganaToRomaji(),
                new JapaneseVCVtoCV(),
                new HanziToPinyin(),
                new RemoveToneSuffix(),
                new RemoveLetterSuffix(),
                new MoveSuffixToVoiceColor(),
                new RemovePhoneticHint(),
                new AddPhoneticHints(),
                new DashToPlus(),
                new DashToPlusTilda(),
                new InsertSlur(),
            }.Select(edit => new MenuItemViewModel() {
                Header = ThemeManager.GetString(edit.Name),
                Command = noteBatchEditCommand,
                CommandParameter = edit,
            }));
            ViewModel.ResetBatchEdits.AddRange(new List<BatchEdit>() {
                new ResetAll(),
                new ResetPitchBends(),
                new ResetAllExpressions(),
                new ClearVibratos(),
                new ResetVibratos(),
                new ClearTimings(),
                new ResetAliases(),
            }.Select(edit => new MenuItemViewModel() {
                Header = ThemeManager.GetString(edit.Name),
                Command = noteBatchEditCommand,
                CommandParameter = edit,
            }));
            try {
                ViewModel.ExternalBatchEdits.AddRange(
                    DocManager.Inst.ExternalBatchEditTypes
                        .Select(type => Activator.CreateInstance(type) as BatchEdit)
                        .Where(edit => edit != null)
                        .Select(edit => new MenuItemViewModel() {
                            Header = ThemeManager.GetString(edit!.Name),
                            Command = noteBatchEditCommand,
                            CommandParameter = edit,
                        })
                );
            } catch (Exception e) {
                Log.Error(e, "Failed to load external batch edits.");
            }

            DocManager.Inst.AddSubscriber(this);

            ViewModel.NoteBatchEdits.Insert(6, new MenuItemViewModel() {
                Header = ThemeManager.GetString("pianoroll.menu.notes.addbreath"),
                Command = ReactiveCommand.Create(() => {
                    AddBreathNote();
                })
            });
            ViewModel.NoteBatchEdits.Insert(9, new MenuItemViewModel() {
                Header = ThemeManager.GetString("pianoroll.menu.notes.quantize"),
                Command = ReactiveCommand.Create(() => {
                    QuantizeNotes();
                })
            });
            ViewModel.NoteBatchEdits.Add(new MenuItemViewModel() {
                Header = ThemeManager.GetString("pianoroll.menu.notes.randomizetuning"),
                Command = ReactiveCommand.Create(() => {
                    RandomizeTuning();
                })
            });
            ViewModel.NoteBatchEdits.Add(new MenuItemViewModel() {
                Header = ThemeManager.GetString("pianoroll.menu.notes.lengthencrossfade"),
                Command = ReactiveCommand.Create(() => {
                    LengthenCrossfade();
                })
            });
            ViewModel.LyricBatchEdits.Add(new MenuItemViewModel() {
                Header = ThemeManager.GetString("lyricsreplace.replace"),
                Command = ReactiveCommand.Create(() => {
                    ReplaceLyrics();
                })
            });
            lyricsDialogCommand = ReactiveCommand.Create(() => {
                EditLyrics();
            });
            noteDefaultsCommand = ReactiveCommand.Create(() => {
                EditNoteDefaults();
            });

            AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel | RoutingStrategies.Bubble);
            AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel | RoutingStrategies.Bubble);
            AddHandler(LostFocusEvent, (s, e) => ReleaseSplitKey());


            messageSubs.Add(MessageBus.Current.Listen<PianorollRefreshEvent>()
                .Subscribe(e => {
                    if (e.refreshItem == "Attachment") {
                        MainWindow?.SetPianoRollAttachment();
                        ViewModel.RaisePropertyChanged(nameof(ViewModel.PianoRollDetached));
                    }
                }));

            DocManager.Inst.AddSubscriber(this);
        }

        void OnMenuClosed(object sender, RoutedEventArgs args) {
            Focus(); // Force unfocus menu for key down events.
        }

        void OnMenuPointerLeave(object sender, PointerEventArgs args) {
            Focus(); // Force unfocus menu for key down events.
        }

        // Edit menu
        void OnMenuLockPitchPoints(object sender, RoutedEventArgs args) {
            Preferences.Default.LockUnselectedNotesPitch = !Preferences.Default.LockUnselectedNotesPitch;
            Preferences.Save();
            ViewModel.RaisePropertyChanged(nameof(ViewModel.LockPitchPoints));
        }
        void OnMenuLockVibrato(object sender, RoutedEventArgs args) {
            Preferences.Default.LockUnselectedNotesVibrato = !Preferences.Default.LockUnselectedNotesVibrato;
            Preferences.Save();
            ViewModel.RaisePropertyChanged(nameof(ViewModel.LockVibrato));
        }
        void OnMenuLockExpressions(object sender, RoutedEventArgs args) {
            Preferences.Default.LockUnselectedNotesExpressions = !Preferences.Default.LockUnselectedNotesExpressions;
            Preferences.Save();
            ViewModel.RaisePropertyChanged(nameof(ViewModel.LockExpressions));
        }

        // View menu
        void OnMenuShowPortrait(object sender, RoutedEventArgs args) {
            Preferences.Default.ShowPortrait = !Preferences.Default.ShowPortrait;
            Preferences.Save();
            ViewModel.RaisePropertyChanged(nameof(ViewModel.ShowPortrait));
            MessageBus.Current.SendMessage(new PianorollRefreshEvent("Portrait"));
        }
        void OnMenuShowIcon(object sender, RoutedEventArgs args) {
            Preferences.Default.ShowIcon = !Preferences.Default.ShowIcon;
            Preferences.Save();
            ViewModel.RaisePropertyChanged(nameof(ViewModel.ShowIcon));
            MessageBus.Current.SendMessage(new PianorollRefreshEvent("Portrait"));
        }
        void OnMenuShowGhostNotes(object sender, RoutedEventArgs args) {
            SetReference(ViewModel.NotesViewModel.Reference.Enabled ? VocalReferenceMode.Off : VocalReferenceMode.All);
        }

        void SetReference(VocalReferenceMode mode, UTrack? track = null) {
            if (mode == VocalReferenceMode.Track) {
                ViewModel.NotesViewModel.Reference.Choose(mode, track);
            } else {
                Preferences.Default.ShowGhostNotes = mode == VocalReferenceMode.All;
                Preferences.Save();
                MessageBus.Current.SendMessage(new PianorollRefreshEvent("References"));
            }
        }

        internal MenuFlyout CreateReferenceMenu() {
            var reference = ViewModel.NotesViewModel.Reference;
            var menu = new MenuFlyout();
            void Add(string title, VocalReferenceMode mode, UTrack? track = null) {
                var row = new MenuItem {
                    Header = title,
                    ToggleType = MenuItemToggleType.Radio,
                    IsChecked = reference.Mode == mode && reference.Selected == track,
                    MaxWidth = 420,
                };
                row.Click += (_, _) => SetReference(mode, track);
                menu.Items.Add(row);
            }
            Add(ThemeManager.GetString("vocal.ref.off"), VocalReferenceMode.Off);
            Add(ThemeManager.GetString("vocal.ref.all"), VocalReferenceMode.All);
            foreach (var track in reference.Candidates()) {
                Add($"{track.TrackNo + 1}   {track.TrackName}", VocalReferenceMode.Track, track);
            }
            menu.Items.Add(new Separator());
            var fit = new MenuItem {
                Header = ThemeManager.GetString("vocal.ref.fit"),
                IsEnabled = reference.HasVisibleNotes,
            };
            fit.Click += (_, _) => reference.Fit();
            menu.Items.Add(fit);
            return menu;
        }

        async void OnVocalVersionsClick(object? sender, RoutedEventArgs args) {
            args.Handled = true;
            if (MainWindow != null) await MainWindow.EditVocalVersionsAsync(this);
        }

        async void OnHarmonyClick(object? sender, RoutedEventArgs args) {
            args.Handled = true;
            if (MainWindow != null) await MainWindow.CreateHarmonyAsync(this);
        }

        void OnReferenceClicked(object? sender, RoutedEventArgs args) {
            if (ViewModel.NotesViewModel.Part != null) CreateReferenceMenu().ShowAt(ReferenceButton);
            args.Handled = true;
        }

        void OnMenuUseTrackColor(object sender, RoutedEventArgs args) {
            Preferences.Default.UseTrackColor = !Preferences.Default.UseTrackColor;
            Preferences.Save();
            ViewModel.RaisePropertyChanged(nameof(ViewModel.UseTrackColor));
            MessageBus.Current.SendMessage(new PianorollRefreshEvent("TrackColor"));
        }
        void OnMenuFullScreen(object sender, RoutedEventArgs args) {
            RootWindow.WindowState = RootWindow.WindowState == WindowState.FullScreen
                ? WindowState.Normal
                : WindowState.FullScreen;
        }
        void OnMenuDegreeStyle(object sender, RoutedEventArgs args) {
            if (sender is MenuItem menu && int.TryParse(menu.Tag?.ToString(), out int tag)) {
                Preferences.Default.DegreeStyle = tag;
                Preferences.Save();
                ViewModel.RaisePropertyChanged(nameof(ViewModel.DegreeStyle0));
                ViewModel.RaisePropertyChanged(nameof(ViewModel.DegreeStyle1));
                ViewModel.RaisePropertyChanged(nameof(ViewModel.DegreeStyle2));
                MessageBus.Current.SendMessage(new PianorollRefreshEvent("Part"));
            }
        }
        void OnMenuLockStartTime(object sender, RoutedEventArgs args) {
            if (sender is MenuItem menu && int.TryParse(menu.Tag?.ToString(), out int tag)) {
                Preferences.Default.LockStartTime = tag;
                Preferences.Save();
                ViewModel.RaisePropertyChanged(nameof(ViewModel.LockStartTime0));
                ViewModel.RaisePropertyChanged(nameof(ViewModel.LockStartTime1));
                ViewModel.RaisePropertyChanged(nameof(ViewModel.LockStartTime2));
            }
        }
        void OnMenuPlaybackAutoScroll(object sender, RoutedEventArgs args) {
            if (sender is MenuItem menu && int.TryParse(menu.Tag?.ToString(), out int tag)) {
                Preferences.Default.PlaybackAutoScroll = tag;
                Preferences.Save();
                ViewModel.RaisePropertyChanged(nameof(ViewModel.PlaybackAutoScroll0));
                ViewModel.RaisePropertyChanged(nameof(ViewModel.PlaybackAutoScroll1));
                ViewModel.RaisePropertyChanged(nameof(ViewModel.PlaybackAutoScroll2));
            }
        }

        async void OnMenuSingers(object sender, RoutedEventArgs args) {
            if (MainWindow != null) {
                await MainWindow.OpenSingersWindowAsync();
            }
            RootWindow.Activate();
            try {
                USinger? singer = null;
                UOto? oto = null;
                if (ViewModel.NotesViewModel.Part != null) {
                    singer = ViewModel.NotesViewModel.Project.tracks[ViewModel.NotesViewModel.Part.trackNo].Singer;
                    if (!ViewModel.NotesViewModel.Selection.IsEmpty && ViewModel.NotesViewModel.Part.phonemes.Count() > 0) {
                        oto = ViewModel.NotesViewModel.Part.phonemes.First(p => p.Parent == ViewModel.NotesViewModel.Selection.First()).oto;
                    }
                }
                DocManager.Inst.ExecuteCmd(new GotoOtoNotification(singer, oto));
            } catch { }
        }

        void OnMenuSearchNote(object sender, RoutedEventArgs args) {
            SearchNote();
        }

        void OnMenuDetachPianoRoll(object sender, RoutedEventArgs args) {
            Preferences.Default.DetachPianoRoll ^= true;
            Preferences.Save();
            MessageBus.Current.SendMessage(new PianorollRefreshEvent("Attachment"));
            Dispatcher.UIThread.Post(() => {
                ViewModel.RaisePropertyChanged(nameof(ViewModel.HideMenuItemVisible));
            });
        }

        void OnHidePianoRoll(object sender, RoutedEventArgs args) {
            // S5：卷帘是工作区的一个视图，「隐藏卷帘」= 回工作台视图（不再是折叠停靠行）
            if (RootWindow.DataContext is MainWindowViewModel mwvm) {
                mwvm.ViewSwitcher.SwitchToWorkspace();
            }
        }

        // Edit Tools
        private CancellationTokenSource? _longPressCts;
        private async void OnToolButtonPointerPressed(object? sender, PointerPressedEventArgs args) {
            if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

            if (sender is Control control) {
                _longPressCts = new CancellationTokenSource();
                try {
                    await Task.Delay(500, _longPressCts.Token);
                    if (_longPressCts != null && !_longPressCts.IsCancellationRequested) {
                        FlyoutBase.ShowAttachedFlyout(control);
                    }
                } catch {
                    // don't open the flyout
                }
            }
        }
        private void OnToolButtonPointerReleased(object? sender, PointerReleasedEventArgs args) {
            _longPressCts?.Cancel();
            _longPressCts?.Dispose();
            _longPressCts = null;
        }
        void PenToolListBox_PointerReleased(object? sender, PointerReleasedEventArgs args) {
            FlyoutBase.GetAttachedFlyout(penTool)?.Hide(); ;
            SetPenToolIcon();
        }
        void SetPenToolIcon() {
            penTool.Classes.Remove("penTool");
            penTool.Classes.Remove("penPlusTool");
            penTool.Classes.Add(ViewModel.EditTool.PenToolVariation == 1 ? "penPlusTool" : "penTool");
        }

        void SearchNote() {
            if (ViewModel.NotesViewModel.Part == null || ViewModel.NotesViewModel.Part.notes.Count == 0) {
                return;
            }
            SearchBar.Show(ViewModel.NotesViewModel);
        }

        void ReplaceLyrics() {
            if (ViewModel.NotesViewModel.Part == null) {
                return;
            }
            if (ViewModel.NotesViewModel.Part.notes.Count < 1) {
                _ = MessageBox.Show(
                    RootWindow,
                    ThemeManager.GetString("lyrics.nonote"),
                    ThemeManager.GetString("lyrics.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }

            var notes = ViewModel.NotesViewModel.Selection.ToArray();
            if (notes.Length == 0) {
                notes = ViewModel.NotesViewModel.Part.notes.ToArray();
            }
            var vm = new LyricsReplaceViewModel(ViewModel.NotesViewModel.Part, notes);
            var dialog = new LyricsReplaceDialog() {
                DataContext = vm,
            };
            dialog.ShowDialog(RootWindow);
        }

        void OnMenuEditLyrics(object? sender, RoutedEventArgs e) {
            EditLyrics();
        }

        void OnMenuNoteDefaults(object sender, RoutedEventArgs args) {
            EditNoteDefaults();
        }

        void EditNoteDefaults() {
            var dialog = new NoteDefaultsDialog();
            dialog.ShowDialog(RootWindow);
        }

        void AddBreathNote() {
            var notesVM = ViewModel.NotesViewModel;
            if (notesVM.Part == null) {
                return;
            }
            if (notesVM.Selection.IsEmpty) {
                _ = MessageBox.Show(
                    RootWindow,
                    ThemeManager.GetString("lyrics.selectnotes"),
                    ThemeManager.GetString("lyrics.caption"),
                    MessageBox.MessageBoxButtons.Ok);
                return;
            }
            var dialog = new TypeInDialog() {
                Title = ThemeManager.GetString("pianoroll.menu.notes.addbreath"),
                onFinish = value => {
                    if (!string.IsNullOrWhiteSpace(value)) {
                        var edit = new Core.Editing.AddBreathNote(value);
                        try {
                            edit.Run(notesVM.Project, notesVM.Part, notesVM.Selection.ToList(), DocManager.Inst);
                        } catch (Exception e) {
                            var customEx = new MessageCustomizableException("Failed to run editing macro", "<translate:errors.failed.runeditingmacro>", e);
                            DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                        }
                    }
                }
            };
            dialog.SetText("br");
            dialog.ShowDialog(RootWindow);
        }

        void QuantizeNotes() {
            var notesVM = ViewModel.NotesViewModel;
            if (notesVM.Part == null) {
                return;
            }
            var edit = new QuantizeNotes(notesVM.Project.resolution * 4 / notesVM.SnapDiv);
            edit.Run(notesVM.Project, notesVM.Part, notesVM.Selection.ToList(), DocManager.Inst);
        }

        void RandomizeTuning() {
            var notesVM = ViewModel.NotesViewModel;
            if (notesVM.Part == null) {
                return;
            }
            var dialog = new SliderDialog(ThemeManager.GetString("pianoroll.menu.notes.randomizetuning"), 20, 1, 100, 1);
            dialog.onFinish = value => {
                try {
                    var edit = new RandomizeTuning((int)value);
                    edit.Run(notesVM.Project, notesVM.Part, notesVM.Selection.ToList(), DocManager.Inst);
                } catch (Exception e) {
                    var customEx = new MessageCustomizableException("Failed to run editing macro", "<translate:errors.failed.runeditingmacro>", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                }
            };
            dialog.ShowDialog(RootWindow);
        }

        void LengthenCrossfade() {
            var notesVM = ViewModel.NotesViewModel;
            if (notesVM.Part == null) {
                return;
            }
            var dialog = new SliderDialog(ThemeManager.GetString("pianoroll.menu.notes.lengthencrossfade"), 0.5, 0, 1, 0.1);
            dialog.onFinish = value => {
                var edit = new Core.Editing.LengthenCrossfade(value);
                try {
                    edit.Run(notesVM.Project, notesVM.Part, notesVM.Selection.ToList(), DocManager.Inst);
                } catch (Exception e) {
                    var customEx = new MessageCustomizableException("Failed to run editing macro", "<translate:errors.failed.runeditingmacro>", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                }
            };
            dialog.ShowDialog(RootWindow);
        }

        private bool SplitNoteUnderPointer() {
            if (splitKeyHeld) {
                return true;
            }
            splitKeyHeld = true;
            var notesVm = ViewModel.NotesViewModel;
            if (editState != null || notesVm.Part == null
                || lastNotesCanvas == null || !lastNotesCanvas.IsPointerOver) {
                return false;
            }
            var hit = notesVm.HitTest.HitTestNote(lastNotesCanvasPoint);
            if (!hit.hitBody || hit.note == null) {
                return false;
            }
            notesVm.DeselectNotes();
            var state = new NoteSplitEditState(lastNotesCanvas, ViewModel, this, hit.note);
            if (state.BeginKeyboardSplit(lastNotesCanvasPoint)) {
                keyboardSplitState = state;
            } else {
                state.EndKeyboardSplit();
            }
            return true;
        }

        private void EndKeyboardSplit() {
            if (keyboardSplitState == null) {
                return;
            }
            keyboardSplitState.EndKeyboardSplit();
            keyboardSplitState = null;
        }

        private void ReleaseSplitKey() {
            splitKeyHeld = false;
            EndKeyboardSplit();
        }

        private void OnPianoRollFocus(object sender, FocusChangedEventArgs e) {
            var input = e.Source as InputElement;
            if (input is TextBox or ComboBox or ComboBoxItem) {
                input.Focus();
            }
        }

        private void LyricBoxLostFocus(object sender, RoutedEventArgs e) {
            if (sender is InputElement { IsKeyboardFocusWithin: false }) {
                this.Focus();
            }
        }

        public void OnExpButtonClick(object sender, RoutedEventArgs args) {
            var notesVM = ViewModel.NotesViewModel;
            if (notesVM.Part == null) {
                return;
            }
            var dialog = new ExpressionsDialog() {
                DataContext = new ExpressionsViewModel(notesVM.Project.tracks[notesVM.Part.trackNo]),
            };
            dialog.ShowDialog(RootWindow);
        }

        public void KeyboardPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            LyricBox?.EndEdit();
            VScrollPointerWheelChanged(VScrollBar, args);
        }

        public void KeyboardPointerPressed(object sender, PointerPressedEventArgs args) {
            LyricBox?.EndEdit();
            if (keyboardPlayState != null) {
                return;
            }
            var element = (TrackBackground)sender;
            keyboardPlayState = new KeyboardPlayState(element, ViewModel, IsTaking ? PressTakeKey : null);
            keyboardPlayState.Begin(args.Pointer, args.GetPosition(element));
        }

        public void KeyboardPointerMoved(object sender, PointerEventArgs args) {
            if (keyboardPlayState != null) {
                var element = (TrackBackground)sender;
                keyboardPlayState.Update(args.Pointer, args.GetPosition(element));
            }
        }

        public void KeyboardPointerReleased(object sender, PointerReleasedEventArgs args) {
            FinishKeyboardPlay();
        }

        public void HScrollPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            // 平滑滚动（上游 1c43dc2b）：整步进滚轮滑过去，精密触控板的小数 delta 立即生效
            hScroll.By(-HScrollBar.SmallChange * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
            LyricBox?.EndEdit();
        }

        public void VScrollPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            vScroll.By(-VScrollBar.SmallChange * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
            LyricBox?.EndEdit();
        }

        public void TimelinePointerWheelChanged(object sender, PointerWheelEventArgs args) {
            var control = (Control)sender;
            var position = args.GetCurrentPoint((Visual)sender).Position;
            var size = control.Bounds.Size;
            position = position.WithX(position.X / size.Width).WithY(position.Y / size.Height);
            xZoom.By(position, 0.1 * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
            LyricBox?.EndEdit();
        }

        public void ViewScalerPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            yZoom.By(new Point(0, 0.5), 0.1 * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
            LyricBox?.EndEdit();
        }

        public void TimelinePointerPressed(object sender, PointerPressedEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            timelinePointer = args.Pointer;
            timelineControl = control;
            if (point.Properties.IsLeftButtonPressed) {
                args.Pointer.Capture(control);
                ViewModel.NotesViewModel.PointToLineTick(point.Position, out int left, out int right);
                int tick = left + ViewModel.NotesViewModel.Part?.position ?? 0;
                timelineSeek = PlaybackManager.Inst.BeginTimelineSeek(tick);
            } else if (point.Properties.IsRightButtonPressed) {
                args.Pointer.Capture(control);
                isSelectingRange = true;
                rangeSelectStartPoint = point.Position;
                LyricBox?.EndEdit();
                return;
            }
            LyricBox?.EndEdit();
        }

        public void TimelinePointerMoved(object sender, PointerEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (point.Properties.IsLeftButtonPressed) {
                ViewModel.NotesViewModel.PointToLineTick(point.Position, out int left, out int right);
                int tick = left + ViewModel.NotesViewModel.Part?.position ?? 0;
                timelineSeek?.Move(tick);
            } else if (point.Properties.IsRightButtonPressed && isSelectingRange) {
                double dx = Math.Abs(point.Position.X - rangeSelectStartPoint.X);
                if (dx >= RangeSelectThreshold) {
                    UpdateRangeSelection(point.Position);
                }
            }
        }

        public void TimelinePointerReleased(object sender, PointerReleasedEventArgs args) {
            if (args.InitialPressMouseButton == MouseButton.Left) {
                timelineSeek?.Finish();
                timelineSeek = null;
            }
            if (isSelectingRange && args.InitialPressMouseButton == MouseButton.Right) {
                isSelectingRange = false;
                var control = (Control)sender;
                var point = args.GetCurrentPoint(control);
                double dx = Math.Abs(point.Position.X - rangeSelectStartPoint.X);
                if (dx < RangeSelectThreshold) {
                    DocManager.Inst.ExecuteCmd(new SetRangeSelectionNotification(0, 0));
                }
                args.Pointer.Capture(null);
                return;
            }
            args.Pointer.Capture(null);
        }

        public void TimelineDoubleTapped(object sender, TappedEventArgs args) {
            DocManager.Inst.ExecuteCmd(new SetRangeSelectionNotification(0, 0));
        }

        private void UpdateRangeSelection(Point currentPoint) {
            var notesVm = ViewModel.NotesViewModel;
            int partPos = notesVm.Part?.position ?? 0;
            notesVm.PointToLineTick(rangeSelectStartPoint, out int startLeft, out int startRight);
            notesVm.PointToLineTick(currentPoint, out int endLeft, out int endRight);
            int left = Math.Min(startLeft, endLeft);
            int right = Math.Max(startRight, endRight);
            DocManager.Inst.ExecuteCmd(new SetRangeSelectionNotification(left + partPos, right + partPos));
        }

        public void NotesCanvasPointerPressed(object sender, PointerPressedEventArgs args) {
            if (IsTaking) { args.Handled = true; return; }
            if (keyboardSplitState != null) {
                args.Handled = true;
                return;
            }
            LyricBox?.EndEdit();
            if (ViewModel.NotesViewModel.Part == null) {
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (editState != null) {
                // Finalize pitch curve in adjusting phase before starting a new edit
                if (editState is PitchCurveState pcs2 && pcs2.IsInAdjustingPhase) {
                    shouldOpenNotesContextMenu = false;
                    editState = null;
                    if (point.Properties.IsLeftButtonPressed) {
                        pcs2.Apply();
                        pcs2.End(pointer: args.Pointer, point: point.Position);
                    } else {
                        // Right-click during adjusting: cancel the edit
                        pcs2.Cancel(args.Pointer);
                    }
                    args.Handled = true;
                    return; // Confirmation must not immediately start another curve gesture.
                } else {
                    return;
                }
            }
            // Gestures with modifiers work on the open part, as selecting more of its notes.
            bool pitchPointTool = ViewModel.EditTool.CurrentTool == EditTools.PitchPointTool;
            if ((point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed) && args.KeyModifiers == KeyModifiers.None
                && ViewModel.NotesViewModel.HitTest.HitTestOtherPartNote(point.Position, pitchPointTool) is UVoicePart otherPart) {
                // The click goes on as on the open part's notes, now in the other part.
                if (!CanFollowPart(otherPart)) { args.Handled = true; return; }
                OpenOtherPart(otherPart);
            }
            if (point.Properties.IsLeftButtonPressed) {
                NotesCanvasLeftPointerPressed(control, point, args);
            } else if (point.Properties.IsRightButtonPressed) {
                NotesCanvasRightPointerPressed(control, point, args);
            } else if (point.Properties.IsMiddleButtonPressed) {
                editState = new NotePanningState(control, ViewModel, this);
                Cursor = ViewConstants.cursorHand;
            }
            if (editState != null) {
                editState.Begin(point.Pointer, point.Position);
                if (editState == null) return;
                editState.Update(point.Pointer, point.Position);
                if (editState == null) return;
            }
        }

        private void NotesCanvasLeftPointerPressed(Control control, PointerPoint point, PointerPressedEventArgs args) {
            EditTools tool = ViewModel.EditTool.CurrentTool;
            if (ViewModel.EditTool.IsPitchTool) {
                ViewModel.NotesViewModel.DeselectNotes();
                if (args.KeyModifiers != cmdKey) {
                    bool overwrite = ViewModel.EditTool.OverwritePitch;
                    if (tool == EditTools.DrawPitchTool) {
                        editState = new DrawPitchState(control, ViewModel, this, overwrite);
                    } else if (tool == EditTools.PitchLineTool) {
                        editState = new PitchCurveState(control, ViewModel, this, PitchPreviewLine, PitchCurveState.CurveMode.Line, overwrite);
                    } else if (tool == EditTools.PitchSCurveTool) {
                        editState = new PitchCurveState(control, ViewModel, this, PitchPreviewLine, PitchCurveState.CurveMode.SCurve, overwrite);
                    } else if (tool == EditTools.PitchSineWaveTool) {
                        editState = new PitchCurveState(control, ViewModel, this, PitchPreviewLine, PitchCurveState.CurveMode.Sine, overwrite);
                    } else if (tool == EditTools.PitchSmoothenTool) {
                        editState = new SmoothenPitchState(control, ViewModel, this, overwrite);
                    }
                    return;
                }
            }
            if (tool == EditTools.EraserTool && args.KeyModifiers != cmdKey) {
                ViewModel.NotesViewModel.DeselectNotes();
                editState = new NoteEraseEditState(control, ViewModel, this, MouseButton.Left);
                Cursor = ViewConstants.cursorNo;
                return;
            }

            var pitchPointTool = tool == EditTools.PitchPointTool && args.KeyModifiers != cmdKey;
            var pitHitInfo = ViewModel.NotesViewModel.HitTest.HitTestPitchPoint(point.Position, pitchPointTool);
            if (pitHitInfo.Note != null) {
                editState = new PitchPointEditState(control, ViewModel, this,
                    pitHitInfo.Note, pitHitInfo.Index, pitHitInfo.OnPoint, pitHitInfo.X, pitHitInfo.Y);
                return;
            }
            if (pitchPointTool) return;

            var vbrHitInfo = ViewModel.NotesViewModel.HitTest.HitTestVibrato(point.Position);
            if (vbrHitInfo.hit) {
                if (vbrHitInfo.hitToggle) {
                    ViewModel.NotesViewModel.ToggleVibrato(vbrHitInfo.note);
                    return;
                }
                if (vbrHitInfo.hitStart) {
                    editState = new VibratoChangeStartState(control, ViewModel, this, vbrHitInfo.note);
                    return;
                }
                if (vbrHitInfo.hitIn) {
                    editState = new VibratoChangeInState(control, ViewModel, this, vbrHitInfo.note);
                    return;
                }
                if (vbrHitInfo.hitOut) {
                    editState = new VibratoChangeOutState(control, ViewModel, this, vbrHitInfo.note);
                    return;
                }
                if (vbrHitInfo.hitDepth) {
                    editState = new VibratoChangeDepthState(control, ViewModel, this, vbrHitInfo.note);
                    return;
                }
                if (vbrHitInfo.hitPeriod) {
                    editState = new VibratoChangePeriodState(control, ViewModel, this, vbrHitInfo.note);
                    return;
                }
                if (vbrHitInfo.hitShift) {
                    editState = new VibratoChangeShiftState(
                        control, ViewModel, this, vbrHitInfo.note, vbrHitInfo.point, vbrHitInfo.initialShift);
                    return;
                }
                return;
            }
            var noteHitInfo = ViewModel.NotesViewModel.HitTest.HitTestNote(point.Position);
            if (noteHitInfo.hitBody) {
                var selectedNotes = ViewModel.NotesViewModel.Selection.ToList();
                if (noteHitInfo.hitFadeIn is { } attack && args.KeyModifiers == KeyModifiers.None &&
                        tool is EditTools.CursorTool or EditTools.PenTool or EditTools.PenPlusTool &&
                        control is NotesCanvas canvas) {
                    editState = new NoteFadeEditState(canvas, ViewModel, this, noteHitInfo.note, attack);
                    Cursor = ViewConstants.cursorSizeWE;
                } else if (noteHitInfo.hitResizeArea) {
                    editState = new NoteResizeEditState(
                        control, ViewModel, this, noteHitInfo.note,
                        fromStart: noteHitInfo.hitResizeAreaFromStart);
                    Cursor = ViewConstants.cursorSizeWE;
                } else if (args.KeyModifiers == cmdKey) {
                    // Ctrl+左键：即使当前只选中一个音符也要能切换选中态
                    // （上游 `4941bf21` 修掉了早先的 `selectedNotes.Count > 1` 限制）
                    ViewModel.NotesViewModel.ToggleSelectNote(noteHitInfo.note);
                } else if (args.KeyModifiers == KeyModifiers.Shift && selectedNotes.Count > 0) {
                    ViewModel.NotesViewModel.SelectNotesUntil(noteHitInfo.note);
                } else if (tool == EditTools.KnifeTool && args.KeyModifiers != cmdKey) {
                    ViewModel.NotesViewModel.DeselectNotes();
                    editState = new NoteSplitEditState(
                            control, ViewModel, this, noteHitInfo.note);
                } else if (args.KeyModifiers == KeyModifiers.Alt) {
                    editState = new NoteMoveEditState(control, ViewModel, this, noteHitInfo.note, true);
                    Cursor = ViewConstants.cursorSizeAll;
                } else {
                    editState = new NoteMoveEditState(control, ViewModel, this, noteHitInfo.note);
                    Cursor = ViewConstants.cursorSizeAll;
                }
                return;
            }
            if (tool == EditTools.CursorTool || args.KeyModifiers == cmdKey) {
                if (args.KeyModifiers == KeyModifiers.None) {
                    // New selection.
                    ViewModel.NotesViewModel.DeselectNotes();
                    editState = new NoteSelectionEditState(control, ViewModel, this, SelectionBox);
                    Cursor = ViewConstants.cursorCross;
                    return;
                }
                if (args.KeyModifiers == cmdKey) {
                    // Additional selection.
                    editState = new NoteSelectionEditState(control, ViewModel, this, SelectionBox);
                    Cursor = ViewConstants.cursorCross;
                    return;
                }
                ViewModel.NotesViewModel.DeselectNotes();
            } else if (ViewModel.EditTool.IsMatch([EditTools.PenTool, EditTools.PenPlusTool])) {
                ViewModel.NotesViewModel.DeselectNotes();
                editState = new NoteDrawEditState(control, ViewModel, this, ViewModel.NotesViewModel.PlayTone);
            }
        }

        private void NotesCanvasRightPointerPressed(Control control, PointerPoint point, PointerPressedEventArgs args) {
            if (ViewModel.NotesContextMenuItems.Count > 0) {
                ViewModel.NotesContextMenuItems.Clear();
            }
            var selectedNotes = ViewModel.NotesViewModel.Selection.ToList();
            if (ViewModel.EditTool.IsPitchTool) {
                editState = new ResetPitchState(control, ViewModel, this);
                return;
            }
            if (ViewModel.NotesViewModel.ShowPitch) {
                var pitHitInfo = ViewModel.NotesViewModel.HitTest.HitTestPitchPoint(point.Position, false);
                if (pitHitInfo.Note != null) {
                    var shapes = new List<MenuItemViewModel>();
                    var currentShape = pitHitInfo.Note.pitch.data[pitHitInfo.Index].shape;
                    shapes.Add(new MenuItemViewModel(currentShape == PitchPointShape.io) {
                        Header = ThemeManager.GetString("context.pitch.easeinout"),
                        Command = ViewModel.PitEaseInOutCommand,
                        CommandParameter = pitHitInfo,
                    });
                    shapes.Add(new MenuItemViewModel(currentShape == PitchPointShape.l) {
                        Header = ThemeManager.GetString("context.pitch.linear"),
                        Command = ViewModel.PitLinearCommand,
                        CommandParameter = pitHitInfo,
                    });
                    shapes.Add(new MenuItemViewModel(currentShape == PitchPointShape.i) {
                        Header = ThemeManager.GetString("context.pitch.easein"),
                        Command = ViewModel.PitEaseInCommand,
                        CommandParameter = pitHitInfo,
                    });
                    shapes.Add(new MenuItemViewModel(currentShape == PitchPointShape.o) {
                        Header = ThemeManager.GetString("context.pitch.easeout"),
                        Command = ViewModel.PitEaseOutCommand,
                        CommandParameter = pitHitInfo,
                    });
                    shapes.Add(new MenuItemViewModel(currentShape == PitchPointShape.sp) {
                        Header = ThemeManager.GetString("context.pitch.smooth"),
                        Command = ViewModel.PitSplineCommand,
                        CommandParameter = pitHitInfo,
                    });
                    ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                        Header = ThemeManager.GetString("context.pitch.shape"),
                        Items = shapes,
                    });
                    if (pitHitInfo.OnPoint && pitHitInfo.Index == 0) {
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel(pitHitInfo.Note.pitch.snapFirst) {
                            Header = ThemeManager.GetString("context.pitch.pointsnapprev"),
                            Command = ViewModel.PitSnapCommand,
                            CommandParameter = pitHitInfo,
                        });
                    }
                    if (pitHitInfo.OnPoint && pitHitInfo.Index != 0 &&
                        pitHitInfo.Index != pitHitInfo.Note.pitch.data.Count - 1) {
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("context.pitch.pointdel"),
                            Command = ViewModel.PitDelCommand,
                            CommandParameter = pitHitInfo,
                        });
                    }
                    if (!pitHitInfo.OnPoint) {
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("context.pitch.pointadd"),
                            Command = ViewModel.PitAddCommand,
                            CommandParameter = pitHitInfo,
                        });
                    }
                    shouldOpenNotesContextMenu = true;
                    return;
                }
            }
            if (ViewModel.EditTool.IsMatch([EditTools.CursorTool, EditTools.PenTool, EditTools.KnifeTool, EditTools.PitchPointTool]) || args.KeyModifiers == cmdKey) {
                var hitInfo = ViewModel.NotesViewModel.HitTest.HitTestNote(point.Position);
                var vibHitInfo = ViewModel.NotesViewModel.HitTest.HitTestVibrato(point.Position);
                if ((hitInfo.hitBody && hitInfo.note != null) || vibHitInfo.hit) {
                    if (hitInfo.note != null && !selectedNotes.Contains(hitInfo.note)) {
                        ViewModel.NotesViewModel.DeselectNotes();
                        ViewModel.NotesViewModel.SelectNote(hitInfo.note, false);
                    }
                    if (ViewModel.NotesViewModel.Selection.Count > 0) {
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("context.note.copy"),
                            Command = ViewModel.NoteCopyCommand,
                            CommandParameter = hitInfo,
                            InputGesture = new KeyGesture(Key.C, KeyModifiers.Control),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("context.note.delete"),
                            Command = ViewModel.NoteDeleteCommand,
                            CommandParameter = hitInfo,
                            InputGesture = new KeyGesture(Key.Delete),
                        });
                        if (MoveNotesMenu() is { } destinations) ViewModel.NotesContextMenuItems.Add(destinations);
                        if (!ViewModel.NotesViewModel.ShowVocalTools) {
                            shouldOpenNotesContextMenu = true;
                            return;
                        }
                        if (ViewModel.NotesViewModel.Selection.Count > 1) {
                            ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                                Header = ThemeManager.GetString("context.note.merge"),
                                Command = ReactiveCommand.Create(() => ViewModel.NotesViewModel.MergeSelectedNotes()),
                                InputGesture = new KeyGesture(Key.U, KeyModifiers.Control),
                            });
                        }
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("context.note.pasteparameters"),
                            Command = ReactiveCommand.Create(() => ViewModel.NotesViewModel.PasteSelectedParams(RootWindow)),
                            InputGesture = new KeyGesture(Key.V, KeyModifiers.Alt),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.notes"),
                            Items = ViewModel.NoteBatchEdits.ToArray(),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.lyrics"),
                            Items = ViewModel.LyricBatchEdits.ToArray(),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.reset"),
                            Items = ViewModel.ResetBatchEdits.ToArray(),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.part.legacypluginexp"),
                            Items = ViewModel.LegacyPlugins.ToArray(),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.external"),
                            Items = ViewModel.ExternalBatchEdits.ToArray(),
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.lyrics.edit"),
                            Command = lyricsDialogCommand,
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("pianoroll.menu.notedefaults"),
                            Command = noteDefaultsCommand,
                        });
                        ViewModel.NotesContextMenuItems.Add(new MenuItemViewModel() {
                            Header = ThemeManager.GetString("context.note.clearcache"),
                            Command = ViewModel.ClearPhraseCacheCommand,
                        });
                        shouldOpenNotesContextMenu = true;
                        return;
                    }
                } else {
                    ViewModel.NotesViewModel.DeselectNotes();
                }
            } else if (ViewModel.EditTool.IsMatch([EditTools.EraserTool, EditTools.PenPlusTool])) {
                ViewModel.NotesViewModel.DeselectNotes();
                editState = new NoteEraseEditState(control, ViewModel, this, MouseButton.Right);
                Cursor = ViewConstants.cursorNo;
            }
        }

        internal MenuItemViewModel? MoveNotesMenu() {
            var roll = ViewModel.NotesViewModel;
            if (IsTaking || HasLyricChanges || roll.Part is not { } part ||
                    NoteTrackTransfer.Capture(roll) is not { } move) return null;
            var project = roll.Project;
            var revision = DocManager.Inst.Revision;
            var list = new List<MenuItemViewModel>();
            foreach (var track in project.tracks) {
                if (!NoteTrackTransfer.Accepts(project, part, track)) continue;
                string? sound = track.IsInstrument ? track.Sound?.Name : track.Singer?.Name;
                string extra = !string.IsNullOrWhiteSpace(sound) && sound != track.TrackName ? $"  ·  {sound}" : "";
                list.Add(new MenuItemViewModel {
                    Header = $"{track.TrackNo + 1:00}   {track.TrackName}{extra}",
                    Command = ReactiveCommand.Create(() => {
                        if (!disposed && !IsTaking && !HasLyricChanges && roll.Part == part &&
                                project == roll.Project && revision == DocManager.Inst.Revision) move.Move(track);
                    })
                });
            }
            return list.Count == 0 ? null : new MenuItemViewModel {
                Header = ThemeManager.GetString("context.note.movetrack"), Items = list
            };
        }

        public void NotesCanvasPointerMoved(object sender, PointerEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            lastNotesCanvas = control;
            lastNotesCanvasPoint = point.Position;
            args.Handled = true;
            if (ValueTipCanvas != null) {
                valueTipPointerPosition = args.GetCurrentPoint(ValueTipCanvas!).Position;
            }
            if (keyboardSplitState != null) {
                keyboardSplitState.MoveKeyboardSplit(point.Position);
                return;
            }
            if (editState != null) {
                editState.altShiftHeld = args.KeyModifiers == (KeyModifiers.Alt | KeyModifiers.Shift);
                editState.shiftHeld = args.KeyModifiers == KeyModifiers.Shift;
                editState.ctrlHeld = args.KeyModifiers == cmdKey;
                editState.altHeld = args.KeyModifiers == KeyModifiers.Alt;
                editState.Update(point.Pointer, point.Position);
                if (editState == null) return;
                return;
            }
            if (ViewModel?.NotesViewModel?.HitTest == null) {
                return;
            }
            // For note hover glow
            var noteHitInfo = ViewModel.NotesViewModel.HitTest.HitTestNote(point.Position);
            if (noteHitInfo.hitBody && (ViewModel.EditTool.IsMatch([EditTools.CursorTool, EditTools.PenTool, EditTools.PenPlusTool, EditTools.EraserTool, EditTools.KnifeTool]) || args.KeyModifiers == cmdKey)) {
                ViewModel.NotesViewModel.SelectableNote = noteHitInfo.note;
            } else {
                ViewModel.NotesViewModel.SelectableNote = null;
            }
            // Mouse cursor changes
            if (ViewModel.EditTool.IsMatch([EditTools.DrawPitchTool, EditTools.PitchLineTool, EditTools.PitchSCurveTool, EditTools.PitchSineWaveTool, EditTools.PitchSmoothenTool, EditTools.EraserTool]) && args.KeyModifiers != cmdKey) {
                Cursor = null;
                return;
            }
            var pitchPointTool = ViewModel.EditTool.CurrentTool == EditTools.PitchPointTool && args.KeyModifiers != cmdKey;
            var pitHitInfo = ViewModel.NotesViewModel.HitTest.HitTestPitchPoint(point.Position, pitchPointTool);
            if (pitHitInfo.Note != null) {
                Cursor = ViewConstants.cursorHand;
                return;
            } else if (pitchPointTool) {
                Cursor = null;
                return;
            }
            var vbrHitInfo = ViewModel.NotesViewModel.HitTest.HitTestVibrato(point.Position);
            if (vbrHitInfo.hit) {
                if (vbrHitInfo.hitDepth) {
                    Cursor = ViewConstants.cursorSizeNS;
                } else if (vbrHitInfo.hitPeriod) {
                    Cursor = ViewConstants.cursorSizeWE;
                } else {
                    Cursor = ViewConstants.cursorHand;
                }
                return;
            }
            if (noteHitInfo.hitFadeIn.HasValue && args.KeyModifiers == KeyModifiers.None &&
                    ViewModel.EditTool.CurrentTool is EditTools.CursorTool or EditTools.PenTool or EditTools.PenPlusTool) {
                Cursor = ViewConstants.cursorHand;
                return;
            }
            if (noteHitInfo.hitResizeArea) {
                Cursor = ViewConstants.cursorSizeWE;
                return;
            }
            if (!noteHitInfo.hitBody && (ViewModel.EditTool.CurrentTool == EditTools.CursorTool || args.KeyModifiers == cmdKey)) {
                Cursor = ViewConstants.cursorCross;
                return;
            }
            Cursor = null;
        }

        public void NotesCanvasPointerReleased(object sender, PointerReleasedEventArgs args) {
            if (editState == null) {
                return;
            }
            if (editState.MouseButton != args.InitialPressMouseButton) {
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            editState.shiftHeld = args.KeyModifiers == KeyModifiers.Shift;
            editState.ctrlHeld = args.KeyModifiers == cmdKey;
            editState.altHeld = args.KeyModifiers == KeyModifiers.Alt;
            editState.Update(point.Pointer, point.Position);
                if (editState == null) return;

            // Two-phase handling for S-curve and Sine wave tools:
            // On first mouse up, transition to adjusting phase instead of ending.
            if (editState is PitchCurveState pcs) {
                if (pcs.Mode == PitchCurveState.CurveMode.Line) {
                    // Line tool: apply immediately on mouse up
                    pcs.Apply();
                    EndNoteEdit(args.Pointer, point.Position);
                } else {
                    // Mouse-up releases native capture. Keep the pending preview until confirmed/cancelled.
                    if (!pcs.TransitionToAdjusting(point.Position)) {
                        // TransitionToAdjusting returned false (click without drag) — already cancelled
                        editState = null;
                        return;
                    }
                    return;
                }
            } else {
                EndNoteEdit(point.Pointer, point.Position);
            }
            editState = null;
            Cursor = null;
        }

        public void NotesCanvasDoubleTapped(object sender, TappedEventArgs args) {
            // Consecutive pitch strokes/confirmation clicks must not become a lyric double-click.
            if (ViewModel.EditTool.IsPitchTool) { args.Handled = true; return; }
            if (!(sender is Control control)) {
                return;
            }
            var point = args.GetPosition(control);
            if (editState != null) {
                EndNoteEdit(args.Pointer, point);
                Cursor = null;
            }
            var noteHitInfo = ViewModel.NotesViewModel.HitTest.HitTestNote(point);
            // 只有**没有**键盘修饰键的双击才弹歌词框：Ctrl/Shift/Alt 双击是选择或移动手势，
            // 不该顺带开输入框（上游 `4941bf21`）。
            if (noteHitInfo.hitBody && ViewModel?.NotesViewModel?.Part != null &&
                args.KeyModifiers == KeyModifiers.None) {
                var note = noteHitInfo.note;
                if (!ViewModel.NotesViewModel.ShowVocalTools) {
                    var notes = ViewModel.NotesViewModel;
                    notes.SelectNote(note);
                    if (CompactLocal(Bounds.Width)) {
                        compactInspector = true;
                        UpdateInspector(Bounds.Width);
                    } else notes.ShowNoteParams = true;
                    args.Handled = true;
                    return;
                }
                LyricBox?.Show(ViewModel.NotesViewModel.Part, new LyricBoxNote(note), note.lyric);
            }
        }

        public void NotesCanvasPointerWheelChanged(object sender, PointerWheelEventArgs args) {
            LyricBox?.EndEdit();
            var control = (Control)sender;
            var position = args.GetCurrentPoint(control).Position;
            var size = control.Bounds.Size;
            var delta = args.Delta;
            if (args.KeyModifiers == KeyModifiers.None || args.KeyModifiers == KeyModifiers.Shift) {
                if (args.KeyModifiers == KeyModifiers.Shift) {
                    delta = new Vector(delta.Y, delta.X);
                }
                if (delta.X != 0) {
                    hScroll.By(-HScrollBar.SmallChange * delta.X, SmoothViewport.IsWheelStep(delta.X));
                }
                if (delta.Y != 0) {
                    vScroll.By(-VScrollBar.SmallChange * delta.Y, SmoothViewport.IsWheelStep(delta.Y));
                }
            } else if (args.KeyModifiers == KeyModifiers.Alt) {
                position = position.WithX(position.X / size.Width).WithY(position.Y / size.Height);
                yZoom.By(position, 0.1 * args.Delta.Y, SmoothViewport.IsWheelStep(args.Delta.Y));
            } else if (args.KeyModifiers == cmdKey) {
                TimelinePointerWheelChanged(TimelineCanvas, args);
            }
            if (editState != null) {
                var point = args.GetCurrentPoint(editState.control);
                editState.Update(point.Pointer, point.Position);
                if (editState == null) return;
            }
        }

        public void NotesContextMenuOpening(object sender, CancelEventArgs args) {
            if (shouldOpenNotesContextMenu) {
                shouldOpenNotesContextMenu = false;
            } else {
                args.Cancel = true;
            }
        }

        public void ExpCanvasPointerPressed(object sender, PointerPressedEventArgs args) {
            LyricBox?.EndEdit();
            var notesVm = ViewModel.NotesViewModel;
            if (notesVm.Part == null) {
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (editState != null) {
                return;
            }
            var track = notesVm.Project.tracks[notesVm.Part.trackNo];
            if (!track.TryGetExpDescriptor(notesVm.Project, notesVm.PrimaryKey, out var descriptor)) {
                return;
            }
            if (point.Properties.IsLeftButtonPressed) {
                if (descriptor.type == UExpressionType.Curve) {
                    switch (ViewModel.CurveViewModel.CurveTool) {
                        case CurveTools.CurveSelectTool:
                            editState = new CurveSelectionState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurvePenTool:
                            ViewModel.CurveViewModel.ClearSelect();
                            editState = new ExpSetValueState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurveLineTool:
                            ViewModel.CurveViewModel.ClearSelect();
                            editState = new ExpSetValueState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurveEraserTool:
                            ViewModel.CurveViewModel.ClearSelect();
                            editState = new ExpResetValueState(control, ViewModel, this, descriptor, MouseButton.Left);
                            break;
                        case CurveTools.CurveVerticalStretchTool:
                            editState = new CurveVerticalStretchState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurveHorizontalStretchTool:
                            editState = new CurveHorizontalStretchState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurveVerticalShiftTool:
                            editState = new CurveVerticalShiftState(control, ViewModel, this, descriptor);
                            break;
                        case CurveTools.CurveHorizontalShiftTool:
                            editState = new CurveHorizontalShiftState(control, ViewModel, this, descriptor);
                            break;
                        default:
                            ViewModel.CurveViewModel.ClearSelect();
                            break;
                    }
                } else {
                    editState = new ExpSetValueState(control, ViewModel, this, descriptor);
                }
                Cursor = null;
            } else if (point.Properties.IsRightButtonPressed) {
                if (descriptor.type == UExpressionType.Curve && ViewModel.CurveViewModel.CurveTool == CurveTools.CurveSelectTool) {
                    ViewModel.CurveViewModel.ClearSelect();
                } else {
                    ViewModel.CurveViewModel.ClearSelect();
                    editState = new ExpResetValueState(control, ViewModel, this, descriptor);
                }
                Cursor = ViewConstants.cursorNo;
            }
            if (editState != null) {
                editState.ctrlShiftHeld = args.KeyModifiers == (cmdKey | KeyModifiers.Shift);
                editState.shiftHeld = args.KeyModifiers == KeyModifiers.Shift;
                editState.Begin(point.Pointer, point.Position);
                if (editState == null) return;
                editState.Update(point.Pointer, point.Position);
                if (editState == null) return;
            }
        }

        public void ExpCanvasPointerMoved(object sender, PointerEventArgs args) {
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            args.Handled = true;
            if (ValueTipCanvas != null) {
                valueTipPointerPosition = args.GetCurrentPoint(ValueTipCanvas!).Position;
            }
            if (editState != null) {
                // Allow straight lines to be drawn by holding down the Shift key, like in illustration software
                editState.ctrlShiftHeld = args.KeyModifiers != KeyModifiers.Shift && ViewModel.CurveViewModel.CurveTool == CurveTools.CurveLineTool;
                editState.shiftHeld = args.KeyModifiers == KeyModifiers.Shift && (ViewModel.CurveViewModel.CurveTool == CurveTools.CurveLineTool || ViewModel.CurveViewModel.CurveTool == CurveTools.CurvePenTool);
                editState.Update(point.Pointer, point.Position);
                if (editState == null) return;
            } else {
                Cursor = null;
            }
        }

        public void ExpCanvasPointerReleased(object sender, PointerReleasedEventArgs args) {
            if (editState == null) {
                return;
            }
            if (editState.MouseButton != args.InitialPressMouseButton) {
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            editState.ctrlShiftHeld = args.KeyModifiers == (cmdKey | KeyModifiers.Shift);
            editState.shiftHeld = args.KeyModifiers == KeyModifiers.Shift;
            editState.Update(point.Pointer, point.Position);
                if (editState == null) return;
            EndNoteEdit(point.Pointer, point.Position);
            Cursor = null;
        }

        public void PhonemeCanvasDoubleTapped(object sender, TappedEventArgs args) {
            if (ViewModel?.NotesViewModel?.Part == null) {
                return;
            }
            if (sender is not Control control) {
                return;
            }
            var point = args.GetPosition(control);
            if (editState != null) {
                EndNoteEdit(args.Pointer, point);
                Cursor = null;
            }
            var hitInfoAlias = ViewModel.NotesViewModel.HitTest.HitTestAlias(point);
            var phoneme = hitInfoAlias.phoneme;
            Log.Debug($"PhonemeCanvasDoubleTapped, hit = {hitInfoAlias.hit}, point = {{{hitInfoAlias.point}}}, phoneme = {phoneme?.phoneme}");
            if (hitInfoAlias.hit) {
                LyricBox?.Show(ViewModel.NotesViewModel.Part, new LyricBoxPhoneme(phoneme!), phoneme!.phoneme);
                return;
            }
        }

        /// <summary>
        /// Opens another part of the open part's track, keeping the view where it is, so a click on
        /// that part's notes or phonemes in the piano roll goes on to edit them.
        /// </summary>
        void OpenOtherPart(UVoicePart part) {
            var notesVm = ViewModel.NotesViewModel;
            double viewStart = notesVm.Part!.position + notesVm.TickOffset;
            DocManager.Inst.ExecuteCmd(new LoadPartNotification(part, notesVm.Project, (int)viewStart));
            notesVm.TickOffset = notesVm.ClampTickOffset(viewStart - part.position);
            AttachExpressions();
        }

        public async void PhonemeCanvasPointerPressed(object sender, PointerPressedEventArgs args) {
            LyricBox?.EndEdit();
            if (ViewModel?.NotesViewModel?.Part == null) {
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (editState != null) {
                return;
            }
            if ((point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed) && args.KeyModifiers == KeyModifiers.None
                && ViewModel.NotesViewModel.HitTest.HitTestOtherPartPhoneme(point.Position) is UVoicePart otherPart) {
                // The click goes on as on the open part's phonemes, now in the other part.
                if (!CanFollowPart(otherPart)) { args.Handled = true; return; }
                OpenOtherPart(otherPart);
            }
            if (point.Properties.IsLeftButtonPressed) {
                if (args.KeyModifiers == cmdKey) {
                    var hitAliasInfo = ViewModel.NotesViewModel.HitTest.HitTestAlias(args.GetPosition(control));
                    if (hitAliasInfo.hit) {
                        var singer = ViewModel.NotesViewModel.Project.tracks[ViewModel.NotesViewModel.Part.trackNo].Singer;
                        if (singer is not { Found: true }) return;
                        if (Preferences.Default.OtoEditor == 1 && !string.IsNullOrEmpty(Preferences.Default.VLabelerPath)) {
                            Integrations.VLabelerClient.Inst.GotoOto(singer, hitAliasInfo.phoneme.oto);
                        } else {
                            if (MainWindow != null) {
                                await MainWindow.OpenSingersWindowAsync();
                            }
                            RootWindow.Activate();
                            DocManager.Inst.ExecuteCmd(new GotoOtoNotification(singer, hitAliasInfo.phoneme.oto));
                        }
                        return;
                    }
                }
                // Plain click on errored phoneme alias shows error details
                var clickAliasInfo = ViewModel.NotesViewModel.HitTest.HitTestAlias(args.GetPosition(control));
                if (clickAliasInfo.hit && clickAliasInfo.phoneme.Error && clickAliasInfo.phoneme.ErrorException != null) {
                    _ = MessageBox.ShowError(RootWindow, clickAliasInfo.phoneme.ErrorException);
                    return;
                }
                var hitInfo = ViewModel.NotesViewModel.HitTest.HitTestPhoneme(point.Position);
                if (hitInfo.hit) {
                    var phoneme = hitInfo.phoneme;
                    var note = phoneme.Parent;
                    var index = phoneme.index;
                    if (hitInfo.hitPosition) {
                        editState = new PhonemeMoveState(
                            control, ViewModel, this, note.Extends ?? note, phoneme, index);
                    } else if (hitInfo.hitPreutter) {
                        editState = new PhonemeChangePreutterState(
                            control, ViewModel, this, note.Extends ?? note, phoneme, index);
                    } else if (hitInfo.hitOverlap) {
                        if (phoneme.Next == null || !phoneme.Next.adjacent) {
                            return;
                        }
                        phoneme = hitInfo.phoneme.Next;
                        note = phoneme.Parent;
                        index = phoneme.index;
                        editState = new PhonemeChangeOverlapState(
                            control, ViewModel, this, note.Extends ?? note, phoneme, index);
                    } else if (hitInfo.hitAttackTime) {
                        editState = new PhonemeChangeAttackTimeState(
                            control, ViewModel, this, note.Extends ?? note, phoneme, index);
                    } else if (hitInfo.hitReleaseTime) {
                        editState = new PhonemeChangeReleaseTimeState(
                            control, ViewModel, this, note.Extends ?? note, phoneme, index);
                    }
                }
            } else if (point.Properties.IsRightButtonPressed) {
                editState = new PhonemeResetState(control, ViewModel, this);
                Cursor = ViewConstants.cursorNo;
            }
            if (editState != null) {
                editState.Begin(point.Pointer, point.Position);
                if (editState == null) return;
                editState.Update(point.Pointer, point.Position);
                if (editState == null) return;
            }
        }

        public void PhonemeCanvasPointerMoved(object sender, PointerEventArgs args) {
            args.Handled = true;
            if (ViewModel?.NotesViewModel?.Part == null) {
                return;
            }
            if (ValueTipCanvas != null) {
                valueTipPointerPosition = args.GetCurrentPoint(ValueTipCanvas!).Position;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            if (editState != null) {
                editState.Update(point.Pointer, point.Position);
                if (editState == null) return;
                return;
            }
            var aliasHitInfo = ViewModel.NotesViewModel.HitTest.HitTestAlias(point.Position);
            if (aliasHitInfo.hit) {
                ViewModel.MouseoverPhoneme(aliasHitInfo.phoneme);
                Cursor = null;
                return;
            }
            var hitInfo = ViewModel.NotesViewModel.HitTest.HitTestPhoneme(point.Position);
            if (hitInfo.hitPosition || hitInfo.hitPreutter || hitInfo.hitOverlap || hitInfo.hitAttackTime || hitInfo.hitReleaseTime) {
                Cursor = ViewConstants.cursorSizeWE;
                ViewModel.MouseoverPhoneme(null);
                return;
            }
            ViewModel.MouseoverPhoneme(null);
            Cursor = null;
        }

        public void PhonemeCanvasPointerReleased(object sender, PointerReleasedEventArgs args) {
            if (editState == null) {
                return;
            }
            if (editState.MouseButton != args.InitialPressMouseButton) {
                return;
            }
            var control = (Control)sender;
            var point = args.GetCurrentPoint(control);
            editState.Update(point.Pointer, point.Position);
                if (editState == null) return;
            EndNoteEdit(point.Pointer, point.Position);
            Cursor = null;
        }

        public void BackgroundPointerMoved(object sender, PointerEventArgs args) {
            Cursor = null;
            args.Handled = true;
        }

        public void OnSnapDivMenuButton(object sender, RoutedEventArgs args) {
            SnapDivMenu.PlacementTarget = sender as Button;
            SnapDivMenu.Open();
        }

        void OnSnapDivKeyDown(object sender, KeyEventArgs e) {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) {
                if (sender is ContextMenu menu && menu.SelectedItem is MenuItemViewModel item) {
                    item.Command?.Execute(item.CommandParameter);
                }
            }
        }

        public void OnKeyMenuButton(object sender, RoutedEventArgs args) {
            KeyMenu.PlacementTarget = sender as Button;
            KeyMenu.Open();
        }

        bool MoveToNextPart(bool next) {
            var notesVm = ViewModel.NotesViewModel;
            var playVm = ViewModel.PlaybackViewModel;
            if (notesVm?.Part == null || playVm == null) {
                return false;
            }
            // tick is the center of NotesCanvas
            var tick = (int)(notesVm.TickOffset + notesVm.Bounds.Width / notesVm.TickWidth / 2 + notesVm.Part.position);
            var parts = notesVm.Project.parts
                .Where(part => part is UVoicePart && part.position <= tick && tick <= part.End)
                .OfType<UVoicePart>()
                .OrderBy(part => part.trackNo)
                .ThenBy(part => part.position)
                .ToArray();
            if (parts.Length == 0) {
                return false;
            }
            var index = Array.IndexOf(parts, notesVm.Part);
            index = next ? index + 1 : index - 1;
            if (parts.Length <= index) {
                index = 0;
            } else if (index < 0) {
                index = parts.Length - 1;
            }
            if (!CanFollowPart(parts[index])) return true;
            DocManager.Inst.ExecuteCmd(new LoadPartNotification(parts[index], notesVm.Project, tick));
            AttachExpressions();
            return true;
        }

        void OnKeyKeyDown(object sender, KeyEventArgs e) {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) {
                if (sender is ContextMenu menu && menu.SelectedItem is MenuItemViewModel item) {
                    item.Command?.Execute(item.CommandParameter);
                }
            }
        }

        #region value tip

        void IValueTip.ShowValueTip() {
            if (ValueTip != null) {
                ValueTip.IsVisible = true;
            }
        }

        void IValueTip.HideValueTip() {
            if (ValueTip != null) {
                ValueTip.IsVisible = false;
            }
            if (ValueTipText != null) {
                ValueTipText.Text = string.Empty;
            }
        }

        void IValueTip.UpdateValueTip(string text) {
            if (ValueTip == null || ValueTipText == null || ValueTipCanvas == null) {
                return;
            }
            ValueTipText.Text = text;
            Canvas.SetLeft(ValueTip, valueTipPointerPosition.X);
            double tipY = valueTipPointerPosition.Y + 21;
            if (tipY + 21 > ValueTipCanvas!.Bounds.Height) {
                tipY = tipY - 42;
            }
            Canvas.SetTop(ValueTip, tipY);
        }

        #endregion

        void OnKeyUp(object? sender, KeyEventArgs args) {
            if (args.Key == Key.S) {
                ReleaseSplitKey();
            }
        }

        void OnKeyDown(object? sender, KeyEventArgs args) {
            if (TypingLyrics) return;
            if (StepPanel.IsVisible) {
                if (args.Key == Key.Escape) {
                    BackToKeys(this, args);
                    return;
                }
                // Let the grid own cursor, space and delete while it is visible.
                if (args.Key is not (Key.Z or Key.Y) || !args.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            }
            var notesVm = ViewModel.NotesViewModel;
            if (notesVm.Part == null) {
                args.Handled = false;
                return;
            }

            if (RootWindow.FocusManager != null) {
                if (RootWindow.FocusManager.GetFocusedElement() is TextBox focusedTextBox) {
                    if (focusedTextBox.IsEnabled && focusedTextBox.IsEffectivelyVisible && focusedTextBox.IsFocused) {
                        args.Handled = false;
                        return;
                    }
                } else if (RootWindow.FocusManager.GetFocusedElement() is ComboBox or ComboBoxItem) {
                    args.Handled = false;
                    return;
                }
            }
            if (LyricBox.IsVisible) {
                args.Handled = false;
                return;
            }

            if (editState != null && args.Key == Key.Escape && args.KeyModifiers == KeyModifiers.None) {
                FinishNoteEdit();
                args.Handled = true;
                return;
            }
            if (editState is PitchCurveState { IsInAdjustingPhase: true } pending &&
                args.Key == Key.Enter && args.KeyModifiers == KeyModifiers.None) {
                editState = null;
                try { pending.Apply(); } finally { pending.Cancel(); }
                args.Handled = true;
                return;
            }

            if (args.Key == Key.R && args.KeyModifiers == KeyModifiers.Control) {
                var project = DocManager.Inst.Project;
                var part = notesVm.Part;
                var selectedNotes = notesVm.Selection.ToList();

                if (part != null && selectedNotes.Count > 0) {
                    noteBatchEditCommand?.Execute(new LoadRenderedPitch()).Subscribe();
                }

                args.Handled = true;
                return;
            }

            // returns true if handled
            args.Handled = OnKeyExtendedHandler(args);
        }

        bool OnKeyExtendedHandler(KeyEventArgs args) {
            var notesVm = ViewModel.NotesViewModel;
            var playVm = ViewModel.PlaybackViewModel;
            var curveVm = ViewModel.CurveViewModel;
            if (notesVm?.Part == null || playVm == null || curveVm == null) {
                return false;
            }
            var project = DocManager.Inst.Project;
            int snapUnit = project.resolution * 4 / notesVm.SnapDiv;
            int deltaTicks = notesVm.IsSnapOn ? snapUnit : 15;

            bool isNone = args.KeyModifiers == KeyModifiers.None;
            bool isAlt = args.KeyModifiers == KeyModifiers.Alt;
            bool isCtrl = args.KeyModifiers == cmdKey;
            bool isShift = args.KeyModifiers == KeyModifiers.Shift;
            bool isBoth = args.KeyModifiers == (cmdKey | KeyModifiers.Shift);

            if (!notesVm.ShowVocalTools && (isNone && args.Key is Key.D5 or Key.R or Key.U or Key.I or Key.O or Key.W or Key.N ||
                isShift && args.Key is >= Key.D1 and <= Key.D5 ||
                isAlt && args.Key is >= Key.D0 and <= Key.D9 or Key.V || isCtrl && args.Key == Key.U)) return true;

            if (PluginMenu.IsSubMenuOpen && isNone) {
                if (ViewModel.LegacyPluginShortcuts.ContainsKey(args.Key)) {
                    var plugin = ViewModel.LegacyPluginShortcuts[args.Key];
                    if (plugin != null && plugin.Command != null) {
                        plugin.Command.Execute(plugin.CommandParameter);
                    }
                }
                return true;
            }

            #region tool select keys
            if (isNone) {
                switch (args.Key) {
                    case Key.D1: ViewModel.ToolIndex = 0; return true;
                    case Key.D2: ViewModel.ToolIndex = 1; return true;
                    case Key.D3: ViewModel.ToolIndex = 2; return true;
                    case Key.D4: ViewModel.ToolIndex = 3; return true;
                    case Key.D5: ViewModel.ToolIndex = 4; return true;
                }
            }
            if (isShift) {
                switch (args.Key) {
                    case Key.D1: ViewModel.ToolIndex = 5; return true;
                    case Key.D2: ViewModel.ToolIndex = 6; return true;
                    case Key.D3: ViewModel.ToolIndex = 7; return true;
                    case Key.D4: ViewModel.ToolIndex = 8; return true;
                    case Key.D5: ViewModel.ToolIndex = 9; return true;
                }
            }
            if (isAlt) {
                switch (args.Key) {
                    case Key.D1: expSelector1?.SelectExp(); return true;
                    case Key.D2: expSelector2?.SelectExp(); return true;
                    case Key.D3: expSelector3?.SelectExp(); return true;
                    case Key.D4: expSelector4?.SelectExp(); return true;
                    case Key.D5: expSelector5?.SelectExp(); return true;
                    case Key.D6: expSelector6?.SelectExp(); return true;
                    case Key.D7: expSelector7?.SelectExp(); return true;
                    case Key.D8: expSelector8?.SelectExp(); return true;
                    case Key.D9: expSelector9?.SelectExp(); return true;
                    case Key.D0: expSelector10?.SelectExp(); return true;
                }
            }
            #endregion
            switch (args.Key) {
                #region document keys
                case Key.Space:
                    if (isNone) {
                        playVm.PlayOrPause();
                        return true;
                    }
                    if (isAlt) {
                        if (!notesVm.Selection.IsEmpty) {
                            playVm.PlayOrPause(
                                tick: notesVm.Part.position + notesVm.Selection.FirstOrDefault()!.position,
                                endTick: notesVm.Part.position + notesVm.Selection.LastOrDefault()!.RightBound
                            );
                        }
                        return true;
                    }
                    break;
                case Key.Escape:
                    if (isNone) {
                        // collapse/empty selection
                        var numSelected = notesVm.Selection.Count;
                        // if single or all notes then clear
                        if (numSelected == 1 || numSelected == notesVm.Part.notes.Count) {
                            notesVm.DeselectNotes();
                        } else if (numSelected > 1) {
                            // collapse selection
                            notesVm.SelectNote(notesVm.Selection.Head!);
                        }
                        return true;
                    }
                    break;
                case Key.F4:
                    if (isAlt) {
                        if (RootWindow is PianoRollDetachedWindow) {
                            // S5：关分离窗口 = 控件收回视图区（由窗口 OnClosed → ReturnToHost 完成）
                            RootWindow.Close();
                        }
                        return true;
                    }
                    break;
                case Key.F11:
                    OnMenuFullScreen(this, new RoutedEventArgs());
                    return true;
                case Key.Enter:
                    if (isNone) {
                        if (notesVm.Selection.Count == 1) {
                            var note = notesVm.Selection.First();
                            LyricBox?.Show(ViewModel.NotesViewModel.Part!, new LyricBoxNote(note), note.lyric);
                        } else if (notesVm.Selection.Count > 1) {
                            EditLyrics();
                        }
                        return true;
                    }
                    break;
                #endregion
                #region toggle show keyws
                case Key.R:
                    if (isNone) {
                        notesVm.ShowFinalPitch = !notesVm.ShowFinalPitch;
                        return true;
                    }
                    break;
                case Key.T:
                    if (isNone) {
                        notesVm.ShowTips = !notesVm.ShowTips;
                        return true;
                    }
                    break;
                case Key.U:
                    if (isNone) {
                        notesVm.ShowVibrato = !notesVm.ShowVibrato;
                        return true;
                    }
                    if (isCtrl) {
                        notesVm.MergeSelectedNotes();
                        return true;
                    }
                    break;
                case Key.I:
                    if (isNone) {
                        notesVm.ShowPitch = !notesVm.ShowPitch;
                        return true;
                    }
                    break;
                case Key.O:
                    if (isNone) {
                        notesVm.ShowPhoneme = !notesVm.ShowPhoneme;
                        return true;
                    }
                    break;
                case Key.L:
                    if (isNone) {
                        notesVm.ShowExpressions = !notesVm.ShowExpressions;
                        return true;
                    }
                    break;
                case Key.P:
                    if (isNone) {
                        notesVm.IsSnapOn = !notesVm.IsSnapOn;
                        return true;
                    }
                    if (isAlt) {
                        SnapDivMenu.Open();
                        return true;
                    }
                    break;
                case Key.OemPipe:
                    if (isNone) {
                        ToggleInspector(this, new RoutedEventArgs());
                        return true;
                    }
                    break;
                #endregion
                #region navigate keys
                // NAVIGATE/EDIT/SELECT HANDLERS
                case Key.Up:
                    if (isNone) {
                        notesVm.TransposeSelection(1);
                        return true;
                    }
                    if (isCtrl) {
                        notesVm.TransposeSelection(12);
                        return true;
                    }
                    break;
                case Key.Down:
                    if (isNone) {
                        notesVm.TransposeSelection(-1);
                        return true;
                    }
                    if (isCtrl) {
                        notesVm.TransposeSelection(-12);
                        return true;
                    }
                    break;
                case Key.Left:
                    if (isNone) {
                        notesVm.MoveCursor(-1);
                        return true;
                    }
                    if (isAlt) {
                        notesVm.ResizeSelectedNotes(-1 * deltaTicks);
                        return true;
                    }
                    if (isCtrl) {
                        notesVm.MoveSelectedNotes(-1 * deltaTicks);
                        return true;
                    }
                    if (isShift) {
                        notesVm.ExtendSelection(-1);
                        return true;
                    }
                    break;
                case Key.Right:
                    if (isNone) {
                        notesVm.MoveCursor(1);
                        return true;
                    }
                    if (isAlt) {
                        notesVm.ResizeSelectedNotes(deltaTicks);
                        return true;
                    }
                    if (isCtrl) {
                        notesVm.MoveSelectedNotes(deltaTicks);
                        return true;
                    }
                    if (isShift) {
                        notesVm.ExtendSelection(1);
                        return true;
                    }
                    break;
                case Key.OemPlus:
                    if (isNone) {
                        notesVm.ResizeSelectedNotes(deltaTicks);
                        return true;
                    }
                    break;
                case Key.OemMinus:
                    if (isNone) {
                        notesVm.ResizeSelectedNotes(-1 * deltaTicks);
                        return true;
                    }
                    break;
                #endregion
                #region clipboard and edit keys
                case Key.Z:
                    if (isBoth) {
                        ViewModel.Redo();
                        return true;
                    }
                    if (isCtrl) {
                        ViewModel.Undo();
                        return true;
                    }
                    break;
                case Key.Y:
                    // toggle play tone
                    if (isNone) {
                        notesVm.PlayTone = !notesVm.PlayTone;
                        return true;
                    }
                    if (isCtrl) {
                        ViewModel.Redo();
                        return true;
                    }
                    break;
                case Key.C:
                    if (isCtrl) {
                        if (notesVm.ShowVocalTools && curveVm.IsSelected(notesVm.PrimaryKey)) {
                            curveVm.Copy(notesVm.Part);
                        } else {
                            notesVm.CopyNotes();
                        }
                        return true;
                    }
                    break;
                case Key.X:
                    if (isCtrl) {
                        if (notesVm.ShowVocalTools && curveVm.IsSelected(notesVm.PrimaryKey)) {
                            curveVm.Cut(notesVm.Part);
                        } else {
                            notesVm.CutNotes();
                        }
                        return true;
                    }
                    break;
                case Key.V:
                    if (isBoth) {
                        notesVm.PastePlainNotes();
                        return true;
                    }
                    if (isCtrl) {
                        if (DocManager.Inst.NotesClipboard != null && DocManager.Inst.NotesClipboard.Count > 0) {
                            notesVm.PasteNotes();
                        } else if (notesVm.ShowVocalTools && DocManager.Inst.CurvesClipboard != null) {
                            var track = project.tracks[notesVm.Part.trackNo];
                            if (track.TryGetExpDescriptor(project, notesVm.PrimaryKey, out var descriptor)) {
                                curveVm.Paste(notesVm.Part, descriptor);
                            }
                        }
                        return true;
                    }
                    if (isAlt) {
                        notesVm.PasteSelectedParams(RootWindow);
                        return true;
                    }
                    break;
                case Key.N:
                    if (isNone && PluginMenu.Parent is MenuItem batch) {
                        batch.Open();
                        PluginMenu.Open();
                        return true;
                    }
                    break;
                // INSERT + DELETE
                case Key.Insert:
                    if (isNone) {
                        notesVm.InsertNote();
                        return true;
                    }
                    break;
                case Key.Delete:
                case Key.Back:
                    if (isNone) {
                        notesVm.DeleteSelectedNotes();
                        return true;
                    }
                    break;
                #endregion
                #region play position and select keys
                // PLAY POSITION + SELECTION
                case Key.Home:
                    if (isNone) {
                        playVm.MovePlayPos(notesVm.Part.position);
                        return true;
                    }
                    if (isShift) {
                        var first = notesVm.Part.notes.FirstOrDefault();
                        if (first != null) {
                            notesVm.ExtendSelection(first);
                        }
                        return true;
                    }
                    break;
                case Key.End:
                    if (isNone) {
                        playVm.MovePlayPos(notesVm.Part.End);
                        HScrollBar.Value = HScrollBar.Maximum;
                        return true;
                    }
                    if (isShift) {
                        var last = notesVm.Part.notes.LastOrDefault();
                        if (last != null) {
                            notesVm.ExtendSelection(last);
                        }
                        return true;
                    }
                    break;
                case Key.OemOpenBrackets:
                    // move playhead left
                    if (isNone) {
                        playVm.MovePlayPos(playVm.PlayPosTick - snapUnit);
                        return true;
                    }
                    // to selection start
                    if (isCtrl) {
                        if (!notesVm.Selection.IsEmpty) {
                            playVm.MovePlayPos(notesVm.Part.position + notesVm.Selection.FirstOrDefault()!.position);
                        }
                        return true;
                    }
                    // to view start
                    if (isShift) {
                        playVm.MovePlayPos(notesVm.Part.position + (int)notesVm.TickOffset);
                        return true;
                    }
                    break;
                case Key.OemCloseBrackets:
                    // move playhead right
                    if (isNone) {
                        playVm.MovePlayPos(playVm.PlayPosTick + snapUnit);
                        return true;
                    }
                    // to selection end
                    if (isCtrl) {
                        if (!notesVm.Selection.IsEmpty) {
                            playVm.MovePlayPos(notesVm.Part.position + notesVm.Selection.LastOrDefault()!.RightBound);
                        }
                        return true;
                    }
                    // to view end
                    if (isShift) {
                        playVm.MovePlayPos(notesVm.Part.position + (int)(notesVm.TickOffset + notesVm.Bounds.Width / notesVm.TickWidth));
                        return true;
                    }
                    break;

                #endregion
                #region scroll and select keys
                // SCROLL / SELECT
                case Key.A:
                    // scroll left
                    if (isNone) {
                        notesVm.TickOffset = notesVm.ClampTickOffset(notesVm.TickOffset - snapUnit);
                        return true;
                    }
                    // select all
                    if (isCtrl) {
                        notesVm.SelectAllNotes();
                        return true;
                    }
                    break;
                case Key.D:
                    // scroll right
                    if (isNone) {
                        notesVm.TickOffset = notesVm.ClampTickOffset(notesVm.TickOffset + snapUnit);
                        return true;
                    }
                    // select none
                    if (isCtrl) {
                        notesVm.DeselectNotes();
                        return true;
                    }
                    break;
                case Key.W:
                    // toggle show waveform
                    if (isNone) {
                        notesVm.ShowWaveform = !notesVm.ShowWaveform;
                        return true;
                    }
                    // scroll up
                    // NOTE set to alt to avoid conflict with showwaveform toggle
                    if (isAlt) {
                        notesVm.TrackOffset = Math.Max(notesVm.TrackOffset - 2, 0);
                        return true;
                    }
                    break;
                case Key.S:
                    // scroll down
                    if (isAlt) {
                        notesVm.TrackOffset = Math.Min(notesVm.TrackOffset + 2, notesVm.VScrollBarMax);
                        return true;
                    }
                    if (isCtrl) {
                        _ = MainWindow?.Save();
                        return true;
                    }
                    // solo
                    if (isShift) {
                        var track = project.tracks[notesVm.Part.trackNo];
                        using var edits = new OpenUtau.App.Editing.TrackMixEditSession(track);
                        edits.SetSolo(!track.Solo);
                        return true;
                    }
                    if (isNone) {
                        return SplitNoteUnderPointer();
                    }
                    break;
                case Key.M:
                    // mute
                    if (isShift) {
                        var track = project.tracks[notesVm.Part.trackNo];
                        using var edits = new OpenUtau.App.Editing.TrackMixEditSession(track);
                        edits.SetMute(!track.Mute);
                        return true;
                    }
                    break;
                case Key.F:
                    // scroll selection into focus
                    if (isNone) {
                        var note = notesVm.Selection.FirstOrDefault();
                        if (note != null) {
                            DocManager.Inst.ExecuteCmd(new FocusNoteNotification(notesVm.Part, note));
                        }
                        return true;
                    }
                    if (isCtrl) {
                        SearchNote();
                        return true;
                    }
                    if (isAlt) {
                        if (!notesVm.Selection.IsEmpty) {
                            playVm.MovePlayPos(notesVm.Part.position + notesVm.Selection.FirstOrDefault()!.position);
                        }
                        return true;
                    }
                    break;
                case Key.E:
                    // zoom in
                    if (isNone) {
                        double x = 0;
                        double y = 0;
                        if (!notesVm.Selection.IsEmpty) {
                            x = (notesVm.Selection.Head!.position - notesVm.TickOffset) / notesVm.ViewportTicks;
                            y = (ViewConstants.MaxTone - 1 - notesVm.Selection.Head.tone - notesVm.TrackOffset) / notesVm.ViewportTracks;
                        } else if (notesVm.TickOffset != notesVm.HScrollBarMin) {
                            x = 0.5;
                            y = 0.5;
                        }
                        notesVm.OnXZoomed(new Point(x, y), 0.1);
                        return true;
                    }
                    break;
                case Key.Q:
                    // zoom out
                    if (isNone) {
                        double x = 0;
                        double y = 0;
                        if (!notesVm.Selection.IsEmpty) {
                            x = (notesVm.Selection.Head!.position - notesVm.TickOffset) / notesVm.ViewportTicks;
                            y = (ViewConstants.MaxTone - 1 - notesVm.Selection.Head.tone - notesVm.TrackOffset) / notesVm.ViewportTracks;
                        } else if (notesVm.TickOffset != notesVm.HScrollBarMin) {
                            x = 0.5;
                            y = 0.5;
                        }
                        notesVm.OnXZoomed(new Point(x, y), -0.1);
                        return true;
                    }
                    break;
                #endregion
                #region move to the next track part
                case Key.PageUp: {
                        if (isNone) {
                            MoveToNextPart(false);
                            return true;
                        }
                    }
                    break;
                case Key.PageDown: {
                        if (isNone) {
                            MoveToNextPart(true);
                            return true;
                        }
                    }
                    break;
                    #endregion
            }
            return false;
        }

        Flyout? voicePicker;
        UVoicePart? visibleVoicePart;
        UTrack? visibleVoiceTrack;
        int? suspendedPitchTool;

        UTrack? ActiveVoiceTrack(UProject project, UVoicePart? part) =>
            !disposed && ReferenceEquals(project, DocManager.Inst.Project) && part != null &&
            ReferenceEquals(part, ViewModel.NotesViewModel.Part) && project.parts.Contains(part) &&
            (uint)part.trackNo < project.tracks.Count ? project.tracks[part.trackNo] : null;

        void RefreshVoice() {
            if (disposed) return;
            var part = ViewModel.NotesViewModel.Part;
            var track = ActiveVoiceTrack(DocManager.Inst.Project, part);
            if (visibleVoicePart != part || visibleVoiceTrack != track || track?.IsInstrument != true) {
                voicePicker?.Hide();
                HideSteps();
                CloseScoreRecorder();
            }
            visibleVoicePart = part;
            visibleVoiceTrack = track;
            VoicePickerButton.IsVisible = track != null;
            SingerGlyph.IsVisible = track?.UsesSinger == true;
            PianoGlyph.IsVisible = track?.IsInstrument == true;
            ScorePatch.IsVisible = TrackPatchTarget.HasEditor(track);
            SampleGlyph.IsVisible = track?.Sound?.Role == TrackSoundRole.Sample;
            RefreshVocalStatus();
            if (track?.UsesSinger == false) {
                if (ViewModel.ToolIndex >= 4) {
                    suspendedPitchTool = ViewModel.ToolIndex;
                    ViewModel.ToolIndex = 1;
                }
                VoiceName.Text = track.IsInstrument ? track.Sound!.Name : ThemeManager.GetString("track.sound.sample");
                ToolTip.SetTip(VoicePickerButton, VoiceName.Text + " · " + ThemeManager.GetString("track.sound.change"));
                return;
            }
            if (suspendedPitchTool is { } saved) {
                suspendedPitchTool = null;
                if (ViewModel.ToolIndex == 1) ViewModel.ToolIndex = saved;
            }
            if (track == null) return;
            var singer = track.Singer;
            var name = singer?.LocalizedName;
            VoiceName.Text = string.IsNullOrWhiteSpace(name) ? ThemeManager.GetString("tracks.selectsinger")
                : singer!.Found ? name : name + " · " + ThemeManager.GetString("singerpicker.missing");
            string hint = singer is Core.UTVocal.UTVSinger bank ? $"{name} · UTVocal {bank.Version}" : VoiceName.Text;
            ToolTip.SetTip(VoicePickerButton, string.Format(ThemeManager.GetString("studio.voice.track"), hint));
        }

        void OnPickVoice(object? sender, RoutedEventArgs args) {
            if (voicePicker?.IsOpen == true) { voicePicker.Hide(); return; }
            var project = DocManager.Inst.Project;
            var part = ViewModel.NotesViewModel.Part;
            if (ActiveVoiceTrack(project, part) is not { } track) return;
            if (!track.UsesSinger && MainWindow != null) {
                args.Handled = true;
                _ = MainWindow.ChooseTrackAsync(track);
                return;
            }
            voicePicker = SingerPicker.ShowAt(VoicePickerButton, RootWindow, track.Singer, false,
                singer => {
                    // Conversion can finish after switching parts, moving the part or opening a project.
                    if (ActiveVoiceTrack(project, part) == track) TrackVoiceSelection.Select(project, track, singer);
                }, () => _ = MainWindow?.OpenSingersWindowAsync(),
                closed => { if (voicePicker == closed) voicePicker = null; });
            args.Handled = true;
        }

        public void AttachExpressions() {
            RefreshVoice();
            if (expSelector1 == null) {
                return;
            }
            var exps = new ExpSelector[] { expSelector1, expSelector2, expSelector3, expSelector4, expSelector5, expSelector6, expSelector7, expSelector8, expSelector9, expSelector10 };
            var project=DocManager.Inst.Project;
            var part=ViewModel.NotesViewModel.Part;
            var track = part != null && (uint)part.trackNo < project.tracks.Count ? project.tracks[part.trackNo] : null;
            if (track?.UsesSinger == false) return;
            var bank = track?.Singer as OpenUtau.Core.UTVocal.UTVSinger;
            bool vocal = bank != null;
            var lanes = bank?.Capabilities.CurveLanes(project, track!).Take(exps.Length).ToArray() ?? [];
            for (int i=0;i<exps.Length;i++) {
                exps[i].IsVisible=!vocal || i<lanes.Length;
                if (exps[i].DataContext is ExpSelectorViewModel selector)
                    selector.SetVocalLayout(vocal,lanes);
            }
            if (vocal) {
                if (lanes.Length>1) exps[0].SelectExp();
                if (lanes.Length>0) exps[Math.Min(1,lanes.Length-1)].SelectExp();
                return;
            }
            exps[DocManager.Inst.Project.expSecondary].SelectExp();
            exps[DocManager.Inst.Project.expPrimary].SelectExp();
        }

        readonly OpenUtau.App.UiThreadAffinity affinity = new OpenUtau.App.UiThreadAffinity();

        /// <summary>W25 线程亲和门：下面要动 `RootWindow` 与 Loading 浮层，都是 UI 对象。</summary>
        public void OnNext(UCommand cmd, bool isUndo) => affinity.Post(() => OnNextCore(cmd, isUndo));

        void OnNextCore(UCommand cmd, bool isUndo) {
            if (disposed) return;
            LyricDocumentChanged(cmd);
            if (steps != null) StepDocumentChanged(cmd);
            if (cmd is LoadProjectNotification || cmd is LoadPartNotification ||
                (cmd is RemovePartCommand remove && ReferenceEquals(remove.part, ViewModel.NotesViewModel.Part))) {
                CancelActiveInput();
            }
            var active = ViewModel.NotesViewModel.Part;
            if (visibleVoiceTrack is { UsesSinger: true, Singer: Core.UTVocal.UTVSinger } &&
                (cmd is CommandHistoryChangedNotification or PhonemizedNotification or ValidateProjectNotification ||
                 cmd is RebuildPhraseBlocksNotification rebuilt && rebuilt.Part == active)) QueueVocalStatus();
            if (cmd is LoadProjectNotification || cmd is RemovePartCommand removed && removed.part == active) {
                voicePicker?.Hide();
                RefreshVoice();
            }
            if (active != null && (cmd is ConfigureExpressionsCommand or SingersRefreshedNotification ||
                    cmd is TrackChangeSingerCommand singer && singer.track.TrackNo == active.trackNo ||
                    cmd is SetTrackSoundCommand source && source.track.TrackNo == active.trackNo ||
                    cmd is MovePartCommand move && move.part == active && move.oldTrackNo != move.newTrackNo)) {
                voicePicker?.Hide();
                if (cmd is SetTrackSoundCommand or MovePartCommand) {
                    CancelActiveInput();
                    LoadWords();
                    RefreshVoice();
                }
                Dispatcher.UIThread.Post(() => {
                    if (disposed || ViewModel.NotesViewModel.Part != active) return;
                    RefreshVoice();
                    if (visibleVoiceTrack?.Singer is Core.UTVocal.UTVSinger ||
                        expSelector1?.DataContext is ExpSelectorViewModel { VocalMode: true }) AttachExpressions();
                });
            }
            if (cmd is LoadingNotification loadingNotif && loadingNotif.window == typeof(PianoRoll)) {
                if (loadingNotif.startLoading) {
                    LoadingWindow.BeginLoadingImmediate(RootWindow);
                } else {
                    LoadingWindow.EndLoading();
                }
            }
        }
    }
}
