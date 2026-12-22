using Ink_Canvas.Helpers;
using iNKORE.UI.WPF.Modern.Controls;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MessageBox = System.Windows.MessageBox;
using Point = System.Windows.Point;

namespace Ink_Canvas
{
    public partial class MainWindow : Window
    {
        #region Floating Bar Control

        private void ImageDrawShape_Click(object sender, RoutedEventArgs e)
        {
            if (BorderDrawShape.Visibility == Visibility.Visible)
            {
                AnimationsHelper.HideWithSlideAndFade(BorderDrawShape);
            }
            else
            {
                ShowShapePanelAtSavedPosition(BorderDrawShape);
            }
        }

        private void BoardImageDrawShape_Click(object sender, RoutedEventArgs e)
        {
            if (BoardBorderDrawShape.Visibility == Visibility.Visible)
            {
                AnimationsHelper.HideWithSlideAndFade(BoardBorderDrawShape);
            }
            else
            {
                ShowShapePanelAtSavedPosition(BoardBorderDrawShape);
            }
        }

        /// <summary>
        /// 展开「图形」面板，并在展开前先落到上次拖动到的固定位置。
        /// 原先显示前会把 RenderTransform 重置为 Identity、显示后再延迟 300ms 套用偏移，
        /// 面板会先在初始位置闪现一下再跳到固定位置；现在改为展开前先写入偏移，
        /// 展开动画（已改成沿用当前偏移）即在固定位置原地滑入。
        /// </summary>
        private void ShowShapePanelAtSavedPosition(object panel)
        {
            if (!(panel is FrameworkElement fe)) return;

            GetShapePanelDragOffset(fe, out double x, out double y);
            if (x != 0 || y != 0) ApplyShapePanelDragOffset(fe, x, y);

            AnimationsHelper.ShowWithSlideFromBottomAndFade(fe);
        }

        #endregion Floating Bar Control

        /// <summary>
        /// 插件图形工具被点击、进入绘制状态时收起「图形」面板（浮动栏 + 白板栏）。
        /// 用户已把面板「钉住」（ToggleSwitchDrawShapeBorderAutoHide 关闭）时不收起，
        /// 尊重用户希望面板常驻的意图。
        /// </summary>
        internal void HideShapePanelIfNotPinnedInternal()
        {
            try
            {
                if (!ToggleSwitchDrawShapeBorderAutoHide.IsOn) return;
                CollapseBorderDrawShape(true);
            }
            catch { }
        }

        int drawingShapeMode = 0;
        bool isLongPressSelected = false;

        #region Buttons

        private void SymbolIconPinBorderDrawShape_MouseUp(object sender, MouseButtonEventArgs e)
        {
            ToggleSwitchDrawShapeBorderAutoHide.IsOn = !ToggleSwitchDrawShapeBorderAutoHide.IsOn;

            if (ToggleSwitchDrawShapeBorderAutoHide.IsOn)
            {
                BorderDrawShapePin.Glyph = "\uE718";
                BoardBorderDrawShapePin.Glyph = "\uE718";
            }
            else
            {
                BorderDrawShapePin.Glyph = "\uE77a";
                BoardBorderDrawShapePin.Glyph = "\uE77a";
            }

            // 「钉住」状态要落盘：以前只活在这个开关的 IsOn 里，重启后图形面板又变回自动收起
            Settings.Canvas.DrawShapeBorderAutoHide = ToggleSwitchDrawShapeBorderAutoHide.IsOn;
            SaveSettingsToFile();
        }

        /// <summary>
        /// 从配置恢复「图形」面板的钉住状态（启动时调用一次），并同步图钉图标。
        /// </summary>
        private void LoadDrawShapePinState()
        {
            try
            {
                if (ToggleSwitchDrawShapeBorderAutoHide == null) return;

                bool autoHide = Settings.Canvas.DrawShapeBorderAutoHide;
                ToggleSwitchDrawShapeBorderAutoHide.IsOn = autoHide;

                string glyph = autoHide ? "\uE718" : "\uE77a";
                if (BorderDrawShapePin != null) BorderDrawShapePin.Glyph = glyph;
                if (BoardBorderDrawShapePin != null) BoardBorderDrawShapePin.Glyph = glyph;
            }
            catch (Exception ex)
            {
                Helpers.LogHelper.WriteLogToFile("恢复图形面板钉住状态失败 | " + ex.Message, Helpers.LogHelper.LogType.Warning);
            }
        }

        #region 图形面板可移动（拖动 + 恢复原位）

        Point shapePanelDragStartPos = new Point();
        bool isShapePanelDragging = false;
        bool isShapePanelTouchDragging = false;
        FrameworkElement shapePanelDraggingTarget = null;

        /// <summary>根据事件源确定对应的图形面板（浮动栏 BorderDrawShape 或画板 BoardBorderDrawShape）</summary>
        private FrameworkElement GetShapePanelFromSender(object sender)
        {
            if (sender is DependencyObject d)
            {
                var floatPanel = BorderDrawShape as FrameworkElement;
                if (floatPanel != null && IsElementDescendantOf(d, floatPanel)) return floatPanel;
                var boardPanel = BoardBorderDrawShape as FrameworkElement;
                if (boardPanel != null && IsElementDescendantOf(d, boardPanel)) return boardPanel;
            }
            return null;
        }

        private static bool IsElementDescendantOf(DependencyObject child, DependencyObject ancestor)
        {
            DependencyObject current = child;
            while (current != null)
            {
                if (current == ancestor) return true;
                current = VisualTreeHelper.GetParent(current);
            }
            return false;
        }

        // 拖动偏移量（用 RenderTransform 实现，避免拖动时频繁触发布局导致卡顿）
        double shapePanelFloatDragOffsetX = 0, shapePanelFloatDragOffsetY = 0;
        double shapePanelBoardDragOffsetX = 0, shapePanelBoardDragOffsetY = 0;

        private void GetShapePanelDragOffset(FrameworkElement panel, out double x, out double y)
        {
            if (panel == (BorderDrawShape as FrameworkElement))
            {
                x = shapePanelFloatDragOffsetX; y = shapePanelFloatDragOffsetY;
            }
            else
            {
                x = shapePanelBoardDragOffsetX; y = shapePanelBoardDragOffsetY;
            }
        }

        private void SetShapePanelDragOffset(FrameworkElement panel, double x, double y)
        {
            if (panel == (BorderDrawShape as FrameworkElement))
            {
                shapePanelFloatDragOffsetX = x; shapePanelFloatDragOffsetY = y;
            }
            else
            {
                shapePanelBoardDragOffsetX = x; shapePanelBoardDragOffsetY = y;
            }
        }

        /// <summary>用 RenderTransform 平移面板（视觉变换，不触发布局、不改变大小），并清除显示动画残留</summary>
        private void ApplyShapePanelDragOffset(FrameworkElement panel, double ox, double oy)
        {
            if (panel == null) return;
            var t = panel.RenderTransform as TranslateTransform;
            if (t == null)
            {
                t = new TranslateTransform();
                panel.RenderTransform = t;
            }
            t.BeginAnimation(TranslateTransform.XProperty, null);
            t.BeginAnimation(TranslateTransform.YProperty, null);
            t.X = ox;
            t.Y = oy;
        }

        private void MoveShapePanelByDrag(FrameworkElement panel, double dx, double dy)
        {
            GetShapePanelDragOffset(panel, out var ox, out var oy);
            ox += dx;
            oy += dy;
            SetShapePanelDragOffset(panel, ox, oy);
            ApplyShapePanelDragOffset(panel, ox, oy);
        }

        private void ShapePanelDragHandle_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (isShapePanelTouchDragging) return;
            var panel = GetShapePanelFromSender(sender);
            if (panel == null || !(sender is UIElement handle)) return;
            var parent = panel.Parent as IInputElement;
            if (parent == null) return;
            shapePanelDraggingTarget = panel;
            shapePanelDragStartPos = e.GetPosition(parent);
            isShapePanelDragging = true;
            handle.CaptureMouse();
            lastBorderMouseDownObject = sender;
        }

        private void ShapePanelDragHandle_MouseMove(object sender, MouseEventArgs e)
        {
            if (isShapePanelTouchDragging || !isShapePanelDragging || shapePanelDraggingTarget == null) return;
            var parent = shapePanelDraggingTarget.Parent as IInputElement;
            if (parent == null) return;
            Point current = e.GetPosition(parent);
            double dx = current.X - shapePanelDragStartPos.X;
            double dy = current.Y - shapePanelDragStartPos.Y;
            if (dx == 0 && dy == 0) return;
            // 用 RenderTransform 平移（不触发布局、不改变大小，拖动更流畅）
            MoveShapePanelByDrag(shapePanelDraggingTarget, dx, dy);
            shapePanelDragStartPos = current;
        }

        private void ShapePanelDragHandle_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (isShapePanelTouchDragging) return;
            if (sender is UIElement handle) handle.ReleaseMouseCapture();
            isShapePanelDragging = false;
            shapePanelDraggingTarget = null;
        }

        private void ShapePanelDragHandle_PreviewTouchDown(object sender, TouchEventArgs e)
        {
            var panel = GetShapePanelFromSender(sender);
            if (panel == null || !(sender is UIElement handle)) return;
            var win = Window.GetWindow(panel);
            if (win == null) return;
            isShapePanelTouchDragging = true;
            shapePanelDraggingTarget = panel;
            shapePanelDragStartPos = e.GetTouchPoint(win).Position;
            isShapePanelDragging = true;
            handle.CaptureTouch(e.TouchDevice);
            lastBorderMouseDownObject = sender;
            e.Handled = true;
        }

        private void ShapePanelDragHandle_PreviewTouchMove(object sender, TouchEventArgs e)
        {
            if (!isShapePanelTouchDragging || !isShapePanelDragging || shapePanelDraggingTarget == null) return;
            var win = Window.GetWindow(shapePanelDraggingTarget);
            if (win == null) return;
            Point current = e.GetTouchPoint(win).Position;
            double dx = current.X - shapePanelDragStartPos.X;
            double dy = current.Y - shapePanelDragStartPos.Y;
            if (dx == 0 && dy == 0) { e.Handled = true; return; }
            // 用 RenderTransform 平移（不触发布局、不改变大小，拖动更流畅）
            MoveShapePanelByDrag(shapePanelDraggingTarget, dx, dy);
            shapePanelDragStartPos = current;
            e.Handled = true;
        }

        private void ShapePanelDragHandle_PreviewTouchUp(object sender, TouchEventArgs e)
        {
            if (sender is UIElement handle && e.TouchDevice != null) handle.ReleaseTouchCapture(e.TouchDevice);
            isShapePanelTouchDragging = false;
            isShapePanelDragging = false;
            shapePanelDraggingTarget = null;
            e.Handled = true;
        }

        private void ShapePanelRestore_MouseDown(object sender, MouseButtonEventArgs e)
        {
            lastBorderMouseDownObject = sender;
        }

        private void ShapePanelRestore_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (lastBorderMouseDownObject != sender) return;
            RestoreShapePanelPosition(sender);
        }

        private void ShapePanelRestore_TouchDown(object sender, TouchEventArgs e)
        {
            lastBorderMouseDownObject = sender;
            e.Handled = true;
        }

        private void ShapePanelRestore_TouchUp(object sender, TouchEventArgs e)
        {
            if (lastBorderMouseDownObject != sender) return;
            RestoreShapePanelPosition(sender);
            e.Handled = true;
        }

        private void RestoreShapePanelPosition(object sender)
        {
            var panel = GetShapePanelFromSender(sender);
            if (panel == null) return;
            SetShapePanelDragOffset(panel, 0, 0);
            ApplyShapePanelDragOffset(panel, 0, 0);
        }

        #endregion

        object lastMouseDownSender = null;
        DateTime lastMouseDownTime = DateTime.MinValue;

        private async void Image_MouseDown(object sender, MouseButtonEventArgs e)
        {
            lastMouseDownSender = sender;
            lastMouseDownTime = DateTime.Now;

            await Task.Delay(500);

            if (lastMouseDownSender == sender)
            {
                lastMouseDownSender = null;
                var dA = new DoubleAnimation(1, 0.3, new Duration(TimeSpan.FromMilliseconds(100)));
                ((UIElement)sender).BeginAnimation(OpacityProperty, dA);

                forceEraser = true;
                inkCanvas.EditingMode = InkCanvasEditingMode.None;
                inkCanvas.IsManipulationEnabled = true;
                if (sender == ImageDrawLine || sender == BoardImageDrawLine)
                {
                    drawingShapeMode = 1;
                }
                else if (sender == ImageDrawDashedLine || sender == BoardImageDrawDashedLine)
                {
                    drawingShapeMode = 8;
                }
                else if (sender == ImageDrawDotLine || sender == BoardImageDrawDotLine)
                {
                    drawingShapeMode = 18;
                }
                else if (sender == ImageDrawArrow || sender == BoardImageDrawArrow)
                {
                    drawingShapeMode = 2;
                }
                else if (sender == ImageDrawParallelLine || sender == BoardImageDrawParallelLine)
                {
                    drawingShapeMode = 15;
                }
                isLongPressSelected = true;
                if (isSingleFingerDragMode)
                {
                    BtnFingerDragMode_Click(null, null);
                }
            }
        }

        private void BtnPen_Click(object sender, RoutedEventArgs e)
        {
            forceEraser = false;
            drawingShapeMode = 0;
            inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            isLongPressSelected = false;
        }

        private Task<bool> CheckIsDrawingShapesInMultiTouchMode()
        {
            if (isInMultiTouchMode)
            {
                ToggleSwitchEnableMultiTouchMode.IsOn = false;
                lastIsInMultiTouchMode = true;
            }
            return Task.FromResult(true);
        }

        private async void BtnDrawLine_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            if (lastMouseDownSender == sender)
            {
                forceEraser = true;
                drawingShapeMode = 1;
                inkCanvas.EditingMode = InkCanvasEditingMode.None;
                inkCanvas.IsManipulationEnabled = true;
                CancelSingleFingerDragMode();
            }
            lastMouseDownSender = null;
            if (isLongPressSelected)
            {
                if (ToggleSwitchDrawShapeBorderAutoHide.IsOn)
                {
                    CollapseBorderDrawShape(true);
                }
                var dA = new DoubleAnimation(1, 1, new Duration(TimeSpan.FromMilliseconds(0)));
                ImageDrawLine.BeginAnimation(OpacityProperty, dA);
            }
            DrawShapePromptToPen();
        }

        private async void BtnDrawDashedLine_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            if (lastMouseDownSender == sender)
            {
                forceEraser = true;
                drawingShapeMode = 8;
                inkCanvas.EditingMode = InkCanvasEditingMode.None;
                inkCanvas.IsManipulationEnabled = true;
                CancelSingleFingerDragMode();
            }
            lastMouseDownSender = null;
            if (isLongPressSelected)
            {
                if (ToggleSwitchDrawShapeBorderAutoHide.IsOn)
                {
                    CollapseBorderDrawShape(true);
                }
                var dA = new DoubleAnimation(1, 1, new Duration(TimeSpan.FromMilliseconds(0)));
                ImageDrawDashedLine.BeginAnimation(OpacityProperty, dA);
            }
            DrawShapePromptToPen();
        }

        private async void BtnDrawDotLine_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            if (lastMouseDownSender == sender)
            {
                forceEraser = true;
                drawingShapeMode = 18;
                inkCanvas.EditingMode = InkCanvasEditingMode.None;
                inkCanvas.IsManipulationEnabled = true;
                CancelSingleFingerDragMode();
            }
            lastMouseDownSender = null;
            if (isLongPressSelected)
            {
                if (ToggleSwitchDrawShapeBorderAutoHide.IsOn)
                {
                    CollapseBorderDrawShape(true);
                }
                var dA = new DoubleAnimation(1, 1, new Duration(TimeSpan.FromMilliseconds(0)));
                ImageDrawDotLine.BeginAnimation(OpacityProperty, dA);
            }
            DrawShapePromptToPen();
        }

        private async void BtnDrawArrow_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            if (lastMouseDownSender == sender)
            {
                forceEraser = true;
                drawingShapeMode = 2;
                inkCanvas.EditingMode = InkCanvasEditingMode.None;
                inkCanvas.IsManipulationEnabled = true;
                CancelSingleFingerDragMode();
            }
            lastMouseDownSender = null;
            if (isLongPressSelected)
            {
                if (ToggleSwitchDrawShapeBorderAutoHide.IsOn)
                {
                    CollapseBorderDrawShape(true);
                }
                var dA = new DoubleAnimation(1, 1, new Duration(TimeSpan.FromMilliseconds(0)));
                ImageDrawArrow.BeginAnimation(OpacityProperty, dA);
            }
            DrawShapePromptToPen();
        }

        private async void BtnDrawParallelLine_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            if (lastMouseDownSender == sender)
            {
                forceEraser = true;
                drawingShapeMode = 15;
                inkCanvas.EditingMode = InkCanvasEditingMode.None;
                inkCanvas.IsManipulationEnabled = true;
                CancelSingleFingerDragMode();
            }
            lastMouseDownSender = null;
            if (isLongPressSelected)
            {
                if (ToggleSwitchDrawShapeBorderAutoHide.IsOn)
                {
                    CollapseBorderDrawShape(true);
                }
                var dA = new DoubleAnimation(1, 1, new Duration(TimeSpan.FromMilliseconds(0)));
                ImageDrawParallelLine.BeginAnimation(OpacityProperty, dA);
            }
            DrawShapePromptToPen();
        }

        private async void BtnDrawCoordinate1_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 11;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawCoordinate2_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 12;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawCoordinate3_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 13;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawCoordinate4_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 14;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawCoordinate5_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 17;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawRectangle_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 3;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawRectangleCenter_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 19;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawEllipse_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 4;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawCircle_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 5;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawCenterEllipse_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 16;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawCenterEllipseWithFocalPoint_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 23;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawDashedCircle_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 10;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawHyperbola_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 24;
            drawMultiStepShapeCurrentStep = 0;
            // 复位上一次残留的渐近线状态，避免两步流程从中间开始导致询问窗口不出现
            drawMultiStepShapeSpecialStrokeCollection = null;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawHyperbolaWithFocalPoint_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 25;
            drawMultiStepShapeCurrentStep = 0;
            drawMultiStepShapeSpecialStrokeCollection = null;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawParabola1_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 20;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawParabolaWithFocalPoint_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 22;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawParabola2_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 21;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawCylinder_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 6;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawCone_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 7;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawCuboid_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 9;
            isFirstTouchCuboid = true;
            CuboidFrontRectIniP = new Point();
            CuboidFrontRectEndP = new Point();
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        private async void BtnDrawTetrahedron_Click(object sender, MouseButtonEventArgs e)
        {
            await CheckIsDrawingShapesInMultiTouchMode();
            forceEraser = true;
            drawingShapeMode = 26;
            isFirstTouchTetrahedron = true;
            TetrahedronFrontTriangleIniP = new Point();
            TetrahedronFrontTriangleEndP = new Point();
            TetrahedronEdgeStrokeCollection = null;
            inkCanvas.EditingMode = InkCanvasEditingMode.None;
            inkCanvas.IsManipulationEnabled = true;
            CancelSingleFingerDragMode();
            DrawShapePromptToPen();
        }

        #endregion

        private void inkCanvas_TouchMove(object sender, TouchEventArgs e)
        {
            try
            {
                if (isSingleFingerDragMode) return;
                if (drawingShapeMode != 0)
                {
                    if (isWaitUntilNextTouchDown) return;
                    if (dec.Count > 1)
                    {
                        isWaitUntilNextTouchDown = true;
                        try
                        {
                            inkCanvas.Strokes.Remove(lastTempStroke);
                            inkCanvas.Strokes.Remove(lastTempStrokeCollection);
                        }
                        catch { }
                        return;
                    }
                    if (inkCanvas.EditingMode != InkCanvasEditingMode.None)
                    {
                        inkCanvas.EditingMode = InkCanvasEditingMode.None;
                    }
                }
                MouseTouchMove(e.GetTouchPoint(inkCanvas).Position);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("inkCanvas_TouchMove error | " + ex, LogHelper.LogType.Error);
            }
        }

        int drawMultiStepShapeCurrentStep = 0; //多笔完成的图形 当前所处在的笔画
        StrokeCollection drawMultiStepShapeSpecialStrokeCollection = new StrokeCollection(); //多笔完成的图形 当前所处在的笔画
                                                                                             //double drawMultiStepShapeSpecialParameter1 = 0.0; //多笔完成的图形 特殊参数 通常用于表示a
                                                                                             //double drawMultiStepShapeSpecialParameter2 = 0.0; //多笔完成的图形 特殊参数 通常用于表示b
        double drawMultiStepShapeSpecialParameter3 = 0.0; //多笔完成的图形 特殊参数 通常用于表示k

        private void MouseTouchMove(Point endP)
        {
            // 顿笔拉直已改为实时会话式实现（MW_InkStraighten.cs）：
            // 检测挂接在 inkCanvas 的 Stylus 事件与窗口 Preview 抬笔兜底上，
            // 不再依赖此处由鼠标/触摸移动驱动的"事后"停顿检测。

            List<System.Windows.Point> pointList;
            StylusPointCollection point;
            Stroke stroke;
            StrokeCollection strokes = new StrokeCollection();
            Point newIniP = iniP;
            switch (drawingShapeMode)
            {
                case 1:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    pointList = new List<System.Windows.Point>{
                        new System.Windows.Point(iniP.X, iniP.Y),
                        new System.Windows.Point(endP.X, endP.Y)
                    };
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    PreviewSingleStroke(stroke);
                    break;
                case 8:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    strokes.Add(GenerateDashedLineStrokeCollection(iniP, endP));
                    PreviewMultiStroke(strokes);
                    break;
                case 18:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    strokes.Add(GenerateDotLineStrokeCollection(iniP, endP));
                    PreviewMultiStroke(strokes);
                    break;
                case 2:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    double w = 30, h = 10;
                    double theta = Math.Atan2(iniP.Y - endP.Y, iniP.X - endP.X);
                    double sint = Math.Sin(theta);
                    double cost = Math.Cos(theta);

                    pointList = new List<Point>
                    {
                        new Point(iniP.X, iniP.Y),
                        new Point(endP.X , endP.Y),
                        new Point(endP.X + (w * cost - h * sint), endP.Y + (w * sint + h * cost)),
                        new Point(endP.X,endP.Y),
                        new Point(endP.X + (w * cost + h * sint), endP.Y - (h * cost - w * sint))
                    };
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    PreviewSingleStroke(stroke);

                    break;
                case 15:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    double d = GetDistance(iniP, endP);
                    if (d == 0) return;
                    double sinTheta = (iniP.Y - endP.Y) / d;
                    double cosTheta = (endP.X - iniP.X) / d;
                    double tanTheta = Math.Abs(sinTheta / cosTheta);
                    double x = 25;
                    if (Math.Abs(tanTheta) < 1.0 / 12)
                    {
                        sinTheta = 0;
                        cosTheta = 1;
                        endP.Y = iniP.Y;
                    }
                    if (tanTheta < 0.63 && tanTheta > 0.52) //30
                    {
                        sinTheta = sinTheta / Math.Abs(sinTheta) * 0.5;
                        cosTheta = cosTheta / Math.Abs(cosTheta) * 0.866;
                        endP.Y = iniP.Y - d * sinTheta;
                        endP.X = iniP.X + d * cosTheta;
                    }
                    if (tanTheta < 1.08 && tanTheta > 0.92) //45
                    {
                        sinTheta = sinTheta / Math.Abs(sinTheta) * 0.707;
                        cosTheta = cosTheta / Math.Abs(cosTheta) * 0.707;
                        endP.Y = iniP.Y - d * sinTheta;
                        endP.X = iniP.X + d * cosTheta;
                    }
                    if (tanTheta < 1.95 && tanTheta > 1.63) //60
                    {
                        sinTheta = sinTheta / Math.Abs(sinTheta) * 0.866;
                        cosTheta = cosTheta / Math.Abs(cosTheta) * 0.5;
                        endP.Y = iniP.Y - d * sinTheta;
                        endP.X = iniP.X + d * cosTheta;
                    }
                    if (Math.Abs(cosTheta / sinTheta) < 1.0 / 12)
                    {
                        endP.X = iniP.X;
                        sinTheta = 1;
                        cosTheta = 0;
                    }
                    strokes.Add(GenerateLineStroke(new Point(iniP.X - 3 * x * sinTheta, iniP.Y - 3 * x * cosTheta), new Point(endP.X - 3 * x * sinTheta, endP.Y - 3 * x * cosTheta)));
                    strokes.Add(GenerateLineStroke(new Point(iniP.X - x * sinTheta, iniP.Y - x * cosTheta), new Point(endP.X - x * sinTheta, endP.Y - x * cosTheta)));
                    strokes.Add(GenerateLineStroke(new Point(iniP.X + x * sinTheta, iniP.Y + x * cosTheta), new Point(endP.X + x * sinTheta, endP.Y + x * cosTheta)));
                    strokes.Add(GenerateLineStroke(new Point(iniP.X + 3 * x * sinTheta, iniP.Y + 3 * x * cosTheta), new Point(endP.X + 3 * x * sinTheta, endP.Y + 3 * x * cosTheta)));
                    PreviewMultiStroke(strokes);

                    break;
                case 11:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    strokes.Add(GenerateArrowLineStroke(new Point(2 * iniP.X - (endP.X - 20), iniP.Y), new Point(endP.X, iniP.Y)));
                    strokes.Add(GenerateArrowLineStroke(new Point(iniP.X, 2 * iniP.Y - (endP.Y + 20)), new Point(iniP.X, endP.Y)));
                    PreviewMultiStroke(strokes);

                    break;
                case 12:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    if (Math.Abs(iniP.X - endP.X) < 0.01) return;
                    strokes.Add(GenerateArrowLineStroke(new Point(iniP.X + (iniP.X - endP.X) / Math.Abs(iniP.X - endP.X) * 25, iniP.Y), new Point(endP.X, iniP.Y)));
                    strokes.Add(GenerateArrowLineStroke(new Point(iniP.X, 2 * iniP.Y - (endP.Y + 20)), new Point(iniP.X, endP.Y)));
                    PreviewMultiStroke(strokes);

                    break;
                case 13:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    if (Math.Abs(iniP.Y - endP.Y) < 0.01) return;
                    strokes.Add(GenerateArrowLineStroke(new Point(2 * iniP.X - (endP.X - 20), iniP.Y), new Point(endP.X, iniP.Y)));
                    strokes.Add(GenerateArrowLineStroke(new Point(iniP.X, iniP.Y + (iniP.Y - endP.Y) / Math.Abs(iniP.Y - endP.Y) * 25), new Point(iniP.X, endP.Y)));
                    PreviewMultiStroke(strokes);

                    break;
                case 14:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    if (Math.Abs(iniP.X - endP.X) < 0.01 || Math.Abs(iniP.Y - endP.Y) < 0.01) return;
                    strokes.Add(GenerateArrowLineStroke(new Point(iniP.X + (iniP.X - endP.X) / Math.Abs(iniP.X - endP.X) * 25, iniP.Y), new Point(endP.X, iniP.Y)));
                    strokes.Add(GenerateArrowLineStroke(new Point(iniP.X, iniP.Y + (iniP.Y - endP.Y) / Math.Abs(iniP.Y - endP.Y) * 25), new Point(iniP.X, endP.Y)));
                    PreviewMultiStroke(strokes);

                    break;
                case 17:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    strokes.Add(GenerateArrowLineStroke(new Point(iniP.X, iniP.Y), new Point(iniP.X + Math.Abs(endP.X - iniP.X), iniP.Y)));
                    strokes.Add(GenerateArrowLineStroke(new Point(iniP.X, iniP.Y), new Point(iniP.X, iniP.Y - Math.Abs(endP.Y - iniP.Y))));
                    d = (Math.Abs(iniP.X - endP.X) + Math.Abs(iniP.Y - endP.Y)) / 2;
                    strokes.Add(GenerateArrowLineStroke(new Point(iniP.X, iniP.Y), new Point(iniP.X - d / 1.76, iniP.Y + d / 1.76)));
                    PreviewMultiStroke(strokes);

                    break;
                case 3:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    pointList = new List<System.Windows.Point>{
                        new System.Windows.Point(iniP.X, iniP.Y),
                        new System.Windows.Point(iniP.X, endP.Y),
                        new System.Windows.Point(endP.X, endP.Y),
                        new System.Windows.Point(endP.X, iniP.Y),
                        new System.Windows.Point(iniP.X, iniP.Y)
                    };
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    PreviewSingleStroke(stroke);

                    break;
                case 19:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    double a = iniP.X - endP.X;
                    double b = iniP.Y - endP.Y;
                    pointList = new List<System.Windows.Point>{
                        new System.Windows.Point(iniP.X - a, iniP.Y - b),
                        new System.Windows.Point(iniP.X - a, iniP.Y + b),
                        new System.Windows.Point(iniP.X + a, iniP.Y + b),
                        new System.Windows.Point(iniP.X + a, iniP.Y - b),
                        new System.Windows.Point(iniP.X - a, iniP.Y - b)
                    };
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    PreviewSingleStroke(stroke);

                    break;
                case 4:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    pointList = GenerateEllipseGeometry(iniP, endP);
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    PreviewSingleStroke(stroke);

                    break;
                case 5:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    double R = GetDistance(iniP, endP);
                    pointList = GenerateEllipseGeometry(new Point(iniP.X - R, iniP.Y - R), new Point(iniP.X + R, iniP.Y + R));
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    PreviewSingleStroke(stroke);

                    break;
                case 16:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    double halfA = endP.X - iniP.X;
                    double halfB = endP.Y - iniP.Y;
                    pointList = GenerateEllipseGeometry(new Point(iniP.X - halfA, iniP.Y - halfB), new Point(iniP.X + halfA, iniP.Y + halfB));
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    PreviewSingleStroke(stroke);

                    break;
                case 23:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    a = Math.Abs(endP.X - iniP.X);
                    b = Math.Abs(endP.Y - iniP.Y);
                    pointList = GenerateEllipseGeometry(new Point(iniP.X - a, iniP.Y - b), new Point(iniP.X + a, iniP.Y + b));
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke);
                    double c = Math.Sqrt(Math.Abs(a * a - b * b));
                    StylusPoint stylusPoint;
                    if (a > b)
                    {
                        stylusPoint = new StylusPoint(iniP.X + c, iniP.Y, (float)1.0);
                        point = new StylusPointCollection();
                        point.Add(stylusPoint);
                        stroke = new Stroke(point)
                        {
                            DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                        };
                        strokes.Add(stroke.Clone());
                        stylusPoint = new StylusPoint(iniP.X - c, iniP.Y, (float)1.0);
                        point = new StylusPointCollection();
                        point.Add(stylusPoint);
                        stroke = new Stroke(point)
                        {
                            DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                        };
                        strokes.Add(stroke.Clone());
                    }
                    else if (a < b)
                    {
                        stylusPoint = new StylusPoint(iniP.X, iniP.Y - c, (float)1.0);
                        point = new StylusPointCollection();
                        point.Add(stylusPoint);
                        stroke = new Stroke(point)
                        {
                            DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                        };
                        strokes.Add(stroke.Clone());
                        stylusPoint = new StylusPoint(iniP.X, iniP.Y + c, (float)1.0);
                        point = new StylusPointCollection();
                        point.Add(stylusPoint);
                        stroke = new Stroke(point)
                        {
                            DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                        };
                        strokes.Add(stroke.Clone());
                    }
                    PreviewMultiStroke(strokes);

                    break;
                case 10:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    R = GetDistance(iniP, endP);
                    strokes = GenerateDashedLineEllipseStrokeCollection(new Point(iniP.X - R, iniP.Y - R), new Point(iniP.X + R, iniP.Y + R));
                    PreviewMultiStroke(strokes);

                    break;
                case 24:
                case 25:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    //双曲线 x^2/a^2 - y^2/b^2 = 1
                    if (Math.Abs(iniP.X - endP.X) < 0.01 || Math.Abs(iniP.Y - endP.Y) < 0.01) return;
                    var pointList2 = new List<Point>();
                    var pointList3 = new List<Point>();
                    var pointList4 = new List<Point>();
                    if (drawMultiStepShapeCurrentStep == 0)
                    {
                        double k = Math.Abs((endP.Y - iniP.Y) / (endP.X - iniP.X));
                        strokes.Add(GenerateDashedLineStrokeCollection(new Point(2 * iniP.X - endP.X, 2 * iniP.Y - endP.Y), endP));
                        strokes.Add(GenerateDashedLineStrokeCollection(new Point(2 * iniP.X - endP.X, endP.Y), new Point(endP.X, 2 * iniP.Y - endP.Y)));
                        drawMultiStepShapeSpecialParameter3 = k;
                        drawMultiStepShapeSpecialStrokeCollection = strokes;
                    }
                    else
                    {
                        double k = drawMultiStepShapeSpecialParameter3;
                        // 防御：k 未设置（中心点击后未拖渐近线）时用默认值，避免除零产生 NaN
                        if (k <= 0.0) k = 1.0;
                        bool isHyperbolaFocalPointOnXAxis = Math.Abs((endP.Y - iniP.Y) / (endP.X - iniP.X)) < k;
                        if (isHyperbolaFocalPointOnXAxis)
                        { // 焦点在 x 轴上
                            a = Math.Sqrt(Math.Abs((endP.X - iniP.X) * (endP.X - iniP.X) - (endP.Y - iniP.Y) * (endP.Y - iniP.Y) / (k * k)));
                            b = a * k;
                            pointList = new List<Point>();
                            for (double i = a; i <= Math.Abs(endP.X - iniP.X); i += 0.5)
                            {
                                double rY = Math.Sqrt(Math.Abs(k * k * i * i - b * b));
                                pointList.Add(new Point(iniP.X + i, iniP.Y - rY));
                                pointList2.Add(new Point(iniP.X + i, iniP.Y + rY));
                                pointList3.Add(new Point(iniP.X - i, iniP.Y - rY));
                                pointList4.Add(new Point(iniP.X - i, iniP.Y + rY));
                            }
                        }
                        else
                        { // 焦点在 y 轴上
                            a = Math.Sqrt(Math.Abs((endP.Y - iniP.Y) * (endP.Y - iniP.Y) - (endP.X - iniP.X) * (endP.X - iniP.X) * (k * k)));
                            b = a / k;
                            pointList = new List<Point>();
                            for (double i = a; i <= Math.Abs(endP.Y - iniP.Y); i += 0.5)
                            {
                                double rX = Math.Sqrt(Math.Abs(i * i / k / k - b * b));
                                pointList.Add(new Point(iniP.X - rX, iniP.Y + i));
                                pointList2.Add(new Point(iniP.X + rX, iniP.Y + i));
                                pointList3.Add(new Point(iniP.X - rX, iniP.Y - i));
                                pointList4.Add(new Point(iniP.X + rX, iniP.Y - i));
                            }
                        }
                        try
                        {
                            point = new StylusPointCollection(pointList);
                            stroke = new Stroke(point) { DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone() };
                            strokes.Add(stroke.Clone());
                            point = new StylusPointCollection(pointList2);
                            stroke = new Stroke(point) { DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone() };
                            strokes.Add(stroke.Clone());
                            point = new StylusPointCollection(pointList3);
                            stroke = new Stroke(point) { DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone() };
                            strokes.Add(stroke.Clone());
                            point = new StylusPointCollection(pointList4);
                            stroke = new Stroke(point) { DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone() };
                            strokes.Add(stroke.Clone());
                            if (drawingShapeMode == 25)
                            {
                                c = Math.Sqrt(a * a + b * b);
                                stylusPoint = isHyperbolaFocalPointOnXAxis ? new StylusPoint(iniP.X + c, iniP.Y, (float)1.0) : new StylusPoint(iniP.X, iniP.Y + c, (float)1.0);
                                point = new StylusPointCollection();
                                point.Add(stylusPoint);
                                stroke = new Stroke(point) { DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone() };
                                strokes.Add(stroke.Clone());
                                stylusPoint = isHyperbolaFocalPointOnXAxis ? new StylusPoint(iniP.X - c, iniP.Y, (float)1.0) : new StylusPoint(iniP.X, iniP.Y - c, (float)1.0);
                                point = new StylusPointCollection();
                                point.Add(stylusPoint);
                                stroke = new Stroke(point) { DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone() };
                                strokes.Add(stroke.Clone());
                            }
                        }
                        catch
                        {
                            return;
                        }
                    }
                    try
                    {
                        inkCanvas.Strokes.Remove(lastTempStrokeCollection);
                    }
                    catch { }
                    // 第二步首次移动时，lastTempStrokeCollection 与渐近线笔画为同一对象，
                    // 需要将渐近线重新添加到画布，以便后续 MouseUp 能正确移除
                    if (drawMultiStepShapeCurrentStep == 1
                        && lastTempStrokeCollection == drawMultiStepShapeSpecialStrokeCollection
                        && drawMultiStepShapeSpecialStrokeCollection != null)
                    {
                        inkCanvas.Strokes.Add(drawMultiStepShapeSpecialStrokeCollection);
                    }
                    lastTempStrokeCollection = strokes;
                    inkCanvas.Strokes.Add(strokes);

                    break;
                case 20:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    if (Math.Abs(iniP.X - endP.X) < 0.01 || Math.Abs(iniP.Y - endP.Y) < 0.01) return;
                    a = (iniP.Y - endP.Y) / ((iniP.X - endP.X) * (iniP.X - endP.X));
                    pointList = new List<Point>();
                    pointList2 = new List<Point>();
                    for (double i = 0.0; i <= Math.Abs(endP.X - iniP.X); i += 0.5)
                    {
                        pointList.Add(new Point(iniP.X + i, iniP.Y - a * i * i));
                        pointList2.Add(new Point(iniP.X - i, iniP.Y - a * i * i));
                    }
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    point = new StylusPointCollection(pointList2);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    PreviewMultiStroke(strokes);

                    break;
                case 21:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    if (Math.Abs(iniP.X - endP.X) < 0.01 || Math.Abs(iniP.Y - endP.Y) < 0.01) return;
                    a = (iniP.X - endP.X) / ((iniP.Y - endP.Y) * (iniP.Y - endP.Y));
                    pointList = new List<Point>();
                    pointList2 = new List<Point>();
                    for (double i = 0.0; i <= Math.Abs(endP.Y - iniP.Y); i += 0.5)
                    {
                        pointList.Add(new Point(iniP.X - a * i * i, iniP.Y + i));
                        pointList2.Add(new Point(iniP.X - a * i * i, iniP.Y - i));
                    }
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    point = new StylusPointCollection(pointList2);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    PreviewMultiStroke(strokes);

                    break;
                case 22:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    if (Math.Abs(iniP.X - endP.X) < 0.01 || Math.Abs(iniP.Y - endP.Y) < 0.01) return;
                    double p = (iniP.Y - endP.Y) * (iniP.Y - endP.Y) / (2 * (iniP.X - endP.X));
                    a = 0.5 / p;
                    pointList = new List<Point>();
                    pointList2 = new List<Point>();
                    for (double i = 0.0; i <= Math.Abs(endP.Y - iniP.Y); i += 0.5)
                    {
                        pointList.Add(new Point(iniP.X - a * i * i, iniP.Y + i));
                        pointList2.Add(new Point(iniP.X - a * i * i, iniP.Y - i));
                    }
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    point = new StylusPointCollection(pointList2);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    stylusPoint = new StylusPoint(iniP.X - p / 2, iniP.Y, (float)1.0);
                    point = new StylusPointCollection();
                    point.Add(stylusPoint);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    PreviewMultiStroke(strokes);

                    break;
                case 6:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    newIniP = iniP;
                    if (iniP.Y > endP.Y)
                    {
                        newIniP = new Point(iniP.X, endP.Y);
                        endP = new Point(endP.X, iniP.Y);
                    }
                    double topA = Math.Abs(newIniP.X - endP.X);
                    double topB = topA / 2.646;
                    pointList = GenerateEllipseGeometry(new Point(newIniP.X, newIniP.Y - topB / 2), new Point(endP.X, newIniP.Y + topB / 2));
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    pointList = GenerateEllipseGeometry(new Point(newIniP.X, endP.Y - topB / 2), new Point(endP.X, endP.Y + topB / 2), false, true);
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    strokes.Add(GenerateDashedLineEllipseStrokeCollection(new Point(newIniP.X, endP.Y - topB / 2), new Point(endP.X, endP.Y + topB / 2), true, false));
                    pointList = new List<System.Windows.Point>{
                        new System.Windows.Point(newIniP.X, newIniP.Y),
                        new System.Windows.Point(newIniP.X, endP.Y)
                    };
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    pointList = new List<System.Windows.Point>{
                        new System.Windows.Point(endP.X, newIniP.Y),
                        new System.Windows.Point(endP.X, endP.Y)
                    };
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    PreviewMultiStroke(strokes);

                    break;
                case 7:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    if (iniP.Y > endP.Y)
                    {
                        newIniP = new Point(iniP.X, endP.Y);
                        endP = new Point(endP.X, iniP.Y);
                    }
                    double bottomA = Math.Abs(newIniP.X - endP.X);
                    double bottomB = bottomA / 2.646;
                    pointList = GenerateEllipseGeometry(new Point(newIniP.X, endP.Y - bottomB / 2), new Point(endP.X, endP.Y + bottomB / 2), false, true);
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    strokes.Add(GenerateDashedLineEllipseStrokeCollection(new Point(newIniP.X, endP.Y - bottomB / 2), new Point(endP.X, endP.Y + bottomB / 2), true, false));
                    pointList = new List<System.Windows.Point>{
                        new System.Windows.Point((newIniP.X + endP.X) / 2, newIniP.Y),
                        new System.Windows.Point(newIniP.X, endP.Y)
                    };
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    pointList = new List<System.Windows.Point>{
                        new System.Windows.Point((newIniP.X + endP.X) / 2, newIniP.Y),
                        new System.Windows.Point(endP.X, endP.Y)
                    };
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                    PreviewMultiStroke(strokes);

                    break;
                case 9:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    if (isFirstTouchCuboid)
                    {
                        //分开画线条方便后期单独擦除某一条棱
                        strokes.Add(GenerateLineStroke(new Point(iniP.X, iniP.Y), new Point(iniP.X, endP.Y)));
                        strokes.Add(GenerateLineStroke(new Point(iniP.X, endP.Y), new Point(endP.X, endP.Y)));
                        strokes.Add(GenerateLineStroke(new Point(endP.X, endP.Y), new Point(endP.X, iniP.Y)));
                        strokes.Add(GenerateLineStroke(new Point(iniP.X, iniP.Y), new Point(endP.X, iniP.Y)));
                        PreviewMultiStroke(strokes);
                        CuboidFrontRectIniP = iniP;
                        CuboidFrontRectEndP = endP;
                    }
                    else
                    {
                        d = CuboidFrontRectIniP.Y - endP.Y;
                        if (d < 0) d = -d; //就是懒不想做反向的，不要让我去做，想做自己做好之后 Pull Request
                        a = CuboidFrontRectEndP.X - CuboidFrontRectIniP.X; //正面矩形长
                        b = CuboidFrontRectEndP.Y - CuboidFrontRectIniP.Y; //正面矩形宽

                        Point newLineIniP = new Point(CuboidFrontRectIniP.X + d, CuboidFrontRectIniP.Y - d);
                        Point newLineEndP = new Point(CuboidFrontRectEndP.X + d, CuboidFrontRectIniP.Y - d);
                        pointList = new List<System.Windows.Point> { newLineIniP, newLineEndP };
                        point = new StylusPointCollection(pointList);
                        stroke = new Stroke(point) { DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone() };
                        strokes.Add(stroke.Clone());
                        newLineIniP = new Point(CuboidFrontRectIniP.X + d, CuboidFrontRectEndP.Y - d);
                        newLineEndP = new Point(CuboidFrontRectEndP.X + d, CuboidFrontRectEndP.Y - d);
                        strokes.Add(GenerateDashedLineStrokeCollection(newLineIniP, newLineEndP));
                        newLineIniP = new Point(CuboidFrontRectIniP.X, CuboidFrontRectIniP.Y);
                        newLineEndP = new Point(CuboidFrontRectIniP.X + d, CuboidFrontRectIniP.Y - d);
                        pointList = new List<System.Windows.Point> { newLineIniP, newLineEndP };
                        point = new StylusPointCollection(pointList);
                        stroke = new Stroke(point) { DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone() };
                        strokes.Add(stroke.Clone());
                        newLineIniP = new Point(CuboidFrontRectEndP.X, CuboidFrontRectIniP.Y);
                        newLineEndP = new Point(CuboidFrontRectEndP.X + d, CuboidFrontRectIniP.Y - d);
                        pointList = new List<System.Windows.Point> { newLineIniP, newLineEndP };
                        point = new StylusPointCollection(pointList);
                        stroke = new Stroke(point) { DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone() };
                        strokes.Add(stroke.Clone());
                        newLineIniP = new Point(CuboidFrontRectIniP.X, CuboidFrontRectEndP.Y);
                        newLineEndP = new Point(CuboidFrontRectIniP.X + d, CuboidFrontRectEndP.Y - d);
                        strokes.Add(GenerateDashedLineStrokeCollection(newLineIniP, newLineEndP));
                        newLineIniP = new Point(CuboidFrontRectEndP.X, CuboidFrontRectEndP.Y);
                        newLineEndP = new Point(CuboidFrontRectEndP.X + d, CuboidFrontRectEndP.Y - d);
                        pointList = new List<System.Windows.Point> { newLineIniP, newLineEndP };
                        point = new StylusPointCollection(pointList);
                        stroke = new Stroke(point) { DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone() };
                        strokes.Add(stroke.Clone());
                        newLineIniP = new Point(CuboidFrontRectIniP.X + d, CuboidFrontRectIniP.Y - d);
                        newLineEndP = new Point(CuboidFrontRectIniP.X + d, CuboidFrontRectEndP.Y - d);
                        strokes.Add(GenerateDashedLineStrokeCollection(newLineIniP, newLineEndP));
                        newLineIniP = new Point(CuboidFrontRectEndP.X + d, CuboidFrontRectIniP.Y - d);
                        newLineEndP = new Point(CuboidFrontRectEndP.X + d, CuboidFrontRectEndP.Y - d);
                        pointList = new List<System.Windows.Point> { newLineIniP, newLineEndP };
                        point = new StylusPointCollection(pointList);
                        stroke = new Stroke(point) { DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone() };
                        strokes.Add(stroke.Clone());

                        PreviewMultiStroke(strokes);
                    }

                    break;
                case 26:
                    _currentCommitType = CommitReason.ShapeDrawing;
                    if (isFirstTouchTetrahedron)
                    {
                        // 第一步：画底部三角形（底边水平，顶点居中向上）
                        // 分开画三条边方便后期单独擦除
                        Point triBottomLeft = new Point(Math.Min(iniP.X, endP.X), Math.Max(iniP.Y, endP.Y));
                        Point triBottomRight = new Point(Math.Max(iniP.X, endP.X), Math.Max(iniP.Y, endP.Y));
                        Point triTop = new Point((triBottomLeft.X + triBottomRight.X) / 2, Math.Min(iniP.Y, endP.Y));
                        strokes.Add(GenerateLineStroke(triBottomLeft, triBottomRight));
                        strokes.Add(GenerateLineStroke(triBottomLeft, triTop));
                        strokes.Add(GenerateLineStroke(triBottomRight, triTop));
                        PreviewMultiStroke(strokes);
                        TetrahedronFrontTriangleIniP = triBottomLeft;
                        TetrahedronFrontTriangleEndP = triBottomRight;
                        TetrahedronFrontTriangleTopP = triTop;
                    }
                    else
                    {
                        // 第二步：根据鼠标位置确定顶部顶点（顶点跟随鼠标）
                        Point baseBottomLeft = TetrahedronFrontTriangleIniP;
                        Point baseBottomRight = TetrahedronFrontTriangleEndP;
                        Point baseTop = TetrahedronFrontTriangleTopP;
                        Point apex = endP;

                        StrokeCollection edgeStrokes = new StrokeCollection();
                        edgeStrokes.Add(GenerateLineStroke(baseBottomLeft, apex));
                        edgeStrokes.Add(GenerateLineStroke(baseBottomRight, apex));
                        edgeStrokes.Add(GenerateLineStroke(baseTop, apex));

                        try
                        {
                            if (TetrahedronEdgeStrokeCollection != null)
                            {
                                inkCanvas.Strokes.Remove(TetrahedronEdgeStrokeCollection);
                            }
                        }
                        catch { }

                        TetrahedronEdgeStrokeCollection = edgeStrokes;
                        inkCanvas.Strokes.Add(edgeStrokes);
                    }

                    break;
            }
        }

        bool isFirstTouchCuboid = true;
        Point CuboidFrontRectIniP = new Point();
        Point CuboidFrontRectEndP = new Point();

        bool isFirstTouchTetrahedron = true;
        Point TetrahedronFrontTriangleIniP = new Point();
        Point TetrahedronFrontTriangleEndP = new Point();
        Point TetrahedronFrontTriangleTopP = new Point();
        StrokeCollection TetrahedronStrokeCollection = null;
        StrokeCollection TetrahedronEdgeStrokeCollection = null;

        private void Main_Grid_TouchUp(object sender, TouchEventArgs e)
        {
            try
            {
                inkCanvas_MouseUp(sender, null);
                if (dec.Count == 0)
                {
                    isWaitUntilNextTouchDown = false;
                    // 手指擦除是一次性手势：手指全部抬起后恢复擦除前的工具，
                    // 否则画布会一直停留在橡皮擦模式，之后用笔书写也会变成擦除
                    EndFingerEraserModeIfNeeded();
                    if (BtnPPTSlideShowEnd.Visibility == Visibility.Visible && inkCanvas.EditingMode == InkCanvasEditingMode.GestureOnly
                        && !PluginInkPreviewSuppressed)
                    {
                        inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                        inkCanvas.Opacity = 1;
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Main_Grid_TouchUp error | " + ex, LogHelper.LogType.Error);
            }
        }
        Stroke lastTempStroke = null;
        StrokeCollection lastTempStrokeCollection = new StrokeCollection();
        bool isWaitUntilNextTouchDown = false;

        /// <summary>
        /// 预览单笔图形。每帧先移除上一个预览笔画，再添加新生成的笔画，
        /// 保证 InkCanvas 正确重建/重绘预览视觉（原地改 StylusPoints 不会刷新已显示笔画）。
        /// </summary>
        private void PreviewSingleStroke(Stroke stroke)
        {
            if (stroke == null) return;
            // 复用旧实现：每帧移除上一个预览笔画，再添加新生成的笔画，
            // 确保 InkCanvas 正确重建/重绘该笔画的视觉（原地改 StylusPoints 不会刷新已显示笔画，
            // 导致矩形/椭圆等多点图形拖拽时残影、变成无法识别的形状）。
            try
            {
                inkCanvas.Strokes.Remove(lastTempStroke);
            }
            catch { }

            lastTempStroke = stroke;
            inkCanvas.Strokes.Add(lastTempStroke);
        }

        /// <summary>
        /// 预览多笔图形。每帧先移除上一个预览笔画集合，再添加新生成的集合，
        /// 保证 InkCanvas 正确重建/重绘预览视觉。
        ///
        /// 注意：跨步图形（hyperbola / cuboid / tetrahedron）在步间依赖「移除上一步集合、添加新集合」的语义，
        /// 且其提交逻辑会直接引用 lastTempStrokeCollection，故这些 case 不调用本方法，保留原逻辑。
        /// </summary>
        private void PreviewMultiStroke(StrokeCollection strokes)
        {
            if (strokes == null) return;
            // 复用旧实现：每帧移除上一个预览笔画集合，再添加新生成的集合。
            // 与 PreviewSingleStroke 同理，原地 Clear+Add 无法可靠刷新 InkCanvas 已显示的多笔视觉。
            try
            {
                inkCanvas.Strokes.Remove(lastTempStrokeCollection);
            }
            catch { }

            lastTempStrokeCollection = strokes;
            inkCanvas.Strokes.Add(strokes);
        }

        private List<System.Windows.Point> GenerateEllipseGeometry(System.Windows.Point st, System.Windows.Point ed, bool isDrawTop = true, bool isDrawBottom = true)
        {
            double a = 0.5 * (ed.X - st.X);
            double b = 0.5 * (ed.Y - st.Y);
            List<System.Windows.Point> pointList = new List<System.Windows.Point>();
            if (isDrawTop && isDrawBottom)
            {
                for (double r = 0; r <= 2 * Math.PI; r = r + 0.01)
                {
                    pointList.Add(new System.Windows.Point(0.5 * (st.X + ed.X) + a * Math.Cos(r), 0.5 * (st.Y + ed.Y) + b * Math.Sin(r)));
                }
            }
            else
            {
                if (isDrawBottom)
                {
                    for (double r = 0; r <= Math.PI; r = r + 0.01)
                    {
                        pointList.Add(new System.Windows.Point(0.5 * (st.X + ed.X) + a * Math.Cos(r), 0.5 * (st.Y + ed.Y) + b * Math.Sin(r)));
                    }
                }
                if (isDrawTop)
                {
                    for (double r = Math.PI; r <= 2 * Math.PI; r = r + 0.01)
                    {
                        pointList.Add(new System.Windows.Point(0.5 * (st.X + ed.X) + a * Math.Cos(r), 0.5 * (st.Y + ed.Y) + b * Math.Sin(r)));
                    }
                }
            }
            return pointList;
        }

        private StrokeCollection GenerateDashedLineEllipseStrokeCollection(System.Windows.Point st, System.Windows.Point ed, bool isDrawTop = true, bool isDrawBottom = true)
        {
            double a = 0.5 * (ed.X - st.X);
            double b = 0.5 * (ed.Y - st.Y);
            double step = 0.05;
            List<System.Windows.Point> pointList = new List<System.Windows.Point>();
            StylusPointCollection point;
            Stroke stroke;
            StrokeCollection strokes = new StrokeCollection();
            if (isDrawBottom)
            {
                for (double i = 0.0; i < 1.0; i += step * 1.66)
                {
                    pointList = new List<Point>();
                    for (double r = Math.PI * i; r <= Math.PI * (i + step); r = r + 0.01)
                    {
                        pointList.Add(new System.Windows.Point(0.5 * (st.X + ed.X) + a * Math.Cos(r), 0.5 * (st.Y + ed.Y) + b * Math.Sin(r)));
                    }
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                }
            }
            if (isDrawTop)
            {
                for (double i = 1.0; i < 2.0; i += step * 1.66)
                {
                    pointList = new List<Point>();
                    for (double r = Math.PI * i; r <= Math.PI * (i + step); r = r + 0.01)
                    {
                        pointList.Add(new System.Windows.Point(0.5 * (st.X + ed.X) + a * Math.Cos(r), 0.5 * (st.Y + ed.Y) + b * Math.Sin(r)));
                    }
                    point = new StylusPointCollection(pointList);
                    stroke = new Stroke(point)
                    {
                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                    };
                    strokes.Add(stroke.Clone());
                }
            }
            return strokes;
        }

        private Stroke GenerateLineStroke(System.Windows.Point st, System.Windows.Point ed)
        {
            List<System.Windows.Point> pointList = new List<System.Windows.Point>();
            StylusPointCollection point;
            Stroke stroke;
            pointList = new List<System.Windows.Point>{
                new System.Windows.Point(st.X, st.Y),
                new System.Windows.Point(ed.X, ed.Y)
            };
            point = new StylusPointCollection(pointList);
            stroke = new Stroke(point)
            {
                DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
            };
            return stroke;
        }

        private Stroke GenerateArrowLineStroke(System.Windows.Point st, System.Windows.Point ed)
        {
            List<System.Windows.Point> pointList = new List<System.Windows.Point>();
            StylusPointCollection point;
            Stroke stroke;

            double w = 20, h = 7;
            double theta = Math.Atan2(st.Y - ed.Y, st.X - ed.X);
            double sint = Math.Sin(theta);
            double cost = Math.Cos(theta);

            pointList = new List<Point>
            {
                new Point(st.X, st.Y),
                new Point(ed.X , ed.Y),
                new Point(ed.X + (w * cost - h * sint), ed.Y + (w * sint + h * cost)),
                new Point(ed.X,ed.Y),
                new Point(ed.X + (w * cost + h * sint), ed.Y - (h * cost - w * sint))
            };
            point = new StylusPointCollection(pointList);
            stroke = new Stroke(point)
            {
                DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
            };
            return stroke;
        }

        private StrokeCollection GenerateDashedLineStrokeCollection(System.Windows.Point st, System.Windows.Point ed)
        {
            double step = 5;
            List<System.Windows.Point> pointList = new List<System.Windows.Point>();
            StylusPointCollection point;
            Stroke stroke;
            StrokeCollection strokes = new StrokeCollection();
            double d = GetDistance(st, ed);
            double sinTheta = (ed.Y - st.Y) / d;
            double cosTheta = (ed.X - st.X) / d;
            for (double i = 0.0; i < d; i += step * 2.76)
            {
                pointList = new List<System.Windows.Point>{
                    new System.Windows.Point(st.X + i * cosTheta, st.Y + i * sinTheta),
                    new System.Windows.Point(st.X + Math.Min(i + step, d) * cosTheta, st.Y + Math.Min(i + step, d) * sinTheta)
                };
                point = new StylusPointCollection(pointList);
                stroke = new Stroke(point)
                {
                    DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                };
                strokes.Add(stroke.Clone());
            }
            return strokes;
        }

        private StrokeCollection GenerateDotLineStrokeCollection(System.Windows.Point st, System.Windows.Point ed)
        {
            double step = 3;
            List<System.Windows.Point> pointList = new List<System.Windows.Point>();
            StylusPointCollection point;
            Stroke stroke;
            StrokeCollection strokes = new StrokeCollection();
            double d = GetDistance(st, ed);
            double sinTheta = (ed.Y - st.Y) / d;
            double cosTheta = (ed.X - st.X) / d;
            for (double i = 0.0; i < d; i += step * 2.76)
            {
                var stylusPoint = new StylusPoint(st.X + i * cosTheta, st.Y + i * sinTheta, (float)0.8);
                point = new StylusPointCollection();
                point.Add(stylusPoint);
                stroke = new Stroke(point)
                {
                    DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                };
                strokes.Add(stroke.Clone());
            }
            return strokes;
        }

        bool isMouseDown = false;
        // 本次按下后是否发生过多点移动：用于区分"空点击"与"拖拽"。
        // 双曲线等多步图形工具靠它避免"第二步空点击直接取消工具"（用户反馈：只有确定中心，
        // 拖动范围永远不显示，一点就取消）。
        bool isMouseDraggedSinceDown = false;

        private void inkCanvas_MouseDown(object sender, MouseButtonEventArgs e)
        {
            // 弧形控制点的「按下=确认曲线」统一由窗口级 Preview 处理
            // （MW_ArcHandles.cs 的 Window_PreviewMouseDown_ArcHandles）：
            // 窗口级是隧道的第一站，一定先于这里的冒泡处理触发，
            // 控制点那时已经被收起（_arcEdit 变为 null），这里不必再重复处理。
            try
            {
                UpdateInputActivityTimestamp();
                // 与真手写笔落笔同一套兜底：触摸/双指手势流程会把 EditingMode 临时置为 None，
                // 若残留未恢复，鼠标落笔同样会被完全忽略——表现为"写了一笔没反应、下一笔又正常"。
                EnsurePenInkModeAvailable();
                isMouseDown = true;
                isMouseDraggedSinceDown = false;
                // 顿笔拉直：鼠标路径会话入口（笔提升的鼠标事件在内部跳过，由 Stylus 会话接管）
                HandleMouseStraightenDown(e);
                if (NeedUpdateIniP())
                {
                    iniP = e.GetPosition(inkCanvas);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("inkCanvas_MouseDown error | " + ex, LogHelper.LogType.Error);
            }
        }

        private void inkCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            try
            {
                // 顿笔拉直：鼠标路径会话更新（内部自判左键按下，无需 isMouseDown 前置）
                HandleMouseStraightenMove(e);
                if (isMouseDown)
                {
                    isMouseDraggedSinceDown = true;
                    MouseTouchMove(e.GetPosition(inkCanvas));
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("inkCanvas_MouseMove error | " + ex, LogHelper.LogType.Error);
            }
        }

        private void inkCanvas_MouseUp(object sender, MouseButtonEventArgs e)
        {
            try
            {
                UpdateInputActivityTimestamp();
                // 顿笔拉直收尾独立兜底：若此处抛异常被外层 catch 吞掉，
                // 后面的双曲线渐近线询问（Ask）会被静默跳过，表现为"询问窗口有时不出现"
                try { HandleMouseStraightenUp(e); }
                catch { }
                if (drawingShapeMode == 5)
            {
                // 复杂图形绘制被打断时 lastTempStroke 可能为空或只有 1 个点；
                // 旧代码直接索引 [0]/[Count/2] 会抛异常并跳过后面整段预览清理与历史提交。
                if (lastTempStroke != null && lastTempStroke.StylusPoints.Count >= 2)
                {
                    Circle circle = new Circle(new Point(), 0, lastTempStroke);
                    int mid = circle.Stroke.StylusPoints.Count / 2;
                    circle.R = GetDistance(circle.Stroke.StylusPoints[0].ToPoint(), circle.Stroke.StylusPoints[mid].ToPoint()) / 2;
                    circle.Centroid = new Point((circle.Stroke.StylusPoints[0].X + circle.Stroke.StylusPoints[mid].X) / 2,
                                                (circle.Stroke.StylusPoints[0].Y + circle.Stroke.StylusPoints[mid].Y) / 2);
                    circles.Add(circle);
                    if (lastIsInMultiTouchMode)
                    {
                        ToggleSwitchEnableMultiTouchMode.IsOn = true;
                        lastIsInMultiTouchMode = false;
                    }
                }
            }
            if (drawingShapeMode != 9 && drawingShapeMode != 0 && drawingShapeMode != 24 && drawingShapeMode != 25 && drawingShapeMode != 26)
            {
                if (isLongPressSelected)
                {

                }
                else
                {
                    BtnPen_Click(null, null); //画完一次还原到笔模式

                    // 自动框选刚画完的图形（仅真实拖拽产生的图形，空点击的退化图形不框选）：
                    // 选中后用户可直接拖动/缩放调整（用户需求：插入图片/图形后自动框选）
                    if (isMouseDraggedSinceDown
                        && lastTempStrokeCollection != null && lastTempStrokeCollection.Count > 0)
                    {
                        try
                        {
                            inkCanvas.EditingMode = InkCanvasEditingMode.Select;
                            inkCanvas.Select(lastTempStrokeCollection);
                        }
                        catch { }
                    }

                    if (lastIsInMultiTouchMode)
                    {
                        ToggleSwitchEnableMultiTouchMode.IsOn = true;
                        lastIsInMultiTouchMode = false;
                    }
                }
            }
            if (drawingShapeMode == 9)
            {
                if (isFirstTouchCuboid)
                {
                    if (CuboidStrokeCollection == null) CuboidStrokeCollection = new StrokeCollection();
                    isFirstTouchCuboid = false;
                    Point newIniP = new Point(Math.Min(CuboidFrontRectIniP.X, CuboidFrontRectEndP.X), Math.Min(CuboidFrontRectIniP.Y, CuboidFrontRectEndP.Y));
                    Point newEndP = new Point(Math.Max(CuboidFrontRectIniP.X, CuboidFrontRectEndP.X), Math.Max(CuboidFrontRectIniP.Y, CuboidFrontRectEndP.Y));
                    CuboidFrontRectIniP = newIniP;
                    CuboidFrontRectEndP = newEndP;
                    CuboidStrokeCollection.Add(lastTempStrokeCollection);
                }
                else
                {
                    BtnPen_Click(null, null); //画完还原到笔模式

                    if (lastIsInMultiTouchMode)
                    {
                        ToggleSwitchEnableMultiTouchMode.IsOn = true;
                        lastIsInMultiTouchMode = false;
                    }

                    if (_currentCommitType == CommitReason.ShapeDrawing)
                    {
                        CuboidStrokeCollection.Add(lastTempStrokeCollection);
                        _currentCommitType = CommitReason.UserInput;
                        timeMachine.CommitStrokeUserInputHistory(CuboidStrokeCollection);
                        CuboidStrokeCollection = null;
                    }
                }
            }
            if (drawingShapeMode == 24 || drawingShapeMode == 25)
            {
                if (drawMultiStepShapeCurrentStep == 0)
                {
                    drawMultiStepShapeCurrentStep = 1;
                    // 中心点击后未拖出渐近线（k 未设置）时补一个默认值，
                    // 否则第二步拖动预览会因除零产生 NaN，曲线永远画不出来（"只有中心，没有范围"）
                    if (drawMultiStepShapeSpecialParameter3 <= 0.0)
                    {
                        drawMultiStepShapeSpecialParameter3 = 1.0;
                    }
                }
                else if (!isMouseDraggedSinceDown)
                {
                    // 第二步的"空点击"（按下后未拖动）不结束绘制：保持第二步状态等待拖拽，
                    // 避免误触一次点击就把整个工具取消掉
                }
                else
                {
                    drawMultiStepShapeCurrentStep = 0;
                    // 仅在确实画过渐近线（非空集合）时才询问/移除，避免残留的空集合触发假询问
                    if (drawMultiStepShapeSpecialStrokeCollection != null
                        && drawMultiStepShapeSpecialStrokeCollection.Count > 0)
                    {
                        var opFlag = false;
                        // 询问窗口必须每次都出现：这里独立兜底，不受前面环节异常影响；
                        // 询问失败时按「保留」处理，不误删渐近线
                        try
                        {
                            switch (Settings.Canvas.HyperbolaAsymptoteOption)
                            {
                                case OptionalOperation.Yes:
                                    opFlag = true;
                                    break;
                                case OptionalOperation.No:
                                    opFlag = false;
                                    break;
                                case OptionalOperation.Ask:
                                    opFlag = MessageBoxHelper.Show("是否移除渐近线？", "Ink Canvas", MessageBoxButton.YesNo) !=
                                             MessageBoxResult.Yes;
                                    break;
                            }
                        }
                        catch (Exception ex)
                        {
                            opFlag = true;
                            LogHelper.WriteLogToFile($"渐近线询问窗口异常，按保留处理：{ex.Message}", LogHelper.LogType.Warning);
                        }

                        // 渐近线已在第一次抬笔时作为独立历史记录提交（下方通用提交块）。
                        // 此处不能再把渐近线并入主曲线集合重复提交：同一 StrokeCollection 出现在
                        // 两条记录里，撤销/重做重放时会把渐近线重复加回画布（"渐近线凭空残留/复活"的撤回 BUG）。
                        if (!opFlag)
                        {
                            // 移除渐近线：除了移出画布，还必须把这次移除记入历史——
                            // 否则第一步那条"渐近线"记录在撤销/重做重放时会把渐近线重新画回画布。
                            try
                            {
                                inkCanvas.Strokes.Remove(drawMultiStepShapeSpecialStrokeCollection);
                                timeMachine.CommitStrokeEraseHistory(drawMultiStepShapeSpecialStrokeCollection);
                            }
                            catch (Exception ex)
                            {
                                LogHelper.WriteLogToFile($"移除渐近线失败：{ex.Message}", LogHelper.LogType.Warning);
                            }
                        }
                        // 保留渐近线：无需额外处理，渐近线记录与主曲线记录各自独立、可分别撤销
                        drawMultiStepShapeSpecialStrokeCollection = null;
                    }
                    else
                    {
                        // 复位残留状态，避免影响下一轮绘制
                        drawMultiStepShapeSpecialStrokeCollection = null;
                    }
                    BtnPen_Click(null, null); //画完还原到笔模式

                    if (lastIsInMultiTouchMode)
                    {
                        ToggleSwitchEnableMultiTouchMode.IsOn = true;
                        lastIsInMultiTouchMode = false;
                    }

                }
            }
            if (drawingShapeMode == 26)
            {
                if (isFirstTouchTetrahedron)
                {
                    if (TetrahedronStrokeCollection == null) TetrahedronStrokeCollection = new StrokeCollection();
                    isFirstTouchTetrahedron = false;
                    if (lastTempStrokeCollection != null)
                    {
                        TetrahedronStrokeCollection.Add(lastTempStrokeCollection);
                    }
                }
                else
                {
                    BtnPen_Click(null, null); //画完还原到笔模式

                    if (lastIsInMultiTouchMode)
                    {
                        ToggleSwitchEnableMultiTouchMode.IsOn = true;
                        lastIsInMultiTouchMode = false;
                    }

                    if (_currentCommitType == CommitReason.ShapeDrawing)
                    {
                        if (TetrahedronStrokeCollection == null) TetrahedronStrokeCollection = new StrokeCollection();

                        if (lastTempStrokeCollection != null)
                        {
                            TetrahedronStrokeCollection.Add(lastTempStrokeCollection);
                        }

                        if (TetrahedronEdgeStrokeCollection != null)
                        {
                            TetrahedronStrokeCollection.Add(TetrahedronEdgeStrokeCollection);
                            TetrahedronEdgeStrokeCollection = null;
                        }

                        _currentCommitType = CommitReason.UserInput;
                        timeMachine.CommitStrokeUserInputHistory(TetrahedronStrokeCollection);
                        TetrahedronStrokeCollection = null;
                    }
                }
            }
            // 面积擦补擦：手势结束时按擦除轨迹补一轮命中检测，移除快速滑动漏检的笔迹。
            // 此刻仍处于 EraseByPoint 模式，补擦的移除会并入同一份擦除缓冲与撤销记录。
            try { SweepRemainingStrokesAlongAreaErasePath(); } catch { }

            if (ReplacedStroke != null || AddedStroke != null)
            {
                timeMachine.CommitStrokeEraseHistory(ReplacedStroke, AddedStroke);
                AddedStroke = null;
                ReplacedStroke = null;
            }
            if (_currentCommitType == CommitReason.ShapeDrawing && drawingShapeMode != 9 && drawingShapeMode != 26)
            {
                _currentCommitType = CommitReason.UserInput;
                StrokeCollection collection = null;
                if (lastTempStrokeCollection != null && lastTempStrokeCollection.Count > 0)
                {
                    collection = lastTempStrokeCollection;
                }
                else if (lastTempStroke != null)
                {
                    collection = new StrokeCollection() { lastTempStroke };
                }
                if (collection != null)
                {
                    timeMachine.CommitStrokeUserInputHistory(collection);
                }
            }
            lastTempStroke = null;
            lastTempStrokeCollection = null;
            if (StrokeManipulationHistory?.Count > 0 || ElementsManipulationHistory?.Count > 0)
            {
                timeMachine.CommitStrokeManipulationHistory(StrokeManipulationHistory, ElementsManipulationHistory);
                if(StrokeManipulationHistory?.Count > 0)
                {
                    foreach (var item in StrokeManipulationHistory)
                    {
                        StrokeInitialHistory[item.Key] = item.Value.Item2;
                    }
                    StrokeManipulationHistory = null;
                }
                if (ElementsManipulationHistory?.Count > 0)
                {
                    foreach (var item in ElementsManipulationHistory)
                    {
                        ElementsInitialHistory[item.Key] = item.Value.Item2;
                    }
                    ElementsManipulationHistory = null;
                }
            }
            if (DrawingAttributesHistory.Count > 0)
            {
                timeMachine.CommitStrokeDrawingAttributesHistory(DrawingAttributesHistory);
                DrawingAttributesHistory = new Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>>();
                foreach (var item in DrawingAttributesHistoryFlag)
                {
                    item.Value.Clear();
                }
            }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("inkCanvas_MouseUp error | " + ex, LogHelper.LogType.Error);
            }
            finally
            {
                isMouseDown = false;
            }
        }

        private bool NeedUpdateIniP()
        {
            if (drawingShapeMode == 24 || drawingShapeMode == 25)
            {
                if (drawMultiStepShapeCurrentStep == 1) return false;
            }
            if (drawingShapeMode == 26)
            {
                if (!isFirstTouchTetrahedron) return false;
            }
            return true;
        }
    }
}
