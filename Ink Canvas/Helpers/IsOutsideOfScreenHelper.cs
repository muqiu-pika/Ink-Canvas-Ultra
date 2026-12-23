using System;
using System.Drawing;
using System.Linq;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using Point = System.Windows.Point;

namespace Ink_Canvas.Helpers
{
    /// <summary>
    /// 判断 FrameworkElement 的屏幕像素包围盒是否与任一显示器相交。
    /// 用于 DPI/分辨率变化后修正浮动栏位置；例如浮动栏被放大到屏幕外时返回 true。
    /// </summary>
    internal static class IsOutsideOfScreenHelper
    {
        internal static bool IsOutsideOfScreen(FrameworkElement target)
        {
            if (target == null) return false;
            try
            {
                if (PresentationSource.FromVisual(target) == null) return false;
                var bounds = GetPixelBoundsToScreen(target);
                return !Screen.AllScreens.Any(s => s.Bounds.IntersectsWith(bounds));
            }
            catch
            {
                return false;
            }
        }

        private static Rectangle GetPixelBoundsToScreen(FrameworkElement visual)
        {
            var rect = Rect.Empty;
            rect.Union(visual.PointToScreen(new Point(0, 0)));
            rect.Union(visual.PointToScreen(new Point(visual.ActualWidth, 0)));
            rect.Union(visual.PointToScreen(new Point(0, visual.ActualHeight)));
            rect.Union(visual.PointToScreen(new Point(visual.ActualWidth, visual.ActualHeight)));
            return new System.Drawing.Rectangle(
                (int)rect.X, (int)rect.Y,
                (int)Math.Max(1, rect.Width), (int)Math.Max(1, rect.Height));
        }
    }
}
