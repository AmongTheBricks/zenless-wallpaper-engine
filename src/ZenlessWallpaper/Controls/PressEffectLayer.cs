using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.Windows.Shapes.Path;

namespace ZenlessWallpaper.Controls;

public sealed class PressEffectLayer : Canvas
{
    private const double PressedOpacity = 1.0;
    private const double PulseMaxThickness = 8.0;

    private readonly Path _fill;
    private readonly Path _pulse;

    private int _generation;
    private bool _isActive;
    private bool _isReleasing;
    private bool _pulseRunning;
    private FrameworkElement? _host;
    private Window? _hostWindow;

    public PressEffectLayer()
    {
        IsHitTestVisible = false;
        ClipToBounds = false;
        Focusable = false;
        Background = null;

        _fill = new Path
        {
            Fill = EffectBrush,
            Stroke = null,
            StrokeThickness = 0,
            IsHitTestVisible = false,
            SnapsToDevicePixels = false,
        };

        _pulse = new Path
        {
            Stroke = EffectBrush,
            Fill = null,
            StrokeThickness = 0,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false,
        };

        Children.Add(_fill);
        Children.Add(_pulse);

        Opacity = 0;
        _pulse.StrokeThickness = 0;

        SizeChanged += OnSizeChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public static readonly DependencyProperty SideProperty = DependencyProperty.Register(
        nameof(Side),
        typeof(string),
        typeof(PressEffectLayer),
        new FrameworkPropertyMetadata("Right", OnGeometryPropertyChanged));

    public string Side
    {
        get => (string)GetValue(SideProperty);
        set => SetValue(SideProperty, value);
    }

    public static readonly DependencyProperty InsetProperty = DependencyProperty.Register(
        nameof(Inset),
        typeof(double),
        typeof(PressEffectLayer),
        new FrameworkPropertyMetadata(0.0, OnGeometryPropertyChanged));

    public double Inset
    {
        get => (double)GetValue(InsetProperty);
        set => SetValue(InsetProperty, value);
    }

    public static readonly DependencyProperty OriginalInsetProperty = DependencyProperty.Register(
        nameof(OriginalInset),
        typeof(double),
        typeof(PressEffectLayer),
        new FrameworkPropertyMetadata(7.0, OnGeometryPropertyChanged));

    public double OriginalInset
    {
        get => (double)GetValue(OriginalInsetProperty);
        set => SetValue(OriginalInsetProperty, value);
    }

    public static readonly DependencyProperty EffectBrushProperty = DependencyProperty.Register(
        nameof(EffectBrush),
        typeof(Brush),
        typeof(PressEffectLayer),
        new FrameworkPropertyMetadata(null, OnEffectBrushChanged));

    public Brush? EffectBrush
    {
        get => (Brush?)GetValue(EffectBrushProperty);
        set => SetValue(EffectBrushProperty, value);
    }

    public static readonly DependencyProperty EffectAnimatorProperty = DependencyProperty.Register(
        nameof(EffectAnimator),
        typeof(IRestartableAnimation),
        typeof(PressEffectLayer),
        new FrameworkPropertyMetadata(null));

    public IRestartableAnimation? EffectAnimator
    {
        get => (IRestartableAnimation?)GetValue(EffectAnimatorProperty);
        set => SetValue(EffectAnimatorProperty, value);
    }

    private static readonly DependencyPropertyKey IsActivePropertyKey =
        DependencyProperty.RegisterAttachedReadOnly(
            "IsActive",
            typeof(bool),
            typeof(PressEffectLayer),
            new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty IsActiveProperty = IsActivePropertyKey.DependencyProperty;

    public static bool GetIsActive(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (bool)element.GetValue(IsActiveProperty);
    }

    private static void SetIsActive(DependencyObject element, bool value)
    {
        element.SetValue(IsActivePropertyKey, value);
    }

    public bool IsActive => GetIsActive(this);

    private static void OnGeometryPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((PressEffectLayer)d).RebuildGeometry();
    }

    private static void OnEffectBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var layer = (PressEffectLayer)d;
        layer._fill.Fill = layer.EffectBrush;
        layer._pulse.Stroke = layer.EffectBrush;
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RebuildGeometry();
    }

    private void RebuildGeometry()
    {
        var width = ActualWidth;
        var height = ActualHeight;

        if (double.IsNaN(width) || double.IsNaN(height)
            || double.IsInfinity(width) || double.IsInfinity(height)
            || width <= 0 || height <= 0)
        {
            _fill.Data = Geometry.Empty;
            _pulse.Data = Geometry.Empty;
            return;
        }

        var geometry = SlantedEdgeGeometry.Create(width, height, Side, Inset, OriginalInset);
        _fill.Data = geometry;
        _pulse.Data = geometry;
    }

    private void StartPress()
    {
        if (_isActive && !_isReleasing)
        {
            return;
        }

        // Re-press mid-jitter/fade: cancel whatever is running and restart from the beginning.
        BeginAnimation(OpacityProperty, null);
        _pulse.BeginAnimation(Shape.StrokeThicknessProperty, null);
        _isReleasing = false;

        _generation++;
        var gen = _generation;

        _isActive = true;
        SetIsActive(this, true);
        if (_host != null)
        {
            SetIsActive(_host, true);
        }

        Opacity = 0;
        _pulse.StrokeThickness = 0;

        // Put the animated brush back at ColorA so the first visible frame shows the start of the cycle.
        EffectAnimator?.RestartAnimation();

        BeginAnimation(OpacityProperty, new DoubleAnimation(PressedOpacity, TimeSpan.FromMilliseconds(80))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd,
        });

        var pulse = new DoubleAnimationUsingKeyFrames
        {
            FillBehavior = FillBehavior.HoldEnd,
            RepeatBehavior = RepeatBehavior.Forever,
        };
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(
            0.0,
            KeyTime.FromTimeSpan(TimeSpan.Zero),
            new SineEase { EasingMode = EasingMode.EaseIn }));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(
            PulseMaxThickness,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220)),
            new SineEase { EasingMode = EasingMode.EaseOut }));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(
            0.0,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(670)),
            new SineEase { EasingMode = EasingMode.EaseInOut }));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(
            0.0,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1150)),
            new SineEase { EasingMode = EasingMode.EaseIn }));
        _pulse.BeginAnimation(Shape.StrokeThicknessProperty, pulse);
        _pulseRunning = true;

        if (double.IsNaN(ActualWidth) || ActualWidth <= 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (gen == _generation)
                {
                    RebuildGeometry();
                }
            }));
        }
        else
        {
            RebuildGeometry();
        }
    }

    private void ReleasePress()
    {
        if (!_isActive || _isReleasing)
        {
            return;
        }

        _isReleasing = true;
        _generation++;
        var gen = _generation;

        StopPulse();

        JitterOut(gen);
    }

    private void JitterOut(int generation)
    {
        var jitter = new DoubleAnimationUsingKeyFrames
        {
            FillBehavior = FillBehavior.HoldEnd,
        };

        jitter.KeyFrames.Add(new DiscreteDoubleKeyFrame(
            Opacity,
            KeyTime.FromTimeSpan(TimeSpan.Zero)));
        jitter.KeyFrames.Add(new DiscreteDoubleKeyFrame(
            0.0,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(40))));
        jitter.KeyFrames.Add(new DiscreteDoubleKeyFrame(
            1.0,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(80))));
        jitter.KeyFrames.Add(new DiscreteDoubleKeyFrame(
            0.0,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
        jitter.KeyFrames.Add(new DiscreteDoubleKeyFrame(
            1.0,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160))));
        jitter.KeyFrames.Add(new DiscreteDoubleKeyFrame(
            0.0,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200))));

        jitter.Completed += (_, _) =>
        {
            if (generation == _generation)
            {
                Finish();
            }
        };

        BeginAnimation(OpacityProperty, jitter);
    }

    private void StopPulse()
    {
        if (_pulseRunning)
        {
            _pulse.BeginAnimation(Shape.StrokeThicknessProperty, null);
        }

        _pulse.StrokeThickness = 0;
        _pulseRunning = false;
    }

    private void Finish()
    {
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
        _pulse.BeginAnimation(Shape.StrokeThicknessProperty, null);
        _pulse.StrokeThickness = 0;
        _pulseRunning = false;
        _isActive = false;
        _isReleasing = false;
        SetIsActive(this, false);
        if (_host != null)
        {
            SetIsActive(_host, false);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Unsubscribe();
        _host = TemplatedParent as FrameworkElement;

        if (_host != null)
        {
            _host.PreviewMouseLeftButtonDown += OnHostPreviewMouseLeftButtonDown;
            _host.PreviewMouseLeftButtonUp += OnHostPreviewMouseLeftButtonUp;
            _host.LostMouseCapture += OnHostLostMouseCapture;

            _hostWindow = Window.GetWindow(_host);
            if (_hostWindow != null)
            {
                _hostWindow.Deactivated += OnHostWindowDeactivated;
            }
        }

        RebuildGeometry();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _generation++;
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
        _pulse.BeginAnimation(Shape.StrokeThicknessProperty, null);
        _pulse.StrokeThickness = 0;
        _pulseRunning = false;
        _isActive = false;
        _isReleasing = false;
        SetIsActive(this, false);
        if (_host != null)
        {
            SetIsActive(_host, false);
        }

        Unsubscribe();
        _host = null;
    }

    private void Unsubscribe()
    {
        if (_host != null)
        {
            _host.PreviewMouseLeftButtonDown -= OnHostPreviewMouseLeftButtonDown;
            _host.PreviewMouseLeftButtonUp -= OnHostPreviewMouseLeftButtonUp;
            _host.LostMouseCapture -= OnHostLostMouseCapture;
        }

        if (_hostWindow != null)
        {
            _hostWindow.Deactivated -= OnHostWindowDeactivated;
            _hostWindow = null;
        }
    }

    private void OnHostPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (_host is { IsEnabled: false })
        {
            return;
        }

        StartPress();
    }

    private void OnHostPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        ReleasePress();
    }

    private void OnHostLostMouseCapture(object sender, MouseEventArgs e)
    {
        ReleasePress();
    }

    private void OnHostWindowDeactivated(object? sender, EventArgs e)
    {
        ReleasePress();
    }
}
