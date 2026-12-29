using System;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using ReactiveUI;

namespace OpenUtau.App.ViewModels {
    /// <summary>Resolves the selected clip to its editor. An explicit audio selection never opens a different clip.</summary>
    public sealed class PianoRollNavigationViewModel : ViewModelBase, ICmdSubscriber, IDisposable {
        readonly DocManager doc = DocManager.Inst;
        readonly CompositeDisposable subscriptions = new();
        UPart? selected;
        UVoicePart? current;
        UPart? target;
        bool disposed;

        public UVoicePart? CurrentPart => current != null && doc.Project.parts.Contains(current) ? current : null;
        public UVoicePart? TargetPart => target as UVoicePart;
        public UWavePart? TargetInstrument => target is UWavePart { instrument: not null } synth ? synth : null;
        public UWavePart? TargetAudio => target is UWavePart { instrument: null } wave ? wave : null;
        public bool CanOpen => target != null;
        public string Hint => ThemeManager.GetString(TargetInstrument != null ? "studio.instrument.edit" :
            TargetAudio != null ? "studio.audio.edit" : CanOpen ? "view.pianoroll.openpart" : "view.pianoroll.selectpart");

        public PianoRollNavigationViewModel() {
            MessageBus.Current.Listen<PartsSelectionEvent>().Subscribe(e => {
                selected = e.selectedParts.FirstOrDefault(p => doc.Project.parts.Contains(p));
                Refresh();
            }).DisposeWith(subscriptions);
            MessageBus.Current.Listen<ThemeChangedEvent>().Subscribe(_ => this.RaisePropertyChanged(nameof(Hint)))
                .DisposeWith(subscriptions);
            doc.AddSubscriber(this);
        }

        void Refresh() {
            target = disposed ? null :
                selected != null && doc.Project.parts.Contains(selected) ? selected :
                current != null && doc.Project.parts.Contains(current) ? current : null;
            if (target is not (UVoicePart or UWavePart { instrument: not null } or
                    UWavePart { Missing: false, fileDurationMs: > 0 })) target = null;
            this.RaisePropertyChanged(nameof(TargetAudio));
            this.RaisePropertyChanged(nameof(TargetInstrument));
            this.RaisePropertyChanged(nameof(CurrentPart));
            this.RaisePropertyChanged(nameof(TargetPart));
            this.RaisePropertyChanged(nameof(CanOpen));
            this.RaisePropertyChanged(nameof(Hint));
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (disposed) return;
            if (cmd is LoadProjectNotification) {
                selected = null; current = null;
                Refresh();
            } else if (cmd is LoadPartNotification load && ReferenceEquals(load.project, doc.Project)) {
                current = load.part as UVoicePart;
                Refresh();
            } else if (cmd is PartCommand or TrackCommand) {
                Refresh();
            }
        }

        public void Dispose() {
            if (disposed) return;
            disposed = true;
            subscriptions.Dispose();
            doc.RemoveSubscriber(this);
            selected = null; current = null;
            Refresh();
        }
    }
}
