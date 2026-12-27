using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.App.Controls;

namespace OpenUtau.App.Views {
    public partial class EditSubbanksDialog : WorkspaceToolView {
        internal readonly EditSubbanksViewModel ViewModel;

        internal Action? RefreshSinger;

        public EditSubbanksDialog() {
            InitializeComponent();
            Width = 620;
            DataContext = ViewModel = new EditSubbanksViewModel();
        }

        void OnAdd(object sender, RoutedEventArgs e) {
            var dialog = new TypeInDialog() {
                Title = ThemeManager.GetString("singers.subbanks.color.add"),
                onFinish = name => ViewModel.AddSubbank(name),
            };
            dialog.ShowDialog(this);
        }

        void OnRemove(object sender, RoutedEventArgs e) {
            ViewModel.RemoveSubbank();
        }

        void OnRename(object sender, RoutedEventArgs e) {
            if (ViewModel.SelectedColor == null || string.IsNullOrEmpty(ViewModel.SelectedColor.Name)) {
                return;
            }
            var dialog = new TypeInDialog() {
                Title = ThemeManager.GetString("singers.subbanks.color.rename"),
                onFinish = name => ViewModel.RenameSubbank(name),
            };
            dialog.ShowDialog(this);
        }

        void OnSave(object sender, RoutedEventArgs e) {
            ViewModel.SaveSubbanks();
            RefreshSinger?.Invoke();
            Close();
        }

        void OnCancel(object sender, RoutedEventArgs e) {
            Close();
        }

        void OnSelectAll(object sender, RoutedEventArgs e) {
            SuffixGrid.SelectAll();
        }

        void OnSet(object sender, RoutedEventArgs e) {
            ViewModel.Set(SuffixGrid.SelectedItems);
        }

        void OnClear(object sender, RoutedEventArgs e) {
            ViewModel.Clear(SuffixGrid.SelectedItems);
        }

        async void OnImportMap(object sender, RoutedEventArgs args) {
            if (ViewModel.Singer == null || ViewModel.Rows is not { } rows) {
                return;
            }
            var file = await FilePicker.OpenFile(WindowHost, "singers.subbanks.import", ViewModel.Singer.Location, FilePicker.PrefixMap);
            if (!string.IsNullOrEmpty(file)) {
                try {
                    using (var reader = new StreamReader(file, ViewModel.Singer.TextFileEncoding)) {
                        ImportMap(reader, rows);
                    }
                } catch (Exception e) {
                    var customEx = new MessageCustomizableException("Failed to load prefix map", "<translate:errors.failed.load>: prefix map", e);
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                }
            }
        }

        internal static void ImportMap(TextReader reader, IEnumerable<VoiceColorRow> rows) {
            // Empty prefixes and suffixes are significant. Keep both tabs, including a final tab.
            var byTone = rows.ToDictionary(row => row.Tone, StringComparer.OrdinalIgnoreCase);
            var edits = new List<(VoiceColorRow Row, string Prefix, string Suffix)>();
            while (reader.ReadLine() is { } line) {
                var fields = line.Split('\t');
                if (fields.Length == 3 && byTone.TryGetValue(fields[0].Trim(), out var row)) {
                    edits.Add((row, fields[1], fields[2]));
                }
            }
            foreach (var (row, prefix, suffix) in edits) {
                row.Prefix = prefix;
                row.Suffix = suffix;
            }
        }

        async void OnExportMap(object sender, RoutedEventArgs args) {
            if (ViewModel.Singer == null) {
                return;
            }
            if (ViewModel.SelectedColor is VoiceColor color) {
                var file = await FilePicker.SaveFile(WindowHost, "singers.subbanks.export", ViewModel.Singer.Location, "prefix.map", FilePicker.PrefixMap);
                if (!string.IsNullOrEmpty(file)) {
                    try {
                        using (var writer = new StreamWriter(file, false, ViewModel.Singer.TextFileEncoding)) {
                            foreach (var row in color.Rows) {
                                writer.WriteLine($"{row.Tone}\t{row.Prefix}\t{row.Suffix}");
                            }
                        }
                    } catch (Exception e) {
                        var customEx = new MessageCustomizableException("Failed to save prefix map", "<translate:errors.failed.save>: prefix map", e);
                        DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(customEx));
                    }
                }
            }
        }

        void OnSelectionChanged(object sender, SelectionChangedEventArgs e) {
            if (SuffixGrid.SelectedItems.Count > 0 && SuffixGrid.SelectedItems[0] is VoiceColorRow row) {
                ViewModel.Prefix = row.Prefix;
                ViewModel.Suffix = row.Suffix;
            }
        }

        protected override void OnClosed(EventArgs e) {
            base.OnClosed(e);
            DocManager.Inst.ExecuteCmd(new VoiceColorRemappingNotification(-1, true));
        }
    }
}
