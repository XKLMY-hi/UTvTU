using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;

namespace OpenUtau.App.Views;

internal sealed class TrackSoundRow(string name, string detail, string badge, bool current,
        UTrackSound sound, string? sample = null) : INotifyPropertyChanged {
    public string Name { get; } = name;
    public string Detail { get; } = detail;
    public string Badge { get; } = badge;
    public bool Current { get; } = current;
    public UTrackSound Sound { get; } = sound;
    public string? Sample { get; } = sample;
    public event PropertyChangedEventHandler? PropertyChanged;
    bool playing;
    public bool IsPreviewing {
        get => playing;
        set {
            if (value == playing) return;
            playing = value;
            PropertyChanged?.Invoke(this, new(nameof(IsPreviewing)));
        }
    }
    public bool Matches(TrackSoundRow? row) => row != null && Sound == row.Sound && Sample == row.Sample;
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
    public string Tooltip => Sample ?? (HasDetail ? Name + Environment.NewLine + Detail : Name);
}

internal sealed record TrackSoundSelection(UTrackSound Sound, USinger? Singer = null, string? Sample = null)
        : IAsyncDisposable {
    internal InstrumentAudition? Session { get; set; }
    internal void Attach(UProject project, UTrack track) {
        var manager = PlaybackManager.Inst;
        if (Session != null && track.Sound == Sound && manager.AttachInstrument(project, track, Session))
            Session = null; // The track now owns the session.
        else manager.AttachInstrument(project, track);
    }

    public ValueTask DisposeAsync() {
        var session = Session;
        Session = null;
        return session?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}

/// <summary>Only returns a selection. Cancellation, switching tabs and audition
/// must not leave a partially configured channel in the undo history.</summary>
public partial class TrackSoundDialog : WorkspaceToolView {
    readonly UProject project;
    readonly UTrack? track;
    readonly PluginBrowserViewModel plugins;
    readonly SidebarViewModel library;
    readonly bool dedicated;
    SingerPickerViewModel? singers;
    TrackSoundRole? role;
    CancellationTokenSource? audition;
    TrackSoundRow? listening;
    UTrackSound? preparedSound;
    InstrumentAudition? prepared;
    internal TrackSoundSelection? Result { get; private set; }
    internal TrackSoundRole? Manage { get; private set; }

    public TrackSoundDialog(UProject project, UTrack? track, PluginBrowserViewModel plugins,
            SidebarViewModel library, TrackSoundRole? start = null, bool dedicated = false) {
        this.project = project;
        this.track = track;
        this.plugins = plugins;
        this.library = library;
        this.dedicated = dedicated;
        InitializeComponent();
        Title = track == null ? Text("add") : string.Format(Text("assign"), track.TrackName);
        plugins.PropertyChanged += PluginListChanged;
        PlaybackManager.Inst.PreviewChanged += PreviewChanged;
        Voices.ConvertsToNewTrack = track == null;
        Voices.Chosen += singer => Finish(new(UTrackSound.Singer, singer));
        Voices.ClearRequested += () => Finish(new(UTrackSound.Singer));
        Voices.CloseRequested += Close;
        Voices.ManageRequested += () => { Manage = TrackSoundRole.Singer; Close(); };
        Opened += (_, _) => {
            Fit();
            if (start != null) ShowRole(start.Value);
        };
        PropertyChanged += (_, e) => { if (e.Property == MaxHeightProperty) Fit(); };
        AddHandler(KeyDownEvent, HandleKey, RoutingStrategies.Tunnel);
        SoundList.SelectionChanged += (_, _) => Confirm.IsEnabled = SoundList.SelectedItem != null;
    }

    static string Text(string key) => ThemeManager.GetString("track.sound." + key);
    void Fit() => Picker.Height = Math.Clamp(MaxHeight - 50, 190, 446);

    void ChooseKind(object? sender, RoutedEventArgs e) {
        ShowRole(sender == KindSinger || sender == TabSinger ? TrackSoundRole.Singer :
            sender == KindSample || sender == TabSample ? TrackSoundRole.Sample : TrackSoundRole.Instrument);
    }

    void ShowRole(TrackSoundRole selected) {
        if (IsClosed) return;
        StopListening();
        role = selected;
        Kinds.IsVisible = false;
        Picker.IsVisible = true;
        Tabs.IsVisible = !dedicated;
        bool voice = selected == TrackSoundRole.Singer;
        bool sample = selected == TrackSoundRole.Sample;
        TabSinger.Classes.Set("active", voice);
        TabSample.Classes.Set("active", sample);
        TabInstrument.Classes.Set("active", !voice && !sample);
        if (track == null) Title = Text(voice ? "pick.singer" : sample ? "pick.sample" : "pick.instrument");
        Voices.IsVisible = voice;
        Browser.IsVisible = Confirm.IsVisible = !voice;
        Summary.Text = "";
        var parts = project.parts.Where(p => p.trackNo == track?.TrackNo);
        bool legacy = parts.OfType<UWavePart>().Any(p => p.instrument != null);
        Hint.IsVisible = legacy || sample && parts.OfType<UVoicePart>().Any();
        Hint.Text = Text(legacy ? "convert" : "sample.switch");
        if (voice) {
            if (singers == null) {
                singers = new SingerPickerViewModel(track?.Singer);
                Voices.DataContext = singers;
                Voices.WriteMelody.IsVisible = !singers.CanClearSinger;
                singers.Open();
            }
        } else {
            Query.Text = "";
            Query.PlaceholderText = sample ? Text("sample.search") : ThemeManager.GetString("studio.instrument.search");
            var refresh = ThemeManager.GetString(sample ? "frontend.library.refreshsamples" : "prefs.vst.rescan");
            AutomationProperties.SetName(Reload, refresh);
            ToolTip.SetTip(Reload, refresh);
            Browse.Content = sample ? Text("sample.file") : ThemeManager.GetString("studio.instrument.paths");
            EmptySample.IsVisible = sample && !dedicated && track?.Sound?.Role != TrackSoundRole.Sample;
            RefreshList();
        }
        Dispatcher.UIThread.Post(() => {
            if (IsClosed || role != selected) return;
            if (voice) Voices.FocusSearch();
            else Query.Focus();
        }, DispatcherPriority.Background);
    }

    void PluginListChanged(object? sender, PropertyChangedEventArgs args) {
        if (role == TrackSoundRole.Instrument && args.PropertyName is
                nameof(PluginBrowserViewModel.InstrumentCount) or nameof(PluginBrowserViewModel.IsScanning))
            RefreshList();
    }
    void FilterChanged(object? sender, TextChangedEventArgs args) => RefreshList();

    void RefreshList() {
        if (IsClosed || role is null or TrackSoundRole.Singer) return;
        string query = Query.Text?.Trim() ?? "";
        bool sample = role == TrackSoundRole.Sample;
        var previous = SoundList.SelectedItem as TrackSoundRow;
        var rows = sample
            ? library.Samples.Where(s => s.Path.Contains(query, StringComparison.OrdinalIgnoreCase))
                .DistinctBy(s => s.Path, StringComparer.OrdinalIgnoreCase)
                .Select(s => new TrackSoundRow(s.Name, Path.GetDirectoryName(s.Path) ?? "", s.Format,
                    false, UTrackSound.Sample, s.Path)).ToArray()
            : plugins.FindInstruments(query).Where(p => !string.IsNullOrWhiteSpace(p.Uid))
                .DistinctBy(p => p.Uid).Select(p => {
                    var current = track?.Sound?.PluginUid == p.Uid;
                    var sound = current ? track!.Sound! :
                        UTrackSound.Instrument(p.Uid, p.Name).SwitchingFrom(track?.Sound);
                    var detail = !current && sound.StateBase64 != null
                        ? string.Join("  ·  ", new[] { p.Vendor, Text("saved") }.Where(s => !string.IsNullOrWhiteSpace(s)))
                        : p.Vendor;
                    return new TrackSoundRow(p.Name, detail, p.Badge, current, sound);
                }).ToArray();
        if (listening != null) {
            if (rows.FirstOrDefault(r => r.Matches(listening)) is { } current) {
                listening = current;
                current.IsPreviewing = true;
            } else StopListening();
        }
        SoundList.ItemsSource = rows;
        SoundList.SelectedItem = rows.FirstOrDefault(r => r.Matches(previous)) ?? rows.FirstOrDefault(r => r.Current)
            ?? rows.FirstOrDefault(r => r.Sound.StateBase64 != null) ?? rows.FirstOrDefault();
        Confirm.IsEnabled = SoundList.SelectedItem != null;
        NoResults.IsVisible = rows.Length == 0;
        NoResults.Text = Text(sample && library.Samples.Count == 0 ? "sample.empty" : "nomatch");
        Reload.IsEnabled = sample || !plugins.IsScanning;
        Summary.Text = !sample && plugins.IsScanning ? ThemeManager.GetString("studio.scanning") : listening?.Name;
    }

    async void RefreshClicked(object? sender, RoutedEventArgs args) {
        if (role == TrackSoundRole.Sample) library.RefreshSamples();
        else await plugins.RescanInBackgroundAsync();
        RefreshList();
    }

    async void BrowseClicked(object? sender, RoutedEventArgs args) {
        StopListening();
        if (role == TrackSoundRole.Instrument) {
            Manage = TrackSoundRole.Instrument;
            Close();
            return;
        }
        try {
            var file = await FilePicker.OpenFileAboutProject(WindowHost, "menu.file.importaudio", FilePicker.AudioFiles);
            if (file != null && !IsClosed) Finish(new(UTrackSound.Sample, Sample: file));
        } catch (Exception ex) {
            if (!IsClosed) await MessageBox.ShowError(WindowHost, ex);
        }
    }

    void HandleKey(object? sender, KeyEventArgs e) {
        if (role is null or TrackSoundRole.Singer || e.Handled) return;
        if (e.Key == Key.Escape && !string.IsNullOrEmpty(Query.Text)) {
            Query.Text = "";
            e.Handled = true;
        } else if (e.Key is Key.Up or Key.Down && SoundList.ItemCount > 0 && Query.IsKeyboardFocusWithin) {
            int index = Math.Clamp(SoundList.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, SoundList.ItemCount - 1);
            SoundList.SelectedIndex = index;
            SoundList.ScrollIntoView(index);
            e.Handled = true;
        } else if (e.Key == Key.Enter && (Query.IsKeyboardFocusWithin || SoundList.IsKeyboardFocusWithin) &&
                e.Source is Visual source && !source.GetSelfAndVisualAncestors().OfType<Button>().Any()) {
            ChooseSelected(sender, e);
            e.Handled = true;
        }
    }

    void RowTapped(object? sender, TappedEventArgs e) {
        if (e.Source is Visual source && source.GetSelfAndVisualAncestors().OfType<Button>().Any()) return;
        if (sender is Control { DataContext: TrackSoundRow row }) Finish(new(row.Sound, Sample: row.Sample));
        e.Handled = true;
    }

    void ChooseSelected(object? sender, RoutedEventArgs e) {
        if (SoundList.SelectedItem is TrackSoundRow row) Finish(new(row.Sound, Sample: row.Sample));
    }

    void Finish(TrackSoundSelection choice) {
        if (IsClosed) return;
        if (preparedSound == choice.Sound && prepared?.IsAlive == true) {
            choice.Session = prepared;
            prepared = null;
        }
        Result = choice;
        Close();
    }
    void EmptySampleClicked(object? sender, RoutedEventArgs e) => Finish(new(UTrackSound.Sample));
    void CancelClicked(object? sender, RoutedEventArgs e) => Close();

    void StopListening() {
        var row = listening;
        if (row != null) row.IsPreviewing = false;
        listening = null;
        audition?.Cancel();
        audition = null;
        if (row?.Sample is { } file && PlaybackManager.Inst.PreviewPath == file) PlaybackManager.Inst.StopPreview();
        Summary.Text = "";
    }
    void PreviewChanged(string? path) => Dispatcher.UIThread.Post(() => {
        if (!IsClosed && listening?.Sample != null && PlaybackManager.Inst.PreviewPath != listening.Sample)
            StopListening();
    });

    async void PreviewClicked(object? sender, RoutedEventArgs args) {
        if (sender is not Control { DataContext: TrackSoundRow row } || IsClosed) return;
        args.Handled = true;
        bool stop = row.Matches(listening);
        StopListening();
        if (stop) return;
        SoundList.SelectedItem = listening = row;
        row.IsPreviewing = true;
        Summary.Text = row.Name;
        if (row.Sample is { } file) {
            PlaybackManager.Inst.PlayPreview(file);
            if (PlaybackManager.Inst.PreviewPath != file) StopListening();
            return;
        }
        using var source = audition = new CancellationTokenSource();
        try {
            if (preparedSound != row.Sound || prepared?.IsAlive != true) {
                ReleasePrepared();
                var clip = new UInstrumentClip { Live = true, PluginUid = row.Sound.PluginUid!,
                    PluginName = row.Name, StateBase64 = row.Sound.StateBase64 };
                var worker = await InstrumentAudition.OpenAsync(clip, project, 0, source.Token, InstrumentOutput.Resident);
                if (source.IsCancellationRequested || IsClosed) {
                    await worker.DisposeAsync();
                    return;
                }
                preparedSound = row.Sound;
                prepared = worker;
            }
            await PlaybackManager.Inst.PreviewInstrumentAsync(project, row.Sound, prepared, source.Token);
        } catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error) {
            if (!IsClosed && source == audition) await MessageBox.ShowError(WindowHost, error);
        } finally {
            if (audition == source) StopListening();
        }
    }

    void ReleasePrepared() {
        if (prepared == null) return;
        var previous = prepared;
        prepared = null;
        preparedSound = null;
        _ = Task.Run(async () => {
            try { await previous.DisposeAsync(); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "Failed to release a preview instrument"); }
        });
    }

    protected override void OnClosed(EventArgs e) {
        plugins.PropertyChanged -= PluginListChanged;
        PlaybackManager.Inst.PreviewChanged -= PreviewChanged;
        singers?.Dispose();
        StopListening();
        ReleasePrepared();
        base.OnClosed(e);
    }
}
