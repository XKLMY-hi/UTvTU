using System;
using System.Linq;
using Avalonia;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using UTvTU.Next.Controls;
using static UTvTU.Next.Controls.NextControls;

namespace UTvTU.Next;

public partial class ProjectBrowser : UserControl {
    StartPage? model;
    bool studio;
    int rowHeight = 48;
    internal Button SearchButton { get; private set; } = null!;

    public ProjectBrowser() => InitializeComponent();

    public void Bind(StartPage page, bool studio = false, bool returning = false) {
        if (model != null) throw new InvalidOperationException("Bind a fresh project browser per visit.");
        model = page;
        this.studio = studio;
        if (studio) {
            Layout.RowSpacing = 0;
            TopBar.IsVisible = page.Recovery != null;
            StartTitle.IsVisible = false;
            RecentHeader.Margin = default;
            RecentHeader.Height = 36;
            RecentTitle.FontSize = 16;
            RecentTitle.FontWeight = FontWeight.SemiBold;
            Grid.SetColumn(RecentTitle, 0);
            Layout.Children.Remove(Primary);
            Grid.SetRow(Primary, 0);
            Primary.ColumnDefinitions = new ColumnDefinitions("Auto,Auto");
            Primary.ColumnSpacing = 2;
            Grid.SetColumn(Primary, 1);
            RecentHeader.Children.Add(Primary);
            Rows.Spacing = 0;
            Scroller.Margin = Scroller.Padding = default;
            SearchBox.Height = 32;
            SearchBox.CornerRadius = new CornerRadius(7);
        }
        var t = page.Text;
        StartTitle.Text = t("welcome.start");
        SearchBox.PlaceholderText = t("welcome.search.placeholder");
        void Add(string title, string icon, int size, Action action) {
            if (studio) {
                var shortcut = ActionButton(title, Glyph(icon, 16, 16, "Next.StudioText"), 32, 32, action,
                    radius: 7, kind: ButtonKind.Plain);
                ToolTip.SetTip(shortcut, title);
                Grid.SetColumn(shortcut, Primary.Children.Count);
                Primary.Children.Add(shortcut);
                return;
            }
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            panel.Children.Add(Glyph(icon, size, size, "Next.OnPrimary"));
            panel.Children.Add(Label(title, 17, FontWeight.Bold, "Next.OnPrimary"));
            var button = ActionButton(title, panel, double.NaN, 50, action, radius: 13, kind: ButtonKind.Primary);
            Grid.SetColumn(button, Primary.Children.Count);
            Primary.Children.Add(button);
        }
        Add(t("menu.file.new"), Artwork.FilePlus, 20, page.New);
        if (!studio || returning) Add(t("next.open"), Artwork.FolderOpen, 19, page.Open);
        if (page.Recovery is { } path) {
            var text = t("next.restore");
            var button = ActionButton(text, Label(text, 13, FontWeight.Bold), 176, 32, () => page.Load(path));
            ToolTip.SetTip(button, path);
            RestoreSlot.Content = button;
        }
        bool empty = page.Projects.Count == 0;
        RecentTitle.Text = t(empty ? "next.demo" : studio ? "studio.recent" : "welcome.recent");
        SearchButton = ActionButton(t("welcome.search.placeholder"), Glyph(Artwork.Search, 17, 17, "Next.Muted"),
            studio ? 32 : 36, studio ? 32 : 36, () => { if (SearchBox.IsVisible) HideSearch(); else ShowSearch(); },
            radius: studio ? 7 : 10, kind: studio ? ButtonKind.Plain : ButtonKind.Standard);
        ToolTip.SetTip(SearchButton, t("welcome.search.placeholder"));
        Grid.SetColumn(SearchButton, 2);
        RecentHeader.Children.Add(SearchButton);
        SearchButton.IsVisible = Scroller.IsVisible = !empty;
        DemoSlot.IsVisible = empty;
        if (empty) {
            var entry = new StackPanel { Spacing = 5 };
            entry.Children.Add(Label("UTvTU.utv", 15, FontWeight.Bold));
            entry.Children.Add(Label(t("next.demoHint"), 12, ink: "Next.Muted"));
            DemoSlot.Content = ActionButton("UTvTU.utv", entry, double.NaN, studio ? 65 : 78, page.Demo, radius: studio ? 9 : 15);
            return;
        }
        // Reserve only the available space below the fixed actions.
        Scroller.MaxHeight = studio ? rowHeight * Math.Min(4, page.Projects.Count) : Math.Min(357, page.Projects.Count * 71 + 2);
        Populate();
    }

    public void SetCompact(bool compact) {
        if (!studio || model == null || model.Projects.Count == 0) return;
        int height = compact ? 35 : 48;
        if (height == rowHeight) return;
        rowHeight = height;
        Scroller.MaxHeight = rowHeight * Math.Min(4, model.Projects.Count);
        foreach (var item in Rows.Children.OfType<Border>()) {
            if (item.Child is Button button) button.Height = rowHeight - 1;
        }
    }

    void Populate() {
        if (model is not { } p) return;
        string query = SearchBox.Text?.Trim() ?? "";
        Rows.Children.Clear();
        foreach (var item in p.Projects.Where(i => i.Path.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    i.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))) {
            var menu = new ContextMenu();
            var copy = new MenuItem { Header = p.Text("next.copy") };
            copy.Click += async (_, _) => { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(item.Path); };
            menu.Items.Add(copy);
            if (studio) {
                var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12,
                    Margin = new Thickness(3, 0, 8, 0) };
                line.Children.Add(Label(item.Name, 13, FontWeight.Medium, "Next.StudioText"));
                var stamp = Label(item.Date, 12, ink: "Next.StudioMuted");
                Grid.SetColumn(stamp, 1);
                line.Children.Add(stamp);
                var link = ActionButton(item.Name, line, double.NaN, rowHeight - 1, () => p.Load(item.Path),
                    radius: 0, kind: ButtonKind.Plain);
                link.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                link.ContextMenu = menu;
                ToolTip.SetTip(link, item.Path);
                Rows.Children.Add(new Border {
                    [!Border.BorderBrushProperty] = new DynamicResourceExtension("Next.Line"),
                    BorderThickness = new Thickness(0, 1, 0, 0), Child = link,
                });
                continue;
            }
            var details = new StackPanel { Spacing = 4 };
            details.Children.Add(Label(item.Name, 14, FontWeight.Bold));
            details.Children.Add(Label(item.Path, 11, ink: "Next.Muted"));
            var label = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(12,0,0,0) };
            label.Children.Add(details);
            var date = Label(item.Date, 11, ink: "Next.Muted");
            Grid.SetColumn(date, 1);
            label.Children.Add(date);
            var row = new Grid { Height = 65, ColumnDefinitions = new ColumnDefinitions("*,48") };
            var open = ActionButton(item.Name, label, double.NaN, 65, () => p.Load(item.Path), radius: 15, kind: ButtonKind.Plain);
            open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            ToolTip.SetTip(open, item.Path);
            row.Children.Add(open);
            var more = ActionButton(p.Text("welcome.quicklinks"), Glyph(Artwork.Ellipsis, 18, 18, "Next.Muted"),
                36, 36, () => menu.Open(row));
            Grid.SetColumn(more, 1);
            row.Children.Add(more);
            Rows.Children.Add(new Border {
                [!Border.BackgroundProperty] = new DynamicResourceExtension("Next.Row"),
                CornerRadius = new(15), Child = row
            });
        }
        if (Rows.Children.Count == 0) Rows.Children.Add(Label(p.Text("welcome.search.noresult"), 13));
        Scroller.Offset = default;
    }

    public bool DismissSearch() {
        if (!SearchBox.IsVisible) return false;
        HideSearch();
        return true;
    }

    public void ShowSearch() {
        if (!SearchButton.IsVisible) return;
        if (studio) RecentTitle.IsVisible = false;
        SearchBox.IsVisible = true;
        SearchBox.Focus();
    }

    internal void HideSearch() {
        if (studio) RecentTitle.IsVisible = true;
        SearchBox.IsVisible = false;
        SearchBox.Text = "";
        SearchButton.Focus();
    }

    void OnSearch(object? sender, TextChangedEventArgs e) => Populate();
}
