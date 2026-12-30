using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls;

public partial class TrackHeader {
    MenuFlyout? sourceMenu;

    internal static (UPart Part, string Label)[] Sources(UProject project, UTrack track) {
        if ((uint)track.TrackNo >= (uint)project.tracks.Count || project.tracks[track.TrackNo] != track) return [];
        string Describe(UPart part) {
            project.timeAxis.TickPosToBarBeat(part.position, out int bar, out int beat, out _);
            string source = part switch {
                UWavePart { instrument: { } clip } => clip.PluginName + " · " +
                    ThemeManager.GetString(clip.Live ? "studio.track.live" : "studio.track.frozen"),
                UWavePart => ThemeManager.GetString("studio.track.audioName"),
                _ when track.IsInstrument => track.Sound!.Name!,
                _ when !track.UsesSinger => ThemeManager.GetString("track.sound.inactive"),
                _ => track.Singer?.Name ?? ThemeManager.GetString("studio.track.vocal"),
            };
            return $"{bar + 1:00}.{beat + 1}    {part.DisplayName}    ·    {source}";
        }
        return project.parts.Where(p => p.trackNo == track.TrackNo).OrderBy(p => p.position)
            .Select(p => (p, Describe(p))).ToArray();
    }

    async void OpenTrackPatch(object? sender, RoutedEventArgs args) {
        if (track == null || FindWindow(this) is not Views.MainWindow main) return;
        args.Handled = true;
        HeaderContent.ContextMenu?.Close();
        await main.EditTrackPatchAsync(track);
    }

    async void OpenTrackSources(object? sender, RoutedEventArgs args) {
        if (track == null || ViewModel == null || FindWindow(this) is not Views.MainWindow main) return;
        var owner = track;
        var clips = Sources(DocManager.Inst.Project, owner);
        if (clips.Length == 0) {
            SingerButtonClicked(sender ?? OverflowButton, args);
            return;
        }
        args.Handled = true;
        if (clips.Length == 1) {
            await main.EditTrackSourceAsync(owner, clips[0].Part);
            return;
        }
        sourceMenu?.Hide();
        var menu = sourceMenu = new MenuFlyout();
        foreach (var (part, label) in clips) {
            var row = new MenuItem { Header = label, MaxWidth = 480 };
            row.Click += async (_, _) => await main.EditTrackSourceAsync(owner, part);
            menu.Items.Add(row);
        }
        menu.Closed += (_, _) => { if (ReferenceEquals(sourceMenu, menu)) sourceMenu = null; };
        if (sender is Button origin) menu.ShowAt(origin);
        else {
            HeaderContent.ContextMenu?.Close();
            Dispatcher.UIThread.Post(() => {
                if (this.IsAttachedToVisualTree() && ReferenceEquals(menu, sourceMenu)) menu.ShowAt(OverflowButton);
            });
        }
    }
}
