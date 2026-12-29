using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Interactivity;
using OpenUtau.App.Editing;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.SignalChain;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls;

/// <summary>Live stereo output after the master fader, before hardware conversion.</summary>
public partial class MasterStrip : UserControl, ICmdSubscriber {
    double displayedPeak = double.NaN;
    UProject? owner;
    DocumentEditGesture? drag;

    public MasterStrip() {
        InitializeComponent();
        FaderBox.Handle = FaderHandle;
        FaderBox.SizeChanged += (_, _) => MixerFaderVisual.Arrange(FaderBox);
        FaderBox.GestureStarted += (_, _) => {
            EndDrag();
            if (owner != null) drag = new DocumentEditGesture(owner, "command.mix.master");
        };
        FaderBox.GestureEnded += (_, _) => EndDrag();
        FaderBox.ValueEdited += (_, _) => {
            if (owner != null) Change(owner.Master with { Position = FaderBox.Value });
        };
        VolumeField.Minimum = ChannelFader.EditMinimum;
        VolumeField.Maximum = ChannelFader.Maximum;
        VolumeField.Readout[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Next.StudioText");
        VolumeField.Resources["Md3DawTypeReadout"] = MixerMetrics.MasterPeakFontSize;
        VolumeField.Readout.FontWeight = FontWeight.SemiBold;
        VolumeField.ValueCommitted += (_, _) => {
            if (owner == null) return;
            var current = owner.Master;
            if (VolumeField.Editor.Text == ChannelFader.EditDb(current.Position).ToString("0.0"))
                Refresh();
            else Change(current with { Position = ChannelFader.Position(VolumeField.Value) });
        };
        InitBusInfo();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        DocManager.Inst.AddSubscriber(this);
        BindProject();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        DocManager.Inst.RemoveSubscriber(this);
        owner = null;
        VolumeField.CancelEdit();
        FaderBox.EndGesture();
        EndDrag();
        base.OnDetachedFromVisualTree(e);
    }

    void BindProject() {
        FaderBox.EndGesture();
        EndDrag();
        VolumeField.CancelEdit();
        owner = DocManager.Inst.Project;
        Meter.Reset();
        UpdateLevel((-60f, -60f));
        Refresh();
    }

    public void OnNext(UCommand command, bool isUndo) {
        if (owner == null) return;
        if (command is LoadProjectNotification) BindProject();
        else if (command is SetMasterOutputCommand output && ReferenceEquals(owner, output.Project)) Refresh();
    }

    void EndDrag() {
        var edit = drag;
        drag = null;
        edit?.Dispose();
    }

    void Change(MasterOutput value) {
        if (owner == null || !ReferenceEquals(owner, DocManager.Inst.Project)) return;
        if (value != owner.Master) {
            using var single = drag == null ? new DocumentEditGesture(owner, "command.mix.master") : null;
            var edit = drag ?? single!;
            if (edit.CanExecute && edit.Execute(new SetMasterOutputCommand(owner, value))) return;
        }
        Refresh();
    }

    void Refresh() {
        if (owner == null) return;
        var current = owner.Master;
        MuteBtn.Classes.Set("muteOn", current.Muted);
        FaderBox.Value = current.Position;
        VolumeField.Value = ChannelFader.EditDb(current.Position);
        VolumeField.Readout.Text = MixerViewModel.FormatVolume(current.Position);
    }

    void OnMuteClick(object? sender, RoutedEventArgs e) {
        if (owner != null) Change(owner.Master with { Muted = !owner.Master.Muted });
    }

    private void InitBusInfo() {
        IntegratedValue.Text = "—";
        ToolTip.SetTip(IntegratedValue, ThemeManager.GetString("mixer.bus.tip.integrated"));
        LimiterValue.Text = ThemeManager.GetString("button.off");
        ToolTip.SetTip(LimiterValue, ThemeManager.GetString("mixer.bus.tip.limiter"));
        DitherValue.Text = ThemeManager.GetString("button.off");
        ToolTip.SetTip(DitherValue, ThemeManager.GetString("mixer.bus.tip.dither"));
        ToolTip.SetTip(TruePeakValue, ThemeManager.GetString("mixer.bus.tip.truepeak"));
    }

    public void UpdateLevel((float Left, float Right) db) {
        Meter.Push(db);
        double value = Math.Round(Meter.PeakDb, 1);
        if (displayedPeak == value) return;
        displayedPeak = value;
        TruePeakValue.Text = $"{FormatDbNumber(value)} dBFS";
    }

    private static string FormatDbNumber(double db) =>
        db <= MixerMeter.MinDb ? "-∞" : $"{db:+0.0;-0.0;0.0}";
}
