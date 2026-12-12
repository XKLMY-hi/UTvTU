using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Shape = Avalonia.Controls.Shapes.Path;

namespace UTvTU.Next;

public record RecentProject(string Name, string Path, string Date);
public record StartPage(IReadOnlyList<RecentProject> Projects, string Version, string? Recovery,
    Func<string, string> Text, Action New, Action Open, Action<string> Load, Action More, Action<string[]> Drop, Action Demo);

public partial class LaunchWindow : Window {
    StartPage? page;
    bool closed;
    internal bool Dealing { get; private set; }

    public LaunchWindow() {
        InitializeComponent();
        var logo = Glyph(Artwork.Wordmark, 330, 120);
        var next = Glyph(Artwork.Next, 28, 12);
        var credit = Glyph(Artwork.Credit, 82, 12);
        var dot = new Border { Width = 4, Height = 4, Background = Brushes.Black, CornerRadius = new(2) };
        Loading.Children.Add(logo);
        Loading.Children.Add(next);
        Loading.Children.Add(credit);
        Loading.Children.Add(dot);
        Place(logo, 26, 71, .52);
        Place(next, 198, 112);
        Place(credit, 29, 22);
        Place(dot, 110, 24);
        SetStage(0, "UTvTU NEXT");
        Closed += (_, _) => closed = true;
    }

    static Shape Glyph(string data, double width, double height, string color = "#000000") => new() {
        Data = Geometry.Parse(data), Fill = Brush.Parse(color), Stretch = Stretch.None,
        Width = width, Height = height, RenderTransformOrigin = RelativePoint.TopLeft
    };

    public void SetStage(int index, string message) {
        if (page != null) return;
        Symbol.Data = Geometry.Parse(index switch { 0 => Artwork.Music, 1 => Artwork.Activity, _ => Artwork.Drum });
        Progress.Width = index switch { 0 => 48, 1 => 100, _ => 200 };
        Status.Text = message;
    }

    static void Place(Control item, double x, double y, double scale = 1) {
        Canvas.SetLeft(item, x);
        Canvas.SetTop(item, y);
        if (scale != 1) item.RenderTransform = new ScaleTransform(scale, scale);
    }

    public void Present(StartPage model, bool reduceMotion) {
        if (page != null) throw new InvalidOperationException("Launch already completed.");
        page = model;
        BuildActions(model);
        var area = Screens.ScreenFromWindow(this)?.WorkingArea;
        double scale = area is { } screen
            ? Math.Min(1, Math.Min(screen.Width / (1200 * RenderScaling), screen.Height / (750 * RenderScaling))) : 1;
        var center = Position + PixelPoint.FromPoint(new Point(222, 87.5), RenderScaling);
        Loading.IsVisible = false;
        Surface.Background = Brush.Parse("#D9D9D9");
        Stage.Width = 1200;
        Stage.Height = 750;
        Width = 1200 * scale;
        Height = 750 * scale;
        Position = new PixelPoint(center.X - (int)Math.Round(Width * RenderScaling / 2),
            center.Y - (int)Math.Round(Height * RenderScaling / 2));
        TitleBar.IsVisible = Actions.IsVisible = Footer.IsVisible = true;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, OnDrop);
        Deal(model, reduceMotion, Random.Shared.Next(3));
    }

    static double Smooth(double t) {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    void TitlePressed(object? sender, PointerPressedEventArgs e) {
        if (e.Source != TitleBar || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) ToggleSize();
        else BeginMoveDrag(e);
    }

    void ToggleSize() {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        Surface.CornerRadius = new CornerRadius(WindowState == WindowState.Maximized ? 0 : 25);
    }

    Button ActionButton(string label, Control content, double w, double h, Action click, int radius = 10, bool plain = false) {
        var button = new Button {
            Theme = (ControlTheme)Resources["ActionTheme"]!, Content = content,
            Width = w, Height = h, Margin = default, Padding = default, MinWidth = 0, MinHeight = 0,
            Background = plain ? Brushes.Transparent : Brush.Parse("#E7E7E7"), Foreground = Brushes.Black,
            BorderThickness = default, CornerRadius = new CornerRadius(radius)
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    static TextBlock Label(string text, double size, FontWeight weight = FontWeight.Normal) =>
        new() { Text = text, FontSize = size, FontWeight = weight, Foreground = Brushes.Black,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

    void BuildActions(StartPage p) {
        var t = p.Text;
        StartTitle.Text = t("welcome.start");
        RecentTitle.Text = t("welcome.recent");
        Hints.Text = t("next.hints");
        SearchBox.PlaceholderText = t("welcome.search.placeholder");
        void Add(Control c, double x, double y) {
            Actions.Children.Add(c);
            Canvas.SetLeft(c, x);
            Canvas.SetTop(c, y);
        }
        void Primary(string label, string icon, int size, int x, Action action) {
            var panel = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 12 };
            panel.Children.Add(Glyph(icon, size, size));
            panel.Children.Add(Label(label, size == 20 ? 15 : 14, size == 20 ? FontWeight.Bold : FontWeight.SemiBold));
            Add(ActionButton(label, panel, 165, 50, action, 12), x, 49);
        }
        Primary(t("menu.file.new"), Artwork.FilePlus, 20, 12, p.New);
        Primary(t("next.open"), Artwork.FolderOpen, 19, 197, p.Open);
        if (p.Recovery is { } path) {
            string label = t("next.restore");
            var restore = ActionButton(label, Label(label, 13, FontWeight.Bold), 208, 32, () => p.Load(path));
            ToolTip.SetTip(restore, path);
            Add(restore, 12, 6);
        }
        Add(ActionButton(t("welcome.search.placeholder"), Glyph(Artwork.Search, 17, 17, "#555555"),
            36, 36, ToggleSearch, plain: true), 335, 498);
        var version = ActionButton(t("next.classic"), Label(p.Version, 11, FontWeight.SemiBold),
            190, 30, p.More, plain: true);
        ToolTip.SetTip(version, t("next.classic"));
        VersionArea.Children.Add(version);
        void CaptionButton(string name, string icon, int size, Action action) =>
            Caption.Children.Add(ActionButton(name, Glyph(icon, size, size, "#111111"), 38, 38, action, plain: true));
        CaptionButton(t("next.min"), Artwork.Minus, 17, () => WindowState = WindowState.Minimized);
        CaptionButton(t("next.max"), Artwork.Square, 14, ToggleSize);
        CaptionButton(t("next.close"), Artwork.X, 18, Close);
        Populate();
    }

    void Populate() {
        if (page is not { } p) return;
        string query = SearchBox.Text?.Trim() ?? "";
        Rows.Children.Clear();
        foreach (var item in p.Projects.Where(i => i.Path.Contains(query, StringComparison.OrdinalIgnoreCase))) {
            var details = new StackPanel { Spacing = 4, Width = 190 };
            details.Children.Add(Label(item.Name, 14, FontWeight.Bold));
            details.Children.Add(Label(item.Path, 11));
            var label = new Grid { Width = 282, ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            label.Children.Add(details);
            details.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            var date = Label(item.Date, 11);
            Grid.SetColumn(date, 1);
            label.Children.Add(date);
            var row = new Grid { Height = 65, ColumnDefinitions = new ColumnDefinitions("*,40") };
            var open = ActionButton(item.Name, label, 310, 65, () => p.Load(item.Path), plain: true);
            ToolTip.SetTip(open, item.Path);
            row.Children.Add(open);
            var menu = new ContextMenu();
            var copy = new MenuItem { Header = p.Text("next.copy") };
            copy.Click += async (_, _) => { if (Clipboard != null) await Clipboard.SetTextAsync(item.Path); };
            menu.Items.Add(copy);
            var more = ActionButton(p.Text("welcome.quicklinks"), Glyph(Artwork.Ellipsis, 18, 18, "#555555"),
                36, 36, () => menu.Open(row), plain: true);
            Grid.SetColumn(more, 1);
            row.Children.Add(more);
            Rows.Children.Add(new Border { Background = Brush.Parse("#E7E7E7"), CornerRadius = new(10), Child = row });
        }
        if (Rows.Children.Count == 0)
            Rows.Children.Add(Label(p.Text(query.Length == 0 ? "welcome.empty.folder" : "welcome.search.noresult"), 13));
        Scroller.Offset = default;
    }

    void ToggleSearch() {
        SearchBox.IsVisible = !SearchBox.IsVisible;
        if (SearchBox.IsVisible) SearchBox.Focus();
        else SearchBox.Text = "";
    }

    void OnSearch(object? sender, TextChangedEventArgs e) => Populate();

    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);
        if (e.Handled || page == null) return;
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.N) page.New();
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.O) page.Open();
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.F) {
            if (!SearchBox.IsVisible) ToggleSearch();
            SearchBox.Focus();
        } else if (e.Key == Key.Escape && SearchBox.IsVisible) ToggleSearch();
        else return;
        e.Handled = true;
    }

    void OnDrop(object? sender, DragEventArgs e) {
        var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath())
            .OfType<string>().Where(System.IO.File.Exists).ToArray();
        if (paths is not { Length: > 0 }) return;
        e.Handled = true;
        page?.Drop(paths);
    }
}
