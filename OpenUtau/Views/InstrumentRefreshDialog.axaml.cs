using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;
using Serilog;

namespace OpenUtau.App.Views;

public partial class InstrumentRefreshDialog : WorkspaceToolView {
    readonly UProject project;
    readonly DocRevision revision;
    readonly List<(CheckBox Row, UWavePart Part)> available = new();
    static string Text(string key, params object[] values) =>
        string.Format(ThemeManager.GetString("instrument.timing." + key), values);

    public InstrumentRefreshDialog() : this(DocManager.Inst.Project,
        InstrumentTiming.StaleClips(DocManager.Inst.Project)) { }

    internal InstrumentRefreshDialog(UProject project, IReadOnlyList<UWavePart> parts,
            IReadOnlyList<VstPluginEntry>? instruments = null) {
        InitializeComponent();
        this.project = project;
        revision = DocManager.Inst.Revision;
        var plugins = (instruments ?? VstPluginRegistry.Inst.Instruments)
            .Where(p => p.Type == VstPluginType.VST3 && p.Role == VstPluginRole.Instrument)
            .Select(p => p.Uid).ToHashSet();
        foreach (var part in parts) {
            if (part.instrument is not { } clip) continue;
            bool builtin = BuiltinInstruments.Contains(clip.PluginUid);
            bool installed = builtin || plugins.Contains(clip.PluginUid);
            bool preset = builtin || !string.IsNullOrWhiteSpace(clip.StateBase64);
            project.timeAxis.TickPosToBarBeat(part.position, out int bar, out _, out _);
            var title = new TextBlock {
                Text = Text("row", part.trackNo + 1, bar + 1, part.name),
                TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis, Classes = { "nextBody" },
            };
            var detail = new TextBlock {
                Text = clip.PluginName + (!installed ? " · " + Text("noPlugin") :
                    !preset ? " · " + Text("noState") : string.Empty),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "nextHint" },
            };
            var row = new CheckBox {
                IsChecked = installed && preset, IsEnabled = installed, Margin = new Avalonia.Thickness(0),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                Content = new StackPanel { Spacing = 2, Children = { title, detail } },
            };
            ToolTip.SetTip(row, title.Text);
            Clips.Children.Add(row);
            if (!installed) continue;
            available.Add((row, part));
            row.IsCheckedChanged += (_, _) => UpdateSelection();
        }
        CancelButton.Click += (_, _) => RequestClose();
        UpdateButton.Click += (_, _) => Upgrade();
        UpdateSelection();
    }

    void UpdateSelection() {
        int count = available.Count(entry => entry.Row.IsChecked == true);
        int missing = Clips.Children.Count - available.Count;
        UpdateButton.Content = Text("apply", count);
        UpdateButton.IsEnabled = count > 0;
        Status.Text = missing > 0 ? Text("skipped", missing) : Text("atomic");
        Status[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Next.StudioMuted");
    }

    void Upgrade() {
        var selected = available.Where(item => item.Row.IsChecked == true).Select(item => item.Part).ToArray();
        if (selected.Length == 0 || IsClosed) return;
        var doc = DocManager.Inst;
        try {
            if (doc.Project != project || doc.Revision != revision || doc.HasOpenUndoGroup ||
                    TrackSoundEditing.Upgrade(project, selected).Length != selected.Length)
                throw new InvalidOperationException(ThemeManager.GetString("instrument.changed"));
            Close();
        } catch (Exception error) {
            Log.Error(error, "Upgrading legacy instrument clips failed");
            Status.Text = error.Message;
            Status[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Next.Warning");
        }
    }
}
