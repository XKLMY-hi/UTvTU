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
    internal Button SearchButton { get; private set; } = null!;

    public ProjectBrowser() => InitializeComponent();

    public void Bind(StartPage page) {
        if (model != null) throw new InvalidOperationException("Bind a fresh project browser per visit.");
        model = page;
        var t = page.Text;
        StartTitle.Text = t("welcome.start");
        SearchBox.PlaceholderText = t("welcome.search.placeholder");
        void Add(string title, string icon, int size, Action action) {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            panel.Children.Add(Glyph(icon, size, size, "Next.OnPrimary"));
            panel.Children.Add(Label(title, 17, FontWeight.Bold, "Next.OnPrimary"));
            var button = ActionButton(title, panel, double.NaN, 50, action, radius: 13, kind: ButtonKind.Primary);
            Grid.SetColumn(button, Primary.Children.Count);
            Primary.Children.Add(button);
        }
        Add(t("menu.file.new"), Artwork.FilePlus, 20, page.New);
        Add(t("next.open"), Artwork.FolderOpen, 19, page.Open);
        if (page.Recovery is { } path) {
            var text = t("next.restore");
            var button = ActionButton(text, Label(text, 13, FontWeight.Bold), 176, 32, () => page.Load(path));
            ToolTip.SetTip(button, path);
            RestoreSlot.Content = button;
        }
        bool empty = page.Projects.Count == 0;
        RecentTitle.Text = t(empty ? "next.demo" : "welcome.recent");
        SearchButton = ActionButton(t("welcome.search.placeholder"), Glyph(Artwork.Search, 17, 17, "Next.Muted"),
            36, 36, () => { if (SearchBox.IsVisible) HideSearch(); else ShowSearch(); });
        Grid.SetColumn(SearchButton, 2);
        RecentHeader.Children.Add(SearchButton);
        SearchButton.IsVisible = Scroller.IsVisible = !empty;
        DemoSlot.IsVisible = empty;
        if (empty) {
            var entry = new StackPanel { Spacing = 5 };
            entry.Children.Add(Label("UTvTU.utv", 15, FontWeight.Bold));
            entry.Children.Add(Label(t("next.demoHint"), 12, ink: "Next.Muted"));
            DemoSlot.Content = ActionButton("UTvTU.utv", entry, double.NaN, 78, page.Demo, radius: 15);
            return;
        }
        // Reserve only the available space below the fixed actions.
        Scroller.MaxHeight = Math.Min(357, page.Projects.Count * 71 + 2);
        Populate();
    }

    void Populate() {
        if (model is not { } p) return;
        string query = SearchBox.Text?.Trim() ?? "";
        Rows.Children.Clear();
        foreach (var item in p.Projects.Where(i => i.Path.Contains(query, StringComparison.OrdinalIgnoreCase))) {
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
            var menu = new ContextMenu();
            var copy = new MenuItem { Header = p.Text("next.copy") };
            copy.Click += async (_, _) => { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(item.Path); };
            menu.Items.Add(copy);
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
        SearchBox.IsVisible = true;
        SearchBox.Focus();
    }

    internal void HideSearch() {
        SearchBox.IsVisible = false;
        SearchBox.Text = "";
        SearchButton.Focus();
    }

    void OnSearch(object? sender, TextChangedEventArgs e) => Populate();
}
