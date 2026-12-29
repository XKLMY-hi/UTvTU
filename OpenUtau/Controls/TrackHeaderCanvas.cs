using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Ustx;
using ReactiveUI;

namespace OpenUtau.App.Controls {
    class TrackHeaderCanvas : Canvas {
        public static readonly DirectProperty<TrackHeaderCanvas, double> TrackHeightProperty =
            AvaloniaProperty.RegisterDirect<TrackHeaderCanvas, double>(
                nameof(TrackHeight),
                o => o.TrackHeight,
                (o, v) => o.TrackHeight = v);
        public static readonly DirectProperty<TrackHeaderCanvas, double> TrackOffsetProperty =
            AvaloniaProperty.RegisterDirect<TrackHeaderCanvas, double>(
                nameof(TrackOffset),
                o => o.TrackOffset,
                (o, v) => o.TrackOffset = v);
        public static readonly DirectProperty<TrackHeaderCanvas, ObservableCollection<UTrack>> ItemsProperty =
            AvaloniaProperty.RegisterDirect<TrackHeaderCanvas, ObservableCollection<UTrack>>(
                nameof(Items),
                o => o.Items,
                (o, v) => o.Items = v);

        public double TrackHeight {
            get => trackHeight;
            private set => SetAndRaise(TrackHeightProperty, ref trackHeight, value);
        }
        public double TrackOffset {
            get => trackOffset;
            private set => SetAndRaise(TrackOffsetProperty, ref trackOffset, value);
        }
        public ObservableCollection<UTrack> Items {
            get => _items;
            set => SetAndRaise(ItemsProperty, ref _items, value ?? new ObservableCollection<UTrack>());
        }

        private double trackHeight;
        private double trackOffset;
        private ObservableCollection<UTrack> _items = new ObservableCollection<UTrack>();

        private readonly Dictionary<UTrack, TrackHeader> trackHeaders = new Dictionary<UTrack, TrackHeader>();
        private TrackAdder? trackAdder;
        private CompositeDisposable? subscriptions;
        private ObservableCollection<UTrack>? observedItems;
        private readonly HashSet<UTrack> selectedTracks = new();

        internal void RenameSelectedTrack() {
            if (!IsEffectivelyVisible || DataContext is not TracksViewModel tracks ||
                tracks.SelectedTracks is not [var selected] || !Items.Contains(selected)) return;
            if (selected.TrackNo < tracks.TrackOffset || selected.TrackNo + 1 > tracks.TrackOffset + tracks.ViewportTracks) {
                tracks.TrackOffset = Math.Clamp(selected.TrackNo, 0, tracks.VScrollBarMax);
                UpdateLayout(); // Realize the selected row before giving the editor focus.
            }
            if (trackHeaders.TryGetValue(selected, out var header)) header.BeginRename();
        }

        internal void FinishRename() =>
            trackHeaders.Values.FirstOrDefault(header => header.TrackNameEditor.IsVisible)?.FinishRename(true);

        long lastMeterSample;

        internal void UpdateMeters(long now) {
            if (!IsEffectivelyVisible || now - lastMeterSample < 29) return;
            float decay = Math.Min(96, (now - lastMeterSample) * .042f);
            lastMeterSample = now;
            // Drain every channel even though only the visible headers have
            // controls. Otherwise scrolling would replay an earlier transient.
            double last = trackHeight <= 0 ? 0 : trackOffset + Bounds.Height / trackHeight;
            for (int i = 0; i < Items.Count; ++i) {
                var track = Items[i];
                int index = track.TrackNo;
                var levels = Core.Render.TrackLevels.ReadHeader(index);
                if (!trackHeaders.TryGetValue(track, out var row)) continue;
                if (index + 1 <= trackOffset || index >= last) row.PeakMeter.Update(-60, -60, 96);
                else row.PeakMeter.Update(levels.Left, levels.Right, decay);
            }
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs attachment) {
            base.OnAttachedToVisualTree(attachment);
            if (subscriptions != null) return;
            var lifetime = new CompositeDisposable();
            subscriptions = lifetime;
            try {
                MessageBus.Current.Listen<TracksRefreshEvent>()
                .Subscribe(_ => {
                    if (!ReferenceEquals(subscriptions, lifetime)) return;
                    // A track move can change ordinals without a collection change.
                    if (Items.Count > EagerLimit) SynchronizeItems();
                    foreach (var header in trackHeaders.Values.ToArray()) {
                        if (header.ViewModel == null) {
                            continue;
                        }
                        header.ViewModel.JudgeMuted();
                        header.ViewModel.ManuallyRaise();
                    }
                    if (trackAdder != null) {
                        trackAdder.TrackNo = Items.Count;
                    }
                }).DisposeWith(lifetime);
                MessageBus.Current.Listen<MixFxChangedNotification>()
                .Subscribe(e => {
                    if (!ReferenceEquals(subscriptions, lifetime)) return;
                    foreach (var (track, header) in trackHeaders.ToArray()) {
                        if (header.ViewModel != null && track.TrackNo == e.trackNo) {
                            header.ViewModel.ManuallyRaise();
                        }
                    }
                }).DisposeWith(lifetime);
                MessageBus.Current.Listen<TrackSelectionEvent>()
                .Subscribe(e => {
                    if (!ReferenceEquals(subscriptions, lifetime)) return;
                    selectedTracks.Clear();
                    selectedTracks.UnionWith(e.selectedTracks);
                    ApplySelection(readViewModel: false);
                }).DisposeWith(lifetime);
                MessageBus.Current.Listen<ThemeChangedEvent>()
                .Subscribe(_ => {
                    if (!ReferenceEquals(subscriptions, lifetime)) return;
                    foreach (var header in trackHeaders.Values.ToArray()) {
                        header.ViewModel?.RefreshSelectionStyle();
                    }
                }).DisposeWith(lifetime);
                ObserveItems();
            } catch {
                StopListening();
                ClearHeaders();
                throw;
            }
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
            StopListening();
            // Headers own document/bus subscribers too; retaining them after detach would
            // retain this canvas through their property bindings. Rebuild from Items on remount.
            ClearHeaders();
            base.OnDetachedFromVisualTree(e);
        }

        private void StopListening() {
            var lifetime = subscriptions;
            subscriptions = null; // Reject callbacks already queued for this attachment.
            lifetime?.Dispose();
            if (observedItems != null) observedItems.CollectionChanged -= Items_CollectionChanged;
            observedItems = null;
        }

        protected override void OnInitialized() {
            base.OnInitialized();
            trackAdder = new TrackAdder();
            trackAdder.DataContext = DataContext;
            trackAdder.Bind(this);
            trackAdder.TrackNo = Items.Count;
            Children.Add(trackAdder);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == ItemsProperty) {
                if (subscriptions != null) ObserveItems();
            } else if (change.Property == TrackOffsetProperty || change.Property == TrackHeightProperty) {
                if (subscriptions != null && Items.Count > EagerLimit) InvalidateMeasure();
            } else if (change.Property == DataContextProperty) {
                if (trackAdder != null) {
                    trackAdder.DataContext = DataContext;
                }
                ApplySelection();
            }
        }

        private void ObserveItems() {
            if (observedItems != null) observedItems.CollectionChanged -= Items_CollectionChanged;
            observedItems = Items;
            observedItems.CollectionChanged += Items_CollectionChanged;
            SynchronizeItems();
        }

        private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) {
            if (subscriptions != null && ReferenceEquals(sender, observedItems)) SynchronizeItems();
        }

        const int EagerLimit = 24;
        const int BufferRows = 3;
        int firstRealized, afterRealized;

        protected override Size MeasureOverride(Size availableSize) {
            if (subscriptions != null && Items.Count > EagerLimit) {
                var range = VisibleRange(availableSize.Height);
                if (range != (firstRealized, afterRealized)) SynchronizeItems(range);
            }
            return base.MeasureOverride(availableSize);
        }

        (int First, int After) VisibleRange(double height) {
            if (Items.Count <= EagerLimit) return (0, int.MaxValue);
            double extent = height > 0 && double.IsFinite(height) ? height : Bounds.Height;
            int rows = extent > 0 && trackHeight > 0 ? (int)Math.Ceiling(extent / trackHeight) + 1 : 8;
            int count = rows + BufferRows * 2;
            int first = Math.Clamp((int)Math.Floor(trackOffset) - BufferRows, 0, Math.Max(0, Items.Count - count));
            return (first, first + count);
        }

        private void SynchronizeItems() => SynchronizeItems(VisibleRange(Bounds.Height));

        private void SynchronizeItems((int First, int After) range) {
            (firstRealized, afterRealized) = range;
            // Items is in insertion order, so index by the live project row,
            // never by collection position. Keep focused inputs alive until
            // focus actually leaves the row.
            var current = new HashSet<UTrack>(Items);
            var spare = new Queue<UTrack>();
            foreach (var (track, header) in trackHeaders.ToArray()) {
                if (!current.Contains(track)) Remove(track);
                else if ((track.TrackNo < firstRealized || track.TrackNo >= afterRealized) && header.CanChangeTrack)
                    spare.Enqueue(track);
            }
            foreach (var track in Items) {
                if (track.TrackNo < firstRealized || track.TrackNo >= afterRealized || trackHeaders.ContainsKey(track)) continue;
                if (spare.TryDequeue(out var old)) {
                    var row = trackHeaders[old];
                    trackHeaders.Remove(old);
                    trackHeaders.Add(track, row);
                    row.ChangeTrack(track);
                } else Add(track);
            }
            while (spare.TryDequeue(out var unused)) Remove(unused);
            selectedTracks.IntersectWith(current);
            ApplySelection();
            if (trackAdder != null) trackAdder.TrackNo = Items.Count;
        }

        private void ApplySelection(bool readViewModel = true) {
            if (readViewModel && DataContext is TracksViewModel vm) {
                selectedTracks.Clear();
                selectedTracks.UnionWith(vm.SelectedTracks);
            }
            foreach (var (track, header) in trackHeaders.ToArray()) {
                if (header.ViewModel != null) header.ViewModel.IsSelected = selectedTracks.Contains(track);
            }
        }

        private void ClearHeaders() {
            foreach (var track in trackHeaders.Keys.ToArray()) Remove(track);
        }

        void Add(UTrack track) {
            var vm = new TrackHeaderViewModel(track);
            TrackHeader? header = null;
            try {
                header = new TrackHeader() { DataContext = vm, ViewModel = vm };
                header.Bind(track, this);
                trackHeaders.Add(track, header);
                Children.Add(header);
            } catch {
                trackHeaders.Remove(track);
                if (header != null) {
                    header.Dispose();
                    Children.Remove(header);
                } else vm.Dispose();
                throw;
            }
        }

        void Remove(UTrack track) {
            if (!trackHeaders.Remove(track, out var header)) return;
            try { header.Dispose(); }
            finally { Children.Remove(header); }
            if (trackAdder != null) {
                trackAdder.TrackNo = Items.Count;
            }
        }
    }
}
