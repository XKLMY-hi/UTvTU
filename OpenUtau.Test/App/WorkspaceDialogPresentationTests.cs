using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Linq;
using OpenUtau.App.Controls;
using OpenUtau.App.Views;
using OpenUtau.Core.Util;
using OpenUtau.Core.Theming;
using OpenUtau.Theming;
using Xunit;

namespace OpenUtau.Test.App;

[Collection("WorkspaceSession")]
public sealed class WorkspaceDialogPresentationTests : IDisposable {
    [AvaloniaTheory]
    [InlineData("primary", MessageBox.MessageBoxResult.Yes)]
    [InlineData("tonal", MessageBox.MessageBoxResult.No)]
    [InlineData("text", MessageBox.MessageBoxResult.Cancel)]
    public async Task ExitPromptUsesEmbeddedHost(string role, MessageBox.MessageBoxResult expected) {
        var host = new Host();
        try {
            host.Show();
            var dialog = new ExitConfirmDialog();
            var result = dialog.ShowDialog(host);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(host, dialog.WindowHost);
            Assert.False(host.Surface.IsEnabled);
            var card = host.Dialogs.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "DialogCard");
            Assert.Equal(WindowEx.WorkspaceRadius, card.CornerRadius);
            dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains(role))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await result;
            Assert.Equal(expected, dialog.Result);
        } finally { host.Dialogs.Shutdown(); host.Close(); }
    }

    readonly bool previousMotion = Preferences.Default.ReduceMotion;
    readonly bool previousDark = ColorPool.Current.IsDark;
    sealed class Host : WindowEx, IWorkspaceToolHost {
        public readonly TextBox Input = new() { Text = "editor" };
        public readonly Grid Surface = new();
        public readonly WorkspaceDialogHost Dialogs = new();
        public Host() {
            Width = 800; Height = 600;
            Surface.Children.Add(Input);
            Dialogs.BackgroundSurface = Surface;
            var root = new Grid(); root.Children.Add(Surface); root.Children.Add(Dialogs); Content = root;
        }
        public void PresentTool(WorkspaceToolView tool) => Dialogs.Push(tool);
    }
    [AvaloniaFact]
    public async Task DialogMotionRetracesTheActualButtonAndReleasesInputBeforeItsFinalFrame() {
        Preferences.Default.ReduceMotion = false;
        var host = new Host();
        var trigger = new Button {
            Width = 100, Height = 40, Content = "Open", HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(30, 20),
        };
        host.Surface.Children.Add(trigger);
        var tool = new TypeInDialog();
        trigger.Click += (_, _) => tool.Show(host);
        try {
            host.Show(); Dispatcher.UIThread.RunJobs(); host.UpdateLayout();
            var point = trigger.TranslatePoint(new Point(50, 20), host)!.Value;
            host.MouseDown(point, MouseButton.Left);
            host.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs(); host.UpdateLayout();
            var motion = host.Dialogs.Motion;
            var origin = motion.Origin;
            Assert.True(host.Dialogs.HasDialogs);
            Assert.True(motion.IsRunning, $"origin={origin}, position={motion.Position}, window={host.IsVisible}, reduced={Md3Motion.GetReduced(host)}");
            Assert.Equal(point.X / host.Bounds.Width, origin.X, 3);
            Assert.Equal(point.Y / host.Bounds.Height, origin.Y, 3);
            var card = host.Dialogs.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "DialogCard");
            Assert.IsType<MatrixTransform>(card.RenderTransform);
            for (int i = 0; i < 30 && motion.IsRunning; ++i) await Task.Delay(22);
            Assert.False(motion.IsRunning);
            Assert.Equal(1, card.Opacity);
            Assert.Null(card.RenderTransform);
            host.Width = 950;
            Dispatcher.UIThread.RunJobs(); host.UpdateLayout();
            var nested = new ExitConfirmDialog();
            nested.Show(host);
            Dispatcher.UIThread.RunJobs();
            motion.Finish();
            nested.Close();
            Assert.True(motion.Leaving);
            Assert.True(host.Dialogs.HasDialogs);
            motion.Finish();
            Assert.Equal(origin, motion.Origin);
            Assert.False(tool.IsClosed);
            tool.Close();
            Assert.True(motion.Leaving);
            Assert.False(host.Dialogs.IsBlocking || host.Dialogs.IsHitTestVisible);
            Assert.True(host.Surface.IsEnabled);
            Assert.Equal(origin, motion.Origin);
            for (int i = 0; i < 30 && motion.IsRunning; ++i) await Task.Delay(20);
            Assert.False(motion.IsRunning || host.Dialogs.IsVisible);
            Assert.Null(card.RenderTransform);
        } finally { host.Dialogs.Shutdown(); host.Close(); }
    }

    [AvaloniaFact]
    public void AnInterruptedReturnCannotDismissTheReplacementOrKeepAStaleTransform() {
        Preferences.Default.ReduceMotion = false;
        var host = new Host();
        try {
            host.Show(); Dispatcher.UIThread.RunJobs();
            var first = new TypeInDialog();
            first.Show(host);
            Dispatcher.UIThread.RunJobs(); host.UpdateLayout();
            var motion = host.Dialogs.Motion;
            motion.Finish();
            first.Close();
            Assert.True(motion.Leaving);
            var next = new TypeInDialog();
            next.Show(host);
            Assert.True(host.Dialogs.HasDialogs && !motion.Leaving);
            motion.Finish();
            Dispatcher.UIThread.RunJobs(); host.UpdateLayout();
            Assert.Same(next, host.Dialogs.GetVisualDescendants().OfType<TypeInDialog>().Single());
            Assert.False(host.Surface.IsEnabled);
            Preferences.Default.ReduceMotion = true;
            next.Close();
            Assert.False(motion.IsRunning || host.Dialogs.IsVisible);
            Assert.True(host.Surface.IsEnabled);
        } finally { host.Dialogs.Shutdown(); host.Close(); }
    }

    [Fact]
    public void MotionCurveSettlesMonotonicallyAndIsNonlinear() {
        Assert.Equal(0, WorkspaceMotion.Ease(0));
        Assert.Equal(1, WorkspaceMotion.Ease(1));
        Assert.InRange(WorkspaceMotion.Ease(.5), .8, .95);
        for (int i = 0; i < 100; i++)
            Assert.True(WorkspaceMotion.Ease(i / 100d) < WorkspaceMotion.Ease((i + 1) / 100d));
    }

    [AvaloniaFact]
    public async Task ClosingLastDialogImmediatelyRestoresInputAndFocusWithoutALegacyDelay() {
        Preferences.Default.ReduceMotion = false;
        var host = new Host(); host.Show(); Dispatcher.UIThread.RunJobs(); host.Input.Focus();
        try {
            var tool = new TypeInDialog(); var result = tool.ShowDialog(host);
            Dispatcher.UIThread.RunJobs();
            Assert.IsType<BlurEffect>(host.Surface.Effect);
            Assert.False(host.Surface.IsEnabled);
            tool.Close(); await result;
            Assert.False(host.Dialogs.HasDialogs);
            Assert.False(host.Dialogs.IsBlocking);
            Assert.False(host.Dialogs.IsVisible);
            Assert.True(host.Surface.IsEnabled);
            Assert.Null(host.Surface.Effect);
            Assert.Same(host.Input, host.FocusManager!.GetFocusedElement());
        } finally { host.Dialogs.Shutdown(); host.Close(); }
    }
    [AvaloniaFact]
    public async Task OpeningAnotherDialogDuringFadeOutCannotBeDismissedByTheOldTimer() {
        Preferences.Default.ReduceMotion = false;
        var host = new Host(); host.Show();
        try {
            var first = new TypeInDialog(); first.Show(host); Dispatcher.UIThread.RunJobs(); first.Close();
            var next = new TypeInDialog(); var result = next.ShowDialog(host); Dispatcher.UIThread.RunJobs();
            await Task.Delay(250); Dispatcher.UIThread.RunJobs();
            Assert.True(host.Dialogs.HasDialogs);
            Assert.True(host.Dialogs.IsVisible);
            Assert.False(result.IsCompleted);
            Assert.False(host.Surface.IsEnabled);
            Assert.IsType<BlurEffect>(host.Surface.Effect);
        } finally { host.Dialogs.Shutdown(); host.Close(); }
    }
    [AvaloniaFact]
    public void ReducedMotionClosesImmediatelyWhileAnUnderlyingOverlayKeepsItsBlur() {
        Preferences.Default.ReduceMotion = true;
        var host = new Host(); host.Show();
        try {
            host.Dialogs.SetExternalModalVisible(true);
            var tool = new TypeInDialog(); tool.Show(host); Dispatcher.UIThread.RunJobs(); tool.Close();
            Assert.False(host.Dialogs.IsBlocking);
            Assert.True(host.Dialogs.IsBackgroundBlocked);
            Assert.False(host.Surface.IsEnabled);
            Assert.IsType<BlurEffect>(host.Surface.Effect);
            host.Dialogs.SetExternalModalVisible(false);
            Assert.True(host.Surface.IsEnabled);
            Assert.Null(host.Surface.Effect);
        } finally { host.Dialogs.Shutdown(); host.Close(); }
    }
    [AvaloniaFact]
    public void EmbeddedInputToolSharesTheCardSurfaceInsteadOfPaintingASquare() {
        var host = new Host(); host.Show();
        try {
            var tool = new TypeInDialog { Title = "BPM" };
            tool.Show(host); Dispatcher.UIThread.RunJobs(); host.UpdateLayout();
            Assert.True(tool.Background == null || tool.Background is ISolidColorBrush { Color.A: 0 });
            var card = host.Dialogs.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "DialogCard");
            var position = tool.TranslatePoint(default, card)!.Value;
            Assert.True(position.X >= card.Padding.Left);
            Assert.True(position.Y >= card.Padding.Top);
            Assert.True(position.X + tool.Bounds.Width <= card.Bounds.Width - card.Padding.Right + .01);
            Assert.True(position.Y + tool.Bounds.Height <= card.Bounds.Height - card.Padding.Bottom + .01);
            var button = tool.FindControl<Button>("OkButton")!;
            AssertButtonLabelIsCentered(button);
            var root = button.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Root");
            Assert.Equal(button.Bounds.Size, root.Bounds.Size);
            Assert.Equal(button.CornerRadius, root.CornerRadius);
        } finally { host.Dialogs.Shutdown(); host.Close(); }
    }
    static Color ResourceColor(Control control, string key) {
        Assert.True(control.TryFindResource(key, control.ActualThemeVariant, out var resource));
        return Assert.IsAssignableFrom<ISolidColorBrush>(resource).Color;
    }
    static void AssertButtonLabelIsCentered(Button button) {
        Assert.Equal(34, button.Bounds.Height);
        Assert.True(button.Bounds.Width >= 64);
        Assert.Equal(new CornerRadius(6), button.CornerRadius);
        var label = button.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PART_Label");
        Assert.Equal(button.FontSize, label.FontSize);
        Assert.Equal(button.Foreground, label.Foreground);
        var center = label.TranslatePoint(new Point(label.Bounds.Width / 2, label.Bounds.Height / 2), button)!.Value;
        Assert.InRange(Math.Abs(center.X - button.Bounds.Width / 2), 0, .6);
        Assert.InRange(Math.Abs(center.Y - button.Bounds.Height / 2), 0, .6);
    }
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmationButtonsKeepTheirRolesAndResultsInBothThemes(bool dark) {
        Preferences.Default.ReduceMotion = true;
        ColorPool.Initialize(ColorPool.DefaultSeed, Md3SchemeVariant.TonalSpot, dark);
        var host = new Host(); host.Show();
        try {
            foreach (var (role, expected) in new[] {
                ("primary", MessageBox.MessageBoxResult.Yes),
                ("tonal", MessageBox.MessageBoxResult.No),
                ("text", MessageBox.MessageBoxResult.Cancel),
            }) {
                var completion = MessageBox.Show(host, "Save changes?", "Confirm", MessageBox.MessageBoxButtons.YesNoCancel);
                Dispatcher.UIThread.RunJobs(); host.UpdateLayout();
                var buttons = host.Dialogs.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("dialogAction")).ToArray();
                Assert.Equal(3, buttons.Length);
                Assert.All(buttons, AssertButtonLabelIsCentered);
                var primary = buttons.Single(b => b.Classes.Contains("primary"));
                var secondary = buttons.Single(b => b.Classes.Contains("tonal"));
                var cancel = buttons.Single(b => b.Classes.Contains("text"));
                Assert.Equal(ResourceColor(primary, "Next.StudioAction"), Assert.IsAssignableFrom<ISolidColorBrush>(primary.Background).Color);
                Assert.Equal(ResourceColor(primary, "Next.OnPrimary"), Assert.IsAssignableFrom<ISolidColorBrush>(primary.Foreground).Color);
                Assert.Equal(ResourceColor(secondary, "Next.StudioTab"), Assert.IsAssignableFrom<ISolidColorBrush>(secondary.Background).Color);
                Assert.Equal(ResourceColor(cancel, "Next.StudioTab"), Assert.IsAssignableFrom<ISolidColorBrush>(cancel.Background).Color);
                Assert.All(buttons, b => Assert.Equal(new Thickness(0), b.BorderThickness));
                buttons.Single(b => b.Classes.Contains(role)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(expected, await completion);
                Assert.False(host.Dialogs.HasDialogs);
            }
        } finally { host.Dialogs.Shutdown(); host.Close(); }
    }
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void InputAndMappingDialogsShareFooterMetricsAndCloseIcons(bool dark) {
        Preferences.Default.ReduceMotion = true;
        ColorPool.Initialize(ColorPool.DefaultSeed, Md3SchemeVariant.TonalSpot, dark);
        var host = new Host(); host.Show();
        try {
            foreach (var tool in new WorkspaceToolView[] { new TypeInDialog(), new TimeSignatureDialog(), new TrackColorDialog(), new VoiceColorMappingDialog() }) {
                tool.Show(host); Dispatcher.UIThread.RunJobs(); host.UpdateLayout();
                var buttons = tool.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("dialogAction")).ToArray();
                Assert.NotEmpty(buttons);
                Assert.All(buttons, AssertButtonLabelIsCentered);
                var primary = buttons.Single(b => b.Classes.Contains("primary"));
                Assert.Equal(ResourceColor(primary, "Next.StudioAction"), Assert.IsAssignableFrom<ISolidColorBrush>(primary.Background).Color);
                var close = host.Dialogs.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("dialogClose"));
                Assert.Equal(new Size(32, 32), close.Bounds.Size);
                Assert.IsType<DawIcon>(close.Content);
                tool.Close();
            }
        } finally { host.Dialogs.Shutdown(); host.Close(); }
    }
    public void Dispose() {
        Preferences.Default.ReduceMotion = previousMotion;
        ColorPool.SetDark(previousDark);
    }
}
