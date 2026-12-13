using System;
using Avalonia.Controls;
using Avalonia.Input;
using OpenUtau.App.Controls;
using Avalonia.Interactivity;
using ReactiveUI;

namespace OpenUtau.App.Views {
    public partial class SliderDialog : WorkspaceToolView {
        public Action<double>? onFinish;

        void Dismiss(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close();

        public SliderDialog() {
            InitializeComponent();
            Width = 340;
        }
        public SliderDialog(string title, double value, double min, double max, double tick) {
            InitializeComponent();
            Title = title;
            Slider.Value = value;
            Slider.Minimum = min;
            Slider.Maximum = max;
            Slider.TickFrequency = tick;

            this.WhenAnyValue(d => d.Slider.Value)
                    .Subscribe(value => {
                        TextBlock.Text = value.ToString();
                     });
        }

        private void OkButtonClick(object? sender, RoutedEventArgs e) {
            Finish();
        }

        private void Finish() {
            if (onFinish != null) {
                onFinish.Invoke(Slider.Value);
            }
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
