using Avalonia.Controls;
using Avalonia.Input;
using OpenUtau.App.Controls;
using Avalonia.Interactivity;

namespace OpenUtau.App.Views {
    public partial class PasteParamDialog : WorkspaceToolView {
        public bool Apply { get; private set; } = false;

        public PasteParamDialog() {
            InitializeComponent();
            Width = 380;
        }

        private void OnCancel(object? sender, RoutedEventArgs e) => Close();

        private void OkButtonClick(object? sender, RoutedEventArgs e) {
            Finish();
        }

        private void Finish() {
            Apply = true;
            Close();
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.Key == Key.Escape) {
                e.Handled = true;
                Close();
            } else if (e.Key == Key.Enter) {
                e.Handled = true;
                Finish();
            } else {
                base.OnKeyDown(e);
            }
        }
    }
}
