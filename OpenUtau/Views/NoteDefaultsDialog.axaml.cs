using System;
using OpenUtau.Core;
using Avalonia.Interactivity;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Util;
using OpenUtau.App.Controls;

namespace OpenUtau.App.Views {
    public partial class NoteDefaultsDialog : WorkspaceToolView {
        internal NoteDefaultsViewModel ViewModel { get; private set; }

        public NoteDefaultsDialog() : this(new NoteDefaultsViewModel()) { }

        internal NoteDefaultsDialog(NoteDefaultsViewModel viewModel) {
            InitializeComponent();
            Width = 600;
            DataContext = ViewModel = viewModel;
        }

        protected override void OnClosed(EventArgs e) {
            ViewModel.Flush();
            base.OnClosed(e);
        }

        void OnSavePortamentoPreset(object sender, RoutedEventArgs e) {
            var dialog = new TypeInDialog() {
                Title = ThemeManager.GetString("notedefaults.preset.namenew"),
                onFinish = name => ViewModel.SavePortamentoPreset(name),
            };
            dialog.ShowDialog(this);
        }

        void OnRemovePortamentoPreset(object sender, RoutedEventArgs e) {
            ViewModel.RemoveAppliedPortamentoPreset();
        }

        void OnSaveVibratoPreset(object sender, RoutedEventArgs e) {
            var dialog = new TypeInDialog() {
                Title = ThemeManager.GetString("notedefaults.preset.namenew"),
                onFinish = name => ViewModel.SaveVibratoPreset(name),
            };
            dialog.ShowDialog(this);
        }

        void OnRemoveVibratoPreset(object sender, RoutedEventArgs e) {
            ViewModel.RemoveAppliedVibratoPreset();
        }

        void OnReset(object sender, RoutedEventArgs e) {
            NotePresets.Reset();
            DataContext = ViewModel = new NoteDefaultsViewModel();
            DocManager.Inst.ExecuteCmd(new NotePresetChangedNotification());
        }
    }
}
