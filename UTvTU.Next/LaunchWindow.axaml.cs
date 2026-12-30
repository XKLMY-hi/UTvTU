using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using UTvTU.Next.Controls;
using static UTvTU.Next.Controls.NextControls;

namespace UTvTU.Next;

public record RecentProject(string Name, string Path, string Date) {
    public (string Name, int Template, string Jpeg)? Album { get; init; }
    public string? Summary { get; init; }
}
public record StartPage(IReadOnlyList<RecentProject> Projects, string Version, string? Recovery,
    Func<string, string> Text, Action New, Action Open, Action<string> Load, Action More, Action<string[]> Drop, Action Demo);

public partial class LaunchWindow : Window {
    const double ShadowMargin = 18;
    static readonly BoxShadows Shadow = BoxShadows.Parse("0 4 14 #38000000, 0 1 3 #30000000");
    StartPage? page;
    bool? narrow;

    public LaunchWindow() {
        InitializeComponent();
        Width = Loading.Width + 2 * ShadowMargin;
        Height = Loading.Height + 2 * ShadowMargin;
        UpdateFrame();
        var logo = Glyph(Artwork.Wordmark, 330, 120);
        var next = Glyph(Artwork.Next, 28, 12);
        var credit = Glyph(Artwork.Credit, 82, 12);
        var dot = new Border { Width = 4, Height = 4, [!Border.BackgroundProperty] = new DynamicResourceExtension("Next.Ink"), CornerRadius = new(2) };
        Loading.Children.Add(logo);
        Loading.Children.Add(next);
        Loading.Children.Add(credit);
        Loading.Children.Add(dot);
        Place(logo, 26, 71, .52);
        Place(next, 198, 112);
        Place(credit, 29, 22);
        Place(dot, 110, 24);
        SetStage(0, "UTvTU NEXT");
        CreateResizeHandles();
    }

    public void SetStage(int index, string message) {
        if (page != null) return;
        Symbol.Data = Geometry.Parse(index switch { 0 => Artwork.Music, 1 => Artwork.Activity, _ => Artwork.Drum });
        Progress.Width = index switch { 0 => 48, 1 => 100, 2 => 154, _ => 200 };
        Status.Text = message;
    }

    static void Place(Control item, double x, double y, double scale = 1) {
        Canvas.SetLeft(item, x);
        Canvas.SetTop(item, y);
        if (scale != 1) item.RenderTransform = new ScaleTransform(scale, scale);
    }

    public void Present(StartPage model, bool reduceMotion, LaunchWindow? token = null) {
        if (page != null) throw new InvalidOperationException("Launch already completed.");
        page = model;
        BuildActions(model);
        // Size the hidden destination on the token's monitor before its first native frame.
        var source = token ?? this;
        var area = source.Screens.ScreenFromWindow(source)?.WorkingArea;
        var scaling = source.RenderScaling;
        double scale = area is { } screen
            ? Math.Min(1, Math.Min(screen.Width / (1200 * scaling), screen.Height / (750 * scaling))) : 1;
        var center = source.Position + PixelPoint.FromPoint(new Point(source.Width / 2, source.Height / 2), scaling);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Loading.IsVisible = false;
        Surface[!Border.BackgroundProperty] = new DynamicResourceExtension("Next.Surface");
        CanResize = true;
        MinWidth = Math.Min(480, 1200 * scale);
        MinHeight = Math.Min(540, 750 * scale);
        Width = 1200 * scale;
        Height = 750 * scale;
        Position = new PixelPoint(center.X - (int)Math.Round(Width * scaling / 2),
            center.Y - (int)Math.Round(Height * scaling / 2));
        Welcome.IsVisible = true;
        UpdateFrame();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, OnDrop);
        void StartDeck() => Albums.ShowProjects(model, reduceMotion);
        if (IsVisible) StartDeck();
        else Opened += (_, _) => StartDeck();
    }

    void BodyChanged(object? sender, SizeChangedEventArgs e) {
        bool column = e.NewSize.Width < 744;
        Hints.IsVisible = e.NewSize.Width >= 720;
        if (narrow == column) return;
        narrow = column;
        Body.ColumnDefinitions = new ColumnDefinitions(column ? "*" : "3*,2*");
        Body.RowDefinitions = new RowDefinitions(column ? "2*,3*" : "*");
        Grid.SetColumn(Browser, column ? 0 : 1);
        Grid.SetRow(Browser, column ? 1 : 0);
        Browser.Margin = column ? new Thickness(0, 4) : new Thickness(16, 8);
    }

    void CreateResizeHandles() {
        var edges = new (WindowEdge Edge, StandardCursorType Cursor)[] {
            (WindowEdge.NorthWest, StandardCursorType.TopLeftCorner),
            (WindowEdge.North, StandardCursorType.TopSide),
            (WindowEdge.NorthEast, StandardCursorType.TopRightCorner),
            (WindowEdge.West, StandardCursorType.LeftSide),
            (WindowEdge.East, StandardCursorType.RightSide),
            (WindowEdge.SouthWest, StandardCursorType.BottomLeftCorner),
            (WindowEdge.South, StandardCursorType.BottomSide),
            (WindowEdge.SouthEast, StandardCursorType.BottomRightCorner)
        };
        for (int i = 0; i < edges.Length; i++) {
            int cell = i < 4 ? i : i + 1;
            var (edge, cursor) = edges[i];
            var handle = new Border { Background = Brushes.Transparent, Cursor = new Cursor(cursor) };
            if (cell % 2 == 0) {
                // Keep the diagonal grip inside the rounded corner.
                Grid.SetColumnSpan(handle, 3);
                Grid.SetRowSpan(handle, 3);
                handle.Width = handle.Height = 23;
                handle.HorizontalAlignment = cell % 3 == 0 ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Right;
                handle.VerticalAlignment = cell < 3 ? Avalonia.Layout.VerticalAlignment.Top : Avalonia.Layout.VerticalAlignment.Bottom;
                handle.ZIndex = 1;
            } else {
                Grid.SetColumn(handle, cell % 3);
                Grid.SetRow(handle, cell / 3);
            }
            handle.PointerPressed += (_, e) => {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                BeginResizeDrag(edge, e);
            };
            Edges.Children.Add(handle);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty && Edges != null) UpdateFrame();
    }

    void UpdateFrame() {
        Edges.IsVisible = Welcome.IsVisible && WindowState == WindowState.Normal;
        bool normal = WindowState != WindowState.Maximized;
        Frame.Margin = new Thickness(normal ? ShadowMargin : 0);
        Frame.BoxShadow = normal ? Shadow : default;
        Frame.CornerRadius = Surface.CornerRadius = new CornerRadius(!normal ? 0 : Loading.IsVisible ? 25 : 8);
    }

    void TitlePressed(object? sender, PointerPressedEventArgs e) {
        if (e.Source != TitleBar || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) ToggleSize();
        else BeginMoveDrag(e);
    }

    void ToggleSize() {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    void BuildActions(StartPage p) {
        var t = p.Text;
        Browser.Bind(p);
        Hints.Text = t("next.hints");
        var version = ActionButton(t("next.classic"), Label(p.Version, 11, FontWeight.SemiBold),
            190, 30, p.More, kind: ButtonKind.Plain);
        ToolTip.SetTip(version, t("next.classic"));
        VersionArea.Children.Add(version);
        void CaptionButton(string name, string icon, int size, Action action) =>
            Caption.Children.Add(ActionButton(name, Glyph(icon, size, size), 38, 38, action, kind: ButtonKind.Plain));
        CaptionButton(t("next.min"), Artwork.Minus, 17, () => WindowState = WindowState.Minimized);
        CaptionButton(t("next.max"), Artwork.Square, 14, ToggleSize);
        CaptionButton(t("next.close"), Artwork.X, 18, Close);
    }

    protected void MountDialogs(Control host) {
        DialogSlot.Content = host;
        DialogSlot.IsVisible = true;
    }

    protected Control StartSurface => Welcome;

    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);
        if (!Welcome.IsEnabled || e.Handled || page == null) return;
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.N) page.New();
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.O) page.Open();
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.F) {
            Browser.ShowSearch();
        } else if (e.Key == Key.Escape && Browser.SearchBox.IsVisible) Browser.HideSearch();
        else return;
        e.Handled = true;
    }

    void OnDrop(object? sender, DragEventArgs e) {
        if (!Welcome.IsEnabled) return;
        var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath())
            .OfType<string>().Where(System.IO.File.Exists).ToArray();
        if (paths is not { Length: > 0 }) return;
        e.Handled = true;
        page?.Drop(paths);
    }
}
