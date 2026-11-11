using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ZenlessWallpaper.Controls;

/// <summary>
/// Slowly drifting diagonal text backdrop: repeating pairs of a large and a small line,
/// tilted around the element centre and animated through a single <see cref="Phase"/> property.
/// </summary>
public sealed class AnimatedTextBackground : FrameworkElement
{
    private const int MaxRepeatCount = 512;

    private FormattedText? _bigFormatted;
    private FormattedText? _smallFormatted;
    private Rect _bigInk;
    private Rect _smallInk;

    private string? _cachedBigText;
    private string? _cachedSmallText;
    private double _cachedBigFontSize;
    private double _cachedSmallFontSize;
    private Brush? _cachedBigBrush;
    private Brush? _cachedSmallBrush;
    private double _cachedPixelsPerDip;

    public AnimatedTextBackground()
    {
        IsHitTestVisible = false;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
    }

    public static readonly DependencyProperty BigTextProperty = DependencyProperty.Register(
        nameof(BigText),
        typeof(string),
        typeof(AnimatedTextBackground),
        new FrameworkPropertyMetadata("ZENLESS WALLPAPER", FrameworkPropertyMetadataOptions.AffectsRender, OnTextPropertyChanged));

    public string BigText
    {
        get => (string)GetValue(BigTextProperty);
        set => SetValue(BigTextProperty, value);
    }

    public static readonly DependencyProperty SmallTextProperty = DependencyProperty.Register(
        nameof(SmallText),
        typeof(string),
        typeof(AnimatedTextBackground),
        new FrameworkPropertyMetadata("Zenless Zone Zero Wallpaper Settings /// Animated Backgrounds", FrameworkPropertyMetadataOptions.AffectsRender, OnTextPropertyChanged));

    public string SmallText
    {
        get => (string)GetValue(SmallTextProperty);
        set => SetValue(SmallTextProperty, value);
    }

    public static readonly DependencyProperty BigFontSizeProperty = DependencyProperty.Register(
        nameof(BigFontSize),
        typeof(double),
        typeof(AnimatedTextBackground),
        new FrameworkPropertyMetadata(470.0, FrameworkPropertyMetadataOptions.AffectsRender, OnTextPropertyChanged));

    public double BigFontSize
    {
        get => (double)GetValue(BigFontSizeProperty);
        set => SetValue(BigFontSizeProperty, value);
    }

    public static readonly DependencyProperty SmallFontSizeProperty = DependencyProperty.Register(
        nameof(SmallFontSize),
        typeof(double),
        typeof(AnimatedTextBackground),
        new FrameworkPropertyMetadata(150.0, FrameworkPropertyMetadataOptions.AffectsRender, OnTextPropertyChanged));

    public double SmallFontSize
    {
        get => (double)GetValue(SmallFontSizeProperty);
        set => SetValue(SmallFontSizeProperty, value);
    }

    public static readonly DependencyProperty LineGapProperty = DependencyProperty.Register(
        nameof(LineGap),
        typeof(double),
        typeof(AnimatedTextBackground),
        new FrameworkPropertyMetadata(40.0, FrameworkPropertyMetadataOptions.AffectsRender, OnTextPropertyChanged));

    /// <summary>Fixed vertical gap in pixels between one big+small pair and the next.</summary>
    public double LineGap
    {
        get => (double)GetValue(LineGapProperty);
        set => SetValue(LineGapProperty, value);
    }

    public static readonly DependencyProperty RowGapProperty = DependencyProperty.Register(
        nameof(RowGap),
        typeof(double),
        typeof(AnimatedTextBackground),
        new FrameworkPropertyMetadata(150.0, FrameworkPropertyMetadataOptions.AffectsRender, OnTextPropertyChanged));

    /// <summary>Fixed vertical spacing in pixels between one big+small block and the next.</summary>
    public double RowGap
    {
        get => (double)GetValue(RowGapProperty);
        set => SetValue(RowGapProperty, value);
    }

    public static readonly DependencyProperty ColumnGapProperty = DependencyProperty.Register(
        nameof(ColumnGap),
        typeof(double),
        typeof(AnimatedTextBackground),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender, OnTextPropertyChanged));

    /// <summary>Fixed extra horizontal spacing in pixels between repeating text blocks.</summary>
    public double ColumnGap
    {
        get => (double)GetValue(ColumnGapProperty);
        set => SetValue(ColumnGapProperty, value);
    }

    public static readonly DependencyProperty RowStaggerProperty = DependencyProperty.Register(
        nameof(RowStagger),
        typeof(double),
        typeof(AnimatedTextBackground),
        new FrameworkPropertyMetadata(0.15, FrameworkPropertyMetadataOptions.AffectsRender, OnTextPropertyChanged));

    /// <summary>
    /// Fraction of the horizontal pitch by which odd rows are shifted, so the grid reads like a brick wall.
    /// Values outside -0.5..0.5 are clamped; NaN falls back to a plain aligned grid.
    /// </summary>
    public double RowStagger
    {
        get => (double)GetValue(RowStaggerProperty);
        set => SetValue(RowStaggerProperty, value);
    }

    public static readonly DependencyProperty BigBrushProperty = DependencyProperty.Register(
        nameof(BigBrush),
        typeof(Brush),
        typeof(AnimatedTextBackground),
        new FrameworkPropertyMetadata(Brushes.DimGray, FrameworkPropertyMetadataOptions.AffectsRender, OnTextPropertyChanged));

    public Brush BigBrush
    {
        get => (Brush)GetValue(BigBrushProperty);
        set => SetValue(BigBrushProperty, value);
    }

    public static readonly DependencyProperty SmallBrushProperty = DependencyProperty.Register(
        nameof(SmallBrush),
        typeof(Brush),
        typeof(AnimatedTextBackground),
        new FrameworkPropertyMetadata(Brushes.DimGray, FrameworkPropertyMetadataOptions.AffectsRender, OnTextPropertyChanged));

    public Brush SmallBrush
    {
        get => (Brush)GetValue(SmallBrushProperty);
        set => SetValue(SmallBrushProperty, value);
    }

    public static readonly DependencyProperty AngleProperty = DependencyProperty.Register(
        nameof(Angle),
        typeof(double),
        typeof(AnimatedTextBackground),
        new FrameworkPropertyMetadata(-15.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Rotation of the text grid around the element centre. Negative rises to the right.</summary>
    public double Angle
    {
        get => (double)GetValue(AngleProperty);
        set => SetValue(AngleProperty, value);
    }

    public static readonly DependencyProperty PeriodSecondsProperty = DependencyProperty.Register(
        nameof(PeriodSeconds),
        typeof(double),
        typeof(AnimatedTextBackground),
        new FrameworkPropertyMetadata(90.0));

    /// <summary>Seconds for one full drift cycle.</summary>
    public double PeriodSeconds
    {
        get => (double)GetValue(PeriodSecondsProperty);
        set => SetValue(PeriodSecondsProperty, value);
    }

    public static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(
        nameof(Phase),
        typeof(double),
        typeof(AnimatedTextBackground),
        new FrameworkPropertyMetadata(10.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Animated 0..1 progress of the drift cycle.</summary>
    public double Phase
    {
        get => (double)GetValue(PhaseProperty);
        set => SetValue(PhaseProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (double.IsNaN(width) || double.IsNaN(height) || width <= 0 || height <= 0
            || BigFontSize <= 0 || SmallFontSize <= 0)
        {
            return;
        }

        var big = GetBigText();
        var small = GetSmallText();

        var bigInk = _bigInk;
        var smallInk = _smallInk;

        var verticalPitch = bigInk.Height + LineGap + smallInk.Height + RowGap;
        var horizontalPitch = Math.Max(big.Width, small.Width) + (BigFontSize * 1.2) + ColumnGap;

        if (double.IsNaN(verticalPitch) || double.IsNaN(horizontalPitch)
            || verticalPitch <= 0 || horizontalPitch <= 0)
        {
            return;
        }

        var phase = Phase;
        if (double.IsNaN(phase) || double.IsInfinity(phase))
        {
            phase = 0;
        }

        phase -= Math.Floor(phase);

        var scrollX = -Modulo(phase * horizontalPitch, horizontalPitch);

        // Brick-wall stagger: fraction of the horizontal pitch used to offset odd rows.
        var staggerFraction = RowStagger;
        if (double.IsNaN(staggerFraction) || double.IsInfinity(staggerFraction))
        {
            staggerFraction = 0;
        }
        else
        {
            staggerFraction = Math.Clamp(staggerFraction, -0.5, 0.5);
        }

        var centerX = width / 2;
        var centerY = height / 2;
        var cover = 0.5 * (width + height);

        var rowCount = Math.Min((int)Math.Ceiling(cover / verticalPitch) + 1, MaxRepeatCount);
        var colCount = Math.Min((int)Math.Ceiling(cover / horizontalPitch) + 1, MaxRepeatCount);

        dc.PushTransform(new RotateTransform(Angle, centerX, centerY));

        for (var row = -rowCount; row <= rowCount; row++)
        {
            var y = centerY + (row * verticalPitch); // vertical drift removed: must close seamlessly per cycle

            // `row & 1` instead of `row % 2` so negative rows alternate correctly too.
            var stagger = (row & 1) == 0 ? 0.0 : horizontalPitch * staggerFraction;

            for (var col = -colCount; col <= colCount; col++)
            {
                var x = centerX + (col * horizontalPitch) + scrollX + stagger;

                dc.DrawText(big, new Point(x - bigInk.Left, y - bigInk.Top));
                dc.DrawText(small, new Point(x - smallInk.Left, y + bigInk.Height + LineGap - smallInk.Top));
            }
        }

        dc.Pop();
    }

    private FormattedText GetBigText()
    {
        var text = BigText ?? string.Empty;
        var brush = BigBrush ?? Brushes.DimGray;
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        if (_bigFormatted == null
            || !string.Equals(_cachedBigText, text, StringComparison.Ordinal)
            || _cachedBigFontSize != BigFontSize
            || !ReferenceEquals(_cachedBigBrush, brush)
            || _cachedPixelsPerDip != pixelsPerDip)
        {
            _bigFormatted = CreateFormattedText(text, BigFontSize, brush, pixelsPerDip);
            _bigInk = GetInkBounds(_bigFormatted);
            _cachedBigText = text;
            _cachedBigFontSize = BigFontSize;
            _cachedBigBrush = brush;
            _cachedPixelsPerDip = pixelsPerDip;
        }

        return _bigFormatted;
    }

    private FormattedText GetSmallText()
    {
        var text = SmallText ?? string.Empty;
        var brush = SmallBrush ?? Brushes.DimGray;
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        if (_smallFormatted == null
            || !string.Equals(_cachedSmallText, text, StringComparison.Ordinal)
            || _cachedSmallFontSize != SmallFontSize
            || !ReferenceEquals(_cachedSmallBrush, brush)
            || _cachedPixelsPerDip != pixelsPerDip)
        {
            _smallFormatted = CreateFormattedText(text, SmallFontSize, brush, pixelsPerDip);
            _smallInk = GetInkBounds(_smallFormatted);
            _cachedSmallText = text;
            _cachedSmallFontSize = SmallFontSize;
            _cachedSmallBrush = brush;
            _cachedPixelsPerDip = pixelsPerDip;
        }

        return _smallFormatted;
    }

    private FormattedText CreateFormattedText(string text, double fontSize, Brush brush, double pixelsPerDip)
    {
        var typeface = new Typeface(
            TextElement.GetFontFamily(this),
            FontStyles.Normal,
            TextElement.GetFontWeight(this),
            FontStretches.Normal);

        return new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection,
            typeface,
            fontSize,
            brush,
            pixelsPerDip);
    }

    private static Rect GetInkBounds(FormattedText formatted)
    {
        var bounds = formatted.BuildGeometry(new Point(0, 0))?.Bounds ?? Rect.Empty;

        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return new Rect(0, 0, formatted.Width, formatted.Height);
        }

        return bounds;
    }

    private static double Modulo(double value, double modulus)
    {
        var result = value % modulus;
        return result < 0 ? result + modulus : result;
    }

    private static void OnTextPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((AnimatedTextBackground)d).InvalidateTextCache();
    }

    private void InvalidateTextCache()
    {
        _bigFormatted = null;
        _smallFormatted = null;
        _bigInk = Rect.Empty;
        _smallInk = Rect.Empty;
        _cachedBigText = null;
        _cachedSmallText = null;
        _cachedBigBrush = null;
        _cachedSmallBrush = null;
        _cachedPixelsPerDip = 0;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (e.Property == TextElement.FontFamilyProperty || e.Property == TextElement.FontWeightProperty)
        {
            InvalidateTextCache();
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateTextCache();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        InvalidateTextCache();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var seconds = PeriodSeconds > 0 ? PeriodSeconds : 90.0;

        BeginAnimation(
            PhaseProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromSeconds(seconds))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            });
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        BeginAnimation(PhaseProperty, null);
    }
}
