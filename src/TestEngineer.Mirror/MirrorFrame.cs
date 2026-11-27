namespace TestEngineer.Mirror;

/// <summary>
/// 把视频按宽高比放进舞台。贴住较紧的一边，另一边居中留白。
/// 留白不超过几像素时直接铺满该边，避免左右露出一条缝。
/// </summary>
public static class MirrorFrame
{
    public const int SnapSlackPx = 4;

    public static (int X, int Y, int Width, int Height) Fit(int hostWidth, int hostHeight, double aspect)
    {
        hostWidth = Math.Max(0, hostWidth);
        hostHeight = Math.Max(0, hostHeight);
        if (hostWidth == 0 || hostHeight == 0)
        {
            return (0, 0, hostWidth, hostHeight);
        }

        if (aspect <= 0.05)
        {
            return (0, 0, hostWidth, hostHeight);
        }

        int width;
        int height;
        var hostAspect = (double)hostWidth / hostHeight;
        if (hostAspect > aspect)
        {
            height = hostHeight;
            width = Math.Max(1, (int)Math.Round(hostHeight * aspect));
        }
        else
        {
            width = hostWidth;
            height = Math.Max(1, (int)Math.Round(hostWidth / aspect));
        }

        width = Math.Min(width, hostWidth);
        height = Math.Min(height, hostHeight);

        var x = 0;
        var y = 0;
        if (hostWidth - width <= SnapSlackPx)
        {
            width = hostWidth;
        }
        else
        {
            x = (hostWidth - width) / 2;
        }

        if (hostHeight - height <= SnapSlackPx)
        {
            height = hostHeight;
        }
        else
        {
            y = (hostHeight - height) / 2;
        }

        return (x, y, width, height);
    }
}
