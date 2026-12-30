using System;
using System.Linq;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Ustx;
using ReactiveUI;

namespace OpenUtau.App.Controls {
    public partial class PianoRoll {
        UNote[] words = Array.Empty<UNote>();
        UVoicePart? wordPart;
        int firstWord, visibleWords, wordAnchor = -1, wordHead = -1;
        IPointer? wordPointer;

        void SetupLyricRibbon() {
            LyricWords.AddHandler(PointerPressedEvent, WordPressed, RoutingStrategies.Tunnel);
            LyricWords.PointerMoved += WordMoved;
            LyricWords.PointerReleased += WordReleased;
            LyricWords.PointerCaptureLost += (_, _) => wordPointer = null;
            LyricWords.PointerWheelChanged += WordWheel;
            LyricWords.SizeChanged += (_, _) => ShowWords();
            messageSubs.Add(ViewModel.NotesViewModel.WhenAnyValue(vm => vm.Part)
                .Subscribe(_ => affinity.Post(LoadWords)));
            messageSubs.Add(MessageBus.Current.Listen<NotesRefreshEvent>()
                .Subscribe(_ => affinity.Post(LoadWords)));
            messageSubs.Add(MessageBus.Current.Listen<NotesSelectionEvent>()
                .Subscribe(_ => affinity.Post(WordSelectionChanged)));
        }

        void LoadWords() {
            if (disposed) return;
            var part = ViewModel.NotesViewModel.HasSingingPart ? ViewModel.NotesViewModel.Part : null;
            if (wordPart != part) {
                EndWordDrag();
                firstWord = 0;
                wordAnchor = wordHead = -1;
                wordPart = part;
            }
            int count = part?.notes.Count ?? 0;
            if (count != words.Length) {
                EndWordDrag();
                words = count == 0 ? Array.Empty<UNote>() : new UNote[count];
            }
            part?.notes.CopyTo(words);
            UpdateRibbonHeight(Bounds.Height);
            ShowWords();
            WordSelectionChanged();
        }

        void UpdateRibbonHeight(double height) {
            // The concept's dock also includes the 35px tab bar above this control.
            LyricRibbon.IsVisible = Draft == null && words.Length != 0 && height > 280;
            LyricRibbon.Height = height <= 320 ? 29 : 35;
        }

        Button WordButton(int slot) {
            if (slot < LyricWords.Children.Count) return (Button)LyricWords.Children[slot];
            var button = new Button {
                Classes = { "lyricWord" },
                Content = new TextBlock {
                    TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 112,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                },
            };
            button.Click += (_, _) => {
                if (slot < visibleWords && button.IsVisible) LocateWord(firstWord + slot, false);
            };
            LyricWords.Children.Add(button);
            return button;
        }

        void ShowWords() {
            if (disposed) return;
            int used = 0;
            if (LyricRibbon.IsVisible && LyricWords.Bounds.Width > 0) {
                firstWord = Math.Clamp(firstWord, 0, Math.Max(0, words.Length - 1));
                double remaining = LyricWords.Bounds.Width;
                var selection = ViewModel.NotesViewModel.Selection;
                for (int i = firstWord; i < words.Length && remaining >= 30; i++) {
                    var button = WordButton(used);
                    var label = (TextBlock)button.Content!;
                    var note = words[i];
                    string text = string.IsNullOrWhiteSpace(note.lyric) ? "·" : note.lyric;
                    button.IsVisible = true;
                    if (label.Text != text) {
                        label.Text = text;
                        AutomationProperties.SetName(button, text);
                        ToolTip.SetTip(button, text);
                    }
                    button.Classes.Set("current", selection.Contains(note));
                    button.Measure(new Size(double.PositiveInfinity, 24));
                    if (button.DesiredSize.Width > remaining && used > 0) break;
                    remaining -= Math.Max(30, button.DesiredSize.Width) + 4;
                    used++;
                }
            }
            visibleWords = used;
            for (; used < LyricWords.Children.Count; used++) LyricWords.Children[used].IsVisible = false;
        }

        void WordSelectionChanged() {
            if (disposed || wordPart == null || wordPart != ViewModel.NotesViewModel.Part) return;
            var selection = ViewModel.NotesViewModel.Selection;
            WordCount.Text = $"{selection.Count} / {words.Length}";
            if (wordPointer == null && selection.Head is { } head && visibleWords > 0) {
                int index = Array.BinarySearch(words, head);
                if (index >= 0 && (index < firstWord || index >= firstWord + visibleWords)) {
                    firstWord = Math.Max(0, index - visibleWords / 3);
                    ShowWords();
                    if (index >= firstWord + visibleWords) {
                        firstWord = index;
                        ShowWords();
                    }
                }
            }
            for (int i = 0; i < visibleWords && firstWord + i < words.Length; ++i) {
                LyricWords.Children[i].Classes.Set("current", selection.Contains(words[firstWord + i]));
            }
        }

        int WordUnderPointer(double x, bool clamp) {
            if (visibleWords == 0) return -1;
            for (int i = 0; i < visibleWords; ++i) {
                if (x < LyricWords.Children[i].Bounds.Right + 2) return firstWord + i;
            }
            return clamp ? firstWord + visibleWords - 1 : -1;
        }

        void WordPressed(object? sender, PointerPressedEventArgs args) {
            if (!args.GetCurrentPoint(LyricWords).Properties.IsLeftButtonPressed || wordPointer != null) return;
            int index = WordUnderPointer(args.GetPosition(LyricWords).X, false);
            if (index < 0) return;
            Focus();
            wordPointer = args.Pointer;
            wordPointer.Capture(LyricWords);
            LocateWord(index, args.KeyModifiers.HasFlag(KeyModifiers.Shift));
            args.Handled = true;
        }

        void LocateWord(int index, bool extend) {
            var model = ViewModel.NotesViewModel;
            if ((uint)index >= (uint)words.Length || wordPart == null || wordPart != model.Part) return;
            if (!extend || wordAnchor < 0 || wordAnchor >= words.Length || !model.Selection.Contains(words[wordAnchor])) {
                wordAnchor = extend && model.Selection.Head is { } head ? Array.IndexOf(words, head) : index;
                if (wordAnchor < 0) wordAnchor = index;
            }
            wordHead = index;
            model.SelectLyricRange(words, wordAnchor, wordHead);
            ViewModel.PlaybackViewModel?.MovePlayPos(wordPart.position + words[index].position);
        }

        void WordMoved(object? sender, PointerEventArgs args) {
            if (args.Pointer != wordPointer) return;
            var x = args.GetPosition(LyricWords).X;
            if (x < 0 || x >= LyricWords.Bounds.Width) ScrollWords(x < 0 ? -1 : 1);
            int index = WordUnderPointer(x, true);
            if (index >= 0 && index != wordHead) {
                wordHead = index;
                ViewModel.NotesViewModel.SelectLyricRange(words, wordAnchor, wordHead);
            }
            args.Handled = true;
        }

        void ScrollWords(int direction) {
            if (direction > 0 && firstWord + visibleWords >= words.Length) return;
            firstWord = Math.Clamp(firstWord + direction, 0, Math.Max(0, words.Length - 1));
            ShowWords();
        }

        void WordWheel(object? sender, PointerWheelEventArgs args) {
            var delta = args.Delta.Y != 0 ? args.Delta.Y : args.Delta.X;
            if (delta == 0) return;
            ScrollWords(-3 * Math.Sign(delta));
            args.Handled = true;
        }

        void WordReleased(object? sender, PointerReleasedEventArgs args) {
            if (args.Pointer != wordPointer) return;
            EndWordDrag();
            args.Handled = true;
        }

        void EndWordDrag() {
            var pointer = wordPointer;
            wordPointer = null;
            if (pointer?.Captured == LyricWords) pointer.Capture(null);
        }
    }
}
