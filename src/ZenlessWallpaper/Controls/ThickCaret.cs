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

        private bool _visible = true;
        private bool _detached;

        public CaretAdorner(TextBox box, Brush? originalCaretBrush)
            : base(box)
        {
            _box = box;
            _caretBrush = originalCaretBrush is SolidColorBrush solid && solid.Color.A > 0
                ? solid
                : Brushes.White;

            IsHitTestVisible = false;

            _timer = new DispatcherTimer(DispatcherPriority.Background, box.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(BlinkIntervalMilliseconds),
            };
            _timer.Tick += OnTimerTick;

            box.SelectionChanged += OnBoxChanged;
            box.TextChanged += OnBoxChanged;
            box.SizeChanged += OnBoxSizeChanged;
            box.IsKeyboardFocusWithinChanged += OnKeyboardFocusChanged;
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

            _box.SelectionChanged -= OnBoxChanged;
            _box.TextChanged -= OnBoxChanged;
            _box.SizeChanged -= OnBoxSizeChanged;
            _box.IsKeyboardFocusWithinChanged -= OnKeyboardFocusChanged;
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
            if (!box.IsKeyboardFocusWithin || box.SelectionLength != 0 || !_visible)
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
            var rect = Rect.Empty;
            if (index > 0)
            {
                rect = GetCharacterRect(box, index - 1, true);
            }
            else if (text.Length > 0)
            {
                rect = GetCharacterRect(box, 0, false);
            }

            if (rect.IsEmpty)
            {
                // Empty text or not laid out yet: place the caret at the content origin.
                var pad = box.Padding;
                var lineHeight = box.FontSize * 1.35;
                var y0 = (box.ActualHeight - lineHeight) / 2.0;
                rect = new Rect(pad.Left, y0, Math.Max(1.0, box.FontSize * 0.5), lineHeight);
            }

            if (rect.IsEmpty)
            {
                return;
            }

            var x = (index > 0 ? rect.Right : rect.Left) - (width / 2.0);

            drawingContext.PushClip(new RectangleGeometry(new Rect(box.RenderSize)));
            drawingContext.DrawRectangle(_caretBrush, null, new Rect(x, rect.Top, width, rect.Height));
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

        private void OnBoxChanged(object sender, RoutedEventArgs e) => RestartBlink();

        private void OnBoxSizeChanged(object sender, SizeChangedEventArgs e) => RestartBlink();

        private void OnKeyboardFocusChanged(object sender, DependencyPropertyChangedEventArgs e) => RestartBlink();

        private void RestartBlink()
        {
            _visible = true;
            _timer.Stop();
            _timer.Start();
            InvalidateVisual();
        }
    }
}
