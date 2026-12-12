using System;
using Avalonia;
using Avalonia.Controls;

namespace OpenUtau.App.Controls {
    public partial class ViewScaler : UserControl {
        public static readonly DirectProperty<ViewScaler, double> MaxProperty =
            AvaloniaProperty.RegisterDirect<ViewScaler, double>(
                nameof(Max),
                o => o.Max,
                (o, v) => o.Max = v);
        public static readonly DirectProperty<ViewScaler, double> MinProperty =
            AvaloniaProperty.RegisterDirect<ViewScaler, double>(
                nameof(Min),
                o => o.Min,
                (o, v) => o.Min = v);
        public static readonly DirectProperty<ViewScaler, double> ValueProperty =
            AvaloniaProperty.RegisterDirect<ViewScaler, double>(
                nameof(Value),
                o => o.Value,
                (o, v) => o.Value = v);

        public double Max {
            get => max;
            set => SetAndRaise(MaxProperty, ref max, value);
        }
        public double Min {
            get => min;
            set => SetAndRaise(MinProperty, ref min, value);
        }
        public double Value {
            get => value_;
            set => SetAndRaise(ValueProperty, ref value_, value);
        }

        private double max;
        private double min;
        private double value_;

        public event Action<int>? ZoomRequested;

        public ViewScaler() {
            InitializeComponent();
            Decrease.Click += (_, _) => ZoomRequested?.Invoke(-1);
            Increase.Click += (_, _) => ZoomRequested?.Invoke(1);
            UpdateButtons();
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == MaxProperty || change.Property == MinProperty || change.Property == ValueProperty) {
                UpdateButtons();
            }
        }

        private void UpdateButtons() {
            Decrease.IsEnabled = Value > Min;
            Increase.IsEnabled = Value < Max;
        }
    }
}
