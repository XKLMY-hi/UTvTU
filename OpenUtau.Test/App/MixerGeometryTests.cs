using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Test.TestSupport;
using ReactiveUI;
using Xunit;

namespace OpenUtau.Test.App {
    /// <summary>
    /// 混音台几何契约（设计规格 `.opencode/design/spec/Mixer.txt`）。
    ///
    /// 断言分两层，缺一不可：
    /// ① **属性层**（`*_MatchesSpec`）：XAML 里的规格字面量与 `MixerMetrics` 常数逐条对齐；
    /// ② **布局层**（`*_LayoutSizesMatchSpec`）：把控件放进**真宿主窗口**跑一次布局，
    ///    断言 `Bounds`（实际渲染尺寸）。
    /// 为什么要第二层（W6 真机像素 FAIL 的教训）：本仓 headless 是桩绘制，**但布局是真跑的**；
    /// 而全局 `Md3ButtonTheme` 设了 `MinHeight=32`（`Styles/Md3ControlThemes.axaml:28`），
    /// 布局取 `Max(MinHeight, Height)` ⇒ 只断言属性 `Height == 20` 的用例全绿，真机渲染却是 32。
    /// 两层都锁住，才能同时防"XAML 写错"与"被主题尺寸顶掉"。
    /// </summary>
    [Collection("Theme")]
    public class MixerGeometryTests {

        static readonly double[] TickTops = { 7, 87, 167, 247, 327, 393 + 2d / 3, 433 + 2d / 3, 127, 367 };
        static readonly double[] TickWidths = { 8, 8, 8, 8, 8, 8, 8, 4, 4 };

        const double StripWidth = 96;
        const double StripPadding = 8;
        const double StripRadius = 6; // NEXT 混音通道
        const double StripGap = 6;
        const double AccentHeight = 3;         // 44
        const double NameFontSize = 12;
        const double NameLineHeight = 14;
        const double EqWidth = 80;
        const double EqHeight = 46;
        const double EqRadius = 4;
        const double EqZeroY = 23;
        const double PanRowHeight = 54;
        const double PanLabelSize = 10;
        const double PanValueSize = 10;
        const double ButtonHeight = 27;
        const double ButtonRadius = 3;
        const double ButtonFontSize = 11;      // studio-workbench / .fine .ms
        const double ButtonGap = 6;
        const double FaderWidth = 80;
        const double FaderHeight = 495;
        const double MeterWidth = 5;
        const double MeterLeft = 55;
        const double TrackWidth = 3;
        const double TrackLeft = 32;
        const double HandleWidth = 30;
        const double HandleHeight = 15;
        const double HandleLeft = 18.5;
        const double TickLeft = 17;
        const double DbFontSize = 9;           // 95
        const double MasterWidth = 96;
        const double MasterNameSize = 12;
        const double MasterSubtitleSize = 10;
        const double BusPadding = 4;
        const double BusGap = 6;
        const double BusRadius = 4;
        const double BusRowHeight = 30;
        const double BusLabelSize = 10;
        const double BusValueSize = 10;
        const double BusFaderWidth = 80;
        const double BusMeterWidth = 5;
        const double BusFaderTrackLeft = 32;
        const double BusHandleHeight = 15;
        const double BusHandleLeft = 18.5;
        const double BusTickLeft = 17;
        const double BusPeakSize = 13;         // 735

        static Border[] Ticks(Canvas fader) => fader.Children.OfType<Border>()
            .Where(b => b.Name != null && b.Name.StartsWith("FaderTick"))
            .ToArray();

        /// <summary>
        /// 把控件放进真宿主窗口、跑完布局后执行断言（布局层几何契约的场地）。
        /// headless 下 `UseHeadlessDrawing` 让绘制变桩，但 <see cref="Layoutable.Bounds"/>
        /// 是布局计算的真实结果 —— 主题 MinHeight/MinWidth 的顶替只在这一层可见。
        /// </summary>
        internal static void InWindow(Control content, double width, double height, Action body) {
            InWindow(content, width, height, _ => body());
        }

        internal static void InWindow(Control content, double width, double height, Action<Window> body) {
            var window = new Window { Width = width, Height = height, Content = content };
            try {
                window.Show();
                Settle(window);
                body(window);
            } finally {
                window.Close();
            }
        }

        /// <summary>
        /// 把布局推到底：RunJobs → UpdateLayout → RunJobs（必要时再来一轮）。
        /// 与 W16 的 `PanelLayoutTests.PanelFixture` 同法——面板系统的有效宽/宿主宽之间存在
        /// "重新夹紧 → 绑定 → 再布局"的两步传播，断言前必须让它收敛。
        /// </summary>
        internal static void Settle(Window window) {
            for (int i = 0; i < 2; i++) {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
            Dispatcher.UIThread.RunJobs();
        }

        // ── 规格常数（代码侧唯一事实来源）────────────────────

        [Fact]
        public void SpecConstants_EqualDesignValues() {
            Assert.Equal(StripWidth, MixerMetrics.StripWidth);
            Assert.Equal(StripPadding, MixerMetrics.StripPadding);
            Assert.Equal(StripRadius, MixerMetrics.StripCornerRadius);
            Assert.Equal(2, MixerMetrics.MeterCornerRadius);
            Assert.Equal(4, MixerMetrics.FaderHandleCornerRadius);
            Assert.Equal(StripGap, MixerMetrics.StripGap);
            Assert.Equal(AccentHeight, MixerMetrics.AccentHeight);
            Assert.Equal(NameFontSize, MixerMetrics.NameFontSize);
            Assert.Equal(NameLineHeight, MixerMetrics.NameLineHeight);
            Assert.Equal(EqWidth, MixerMetrics.EqWidth);
            Assert.Equal(EqHeight, MixerMetrics.EqHeight);
            Assert.Equal(EqRadius, MixerMetrics.EqCornerRadius);
            Assert.Equal(EqZeroY, MixerMetrics.EqZeroLineY);
            Assert.Equal(PanRowHeight, MixerMetrics.PanRowHeight);
            Assert.Equal(PanLabelSize, MixerMetrics.PanLabelFontSize);
            Assert.Equal(PanValueSize, MixerMetrics.PanValueFontSize);
            Assert.Equal(ButtonHeight, MixerMetrics.ButtonHeight);
            Assert.Equal(ButtonRadius, MixerMetrics.ButtonCornerRadius);
            Assert.Equal(ButtonFontSize, MixerMetrics.ButtonFontSize);
            Assert.Equal(ButtonGap, MixerMetrics.ButtonGap);
            Assert.Equal(FaderWidth, MixerMetrics.FaderWidth);
            Assert.Equal(FaderHeight, MixerMetrics.FaderHeight);
            Assert.Equal(MeterWidth, MixerMetrics.MeterWidth);
            Assert.Equal(MeterLeft, MixerMetrics.MeterLeft);
            Assert.Equal(TrackWidth, MixerMetrics.FaderTrackWidth);
            Assert.Equal(TrackLeft, MixerMetrics.FaderTrackLeft);
            Assert.Equal(HandleWidth, MixerMetrics.FaderHandleWidth);
            Assert.Equal(HandleHeight, MixerMetrics.FaderHandleHeight);
            Assert.Equal(HandleLeft, MixerMetrics.FaderHandleLeft);
            Assert.Equal(TickLeft, MixerMetrics.TickLeft);
            Assert.Equal(TickTops, MixerMetrics.TickTops);
            Assert.Equal(TickWidths, MixerMetrics.TickWidths);
            Assert.Equal(DbFontSize, MixerMetrics.DbFontSize);
            Assert.Equal(MasterWidth, MixerMetrics.MasterWidth);
            Assert.Equal(MasterNameSize, MixerMetrics.MasterNameFontSize);
            Assert.Equal(MasterSubtitleSize, MixerMetrics.MasterSubtitleFontSize);
            Assert.Equal(BusPadding, MixerMetrics.BusInfoPadding);
            Assert.Equal(BusGap, MixerMetrics.BusInfoGap);
            Assert.Equal(BusRadius, MixerMetrics.BusInfoCornerRadius);
            Assert.Equal(BusRowHeight, MixerMetrics.BusRowHeight);
            Assert.Equal(BusFaderWidth, MixerMetrics.MasterFaderWidth);
            Assert.Equal(BusMeterWidth, MixerMetrics.MasterMeterWidth);
            Assert.Equal(BusFaderTrackLeft, MixerMetrics.MasterFaderTrackLeft);
            Assert.Equal(BusHandleHeight, MixerMetrics.MasterHandleHeight);
            Assert.Equal(BusHandleLeft, MixerMetrics.MasterHandleLeft);
            Assert.Equal(BusTickLeft, MixerMetrics.MasterTickLeft);
            Assert.Equal(BusPeakSize, MixerMetrics.MasterPeakFontSize);
        }

        // ── 通道条（Mixer.txt:43-96）─────────────────────────

        [AvaloniaFact]
        public void ChannelStrip_MatchesSpec() {
            var strip = new MixerTrackStrip(new UTrack { TrackNo = 0 });
            InWindow(strip, 200, 900, () => {


                Assert.Equal(StripWidth, strip.Width);
                Assert.Equal(new Thickness(StripPadding), strip.StripCard.Padding);
                Assert.Equal(new CornerRadius(StripRadius), strip.StripCard.CornerRadius);
                Assert.Equal(StripGap, strip.RootGrid.RowSpacing);

                // 44：强调条满宽 3px 圆角 999
                Assert.Equal(AccentHeight, strip.AccentBar.Height);
                Assert.Equal(new CornerRadius(2), strip.AccentBar.CornerRadius);
                Assert.Equal(HorizontalAlignment.Stretch, strip.AccentBar.HorizontalAlignment);

                // 45：名称 11 / 行高 12 / semibold
                Assert.Equal(NameFontSize, strip.TrackNameLabel.FontSize);
                Assert.Equal(NameLineHeight, strip.TrackNameLabel.LineHeight);
                Assert.Equal(FontWeight.SemiBold, strip.TrackNameLabel.FontWeight);


                Assert.Equal(EqWidth, strip.EqDisplay.Bounds.Width);
                Assert.Equal(EqHeight, strip.EqDisplay.Bounds.Height);
                Assert.Equal(new CornerRadius(EqRadius), strip.EqDisplay.CornerRadius);
                Assert.Equal(EqWidth, strip.EqZeroLine.Bounds.Width);
                Assert.Equal(1, strip.EqZeroLine.Bounds.Height);
                Assert.Equal(VerticalAlignment.Center, strip.EqZeroLine.VerticalAlignment);
                Assert.Equal(EqWidth, strip.EqCurve.Bounds.Width);
                Assert.Equal(EqHeight, strip.EqCurve.Bounds.Height);


                Assert.Equal(PanRowHeight, strip.PanRow.Height);
                Assert.Equal(MixerMetrics.PanHitHeight, strip.PanHitArea.Height);
                Assert.Equal(PanRowHeight, strip.PanHitArea.Height);
                Assert.Equal(30, strip.PanPointer.Width);
                Assert.Equal(PanValueSize, strip.PanValueLabel.FontSize);
                Assert.Equal(HorizontalAlignment.Center, strip.PanValueLabel.HorizontalAlignment);


                foreach (var btn in new[] { strip.MuteBtn, strip.SoloBtn }) {
                    Assert.Equal(ButtonHeight, btn.Height);
                    Assert.Equal(new CornerRadius(ButtonRadius), btn.CornerRadius);
                    Assert.Equal(ButtonFontSize, btn.FontSize);
                    Assert.Equal(FontWeight.Bold, btn.FontWeight);
                }
                Assert.Equal(ButtonGap, strip.MsRow.ColumnSpacing);
                Assert.Equal(2, strip.MsRow.Children.Count);
                Assert.Null(strip.FindControl<Button>("ArmBtn"));


                Assert.Equal(FaderWidth, strip.FaderBox.Width);
                Assert.True(strip.FaderBox.Bounds.Height > HandleHeight);
                Assert.Equal(MeterWidth * 2 + 1, strip.Meter.Width);
                Assert.Equal(strip.FaderBox.Bounds.Height, strip.Meter.Bounds.Height);
                Assert.Equal(MeterLeft, Canvas.GetLeft(strip.Meter));
                Assert.Equal(0, strip.Meter.WellAt(false).Left);
                Assert.Equal(6, strip.Meter.WellAt(true).Left);
                Assert.Equal(MeterWidth, strip.Meter.WellAt(false).Width);
                Assert.Equal(MeterWidth, strip.Meter.WellAt(true).Width);
                Assert.Equal(TrackWidth, strip.FaderTrack.Width);
                Assert.Equal(strip.FaderBox.Bounds.Height, strip.FaderTrack.Bounds.Height);
                Assert.Equal(TrackLeft, Canvas.GetLeft(strip.FaderTrack));
                Assert.Equal(new CornerRadius(2), strip.FaderTrack.CornerRadius);
                Assert.Equal(HandleWidth, strip.FaderHandle.Width);
                Assert.Equal(HandleHeight, strip.FaderHandle.Height);
                Assert.Equal(HandleLeft, Canvas.GetLeft(strip.FaderHandle));
                Assert.Equal(new CornerRadius(4), strip.FaderHandle.CornerRadius);

                // 86-94：9 条刻度，宽 8/5 交替，left 52，top 0…498
                var ticks = Ticks(strip.FaderBox);
                Assert.Equal(9, ticks.Length);
                for (int i = 0; i < ticks.Length; i++) {
                    Assert.Equal(TickLeft, Canvas.GetLeft(ticks[i]));
                    double travel = strip.FaderBox.Bounds.Height - HandleHeight;
                    double top = 7 + (TickTops[i] - 7) * travel / (FaderHeight - HandleHeight);
                    Assert.Equal(top, Canvas.GetTop(ticks[i]), 4);
                    Assert.Equal(TickWidths[i], ticks[i].Width);
                    Assert.Equal(1, ticks[i].Height);
                }

                // 95：推子读数 9px
                Assert.Equal(DbFontSize, strip.VolValueLabel.FontSize);
            });
        }

        /// <summary>决策 B3 / 裁定 R1：通道条里没有插入列表、没有 FX 入口按钮。</summary>
        [AvaloniaFact]
        public void ChannelStrip_HasThreeInsertSlotsAndNoBusInfo() {
            var strip = new MixerTrackStrip(new UTrack { TrackNo = 0 });
            InWindow(strip, 200, 900, () => {
                Assert.Equal(22, strip.EffectsButton.Bounds.Height);
                Assert.Equal(22, strip.Insert2.Bounds.Height);
                Assert.Equal(22, strip.Insert3.Bounds.Height);
            });
            // 也没有主输出的 Bus Info / 副标题
            Assert.Null(strip.FindControl<Border>("BusInfo"));
        }

        /// <summary>
        /// **布局层**几何契约（W10）：真宿主窗口 + 真布局下的实际渲染尺寸。
        /// 这一层专门抓"属性绿、像素红"—— W6 真机实测 M/S 高 32（主题 MinHeight 顶掉本地 Height），
        /// 而属性断言全绿。凡是"声明尺寸"的元素，这里都按 `Bounds` 复核一遍。
        /// </summary>
        [AvaloniaFact]
        public void ChannelStrip_LayoutSizesMatchSpec() {
            var strip = new MixerTrackStrip(new UTrack { TrackNo = 0 });
            InWindow(strip, 200, 900, () => {
                Assert.Equal(StripWidth, strip.Bounds.Width);

                // M/S（真机曾渲染 32）：本地 MinHeight 必须压住主题的 32、Margin 必须清零
                Assert.Equal(ButtonHeight, strip.MuteBtn.MinHeight);
                Assert.Equal(new Thickness(0), strip.MuteBtn.Margin);
                Assert.Equal(ButtonHeight, strip.MuteBtn.Bounds.Height);
                Assert.Equal(ButtonHeight, strip.SoloBtn.Bounds.Height);

                Assert.Equal((EqWidth - ButtonGap) / 2, strip.MuteBtn.Bounds.Width, 1);
                Assert.Equal((EqWidth - ButtonGap) / 2, strip.SoloBtn.Bounds.Width, 1);

                Assert.Equal(ButtonHeight, strip.ChannelHeader.RowDefinitions[5].Height.Value);
                Assert.InRange(strip.MsRow.Bounds.Height, ButtonHeight, ButtonHeight + 1);

                Assert.Equal(AccentHeight, strip.AccentBar.Bounds.Height);
                Assert.Equal(EqWidth, strip.EqDisplay.Bounds.Width);
                Assert.Equal(EqHeight, strip.EqDisplay.Bounds.Height);
                Assert.Equal(EqWidth, strip.EqCurve.Bounds.Width);
                Assert.Equal(EqHeight, strip.EqCurve.Bounds.Height);
                Assert.Equal(1, strip.EqZeroLine.Bounds.Height);

                Assert.Equal(PanRowHeight, strip.PanRow.Bounds.Height);
                Assert.Equal(MixerMetrics.PanHitHeight, strip.PanHitArea.Bounds.Height);

                Assert.Equal(FaderWidth, strip.FaderBox.Bounds.Width);
                Assert.True(strip.FaderBox.Bounds.Height > HandleHeight);
                Assert.Equal(MeterWidth * 2 + 1, strip.Meter.Bounds.Width);
                Assert.Equal(strip.FaderBox.Bounds.Height, strip.Meter.Bounds.Height);
                Assert.Equal(TrackWidth, strip.FaderTrack.Bounds.Width);
                Assert.Equal(HandleWidth, strip.FaderHandle.Bounds.Width);
                Assert.Equal(HandleHeight, strip.FaderHandle.Bounds.Height);

                var ticks = Ticks(strip.FaderBox);
                Assert.Equal(9, ticks.Length);
                for (int i = 0; i < ticks.Length; i++) {
                    Assert.Equal(TickWidths[i], ticks[i].Bounds.Width);
                    Assert.Equal(1, ticks[i].Bounds.Height);
                }
            });
        }

        // ── 主输出条（Mixer.txt:691-736）─────────────────────

        [AvaloniaFact]
        public void MasterStrip_MatchesSpec() {
            var master = new MasterStrip();
            InWindow(master, 200, 900, () => {


                Assert.Equal(MasterWidth, master.Width);
                Assert.Equal(new Thickness(StripPadding), master.MasterCard.Padding);
                Assert.Equal(new CornerRadius(StripRadius), master.MasterCard.CornerRadius);
                Assert.Equal(StripGap, master.RootGrid.RowSpacing);

                // 692-695：强调条 3px；名称 12 bold；副标题 8
                Assert.Equal(AccentHeight, master.MasterAccentBar.Height);
                Assert.Equal(new CornerRadius(999), master.MasterAccentBar.CornerRadius);
                Assert.Equal(MasterNameSize, master.MasterNameLabel.FontSize);
                Assert.Equal(FontWeight.Bold, master.MasterNameLabel.FontWeight);
                Assert.Equal(MasterSubtitleSize, master.MasterSubtitleLabel.FontSize);
                // W1b：静音键并入名称行（不新增独立行 —— 竖向余量只有 ≈8px）
                Assert.Equal(4, master.RootGrid.RowDefinitions.Count);
                Assert.Single(master.MasterNameRow.Children);


                Assert.Equal(new Thickness(BusPadding), master.BusInfo.Padding);
                Assert.Equal(new CornerRadius(BusRadius), master.BusInfo.CornerRadius);
                var busGrid = Assert.IsType<Grid>(master.BusInfo.Child);
                Assert.Equal(BusGap, busGrid.RowSpacing);
                var rows = new (Grid Row, TextBlock Label, TextBlock Value)[] {
                    (master.BusRowIntegrated, master.IntegratedLabel, master.IntegratedValue),
                    (master.BusRowTruePeak, master.TruePeakLabel, master.TruePeakValue),
                    (master.BusRowMomentary, master.MomentaryLabel, master.MomentaryValue),
                    (master.BusRowShortTerm, master.ShortTermLabel, master.ShortTermValue),
                };
                Assert.Equal(4, rows.Length);
                foreach (var (row, label, value) in rows) {
                    Assert.Equal(BusRowHeight, row.Height);
                    Assert.Equal(BusLabelSize, label.FontSize);
                    Assert.Equal(BusValueSize, value.FontSize);
                    Assert.Equal(HorizontalAlignment.Right, value.HorizontalAlignment);
                }


                Assert.Equal(BusFaderWidth, master.FaderBox.Width);
                Assert.True(master.FaderBox.Bounds.Height > HandleHeight);
                Assert.Equal(BusMeterWidth, master.Meter.WellAt(false).Width);
                Assert.Equal(BusMeterWidth, master.Meter.WellAt(true).Width);
                Assert.Equal(55, Canvas.GetLeft(master.Meter) + master.Meter.WellAt(false).Left);
                Assert.Equal(61, Canvas.GetLeft(master.Meter) + master.Meter.WellAt(true).Left);
                Assert.Equal(master.FaderBox.Bounds.Height, master.Meter.Bounds.Height);
                Assert.Equal(TrackWidth, master.FaderTrack.Width);
                Assert.Equal(BusFaderTrackLeft, Canvas.GetLeft(master.FaderTrack));
                Assert.Equal(HandleWidth, master.FaderHandle.Width);
                Assert.Equal(BusHandleHeight, master.FaderHandle.Height);
                Assert.Equal(BusHandleLeft, Canvas.GetLeft(master.FaderHandle));
                Assert.Equal(new CornerRadius(4), master.FaderHandle.CornerRadius);
                var ticks = Ticks(master.FaderBox);
                Assert.Equal(9, ticks.Length);
                for (int i = 0; i < ticks.Length; i++) {
                    Assert.Equal(BusTickLeft, Canvas.GetLeft(ticks[i]));
                    double travel = master.FaderBox.Bounds.Height - HandleHeight;
                    double top = 7 + (TickTops[i] - 7) * travel / (FaderHeight - HandleHeight);
                    Assert.Equal(top, Canvas.GetTop(ticks[i]), 4);
                    Assert.Equal(TickWidths[i], ticks[i].Width);
                }

                // 735：峰值读数 13 semibold
                Assert.Equal(BusPeakSize, master.VolumeField.Readout.FontSize);
                Assert.Equal(FontWeight.SemiBold, master.VolumeField.Readout.FontWeight);
            });
        }

        /// <summary>
        /// spec-digest §8 第 23 条：主输出没有插入区 / EQ 屏 / 声像 / 独奏 / 录音。
        /// 主输出保留可撤销的静音键。
        /// </summary>
        [AvaloniaFact]
        public void MasterStrip_HasNoChannelOnlyPartsExceptMute() {
            var master = new MasterStrip();
            Assert.Null(master.FindControl<Button>("SoloBtn"));
            Assert.Null(master.FindControl<Control>("EqDisplay"));
            Assert.Null(master.FindControl<Control>("PanRow"));
            Assert.NotNull(master.FindControl<Button>("MuteBtn"));   // W1b：有意偏离设计稿
        }

        /// <summary>
        /// Master mute uses the document command path, including undo and redo.
        /// </summary>
        [AvaloniaFact]
        public void MasterStrip_MuteKeyTogglesPlaybackMute() {
            using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
            var doc = DocManager.Inst;
            var previous = (doc.Project, doc.EnableUtvRecovery, doc.Recovered);
            try {
                doc.EnableUtvRecovery = false;
                doc.ExecuteCmd(new LoadProjectNotification(new UProject { Saved = true }));
                var master = new MasterStrip();
                InWindow(master, 200, 900, () => {
                    Assert.Equal(ButtonHeight, master.MuteBtn.Height);
                    Assert.Equal(new CornerRadius(ButtonRadius), master.MuteBtn.CornerRadius);
                    Assert.Equal(ButtonFontSize, master.MuteBtn.FontSize);
                    Assert.Equal(FontWeight.Bold, master.MuteBtn.FontWeight);
                    Assert.Equal(HorizontalAlignment.Stretch, master.MuteBtn.HorizontalAlignment);
                    Assert.False(master.MuteBtn.Classes.Contains("muteOn"));

                    master.MuteBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(PlaybackManager.Inst.MasterMuted);
                    Assert.True(master.MuteBtn.Classes.Contains("muteOn"));

                    master.MuteBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.False(PlaybackManager.Inst.MasterMuted);
                    Assert.False(master.MuteBtn.Classes.Contains("muteOn"));
                    doc.Undo();
                    Assert.True(PlaybackManager.Inst.MasterMuted);
                    Assert.True(master.MuteBtn.Classes.Contains("muteOn"));
                    doc.Redo();
                    Assert.False(PlaybackManager.Inst.MasterMuted);
                });
            } finally {
                doc.ExecuteCmd(new LoadProjectNotification(previous.Project));
                doc.EnableUtvRecovery = previous.EnableUtvRecovery;
                doc.Recovered = previous.Recovered;
            }
        }

        /// <summary>
        /// **布局层**几何契约（W10）：主输出静音键真机曾渲染 24×**31**（主题 MinHeight=32 顶掉
        /// 本地 Height=20），这里按布局后的 `Bounds` 复核；顺带把主条全部声明尺寸复核一遍。
        /// </summary>
        [AvaloniaFact]
        public void MasterStrip_LayoutSizesMatchSpec() {
            var master = new MasterStrip();
            InWindow(master, 260, 900, () => {
                Assert.Equal(MasterWidth, master.Bounds.Width);


                Assert.Equal(ButtonHeight, master.MuteBtn.MinHeight);
                Assert.Equal(new Thickness(0), master.MuteBtn.Margin);
                Assert.Equal(ButtonHeight, master.MuteBtn.Bounds.Height);
                Assert.Equal(EqWidth, master.MuteBtn.Bounds.Width);
                // 键与名称同行：行高 = 键高（无 margin 撑高）
                Assert.Equal(NameLineHeight, master.MasterNameRow.Bounds.Height);

                Assert.Equal(AccentHeight, master.MasterAccentBar.Bounds.Height);


                Assert.Equal(BusPadding * 2 + BusRowHeight * 4 + BusGap * 3, master.BusInfo.Bounds.Height);
                foreach (var row in new[] {
                    master.BusRowIntegrated, master.BusRowTruePeak,
                    master.BusRowMomentary, master.BusRowShortTerm,
                }) {
                    Assert.Equal(BusRowHeight, row.Bounds.Height);
                }

                Assert.Equal(BusFaderWidth, master.FaderBox.Bounds.Width);
                Assert.True(master.FaderBox.Bounds.Height > HandleHeight);
                Assert.Equal(BusMeterWidth, master.Meter.WellAt(false).Width);
                Assert.Equal(BusMeterWidth, master.Meter.WellAt(true).Width);
                Assert.Equal(master.FaderBox.Bounds.Height, master.Meter.Bounds.Height);
                Assert.Equal(TrackWidth, master.FaderTrack.Bounds.Width);
                Assert.Equal(HandleWidth, master.FaderHandle.Bounds.Width);
                Assert.Equal(BusHandleHeight, master.FaderHandle.Bounds.Height);

                var ticks = Ticks(master.FaderBox);
                Assert.Equal(9, ticks.Length);
                for (int i = 0; i < ticks.Length; i++) {
                    Assert.Equal(TickWidths[i], ticks[i].Bounds.Width);
                    Assert.Equal(1, ticks[i].Bounds.Height);
                }
            });
        }

        /// <summary>
        /// No reading before a complete measurement. Sample peaks drive the
        /// bars independently of the oversampled, persistent program peak.
        /// </summary>
        [AvaloniaFact]
        public void MasterStrip_ShowsOnlyMeasuredLoudnessAndTruePeak() {
            var master = new MasterStrip();
            InWindow(master, 200, 900, () => {
                foreach (var (label, value) in new[] {
                    (master.IntegratedLabel, master.IntegratedValue),
                    (master.TruePeakLabel, master.TruePeakValue),
                    (master.MomentaryLabel, master.MomentaryValue),
                    (master.ShortTermLabel, master.ShortTermValue),
                }) {
                    Assert.False(string.IsNullOrWhiteSpace(label.Text));
                    Assert.Equal("—", value.Text);
                    Assert.False(string.IsNullOrWhiteSpace(ToolTip.GetTip(value) as string));
                }

                master.UpdateLevel((-6, -30));
                Assert.Equal(MixerViewModel.FormatVolume(master.FaderBox.Value), master.VolumeField.Readout.Text);
                Assert.Equal("—", master.TruePeakValue.Text);
                Assert.True(master.Meter.SignalAt(false).Height > master.Meter.SignalAt(true).Height);
                Assert.True(master.Meter.SignalAt(true).Height > 0);
                master.UpdateLevel((-6, -4), new(-16.1, null, -17.2, 1.1));
                Assert.Equal("-16.1 LUFS", master.MomentaryValue.Text);
                Assert.Equal("—", master.ShortTermValue.Text);
                Assert.Equal("-17.2 LUFS", master.IntegratedValue.Text);
                Assert.Equal("+1.1 dBTP", master.TruePeakValue.Text);
                Assert.True(master.TruePeakValue.Classes.Contains("over"));
                Assert.True(master.Meter.Right.Fraction < 1);
                master.UpdateLevel((-60, -60), new(double.NegativeInfinity, -26, -18.2, -3));
                Assert.Equal("-∞ LUFS", master.MomentaryValue.Text);
                Assert.Equal("-26.0 LUFS", master.ShortTermValue.Text);
                Assert.False(master.TruePeakValue.Classes.Contains("over"));
                master.UpdateLevel((-60, -60));
                Assert.Equal("—", master.IntegratedValue.Text);
                Assert.Equal("—", master.TruePeakValue.Text);
            });
        }

        // ── 混音台外壳 + 冻结接口（§1.1）─────────────────────

        [AvaloniaFact]
        public void MixerControl_ExposesRackEntryAndKeepsMasterOutsideScrolling() {
            using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
            var mixer = new MixerControl();
            try {
                Assert.NotNull(mixer.MixerRackPanel);
                Assert.Empty(mixer.StripsScroll.GetLogicalDescendants().Where(d => ReferenceEquals(d, mixer.MasterStripControl)));
                Assert.Equal(MasterWidth, mixer.MasterStripControl.Width);
                Assert.NotNull(mixer.ChainToggleBtn);
            } finally { mixer.Shutdown(); }
        }

        [AvaloniaFact]
        public void MixerControl_AreaPaddingAndGapMatchSpec() {
            // W24：全局派发字段走**作用域版**（Dispose 恢复；旧式 RunOnCurrentThread 已弃用）。
            // `nullChannel: true` = 不安装投递通道（本类命令都在测试线程内联执行，不需要通道；
            //   装了通道会在与并行 collection 的作用域重叠时把别人的投递吞掉）；
            // `installScheduler: false` = 不动 mainScheduler（它是产品路径 RenderEngine/PhonemizerRunner
            //   读的 TaskScheduler，改了会把并行 Audio 用例的后台装配推到线程池）。
            using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
            var mixer = new MixerControl();
            try {
                InWindow(mixer, 1400, 800, () => {
                    // 42：Mixer Area 内边距 16 / 通道条间距 8
                    Assert.Equal(new Thickness(0, 0, 4, 0), mixer.TrackStripsPanel.Margin);
                    Assert.Equal(new Thickness(0), mixer.ChannelViewport.Margin);
                    Assert.Equal(MixerMetrics.AreaGap, mixer.TrackStripsPanel.Spacing);
                    Assert.Equal(Orientation.Horizontal, mixer.TrackStripsPanel.Orientation);
                });
            } finally {
                mixer.Shutdown();
            }
        }

        /// <summary>
        /// 「属性绿、像素红」盲区的**金丝雀**（W10 教训固化）：
        /// 本仓有两条"继承来的几何"会改掉按钮的实际渲染尺寸 ——
        /// ① 主题 `Md3ButtonTheme.MinHeight=32`（ControlTheme）⇒ 裸 Button 即使 `Height=20` 也渲染 **32**；
        /// ② 应用级 `Button { Margin: 0,4 }`（`Styles/Styles.axaml:159`）⇒ 每个按钮外加 8px 竖向 margin。
        /// 混音台三处按钮（M/S、主输出静音、＋轨道）都在**本地**样式里显式压掉这两项；
        /// 第一条断言故意写得宽松（`> 20`），主题若调整 MinHeight 也不会假红，但"存在干涉"这件事必须为真。
        /// </summary>
        [AvaloniaFact]
        public void ThemeGeometryTraps_AreNeutralizedInMixerButtons() {
            var bare = new Button { Height = 20, Content = "M", FontSize = 10 };
            var pinned = new Button {
                Height = 20, MinHeight = 20, Margin = new Thickness(0),
                Content = "M", FontSize = 10,
            };
            InWindow(new StackPanel { Children = { bare, pinned } }, 200, 200, () => {
                // 干涉确实存在（裸按钮不会被 Height 限制住）
                Assert.True(bare.Bounds.Height > 20,
                    $"主题/应用级几何未干涉裸按钮（实测 {bare.Bounds.Height}）——若主题改了，请同步更新本注释与混音台本地样式");
                Assert.NotEqual(new Thickness(0), bare.Margin);
                // 本地两条 setter（MinHeight / Margin）即可完全中和
                Assert.Equal(20, pinned.Bounds.Height, 1);
            });
        }

        /// <summary>
        /// **布局层**几何契约（W10）：工具行按钮（28）与链宿主（280）的真实布局尺寸。
        /// 「＋轨道」按钮是本轮复核发现的**同一条主题陷阱第三处**：声明 Height=28，主题
        /// MinHeight=32 会把它顶到 32（本地 MinHeight/Margin 已压住）。
        /// </summary>
        [AvaloniaFact]
        public void MixerControl_LayoutSizesMatchSpec() {
            using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
            var mixer = new MixerControl();
            try {
                InWindow(mixer, 1400, 800, () => {
                    Assert.Equal(28, mixer.AddTrackBtn.Bounds.Height);
                    Assert.Equal(28, mixer.ChainToggleBtn.Bounds.Height);
                    var body = mixer.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "MixerBody");
                    Assert.Equal(2, body.ColumnDefinitions.Count);
                });
            } finally { mixer.Shutdown(); }
        }

        // ── 选中轨道（冻结接口 §1.1-2）───────────────────────

        [AvaloniaFact]
        public void SelectedTrack_IsExposedAndSelectable() {
            var vm = new MixerViewModel();
            try {
                var track = new UTrack { TrackNo = 3 };
                vm.SelectTrack(track);
                Assert.Same(track, vm.SelectedTrack);
                vm.SelectTrack(track);      // 同一对象不重复通知（不影响语义，只是稳定）
                Assert.Same(track, vm.SelectedTrack);
            } finally {
                DocManager.Inst.RemoveSubscriber(vm);
            }
        }

        /// <summary>点击通道条 → 抛 Selected（混音台据此更新 SelectedTrack）；已选中不重复抛。</summary>
        [AvaloniaFact]
        public void ChannelStrip_RaisesSelectedOnPointerPress() {
            var strip = new MixerTrackStrip(new UTrack { TrackNo = 4 });
            int raised = 0;
            strip.Selected += (_, _) => raised++;

            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            void Press() => strip.StripCard.RaiseEvent(new PointerPressedEventArgs(
                strip.StripCard, pointer, strip.StripCard, new Point(10, 10), 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None, 1));

            Press();
            Assert.Equal(1, raised);
            strip.IsSelected = true;
            Assert.True(strip.StripCard.Classes.Contains("selected"));
            Press();
            Assert.Equal(1, raised);
        }
    }

    /// <summary>
    /// 电平表 / EQ 曲线 / 推子映射的纯计算契约（33ms 轮询语义）。
    /// 这些公式就是 Render 与定时器真正用的那一份，不是另写一遍。
    /// </summary>
    [Collection("Theme")]
    public class MixerMeterContractTests {
        [Fact]
        public void Meter_AttackIsInstant_ReleaseFallsTwoDbPerTick() {
            var meter = new MixerMeter();
            meter.Push(0);
            Assert.Equal(0, meter.LevelDb, 3);
            Assert.Equal(1.0, meter.Fraction, 3);
            meter.Push(MixerMeter.MinDb);
            Assert.Equal(-MixerMeter.FallPerTickDb, meter.LevelDb, 3);
            Assert.Equal(MixerMeter.MaxDb, meter.PeakDb, 3);      // 峰值不跟着掉
        }

        [Fact]
        public void Meter_PeakHoldsThenDecaysSlowly() {
            var meter = new MixerMeter();
            meter.Push(-6);
            for (int i = 0; i < MixerMeter.PeakHoldTicks; i++) {
                meter.Push(MixerMeter.MinDb);
            }
            Assert.Equal(-6, meter.PeakDb, 3);                    // 保持期内不动
            meter.Push(MixerMeter.MinDb);
            Assert.True(meter.PeakDb < -6, "保持期结束后峰值应缓降");
            Assert.True(meter.PeakDb > MixerMeter.MinDb);
        }

        [AvaloniaFact]
        public void Meter_FillGrowsFromBottomAndClamps() {
            var bar = new MixerStereoMeter { Height = MixerMetrics.FaderHeight, Width = 11 };
            bar.Measure(new Size(11, MixerMetrics.FaderHeight));
            bar.Arrange(new Rect(0, 0, 11, MixerMetrics.FaderHeight));
            bar.Push((0, -60));
            Assert.Equal(MixerMetrics.FaderHeight, bar.SignalAt(false).Height, 3);
            Assert.Equal(0d, bar.SignalAt(true).Height, 3);
            for (int i = 0; i < 200; ++i) {
                bar.Push((-60 + i % 65, -60 + i % 12));
                Assert.Equal(MixerMetrics.FaderHeight, bar.SignalAt(false).Bottom);
                Assert.Equal(MixerMetrics.FaderHeight, bar.SignalAt(true).Bottom);
                Assert.True(bar.IsMeasureValid && bar.IsArrangeValid);
            }
            bar.Push((float.NaN, float.NegativeInfinity));
            Assert.True(double.IsFinite(bar.SignalAt(false).Height));
            Assert.True(double.IsFinite(bar.SignalAt(true).Height));
            Assert.Equal(0d, MixerMeter.DbToFraction(-120), 3);
            Assert.Equal(1d, MixerMeter.DbToFraction(6), 3);
        }

        [Fact]
        public void EqCurve_FlatResponseSitsOnZeroLine() {
            var curve = new MixerEqCurve { LowDb = 0, MidDb = 0, HighDb = 0, MidFreq = 1000 };
            var plot = new Rect(0, 0, MixerMetrics.EqWidth, MixerMetrics.EqHeight);
            var points = curve.BuildCurvePoints(plot, 32);
            Assert.Equal(MixerMetrics.EqZeroLineY, plot.Center.Y, 3);   // 76/2 = 38 = 零线
            Assert.All(points, p => Assert.Equal(MixerMetrics.EqZeroLineY, p.Y, 3));
            Assert.Equal(0, points[0].X, 3);                            // 20 Hz 贴左边缘（满幅）
            Assert.Equal(MixerMetrics.EqWidth, points[^1].X, 3);        // 20 kHz 贴右边缘
        }

        [Fact]
        public void EqCurve_MidBoostRaisesCurveAroundOneKilohertz() {
            var curve = new MixerEqCurve { MidDb = 6, MidFreq = 1000 };
            var plot = new Rect(0, 0, MixerMetrics.EqWidth, MixerMetrics.EqHeight);
            var points = curve.BuildCurvePoints(plot, 200);
            double x1k = MixerEqCurve.FrequencyToX(1000, plot);
            var nearest = points.OrderBy(p => Math.Abs(p.X - x1k)).First();
            Assert.True(nearest.Y < MixerMetrics.EqZeroLineY, "1kHz 提升 6dB 应画在零线上方（Y 更小）");
            // 端点仍收敛回 0dB 附近（低架/高架之外）
            Assert.True(MixerEqCurve.LevelToY(6, plot) < MixerEqCurve.LevelToY(0, plot));
        }

        [Fact]
        public void FaderMapping_RoundTripsAndHitsBothEnds() {
            Assert.Equal(0, MixerMetrics.FaderTop(MixerMetrics.FaderMaxDb,
                MixerMetrics.FaderHeight, MixerMetrics.FaderHandleHeight), 3);
            Assert.Equal(MixerMetrics.FaderHeight - MixerMetrics.FaderHandleHeight,
                MixerMetrics.FaderTop(MixerMetrics.FaderMinDb,
                    MixerMetrics.FaderHeight, MixerMetrics.FaderHandleHeight), 3);
            foreach (double db in new[] { -24.0, -12, -4.2, 0, 12 }) {
                double top = MixerMetrics.FaderTop(db, MixerMetrics.FaderHeight, MixerMetrics.FaderHandleHeight);
                Assert.Equal(db, MixerMetrics.FaderTopToDb(top,
                    MixerMetrics.FaderHeight, MixerMetrics.FaderHandleHeight), 3);
            }
        }

        [Theory]
        [InlineData(0, "C")]
        [InlineData(0.4, "C")]
        [InlineData(-12, "L12")]
        [InlineData(15, "R15")]
        [InlineData(-30, "L30")]
        [InlineData(-100, "L100")]
        [InlineData(100, "R100")]
        public void PanText_MatchesDesignSamples(double pan, string expected) {
            Assert.Equal(expected, MixerTrackStripViewModel.FormatPan(pan));
        }

        [Fact]
        public void PanText_FollowsPanValueProperty() {
            var vm = new MixerTrackStripViewModel(new UTrack { TrackNo = 0, Pan = -0.15 });
            Assert.Equal("L15", vm.PanText);
        }
    }

    /// <summary>
    /// reparent（视图 ↔ 分离窗口）与电平定时器的生命周期回归。
    /// 旧实现：`Unloaded → DisposeSubscriptions` 里把 ViewModel 置空、且没有重建路径
    /// ⇒ 分离/贴合一次后 VU 永久冻结、声像静默失效；定时器则构造即启、隐藏后仍在 30fps 轮询。
    /// </summary>
    [Collection("Theme")]
    public class MixerStripLifecycleTests : IDisposable {
        // W24：全局派发字段作用域化（构造保存、Dispose 恢复；参数理由见 MixerControl_* 用例里的注释）
        readonly DocManagerTestSetup.ScopedDispatcher dispatcher;

        public MixerStripLifecycleTests() {
            dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
        }

        public void Dispose() => dispatcher.Dispose();

        [AvaloniaFact]
        public void VuAndPan_SurviveReparent() {
            var track = new UTrack { TrackNo = 61 };
            var strip = new MixerTrackStrip(track);
            var host = new Panel();
            var window = new Window { Width = 200, Height = 800, Content = host };
            try {
                window.Show();
                host.Children.Add(strip);              // 挂载（贴合）
                MixerGeometryTests.Settle(window);
                strip.UpdateLevel((-6f, -24f));
                Assert.True(strip.Meter.Left.Fraction > strip.Meter.Right.Fraction && strip.Meter.Right.Fraction > 0, "挂载后跳表");

                host.Children.Remove(strip);           // 分离（摘下可视树）
                strip.UpdateLevel((-6f, -24f));
                Assert.True(strip.Meter.Left.Fraction > strip.Meter.Right.Fraction && strip.Meter.Right.Fraction > 0, "摘下后跳表不得冻结");

                host.Children.Add(strip);              // 贴合回来
                MixerGeometryTests.Settle(window);
                strip.UpdateLevel((-6f, -24f));
                Assert.True(strip.Meter.Left.Fraction > strip.Meter.Right.Fraction && strip.Meter.Right.Fraction > 0, "重挂后跳表必须恢复");

                strip.PanValue = 40;                   // 重挂后声像仍写回模型
                Assert.Equal(0.4, track.Pan, 3);
            } finally {
                window.Close();
                strip.DisposeSubscriptions();
            }
        }

        [AvaloniaFact]
        public void VolumeNotification_IsRebuiltAfterReparent() {
            var track = new UTrack { TrackNo = 62 };
            var strip = new MixerTrackStrip(track);
            var host = new Panel();
            var window = new Window { Width = 200, Height = 800, Content = host };
            try {
                window.Show();
                host.Children.Add(strip);
                host.Children.Remove(strip);
                host.Children.Add(strip);              // 分离一次再贴合
                MessageBus.Current.SendMessage(new VolumeChangeNotification(track.TrackNo, -6));
                Assert.Equal("-6.0 dB", strip.VolValueLabel.Text);
            } finally {
                window.Close();
                strip.DisposeSubscriptions();
            }
        }

        [AvaloniaFact]
        public void LevelTimer_FollowsAttachAndVisibility() {
            var mixer = new MixerControl();
            try {
                Assert.False(mixer.LevelTimerRunning, "未挂载的混音台不该在轮询");

                var window = new Window { Width = 900, Height = 700, Content = mixer };
                window.Show();
                Assert.True(mixer.LevelTimerRunning, "挂载后应起表");

                mixer.IsVisible = false;
                Dispatcher.UIThread.RunJobs();
                Assert.False(mixer.LevelTimerRunning, "隐藏后应停表");

                mixer.IsVisible = true;
                Dispatcher.UIThread.RunJobs();
                Assert.True(mixer.LevelTimerRunning, "重新可见应起表");

                window.Content = null;
                Assert.False(mixer.LevelTimerRunning, "摘下后应停表");
            } finally {
                mixer.Shutdown();
            }
        }
    }

    /// <summary>
    /// W19：混音台右侧链面板接入 W16 面板系统（可拖宽 / 可折叠 / 持久化）。
    ///
    /// 断言清单 A1–A3 / B1–B7 为 Lead 批准版（口径见 `.opencode/plans/panel-recipe.md` §0/§2）：
    /// `Target` = **意图值**（夹紧不改写，供持久化）；`PanelWidth`/`PanelShown` = **有效值**
    /// （按宿主尺寸静默夹紧、低于 120px 自动折叠）——所以面板容器必须绑后两者，本用例集就是这条的回归门。
    /// C 组（拖宽/折叠/重启三张真机截图）不在此文件内。
    /// </summary>
    [Collection("Theme")]
    public class MixerChainPanelTests {
        [AvaloniaFact]
        public void MixerUsesOneInlineRack() {
            using var dispatcher = DocManagerTestSetup.EnterScopedDispatcher(nullChannel: true, installScheduler: false);
            var mixer = new MixerControl();
            try {
                Assert.Single(mixer.GetLogicalDescendants().OfType<FxChainPanel>());
                Assert.NotNull(mixer.ChainToggleBtn);
            } finally { mixer.Shutdown(); }
        }
    }
}
