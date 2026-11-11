using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ZenlessWallpaper.Controls;

namespace ZenlessWallpaper.Themes;

/// <summary>
/// A solid fill that smoothly crossfades between two accent colors and loops forever.
/// </summary>
public sealed class AnimatedColorTexture : Freezable, IRestartableAnimation
{
    public static readonly DependencyProperty ColorAProperty = DependencyProperty.Register(
        nameof(ColorA),
        typeof(Color),
        typeof(AnimatedColorTexture),
        new PropertyMetadata(Color.FromRgb(0x92, 0xBC, 0x00), OnColorAChanged));

    public static readonly DependencyProperty ColorBProperty = DependencyProperty.Register(
        nameof(ColorB),
        typeof(Color),
        typeof(AnimatedColorTexture),
        new PropertyMetadata(Color.FromRgb(0xF8, 0xDB, 0x00), OnColorBChanged));

    public static readonly DependencyProperty CycleSecondsProperty = DependencyProperty.Register(
        nameof(CycleSeconds),
        typeof(double),
        typeof(AnimatedColorTexture),
        new PropertyMetadata(1.0, OnCycleSecondsChanged),
        ValidatePositiveFiniteDouble);

    public static readonly DependencyProperty PhaseOffsetSecondsProperty = DependencyProperty.Register(
        nameof(PhaseOffsetSeconds),
        typeof(double),
        typeof(AnimatedColorTexture),
        new PropertyMetadata(0.0, OnPhaseOffsetSecondsChanged),
        ValidateNonNegativeFiniteDouble);

    private readonly SolidColorBrush _brush;
    private bool _isBuilt;

    public AnimatedColorTexture()
    {
        _brush = new SolidColorBrush(ToOpaque(ColorA));
        _isBuilt = true;
        RestartAnimation();
    }

    public SolidColorBrush Brush => _brush;

    public Color ColorA
    {
        get => (Color)GetValue(ColorAProperty);
        set => SetValue(ColorAProperty, value);
    }

    public Color ColorB
    {
        get => (Color)GetValue(ColorBProperty);
        set => SetValue(ColorBProperty, value);
    }

    public double CycleSeconds
    {
        get => (double)GetValue(CycleSecondsProperty);
        set => SetValue(CycleSecondsProperty, value);
    }

    public double PhaseOffsetSeconds
    {
        get => (double)GetValue(PhaseOffsetSecondsProperty);
        set => SetValue(PhaseOffsetSecondsProperty, value);
    }

    protected override Freezable CreateInstanceCore()
    {
        return new AnimatedColorTexture();
    }

    private static bool ValidatePositiveFiniteDouble(object value)
    {
        return value is double number
            && double.IsFinite(number)
            && number > 0.0;
    }

    private static bool ValidateNonNegativeFiniteDouble(object value)
    {
        return value is double number
            && double.IsFinite(number)
            && number >= 0.0;
    }

    private static void OnColorAChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var texture = (AnimatedColorTexture)d;
        if (!texture._isBuilt)
        {
            return;
        }

        texture._brush.Color = ToOpaque((Color)e.NewValue);
        texture.RestartAnimation();
    }

    private static void OnColorBChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var texture = (AnimatedColorTexture)d;
        if (!texture._isBuilt)
        {
            return;
        }

        texture.RestartAnimation();
    }

    private static void OnCycleSecondsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var texture = (AnimatedColorTexture)d;
        if (!texture._isBuilt)
        {
            return;
        }

        texture.RestartAnimation();
    }

    private static void OnPhaseOffsetSecondsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var texture = (AnimatedColorTexture)d;
        if (!texture._isBuilt)
        {
            return;
        }

        texture.RestartAnimation();
    }

    public void RestartAnimation()
    {
        if (_brush.IsFrozen)
        {
            return;
        }

        var cycle = TimeSpan.FromSeconds(CycleSeconds);          // one leg, e.g. 1.15s
        var offset = TimeSpan.FromSeconds(PhaseOffsetSeconds);   // e.g. 0.24s
        var total = cycle + cycle;                               // 2 pulse cycles

        var a = ToOpaque(ColorA);
        var b = ToOpaque(ColorB);

        // Value at the loop seam, on the B->A ramp: fraction travelled is 1 - offset/cycle.
        var seamFraction = cycle <= TimeSpan.Zero
            ? 1.0
            : 1.0 - (offset.TotalMilliseconds / cycle.TotalMilliseconds);
        var seam = LerpOpaque(b, a, Math.Clamp(seamFraction, 0.0, 1.0));

        var animation = new ColorAnimationUsingKeyFrames
        {
            Duration = new Duration(total),
            RepeatBehavior = RepeatBehavior.Forever,
            FillBehavior = FillBehavior.HoldEnd,
        };

        if (offset > TimeSpan.Zero)
        {
            animation.KeyFrames.Add(new LinearColorKeyFrame(
                seam,
                KeyTime.FromTimeSpan(TimeSpan.Zero)));
        }

        animation.KeyFrames.Add(new LinearColorKeyFrame(a, KeyTime.FromTimeSpan(offset)));
        animation.KeyFrames.Add(new LinearColorKeyFrame(b, KeyTime.FromTimeSpan(offset + cycle)));
        animation.KeyFrames.Add(new LinearColorKeyFrame(seam, KeyTime.FromTimeSpan(total)));

        _brush.Color = a;                       // base value shown before the clock starts
        _brush.BeginAnimation(SolidColorBrush.ColorProperty, animation);
    }

    private static Color LerpOpaque(Color from, Color to, double t)
    {
        return Color.FromArgb(
            byte.MaxValue,
            (byte)Math.Round(from.R + ((to.R - from.R) * t)),
            (byte)Math.Round(from.G + ((to.G - from.G) * t)),
            (byte)Math.Round(from.B + ((to.B - from.B) * t)));
    }

    private static Color ToOpaque(Color color)
    {
        return Color.FromArgb(byte.MaxValue, color.R, color.G, color.B);
    }
}
