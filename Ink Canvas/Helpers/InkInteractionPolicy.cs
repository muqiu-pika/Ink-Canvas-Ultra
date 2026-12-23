using System;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;

namespace Ink_Canvas.Helpers
{
    /// <summary>
    /// 与 UI 无关的交互预算。选择预览的成本由要重写的点决定，而不是 Stroke 对象数：
    /// 一条长曲线可能比几十条短划更贵。这里只决定是否值得使用临时视觉层，
    /// 不改变最终几何，也不改变小选区的原有行为。
    /// </summary>
    internal static class InkInteractionPolicy
    {
        internal const int SelectionPreviewMinPoints = 512;
        internal const int SelectionPreviewMinStrokes = 24;
        internal static readonly TimeSpan GestureSettleDelay = TimeSpan.FromMilliseconds(120);

        internal static bool ShouldUseSelectionPreview(int strokeCount, long pointCount)
        {
            if (strokeCount <= 0 || pointCount <= 0) return false;
            return strokeCount >= SelectionPreviewMinStrokes || pointCount >= SelectionPreviewMinPoints;
        }

        internal static long CountPoints(StrokeCollection strokes)
        {
            if (strokes == null) return 0;
            long count = 0;
            foreach (Stroke stroke in strokes)
                if (stroke?.StylusPoints != null) count += stroke.StylusPoints.Count;
            return count;
        }

        /// <summary>
        /// 给昂贵识别前的保守几何门。只排除既没有闭环迹象、也不像多笔画构造的小型自由笔迹。
        /// “不能排除”一律返回 true，由原识别器作最终决定，避免加速改变图形的召回率。
        /// </summary>
        internal static bool MayContainGeometricShape(StrokeCollection strokes,
            Func<Stroke, bool> isPotentialStraight)
        {
            if (strokes == null || strokes.Count == 0) return false;
            Rect bounds = strokes.GetBounds();
            double extent = Math.Max(bounds.Width, bounds.Height);
            if (extent < 48) return false;

            int lineLike = 0;
            foreach (Stroke stroke in strokes)
            {
                var pts = stroke?.StylusPoints;
                if (pts == null || pts.Count < 2) continue;
                if (pts.Count >= 2)
                {
                    StylusPoint first = pts[0];
                    StylusPoint last = pts[pts.Count - 1];
                    double gap = Distance(first.X, first.Y, last.X, last.Y);
                    // 允许手绘不闭合，但端点不能明显是两条独立笔画的起止位置。
                    // 使用局部包围框，整页/多笔边界不会把它虚抬成闭环。
                    Rect own = stroke.GetBounds();
                    double localExtent = Math.Max(own.Width, own.Height);
                    if (pts.Count >= 6 && localExtent > 0 && gap <= Math.Max(8.0, localExtent * 0.34))
                        return true;
                }
                if (isPotentialStraight != null && isPotentialStraight(stroke)) lineLike++;
            }

            // 两笔以上组成的矩形/菱形等可以由开放直线构成；不用“全部直线”限制，
            // 否则一条略弯的边会让整组跳过。只有多条开放曲线才落入门内。
            return lineLike >= 2;
        }

        private static double Distance(double x1, double y1, double x2, double y2)
        {
            double dx = x1 - x2;
            double dy = y1 - y2;
            return Math.Sqrt(dx * dx + dy * dy);
        }
    }
}
