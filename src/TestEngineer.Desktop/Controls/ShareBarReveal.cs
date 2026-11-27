using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace TestEngineer.Desktop.Controls;

/// <summary>
/// 给分布条做从左到右的进度条式揭示动画；尺寸变化稳定后重播。
/// </summary>
public static class ShareBarReveal
{
    private static readonly TimeSpan RevealDuration = TimeSpan.FromMilliseconds(520);
    private static readonly TimeSpan ResizeSettle = TimeSpan.FromMilliseconds(120);

    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled",
        typeof(bool),
        typeof(ShareBarReveal),
        new PropertyMetadata(false, OnEnabledChanged));

    private static readonly DependencyProperty ReplayTimerProperty = DependencyProperty.RegisterAttached(
        "ReplayTimer",
        typeof(System.Windows.Threading.DispatcherTimer),
        typeof(ShareBarReveal));

    public static bool GetEnabled(DependencyObject obj) => (bool)obj.GetValue(EnabledProperty);

    public static void SetEnabled(DependencyObject obj, bool value) => obj.SetValue(EnabledProperty, value);

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        if ((bool)e.NewValue)
        {
            element.Loaded += OnLoaded;
            element.SizeChanged += OnSizeChanged;
            element.Unloaded += OnUnloaded;
            if (element.IsLoaded)
            {
                Play(element);
            }
        }
        else
        {
            Detach(element);
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            Play(element);
        }
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not FrameworkElement element || !e.WidthChanged || e.NewSize.Width <= 0)
        {
            return;
        }

        // 拖拽改窗口时尺寸连续变化，等停稳后再播一次，避免动画被打断成抖动。
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 0.5)
        {
            return;
        }

        ScheduleReplay(element);
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            StopTimer(element);
        }
    }

    private static void ScheduleReplay(FrameworkElement element)
    {
        var timer = element.GetValue(ReplayTimerProperty) as System.Windows.Threading.DispatcherTimer;
        if (timer is null)
        {
            timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = ResizeSettle,
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Play(element);
            };
            element.SetValue(ReplayTimerProperty, timer);
        }

        timer.Stop();
        timer.Start();
    }

    private static void StopTimer(FrameworkElement element)
    {
        if (element.GetValue(ReplayTimerProperty) is System.Windows.Threading.DispatcherTimer timer)
        {
            timer.Stop();
        }
    }

    private static void Detach(FrameworkElement element)
    {
        element.Loaded -= OnLoaded;
        element.SizeChanged -= OnSizeChanged;
        element.Unloaded -= OnUnloaded;
        StopTimer(element);
        element.ClearValue(ReplayTimerProperty);
    }

    private static void Play(FrameworkElement element)
    {
        if (element.ActualWidth <= 0)
        {
            return;
        }

        var transform = element.RenderTransform as ScaleTransform;
        if (transform is null)
        {
            transform = new ScaleTransform(0, 1);
            element.RenderTransform = transform;
            element.RenderTransformOrigin = new Point(0, 0.5);
        }

        transform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        transform.ScaleX = 0;
        var animation = new DoubleAnimation(0, 1, RevealDuration)
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd,
        };
        transform.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
    }
}
