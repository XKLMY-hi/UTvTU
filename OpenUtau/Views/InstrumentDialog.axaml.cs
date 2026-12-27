using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia.Interactivity;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;

namespace OpenUtau.App.Views {
    public partial class InstrumentDialog : WorkspaceToolView {
        readonly ObservableCollection<UInstrumentNote> notes = new();
        readonly UProject project;
        readonly UWavePart? previous;
        readonly int origin;
        readonly CancellationTokenSource cancel = new();
        bool busy;

        public InstrumentDialog() : this(DocManager.Inst.Project,null) { }

        public InstrumentDialog(UProject project,UWavePart? selected,string? initialPluginUid = null,int? startTick = null) {
            InitializeComponent();
            this.project = project;
            previous = selected;
            origin = previous?.position ?? Math.Max(0,startTick ?? 0);
            Closed += (_,_) => cancel.Cancel();
            Notes.ItemsSource = notes;
            var choices = VstPluginRegistry.Inst.Instruments.Where(p => p.Type == VstPluginType.VST3).ToArray();
            Plugins.ItemsSource = choices;
            if (previous?.instrument is { } clip) {
                foreach (var note in clip.Notes) notes.Add(note.Copy());
                Plugins.SelectedItem = choices.FirstOrDefault(p => p.Uid == clip.PluginUid);
                if (Plugins.SelectedItem == null) Status.Text = ThemeManager.GetString("instrument.missing") + clip.PluginName;
            } else {
                Plugins.SelectedItem = initialPluginUid == null ? choices.FirstOrDefault() :
                    choices.FirstOrDefault(p => p.Uid == initialPluginUid);
                if (choices.Length == 0) Status.Text = ThemeManager.GetString("instrument.scan");
            }
        }

        async void ImportMidi(object? sender,RoutedEventArgs args) {
            if (busy) return;
            try {
                var path = await FilePicker.OpenFileAboutProject(WindowHost,"instrument.import",FilePicker.MIDI);
                if (path == null || IsClosed) return;
                var imported = UInstrumentClip.ImportMidi(path,project.resolution);
                if (imported.Count == 0) { Status.Text = ThemeManager.GetString("instrument.empty"); return; }
                notes.Clear();
                foreach (var note in imported) notes.Add(note);
            } catch (Exception ex) { Status.Text = ex.Message; }
        }

        void AddNote(object? sender,RoutedEventArgs args) {
            var item = (Notes.SelectedItem as UInstrumentNote)?.Copy() ?? new UInstrumentNote();
            if (Notes.SelectedItem == null && notes.Count > 0) item.Tick = notes.Max(n => n.Tick+n.Length);
            notes.Add(item);
            Notes.SelectedItem = item;
            Notes.ScrollIntoView(item,null);
        }

        void RemoveNotes(object? sender,RoutedEventArgs args) {
            foreach (var item in Notes.SelectedItems.Cast<UInstrumentNote>().ToArray()) notes.Remove(item);
        }

        void Cancel(object? sender,RoutedEventArgs args) => Close();

        async void RenderClip(object? sender,RoutedEventArgs args) {
            if (busy || !Notes.CommitEdit()) return;
            if (Plugins.SelectedItem is not VstPluginEntry entry) { Status.Text = ThemeManager.GetString("instrument.choose"); return; }
            if (notes.Count == 0) { Status.Text = ThemeManager.GetString("instrument.empty"); return; }
            var manager = DocManager.Inst;
            var revision = manager.Revision;
            var old = previous?.instrument;
            var clip = old != null && old.PluginUid == entry.Uid ? old.Copy(false) :
                new UInstrumentClip { PluginUid=entry.Uid, PluginName=entry.Name };
            clip.Notes = notes.Select(n => n.Copy()).ToList();
            busy = true;
            Freeze.IsEnabled = Add.IsEnabled = Remove.IsEnabled = Notes.IsEnabled = Plugins.IsEnabled = false;
            Status.Text = ThemeManager.GetString("instrument.busy");
            try {
                var result = await InstrumentRender.RunAsync(clip,project.timeAxis,origin,
                    Path.Combine(PathManager.Inst.DataPath,"InstrumentAudio"),cancel.Token);
                void Discard() {
                    File.Delete(result.Wave);
                    string folder = Path.GetDirectoryName(result.Wave)!;
                    if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                }
                if (IsClosed || cancel.IsCancellationRequested) { Discard(); return; }
                if (manager.Project != project || manager.Revision != revision || manager.HasOpenUndoGroup ||
                        previous != null && !project.parts.Contains(previous)) {
                    Discard();
                    Status.Text = ThemeManager.GetString("instrument.changed");
                    return;
                }
                if (result.Stats.Peak == 0) { Discard(); Status.Text = ThemeManager.GetString("instrument.silent"); return; }
                clip.StateBase64 = result.Stats.State;
                Publish(project,previous,clip,result.Wave,origin);
                Close();
            } catch (OperationCanceledException) { }
            catch (Exception ex) { Status.Text = ex.Message; }
            finally {
                busy = false;
                Freeze.IsEnabled = Add.IsEnabled = Remove.IsEnabled = Notes.IsEnabled = Plugins.IsEnabled = true;
            }
        }

        internal static void Publish(UProject project,UWavePart? old,UInstrumentClip clip,string file,int startTick = 0) {
            var manager = DocManager.Inst;
            var wave = new UWavePart {
                FilePath=file, instrument=clip, name=old?.name ?? clip.PluginName,
                comment=old?.comment ?? "",position=old?.position ?? startTick,trackNo=old?.trackNo ?? project.tracks.Count,
                fadein=old?.fadein ?? 0,fadeout=old?.fadeout ?? 0,skip=old?.skip ?? 0,trim=old?.trim ?? 0
            };
            wave.Load(project);
            if (wave.Duration <= 0) throw new InvalidDataException(ThemeManager.GetString("instrument.empty"));
            manager.StartUndoGroup("instrument.render");
            try {
                if (old == null) {
                    manager.ExecuteCmd(new AddTrackCommand(project,new UTrack(project) { TrackNo=wave.trackNo,TrackName=clip.PluginName }));
                    manager.ExecuteCmd(new AddPartCommand(project,wave));
                } else manager.ExecuteCmd(new ReplacePartCommand(project,old,wave));
            } catch {
                manager.RollBackUndoGroup();
                throw;
            } finally { manager.EndUndoGroup(); }
        }
    }
}
