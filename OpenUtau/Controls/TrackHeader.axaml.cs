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
        private string? volumeReadoutFormat;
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

        public TrackHeader() {
            InitializeComponent();
            ActionRail.Children.Remove(OverflowButton);
            ActionRail.Children.Add(OverflowButton);
            foreach (var slider in new[] { VolumeSlider, PanSlider }) {
                slider.AddHandler(PointerPressedEvent, (_, e) => {
                    if (e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed) ViewModel?.BeginMixGesture();
                }, RoutingStrategies.Tunnel);
                slider.AddHandler(PointerReleasedEvent, (_, _) => ViewModel?.EndMixGesture(),
                    RoutingStrategies.Bubble, handledEventsToo: true);
                slider.AddHandler(PointerCaptureLostEvent, (_, _) => ViewModel?.EndMixGesture(),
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

        void FaderCaptureLost(object? sender, PointerCaptureLostEventArgs args) => ViewModel?.EndMixGesture();

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            singerFlyout?.Hide();
            ViewModel?.EndMixGesture();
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
            unbinds.Add(this.Bind(TrackHeightProperty, canvas.GetObservable(TrackHeaderCanvas.TrackHeightProperty)));
            unbinds.Add(this.Bind(HeightProperty, canvas.GetObservable(TrackHeaderCanvas.TrackHeightProperty)));
            // 宽度跟随轨头列（设计稿 264）：原来写死 300，换列宽后会与编排区对不上
            unbinds.Add(this.Bind(WidthProperty,
                canvas.GetObservable(Visual.BoundsProperty).Select(bounds => bounds.Width)));
            unbinds.Add(this.Bind(OffsetProperty, canvas.WhenAnyValue(x => x.TrackOffset, trackOffset => new Point(0, -trackOffset * TrackHeight))));
            SetPosition();
        }

        private void SetPosition() {
            Canvas.SetLeft(this, 0);
            Canvas.SetTop(this, Offset.Y + (track?.TrackNo ?? 0) * trackHeight);
            if (ViewModel != null) {
                if (layoutHeight == trackHeight && layoutWidth == Width) return;
                layoutHeight = trackHeight;
                layoutWidth = Width;
                // Reflow the existing controls, retaining one renderer and the native fader gestures.
                bool compact = trackHeight < ViewConstants.TrackHeightDelta * 4;
                bool tightWidth = Width < 200;
                ViewModel.IsSingerVisible = trackHeight >= ViewConstants.TrackHeightDelta * 3;
                ViewModel.IsPhonemizerVisible = !compact;
                ViewModel.IsRendererVisible = true;
                ViewModel.IsRendererInline = compact;
                bool shortRow = trackHeight < 105;
                HeaderContent.Margin = new Thickness(compact ? 8 : tightWidth ? 9 : 13, shortRow ? 2 : 5,
                    compact ? 4 : tightWidth ? 6 : 10, shortRow ? 2 : 5);
                ContentRows.RowDefinitions = new RowDefinitions(compact
                    ? (ViewModel.IsSingerVisible ? "18,18,0,18" : "18,0,0,18")
                    : shortRow ? "20,18,20,20" : "24,20,26,22");
                TitleRow.ColumnDefinitions = new ColumnDefinitions(compact ? "16,*,74" : tightWidth ? "20,*,20" : "26,*,24");
                AvatarCard.Width = AvatarCard.Height = shortRow || tightWidth ? 20 : 24;
                TrackNameButton.Height = compact ? 18 : trackHeight < 105 ? 20 : 24;
                TrackNameButton.FontSize = compact ? 11 : 13;
                AvatarCard.IsVisible = !compact;
                RoutingRow.IsVisible = ViewModel.IsSingerVisible;
                ActionsRow.IsVisible = !compact;
                SettingsButton.IsVisible = !compact;
                if (ActionRail.Parent is Panel oldActions && oldActions != (compact ? TitleRow : ActionsRow)) {
                    oldActions.Children.Remove(ActionRail);
                    (compact ? TitleRow : ActionsRow).Children.Add(ActionRail);
                }
                Grid.SetColumn(ActionRail, compact ? 2 : 1);
                double buttonWidth = compact ? 18 : tightWidth ? 20 : 22;
                ActionRail.Spacing = compact ? 0 : tightWidth ? 2 : 4;
                ActionRail.Width = compact ? 74 : buttonWidth * 4 + ActionRail.Spacing * 3;
                foreach (var action in new Control[] { MuteButton, SoloButton, FxButton, OverflowButton, SettingsButton }) {
                    action.Width = compact && action == FxButton ? 20 : buttonWidth;
                    action.Height = compact ? 18 : shortRow ? 20 : 23;
                    action.Margin = default;
                }
                if (RendererButton.Parent is Panel oldRenderer && oldRenderer != (compact ? LevelsRow : RoutingRow)) {
                    oldRenderer.Children.Remove(RendererButton);
                    (compact ? LevelsRow : RoutingRow).Children.Add(RendererButton);
                }
                Grid.SetColumn(RendererButton, compact ? 5 : 2);
                LevelsRow.ColumnDefinitions = new ColumnDefinitions(compact ? "*,26,*,28,4,44" : tightWidth ? "*,38,4,22,26" : "*,48,6,40,28");
                Grid.SetColumn(PanSlider, compact ? 2 : 3);
                Grid.SetColumn(PanReadout, compact ? 3 : 4);
                Grid.SetColumn(PanTextBox, compact ? 3 : 4);
                // Short numeric format frees rail space at the minimum supported width.
                string format = compact ? "{0:0.#}" : tightWidth ? "{0:0.0}" : "{0:0.0} dB";
                if (volumeReadoutFormat != format) {
                    volumeReadoutFormat = format;
                    VolumeReadout.Bind(TextBlock.TextProperty, new Avalonia.Data.Binding(nameof(TrackHeaderViewModel.Volume)) {
                        StringFormat = format
                    });
                }
            }
        }

        void HeaderPointerPressed(object? sender, PointerPressedEventArgs args) {
            if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
                track == null ||
                canvas?.DataContext is not TracksViewModel tracksViewModel) {
                return;
            }
            if (args.KeyModifiers == KeyModifiers.Shift) {
                tracksViewModel.SelectTracksUntil(track);
            } else if (args.KeyModifiers == cmdKey) {
                tracksViewModel.ToggleSelectTrack(track);
            } else {
                tracksViewModel.SelectTrack(track);
            }
        }

        async void AddInstrumentHere(object? sender, RoutedEventArgs args) {
            if (track != null && FindWindow(this) is Views.MainWindow main)
                await main.AddInstrumentOnTrackAsync(track);
        }

        async void EditTrackInstrument(object? sender, RoutedEventArgs args) {
            if (track != null && FindWindow(this) is Views.MainWindow main)
                await main.EditTrackInstrumentAsync(track);
        }

        async void AddSourceClip(object? sender, RoutedEventArgs args) {
            if (track == null || FindWindow(this) is not Views.MainWindow main) return;
            if (ViewModel?.IsInstrumentTrack == true) await main.AddInstrumentOnTrackAsync(track);
            else if (ViewModel?.IsAudioTrack == true) await main.AddAudioOnTrackAsync(track);
        }

        void TrackNameButtonClicked(object sender, RoutedEventArgs args) {
            ViewModel?.Rename();
            args.Handled = true;
        }

        void SingerButtonClicked(object sender, RoutedEventArgs args) {
            try {
                singerFlyout?.Hide();
                if (ViewModel == null) return;
                var owner = FindWindow(this);
                var anchor = ReferenceEquals(sender, SingerButton) ? SingerButton : OverflowButton;
                OverflowButton.Flyout?.Hide();
                var model = new SingerPickerViewModel(ViewModel.Singer);
                var picker = new SingerPicker { DataContext = model,
                    Width = Math.Max(240, Math.Min(400, (owner?.Bounds.Width ?? 440) - 32)),
                    Height = Math.Max(160, Math.Min(480, (owner?.Bounds.Height ?? 560) - 64)),
                };
                var flyout = new Flyout { Content = picker, Placement = PlacementMode.BottomEdgeAlignedLeft };
                flyout.FlyoutPresenterClasses.Add("singerPickerHost");
                singerFlyout = flyout;
                picker.Chosen += singer => {
                    try { ViewModel?.SelectSingerCommand.Execute(singer).Subscribe(); }
                    finally { flyout.Hide(); }
                };
                picker.ClearRequested += () => {
                    try { ViewModel?.SelectSingerCommand.Execute(null!).Subscribe(); }
                    finally { flyout.Hide(); }
                };
                picker.CloseRequested += flyout.Hide;
                picker.ManageRequested += () => {
                    flyout.Hide();
                    if (owner is Views.MainWindow main) _ = main.OpenSingersWindowAsync();
                };
                flyout.Opened += (_, _) => { model.Open(); picker.FocusSearch(); };
                flyout.Closed += (_, _) => {
                    model.Dispose();
                    if (ReferenceEquals(singerFlyout, flyout)) singerFlyout = null;
                    if (this.IsAttachedToVisualTree()) anchor.Focus();
                };
                flyout.ShowAt(anchor);
            } catch (Exception e) {
                DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
            }
            args.Handled = true;
        }

        void SingerButtonContextRequested(object sender, ContextRequestedEventArgs args) {
            args.Handled = true;
        }

        void PhonemizerButtonClicked(object sender, RoutedEventArgs args) {
            ViewModel?.RefreshPhonemizers();
            PhonemizersMenu.Open((Control)sender);
            args.Handled = true;
        }

        void PhonemizerButtonContextRequested(object sender, ContextRequestedEventArgs args) {
            args.Handled = true;
        }

        void RendererButtonClicked(object sender, RoutedEventArgs args) {
            ViewModel?.RefreshRenderers();
            if (ViewModel?.RenderersMenuItems?.Count > 0) {
                RenderersMenu.Open((Control)sender);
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

        void VolumePointerPressed(object sender, PointerPressedEventArgs args) {
            if (args.ClickCount == 2 && ViewModel != null) {
                ActivateVolumeOrPanTextBox(
                    VolumeTextBox, string.Format("{0:0.0}", ViewModel.Volume));
                args.Handled = true;
            }
        }
        void PanPointerPressed(object sender, PointerPressedEventArgs args) {
            if (args.ClickCount == 2 && ViewModel != null) {
                ActivateVolumeOrPanTextBox(
                    PanTextBox, string.Format("{0:0}", ViewModel.Pan));
                args.Handled = true;
            }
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
            if (sender == VolumeTextBox) {
                if (!VolumeTextBox.IsVisible) {
                    return; // Avoid double commit.
                }
                VolumeTextBox.IsVisible = false;
                VolumeTextBox.IsEnabled = false;
                if (commit && double.TryParse(VolumeTextBox.Text, out var volume) && ViewModel != null) {
                    ViewModel.Volume = Math.Clamp(volume, VolumeSlider.Minimum, VolumeSlider.Maximum);
                }
            } else {
                if (!PanTextBox.IsVisible) {
                    return; // Avoid double commit.
                }
                PanTextBox.IsVisible = false;
                PanTextBox.IsEnabled = false;
                if (commit && double.TryParse(PanTextBox.Text, out var pan) && ViewModel != null) {
                    ViewModel.Pan = Math.Clamp(pan, PanSlider.Minimum, PanSlider.Maximum);
                }
            }
        }

        public void Dispose() {
            singerFlyout?.Hide();
            foreach (var thumb in captureThumbs.Values) thumb.PointerCaptureLost -= FaderCaptureLost;
            captureThumbs.Clear();
            unbinds.ForEach(u => u.Dispose());
            ViewModel?.Dispose();   // W33：连带释放 VM 的 MessageBus 订阅（此前只解绑属性）
            unbinds.Clear();
        }
    }
}
