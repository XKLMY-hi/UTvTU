using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using OpenUtau.Core;

namespace OpenUtau.App.Controls;

/// <summary>Live stereo output after the master fader, before hardware conversion.</summary>
public partial class MasterStrip : UserControl {
    double displayedPeak = double.NaN;
    private double masterDb = 0;

    public MasterStrip() {
        InitializeComponent();
        FaderBox.Handle = FaderHandle;
        FaderBox.SizeChanged += (_, _) => MixerFaderVisual.Arrange(FaderBox);
        FaderBox.ValueEdited += (_, _) => ApplyMasterVolume(FaderBox.Value);
        InitBusInfo();
        UpdateMuteBtn();
        UpdateFaderPosition();
    }

    private void InitBusInfo() {
        IntegratedValue.Text = "—";
        ToolTip.SetTip(IntegratedValue, ThemeManager.GetString("mixer.bus.tip.integrated"));
        LimiterValue.Text = ThemeManager.GetString("button.off");
        ToolTip.SetTip(LimiterValue, ThemeManager.GetString("mixer.bus.tip.limiter"));
        DitherValue.Text = ThemeManager.GetString("button.off");
        ToolTip.SetTip(DitherValue, ThemeManager.GetString("mixer.bus.tip.dither"));
        ToolTip.SetTip(TruePeakValue, ThemeManager.GetString("mixer.bus.tip.truepeak"));
        ToolTip.SetTip(MasterPeakLabel, ThemeManager.GetString("mixer.bus.tip.truepeak"));
    }

    public void UpdateLevel((float Left, float Right) db) {
        Meter.Push(db);
        double value = Math.Round(Meter.PeakDb, 1);
        if (displayedPeak == value) return;
        displayedPeak = value;
        MasterPeakLabel.Text = FormatDb(value);
        TruePeakValue.Text = $"{FormatDbNumber(value)} dBFS";
    }

    /// <summary>-60dB 及以下显示 -∞（与推子读数同口径）。</summary>
    private static string FormatDb(double db) => $"{FormatDbNumber(db)} dB";

    private static string FormatDbNumber(double db) =>
        db <= MixerMeter.MinDb ? "-∞" : $"{db:+0.0;-0.0}";

    // ── 主输出静音（W1b：设计稿缺此元素，属有意偏离——见文件头）──

    /// <summary>静音态 → 键外观（error / on-error），与通道条 M 键同一套语义。</summary>
    private void UpdateMuteBtn() {
        MuteBtn.Classes.Set("muteOn", PlaybackManager.Inst.MasterMuted);
    }

    /// <summary>
    /// 与既有路径一致：直接切 <see cref="PlaybackManager.SetMasterMuted"/>（即时作用于
    /// masterMix.Scale = 0），不新造通知/命令机制；静音时推子柄落到底（沿用旧行为）。
    /// </summary>
    private void OnMuteClick(object? sender, RoutedEventArgs e) {
        PlaybackManager.Inst.SetMasterMuted(!PlaybackManager.Inst.MasterMuted);
        UpdateMuteBtn();
        UpdateFaderPosition();
    }

    // ── 推子 ───────────────────────────────────────────

    private void UpdateFaderPosition() {
        double db = PlaybackManager.Inst.MasterMuted ? MixerMetrics.FaderMinDb : masterDb;
        FaderBox.Value = db;
    }

    private void ApplyMasterVolume(double db) {
        db = Math.Clamp(db, MixerMetrics.FaderMinDb, MixerMetrics.FaderMaxDb);
        masterDb = db;
        PlaybackManager.Inst.ApplyMasterVolume(db);
        DocManager.Inst.ExecuteCmd(new MasterVolumeChangeNotification(db));
        UpdateFaderPosition();
    }

}
