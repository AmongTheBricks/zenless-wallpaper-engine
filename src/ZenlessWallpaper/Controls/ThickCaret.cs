using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace ZenlessWallpaper.Controls;

/// <summary>
/// Gives a <see cref="TextBox"/> a thicker caret. WPF exposes no caret-width API,
/// so the native caret is made transparent and a blinking rectangle is drawn
/// through an <see cref="Adorner"/> instead.
/// </summary>
public static class ThickCaret
{
    private const double BlinkIntervalMilliseconds = 530.0;

    private static readonly ConditionalWeakTable<TextBox, CaretState> States = new();

    /// <summary>
    /// Caret width in device-independent pixels. A value of 0 (the default)
    /// leaves the native caret untouched.
    /// </summary>
    public static readonly DependencyProperty WidthProperty =
        DependencyProperty.RegisterAttached(
            "Width",
            typeof(double),
            typeof(ThickCaret),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.None, OnWidthChanged));

    public static double GetWidth(TextBox box)
    {
        ArgumentNullException.ThrowIfNull(box);
        return (double)box.GetValue(WidthProperty);
    }

    public static void SetWidth(TextBox box, double value)
    {
        ArgumentNullException.ThrowIfNull(box);
        box.SetValue(WidthProperty, value);
    }

    private static void OnWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox box)
        {
            return;
        }

        var width = e.NewValue is double value ? value : 0.0;
        if (width > 0.0)
        {
            EnsureAttached(box);
        }
        else
        {
            Detach(box);
        }
    }

    /// <summary>
    /// Attaches once the box is loaded. The attached property is applied while the
    /// XAML is still being inflated, before the box has an <see cref="AdornerLayer"/>,
    /// so attaching immediately would silently fail and never be retried.
    /// </summary>
    private static void EnsureAttached(TextBox box)
    {
        if (States.TryGetValue(box, out var existing))
        {
            // Already attached: just repaint at the new width.
            existing.Adorner.InvalidateVisual();
            return;
        }

        if (!box.IsLoaded)
        {
            box.Loaded -= OnTextBoxLoaded;
            box.Loaded += OnTextBoxLoaded;
            return;
        }

        Attach(box);
    }

    private static void Attach(TextBox box)
    {
        if (States.TryGetValue(box, out var existing))
        {
            // Already attached: just repaint at the new width.
            existing.Adorner.InvalidateVisual();
            return;
        }

        var layer = AdornerLayer.GetAdornerLayer(box);
        if (layer is null)
        {
            return;
        }

        box.Loaded -= OnTextBoxLoaded;

        var originalCaretBrush = box.CaretBrush;
        box.CaretBrush = Brushes.Transparent;

        var adorner = new CaretAdorner(box, originalCaretBrush);
        layer.Add(adorner);
        box.Unloaded += OnTextBoxUnloaded;
        States.Add(box, new CaretState(layer, adorner, originalCaretBrush));
    }

    private static void Detach(TextBox box)
    {
        // A pending load-retry must not survive a detach.
        box.Loaded -= OnTextBoxLoaded;

        if (!States.TryGetValue(box, out var state))
        {
            return;
        }

        States.Remove(box);
        box.Unloaded -= OnTextBoxUnloaded;

        state.Adorner.Detach();
        state.Layer.Remove(state.Adorner);
        box.CaretBrush = state.OriginalCaretBrush;
    }

    private static void OnTextBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
        {
            box.Loaded -= OnTextBoxLoaded;
            if (GetWidth(box) > 0.0)
            {
                EnsureAttached(box);
            }
        }
    }

    private static void OnTextBoxUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
        {
            box.Loaded -= OnTextBoxLoaded;
            Detach(box);
            if (GetWidth(box) > 0.0)
            {
                // Re-arm Loaded so a reused TextBox reattaches if inserted again later.
                box.Loaded += OnTextBoxLoaded;
            }
        }
    }

    /// <summary>
    /// Bookkeeping for one attached <see cref="TextBox"/>: the adorner layer it
    /// was added to, the adorner itself, and the caret brush to restore.
    /// </summary>
    private sealed class CaretState
    {
        public CaretState(AdornerLayer layer, CaretAdorner adorner, Brush? originalCaretBrush)
        {
            Layer = layer;
            Adorner = adorner;
            OriginalCaretBrush = originalCaretBrush;
        }

        public AdornerLayer Layer { get; }

        public CaretAdorner Adorner { get; }

        public Brush? OriginalCaretBrush { get; }
    }

    private sealed class CaretAdorner : Adorner
    {
        private readonly TextBox _box;
        private readonly Brush _caretBrush;
        private readonly DispatcherTimer _timer;
        private readonly ScrollChangedEventHandler _scrollHandler;

        private bool _visible = true;
        private bool _detached;
        private bool _layoutRepaintHooked;

        /// <summary>
        /// Text the caret was last drawn against. Typing/erasing changes it, while
        /// arrows and mouse clicks leave it alone; the two need different repaint
        /// timing because only an edit invalidates the text container's layout.
        /// </summary>
        private string _lastText;

        /// <summary>
        /// Last caret rect that came from a real character hit-test. Edit-driven
        /// repaints can run before the text container re-arranges (arrange is where
        /// WPF renders the adorner), and <c>GetRectFromCharacterIndex</c> then
        /// returns <see cref="Rect.Empty"/>. Reusing this keeps the caret where it
        /// was instead of snapping to the padding edge for a frame or two.
        /// </summary>
        private Rect _lastValidCaretRect = Rect.Empty;

        public CaretAdorner(TextBox box, Brush? originalCaretBrush)
            : base(box)
        {
            _box = box;
            _lastText = box.Text ?? string.Empty;
            _caretBrush = originalCaretBrush is SolidColorBrush solid && solid.Color.A > 0
                ? solid
                : Brushes.White;

            IsHitTestVisible = false;

            _timer = new DispatcherTimer(DispatcherPriority.Background, box.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(BlinkIntervalMilliseconds),
            };
            _timer.Tick += OnTimerTick;

            _scrollHandler = OnBoxScrollChanged;

            box.SelectionChanged += OnBoxSelectionChanged;
            box.TextChanged += OnBoxTextChanged;
            box.SizeChanged += OnBoxSizeChanged;
            box.IsKeyboardFocusWithinChanged += OnKeyboardFocusChanged;

            // Typing past the visible width scrolls PART_ContentHost, which moves the
            // character rects without raising TextChanged; follow it so the caret keeps up.
            box.AddHandler(ScrollViewer.ScrollChangedEvent, _scrollHandler);
        }

        public void Detach()
        {
            if (_detached)
            {
                return;
            }

            _detached = true;
            _timer.Stop();
            _timer.Tick -= OnTimerTick;

            _box.LayoutUpdated -= OnBoxLayoutUpdated;
            _layoutRepaintHooked = false;

            _box.SelectionChanged -= OnBoxSelectionChanged;
            _box.TextChanged -= OnBoxTextChanged;
            _box.SizeChanged -= OnBoxSizeChanged;
            _box.IsKeyboardFocusWithinChanged -= OnKeyboardFocusChanged;
            _box.RemoveHandler(ScrollViewer.ScrollChangedEvent, _scrollHandler);
        }

        protected override Size MeasureOverride(Size constraint) => new(0.0, 0.0);

        protected override void OnVisualParentChanged(DependencyObject oldParent)
        {
            base.OnVisualParentChanged(oldParent);

            // Removed from the layer without going through Detach (for example the
            // window tore its visual tree down): release the timer/subscriptions.
            if (VisualParent is null)
            {
                Detach();
            }
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            var box = _box;
            if (!box.IsKeyboardFocusWithin)
            {
                // Never reuse a cached rect across focus sessions.
                _lastValidCaretRect = Rect.Empty;
                return;
            }

            if (box.SelectionLength != 0 || !_visible)
            {
                return;
            }

            var width = GetWidth(box);
            if (width <= 0.0)
            {
                return;
            }

            var text = box.Text ?? string.Empty;
            var index = Math.Clamp(box.CaretIndex, 0, text.Length);
            var rect = index > 0
                ? GetCharacterRect(box, index - 1, true)
                : GetCharacterRect(box, 0, false);

            // IsArrangeValid cannot be trusted here: TextBoxView still returns an
            // empty rect mid-edit even while arrange reports valid.
            if (!rect.IsEmpty)
            {
                var x = (index > 0 ? rect.Right : rect.Left) - (width / 2.0);
                var caretRect = new Rect(x, rect.Top, width, rect.Height);
                _lastValidCaretRect = caretRect;
                DrawCaret(drawingContext, caretRect);
                return;
            }

            if (text.Length == 0)
            {
                // Genuinely empty (or not laid out yet): the content origin, which
                // already includes padding and centering, is correct.
                _lastValidCaretRect = Rect.Empty;
                var pad = box.Padding;
                var lineHeight = box.FontSize * 1.35;
                var y0 = (box.ActualHeight - lineHeight) / 2.0;
                DrawCaret(
                    drawingContext,
                    new Rect(pad.Left, y0, Math.Max(1.0, box.FontSize * 0.5), lineHeight));
                return;
            }

            // The text container has not caught up with the edit yet. Drawing the
            // padding-left fallback here is what made the caret jump to the left
            // edge and snap back on every keystroke, so keep the last good rect and
            // repaint as soon as layout settles.
            ArmLayoutRepaint();
            if (!_lastValidCaretRect.IsEmpty)
            {
                DrawCaret(drawingContext, _lastValidCaretRect);
            }
        }

        private void DrawCaret(DrawingContext drawingContext, Rect caretRect)
        {
            drawingContext.PushClip(new RectangleGeometry(new Rect(_box.RenderSize)));
            drawingContext.DrawRectangle(_caretBrush, null, caretRect);
            drawingContext.Pop();
        }

        private static Rect GetCharacterRect(TextBox box, int index, bool trailingEdge)
        {
            try
            {
                return box.GetRectFromCharacterIndex(index, trailingEdge);
            }
            catch (ArgumentOutOfRangeException)
            {
                return Rect.Empty;
            }
            catch (InvalidOperationException)
            {
                return Rect.Empty;
            }
        }

        private void OnTimerTick(object? sender, EventArgs e)
        {
            _visible = !_visible;
            InvalidateVisual();
        }

        private void OnBoxTextChanged(object sender, TextChangedEventArgs e)
        {
            _lastText = _box.Text ?? string.Empty;
            RestartBlink(deferToLayout: true);
        }

        private void OnBoxSelectionChanged(object sender, RoutedEventArgs e)
        {
            // WPF raises SelectionChanged both before and after TextChanged for the
            // same edit, so compare the text itself instead of trusting event order.
            var text = _box.Text ?? string.Empty;
            if (!string.Equals(text, _lastText, StringComparison.Ordinal))
            {
                _lastText = text;
                RestartBlink(deferToLayout: true);
                return;
            }

            RestartBlink();
        }

        private void OnBoxSizeChanged(object sender, SizeChangedEventArgs e)
        {
            _lastText = _box.Text ?? string.Empty;
            RestartBlink(deferToLayout: true);
        }

        private void OnBoxScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.HorizontalChange != 0.0 || e.VerticalChange != 0.0)
            {
                RestartBlink();
            }
        }

        private void OnKeyboardFocusChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!_box.IsKeyboardFocusWithin)
            {
                _timer.Stop();
                _visible = false;
                InvalidateVisual();
                return;
            }

            RestartBlink();
        }

        /// <summary>
        /// Restarts the blink. A text edit does not repaint immediately: WPF renders
        /// the adorner during <see cref="UIElement.Arrange"/>, which runs before the
        /// text container has arranged the new text, so a synchronous repaint would
        /// read an empty caret rect and fall back to the padding edge. Waiting for
        /// <see cref="UIElement.LayoutUpdated"/> paints the exact post-edit rect.
        /// </summary>
        private void RestartBlink(bool deferToLayout = false)
        {
            _visible = true;
            _timer.Stop();
            if (_box.IsKeyboardFocusWithin)
            {
                _timer.Start();
            }

            if (deferToLayout)
            {
                ArmLayoutRepaint();
                return;
            }

            InvalidateVisual();
        }

        private void ArmLayoutRepaint()
        {
            if (_layoutRepaintHooked || _detached)
            {
                return;
            }

            _layoutRepaintHooked = true;
            _box.LayoutUpdated += OnBoxLayoutUpdated;
        }

        private void OnBoxLayoutUpdated(object? sender, EventArgs e)
        {
            _box.LayoutUpdated -= OnBoxLayoutUpdated;
            _layoutRepaintHooked = false;

            if (!_detached)
            {
                InvalidateVisual();
            }
        }
    }
}
