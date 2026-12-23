using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;

namespace Ink_Canvas.Helpers
{
    /// <summary>一个手势的每笔几何与宽度快照。点集由 WPF 原生矩阵变换重建，不保存另一份整页点。</summary>
    public sealed class StrokeAffineTransform
    {
        public Stroke Stroke { get; set; }
        public Matrix Forward { get; set; }
        public Matrix Inverse { get; set; }
        public double WidthBefore { get; set; }
        public double HeightBefore { get; set; }
        public double WidthAfter { get; set; }
        public double HeightAfter { get; set; }
        public StylusPointCollection PointsBefore { get; set; }
        public StylusPointCollection PointsAfter { get; set; }
    }

    public static class StrokeAffineHistory
    {
        public static void Apply(StrokeCollection live, StrokeAffineTransform step, bool forward)
        {
            if (step?.Stroke == null || live == null || !live.Contains(step.Stroke)) return;
            // 精确回放手势前后的点集，避免逆矩阵多次 Undo/Redo 的定点量化漂移。
            var points = forward ? step.PointsAfter : step.PointsBefore;
            if (points != null) step.Stroke.StylusPoints = points.Clone();
            var da = step.Stroke.DrawingAttributes;
            da.Width = forward ? step.WidthAfter : step.WidthBefore;
            da.Height = forward ? step.HeightAfter : step.HeightBefore;
        }
    }
}
