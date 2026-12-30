using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Threading;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using ReactiveUI;

namespace OpenUtau.App.Controls {
    public partial class TrackHeader : UserControl, IDisposable {
        public static readonly DirectProperty<TrackHeader, double> TrackHeightProperty =
            AvaloniaProperty.RegisterDirect<TrackHeader, double>(
                nameof(TrackHeight),
                o => o.TrackHeight,
                (o, v) => o.TrackHeight = v);
        public static readonly DirectProperty<TrackHeader, Point> OffsetProperty =
            AvaloniaProperty.RegisterDirect<TrackHeader, Point>(
                nameof(Offset),
                o => o.Offset,
                (o, v) => o.Offset = v);
        public static readonly DirectProperty<TrackHeader, int> TrackNoProperty =
            AvaloniaProperty.RegisterDirect<TrackHeader, int>(
                nameof(TrackNo),
                o => o.TrackNo,
                (o, v) => o.TrackNo = v);

        public double TrackHeight {
            get => trackHeight;
            set => SetAndRaise(TrackHeightProperty, ref trackHeight, value);
        }
        public Point Offset {
            get => offset;
            set => SetAndRaise(OffsetProperty, ref offset, value);
        }
        public int TrackNo {
            get => trackNo;
            set => SetAndRaise(TrackNoProperty, ref trackNo, value);
        }

        private double layoutHeight = double.NaN;
        private double layoutWidth = double.NaN;
        private double trackHeight;
        private Point offset;
        private int trackNo;
        private readonly KeyModifiers cmdKey =
            OS.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

        public TrackHeaderViewModel? ViewModel;

        private List<IDisposable> unbinds = new List<IDisposable>();

        private UTrack? track;
        private TrackHeaderCanvas? canvas;
        readonly Dictionary<Slider, Thumb> captureThumbs = new();
        Flyout? singerFlyout;
        IDisposable? symbolSubscription;
        bool movingSlider;

        internal bool CanChangeTrack => !IsKeyboardFocusWithin && !IsPointerOver && !movingSlider &&
            originalName == null && readout == null && !VolumeTextBox.IsVisible && !PanTextBox.IsVisible &&
            singerFlyout == null && sourceMenu == null && HeaderContent.ContextMenu?.IsOpen != true &&
            (RendererButton.Tag as ContextMenu)?.IsOpen != true && (PhonemizerButton.Tag as ContextMenu)?.IsOpen != true &&
            MuteButton.ContextMenu?.IsOpen != true && SoloButton.ContextMenu?.IsOpen != true;

        internal void ChangeTrack(UTrack next) {
            FinishRename(false);
            var replacement = new TrackHeaderViewModel(next);
            symbolSubscription?.Dispose();
            ViewModel?.Dispose();
            track = next;
            ViewModel = replacement;
            if (RendererButton.Tag is ContextMenu renderers) renderers.DataContext = null;
            if (PhonemizerButton.Tag is ContextMenu phones) phones.DataContext = null;
            DataContext = replacement;
            symbolSubscription = replacement.WhenAnyValue(m => m.SymbolResource).Subscribe(_ => UpdateSourceIcon());
            PeakMeter.Update(-60, -60, 96);
            SetPosition();
        }

        void FinishSlider() {
            movingSlider = false;
            ViewModel?.EndMixGesture();
        }


        public TrackHeader() {
            InitializeComponent();
            TrackNameButton.AddHandler(PointerPressedEvent, (_, e) => {
                nameModifiers = e.KeyModifiers;
                doubleClick = e.ClickCount == 2;
            }, RoutingStrategies.Tunnel);
            TrackNameButton.AddHandler(KeyDownEvent, (_, _) => {
                doubleClick = false;
                nameModifiers = KeyModifiers.None;
            }, RoutingStrategies.Tunnel);
            DataContextChanged += (_, _) => UpdateSourceIcon();
            foreach (var slider in new[] { VolumeSlider, PanSlider }) {
                slider.AddHandler(PointerPressedEvent, (_, e) => {
                    if (e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed) {
                        movingSlider = true;
                        ViewModel?.BeginMixGesture();
                    }
                }, RoutingStrategies.Tunnel);
                slider.AddHandler(PointerReleasedEvent, (_, _) => FinishSlider(),
                    RoutingStrategies.Bubble, handledEventsToo: true);
                slider.AddHandler(PointerCaptureLostEvent, (_, _) => FinishSlider(),
                    RoutingStrategies.Direct, handledEventsToo: true);
                slider.TemplateApplied += (_, _) => {
                    if (captureThumbs.Remove(slider, out var old)) old.PointerCaptureLost -= FaderCaptureLost;
                    var thumb = slider.GetVisualDescendants().OfType<Thumb>().FirstOrDefault();
                    if (thumb != null) {
                        captureThumbs.Add(slider, thumb);
                        thumb.PointerCaptureLost += FaderCaptureLost;
                    }
                };
            }
        }

        void FaderCaptureLost(object? sender, PointerCaptureLostEventArgs args) => FinishSlider();

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            FinishRename(false);
            singerFlyout?.Hide();
            sourceMenu?.Hide();
            EndReadout();
            FinishSlider();
            base.OnDetachedFromVisualTree(e);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == OffsetProperty ||
                change.Property == TrackNoProperty ||
                change.Property == TrackHeightProperty ||
                change.Property == WidthProperty) {
                SetPosition();
            }
        }

        internal void Bind(UTrack track, TrackHeaderCanvas canvas) {
            this.track = track;
            this.canvas = canvas;
            if (ViewModel is { } model)
                symbolSubscription = model.WhenAnyValue(m => m.SymbolResource).Subscribe(_ => UpdateSourceIcon());
            unbinds.Add(this.Bind(TrackHeightProperty, canvas.GetObservable(TrackHeaderCanvas.TrackHeightProperty)));
            unbinds.Add(this.Bind(HeightProperty, canvas.GetObservable(TrackHeaderCanvas.TrackHeightProperty)));
            // 宽度跟随轨头列（设计稿 264）：原来写死 300，换列宽后会与编排区对不上
            unbinds.Add(this.Bind(WidthProperty,
                canvas.GetObservable(Visual.BoundsProperty).Select(bounds => bounds.Width)));
            unbinds.Add(this.Bind(OffsetProperty, canvas.WhenAnyValue(x => x.TrackOffset, x => x.TrackHeight, (first, height) => new Point(0, -first * height))));
            SetPosition();
        }

        private void SetPosition() {
            Canvas.SetLeft(this, 0);
            Canvas.SetTop(this, Offset.Y + (track?.TrackNo ?? 0) * trackHeight);
            if (ViewModel != null) {
                double widthTier = Width < 186 ? 1 : Width <= 214 ? 2 : 3;
                double heightTier = trackHeight < 63 ? 1 : trackHeight < 65 ? 2 : trackHeight < 96 ? 3 : trackHeight < 100 ? 4 : 5;
                if (layoutHeight == heightTier && layoutWidth == widthTier) return;
                layoutHeight = heightTier;
                layoutWidth = widthTier;
                bool compact = trackHeight < 63;
                bool detailed = trackHeight >= 96;
                bool narrow = Width <= 214;
                bool small = Width < 186;
                HeaderContent.Margin = new Thickness(narrow ? 9 : 14, 4, narrow ? 15 : 20, 4);
                PeakMeter.Width = narrow ? 6 : 7;
                PeakMeter.Margin = new Thickness(0, compact ? 7 : 9, narrow ? 4 : 6, compact ? 7 : 9);
                // Keep one copy of each control. Density changes must preserve
                // keyboard focus, pointer captures and open source menus.
                RoutingRow.IsVisible = !compact;
                DetailRow.IsVisible = detailed;
                ContentRows.Spacing = trackHeight < 65 ? 4 : heightTier == 4 ? 6 : 7;
                MainRows.RowSpacing = compact ? 0 : ContentRows.Spacing;
                TitleRow.ColumnSpacing = narrow ? 2 : 4;
                SourceSymbol.IsVisible = !narrow && (!compact || originalName == null);
                Grid.SetRow(SourceSymbol, compact ? 0 : 1);
                SourceSymbol.Margin = compact ? new Thickness(21, 0, 0, 0) : default;
                TitleRow.ColumnDefinitions[0].Width = new GridLength(narrow ? 14 : 17);
                TitleRow.ColumnDefinitions[1].Width = new GridLength(!narrow && compact ? 17 : 0);
                TitleRow.ColumnDefinitions[3].Width = new GridLength(narrow ? 35 : 44);
                TitleRow.ColumnDefinitions[5].Width = new GridLength(narrow ? 19 : 21);
                TrackNumber.FontSize = narrow ? 11 : 12;
                TrackNameButton.FontSize = narrow ? 12 : 13;
                VolumeReadout.FontSize = narrow ? 11 : 12;
                VolumeReadout.Padding = new Thickness(0, 4, narrow ? 1 : 3, 4);
                MuteButton.Width = SoloButton.Width = small ? 19 : narrow ? 24 : 26;
                ActionRail.Spacing = narrow ? 1 : 6;
                TitleRow.ColumnDefinitions[4].Width = new GridLength(2 * MuteButton.Width + ActionRail.Spacing);
                RoutingRow.ColumnSpacing = narrow ? 5 : 10;
                RoutingRow.ColumnDefinitions[0].Width = new GridLength(small ? 53 : narrow ? 69 : 85);
                RoutingRow.ColumnDefinitions[2].Width = new GridLength(narrow ? 35 : 43);
                SingerButton.Margin = ClipSourceButton.Margin = narrow ? default : new Thickness(21, 0, 0, 0);
                SingerButton.FontSize = ClipSourceButton.FontSize = narrow ? 11 : 12;
                DetailRow.ColumnSpacing = narrow ? 2 : 5;
                PanReadout.FontSize = narrow ? 11 : 12;
            }
        }

        void UpdateSourceIcon() {
            if (DataContext is not TrackHeaderViewModel model || SymbolImage == null) return;
            SymbolImage[!Avalonia.Controls.Shapes.Path.DataProperty] = new DynamicResourceExtension(model.SymbolResource);
            var size = model.MissingSinger ? 40 : model.SymbolResource.EndsWith("-plus", StringComparison.Ordinal) ? 15 : 16;
            SymbolImage.Width = SymbolImage.Height = size;
        }

        void ShowTrackMenu(object? sender, RoutedEventArgs args) {
            HeaderContent.ContextMenu ??= (ContextMenu)Resources["TrackMenuRes"]!;
            HeaderContent.ContextMenu.Open(HeaderContent);
            args.Handled = true;
        }

        void OnTrackContext(object? sender, ContextRequestedEventArgs args) {
            if (!args.Handled) ShowTrackMenu(sender, args);
        }

        void OnPanMenu(object? sender, RoutedEventArgs args) {
            if (ViewModel is not { } model || FindWindow(this) is not Window owner) return;
            var dialog = new Views.SliderDialog(ThemeManager.GetString("mixer.pan"), model.Pan, -100, 100, 1) {
                onFinish = value => { if (ReferenceEquals(model, ViewModel)) SetReadout(PanReadout, value); },
            };
            dialog.ShowDialog(owner);
        }

        async void AddAudioHere(object? sender, RoutedEventArgs args) {
            if (track != null && FindWindow(this) is Views.MainWindow main)
                await main.AddAudioOnTrackAsync(track);
        }

        void HeaderPointerPressed(object? sender, PointerPressedEventArgs args) {
            if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
                args.Source is Visual source && (source == TrackNameButton || TrackNameButton.IsVisualAncestorOf(source))) return;
            SelectTrack(args.KeyModifiers);
        }

        void SelectTrack(KeyModifiers modifiers) {
            if (track == null || canvas?.DataContext is not TracksViewModel tracks) return;
            if (modifiers == KeyModifiers.Shift) tracks.SelectTracksUntil(track);
            else if (modifiers == cmdKey) tracks.ToggleSelectTrack(track);
            else tracks.SelectTrack(track);
        }

        async void AddInstrumentHere(object? sender, RoutedEventArgs args) {
            if (track != null && FindWindow(this) is Views.MainWindow main)
                await main.AddInstrumentOnTrackAsync(track);
        }

        void EditVolumeAutomation(object? sender, RoutedEventArgs args) {
            if (track != null && FindWindow(this) is Views.MainWindow main)
                main.EditTrackAutomation(track, AutomationParameter.Volume);
        }

        void EditPanAutomation(object? sender, RoutedEventArgs args) {
            if (track != null && FindWindow(this) is Views.MainWindow main)
                main.EditTrackAutomation(track, AutomationParameter.Pan);
        }

        async void RecordOnTrack(object? sender, RoutedEventArgs args) {
            if (track != null && FindWindow(this) is Views.MainWindow main)
                await main.RecordVoiceOnTrackAsync(track);
        }

        async void AddSourceClip(object? sender, RoutedEventArgs args) {
            if (track == null || FindWindow(this) is not Views.MainWindow main) return;
            if (ViewModel?.IsInstrumentTrack == true) await main.AddInstrumentOnTrackAsync(track);
            else if (ViewModel?.IsAudioTrack == true) await main.AddAudioOnTrackAsync(track);
            else OpenTrackSources(sender, args);
        }

        KeyModifiers nameModifiers;
        bool doubleClick;
        string? originalName;

        void TrackNameButtonClicked(object sender, RoutedEventArgs args) {
            var modifiers = nameModifiers;
            bool rename = doubleClick && modifiers == KeyModifiers.None;
            nameModifiers = KeyModifiers.None;
            doubleClick = false;
            SelectTrack(modifiers);
            if (rename) BeginRename();
            args.Handled = true;
        }

        void OnRenameTrack(object? sender, RoutedEventArgs args) {
            // Restore focus after the popup has returned it to the opener.
            var target = track;
            Dispatcher.UIThread.Post(() => {
                if (target == track && this.IsAttachedToVisualTree()) BeginRename();
            }, DispatcherPriority.Input);
            args.Handled = true;
        }

        internal void BeginRename() {
            if (track == null || !IsEffectivelyVisible || originalName != null) return;
            SelectTrack(KeyModifiers.None);
            originalName = track.TrackName;
            TrackNameEditor.Text = originalName;
            TitleRow.IsVisible = false;
            if (!RoutingRow.IsVisible) SourceSymbol.IsVisible = false;
            TrackNameEditor.IsVisible = true;
            if (TrackNameEditor.Focus()) TrackNameEditor.SelectAll();
            else FinishRename(false);
        }

        void NameEditorKeyDown(object? sender, KeyEventArgs args) {
            if (args.Key is not (Key.Enter or Key.Escape)) return;
            args.Handled = true;
            FinishRename(args.Key == Key.Enter);
            TrackNameButton.Focus();
        }

        void NameEditorLostFocus(object? sender, RoutedEventArgs args) => FinishRename(true);

        internal void FinishRename(bool commit) {
            if (originalName is not { } previous) return;
            originalName = null; // Hiding a focused control can synchronously raise LostFocus.
            string name = TrackNameEditor.Text?.Trim() ?? string.Empty;
            TrackNameEditor.IsVisible = false;
            TitleRow.IsVisible = true;
            SourceSymbol.IsVisible = Width > 214;
            if (commit && track?.TrackName == previous) ViewModel?.RenameTo(name);
        }

        void SingerButtonClicked(object sender, RoutedEventArgs args) {
            try {
                singerFlyout?.Hide();
                if (ViewModel == null) return;
                var owner = FindWindow(this);
                HeaderContent.ContextMenu?.Close();
                if (owner is Views.MainWindow shell && track != null) {
                    args.Handled = true;
                    _ = shell.ChooseTrackAsync(track);
                    return;
                }
                var anchor = ReferenceEquals(sender, SingerButton) ? SingerButton : OverflowButton;
                singerFlyout = SingerPicker.ShowAt(anchor, owner, ViewModel.Singer, false,
                    singer => ViewModel?.SelectSingerCommand.Execute(singer!).Subscribe(),
                    () => { if (owner is Views.MainWindow main) _ = main.OpenSingersWindowAsync(); },
                    closed => { if (ReferenceEquals(singerFlyout, closed)) singerFlyout = null; });
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
            args.Handled = true;
        }

        void SingerButtonContextRequested(object sender, ContextRequestedEventArgs args) {
            args.Handled = true;
        }

        void OpenSourceMenu(Button source, object sender) {
            source.Tag ??= Resources[source == RendererButton ? "RendererMenuRes" : "PhonemizerMenuRes"];
            if (source.Tag is not ContextMenu menu) return;
            menu.DataContext = ViewModel;
            if (sender is Button button) {
                menu.Open(button);
                return;
            }
            HeaderContent.ContextMenu?.Close();
            Dispatcher.UIThread.Post(() => {
                if (this.IsAttachedToVisualTree()) menu.Open(OverflowButton);
            });
        }

        void PhonemizerButtonClicked(object sender, RoutedEventArgs args) {
            ViewModel?.RefreshPhonemizers();
            OpenSourceMenu(PhonemizerButton, sender);
            args.Handled = true;
        }

        void PhonemizerButtonContextRequested(object sender, ContextRequestedEventArgs args) {
            args.Handled = true;
        }

        void RendererButtonClicked(object sender, RoutedEventArgs args) {
            ViewModel?.RefreshRenderers();
            if (ViewModel?.RenderersMenuItems?.Count > 0) {
                OpenSourceMenu(RendererButton, sender);
            }
            args.Handled = true;
        }

        void RendererButtonContextRequested(object sender, ContextRequestedEventArgs args) {
            args.Handled = true;
        }

        void VolumeFaderPointerPressed(object sender, PointerPressedEventArgs args) {
            if (args.GetCurrentPoint((Visual?)sender).Properties.IsRightButtonPressed && ViewModel != null) {
                ViewModel.Volume = 0;
                args.Handled = true;
            }
        }

        void PanFaderPointerPressed(object sender, PointerPressedEventArgs args) {
            if (args.GetCurrentPoint((Visual?)sender).Properties.IsRightButtonPressed && ViewModel != null) {
                ViewModel.Pan = 0;
                args.Handled = true;
            }
        }

        void VolumeFaderContextRequested(object sender, ContextRequestedEventArgs args) {
            if (ViewModel != null) {
                ViewModel.Volume = 0;
            }
            args.Handled = true;
        }

        void PanFaderContextRequested(object sender, ContextRequestedEventArgs args) {
            if (ViewModel != null) {
                ViewModel.Pan = 0;
            }
            args.Handled = true;
        }

        void TrackSettingsButtonClicked(object sender, RoutedEventArgs args) {
            // Avalonia 12：VisualRoot 是 TopLevelHost 而非 Window——遍历查找宿主窗口
            //（移除 Singer 条件——无歌手/歌手未加载时也要能打开轨道设置）
            if (track == null) {
                return;
            }
            var window = FindWindow(this);
            if (window != null) {
                var dialog = new Views.TrackSettingsDialog(track);
                dialog.ShowDialog(window);
            }
        }

        /// <summary>向上遍历 VisualParent 找宿主 Window（Avalonia 12 的 VisualRoot 是 TopLevelHost）。</summary>
        static Window? FindWindow(Visual? v) {
            while (v != null) {
                if (v is Window w) {
                    return w;
                }
                v = v.GetVisualParent();
            }
            return null;
        }

        void VolumeOrPanTextBoxKeyDown(object sender, KeyEventArgs args) {
            if (args.Key == Key.Enter) {
                FinishVolumeOrPanInput(sender, true);
                args.Handled = true;
            } else if (args.Key == Key.Escape) {
                FinishVolumeOrPanInput(sender, false);
                args.Handled = true;
            }
        }
        void VolumeOrPanTextBoxLostFocus(object sender, RoutedEventArgs args) {
            FinishVolumeOrPanInput(sender, true);
            args.Handled = true;
        }
        void VolumeOrPanSliderValueChanged(object sender, RangeBaseValueChangedEventArgs args) {
            VolumeTextBox.IsVisible = false;
            VolumeTextBox.IsEnabled = false;
            PanTextBox.IsVisible = false;
            PanTextBox.IsEnabled = false;
        }

        void ActivateVolumeOrPanTextBox(TextBox textBox, string text) {
            textBox.Text = text;
            textBox.IsEnabled = true;
            textBox.IsVisible = true;
            textBox.Focus();
            textBox.SelectAll();
        }
        private void FinishVolumeOrPanInput(object sender, bool commit) {
            if (sender is not TextBox { IsVisible: true } field) return;
            // Disabling a focused field raises LostFocus synchronously. Mark
            // the session closed first, so Escape cannot re-enter as a commit.
            field.IsVisible = false;
            field.IsEnabled = false;
            if (!commit || ViewModel == null) return;
            if (field == VolumeTextBox &&
                field.Text == Core.SignalChain.ChannelFader.EditDb(ViewModel.Volume).ToString("0.0")) return;
            if (double.TryParse(field.Text?.Replace('−', '-'), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.CurrentCulture, out var value))
                SetReadout(field == VolumeTextBox ? VolumeReadout : PanReadout, value);
        }

        public void Dispose() {
            FinishRename(false);
            sourceMenu?.Hide();
            EndReadout();
            singerFlyout?.Hide();
            foreach (var thumb in captureThumbs.Values) thumb.PointerCaptureLost -= FaderCaptureLost;
            captureThumbs.Clear();
            symbolSubscription?.Dispose();
            unbinds.ForEach(u => u.Dispose());
            ViewModel?.Dispose();   // W33：连带释放 VM 的 MessageBus 订阅（此前只解绑属性）
            unbinds.Clear();
        }
    }
}
