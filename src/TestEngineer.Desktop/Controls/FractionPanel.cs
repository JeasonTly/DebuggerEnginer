using System.Windows;
using System.Windows.Controls;

namespace TestEngineer.Desktop.Controls;

/// <summary>
/// 横向堆叠条：每个子元素的宽度 = 面板宽度 × <see cref="FractionProperty"/>（0–1），依次从左排开，
/// 段与段之间留 <see cref="Gap"/> 像素空隙。各段之和小于 1 时右侧留空，便于不同行按同一比例比较。
/// </summary>
public sealed class FractionPanel : Panel
{
    public static readonly DependencyProperty FractionProperty = DependencyProperty.RegisterAttached(
        "Fraction", typeof(double), typeof(FractionPanel),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsParentArrange));

    public static readonly DependencyProperty GapProperty = DependencyProperty.Register(
        nameof(Gap), typeof(double), typeof(FractionPanel),
        new FrameworkPropertyMetadata(2d, FrameworkPropertyMetadataOptions.AffectsArrange));

    public double Gap
    {
        get => (double)GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    public static double GetFraction(DependencyObject element) => (double)element.GetValue(FractionProperty);

    public static void SetFraction(DependencyObject element, double value) => element.SetValue(FractionProperty, value);

    protected override Size MeasureOverride(Size availableSize)
    {
        var height = 0d;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }

        return new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0d;
        foreach (UIElement child in InternalChildren)
        {
            // ItemsControl 把数据项包在 ContentPresenter 里，附加属性写在容器上。
            var fraction = Math.Clamp(GetFraction(child), 0, 1);
            var width = fraction * finalSize.Width;
            if (width <= 0.5)
            {
                child.Arrange(new Rect(x, 0, 0, 0));
                continue;
            }

            var visible = Math.Max(1, width - Gap);
            child.Arrange(new Rect(x, 0, visible, finalSize.Height));
            x += width;
        }

        return finalSize;
    }
}
