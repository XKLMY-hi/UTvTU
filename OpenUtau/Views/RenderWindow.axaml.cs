using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Export;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Core.Vst;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class RenderWindow : WorkspaceToolView, ICmdSubscriber {
        readonly UiThreadAffinity ui = new();
        readonly RenderWindowJobOwner jobs;
        readonly UProject project;
        readonly List<(CheckBox Check, UTrack Track)> tracks = new();
        bool ready, refreshing, rendering, confirming, closed, showingMixdown = true;
        bool manualProcessing;
        int browseVersion;
        string? deliveredDirectory;
        public event Action? JobStateChanged;
        public bool IsRendering => rendering;
        internal Func<Task<bool>>? ResolveDraft { get; init; }
        public bool HasJobStatus { get; private set; }
        public string? Status => ProgressLabel.Text;
        public UProject Project => project;

        bool checkingPlugins;
        internal void CheckPluginAvailability(bool checking) {
            if (closed) return;
            checkingPlugins = checking;
            if (ready && !rendering && !confirming) RefreshOptions();
        }

        public RenderWindow() {
            InitializeComponent();
            ExportColumns.SizeChanged += (_, _) => {
                bool stack = ExportColumns.Bounds.Width < 780;
                ExportColumns.ColumnDefinitions[0].Width = stack ? GridLength.Star : new GridLength(340);
                ExportColumns.ColumnDefinitions[1].Width = stack ? new GridLength(0) : GridLength.Star;
                ExportColumns.ColumnSpacing = stack ? 0 : 12;
                Grid.SetColumn(JobColumn, stack ? 0 : 1);
                Grid.SetRow(JobColumn, stack ? 1 : 0);
            };
            jobs = new RenderWindowJobOwner(ui.Post);
            project = DocManager.Inst.Project;
            string directory = string.IsNullOrWhiteSpace(project.FilePath) ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) : Path.GetDirectoryName(project.FilePath)!;
            string name = string.IsNullOrWhiteSpace(project.FilePath) ? "Untitled" : Path.GetFileNameWithoutExtension(project.FilePath);
            OutputPathBox.Text = Path.Combine(directory, name + ".wav");
            CustomStartSecondsBox.Text = "0";
            CustomEndSecondsBox.Text = (project.timeAxis.TickPosToMsPos(project.EndTick) / 1000).ToString("0.###", CultureInfo.CurrentCulture);
            TailSecondsBox.Text = "0";
            if (!OS.IsWindows()) {
                ChkVst.IsChecked = false;
                ChkVst.IsEnabled = false;
                ProcessingModeCombo.SelectedIndex = 0;
                ProcessingModeCombo.IsEnabled = false;
            }
            SyncTracks();
            DocManager.Inst.AddSubscriber(this);
            ready = true;
            RefreshOptions();
        }

        public void OnOptionsChanged(object? sender, RoutedEventArgs args) {
            if (!ready || refreshing || rendering || confirming || closed) return;
            if (sender == ProcessingModeCombo) manualProcessing = true;
            ClearStatus();
            RefreshOptions();
        }
        void ClearStatus() {
            if (!HasJobStatus) return;
            deliveredDirectory = null;
            HasJobStatus = false;
            ProgressLabel.Text = ThemeManager.GetString("render.ready");
            ProgressSubLabel.IsVisible = false;
            ProgressBarControl.Value = 0;
            ProgressPercentText.Text = "0%";
            JobStateChanged?.Invoke();
        }
        void SyncTracks() {
            if (!ReferenceEquals(project, DocManager.Inst.Project)) return;
            if (!tracks.Select(t => t.Track).SequenceEqual(project.tracks)) {
                var selected = tracks.ToDictionary(t => t.Track, t => t.Check.IsChecked == true);
                tracks.Clear();
                TrackCheckPanel.Children.Clear();
                foreach (var track in project.tracks) {
                    var check = new CheckBox { Content = track.TrackName, IsChecked = !track.Muted && (!selected.TryGetValue(track, out bool value) || value), MinHeight = 32 };
                    check.Classes.Add("renderCheck");
                    check.IsCheckedChanged += OnOptionsChanged;
                    ToolTip.SetTip(check, track.TrackName);
                    TrackCheckPanel.Children.Add(check);
                    tracks.Add((check, track));
                }
            }
            foreach (var (check, track) in tracks) {
                check.Content = track.TrackName;
                ToolTip.SetTip(check, track.TrackName);
                check.IsEnabled = !track.Muted;
                if (track.Muted) check.IsChecked = false;
            }
        }
        void RefreshOptions() {
            if (!ready || closed || refreshing || confirming) return;
            refreshing = true;
            try {
                if (!rendering) SyncTracks();
                bool mixdown = RadioMixdown.IsChecked == true;
                if (showingMixdown != mixdown) {
                    showingMixdown = mixdown;
                    ChkBuiltinFx.IsChecked = ChkVolume.IsChecked = ChkMaster.IsChecked = mixdown;
                    ChkVst.IsChecked = OS.IsWindows() && mixdown;
                }
                ChkMaster.IsEnabled = mixdown;
                MasterOptionsHost.IsVisible = mixdown;
                StemPrefixHint.IsVisible = !mixdown;
                CustomSecondsPanel.IsVisible = RadioCustom.IsChecked == true;
                InputPanel.IsEnabled = !rendering;
                CancelBtn.IsEnabled = rendering;
                ModeContractHint[!TextBlock.TextProperty] = new DynamicResourceExtension(mixdown ? "render.mode.mixhint" : "render.mode.stemhint");
                if (rendering) return;
                if (TryPlan(out var plan, out var error)) {
                    ValidationText.IsVisible = plan!.Audio.MasterGain == 0;
                    if (ValidationText.IsVisible) ValidationText.Text = ThemeManager.GetString("render.warning.mastermute");
                    JobProgress.IsVisible = true;
                    StartBtn.IsEnabled = true;
                    string format = plan!.Audio.Format switch { ExportWaveFormat.Pcm16 => "WAV 16-bit", ExportWaveFormat.Pcm24 => "WAV 24-bit", _ => "WAV 32-bit float" };
                    OutputSummaryText.Text = string.Format(ThemeManager.GetString("render.summary.detail"), plan.PerTrack ? plan.Targets.Count : 1,
                        plan.Targets.Count, plan.StartSeconds.ToString("0.###"), (plan.StartSeconds + plan.DurationSeconds).ToString("0.###"),
                        plan.Audio.TailSeconds.ToString("0.###"), format, plan.Audio.SampleRate,
                        ThemeManager.GetString(plan.Audio.ProcessingMode == ExportProcessingMode.Realtime
                            ? "render.processing.realtime" : "render.processing.offline"));
                    OutputFiles.Text = string.Join(Environment.NewLine, OutputPaths(plan));
                    OutputFilesHost.IsVisible = true;
                } else {
                    ValidationText.IsVisible = true;
                    ValidationText.Text = error;
                    JobProgress.IsVisible = HasJobStatus;
                    StartBtn.IsEnabled = false;
                    OutputSummaryText.Text = ThemeManager.GetString("render.summary.placeholder");
                    OutputFiles.Text = string.Empty;
                    OutputFilesHost.IsVisible = false;
                }
            } finally { refreshing = false; }
        }
        // A disabled insert switch does not bypass a track's sound source.
        // The selection and range determine the default until the user chooses.
        bool CheckInstruments(int start, int end, out string error) {
            error = string.Empty;
            bool hosted = false;
            foreach (var part in project.parts) {
                if (part.position >= end || (uint)part.trackNo >= tracks.Count) continue;
                var (check, track) = tracks[part.trackNo];
                if (check.IsChecked != true || track.Muted) continue;
                string uid, name;
                if (part is UVoicePart { notes.Min: { } first } && track.IsInstrument &&
                        (long)part.position + first.position < end) {
                    // Earlier notes can still release into a late export range.
                    uid = track.Sound!.PluginUid!;
                    name = track.Sound.Name!;
                } else if (part is UWavePart { instrument: { Live: true } clip } && part.End > start) {
                    uid = clip.PluginUid;
                    name = clip.PluginName;
                } else continue;
                if (BuiltinInstruments.Contains(uid)) continue;
                hosted = true;
                if (VstPluginRegistry.Inst.TryGet(uid) is { Type: VstPluginType.VST3, Role: VstPluginRole.Instrument })
                    continue;
                error = string.Format(ThemeManager.GetString(checkingPlugins
                    ? "render.validation.instrumentChecking" : "render.validation.instrumentMissing"), track.TrackName, name);
                break;
            }
            if (refreshing) {
                if (!manualProcessing && OS.IsWindows()) ProcessingModeCombo.SelectedIndex = hosted && Preferences.Default.RealtimeInstrumentExport ? 1 : 0;
                ProcessingHint[!TextBlock.TextProperty] = new DynamicResourceExtension(hosted
                    ? "render.processing.instrument" : "render.processing.hint");
            }
            return error.Length == 0;
        }

        bool TryPlan(out ExportDeliveryPlan? plan, out string error) {
            plan = null;
            error = string.Empty;
            try {
                if (!ReferenceEquals(project, DocManager.Inst.Project)) { error = ThemeManager.GetString("render.validation.project"); return false; }
                int mode = RadioCustom.IsChecked == true ? 2 : RadioLoop.IsChecked == true ? 1 : 0;
                if (!RenderInputParser.TryRange(project, mode, CustomStartSecondsBox.Text, CustomEndSecondsBox.Text,
                    DocManager.Inst.rangeStartTick, DocManager.Inst.rangeEndTick, out int start, out int end)) {
                    error = ThemeManager.GetString("render.validation.range"); return false;
                }
                if (!RenderInputParser.TrySeconds(TailSecondsBox.Text, out double tail) || tail > 30) { error = ThemeManager.GetString("render.validation.tail"); return false; }
                if (string.IsNullOrWhiteSpace(OutputPathBox.Text)) { error = ThemeManager.GetString("render.validation.path"); return false; }
                var selected = tracks.Where(x => x.Check.IsChecked == true).Select(x => x.Track).ToArray();
                if (!selected.Any(t => !t.Muted && project.parts.Any(p => p.trackNo == project.tracks.IndexOf(t)))) { error = ThemeManager.GetString("render.validation.tracks"); return false; }
                if (!CheckInstruments(start, end, out error)) return false;
                string tag = (FormatCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Wav24";
                string rate = (SampleRateCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "44100";
                string processing = (ProcessingModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Offline";
                var audio = new ExportAudioOptions {
                    ProcessingMode = OS.IsWindows() && processing == "Realtime" ? ExportProcessingMode.Realtime : ExportProcessingMode.Offline,
                    Format = tag switch { "Wav16" => ExportWaveFormat.Pcm16, "Wav32" => ExportWaveFormat.Float32, _ => ExportWaveFormat.Pcm24 },
                    SampleRate = int.Parse(rate, CultureInfo.InvariantCulture), StartTick = start, EndTick = end, TailSeconds = tail,
                    VstEffects = OS.IsWindows() && ChkVst.IsChecked == true, BuiltInEffects = ChkBuiltinFx.IsChecked == true,
                    TrackVolumeAndPan = ChkVolume.IsChecked == true,
                    MasterGain = RadioMixdown.IsChecked == true && ChkMaster.IsChecked == true ? project.Master.Gain : 1,
                };
                plan = new ExportDeliveryPlan(project, OutputPathBox.Text!, RadioPerTrack.IsChecked == true, audio, selected);
                if (audio.VstEffects && plan.Targets.FirstOrDefault(target => target.Track.VstSlots?.Any(
                        slot => slot.IsLoaded && !slot.Bypassed && slot.Entry == null) == true) is { } missing) {
                    error = string.Format(ThemeManager.GetString(checkingPlugins
                        ? "render.validation.vstChecking" : "render.validation.vstMissing"), missing.Track.TrackName);
                    plan = null;
                    return false;
                }
                if (OverwritesProjectAudio(plan)) {
                    plan = null;
                    error = ThemeManager.GetString("render.validation.source");
                    return false;
                }
                return true;
            } catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or OverflowException) {
                error = ThemeManager.GetString("render.validation.path") + " " + ex.Message;
                return false;
            }
        }
        // A mix has one destination shared by all tracks. Stems use generated
        // names, so checking the prefix from the picker alone is insufficient.
        internal static string[] OutputPaths(ExportDeliveryPlan plan) =>
            plan.Targets.Select(t => t.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        internal static bool OverwritesProjectAudio(ExportDeliveryPlan plan) {
            var paths = OutputPaths(plan).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string root = string.IsNullOrWhiteSpace(plan.Project.FilePath)
                ? Environment.CurrentDirectory : Path.GetDirectoryName(Path.GetFullPath(plan.Project.FilePath))!;
            // Include muted and unselected clips: they too must survive a render.
            foreach (var part in plan.Project.parts.OfType<UWavePart>()) {
                string path = string.IsNullOrWhiteSpace(part.FilePath) ? part.relativePath : part.FilePath;
                if (!string.IsNullOrWhiteSpace(path) && paths.Contains(Path.GetFullPath(path, root))) return true;
            }
            return false;
        }

        internal static string DeliveryMessage(MixdownReport? report) {
            if (report == null) return ThemeManager.GetString("render.delivery.complete");
            var text = new List<string>();
            if (report.Silent) {
                text.Add(ThemeManager.GetString("render.delivery.silent"));
            } else {
                if (report.ClippedSamples > 0)
                    text.Add(string.Format(ThemeManager.GetString("render.delivery.clipped"), report.ClippedSamples));
                string integrated = report.Levels.Integrated?.ToString("0.0", CultureInfo.CurrentCulture) ?? "—";
                text.Add($"{integrated} LUFS");
                text.Add($"{report.Levels.TruePeak:+0.0;-0.0;0.0} dBTP");
            }
            if (report.ReplacedSamples > 0)
                text.Add(string.Format(ThemeManager.GetString("render.delivery.invalid"), report.ReplacedSamples));
            return string.Join("  ·  ", text);
        }

        async Task<bool> ConfirmReplacement(string[] existing, bool silent) {
            confirming = true;
            browseVersion++;
            InputPanel.IsEnabled = StartBtn.IsEnabled = false;
            try {
                string message = string.Format(ThemeManager.GetString("render.replace"), existing.Length)
                    + Environment.NewLine + string.Join(Environment.NewLine, existing.Take(4));
                if (existing.Length > 4) message += Environment.NewLine + "…";
                if (silent) message = ThemeManager.GetString("render.warning.mastermute") + Environment.NewLine + message;
                return await MessageBox.Show(WindowHost, message, ThemeManager.GetString("render.page.title"),
                    MessageBox.MessageBoxButtons.YesNo) == MessageBox.MessageBoxResult.Yes;
            } finally {
                confirming = false;
                RefreshOptions();
            }
        }
        public void OnSelectAllTracks(object? sender, RoutedEventArgs args) => SelectTracks(true);
        public void OnSelectNoTracks(object? sender, RoutedEventArgs args) => SelectTracks(false);
        void SelectTracks(bool value) {
            if (rendering || confirming || closed) return;
            ClearStatus();
            refreshing = true;
            foreach (var item in tracks) item.Check.IsChecked = value;
            refreshing = false;
            RefreshOptions();
        }
        public async void OnBrowsePath(object? sender, RoutedEventArgs args) {
            if (closed || rendering || confirming) return;
            int version = ++browseVersion;
            var file = await FilePicker.SaveFile(WindowHost, "menu.file.exportmixdown", FilePicker.WAV);
            if (!closed && !rendering && version == browseVersion && ReferenceEquals(project, DocManager.Inst.Project) && !string.IsNullOrWhiteSpace(file)) OutputPathBox.Text = file;
        }
        public async void OnStartRender(object? sender, RoutedEventArgs args) {
            if (closed || rendering || confirming) return;
            if (ResolveDraft != null) {
                confirming = true;
                try {
                    if (!await ResolveDraft() || closed || project != DocManager.Inst.Project) return;
                } finally {
                    confirming = false;
                    if (!closed) RefreshOptions();
                }
            }
            if (!TryPlan(out var plan, out _)) { RefreshOptions(); return; }
            var existing = OutputPaths(plan!).Where(File.Exists).ToArray();
            if (existing.Length != 0) {
                bool silent = plan!.Audio.MasterGain == 0;
                if (!await ConfirmReplacement(existing, silent) || closed || rendering) return;
                // The user can change projects or bring in source media while
                // the confirmation is open. Approval only covers these files.
                if (!TryPlan(out plan, out _) || (plan!.Audio.MasterGain == 0) != silent
                    || !OutputPaths(plan).Where(File.Exists)
                        .SequenceEqual(existing, StringComparer.OrdinalIgnoreCase)) {
                    RefreshOptions();
                    return;
                }
            }
            var job = jobs.TryBegin(project.tracks.Select(t => t.TrackName));
            if (job == null) return;
            rendering = true;
            HasJobStatus = true;
            JobStateChanged?.Invoke();
            browseVersion++;
            InputPanel.IsEnabled = false;
            StartBtn.IsEnabled = false;
            CancelBtn.IsEnabled = true;
            ValidationText.IsVisible = false;
            JobProgress.IsVisible = true;
            ProgressLabel.Text = ThemeManager.GetString("render.phase.preparing");
            JobStateChanged?.Invoke();
            ProgressSubLabel.IsVisible = true;
            ProgressSubLabel.Classes.Remove("renderError");
            ProgressSubLabel.Text = string.Empty;
            ProgressBarControl.Value = 0;
            ProgressPercentText.Text = "0%";
            Exception? failure = null;
            MixdownReport? report = null;
            try {
                report = await new ConfiguredExportSession(plan!).RunMeasuredAsync(new RenderWindowJobOwner.CallbackProgress<ExportDeliveryProgress>(p => jobs.PostProgress(job, () => {
                    ProgressLabel.Text = ThemeManager.GetString("render.phase." + p.Phase);
                    ProgressSubLabel.Text = $"{p.FileIndex}/{p.FileCount} · {Path.GetFileName(p.File)}";
                    ProgressBarControl.Value = p.Fraction * 100;
                    ProgressPercentText.Text = (p.Fraction * 100).ToString("0", CultureInfo.CurrentCulture) + "%";
                    JobStateChanged?.Invoke();
                })), job.Token);
            } catch (OperationCanceledException ex) { failure = ex; }
            catch (Exception ex) { failure = ex; if (!job.Token.IsCancellationRequested) Log.Error(ex, "Render delivery failed"); }
            finally {
                jobs.Finish(job, failure, outcome => {
                    rendering = false;
                    CancelBtn.IsEnabled = false;
                    RefreshOptions();
                    ProgressLabel.Text = ThemeManager.GetString(outcome switch {
                        RenderWindowJobOwner.Outcome.Completed => "render.status.done",
                        RenderWindowJobOwner.Outcome.Cancelled => "render.status.cancelled",
                        _ => "render.status.failed",
                    });
                    ProgressSubLabel.IsVisible = true;
                    if (outcome == RenderWindowJobOwner.Outcome.Failed ||
                        (outcome == RenderWindowJobOwner.Outcome.Completed &&
                            report is { Silent: true } or { ClippedSamples: > 0 } or { ReplacedSamples: > 0 } or { Levels.TruePeak: > 0 }))
                        ProgressSubLabel.Classes.Add("renderError");
                    ProgressSubLabel.Text = outcome == RenderWindowJobOwner.Outcome.Completed ? DeliveryMessage(report)
                        : outcome == RenderWindowJobOwner.Outcome.Cancelled ? ThemeManager.GetString("render.delivery.cancelled") : failure?.Message;
                    if (outcome == RenderWindowJobOwner.Outcome.Completed) {
                        deliveredDirectory = Path.GetDirectoryName(plan!.Targets[0].Path);
                        ProgressBarControl.Value = 100;
                        ProgressPercentText.Text = "100%";
                    }
                    JobStateChanged?.Invoke();
                });
            }
        }
        public void OnCancelRender(object? sender, RoutedEventArgs args) {
            if (closed || !rendering) return;
            CancelBtn.IsEnabled = false;
            ProgressLabel.Text = ThemeManager.GetString("render.status.cancelling");
            JobStateChanged?.Invoke();
            jobs.CancelCurrent();
        }
        public void OnOpenFolder(object? sender, RoutedEventArgs args) {
            try {
                string? directory = deliveredDirectory ?? Path.GetDirectoryName(OutputPathBox.Text);
                if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory)) OS.OpenFolder(directory);
            } catch (Exception ex) { Log.Warning(ex, "Could not open export directory"); }
        }
        public void OnNext(UCommand cmd, bool isUndo) {
            if (cmd is ProgressBarNotification) return;
            ui.Post(() => {
                if (closed) return;
                if (!ReferenceEquals(project, DocManager.Inst.Project)) jobs.CancelCurrent();
                if (!rendering) RefreshOptions();
            });
        }
        protected override void OnClosed(EventArgs e) {
            closed = true;
            browseVersion++;
            DocManager.Inst.RemoveSubscriber(this);
            jobs.Close();
            rendering = false;
            JobStateChanged?.Invoke();
            JobStateChanged = null;
            base.OnClosed(e);
        }
    }
}
