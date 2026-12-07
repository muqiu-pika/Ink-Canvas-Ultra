using Ink_Canvas.Helpers;
using System.Windows;

namespace Ink_Canvas
{
    public partial class MainWindow : Window
    {
        private Point GetMatrixTransformCenterPoint(Point gestureOperationCenterPoint, FrameworkElement fe)
        {
            // fe 可能为 null：手势结束时 Source 有时已被释放。
            // 不能因为 fe.ActualWidth 抛 NRE 而让整段手势收尾逻辑被 catch 吞掉
            //（那样收尾的残差对齐就永远不会执行，缩放会停在手指位置之前一点）。
            Point canvasCenterPoint = new Point(
                inkCanvas != null && inkCanvas.ActualWidth > 0 ? inkCanvas.ActualWidth / 2 : 0,
                inkCanvas != null && inkCanvas.ActualHeight > 0 ? inkCanvas.ActualHeight / 2 : 0);
            if (!isLoaded || _isLoadingSettings) return canvasCenterPoint;
            if (Settings.Gesture.MatrixTransformCenterPoint == MatrixTransformCenterPointOptions.CanvasCenterPoint)
            {
                return canvasCenterPoint;
            }
            else if (Settings.Gesture.MatrixTransformCenterPoint == MatrixTransformCenterPointOptions.GestureOperationCenterPoint)
            {
                return gestureOperationCenterPoint;
            }
            else if (Settings.Gesture.MatrixTransformCenterPoint == MatrixTransformCenterPointOptions.SelectedElementsCenterPoint)
            {
                return InkCanvasElementsHelper.GetAllElementsBoundsCenterPoint(inkCanvas);
            }
            return canvasCenterPoint;
        }
    }
}
