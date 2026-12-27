using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.UTVocal;
using OpenUtau.Core.Vst;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class PreferencesView {
        int inspectionGeneration;
        PluginBrowserViewModel? activeBrowser;

        internal sealed record RuntimeInfo(UTVEngineStatus Status, UTVRuntimeSource Source, string? Root, string? UserHome);

        static RuntimeInfo InspectRuntime(string version) {
            var status = UTVEngines.Inspect(version);
            var source = UTVRuntime.Source(version);
            string? root = null, userHome = null;
            try {
                userHome = UTVRuntime.GetUserHome(version);
                if (source != UTVRuntimeSource.Missing) root = UTVRuntime.Root;
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                          ArgumentException or InvalidOperationException or NotSupportedException) {
                Log.Warning(ex, "Cannot inspect local UTVocal configuration.");
            }
            return new RuntimeInfo(status, source, root, userHome);
        }

        internal void DisplayRuntime(RuntimeInfo info) {
            var status = info.Status;
            bool managed = info.Source is UTVRuntimeSource.Bundled or UTVRuntimeSource.Environment;
            RuntimeVersion.Text = UTVEngines.Default.DisplayName;
            RuntimeSource.Text = info.Source switch {
                UTVRuntimeSource.Bundled => ThemeManager.GetString("utvocal.runtime.bundled"),
                UTVRuntimeSource.Environment => "UTVOCAL_HOME",
                UTVRuntimeSource.User => ThemeManager.GetString("utvocal.runtime.user"),
                UTVRuntimeSource.Config => ThemeManager.GetString("utvocal.runtime.config"),
                _ => ThemeManager.GetString("studio.noengine"),
            };
            RuntimeDevice.Text = status.Device switch {
                "" => "—",
                "auto" => ThemeManager.GetString("utvocal.runtime.auto"),
                _ => status.Device.ToUpperInvariant(),
            };
            static void ShowStatus(TextBlock label, string? error, string errorKey) {
                label[!TextBlock.TextProperty] = new DynamicResourceExtension(
                    error == null ? "utvocal.runtime.ready" : errorKey);
                label.Classes.Set("runtimeWarning", error != null);
                ToolTip.SetTip(label, error);
            }
            ShowStatus(SynthesisStatus, status.RenderProblem, "utvocal.runtime.render");
            ShowStatus(ConversionStatus, status.ConversionProblem, "utvocal.runtime.convert");
            RuntimePath.Text = info.Root;
            RuntimePath.IsVisible = !string.IsNullOrWhiteSpace(info.Root);
            RuntimeFolderHint[!TextBlock.TextProperty] = new DynamicResourceExtension(
                managed ? "utvocal.runtime.managed" : "utvocal.runtime.trusted");
            ChooseRuntime.IsEnabled = !managed;
            ResetRuntime.IsVisible = !string.IsNullOrWhiteSpace(info.UserHome);
            ToolTip.SetTip(ResetRuntime, info.UserHome);
            RuntimeProblem.Text = status.Problem == null ? null :
                info.Source == UTVRuntimeSource.Missing
                    ? string.Format(ThemeManager.GetString("utvocal.runtime.missing"), UTVEngines.Default.DisplayName)
                    : string.Join(Environment.NewLine, new[] { status.RenderProblem, status.ConversionProblem }
                        .Where(message => !string.IsNullOrEmpty(message)).Distinct());
            RuntimeProblem.IsVisible = status.Problem != null;
        }

        async Task CheckRuntimeAsync(string? directory = null, bool changeDirectory = false) {
            int generation = ++inspectionGeneration;
            RuntimeSection.IsEnabled = false;
            RuntimeVersion.Text = UTVEngines.Default.DisplayName;
            try {
                string version = UTVEngines.Default.Version;
                var info = await Task.Run(() => {
                    if (changeDirectory) UTVRuntime.SetUserHome(version, directory);
                    return InspectRuntime(version);
                });
                if (generation == inspectionGeneration) DisplayRuntime(info);
            } catch (Exception ex) {
                Log.Warning(ex, "Checking UTVocal installation failed.");
                if (generation != inspectionGeneration) return;
                RuntimeProblem.Text = ThemeManager.GetString("utvocal.runtime.invalid") + Environment.NewLine + ex.Message;
                RuntimeProblem.IsVisible = true;
            } finally {
                if (generation == inspectionGeneration) RuntimeSection.IsEnabled = true;
            }
        }

        async void OnRecheckEngine(object? sender, RoutedEventArgs e) => await CheckRuntimeAsync();
        async void OnResetRuntime(object? sender, RoutedEventArgs e) => await CheckRuntimeAsync(null, true);
        async void OnChooseRuntime(object? sender, RoutedEventArgs e) {
            if (Host is not { } host || !ChooseRuntime.IsEnabled) return;
            var session = ViewModel;
            var folder = await FilePicker.OpenFolder(host, "utvocal.runtime.folder", RuntimePath.Text);
            if (session == null || session != ViewModel || !PageGeneral.IsVisible || string.IsNullOrWhiteSpace(folder)) return;
            await CheckRuntimeAsync(folder, true);
        }

        // The workspace owns the scan and survives closing preferences. Never run a second
        // synchronous registry scan or bind to a filtered library search result here.
        internal void ObserveBrowser(PluginBrowserViewModel? browser) {
            if (activeBrowser != browser) {
                if (activeBrowser != null) activeBrowser.PropertyChanged -= OnBrowserChanged;
                activeBrowser = browser;
                if (browser != null) browser.PropertyChanged += OnBrowserChanged;
            }
            if (browser != null) UpdatePluginPage();
        }

        void OnBrowserChanged(object? sender, PropertyChangedEventArgs e) {
            if (sender == activeBrowser && e.PropertyName == nameof(PluginBrowserViewModel.IsScanning)) UpdatePluginPage();
        }

        void UpdatePluginPage() {
            if (!PagePlugins.IsVisible) return;
            bool scanning = activeBrowser?.IsScanning == true;
            VstSettingsSection.IsEnabled = !scanning;
            RefreshPlugins.IsEnabled = !scanning && activeBrowser != null;
            if (scanning) {
                PluginIssues.IsVisible = false;
                NoPlugins.IsVisible = false;
                PluginCount.Text = ThemeManager.GetString("sidebar.effects.scanning");
                return;
            }
            var items = ViewModel?.VstKnownPlugins ?? Array.Empty<VstPluginItem>();
            PluginCount.Text = string.Format(ThemeManager.GetString("prefs.vst.pluginsfound"), items.Length);
            NoPlugins.IsVisible = items.Length == 0;
            KnownPlugins.IsVisible = items.Length > 0;
            KnownPlugins.ItemsSource = items;
            ShowScanIssues(VstPluginRegistry.Inst.ScanIssues, VstPluginRegistry.ProbeAvailable);
        }

        internal sealed record ScanIssueRow(string Name, string Path, string Detail);

        internal void ShowScanIssues(IReadOnlyDictionary<string, Vst3ScanIssue> issues, bool probeAvailable) {
            PluginIssues.IsVisible = issues.Count > 0 || !probeAvailable;
            IssueSummary.Text = probeAvailable
                ? string.Format(ThemeManager.GetString("prefs.next.probeFailed"), issues.Count)
                : ThemeManager.GetString("prefs.next.probeMissing");
            IssueFiles.ItemsSource = probeAvailable ? issues.Select(item => new ScanIssueRow(
                Path.GetFileName(item.Key), item.Key, ThemeManager.GetString("prefs.next.probe." + item.Value)))
                .ToArray() : Array.Empty<ScanIssueRow>();
        }

        async void OnBrowseVstPath(object? sender, RoutedEventArgs e) {
            if (Host is not { } host || ViewModel is not { } session) return;
            var folder = await FilePicker.OpenFolder(host, "prefs.vst.title", VstPathsList.SelectedItem as string);
            if (session != ViewModel || string.IsNullOrWhiteSpace(folder)) return;
            NewVstPath.Text = folder;
            AddVstPath();
        }

        void OnPathKeyDown(object? sender, KeyEventArgs e) {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            AddVstPath();
        }

        void OnAddVstPath(object? sender, RoutedEventArgs e) => AddVstPath();
        void AddVstPath() {
            if (ViewModel is not { } session) return;
            string? path = NewVstPath.Text?.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path)) {
                InvalidVstPath.IsVisible = true;
                return;
            }
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string? current = session.VstScanPaths.FirstOrDefault(p =>
                string.Equals(Path.TrimEndingDirectorySeparator(p), path, StringComparison.OrdinalIgnoreCase));
            if (current == null) {
                session.AddVstScanPath(path);
                VstLibraryChangedNotification.Publish(VstLibraryChangedNotification.SourcePreferences);
            }
            NewVstPath.Text = string.Empty;
            InvalidVstPath.IsVisible = false;
            VstPathsList.SelectedItem = current ?? path;
            VstPathsList.ScrollIntoView(current ?? path);
        }

        void OnRemoveVstPath(object? sender, RoutedEventArgs e) {
            if (ViewModel is { } session && VstPathsList.SelectedItem is string path) {
                session.RemoveVstScanPath(path);
                VstLibraryChangedNotification.Publish(VstLibraryChangedNotification.SourcePreferences);
            }
        }

        async void OnRescanVstPlugins(object? sender, RoutedEventArgs e) {
            if (activeBrowser is { } browser) await browser.RescanInBackgroundAsync();
        }

        async void OnAddStandardVstPaths(object? sender, RoutedEventArgs e) {
            if (activeBrowser is { } browser) await browser.AddStandardPathsAndScanAsync();
        }
    }
}
