using System;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using OpenUtau.App.Controls;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views;

internal sealed class AudioClipDialog : WorkspaceToolView {
    internal (double GainDb, bool Reverse)? Result { get; private set; }
    internal NumericUpDown Gain { get; }
    internal CheckBox Reverse { get; }
    internal Button Apply { get; }
    internal Button Reset { get; }

    internal AudioClipDialog(UWavePart part) {
        static string Text(string key) => ThemeManager.GetString(key);
        Title = Text("studio.audio.edit");
        Width = 396;
        decimal value = (decimal)(part.audio?.GainDb ?? 0);
        Gain = new NumericUpDown {
            Minimum = (decimal)UAudioEdit.MinGainDb, Maximum = (decimal)UAudioEdit.MaxGainDb,
            Value = value, Increment = .5m, FormatString = "0.0", Width = 116,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var fader = new Slider {
            Minimum = UAudioEdit.MinGainDb, Maximum = UAudioEdit.MaxGainDb,
            Value = (double)value, SmallChange = .5, LargeChange = 3, TickFrequency = .5,
            IsSnapToTickEnabled = true, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        Reverse = new CheckBox { IsChecked = part.audio?.Reverse ?? false, Content = Text("studio.audio.reverse") };
        var label = new TextBlock {
            Text = Text("studio.audio.gain"), VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold,
        };
        Grid.SetColumn(Gain, 1);
        var cancel = new Button { Content = Text("button.cancel"), Classes = { "dialogAction", "text" } };
        Reset = new Button { Content = Text("button.reset"), Classes = { "dialogAction", "tonal" } };
        Apply = new Button { Content = Text("button.apply"), Classes = { "dialogAction", "primary" } };
        Gain.ValueChanged += (_, _) => {
            Apply.IsEnabled = Gain.Value.HasValue;
            if (Gain.Value is { } db && Math.Abs((double)db - fader.Value) > .001) fader.Value = (double)db;
        };
        fader.ValueChanged += (_, _) => Gain.Value = (decimal)Math.Round(fader.Value, 1);
        cancel.Click += (_, _) => Close();
        Reset.Click += (_, _) => { Gain.Value = 0; Reverse.IsChecked = false; };
        Apply.Click += (_, _) => {
            if (Gain.Value is not { } db || db < Gain.Minimum || db > Gain.Maximum) return;
            Result = ((double)db, Reverse.IsChecked == true);
            Close();
        };
        Content = new StackPanel {
            Spacing = 12,
            Children = {
                new TextBlock { Text = part.DisplayName, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = .75 },
                new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { label, Gain } },
                fader, Reverse,
                new TextBlock { Text = Text("studio.audio.hint"), TextWrapping = TextWrapping.Wrap, Opacity = .75 },
                new StackPanel { Classes = { "dialogActions" }, Children = { cancel, Reset, Apply } },
            },
        };
    }
}
