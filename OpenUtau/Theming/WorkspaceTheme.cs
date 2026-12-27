using System;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using UTvTU.Next.Theming;

namespace OpenUtau.Theming;

// 只在编辑器子树内给尚未迁移的控件提供 NEXT 颜色。监听宿主，避免写回同一个资源字典。
public static class WorkspaceTheme {
    public static void Attach(Window host, Control editor) {
        var subscriptions = new CompositeDisposable();
        host.Closed += (_, _) => subscriptions.Dispose();
        editor.Resources["Md3ReducedMotion"] = true;
        foreach (var duration in new[] { "EffectsFast", "EffectsDefault", "EffectsSlow",
                                        "SpatialFast", "SpatialDefault", "SpatialSlow" }) {
            editor.Resources["Md3Motion" + duration] = TimeSpan.Zero;
        }

        void Map(NextColor role, params string[] aliases) {
            subscriptions.Add(host.GetResourceObservable(NextPalette.Key(role))
                .DistinctUntilChanged().Subscribe(value => {
                    if (value is not IBrush brush) return;
                    foreach (var alias in aliases) {
                        editor.Resources["md3." + alias] = brush;
                        if (brush is ISolidColorBrush solid) editor.Resources["md3.color." + alias] = solid.Color;
                    }
                }));
        }
        Map(NextColor.StudioBase, "surface", "background");
        Map(NextColor.StudioPanel, "surface-container", "surface-container-low");
        Map(NextColor.StudioCanvas, "surface-container-lowest");
        Map(NextColor.StudioTool, "surface-container-high", "tertiary-container", "error-container");
        Map(NextColor.StudioTab, "surface-container-highest");
        Map(NextColor.StudioText, "on-surface", "on-background", "on-tertiary-container");
        Map(NextColor.StudioMuted, "on-surface-variant", "outline");
        Map(NextColor.Line, "outline-variant");
        Map(NextColor.Selection, "primary-container", "secondary-container");
        Map(NextColor.OnSelection, "on-primary-container", "on-secondary-container");
        Map(NextColor.StudioAction, "primary", "secondary", "tertiary");
        Map(NextColor.OnPrimary, "on-primary", "on-secondary", "on-tertiary");
        Map(NextColor.Warning, "error", "on-error-container");
        Map(NextColor.StudioPanel, "on-error");
    }
}
