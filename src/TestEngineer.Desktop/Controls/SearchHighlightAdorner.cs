using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace TestEngineer.Desktop.Controls;

/// <summary>在只读 TextBox 上绘制搜索命中高亮（全部命中 + 当前命中）。</summary>
internal sealed class SearchHighlightAdorner : Adorner
{
    private static readonly Brush AllMatchBrush = CreateFrozenBrush(Color.FromArgb(0x66, 0xD4, 0xA0, 0x17));
    private static readonly Brush CurrentMatchBrush = CreateFrozenBrush(Color.FromArgb(0xB3, 0xE0, 0x6C, 0x00));

    private IReadOnlyList<(int Start, int Length)> _matches = [];
    private int _currentIndex = -1;

    public SearchHighlightAdorner(UIElement adornedElement) : base(adornedElement)
    {
        IsHitTestVisible = false;
    }

    public void Update(IReadOnlyList<(int Start, int Length)> matches, int currentIndex)
    {
        _matches = matches;
        _currentIndex = currentIndex;
        InvalidateVisual();
    }

    public void Clear()
    {
        if (_matches.Count == 0 && _currentIndex < 0) return;
        _matches = [];
        _currentIndex = -1;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (_matches.Count == 0 || AdornedElement is not TextBox box || string.IsNullOrEmpty(box.Text))
        {
            return;
        }

        var textLength = box.Text.Length;
        for (var i = 0; i < _matches.Count; i++)
        {
            var (start, length) = _matches[i];
            if (start < 0 || length <= 0 || start >= textLength) continue;
            var end = Math.Min(start + length, textLength);
            var brush = i == _currentIndex ? CurrentMatchBrush : AllMatchBrush;
            DrawRange(drawingContext, box, start, end, brush);
        }
    }

    private static void DrawRange(DrawingContext dc, TextBox box, int start, int end, Brush brush)
    {
        // 逐字符取矩形，兼容换行与水平滚动；同水平线合并以减少绘制次数。
        Rect? run = null;
        double runTop = double.NaN;

        for (var i = start; i < end; i++)
        {
            Rect rect;
            try
            {
                rect = box.GetRectFromCharacterIndex(i);
            }
            catch
            {
                continue;
            }

            if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) continue;

            if (run is null)
            {
                run = rect;
                runTop = rect.Top;
                continue;
            }

            if (Math.Abs(rect.Top - runTop) < 0.5 && rect.Left <= run.Value.Right + 1.5)
            {
                run = new Rect(
                    run.Value.Left,
                    run.Value.Top,
                    Math.Max(run.Value.Right, rect.Right) - run.Value.Left,
                    Math.Max(run.Value.Height, rect.Height));
            }
            else
            {
                dc.DrawRectangle(brush, null, run.Value);
                run = rect;
                runTop = rect.Top;
            }
        }

        if (run is { } final)
        {
            dc.DrawRectangle(brush, null, final);
        }
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
