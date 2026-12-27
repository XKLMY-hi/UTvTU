using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using UTvTU.Next.Controls;
using static UTvTU.Next.Controls.NextControls;

namespace UTvTU.Next;

public sealed class AlbumDeck : Panel {
    internal enum Spread { Stack, Fan, Orbit }
    internal readonly record struct Pose(double X, double Y, double Angle);
    readonly Stopwatch deal = new();
    Spread spread;
    bool reduced;
    internal bool Dealing { get; private set; }

    // X and Y are offsets in sleeve widths from the centre of the deck.
    internal static Pose Target(Spread mode, int index, int count) {
        double depth = (double)index / (count - 1);
        if (mode == Spread.Fan) {
            double angle = (depth - .5) * .44;
            return new(1.65 * Math.Sin(angle), 1.65 * (1 - Math.Cos(angle)), angle);
        }
        if (mode == Spread.Orbit) {
            if (index == 0) return default;
            double angle = (index - 1) * Math.Tau / (count - 1) - Math.PI / 4;
            return new(.52 * Math.Cos(angle), .52 * Math.Sin(angle), .32 * Math.Cos(angle));
        }
        return new((depth - .5) * .34, (.5 - depth) * .14, (depth - .35) * .39);
    }

    public void ShowProjects(StartPage page, bool reduceMotion) {
        Children.Clear();
        reduced = reduceMotion;
        // A single demo gets a small stack of plain backing sleeves.
        spread = page.Projects.Count == 0 ? Spread.Stack : (Spread)Random.Shared.Next(3);
        int count = Math.Clamp(page.Projects.Count, 3, 5);
        for (int i = 0; i < count; ++i) {
            var project = i < page.Projects.Count ? page.Projects[i] : null;
            bool demo = i == 0 && project == null;
            Action? open = project != null ? () => page.Load(project.Path) : demo ? page.Demo : null;
            var card = new AlbumSleeve(project?.Name ?? (demo ? "UTvTU.utv" : ""), open, reduceMotion, project?.Album);
            card.ZIndex = count - i;
            Children.Add(card);
        }
        Dealing = !reduced;
        deal.Restart();
        if (Dealing) TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Animate);
    }

    void Animate(TimeSpan _) {
        if (!this.IsAttachedToVisualTree()) return;
        Dealing = deal.ElapsedMilliseconds < 800;
        PositionCards(Bounds.Size);
        if (Dealing) TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Animate);
        else foreach (AlbumSleeve sleeve in Children) sleeve.Ready();
    }

    protected override Size MeasureOverride(Size availableSize) {
        foreach (var card in Children) card.Measure(new Size(300, 300));
        return default;
    }

    protected override Size ArrangeOverride(Size finalSize) {
        foreach (var card in Children)
            card.Arrange(new Rect(finalSize.Width / 2 - 150, finalSize.Height / 2 - 150, 300, 300));
        PositionCards(finalSize);
        return finalSize;
    }

    void PositionCards(Size size) {
        // Include the full record travel, the corners of the rotating jacket and its shadow.
        double halfWidth = .5, halfHeight = .5;
        for (int i = 0; i < Children.Count; i++) {
            var p = Target(spread, i, Children.Count);
            double extent = .5 * (Math.Abs(Math.Sin(p.Angle)) + Math.Cos(p.Angle));
            halfWidth = Math.Max(halfWidth, Math.Max(Math.Abs(p.X) + extent, p.X + .84));
            halfHeight = Math.Max(halfHeight, Math.Abs(p.Y) + extent);
        }
        double side = Math.Max(0, Math.Min(360, Math.Min((size.Width - 32) / (2 * halfWidth),
            (size.Height - 28) / (2 * halfHeight))));
        for (int i = 0; i < Children.Count; ++i) {
            var p = Target(spread, i, Children.Count);
            double delay = (Children.Count - 1 - i) * 80;
            double progress = Dealing ? Ease((deal.Elapsed.TotalMilliseconds - delay) / 480) : 1;
            ((AlbumSleeve)Children[i]).Move(p, side, progress);
        }
    }

    internal static double Ease(double t) {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }
}

public static class AlbumColors {
    static readonly IBrush[] colors = { Brushes.White, Brush.Parse("#333333"), Brush.Parse("#B5B7A0"), Brush.Parse("#C7C7C7") };
    public static IBrush Paper(int index) => colors[Math.Clamp(index, 0, colors.Length - 1)];
    public static IBrush Ink(int index) => index == 1 ? Brushes.White : Brushes.Black;
}

internal sealed class AlbumSleeve : Grid {
    readonly MatrixTransform pose = new();
    readonly TranslateTransform slide = new();
    readonly bool reduced;
    int generation;
    internal double Extension => slide.X;

    internal AlbumSleeve(string file, Action? open, bool reduceMotion, (string Name, int Template, string Jpeg)? album = null) {
        reduced = reduceMotion;
        RenderTransformOrigin = RelativePoint.Center;
        RenderTransform = pose;
        var jacket = new Border {
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("Next.Line"),
            BorderThickness = new(1),
            BoxShadow = BoxShadows.Parse("2 6 13 #31000000, 0 1 2 #40000000")
        };
        if (album == null || open == null)
            jacket[!Border.BackgroundProperty] = new DynamicResourceExtension(open == null ? "Next.Back" : "Next.Paper");
        if (open == null) {
            IsHitTestVisible = false;
            Children.Add(jacket);
            return;
        }

        var title = Path.GetFileNameWithoutExtension(file).Trim();
        if (album is { Name.Length: > 0 } saved) title = saved.Name;
        string initial = title.Length == 0 ? "♪" : StringInfo.GetNextTextElement(title).ToUpperInvariant();
        var disc = Vinyl(initial);
        disc.RenderTransform = slide;
        disc.PointerPressed += (_, e) => {
            if (e.GetCurrentPoint(disc).Properties.IsLeftButtonPressed) open();
        };
        Children.Add(disc);
        var face = new Grid();
        IBrush? ink = album is { } cover ? AlbumColors.Ink(cover.Template) : null;
        var letter = Label(initial, 150, FontWeight.SemiBold, fixedInk: ink);
        letter.HorizontalAlignment = HorizontalAlignment.Center;
        letter.Margin = new Thickness(12, 0, 12, 18);
        if (album is { } art) {
            jacket.Background = AlbumColors.Paper(art.Template);
            if (art.Jpeg.Length > 0) {
                try {
                    using var input = new MemoryStream(Convert.FromBase64String(art.Jpeg));
                    var bitmap = Avalonia.Media.Imaging.Bitmap.DecodeToWidth(input, 512);
                    face.Children.Add(new Image { Source = bitmap, Stretch = Stretch.UniformToFill });
                    face.Children.Add(new Border {
                        Background = new LinearGradientBrush {
                            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                            GradientStops = {
                                new GradientStop(Color.Parse("#99000000"), 0),
                                new GradientStop(Colors.Transparent, .2),
                                new GradientStop(Colors.Transparent, .74),
                                new GradientStop(Color.Parse("#BD000000"), 1)
                            }
                        }
                    });
                    DetachedFromVisualTree += (_, _) => bitmap.Dispose();
                    letter.IsVisible = false;
                    ink = Brushes.White;
                } catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException or IOException) {
                    // Old or damaged previews fall back to the project initial.
                }
            }
        }
        face.Children.Add(letter);
        var imprint = Label("UTvTU   /   NEXT", 10, FontWeight.SemiBold, "Next.Muted", ink);
        imprint.VerticalAlignment = VerticalAlignment.Top;
        imprint.Margin = new Thickness(18, 15);
        face.Children.Add(imprint);
        var band = new Grid {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12, Height = 40
        };
        var caption = Label(title, 15, FontWeight.Medium, fixedInk: ink);
        band.Children.Add(caption);
        var format = Label(Path.GetExtension(file).TrimStart('.').ToUpperInvariant(), 11, FontWeight.Bold, "Next.Muted", ink);
        Grid.SetColumn(format, 1);
        band.Children.Add(format);
        face.Children.Add(new Border {
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("Next.Line"),
            BorderThickness = new(0, 1, 0, 0), Margin = new Thickness(18, 0, 18, 4),
            VerticalAlignment = VerticalAlignment.Bottom, Child = band
        });
        jacket.Child = face;
        Children.Add(jacket);
        var button = ActionButton(file, new Panel(), 300, 300, open, radius: 0, kind: ButtonKind.Album);
        Children.Add(button);
        var light = new RadialGradientBrush {
            RadiusX = new RelativeScalar(.62, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(.62, RelativeUnit.Relative),
            GradientStops = {
                new GradientStop(Colors.White, 0),
                new GradientStop(Color.Parse("#00FFFFFF"), 1)
            }
        };
        var highlight = new Border {
            BorderBrush = light, BorderThickness = new Thickness(2),
            IsHitTestVisible = false, IsVisible = false
        };
        highlight.Child = new Border { Background = light, Opacity = .09 };
        Children.Add(highlight);
        void Illuminate(PointerEventArgs e) {
            if (Parent is AlbumDeck { Dealing: true }) return;
            var point = e.GetPosition(this);
            highlight.IsVisible = new Rect(Bounds.Size).Contains(point);
            if (!highlight.IsVisible) return;
            light.Center = light.GradientOrigin = reduced ? RelativePoint.Center :
                new RelativePoint(point.X / Bounds.Width, point.Y / Bounds.Height, RelativeUnit.Relative);
        }
        PointerMoved += (_, e) => Illuminate(e);
        PointerEntered += (_, e) => {
            Illuminate(e);
            Reveal(true);
        };
        PointerExited += (_, _) => {
            highlight.IsVisible = false;
            Reveal(false);
        };
    }

    internal void Move(AlbumDeck.Pose p, double side, double progress) {
        pose.Matrix = Matrix.CreateScale(side / 300, side / 300) * Matrix.CreateRotation(p.Angle * progress)
            * Matrix.CreateTranslation(p.X * side * progress, p.Y * side * progress);
    }

    internal void Ready() {
        if (IsPointerOver && IsHitTestVisible) Reveal(true);
    }

    void Reveal(bool show) {
        if (Parent is AlbumDeck { Dealing: true }) return;
        double from = slide.X;
        double to = show ? 100 : 0;
        int token = ++generation;
        var clock = Stopwatch.StartNew();
        void Frame(TimeSpan _) {
            if (token != generation || !this.IsAttachedToVisualTree()) return;
            double t = reduced ? 1 : AlbumDeck.Ease(clock.Elapsed.TotalMilliseconds / (show ? 300 : 600));
            slide.X = from + (to - from) * t;
            if (t < 1) TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Frame);
        }
        Frame(default);
    }

    static Border Vinyl(string initial) {
        var art = new Grid { Width = 280, Height = 280 };
        art.Children.Add(Glyph(Artwork.Vinyl, 280, 280, "Next.Vinyl"));
        foreach (int diameter in new[] { 234, 246, 258, 270, 134 }) {
            art.Children.Add(new Border {
                Width = diameter, Height = diameter, CornerRadius = new(140),
                BorderBrush = Brush.Parse(diameter == 134 ? "#555555" : "#393939"),
                BorderThickness = new Thickness(diameter == 134 ? 1 : .7)
            });
        }
        var letter = Label(initial, 66, ink: "Next.Vinyl");
        letter.HorizontalAlignment = HorizontalAlignment.Center;
        art.Children.Add(new Border { Width = 124, Height = 124, CornerRadius = new(62),
            BorderThickness = new(8), BorderBrush = Brush.Parse("#CCCCCC"), Background = Brushes.White, Child = letter });
        art.Children.Add(new Border { Width = 6, Height = 6, CornerRadius = new(3), Background = Brush.Parse("#161616") });
        return new Border { Width = 280, Height = 280, CornerRadius = new(140), ClipToBounds = true,
            Background = Brush.Parse("#232323"), Child = art };
    }
}
