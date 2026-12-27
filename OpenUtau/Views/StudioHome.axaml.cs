using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Ustx;
using UTvTU.Next;

namespace OpenUtau.App.Views;

/// <summary>One visit to the project home. The document and the editor stay owned by MainWindow.</summary>
public partial class StudioHome : UserControl, IDisposable {
    SingerPickerViewModel? singers;
    ProjectBrowser? browser;
    bool disposed;
    internal Action? ReturnToProject, StartInstrument, ImportAudio, ManageVoices, OpenDemo;
    internal Action<USinger?>? StartVoice;
    internal Action? ManageEngines, ManagePlugins;
    internal bool HasSession => Resume.IsVisible;

    public StudioHome() {
        InitializeComponent();
        Picker.ConvertsToNewTrack = true;
        Picker.Chosen += singer => StartVoice?.Invoke(singer);
        Picker.CloseRequested += () => DismissPicker();
        Picker.ManageRequested += () => ManageVoices?.Invoke();
    }

    internal void SetSession(string? project, string version, IEnumerable<string> templates, Action<string> openTemplate) {
        Version.Text = version;
        if (project != null) {
            Resume.IsVisible = true;
            ActiveTitle.Text = project;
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
        browser.Bind(page);
        BrowserHost.Content = browser;
        Albums.ShowProjects(page, reduced);
    }

    internal void Search() => browser?.ShowSearch();

    internal bool DismissTransient() {
        if (browser?.DismissSearch() == true) return true;
        if (singers == null) return false;
        DismissPicker();
        return true;
    }

    void OnVocal(object? sender, RoutedEventArgs args) {
        if (disposed || singers != null) return;
        singers = new SingerPickerViewModel(null);
        Picker.DataContext = singers;
        singers.Open();
        StartColumn.IsVisible = false;
        VoiceColumn.IsVisible = true;
        Dispatcher.UIThread.Post(() => {
            if (singers != null && VoiceColumn.IsEffectivelyVisible) Picker.FocusSearch();
        }, DispatcherPriority.Loaded);
    }

    void DismissPicker() {
        singers?.Dispose();
        singers = null;
        Picker.DataContext = null;
        VoiceColumn.IsVisible = false;
        StartColumn.IsVisible = true;
        if (!disposed) Vocal.Focus();
    }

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
