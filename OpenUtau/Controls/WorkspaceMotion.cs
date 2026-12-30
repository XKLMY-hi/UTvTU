using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Controls;

// Store the source in window coordinates, independent of the outgoing visual tree.
// It remains usable when the source button is covered, recycled or removed.
internal readonly record struct MotionOrigin(double X, double Y) {
    internal static readonly MotionOrigin Center = new(.5, .5);
    internal static readonly MotionOrigin Bottom = new(.5, 1);
    internal static readonly MotionOrigin Toolbar = new(.9, 0);

    sealed class Input {
        internal MotionOrigin? Last;
        internal long Stamp;
    }
    static readonly ConditionalWeakTable<TopLevel, Input> inputs = new();

    internal static void Track(TopLevel window) {
        if (inputs.TryGetValue(window, out _)) return;
        var input = new Input();
        inputs.Add(window, input);
        void Save(Point point) {
            input.Last = Relative(window, point);
            input.Stamp = Stopwatch.GetTimestamp();
        }
        void Pointer(object? _, PointerEventArgs e) {
            var source = e.Source as Visual;
            var button = source as Button ?? source?.FindAncestorOfType<Button>();
            Save(button?.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)
                ?? e.GetPosition(window));
        }
        window.AddHandler(InputElement.PointerPressedEvent, Pointer, RoutingStrategies.Tunnel, true);
        window.AddHandler(InputElement.PointerReleasedEvent, Pointer, RoutingStrategies.Tunnel, true);
        window.AddHandler(InputElement.KeyDownEvent, (_, e) => {
            input.Last = null;
            if (e.Key is Key.Enter or Key.Space && e.Source is Visual source &&
                    source.TranslatePoint(new Point(source.Bounds.Width / 2, source.Bounds.Height / 2), window) is { } point)
                Save(point);
        }, RoutingStrategies.Tunnel, true);
    }

    static MotionOrigin Relative(TopLevel top, Point p) => new(
        Math.Clamp(p.X / Math.Max(1, top.Bounds.Width), 0, 1),
        Math.Clamp(p.Y / Math.Max(1, top.Bounds.Height), 0, 1));

    internal static MotionOrigin Capture(Visual owner, MotionOrigin fallback = default, Control? source = null) {
        if (fallback == default) fallback = Center;
        if (TopLevel.GetTopLevel(owner) is not { } top) return fallback;
        if (source is { IsEffectivelyVisible: true } && source.Bounds.Width > 0 &&
                source.TranslatePoint(new Point(source.Bounds.Width / 2, source.Bounds.Height / 2), top) is { } center)
            return Relative(top, center);
        if (inputs.TryGetValue(top, out var input)) {
            if (input.Last is { } last && Stopwatch.GetElapsedTime(input.Stamp).TotalMilliseconds < 850) {
                input.Last = null;
                return last;
            }
        }
        if (top.FocusManager?.GetFocusedElement() is Button { IsEffectivelyVisible: true } focused &&
                focused.TranslatePoint(new Point(focused.Bounds.Width / 2, focused.Bounds.Height / 2), top) is { } point)
            return Relative(top, point);
        return fallback;
    }
}

internal enum MotionKind { Dialog, Page, Pane, Detail }

/// <summary>One reversible path for a surface. Only transform and opacity change during a frame.</summary>
internal sealed class WorkspaceMotion {
    readonly Control surface;
    readonly Control? scrim;
    readonly Control rootOwner;
    readonly MotionKind kind;
    readonly MatrixTransform transform = new();
    readonly Action<TimeSpan> tick;
    Action? closed;
    internal Action? Settled { get; set; }
    IDisposable? deadline;
    double from, duration;
    long start;
    bool pending;
    internal bool IsRunning { get; private set; }
    internal bool Leaving => closed != null;
    internal double Position { get; private set; } = 1;
    internal MotionOrigin Origin { get; private set; } = MotionOrigin.Center;

    internal WorkspaceMotion(Control surface, MotionKind kind, Control? scrim = null, Control? owner = null) {
        rootOwner = owner ?? surface;
        this.surface = surface;
        this.kind = kind;
        this.scrim = scrim;
        tick = Frame;
        surface.DetachedFromVisualTree += (_, _) => {
            pending = false;
            Finish();
        };
    }

    static bool Disabled(TopLevel? top) => top is not Window { IsVisible: true } ||
        Preferences.Default.ReduceMotion || Theming.Md3Motion.GetReduced(top);

    internal void Rest(MotionOrigin origin) {
        Finish();
        Origin = origin;
    }

    internal void Enter(MotionOrigin origin) {
        if (Leaving) Finish();
        Origin = origin;
        Begin(0, null);
    }

    // A new request on a still-mounted surface can reverse a pending dismissal.
    internal void Return() {
        if (Leaving) Begin(Position, null);
    }

    internal void Leave(Action after) {
        if (Leaving) return;
        Begin(Position, after);
    }

    void Begin(double current, Action? after) {
        deadline?.Dispose();
        from = current;
        closed = after;
        IsRunning = true;
        start = 0;
        var root = TopLevel.GetTopLevel(rootOwner);
        if (Disabled(root) || !rootOwner.IsEffectivelyVisible || (Leaving && current < .001)) {
            Finish();
            return;
        }
        duration = (kind switch {
            MotionKind.Dialog => 200,
            MotionKind.Page => 220,
            MotionKind.Pane => 170,
            _ => 140,
        }) * (Leaving ? .75 * current : 1 - current);
        if (duration < 1) { Finish(); return; }
        surface.RenderTransform = transform;
        Apply(root!, current);
        // A minimized or occluded window may never receive another compositor frame.
        deadline = DispatcherTimer.RunOnce(Finish, TimeSpan.FromMilliseconds(duration + 250));
        Queue(root!);
    }

    void Queue(TopLevel root) {
        if (pending) return;
        pending = true;
        root.RequestAnimationFrame(tick);
    }

    internal static double Ease(double t) {
        t = Math.Clamp(t, 0, 1);
        double tail = 1 - t;
        return 1 - tail * tail * tail;
    }

    void Frame(TimeSpan _) {
        pending = false;
        if (!IsRunning) return;
        var root = TopLevel.GetTopLevel(rootOwner);
        if (Disabled(root) || !rootOwner.IsEffectivelyVisible) { Finish(); return; }
        if (!surface.IsAttachedToVisualTree() || surface.Bounds.Width <= 0) {
            Queue(root!);
            return;
        }
        if (start == 0) start = Stopwatch.GetTimestamp();
        double t = Stopwatch.GetElapsedTime(start).TotalMilliseconds / duration;
        if (t >= 1) { Finish(); return; }
        // Opening settles into place. Closing retraces that path, accelerating towards the source.
        Apply(root!, Leaving ? from * Ease(1 - t) : from + (1 - from) * Ease(t));
        Queue(root!);
    }

    void Apply(TopLevel root, double position) {
        Position = position;
        var (shrink, travel) = kind switch {
            MotionKind.Dialog => (.22, .48),
            MotionKind.Page => (.052, .135),
            MotionKind.Pane => (.035, .10),
            _ => (.015, .045),
        };
        double remaining = 1 - position;
        var centre = surface.GetVisualParent()?.TranslatePoint(surface.Bounds.Center, root) ?? root.Bounds.Center;
        var delta = new Vector(Origin.X * root.Bounds.Width - centre.X, Origin.Y * root.Bounds.Height - centre.Y);
        double scale = 1 - remaining * shrink;
        transform.Matrix = Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(
            delta.X * remaining * travel, delta.Y * remaining * travel);
        surface.Opacity = position;
        if (scrim != null) scrim.Opacity = position;
    }

    internal void Finish() {
        if (!IsRunning) return;
        IsRunning = false;
        deadline?.Dispose();
        deadline = null;
        var after = closed;
        closed = null;
        Position = 1;
        if (ReferenceEquals(surface.RenderTransform, transform)) surface.RenderTransform = null;
        surface.Opacity = 1;
        if (scrim != null) scrim.Opacity = 1;
        after?.Invoke();
        Settled?.Invoke();
    }
}

// Logical navigation is synchronous. The outgoing surface may remain painted for
// a few frames but cannot take focus, intercept input or run stale cleanup.
internal sealed class MotionSurface {
    readonly Control host;
    internal WorkspaceMotion Motion { get; }
    internal bool Active => host.IsVisible && !Motion.Leaving;
    internal bool Entering => Motion.IsRunning && !Motion.Leaving;
    WeakReference<InputElement>? previousFocus;

    internal MotionSurface(Control host, MotionKind kind, Control? content = null, Control? scrim = null) {
        this.host = host;
        Motion = new WorkspaceMotion(content ?? host, kind, scrim, host);
    }

    internal void Show(MotionOrigin origin) {
        if (Active) return;
        var top = TopLevel.GetTopLevel(host);
        previousFocus = top?.FocusManager?.GetFocusedElement() is InputElement focus ? new(focus) : null;
        host.IsVisible = true;
        host.IsHitTestVisible = true;
        if (Motion.Leaving) Motion.Return();
        else Motion.Enter(origin);
    }

    internal void Hide(Action? released = null) {
        if (!Active) return;
        host.IsHitTestVisible = false;
        var top = TopLevel.GetTopLevel(host);
        if (host.IsKeyboardFocusWithin) top?.Focus();
        Motion.Leave(() => {
            host.IsVisible = false;
            released?.Invoke();
        });
    }

    internal void RestoreFocus(Control fallback) {
        if (previousFocus == null || !previousFocus.TryGetTarget(out var target) || !target.IsEffectivelyVisible ||
            !target.IsEffectivelyEnabled || TopLevel.GetTopLevel(target) != TopLevel.GetTopLevel(fallback) ||
            !target.Focus()) fallback.Focus();
        previousFocus = null;
    }
}
