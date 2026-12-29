using System;
using Avalonia;
using Avalonia.Controls;

namespace OpenUtau.App.Controls {
    public sealed class WorkspaceHeader : Panel {
        public static readonly StyledProperty<double> CaptionInsetProperty =
            AvaloniaProperty.Register<WorkspaceHeader, double>(nameof(CaptionInset), 0,
                validate: value => double.IsFinite(value) && value >= 0);
        public double CaptionInset { get => GetValue(CaptionInsetProperty); set => SetValue(CaptionInsetProperty, value); }
        public static readonly StyledProperty<bool> PageModeProperty =
            AvaloniaProperty.Register<WorkspaceHeader, bool>(nameof(PageMode));
        public bool PageMode { get => GetValue(PageModeProperty); set => SetValue(PageModeProperty, value); }
        public static readonly StyledProperty<bool> HomeModeProperty =
            AvaloniaProperty.Register<WorkspaceHeader, bool>(nameof(HomeMode));
        public bool HomeMode { get => GetValue(HomeModeProperty); set => SetValue(HomeModeProperty, value); }
        static WorkspaceHeader() { AffectsMeasure<WorkspaceHeader>(CaptionInsetProperty, PageModeProperty, HomeModeProperty); }
        // Shell child order follows keyboard traversal. The last child paints behind the transport.
        enum Slot { Menu, Title, Transport, Actions, Utilities, Rail }
        Control Item(Slot slot) => Children[(int)slot];
        double WidthOf(Slot slot) => Item(slot).DesiredSize.Width;
        const double Inset = 13, Gap = 6;
        const double CompactThreshold = 900;
        static double TransportPadding(double width) => width < CompactThreshold ? 6 : 12;

        public WorkspaceHeader() {
            // Leave room for the clock at 800 DIP, including long localized render labels.
            // Preserve the existing controls so their focus and menu state survive a resize.
            SizeChanged += (_, args) => Classes.Set("compact", args.NewSize.Width < CompactThreshold);
        }

        const double TitleY = 8, RailY = 52, RailHeight = 54, TotalHeight = RailY + RailHeight + Gap;

        protected override Size MeasureOverride(Size availableSize) {
            double inner = Math.Max(0, availableSize.Width - 2 * Inset);
            double padding = TransportPadding(availableSize.Width);
            double title = Math.Max(0, inner - CaptionInset);
            Item(Slot.Utilities).Measure(new Size(title, 36));
            double menu = Math.Max(0, title - WidthOf(Slot.Utilities) - Gap);
            Item(Slot.Menu).Measure(new Size(menu, 36));
            double titleSpace = Math.Max(0, menu - WidthOf(Slot.Menu) - Gap);
            // A fixed Width on the caption can otherwise exceed DesiredSize when
            // arranged. Reserve the native caption buttons and both command groups.
            Item(Slot.Title).MaxWidth = Math.Min(400, titleSpace);
            Item(Slot.Title).Measure(new Size(titleSpace, 36));
            Item(Slot.Rail).Measure(new Size(inner, RailHeight));
            Item(Slot.Actions).Measure(new Size(inner, RailHeight));
            Item(Slot.Transport).Measure(new Size(Math.Max(0, inner - WidthOf(Slot.Actions) - 2 * padding - Gap), RailHeight));
            double required = Math.Max(WidthOf(Slot.Menu) + WidthOf(Slot.Utilities) + Gap + CaptionInset,
                WidthOf(Slot.Transport) + WidthOf(Slot.Actions) + 2 * padding + Gap);
            return new Size(Math.Min(availableSize.Width, required + 2 * Inset), HomeMode ? 62 : TotalHeight);
        }

        protected override Size ArrangeOverride(Size size) {
            double right = size.Width - Inset;
            double padding = TransportPadding(size.Width);
            void Align(Slot slot, double y, double height, double? end = null) {
                double w = WidthOf(slot);
                Item(slot).Arrange(new Rect(end.HasValue ? end.Value - w : Inset, y, w, height));
            }
            double top = HomeMode ? 16 : TitleY;
            Align(Slot.Menu, top, 36);
            Align(Slot.Utilities, top, 36, right - CaptionInset);
            Align(Slot.Title, top, 36, right - CaptionInset - WidthOf(Slot.Utilities) - Gap);
            Item(Slot.Rail).Arrange(new Rect(Inset, RailY, Math.Max(0, right - Inset), RailHeight));
            double space = Math.Max(0, right - Inset - 2 * padding - Gap - WidthOf(Slot.Actions));
            Item(Slot.Transport).Arrange(new Rect(Inset + padding, RailY, Math.Min(space, 646), RailHeight));
            Align(Slot.Actions, RailY, RailHeight, right - padding);
            return size;
        }
    }
}
