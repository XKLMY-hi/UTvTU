using System;
using System.Linq;
using Avalonia.Media;
using Avalonia.Styling;
using UTvTU.Next.Theming;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using ReactiveUI;

namespace OpenUtau.App.Views {
    public partial class ThemeEditorWindow : WindowEx {
        protected override bool RoundedWorkspace => true;


        private static ThemeEditorWindow? _instance;

        public static bool IsOpen => _instance != null;

        internal ThemeEditorWindow(string customThemePath) {
            InitializeComponent();
            OpenUtau.Theming.WorkspaceTheme.Attach(this, ChildFrame);
            model = new ThemeEditorViewModel(customThemePath);
            DataContext = model;
            foreach (var role in featured) {
                var swatch = new Border { Height = 40, CornerRadius = new(6) };
                var caption = new TextBlock { Text = ThemeManager.GetString("themeeditor." + role),
                    FontSize = 11, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                var button = new Button {
                    Padding = new Thickness(3), Margin = new Thickness(0), CornerRadius = new(6),
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                    Content = new StackPanel { Spacing = 6, Children = { swatch, caption } },
                };
                button.Click += (_, _) => RolePicker.SelectedItem = role;
                Swatches.Children.Add(button);
                samples.Add((role, swatch));
            }
            RolePicker.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<NextColor>(
                (role, _) => new TextBlock { Text = ThemeManager.GetString("themeeditor." + role) });
            RolePicker.ItemsSource = featured.Concat(Enum.GetValues<NextColor>().Except(featured)).ToArray();
            RolePicker.SelectionChanged += (_, _) => UpdatePalette();
            DarkSwitch.IsCheckedChanged += (_, _) => UpdatePalette();
            Picker.ColorChanged += (_, _) => {
                if (updating || RolePicker.SelectedItem is not NextColor role) return;
                model.SetColor(role, Picker.Color);
                UpdatePalette();
            };
            RolePicker.SelectedItem = NextColor.Selection;
        }

        static readonly NextColor[] featured = { NextColor.StudioBase, NextColor.StudioPanel,
            NextColor.Selection, NextColor.StudioText, NextColor.Warning };
        readonly System.Collections.Generic.List<(NextColor Role, Border Sample)> samples = new();
        readonly ThemeEditorViewModel model;
        bool updating;

        void OnResetColor(object? sender, RoutedEventArgs e) {
            if (RolePicker.SelectedItem is not NextColor role) return;
            model.SetColor(role, null);
            UpdatePalette();
        }

        void UpdatePalette() {
            if (RolePicker.SelectedItem is not NextColor role) return;
            var variant = DarkSwitch.IsChecked == true ? ThemeVariant.Dark : ThemeVariant.Light;
            Color Read(NextColor key) => model.ResolveColor(key,
                ((ISolidColorBrush)this.FindResource(variant, NextPalette.Key(key))!).Color);
            updating = true;
            try {
                Picker.Color = Read(role);
                foreach (var item in samples) item.Sample.Background = new SolidColorBrush(Read(item.Role));
                Preview.Background = new SolidColorBrush(Read(NextColor.StudioBase));
                PanelPreview.Background = new SolidColorBrush(Read(NextColor.StudioPanel));
                PreviewTitle.Foreground = new SolidColorBrush(Read(NextColor.StudioText));
                SelectionPreview.Background = new SolidColorBrush(Read(NextColor.Selection));
                SampleText.Foreground = new SolidColorBrush(Read(NextColor.OnSelection));
            } finally { updating = false; }
        }

        void OnCancel(object? sender, RoutedEventArgs e) {
            Close();
        }

        void OnSave(object? sender, RoutedEventArgs e) {
            (DataContext as ThemeEditorViewModel)!.Save();
            Close();
        }

        void WindowClosing(object? sender, WindowClosingEventArgs e) {
            _instance = null;
            MessageBus.Current.SendMessage(new ThemeEditorStateChangedEvent());
            App.SetTheme();
        }

        public static void Show(string customThemePath) {
            if (_instance == null) {
                _instance = new ThemeEditorWindow(customThemePath);
                _instance.Show();
                MessageBus.Current.SendMessage(new ThemeEditorStateChangedEvent());
            } else {
                _instance.Activate();
            }
        }

    }
}
