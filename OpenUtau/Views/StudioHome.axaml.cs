using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using OpenUtau.Core.Format;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Controls;
using OpenUtau.Core.Ustx;
using UTvTU.Next;

namespace OpenUtau.App.Views;

/// <summary>One visit to the project home. The document and the editor stay owned by MainWindow.</summary>
public partial class StudioHome : UserControl, IDisposable {
    readonly MotionSurface voicePicker;
    SingerPickerViewModel? singers;
    ProjectBrowser? browser;
    bool disposed;
    internal Action? ReturnToProject, StartInstrument, ImportAudio, ManageVoices, OpenDemo;
    internal Action<USinger?>? StartVoice;
    internal Action? ManageEngines, ManagePlugins, ManageSettings, OpenProject;
    (string Name, int Template, string Jpeg)? activeAlbum;
    bool compact;
    internal bool HasSession => Resume.IsVisible;

    public StudioHome() {
        InitializeComponent();
        voicePicker = new(VoiceColumn, MotionKind.Pane);
        SizeChanged += (_, e) => ArrangeHome(e.NewSize);
        ArrangeHome(new Size(1200, 700));
        Picker.ConvertsToNewTrack = true;
        Picker.Chosen += singer => StartVoice?.Invoke(singer);
        Picker.CloseRequested += () => DismissPicker();
        Picker.ManageRequested += () => ManageVoices?.Invoke();
    }

    // Container dimensions from the workbench. Only the project list scrolls.
    // Cap the record and leave space for actions when the restored window is short.
    void ArrangeHome(Size viewport) {
        compact = viewport.Height <= 650;
        Vocal.Height = compact ? 38 : 49;
        Instrument.Height = Open.Height = Resume.Height = compact ? 38 : 45;
        EngineSettings.Height = PluginSettings.Height = compact ? 34 : 38;
        double side = Math.Max(80, Math.Min(450, Math.Min(viewport.Width * .28, viewport.Height * .42)));
        double actions = Math.Clamp(viewport.Width * .34, 322, 405);
        double left = Math.Max(306, side * 1.56);
        double gap = Math.Max(18, Math.Min(viewport.Width * .09, viewport.Width - 54 - actions - left));
        Body.Width = left + gap + actions;
        Body.ColumnSpacing = gap;
        Welcome.Width = actions;
        Albums.Height = side * 1.28;
        double inset = Math.Max(0, (left - side * 1.28) / 2);
        AlbumText.Margin = new Thickness(inset, 0, 0, compact ? 8 : 16);
        Status.Margin = new Thickness(inset, 0, inset, 0);
        ActionTitle.FontSize = compact ? 20 : 25;
        ActionTitle.Margin = new Thickness(0, 0, 0, compact ? 10 : 18);
        Quick.RowSpacing = compact ? 7 : 10;
        Extras.Margin = compact ? new Thickness(0, 1) : new Thickness(0, 4, 0, 6);
        More.Margin = new Thickness(0, compact ? 6 : 15, 0, 0);
        browser?.SetCompact(compact);
    }

    internal void SetSession(string? project, string version, IEnumerable<string> templates, Action<string> openTemplate,
            UProject? document = null) {
        Version.Text = version;
        if (project != null) {
            Resume.IsVisible = true;
            Open.IsVisible = false;
            ActiveTitle.Text = project;
            VocalLabel.Text = ThemeManager.GetString("studio.addvoice");
            InstrumentLabel.Text = ThemeManager.GetString("studio.addinstrument");
            if (document?.album is { } art) activeAlbum = (document.name, art.template, art.coverJpeg);
            if (document?.tempos.FirstOrDefault() is { } tempo && document.timeSignatures.FirstOrDefault() is { } meter) {
                AlbumSummary.Text = NextStartup.AlbumSummary(new UtvProject.AlbumStats(document.tracks.Count,
                    tempo.bpm, meter.beatPerBar, meter.beatUnit));
            }
            ActivationLabel(project);
            ActionTitle.Text = ThemeManager.GetString("studio.add");
        }
        var flyout = new MenuFlyout();
        foreach (var path in templates) {
            var entry = new MenuItem { Header = Path.GetFileName(path) };
            entry.Click += (_, _) => openTemplate(path);
            flyout.Items.Add(entry);
        }
        Templates.IsVisible = flyout.Items.Count > 0;
        Templates.Flyout = flyout;
    }

    void ActivationLabel(string project) => AutomationProperties.SetName(Resume,
        string.Format(ThemeManager.GetString("studio.reopen"), project));

    internal void ShowProjects(StartPage page, bool reduced) {
        if (disposed) return;
        Loading.IsVisible = false;
        Demo.IsVisible = page.Projects.Count > 0;
        browser = new ProjectBrowser();
        browser.Bind(page, studio: true, returning: HasSession);
        browser.SetCompact(compact);
        BrowserHost.Content = browser;
        OpenProject ??= page.Open;
        if (HasSession) {
            string file = (ActiveTitle.Text ?? "").TrimStart('*', ' ');
            Albums.ShowFeatured(file, activeAlbum, () => ReturnToProject?.Invoke(), reduced);
        } else if (page.Projects.FirstOrDefault() is { } latest) {
            ActiveTitle.Text = latest.Album is { Name.Length: > 0 } art ? art.Name : Path.GetFileNameWithoutExtension(latest.Name);
            AlbumSummary.Text = latest.Summary ?? latest.Date;
            Albums.ShowFeatured(latest.Name, latest.Album, () => page.Load(latest.Path), reduced);
        } else {
            ActiveTitle.Text = "UTvTU";
            AlbumSummary.Text = ThemeManager.GetString("studio.album.demo");
            Albums.ShowFeatured("UTvTU.utv", null, page.Demo, reduced);
        }
        ToolTip.SetTip(ActiveTitle, ActiveTitle.Text);
    }

    internal void Search() {
        if (singers == null) browser?.ShowSearch();
        else Picker.FocusSearch();
    }

    internal bool DismissTransient() {
        if (browser?.DismissSearch() == true) return true;
        if (singers == null) return false;
        DismissPicker();
        return true;
    }

    void OnVocal(object? sender, RoutedEventArgs args) {
        if (disposed || singers != null) return;
        browser?.DismissSearch();
        var origin = MotionOrigin.Capture(this, source: Vocal);
        if (voicePicker.Motion.Leaving) voicePicker.Motion.Finish();
        singers = new SingerPickerViewModel(null);
        Picker.DataContext = singers;
        singers.Open();
        StartColumn.IsVisible = false;
        voicePicker.Show(origin);
        Dispatcher.UIThread.Post(() => {
            if (singers != null && VoiceColumn.IsEffectivelyVisible) Picker.FocusSearch();
        }, DispatcherPriority.Loaded);
    }

    void DismissPicker() {
        var previous = singers;
        singers = null;
        voicePicker.Hide(() => {
            Picker.DataContext = null;
            previous?.Dispose();
        });
        if (disposed) { voicePicker.Motion.Finish(); return; }
        StartColumn.IsVisible = true;
        Vocal.Focus();
    }

    void OnOpen(object? sender, RoutedEventArgs args) => OpenProject?.Invoke();
    void OnManage(object? sender, RoutedEventArgs args) => ManageVoices?.Invoke();
    void OnSettings(object? sender, RoutedEventArgs args) => ManageSettings?.Invoke();
    void OnBack(object? sender, RoutedEventArgs args) => DismissPicker();
    void OnResume(object? sender, RoutedEventArgs args) => ReturnToProject?.Invoke();
    void OnUnassigned(object? sender, RoutedEventArgs args) => StartVoice?.Invoke(null);
    void OnInstrument(object? sender, RoutedEventArgs args) => StartInstrument?.Invoke();
    void OnAudio(object? sender, RoutedEventArgs args) => ImportAudio?.Invoke();
    void OnDemo(object? sender, RoutedEventArgs args) => OpenDemo?.Invoke();
    void OnEngines(object? sender, RoutedEventArgs args) => ManageEngines?.Invoke();
    void OnPlugins(object? sender, RoutedEventArgs args) => ManagePlugins?.Invoke();

    public void Dispose() {
        if (disposed) return;
        disposed = true;
        DismissPicker();
        Templates.Flyout?.Hide();
        BrowserHost.Content = null;
        Albums.Children.Clear();
    }
}
