using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using OpenUtau.Theming;
using ReactiveUI;
using System.Reactive.Disposables;
using System.Reactive.Linq;

namespace OpenUtau.App.Controls {
    class NotesCanvas : Control {
        static readonly IBrush UTVTagBrush = new ImmutableSolidColorBrush(Color.Parse("#19695D"));
        public static readonly DirectProperty<NotesCanvas, double> TickWidthProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, double>(
                nameof(TickWidth),
                o => o.TickWidth,
                (o, v) => o.TickWidth = v);
        public static readonly DirectProperty<NotesCanvas, double> TrackHeightProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, double>(
                nameof(TrackHeight),
                o => o.TrackHeight,
                (o, v) => o.TrackHeight = v);
        public static readonly DirectProperty<NotesCanvas, double> TickOffsetProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, double>(
                nameof(TickOffset),
                o => o.TickOffset,
                (o, v) => o.TickOffset = v);
        public static readonly DirectProperty<NotesCanvas, double> TrackOffsetProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, double>(
                nameof(TrackOffset),
                o => o.TrackOffset,
                (o, v) => o.TrackOffset = v);
        public static readonly DirectProperty<NotesCanvas, UVoicePart?> PartProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, UVoicePart?>(
                nameof(Part),
                o => o.Part,
                (o, v) => o.Part = v);
        public static readonly DirectProperty<NotesCanvas, bool> ShowPitchProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, bool>(
                nameof(ShowPitch),
                o => o.ShowPitch,
                (o, v) => o.ShowPitch = v);
        public static readonly DirectProperty<NotesCanvas, bool> ShowFinalPitchProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, bool>(
                nameof(ShowFinalPitch),
                o => o.ShowFinalPitch,
                (o, v) => o.ShowFinalPitch = v);
        public static readonly DirectProperty<NotesCanvas, bool> ShowVibratoProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, bool>(
                nameof(ShowVibrato),
                o => o.ShowVibrato,
                (o, v) => o.ShowVibrato = v);
        public static readonly DirectProperty<NotesCanvas, bool> ShowPhonemizerTagsProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, bool>(
                nameof(ShowPhonemizerTags),
                o => o.ShowPhonemizerTags,
                (o, v) => o.ShowPhonemizerTags = v);
        public static readonly DirectProperty<NotesCanvas, bool> ShowPlaybackNoteHighlightProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, bool>(
                nameof(ShowPlaybackNoteHighlight),
                o => o.ShowPlaybackNoteHighlight,
                (o, v) => o.ShowPlaybackNoteHighlight = v);
        public static readonly DirectProperty<NotesCanvas, bool> ShowPlaybackNoteBounceProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, bool>(
                nameof(ShowPlaybackNoteBounce),
                o => o.ShowPlaybackNoteBounce,
                (o, v) => o.ShowPlaybackNoteBounce = v);
        public static readonly DirectProperty<NotesCanvas, int> PlayPosTickProperty =
            AvaloniaProperty.RegisterDirect<NotesCanvas, int>(
                nameof(PlayPosTick),
                o => o.PlayPosTick,
                (o, v) => o.PlayPosTick = v);

        public double TickWidth {
            get => tickWidth;
            private set => SetAndRaise(TickWidthProperty, ref tickWidth, value);
        }
        public double TrackHeight {
            get => trackHeight;
            private set => SetAndRaise(TrackHeightProperty, ref trackHeight, value);
        }
        public double TickOffset {
            get => tickOffset;
            private set => SetAndRaise(TickOffsetProperty, ref tickOffset, value);
        }
        public double TrackOffset {
            get => trackOffset;
            private set => SetAndRaise(TrackOffsetProperty, ref trackOffset, value);
        }
        public UVoicePart? Part {
            get => part;
            set => SetAndRaise(PartProperty, ref part, value);
        }
        public bool ShowPitch {
            get => showPitch;
            private set => SetAndRaise(ShowPitchProperty, ref showPitch, value);
        }
        public bool ShowFinalPitch {
            get => showFinalPitch;
            private set => SetAndRaise(ShowFinalPitchProperty, ref showFinalPitch, value);
        }
        public bool ShowVibrato {
            get => showVibrato;
            private set => SetAndRaise(ShowVibratoProperty, ref showVibrato, value);
        }
        public bool ShowPhonemizerTags {
            get => showPhonemizerTags;
            private set => SetAndRaise(ShowPhonemizerTagsProperty, ref showPhonemizerTags, value);
        }
        public bool ShowPlaybackNoteHighlight {
            get => showPlaybackNoteHighlight;
            private set => SetAndRaise(ShowPlaybackNoteHighlightProperty, ref showPlaybackNoteHighlight, value);
        }
        public bool ShowPlaybackNoteBounce {
            get => showPlaybackNoteBounce;
            private set => SetAndRaise(ShowPlaybackNoteBounceProperty, ref showPlaybackNoteBounce, value);
        }
        public int PlayPosTick {
            get => playPosTick;
            private set => SetAndRaise(PlayPosTickProperty, ref playPosTick, value);
        }

        private double tickWidth;
        private double trackHeight;
        private double tickOffset;
        private double trackOffset;
        private UVoicePart? part;
        // UI publishes the identity separately; worker callbacks never read an
        // Avalonia control property while deciding which attachment to target.
        private volatile UVoicePart? eventPart;
        private bool showPitch = true;
        private bool showFinalPitch = true;
        private bool showVibrato = true;
        private bool showPhonemizerTags = true;
        private bool showPlaybackNoteHighlight;
        private bool showPlaybackNoteBounce;
        private int playPosTick = int.MinValue;

        private UNote? activePlaybackNote;
        private UNote? fadingPlaybackNote;
        private float activeHighlight;
        private float fadingHighlight;
        private float activeBounceElapsed;
        private DateTime highlightLastFrame = DateTime.UtcNow;
        private readonly DispatcherTimer highlightTimer;
        private readonly Dictionary<(Color from, Color to, byte amount), IBrush> highlightBrushes = new();
        private bool playbackSeekPending = true;
        private bool renderPassActive;
        private bool invalidatePending;
        private CompositeDisposable? subscriptions;

        private bool MotionReduced => Preferences.Default.ReduceMotion || Md3Motion.GetReduced(this);
        private const float PlaybackHighlightFadeInPerSecond = 8.0f;
        private const float PlaybackHighlightFadeOutPerSecond = 6.2f;
        private const float PlaybackNoteBounceDuration = 0.25f;
        private const double PlaybackNoteBounceHeight = 12.0;
        private UNote? hoverNote;
        private UNote? fadingHoverNote;
        private float hoverGlow;
        private float hoverFadeGlow;
        private DateTime hoverLastFrame = DateTime.UtcNow;
        private readonly DispatcherTimer hoverTimer;
        private Point lastPointerPos;
        private readonly Dictionary<(Color color, byte alpha, int thickness), Pen> glowPens = new();

        // 注意：Avalonia 的绘制是**保留模式**（记录的是几何体对象引用）⇒ 同一次 Render 里
        // **不能**让多处绘制共用一个 Geometry/Points 实例：后一次赋值会把先前已画出去的图形一起改掉。
        // 这三条曲线在同一个 pass 里依次绘制（最终音高线 → 弯音线 → 颤音线），必须各用各的实例。
        private PolylineGeometry polylineGeometry = new PolylineGeometry();   // 弯音线（音高线）
        private Points points = new Points();
        private readonly PolylineGeometry vibratoGeometry = new PolylineGeometry();   // 颤音线
        private readonly Points vibratoPoints = new Points();
        private readonly PolylineGeometry finalPitchGeometry = new PolylineGeometry(); // 最终音高线
        private readonly Points finalPitchPoints = new Points();

        private HashSet<UNote> selectedNotes = new HashSet<UNote>();
        private Geometry pointGeometry;

        private readonly List<UPart> otherPartsInView = new();
        private readonly Dictionary<UPart, (ImmutableSolidColorBrush Body, ImmutablePen Edge)> referenceInk = new();

        public NotesCanvas() {
            ClipToBounds = true;
            pointGeometry = new EllipseGeometry(new Rect(-2.5, -2.5, 5, 5));

            highlightTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000.0 / 30.0) };
            hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000.0 / 60.0) };
        }

        void OnHighlightTick(object? sender, EventArgs args) {
            if (subscriptions != null) UpdatePlaybackHighlight(false);
        }

        void OnHoverTick(object? sender, EventArgs args) {
            if (subscriptions != null) UpdateHoverGlow();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs attachment) {
            base.OnAttachedToVisualTree(attachment);
            if (subscriptions != null) return;
            var lifetime = new CompositeDisposable();
            subscriptions = lifetime;
            highlightTimer.Tick += OnHighlightTick;
            hoverTimer.Tick += OnHoverTick;
            try {
                MessageBus.Current.Listen<NotesRefreshEvent>()
                    .Subscribe(_ => RunForAttachment(lifetime, InvalidateVisual)).DisposeWith(lifetime);
                MessageBus.Current.Listen<NotesSelectionEvent>()
                    .Subscribe(e => RunForAttachment(lifetime, () => {
                        selectedNotes.Clear();
                        selectedNotes.UnionWith(e.selectedNotes);
                        selectedNotes.UnionWith(e.tempSelectedNotes);
                        InvalidateVisual();
                    })).DisposeWith(lifetime);
                MessageBus.Current.Listen<ThemeChangedEvent>()
                    .Subscribe(_ => RunForAttachment(lifetime, RefreshGhostNotes)).DisposeWith(lifetime);
                ObserveReferences((DataContext as PianoRollViewModel)?.NotesViewModel.Reference);
                MessageBus.Current.Listen<PartRefreshEvent>()
                    .Subscribe(_ => RunForAttachment(lifetime, RefreshGhostNotes)).DisposeWith(lifetime);
                RestoreSelection();
                RefreshGhostNotes();
                ResetAnimation();
                UpdatePlaybackHighlight(true);
                InvalidateVisual();
            } catch {
                StopListening();
                throw;
            }
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs attachment) {
            StopListening();
            otherPartsInView.Clear();
            referenceInk.Clear();
            base.OnDetachedFromVisualTree(attachment);
        }

        private void RunForAttachment(CompositeDisposable lifetime, Action action) {
            if (!ReferenceEquals(subscriptions, lifetime)) return;
            if (!affinity.IsOwner) {
                var targetPart = eventPart;
                Dispatcher.UIThread.Post(() => {
                    if (ReferenceEquals(subscriptions, lifetime) && ReferenceEquals(Part, targetPart)) action();
                });
            } else action();
        }

        readonly UiThreadAffinity affinity = new();

        VocalReference? observedReference;

        private void ObserveReferences(VocalReference? next) {
            if (observedReference == next) return;
            if (observedReference != null) observedReference.GuidesChanged -= RefreshReferences;
            observedReference = next;
            if (next != null) next.GuidesChanged += RefreshReferences;
        }

        private void RefreshReferences(VocalReference source) {
            if (subscriptions is { } lifetime) RunForAttachment(lifetime, () => {
                if (source == observedReference) RefreshGhostNotes();
            });
        }

        private void StopListening() {
            var lifetime = subscriptions;
            subscriptions = null;
            ObserveReferences(null);
            highlightTimer.Tick -= OnHighlightTick;
            hoverTimer.Tick -= OnHoverTick;
            lifetime?.Dispose();
            ResetAnimation();
        }

        private void ResetAnimation() {
            highlightTimer.Stop();
            hoverTimer.Stop();
            activePlaybackNote = fadingPlaybackNote = null;
            activeHighlight = fadingHighlight = activeBounceElapsed = 0;
            hoverNote = fadingHoverNote = null;
            hoverGlow = hoverFadeGlow = 0;
            highlightLastFrame = hoverLastFrame = DateTime.UtcNow;
            playbackSeekPending = true;
            invalidatePending = false;
        }

        private void RestoreSelection() {
            if (DataContext is PianoRollViewModel viewModel) {
                selectedNotes.Clear();
                selectedNotes.UnionWith(viewModel.NotesViewModel.Selection);
                selectedNotes.UnionWith(viewModel.NotesViewModel.Selection.TempSelectedNotes);
            }
        }

        void RefreshGhostNotes() {
            otherPartsInView.Clear();
            referenceInk.Clear();
            if (DataContext is PianoRollViewModel vm && Part != null && Part == vm.NotesViewModel.Part) {
                otherPartsInView.AddRange(vm.NotesViewModel.Reference.Parts);
            }
            InvalidateVisual();
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == Md3Motion.ReducedProperty && MotionReduced) {
                SettleHover();
                UpdatePlaybackHighlight(true);
            }
            if (change.Property == PartProperty) {
                eventPart = part;
                selectedNotes.Clear();
                ResetAnimation();
                if (subscriptions != null) {
                    RestoreSelection();
                    RefreshGhostNotes();
                    UpdatePlaybackHighlight(true);
                } else {
                    otherPartsInView.Clear();
                    referenceInk.Clear();
                }
            } else if (change.Property == DataContextProperty && subscriptions != null) {
                ObserveReferences((DataContext as PianoRollViewModel)?.NotesViewModel.Reference);
                RestoreSelection();
                RefreshGhostNotes();
            }
            if (change.Property == PlayPosTickProperty) {
                if (!ShowPlaybackNoteHighlight && !ShowPlaybackNoteBounce) {
                    return;
                }
                playbackSeekPending = true;
                UpdatePlaybackHighlight(true);
                return;
            }
            if (change.Property == ShowPlaybackNoteHighlightProperty ||
                change.Property == ShowPlaybackNoteBounceProperty) {
                playbackSeekPending = true;
                UpdatePlaybackHighlight(false);
                InvalidateVisual();
                return;
            }
            InvalidateVisual();
        }

        protected override void OnPointerMoved(PointerEventArgs e) {
            base.OnPointerMoved(e);
            lastPointerPos = e.GetPosition(this);
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) {
                SetHoveredNote(null);
            } else {
                UpdateHoveredNote();
            }
        }

        protected override void OnPointerExited(PointerEventArgs e) {
            base.OnPointerExited(e);
            SetHoveredNote(null);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e) {
            base.OnPointerPressed(e);
            SetHoveredNote(null);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e) {
            base.OnPointerReleased(e);
            UpdateHoveredNote();
        }

        void UpdateHoveredNote() {
            if (!Preferences.Default.NoteHoverGlow || Part == null) {
                SetHoveredNote(null);
                return;
            }
            var viewModel = ((PianoRollViewModel?)DataContext)?.NotesViewModel;
            if (viewModel == null) {
                SetHoveredNote(null);
                return;
            }
            SetHoveredNote(viewModel.SelectableNote);
        }

        void SetHoveredNote(UNote? note) {
            if (subscriptions == null) return;
            if (!Preferences.Default.NoteHoverGlow) {
                note = null;
            }
            if (ReferenceEquals(note, hoverNote)) {
                return;
            }
            if (hoverNote != null && hoverGlow > 0.001f) {
                fadingHoverNote = hoverNote;
                hoverFadeGlow = hoverGlow;
            } else if (hoverNote != null) {
                fadingHoverNote = null;
                hoverFadeGlow = 0;
            }
            hoverNote = note;
            hoverGlow = 0;
            hoverLastFrame = DateTime.UtcNow;
            if (MotionReduced) SettleHover();
            else hoverTimer.Start();
        }

        void SettleHover() {
            hoverTimer?.Stop();
            hoverGlow = hoverNote == null ? 0 : 1;
            fadingHoverNote = null;
            hoverFadeGlow = 0;
            InvalidateVisual();
        }

        void UpdateHoverGlow() {
            if (subscriptions == null) return;
            if (MotionReduced) { SettleHover(); return; }
            var now = DateTime.UtcNow;
            float dt = (float)Math.Clamp((now - hoverLastFrame).TotalSeconds, 0, 0.1);
            hoverLastFrame = now;
            float step = dt / (float)Md3Motion.EffectsFast.TotalSeconds;
            bool changed = false;
            float newActive = MoveTowards(hoverGlow, hoverNote == null ? 0f : 1f, step);
            if (newActive != hoverGlow) {
                hoverGlow = newActive;
                changed = true;
            }
            float newFade = MoveTowards(hoverFadeGlow, 0f, step);
            if (newFade != hoverFadeGlow) {
                hoverFadeGlow = newFade;
                changed = true;
            }
            if (hoverFadeGlow <= 0.001f) {
                fadingHoverNote = null;
                hoverFadeGlow = 0;
            }
            bool settled = (hoverNote == null ? hoverGlow == 0f : hoverGlow == 1f) && fadingHoverNote == null;
            if (!changed && settled) {
                hoverTimer.Stop();
                return;
            }
            InvalidateVisual();
        }

        float GetHoverGlow(UNote note) {
            if (note == hoverNote) {
                return hoverGlow;
            }
            if (note == fadingHoverNote) {
                return hoverFadeGlow;
            }
            return 0f;
        }

        Pen GetGlowPen(Color color, byte alpha, int thickness) {
            var key = (color, alpha, thickness);
            if (!glowPens.TryGetValue(key, out var pen)) {
                pen = new Pen(new ImmutableSolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B)), thickness) {
                    LineJoin = PenLineJoin.Round,
                };
                glowPens[key] = pen;
            }
            return pen;
        }

        void DrawHoverGlow(DrawingContext context, Point leftTop, Size size, double radius, IBrush brush, float glow) {
            if (glow <= 0.01f || !(brush is ISolidColorBrush solid)) {
                return;
            }
            byte alpha = (byte)Math.Clamp((int)Math.Round(glow * 100), 0, 255);
            context.DrawRectangle(null, GetGlowPen(solid.Color, alpha, 2),
                Inflate(leftTop, size, 1), radius + 1, radius + 1);
            context.DrawRectangle(null, GetGlowPen(solid.Color, (byte)(alpha * 2 / 5), 3),
                Inflate(leftTop, size, 2.5), radius + 2.5, radius + 2.5);
        }

        static Rect Inflate(Point leftTop, Size size, double d) =>
            new Rect(leftTop.X - d, leftTop.Y - d, size.Width + d * 2, size.Height + d * 2);

        private IBrush noteBody = Brushes.LightGray;
        private IBrush noteSelected = Brushes.White;
        private IBrush noteInk = Brushes.Black;

        public override void Render(DrawingContext context) {
            noteBody = ArrangementVisuals.Brush("Next.Selection", ThemeManager.AccentBrush1);
            noteSelected = ArrangementVisuals.Brush("Next.NoteSelected", ThemeManager.AccentBrush2);
            noteInk = ArrangementVisuals.Brush("Next.OnSelection", Brushes.Black);
            base.Render(context);
            if (Part == null) {
                return;
            }
            var viewModel = ((PianoRollViewModel?)DataContext)?.NotesViewModel;
            if (viewModel == null) {
                return;
            }
            renderPassActive = true;
            try {
                DrawBackgroundForHitTest(context);
                double leftTick = TickOffset - 480;
                double rightTick = TickOffset + Bounds.Width / TickWidth + 480;
                bool hidePitch = viewModel.TickWidth <= ViewConstants.PianoRollTickWidthShowDetails * 0.5;
                bool seek = playbackSeekPending;
                playbackSeekPending = false;
                UpdatePlaybackHighlight(seek);

                RenderReferences(viewModel, context);

                RenderOutsideOpenPart(viewModel, context);
                RenderOtherPartsOnTrack(viewModel, context, leftTick, rightTick);
                foreach (var note in Part.notes) {
                    if (note.LeftBound >= rightTick || note.RightBound <= leftTick) {
                        continue;
                    }
                    RenderNoteBody(note, viewModel, context);
                }
                if (!viewModel.ShowVocalTools) return;
                if (ShowFinalPitch && !hidePitch) {
                    RenderFinalPitch(leftTick, rightTick, viewModel, context);
                }
                foreach (var note in Part.notes) {
                    if (note.LeftBound >= rightTick || note.RightBound <= leftTick) {
                        continue;
                    }
                    if (ShowPitch && !hidePitch) {
                        RenderPitchBend(note, viewModel, context);
                    }
                    if ((ShowPitch || ShowVibrato) && !hidePitch) {
                        RenderVibrato(note, viewModel, context);
                    }
                    if (ShowVibrato && !note.Error && !hidePitch) {
                        RenderVibratoToggle(note, viewModel, context);
                        RenderVibratoControl(note, viewModel, context);
                    }
                }
            } finally {
                renderPassActive = false;
            }
        }

        private void DrawBackgroundForHitTest(DrawingContext context) {
            context.DrawRectangle(Brushes.Transparent, null, Bounds.WithX(0).WithY(0));
        }

        private void UpdatePlaybackHighlight(bool seek) {
            if (subscriptions == null) return;
            var now = DateTime.UtcNow;
            float dt = (float)Math.Clamp((now - highlightLastFrame).TotalSeconds, 0, 0.1);
            highlightLastFrame = now;
            var target = ((!ShowPlaybackNoteHighlight && !ShowPlaybackNoteBounce) || !PlaybackManager.Inst.PlayingMaster)
                ? null
                : seek || activePlaybackNote == null ? FindPlaybackNote() : activePlaybackNote;
            if (MotionReduced) {
                bool highlightChanged = activePlaybackNote != target ||
                    activeHighlight != (ShowPlaybackNoteHighlight && target != null ? 1 : 0) ||
                    fadingPlaybackNote != null;
                activePlaybackNote = target;
                activeHighlight = ShowPlaybackNoteHighlight && target != null ? 1 : 0;
                fadingPlaybackNote = null;
                fadingHighlight = 0;
                activeBounceElapsed = PlaybackNoteBounceDuration;
                highlightTimer.Stop();
                if (highlightChanged && !renderPassActive) InvalidateVisual();
                return;
            }
            bool changed = false;
            if (target != activePlaybackNote) {
                if (activePlaybackNote != null && activeHighlight > 0.001f) {
                    fadingPlaybackNote = activePlaybackNote;
                    fadingHighlight = activeHighlight;
                }
                activePlaybackNote = target;
                activeHighlight = 0;
                activeBounceElapsed = 0;
                changed = true;
            }
            float newActive = MoveTowards(activeHighlight, !ShowPlaybackNoteHighlight || activePlaybackNote == null ? 0 : 1,
                PlaybackHighlightFadeInPerSecond * dt);
            if (newActive != activeHighlight) {
                activeHighlight = newActive;
                changed = true;
            }
            float newFading = MoveTowards(fadingHighlight, 0,
                PlaybackHighlightFadeOutPerSecond * dt);
            if (newFading != fadingHighlight) {
                fadingHighlight = newFading;
                changed = true;
            }
            if (fadingHighlight <= 0.001f) {
                fadingPlaybackNote = null;
                fadingHighlight = 0;
            }
            bool bouncing = ShowPlaybackNoteBounce && activePlaybackNote != null &&
                activeBounceElapsed < PlaybackNoteBounceDuration;
            if (bouncing) {
                activeBounceElapsed += dt;
                changed = true;
            }
            bool needed = activeHighlight > 0.001f || fadingHighlight > 0.001f || bouncing ||
                (ShowPlaybackNoteHighlight && activePlaybackNote != null);
            if (needed) {
                if (!highlightTimer.IsEnabled) {
                    highlightTimer.Start();
                }
            } else if (highlightTimer.IsEnabled) {
                highlightTimer.Stop();
            }
            if (changed) {
                if (renderPassActive) {
                    if (!invalidatePending) {
                        invalidatePending = true;
                        var lifetime = subscriptions;
                        var renderedPart = Part;
                        Dispatcher.UIThread.Post(() => {
                            if (!ReferenceEquals(subscriptions, lifetime) || !ReferenceEquals(Part, renderedPart)) return;
                            invalidatePending = false;
                            InvalidateVisual();
                        }, DispatcherPriority.Background);
                    }
                } else {
                    InvalidateVisual();
                }
            }
        }

        private UNote? FindPlaybackNote() {
            var viewModel = ((PianoRollViewModel?)DataContext)?.NotesViewModel;
            return viewModel?.FindVoiceNoteAtTick(PlayPosTick);
        }

        private Vector GetPlaybackBounceOffset(UNote note) {
            if (MotionReduced || !ShowPlaybackNoteBounce || note != activePlaybackNote || !PlaybackManager.Inst.PlayingMaster) {
                return default;
            }
            double progress = Math.Clamp(activeBounceElapsed / PlaybackNoteBounceDuration, 0, 1);
            double height = Math.Min(PlaybackNoteBounceHeight, TrackHeight * 0.4);
            return new Vector(0, -Math.Sin(progress * Math.PI) * height);
        }

        private IBrush BlendBrush(IBrush from, IBrush to, float amount) {
            if (amount <= 0.001f || from is not ISolidColorBrush fromSolid || to is not ISolidColorBrush toSolid) return from;
            byte quantizedAmount = (byte)Math.Clamp((int)Math.Round(amount * 255), 0, 255);
            var key = (fromSolid.Color, toSolid.Color, quantizedAmount);
            if (!highlightBrushes.TryGetValue(key, out var brush)) {
                float t = quantizedAmount / 255f;
                var a = fromSolid.Color;
                var b = toSolid.Color;
                brush = new SolidColorBrush(Color.FromArgb(
                    (byte)(a.A + (b.A - a.A) * t),
                    (byte)(a.R + (b.R - a.R) * t),
                    (byte)(a.G + (b.G - a.G) * t),
                    (byte)(a.B + (b.B - a.B) * t)));
                highlightBrushes[key] = brush;
            }
            return brush;
        }

        private static float MoveTowards(float value, float target, float delta) =>
            Math.Abs(target - value) <= delta ? target : value + Math.Sign(target - value) * delta;

        // Shades where the open part isn't, darker on a dark theme to show as much.
        static readonly IBrush OutsideOpenPartLight = new SolidColorBrush(Avalonia.Media.Colors.Black, 0.12);
        static readonly IBrush OutsideOpenPartDark = new SolidColorBrush(Avalonia.Media.Colors.Black, 0.35);
        // How solid the notes of the other parts on the track are.
        public const double OtherPartOpacity = 0.6;

        /// <summary>Shades the piano roll before and after the open part, where its notes can't go.</summary>
        private void RenderOutsideOpenPart(NotesViewModel viewModel, DrawingContext context) {
            double start = viewModel.TickToneToPoint(0, 0).X;
            double end = viewModel.TickToneToPoint(Part!.Duration, 0).X;
            var brush = ThemeManager.IsDarkMode ? OutsideOpenPartDark : OutsideOpenPartLight;
            if (start > 0) {
                context.FillRectangle(brush, new Rect(0, 0, start, Bounds.Height));
            }
            if (end < Bounds.Width) {
                context.FillRectangle(brush, new Rect(end, 0, Bounds.Width - end, Bounds.Height));
            }
        }

        /// <summary>
        /// Draws the notes of the other voice parts on the open part's track, as notes of the open part
        /// look but see-through, under the open part's notes.
        /// </summary>
        private void RenderOtherPartsOnTrack(NotesViewModel viewModel, DrawingContext context, double leftTick, double rightTick) {
            using var opacity = context.PushOpacity(OtherPartOpacity);
            foreach (var other in viewModel.OtherPartsOnTrack) {
                // Ticks of the other part, relative to the open part as the view's ticks are.
                int offset = other.position - Part!.position;
                if (other.position + other.Duration <= Part.position + leftTick || Part.position + rightTick <= other.position) {
                    continue;
                }
                using var moved = context.PushTransform(Matrix.CreateTranslation(offset * TickWidth, 0));
                foreach (var note in other.notes) {
                    if (note.LeftBound + offset >= rightTick || note.RightBound + offset <= leftTick) {
                        continue;
                    }
                    RenderNoteBody(note, viewModel, context);
                }
            }
        }

        UNote? fadeTarget;
        NotePerformance? fadePreview;
        internal void PreviewFade(UNote? note, NotePerformance? preview) {
            fadeTarget = note;
            fadePreview = preview;
            InvalidateVisual();
        }

        // Pitch, note extension and UTVocal expressions are retained for a
        // future singer. Instruments use the MIDI key and the playing envelope.
        void RenderPlayingNote(DrawingContext context, UNote note, Point p, Size size, IBrush ink) {
            if (size.Width < 4 || size.Height < 5) return;
            var playing = note == fadeTarget ? fadePreview ?? note.Playing : note.Playing;
            double fadeIn = Math.Min(note.duration, playing.FadeInTicks);
            double fadeOut = Math.Min(note.duration, playing.FadeOutTicks);
            if (fadeIn + fadeOut > 0) {
                double scale = (size.Width - 2) / Math.Max(note.duration, fadeIn + fadeOut);
                using var opacity = context.PushOpacity(.48);
                var pen = new Pen(ink, 1.2);
                if (fadeIn > 0) context.DrawLine(pen, new Point(p.X + 1, p.Y + size.Height - 2),
                    new Point(p.X + 1 + fadeIn * scale, p.Y + 2));
                if (fadeOut > 0) context.DrawLine(pen, new Point(p.X + size.Width - 1 - fadeOut * scale, p.Y + 2),
                    new Point(p.X + size.Width - 1, p.Y + size.Height - 2));
            }
            if (selectedNotes.Contains(note) && NotesGeometry.CanShowHandles(size)) {
                var handles = NotesGeometry.FadeHandles(new Rect(p, size), note.duration, playing);
                context.DrawEllipse(ink, null, handles.Attack, 2.2, 2.2);
                context.DrawEllipse(ink, null, handles.Release, 2.2, 2.2);
            }
            if (size.Width < 22 || size.Height < 12) return;
            var key = MusicMath.GetToneName(note.tone);
            int font = size.Height < 17 ? 10 : 12;
            var text = TextLayoutCache.Get(key, ink, font, useUiFont: Preferences.Default.UseUiFontForNotes);
            if (text.Width + 6 > size.Width) return;
            if (size.Width >= 58) {
                var full = TextLayoutCache.Get($"{key}  ·  {playing.Velocity}", ink, font,
                    useUiFont: Preferences.Default.UseUiFontForNotes);
                if (full.Width + 8 < size.Width) text = full;
            }
            text.Draw(context, new Point(p.X + 4, p.Y + (size.Height - text.Height) / 2));
        }

        private void RenderNoteBody(UNote note, NotesViewModel viewModel, DrawingContext context) {
            // 几何走单一来源（W38 抽取）：音符体内缩口径见 NotesGeometry.NoteBodyRect
            Rect bodyRect = NotesGeometry.NoteBodyRect(
                viewModel.TickToneToPoint(note.position, viewModel.ShowVocalTools ? note.AdjustedTone : note.tone),
                viewModel.TickToneToSize(note.duration, 1));
            Point leftTop = bodyRect.TopLeft;
            Size size = bodyRect.Size;
            leftTop += GetPlaybackBounceOffset(note);
            Point rightBottom = new Point(leftTop.X + size.Width, leftTop.Y + size.Height);
            bool invalid = viewModel.ShowVocalTools && note.Error;
            var ink = invalid ? Brushes.White : noteInk;
            var brush = selectedNotes.Contains(note)
                ? (invalid ? ThemeManager.AccentBrush2Semi : noteSelected)
                : (invalid ? ThemeManager.AccentBrush1Semi : noteBody);
            if (!selectedNotes.Contains(note)) {
                float highlight = ShowPlaybackNoteHighlight
                    ? (note == activePlaybackNote ? activeHighlight : note == fadingPlaybackNote ? fadingHighlight : 0)
                    : 0;
                if (highlight > 0.001f) {
                    brush = BlendBrush(brush, invalid ? ThemeManager.AccentBrush2Semi : noteSelected, highlight);
                }
            }
            context.DrawRectangle(brush, null, new Rect(leftTop, rightBottom), NotesGeometry.NoteBodyCornerRadius, NotesGeometry.NoteBodyCornerRadius);
            if (Preferences.Default.NoteHoverGlow) {
                DrawHoverGlow(context, leftTop, size, 2, brush, GetHoverGlow(note));
            }
            if (!viewModel.ShowVocalTools) {
                RenderPlayingNote(context, note, leftTop, size, ink);
                return;
            }
            if (TrackHeight < 10 || note.lyric.Length == 0) {
                return;
            }
            if (Part != null && (uint)Part.trackNo < (uint)DocManager.Inst.Project.tracks.Count &&
                DocManager.Inst.Project.tracks[Part.trackNo].Singer?.SingerType == USingerType.UTVocal &&
                note.phonemeExpressions.FirstOrDefault(e=>e.abbr=="uvs") is { value: >=1 and <=5 } style) {
                var label = ThemeManager.GetString("utvocal.tags").Split('|')[(int)style.value];
                var tag = TextLayoutCache.Get(label, Brushes.White, 11, useUiFont: Preferences.Default.UseUiFontForNotes);
                var rect = new Rect(leftTop.X+(ShowPhonemizerTags && TrackHeight>=20 ? 24 : 1),
                    leftTop.Y-tag.Height-5,tag.Width+8,tag.Height+3);
                context.DrawRectangle(UTVTagBrush,null,rect,4,4);
                using (context.PushTransform(Matrix.CreateTranslation(rect.X+4,rect.Y+1))) {
                    tag.Draw(context,new Point());
                }
            }
            if (ShowPhonemizerTags && TrackHeight >= 20) {
                string currentOver = note.PhonemizerOverride ?? "";
                bool isCurrentDefault = string.IsNullOrEmpty(currentOver) || currentOver.Equals("Default", StringComparison.OrdinalIgnoreCase);
                string currentPh = isCurrentDefault ? "Default" : currentOver;
                string prevPh = "Default"; 
                if (note.Prev != null) {
                    string prevOver = note.Prev.PhonemizerOverride ?? "";
                    bool isPrevDefault = string.IsNullOrEmpty(prevOver) || prevOver.Equals("Default", StringComparison.OrdinalIgnoreCase);
                    prevPh = isPrevDefault ? "Default" : prevOver;
                }
                bool isContinuation = note.lyric.StartsWith("+");
                bool isTransition = !isContinuation && ((note.Prev == null && !isCurrentDefault) || (note.Prev != null && currentPh != prevPh));
                
                if (isTransition) {
                    var badgeBrush = brush;

                    if (isCurrentDefault) {
                        // Due to the limitation, we'll display a dot to inndicate
                        // the transition to default phonemizer instead of showing language tag
                        double boxWidth = 16; 
                        double boxHeight = 16;
                        double dotRadius = 3;
                        Avalonia.Rect boxRect = new Avalonia.Rect(
                            leftTop.X + 2, 
                            leftTop.Y - boxHeight - 4, 
                            boxWidth, 
                            boxHeight
                        );
                        Avalonia.Point center = new Avalonia.Point(
                            boxRect.X + boxWidth / 2, 
                            boxRect.Y + boxHeight / 2
                        );
                        context.DrawRectangle(badgeBrush, null, boxRect, 3, 3);
                        context.DrawEllipse(ink, null, center, dotRadius, dotRadius);
                        
                    } else {
                        var factory = OpenUtau.Api.PhonemizerFactory.Get(currentPh) ?? OpenUtau.Api.PhonemizerFactory.GetAll().FirstOrDefault(f => f.name == currentPh || (currentPh.Length > 0 && f.name.EndsWith(currentPh)));
                        string displayLang = factory?.language ?? "";
                        if (string.IsNullOrEmpty(displayLang) && !string.IsNullOrEmpty(factory?.tag)) {
                            displayLang = factory.tag.Split(' ')[0]; 
                        }
                        if (string.IsNullOrEmpty(displayLang)) {
                            string rawName = currentPh.Split('.').Last().Replace("Phonemizer", "");
                            displayLang = System.Text.RegularExpressions.Regex.Replace(rawName, "([A-Z])", " $1").Trim();
                            if (displayLang.Length > 5) {
                                displayLang = displayLang.Substring(0, 5);
                            }
                        }
                        if (!string.IsNullOrEmpty(displayLang)) {
                            var langLayout = TextLayoutCache.Get(displayLang, ink, 10,
                                useUiFont: Preferences.Default.UseUiFontForNotes);
                            double paddingX = 3;
                            double paddingY = 1.5;
                            Avalonia.Rect badgeRect = new Avalonia.Rect(
                                leftTop.X + 2, 
                                leftTop.Y - langLayout.Height - (paddingY * 2) - 4, 
                                langLayout.Width + (paddingX * 2), 
                                langLayout.Height + (paddingY * 2)
                            );
                            context.DrawRectangle(badgeBrush, null, badgeRect, 3, 3);
                            Avalonia.Point textPos = new Avalonia.Point(badgeRect.X + paddingX, badgeRect.Y + paddingY);
                            using (var state = context.PushTransform(Avalonia.Matrix.CreateTranslation(textPos.X, textPos.Y))) {
                                langLayout?.Draw(context, new Avalonia.Point());
                            }
                        }
                    }
                }
            }
            string displayLyric = note.lyric;
            int txtsize = 12;
            var textLayout = TextLayoutCache.Get(displayLyric, ink, txtsize,
                useUiFont: Preferences.Default.UseUiFontForNotes);
            if (txtsize > size.Height) {
                return;
            }
            if (textLayout.Height + 5 < size.Height) {
                txtsize = (int)(12 * (size.Height / textLayout.Height));
                textLayout = TextLayoutCache.Get(displayLyric, ink, txtsize,
                    useUiFont: Preferences.Default.UseUiFontForNotes);
            }
            if (textLayout.Width + 5 > size.Width) {
                displayLyric = displayLyric[0] + "..";
                textLayout = TextLayoutCache.Get(displayLyric, ink, txtsize,
                    useUiFont: Preferences.Default.UseUiFontForNotes);
                if (textLayout.Width + 5 > size.Width) {
                    return;
                }
            }
            Point textPosition = leftTop.WithX(leftTop.X + 5)
                .WithY(Math.Round(leftTop.Y + (size.Height - textLayout.Height) / 2));
            using (var state = context.PushTransform(Matrix.CreateTranslation(textPosition.X, textPosition.Y))) {
                textLayout.Draw(context, new Point());
            }
        }

        private void RenderReferences(NotesViewModel viewModel, DrawingContext context) {
            if (otherPartsInView.Count == 0 || TickWidth <= 0) return;
            double right = TickOffset + Bounds.Width / TickWidth;
            foreach (var part in otherPartsInView) {
                var guide = viewModel.Reference.For(part);
                if (guide == null) continue;
                var window = guide.Window(TickOffset, right);
                if (window.IsEmpty) continue;
                if (!referenceInk.TryGetValue(part, out var ink)) {
                    var palette = ThemeManager.GetTrackColor(guide.Track.TrackColor);
                    var color = (ThemeManager.IsDarkMode ? palette.AccentColorLight : palette.AccentColorDark).Color;
                    // studio-workbench/visual/finish.css .fine .n.ghost
                    ink = (new ImmutableSolidColorBrush(color, .74 * .06),
                        new ImmutablePen(new ImmutableSolidColorBrush(color, .74), 1));
                    referenceInk.Add(part, ink);
                }
                foreach (var note in window) {
                    if (note.End <= TickOffset) continue;
                    var point = viewModel.TickToneToPoint(note.Start, note.Tone);
                    if (point.Y + TrackHeight < 0 || point.Y >= Bounds.Height) continue;
                    var rect = NotesGeometry.ReferenceRect(point, viewModel.TickToneToSize(note.End - note.Start, 1));
                    context.DrawRectangle(ink.Body, ink.Edge, rect, NotesGeometry.NoteBodyCornerRadius, NotesGeometry.NoteBodyCornerRadius);
                }
            }
        }

        private void RenderPitchBend(UNote note, NotesViewModel viewModel, DrawingContext context) {
            var pitchExp = note.pitch;
            var pts = pitchExp.data;
            if (pts.Count < 2 || viewModel.Part == null) return;

            var project = viewModel.Project;
            double p0Tick = project.timeAxis.MsPosToTickPos(note.PositionMs + pts[0].X) - viewModel.Part.position;
            double p0Tone = note.AdjustedTone + pts[0].Y / 10.0;
            Point p0 = viewModel.TickToneToPoint(p0Tick, p0Tone - 0.5);
            Point p_1 = p0;
            points.Clear();
            points.Add(p0);

            var brush = note.pitch.snapFirst ? ThemeManager.AccentBrush3 : null;
            var pen = ThemeManager.AccentPen3;
            using (var state = context.PushTransform(Matrix.CreateTranslation(p0.X, p0.Y))) {
                context.DrawGeometry(brush, pen, pointGeometry);
            }

            for (int i = 1; i < pts.Count; i++) {
                double p1Tick = project.timeAxis.MsPosToTickPos(note.PositionMs + pts[i].X) - viewModel.Part.position;
                double p1Tone = note.AdjustedTone + pts[i].Y / 10.0;
                Point p1 = viewModel.TickToneToPoint(p1Tick, p1Tone - 0.5);
                CubicSplineSegment? curve = null;

                if (pts.Count > 2 && pts[i - 1].shape == PitchPointShape.sp) {
                    var p2 = p1;
                    if (i == 1) {
                        if (note.pitch.data[0].X > 0) {
                            p_1 = viewModel.TickToneToPoint(note.position, p0Tone - 0.5);
                        }
                    }
                    if (i < pts.Count - 1) {
                        double p2Tick = project.timeAxis.MsPosToTickPos(note.PositionMs + pts[i + 1].X) - viewModel.Part.position;
                        double p2Tone = note.AdjustedTone + pts[i + 1].Y / 10.0;
                        p2 = viewModel.TickToneToPoint(p2Tick, p2Tone - 0.5);
                    } else if (pts[i].X < note.DurationMs) {
                        p2 = viewModel.TickToneToPoint(note.End, note.AdjustedTone - 0.5);
                    }
                    curve = new CubicSplineSegment(
                                p_1.X, p_1.Y,
                                p0.X, p0.Y,
                                p1.X, p1.Y,
                                p2.X, p2.Y);
                }
                // Draw arc
                double x0 = p0.X;
                double y0 = p0.Y;
                double x1 = p0.X;
                double y1 = p0.Y;
                if (p1.X - p0.X < 5) {
                    points.Add(p1);
                } else {
                    points.Add(new Point(x0, y0));
                    while (x0 < p1.X) {
                        x1 = Math.Min(x1 + 4, p1.X);
                        y1 = curve?.GetY(x1) ?? MusicMath.InterpolateShape(p0.X, p1.X, p0.Y, p1.Y, x1, pts[i - 1].shape);
                        points.Add(new Point(x1, y1));
                        x0 = x1;
                        y0 = y1;
                    }
                }
                p_1 = p0;
                p0 = p1;
                using (var state = context.PushTransform(Matrix.CreateTranslation(p0.X, p0.Y))) {
                    context.DrawGeometry(null, pen, pointGeometry);
                }
            }
            polylineGeometry.Points = points;
            context.DrawGeometry(null, pen, polylineGeometry);
        }

        private void RenderVibrato(UNote note, NotesViewModel viewModel, DrawingContext context) {
            var vibrato = note.vibrato;
            if (vibrato == null || vibrato.length == 0) {
                return;
            }

            var pen = ThemeManager.AccentPen3;
            float nPeriod = (float)viewModel.Project.timeAxis.TicksBetweenMsPos(note.PositionMs, note.PositionMs + vibrato.period) / note.duration;
            float nPos = vibrato.NormalizedStart;
            var point = vibrato.Evaluate(nPos, nPeriod, note);
            vibratoPoints.Clear();
            vibratoPoints.Add(viewModel.TickToneToPoint(point.X, point.Y - 0.5));
            while (nPos < 1) {
                nPos = Math.Min(1, nPos + nPeriod / 16);
                point = vibrato.Evaluate(nPos, nPeriod, note);
                vibratoPoints.Add(viewModel.TickToneToPoint(point.X, point.Y - 0.5));
            }
            // 独立几何体：与弯音线/最终音高线分开，否则同帧内会互相顶替（保留模式引用语义）
            vibratoGeometry.Points = vibratoPoints;
            context.DrawGeometry(null, pen, vibratoGeometry);
        }

        private readonly Geometry vibratoIcon = Geometry.Parse("M-6.5 1 L-6 1.5 L-4.5 0 L-2 2.5 L0.5 0 L3 2.5 L6.5 -1 L6 -1.5 L4.5 0 L2 -2.5 L-0.5 0 L-3 -2.5 Z");
        private void RenderVibratoToggle(UNote note, NotesViewModel viewModel, DrawingContext context) {
            var vibrato = note.vibrato;
            var togglePos = vibrato.GetToggle(note);
            Point icon = viewModel.TickToneToPoint(togglePos.X, togglePos.Y);
            var pen = ThemeManager.BarNumberPen;
            using (var state = context.PushTransform(Matrix.CreateTranslation(icon.X - 10, icon.Y))) {
                context.DrawGeometry(vibrato.length == 0 ? null : pen.Brush, pen, vibratoIcon);
            }
        }

        private void RenderVibratoControl(UNote note, NotesViewModel viewModel, DrawingContext context) {
            var vibrato = note.vibrato;
            if (vibrato.length == 0) {
                return;
            }
            var pen = ThemeManager.BarNumberPen!;
            Point start = viewModel.TickToneToPoint(vibrato.GetEnvelopeStart(note));
            Point fadeIn = viewModel.TickToneToPoint(vibrato.GetEnvelopeFadeIn(note));
            Point fadeOut = viewModel.TickToneToPoint(vibrato.GetEnvelopeFadeOut(note));
            Point end = viewModel.TickToneToPoint(vibrato.GetEnvelopeEnd(note));
            context.DrawLine(pen, start, fadeIn);
            context.DrawLine(pen, fadeIn, fadeOut);
            context.DrawLine(pen, fadeOut, end);
            using (var state = context.PushTransform(Matrix.CreateTranslation(start))) {
                context.DrawGeometry(pen.Brush, pen, pointGeometry);
            }
            using (var state = context.PushTransform(Matrix.CreateTranslation(fadeIn))) {
                context.DrawGeometry(pen.Brush, pen, pointGeometry);
            }
            using (var state = context.PushTransform(Matrix.CreateTranslation(fadeOut))) {
                context.DrawGeometry(pen.Brush, pen, pointGeometry);
            }
            vibrato.GetPeriodStartEnd(DocManager.Inst.Project, note, out var periodStartPos, out var periodEndPos);
            Point periodStart = viewModel.TickToneToPoint(periodStartPos);
            Point periodEnd = viewModel.TickToneToPoint(periodEndPos);
            float height = (float)TrackHeight / 3;
            periodStart = periodStart.WithY(periodStart.Y - height / 2 - 0.5f);
            double width = periodEnd.X - periodStart.X;
            periodEnd = periodEnd.WithX(periodEnd.X - 2).WithY(periodEnd.Y - height / 2 - 0.5f);
            context.DrawRectangle(null, pen, new Rect(periodStart, new Size(width, height)), 1, 1);
            context.DrawLine(pen, periodEnd, periodEnd + new Vector(0, height));
        }

        private void RenderFinalPitch(double leftTick, double rightTick, NotesViewModel viewModel, DrawingContext context) {
            var pen = ThemeManager.FinalPitchPen!;
            lock (Part!) {
                foreach (var phrase in Part!.renderPhrases) {
                    if (phrase.position - Part.position > rightTick || phrase.end - Part.position < leftTick) {
                        continue;
                    }
                    int pitchStart = phrase.position - phrase.leading - Part.position;
                    int startIdx = (int)Math.Max(0, (leftTick - pitchStart) / 5);
                    int endIdx = (int)Math.Min(phrase.pitches.Length, (rightTick - pitchStart) / 5 + 1);
                    finalPitchPoints.Clear();
                    for (int i = startIdx; i < endIdx; ++i) {
                        int t = pitchStart + i * 5;
                        float p = phrase.pitches[i];
                        finalPitchPoints.Add(viewModel.TickToneToPoint(t, p / 100 - 0.5));
                    }
                    // 独立几何体（同帧内与弯音线/颤音线分开，见字段处注释）
                    finalPitchGeometry.Points = finalPitchPoints;
                    context.DrawGeometry(null, pen, finalPitchGeometry);
                }
            }
        }
    }
}
