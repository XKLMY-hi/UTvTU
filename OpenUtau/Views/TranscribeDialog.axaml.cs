using Avalonia.Controls;
using Avalonia.Input;
using OpenUtau.App.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.ViewModels;

namespace OpenUtau.App.Views {
    public partial class TranscribeDialog : WorkspaceToolView {
        public bool Confirmed { get; private set; }

        public TranscribeDialog() {
            InitializeComponent();
            Width = 490;
        }

        void OnOkClicked(object? sender, RoutedEventArgs e) {
            Confirmed = true;
            Close();
        }

        void OnCancelClicked(object? sender, RoutedEventArgs e) {
            Close();
        }

        async void OnInstallModel(object? sender, RoutedEventArgs e) {
            if (sender is Avalonia.Controls.Button { Tag: string id } && WindowHost is MainWindow main) {
                Close();
                await main.OfferRequiredPackages(new[] { id });
            }
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.Key == Key.Escape) {
                e.Handled = true;
                Close();
            } else if (e.Key == Key.Return) {
                var vm = DataContext as TranscribeViewModel;
                if (vm?.CanRun == true) {
                    e.Handled = true;
                    Confirmed = true;
                    Close();
                }
            } else {
                base.OnKeyDown(e);
            }
        }
    }
}
