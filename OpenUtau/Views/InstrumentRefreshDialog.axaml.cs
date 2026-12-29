using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using OpenUtau.App.Controls;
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
    CancellationTokenSource? rendering;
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
        UpdateButton.Click += async (_, _) => await RunAsync();
        UpdateSelection();
    }

    void UpdateSelection() {
        int count = available.Count(entry => entry.Row.IsChecked == true);
        int missing = Clips.Children.Count - available.Count;
        UpdateButton.Content = Text("apply", count);
        UpdateButton.IsEnabled = count > 0 && rendering == null;
        Status.Text = missing > 0 ? Text("skipped", missing) : Text("atomic");
        Status[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Next.StudioMuted");
    }

    internal override void RequestClose() {
        if (rendering == null) Close();
        else rendering.Cancel();
    }

    protected override void OnClosed(EventArgs e) {
        rendering?.Cancel();
        base.OnClosed(e);
    }

    async Task RunAsync() {
        var selected = available.Where(item => item.Row.IsChecked == true).Select(item => item.Part).ToArray();
        if (selected.Length == 0 || IsClosed || rendering != null) return;
        var doc = DocManager.Inst;
        using var request = rendering = new CancellationTokenSource();
        UpdateButton.IsEnabled = Clips.IsEnabled = false;
        Status.Text = ThemeManager.GetString("instrument.busy");
        try {
            if (doc.Project != project || doc.Revision != revision || doc.HasOpenUndoGroup)
                throw new InvalidOperationException(ThemeManager.GetString("instrument.changed"));
            var progress = new Progress<(int Index, int Count)>(p => {
                if (!IsClosed && rendering == request) Status.Text = string.Format(
                    ThemeManager.GetString("instrument.panel.progress"), p.Index, p.Count);
            });
            using var batch = await InstrumentBatch.RefreshAsync(project, selected,
                Path.Combine(PathManager.Inst.DataPath, "InstrumentAudio"), progress, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (IsClosed) return;
            InstrumentDialog.PublishRefresh(project, revision, batch.Items);
            batch.Accept();
            Close();
        } catch (OperationCanceledException) when (request.IsCancellationRequested) {
            Close();
        } catch (Exception error) {
            Log.Error(error, "Refreshing frozen instruments failed");
            if (!IsClosed) {
                Status.Text = error is InstrumentBatch.SilentClipException
                    ? ThemeManager.GetString("instrument.silent") : error.Message;
                Status[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Next.Warning");
            }
        } finally {
            rendering = null;
            if (!IsClosed) UpdateButton.IsEnabled = Clips.IsEnabled = true;
        }
    }
}
