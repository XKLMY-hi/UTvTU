using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace UTvTU.Next;

public partial class LaunchWindow {
    internal readonly record struct Pose(double X, double Y, double Angle);

    // HTML frames rotate about the top left of a 328 x 338 box. Front first.
    internal static Pose[] LayoutFor(int layout) => layout switch {
        0 => new Pose[] { // WmqQP
            new(249.443, 182.375, 3), new(262.192, 172, 7), new(328.477, 139, 24)
        },
        1 => new Pose[] { // d6vpXi, frame offset (82,187) - (46,38)
            new(112, 210.973, -7), new(173, 189, 0), new(260.564, 172.783, 6),
            new(304.875, 178, 9), new(365.77, 189, 14)
        },
        _ => new Pose[] { // Mm2DI
            new(214, 206, 0), new(408.692, 32.101, 20), new(504.426, 250.508, 44),
            new(17.333, 515.269, -53), new(392.264, 58.582, 81)
        }
    };

    internal static string Initial(string file) {
        var title = Path.GetFileNameWithoutExtension(file).Trim();
        return title.Length == 0 ? "♪" : StringInfo.GetNextTextElement(title).ToUpperInvariant();
    }

    void Deal(StartPage model, bool reduceMotion, int layout) {
        var targets = LayoutFor(layout);
        var cards = new Canvas[targets.Length];
        Dealing = !reduceMotion;
        for (int i = targets.Length - 1; i >= 0; --i) {
            var project = model.Projects.ElementAtOrDefault(i);
            bool demo = i == model.Projects.Count;
            string name = project?.Name ?? (demo ? "UTvTU.utv" : "");
            Action? open = project != null ? () => model.Load(project.Path) : demo ? model.Demo : null;
            var card = Sleeve(name, open, reduceMotion);
            card.ZIndex = targets.Length - i;
            cards[i] = card;
        }
        // Tab order follows the visible stack, regardless of drawing order.
        foreach (var card in cards) Albums.Children.Add(card);
        var clock = Stopwatch.StartNew();
        void Frame(TimeSpan _) {
            if (closed) return;
            double elapsed = reduceMotion ? 800 : clock.Elapsed.TotalMilliseconds;
            for (int i = 0; i < cards.Length; i++) {
                double delay = (cards.Length - 1 - i) * 80;
                double t = Smooth((elapsed - delay) / 480);
                Pose p = targets[i];
                var card = cards[i];
                // Rotate around the sleeve centre during travel, converging to the exported pose.
                double radians = p.Angle * Math.PI / 180;
                var offset = new Vector(166 * Math.Cos(radians) - 168 * Math.Sin(radians),
                    166 * Math.Sin(radians) + 168 * Math.Cos(radians));
                Place(card, 214 + (p.X + offset.X - 380) * t, 206 + (p.Y + offset.Y - 374) * t);
                ((RotateTransform)card.RenderTransform!).Angle = p.Angle * t;
            }
            if (elapsed < 800) RequestAnimationFrame(Frame);
            else {
                Dealing = false;
                foreach (var card in cards) {
                    if (card.IsPointerOver) Reveal(card, true, reduceMotion);
                }
            }
        }
        Frame(default);
    }

    Canvas Sleeve(string file, Action? open, bool reduceMotion) {
        var card = new Canvas {
            Width = 328, Height = 338, RenderTransformOrigin = new RelativePoint(166, 168, RelativeUnit.Absolute),
            RenderTransform = new RotateTransform(), IsHitTestVisible = open != null
        };
        var face = new Canvas { Width = 300, Height = 300 };
        var letter = Label(Initial(file), 150);
        letter.HorizontalAlignment = HorizontalAlignment.Center;
        var cover = new Border { Width = 272, Height = 246, CornerRadius = new(16), Background = Brushes.White, Child = letter };
        Place(cover, 14, 12);
        face.Children.Add(cover);
        if (open != null) {
            var name = Label(file, 16, FontWeight.Medium);
            name.Width = 264;
            Place(name, 18, 267);
            face.Children.Add(name);
            var disc = Vinyl(Initial(file));
            Place(disc, 36, 28);
            card.Children.Add(disc);
            disc.PointerPressed += (_, e) => {
                if (e.GetCurrentPoint(disc).Properties.IsLeftButtonPressed) open();
            };
            card.PointerEntered += (_, _) => Reveal(card, true, reduceMotion);
            card.PointerExited += (_, _) => Reveal(card, false, reduceMotion);
        }
        var button = ActionButton(file, face, 300, 300, () => open?.Invoke());
        button.Theme = (ControlTheme)Resources["AlbumTheme"]!;
        button.Focusable = button.IsTabStop = open != null;
        Place(button, 16, 18);
        card.Children.Add(button);
        return card;
    }

    void Reveal(Canvas card, bool show, bool reduceMotion) {
        if (Dealing || card.Children[0] is not Border disc) return;
        double from = Canvas.GetLeft(disc);
        double to = show ? 136 : 36;
        var clock = Stopwatch.StartNew();
        disc.Tag = clock;
        void Frame(TimeSpan _) {
            if (closed || disc.Tag != clock) return;
            double t = reduceMotion ? 1 : Smooth(clock.Elapsed.TotalMilliseconds / (show ? 300 : 600));
            Canvas.SetLeft(disc, from + (to - from) * t);
            if (t < 1) RequestAnimationFrame(Frame);
            else disc.Tag = null;
        }
        Frame(default);
    }

    static Border Vinyl(string initial) {
        var art = new Grid { Width = 280, Height = 280 };
        art.Children.Add(Glyph(Artwork.Vinyl, 280, 280, "#232323"));
        foreach (int diameter in new[] { 234, 246, 258, 270, 134 }) {
            art.Children.Add(new Border {
                Width = diameter, Height = diameter, CornerRadius = new(140),
                BorderBrush = Brush.Parse(diameter == 134 ? "#555555" : "#393939"),
                BorderThickness = new Thickness(diameter == 134 ? 1 : .7)
            });
        }
        var letter = Label(initial, 66);
        letter.HorizontalAlignment = HorizontalAlignment.Center;
        art.Children.Add(new Border { Width = 124, Height = 124, CornerRadius = new(62),
            BorderThickness = new(8), BorderBrush = Brush.Parse("#CCCCCC"), Background = Brushes.White, Child = letter });
        art.Children.Add(new Border { Width = 6, Height = 6, CornerRadius = new(3), Background = Brush.Parse("#161616") });
        return new Border { Width = 280, Height = 280, CornerRadius = new(140), ClipToBounds = true,
            Background = Brush.Parse("#232323"), Child = art };
    }
}
