using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;

namespace OpenUtau.App.Views;

/// <summary>Nested confirmations retain the underlying tool and complete exactly once.</summary>
public sealed class WorkspaceDialogHost : UserControl {
    readonly List<(WorkspaceToolView Tool, IInputElement? Focus, double Width, MotionOrigin Origin)> stack = new();
    public Action? DialogsChanged;
    readonly Border card = new() { Padding = new Thickness(20),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(24), MaxWidth = 760 };
    readonly ContentControl body = new();
    readonly Border backdrop = new();
    readonly Button close = new() { Width = 32, Height = 32, Margin = new Thickness(0) };
    int generation;
    bool shuttingDown, externalModal;
    readonly WorkspaceMotion motion;
    internal WorkspaceMotion Motion => motion;
    public Control? BackgroundSurface { get; set; }
    public bool IsBlocking => HasDialogs;
    public bool IsBackgroundBlocked => IsBlocking || externalModal;
    public void SetExternalModalVisible(bool visible) { externalModal = visible; UpdatePresentation(); }
    void UpdatePresentation() {
        if (BackgroundSurface != null) {
            BackgroundSurface.IsEnabled = !IsBackgroundBlocked;
            BackgroundSurface.Effect = IsBackgroundBlocked ? new BlurEffect { Radius = 3 } : null;
        }
        DialogsChanged?.Invoke();
    }
    IDisposable? titleBinding;
    readonly TextBlock title = new() { FontSize = 16, FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center };
    void ConstrainBody() {
        if (HasDialogs) card.MaxWidth = Math.Min(stack[^1].Width, Math.Max(100, Bounds.Width - 48));
        card.MaxHeight = Math.Max(100, Bounds.Height - 48);
        if (HasDialogs) stack[^1].Tool.MaxHeight = Math.Max(100, Bounds.Height - 132);
    }
    public WorkspaceDialogHost() {
        Styles.Add(new StyleInclude(new Uri("avares://OpenUtau/")) {
            Source = new Uri("avares://OpenUtau/Styles/ToolWorkspace.axaml"),
        });
        motion = new WorkspaceMotion(card, MotionKind.Dialog, backdrop, this);
        IsVisible = false;
        card.Name = "DialogCard";
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("Next.StudioPanel");
        card.CornerRadius = WindowEx.WorkspaceRadius;
        card[!Border.BoxShadowProperty] = new DynamicResourceExtension("Next.DialogShadow");
        backdrop[!Border.BackgroundProperty] = new DynamicResourceExtension("Next.DialogScrim");
        title[!TextBlock.FontSizeProperty] = new DynamicResourceExtension("Next.HeadingSize");
        var icon = new DawIcon { Width = 14, Height = 14 };
        icon[!DawIcon.DataProperty] = new DynamicResourceExtension("icon-x");
        icon[!DawIcon.FillProperty] = new DynamicResourceExtension("Next.StudioMuted");
        close.Content = icon;
        close.Classes.Add("dialogClose");
        close[!AutomationProperties.NameProperty] = new DynamicResourceExtension("button.cancel");
        close.Click += (_, _) => CloseTop();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 12) };
        Grid.SetColumn(close, 1);
        header.Children.Add(title); header.Children.Add(close);
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        grid.Children.Add(header); Grid.SetRow(body, 1); grid.Children.Add(body);
        card.Child = grid;
        KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.Cycle);
        var layer = new Grid(); layer.Children.Add(backdrop); layer.Children.Add(card); Content = layer;
        AddHandler(KeyDownEvent, (_, e) => {
            if (e.Key == Key.Escape && !e.Handled) { CloseTop(); e.Handled = true; }
        }, Avalonia.Interactivity.RoutingStrategies.Bubble);
        SizeChanged += (_, _) => ConstrainBody();
    }
    public bool HasDialogs => stack.Count > 0;
    public void Push(WorkspaceToolView tool) {
        if (shuttingDown) { tool.Close(); return; }
        if (stack.Exists(s => ReferenceEquals(s.Tool, tool))) return;
        var origin = MotionOrigin.Capture(this);
        motion.Finish();
        stack.Add((tool, (TopLevel.GetTopLevel(this) as Window)?.FocusManager?.GetFocusedElement(),
            Math.Min(tool is InstrumentDialog ? 1100 : 760, double.IsNaN(tool.Width) ? 460 : tool.Width + 40), origin));
        tool.RemoveFromHost = Remove;
        Present(null, enter: true);
    }
    void Remove(WorkspaceToolView tool) {
        // A previous close may be returning to this parent. Settle it before
        // changing the stack again so an old completion cannot hide the next tool.
        if (motion.Leaving) motion.Finish();
        int index = stack.FindIndex(s => ReferenceEquals(s.Tool, tool));
        if (index < 0) return;
        bool top = index == stack.Count - 1;
        var focus = stack[index].Focus;
        stack.RemoveAt(index);
        if (!top) return;
        int version = ++generation;
        card.IsEnabled = false;
        IsHitTestVisible = false;
        void Retire() {
            if (version != generation) return;
            if (HasDialogs && !shuttingDown) Present(focus, enter: false);
            else {
                ReleaseBody();
                IsVisible = false;
            }
        }
        if (shuttingDown || tool is LoadingWindow) {
            motion.Finish();
            Retire();
        } else motion.Leave(Retire);
        if (HasDialogs) return;
        // Modal ownership and focus end synchronously, even during the last few
        // visual frames. A user can immediately type or launch the next command.
        UpdatePresentation();
        if (version != generation || shuttingDown || externalModal ||
                TopLevel.GetTopLevel(this) is not Window { IsVisible: true } window) return;
        if (focus is InputElement input && input.IsEffectivelyEnabled && TopLevel.GetTopLevel(input) == window)
            input.Focus();
        else window.Focus();
    }
    void ReleaseBody() {
        if (body.Content is ScrollViewer old) old.Content = null;
        body.Content = null;
        titleBinding?.Dispose();
        titleBinding = null;
    }
    void Present(IInputElement? focus, bool enter) {
        int version = ++generation;
        IsHitTestVisible = true;
        ReleaseBody();
        card.IsEnabled = true;
        IsVisible = true;
        UpdatePresentation();
        var tool = stack[^1].Tool;
        close.IsVisible = tool is not LoadingWindow;
        titleBinding = title.Bind(TextBlock.TextProperty, tool.GetObservable(WorkspaceToolView.TitleProperty));
        card.Width = stack[^1].Width;
        card.Padding = new Thickness(tool is CreateProjectDialog ? 28 : 20);
        card.MaxHeight = Math.Max(100, Bounds.Height - 48);
        tool.Width = tool.Height = double.NaN;
        ConstrainBody();
        body.Content = new ScrollViewer { Content = tool, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        if (enter && tool is not LoadingWindow) motion.Enter(stack[^1].Origin);
        else motion.Rest(stack[^1].Origin);
        Dispatcher.UIThread.Post(() => {
            if (version != generation || tool.IsClosed || !HasDialogs || stack[^1].Tool != tool) return;
            if (focus is InputElement input && input.IsEffectivelyEnabled && TopLevel.GetTopLevel(input) != null) input.Focus();
            else (tool.GetVisualDescendants().OfType<InputElement>().FirstOrDefault(c => c.Focusable && c.IsEffectivelyEnabled && c.IsVisible) ?? tool).Focus();
        });
    }
    public void CloseTop() { if (HasDialogs && stack[^1].Tool is not LoadingWindow) stack[^1].Tool.RequestClose(); }
    public void Shutdown() {
        shuttingDown = true;
        externalModal = false;
        motion.Finish();
        while (HasDialogs) stack[^1].Tool.Close();
        ++generation;
        ReleaseBody();
        IsVisible = false;
        UpdatePresentation();
    }
}
