using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Ink_Canvas.Helpers;

namespace Ink_Canvas
{
    public partial class MainWindow : Window
    {
        private bool _isGridPaperEnabled = false;
        private double _gridSpacingX = 30.0; // 水平方格间距
        private double _gridSpacingY = 30.0; // 垂直方格间距
        // 网格类型：0=方格 1=横线 2=四线格（白板画布弹窗内选择，会话级）
        private int _gridPaperType = 0;

        private DispatcherTimer _canvasBtnLongPressTimer;
        private bool _isCanvasBtnTouchActive = false;
        private bool _canvasBtnLongPressFired = false;
        private Point _canvasBtnTouchPoint;
        private const int LongPressDurationMs = 500; // 长按阈值（毫秒）

        /// <summary>
        /// 画布按钮右键 - 呼出「画布」弹窗。行为与轻点完全一致：
        /// 该按钮不再负责切换白板/黑板，白/黑已收敛为弹窗里的两个预设底色。
        /// </summary>
        private void BoardCanvasBtn_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            ToggleCanvasSettingsPopup();
            e.Handled = true; // 阻止事件继续传播，避免触发其他事件
        }

        /// <summary>
        /// 「画布」弹窗的统一开关入口。轻点、右键、长按三条路径都收敛到这里，
        /// 避免三处各写一遍显隐逻辑后行为分叉。
        /// </summary>
        private void ToggleCanvasSettingsPopup()
        {
            try
            {
                if (BoardGridPaperBorder == null) return;

                if (BoardGridPaperBorder.Visibility == Visibility.Visible)
                {
                    AnimationsHelper.HideWithSlideAndFade(BoardGridPaperBorder);
                }
                else
                {
                    // 展开前刷新色板选中态：底色可能刚被插件改动过（如启动时应用了存盘色）
                    UpdateCanvasBackgroundSwatches();
                    EnsureCanvasPopupSized();
                    AnimationsHelper.ShowWithSlideFromBottomAndFade(BoardGridPaperBorder);
                }
            }
            catch (Exception ex)
            {
                Helpers.LogHelper.WriteLogToFile("切换画布弹窗失败 | " + ex.Message, Helpers.LogHelper.LogType.Warning);
            }
        }

        /// <summary>
        /// 让「画布」弹窗按内容自适应高度：先在隐藏态测量内容高度，再把高度与上边距固定下来，
        /// 保证弹窗底边始终贴在工具条上方 4px。原先固定 Height=250 会截断下方内容（间距滑条不可见）。
        /// </summary>
        private void EnsureCanvasPopupSized()
        {
            FrameworkElement popup = BoardGridPaperBorder;
            if (popup == null) return;

            // Collapsed 状态下 Measure 恒为 0，测量时必须先切到 Hidden（参与布局但不显示）
            popup.Visibility = Visibility.Hidden;
            popup.Height = double.NaN;
            popup.Measure(new Size(popup.Width > 0 ? popup.Width : 252, double.PositiveInfinity));

            // 以内容面板的测量结果为准（Border 自身在同一帧内可能仍返回旧的约束结果），
            // 加上上下各 1px 边框，得到弹窗最终高度
            var child = (popup as Border)?.Child as FrameworkElement;
            child?.Measure(new Size(popup.Width > 0 ? popup.Width : 252, double.PositiveInfinity));
            double contentHeight = child != null ? child.DesiredSize.Height : 0;
            double height = contentHeight > 0
                ? Math.Ceiling(contentHeight) + 2
                : Math.Ceiling(popup.DesiredSize.Height);
            if (height > 0)
            {
                var margin = popup.Margin;
                popup.Height = height;
                // 上边距取负值把弹窗整体抬到工具条上方，底边固定留 4px 间隙
                popup.Margin = new Thickness(margin.Left, -(height + 4), margin.Right, 0);
            }
            popup.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// 画布按钮触摸按下事件 - 启动长按计时器
        /// </summary>
        private void BoardCanvasBtn_PreviewTouchDown(object sender, TouchEventArgs e)
        {
            if (BoardGridPaperBorder == null) return;

            _isCanvasBtnTouchActive = true;
            _canvasBtnLongPressFired = false;
            _canvasBtnTouchPoint = e.GetTouchPoint(null).Position;

            _canvasBtnLongPressTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(LongPressDurationMs)
            };
            _canvasBtnLongPressTimer.Tick += CanvasBtnLongPressTimer_Tick;
            _canvasBtnLongPressTimer.Start();

            // 不设置 e.Handled，让短按可以正常触发 Click 事件
        }

        /// <summary>
        /// 画布按钮触摸抬起事件 - 取消长按计时器
        /// </summary>
        private void BoardCanvasBtn_PreviewTouchUp(object sender, TouchEventArgs e)
        {
            CancelCanvasBtnLongPress();
            // 不设置 e.Handled，让短按可以正常触发 Click 事件
        }

        private void CanvasBtnLongPressTimer_Tick(object sender, EventArgs e)
        {
            if (_canvasBtnLongPressTimer != null)
            {
                _canvasBtnLongPressTimer.Stop();
                _canvasBtnLongPressTimer.Tick -= CanvasBtnLongPressTimer_Tick;
                _canvasBtnLongPressTimer = null;
            }

            if (!_isCanvasBtnTouchActive || BoardGridPaperBorder == null) return;

            // 标记长按已触发，防止后续 Click 事件执行
            _canvasBtnLongPressFired = true;

            // 长按与轻点等价：同样呼出「画布」弹窗
            ToggleCanvasSettingsPopup();
        }

        private void CancelCanvasBtnLongPress()
        {
            _isCanvasBtnTouchActive = false;
            if (_canvasBtnLongPressTimer != null)
            {
                _canvasBtnLongPressTimer.Stop();
                _canvasBtnLongPressTimer.Tick -= CanvasBtnLongPressTimer_Tick;
                _canvasBtnLongPressTimer = null;
            }
        }

        /// <summary>
        /// 检查长按是否已触发（供 Click 事件使用）
        /// </summary>
        private bool IsCanvasBtnLongPressFired()
        {
            return _canvasBtnLongPressFired;
        }

        private void ToggleSwitchGridPaper_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;

            _isGridPaperEnabled = BoardToggleSwitchGridPaper.IsOn;
            // 以前只改内存字段，重启即丢；现在同步落盘
            Settings.Canvas.IsGridPaperEnabled = _isGridPaperEnabled;
            SaveSettingsToFile();
            UpdateGridPaperVisibility();
        }

        /// <summary>白板网格类型切换：0=方格 1=横线 2=四线格</summary>
        private void BoardGridType_Checked(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;

            if (sender == BoardGridTypeRuled) _gridPaperType = 1;
            else if (sender == BoardGridTypeQuad) _gridPaperType = 2;
            else _gridPaperType = 0;

            Settings.Canvas.GridPaperType = _gridPaperType;
            SaveSettingsToFile();

            // 横线/四线格只用垂直间距，水平间距滑块仅在方格模式下有意义
            if (BoardGridSpacingXSlider != null)
            {
                BoardGridSpacingXSlider.IsEnabled = _gridPaperType == 0;
            }
            if (_isGridPaperEnabled) DrawGridPaper();
        }

        private void GridSpacingXSlider_ValueChanged(object sender, System.Windows.RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;

            _gridSpacingX = BoardGridSpacingXSlider.Value;
            Settings.Canvas.GridSpacingX = _gridSpacingX;
            SaveSettingsToFile();
            DrawGridPaper();
        }

        private void GridSpacingYSlider_ValueChanged(object sender, System.Windows.RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;

            _gridSpacingY = BoardGridSpacingYSlider.Value;
            Settings.Canvas.GridSpacingY = _gridSpacingY;
            SaveSettingsToFile();
            DrawGridPaper();
        }

        /// <summary>
        /// 从配置恢复网格纸状态（启动时调用一次）。
        /// 以前完全没有加载路径，开关/类型/间距每���重启都回到默认值。
        /// </summary>
        private void LoadGridPaperSettings()
        {
            try
            {
                _isGridPaperEnabled = Settings.Canvas.IsGridPaperEnabled;
                _gridPaperType = Math.Max(0, Math.Min(2, Settings.Canvas.GridPaperType));
                _gridSpacingX = Math.Max(5.0, Math.Min(200.0, Settings.Canvas.GridSpacingX));
                _gridSpacingY = Math.Max(5.0, Math.Min(200.0, Settings.Canvas.GridSpacingY));

                if (BoardToggleSwitchGridPaper != null) BoardToggleSwitchGridPaper.IsOn = _isGridPaperEnabled;

                if (BoardGridTypeSquare != null) BoardGridTypeSquare.IsChecked = _gridPaperType == 0;
                if (BoardGridTypeRuled != null) BoardGridTypeRuled.IsChecked = _gridPaperType == 1;
                if (BoardGridTypeQuad != null) BoardGridTypeQuad.IsChecked = _gridPaperType == 2;

                if (BoardGridSpacingXSlider != null)
                {
                    BoardGridSpacingXSlider.Value = _gridSpacingX;
                    BoardGridSpacingXSlider.IsEnabled = _gridPaperType == 0;
                }
                if (BoardGridSpacingYSlider != null) BoardGridSpacingYSlider.Value = _gridSpacingY;

                UpdateGridPaperVisibility();
            }
            catch (Exception ex)
            {
                Helpers.LogHelper.WriteLogToFile("恢复网格纸设置失败 | " + ex.Message, Helpers.LogHelper.LogType.Warning);
            }
        }

        /// <summary>
        /// 当前画布上是否真的显示了网格线（白板模式 + 网格开关开启）。
        /// 供插件判断是否需要再画临时辅助网格：画布已有网格时不应重复叠加。
        /// </summary>
        internal bool IsGridPaperVisibleNow
        {
            get
            {
                try
                {
                    if (GridPaperCanvas == null) return false;
                    return GridPaperCanvas.Visibility == Visibility.Visible
                        && GridPaperCanvas.ActualWidth > 0
                        && GridPaperCanvas.ActualHeight > 0;
                }
                catch { return false; }
            }
        }

        private void UpdateGridPaperVisibility()
        {
            if (GridPaperCanvas == null) return;

            // 网格仅在白板模式下显示：批注模式（currentMode=0，桌面批注）下即使开关开着也必须隐藏，
            // 否则 GridPaperCanvas 会残留在透明批注背景上（其父容器 GridBackgroundCoverHolder
            // 在部分模式切换路径中保持可见，不能依赖容器隐藏）
            if (_isGridPaperEnabled && currentMode != 0)
            {
                GridPaperCanvas.Visibility = Visibility.Visible;
                DrawGridPaper();
            }
            else
            {
                GridPaperCanvas.Visibility = Visibility.Collapsed;
            }
        }

        private void DrawGridPaper()
        {
            if (GridPaperCanvas == null) return;

            double width = GridPaperCanvas.ActualWidth;
            double height = GridPaperCanvas.ActualHeight;

            // 如果布局尚未完成，等待尺寸可用后再绘制
            if (width <= 0 || height <= 0)
            {
                // 订阅 SizeChanged 事件，在布局完成后绘制
                GridPaperCanvas.SizeChanged -= GridPaperCanvas_SizeChanged;
                GridPaperCanvas.SizeChanged += GridPaperCanvas_SizeChanged;
                return;
            }

            GridPaperCanvas.SizeChanged -= GridPaperCanvas_SizeChanged;

            // 网格线颜色按「画布底色的亮度」决定，而不是白/黑模式：
            // 自定义浅底（米黄、浅绿、浅蓝等）用深色线，自定义深底用浅色线，
            // 否则自定义底色后网格与底色撞色，方格纸等于失效
            Color canvasBackground = CurrentCanvasBackground;
            bool isLightBackground = IsLightBackground(canvasBackground);
            Color gridColor = isLightBackground ? Colors.Black : Colors.White;
            byte gridOpacity = isLightBackground ? (byte)40 : (byte)50; // 半透明效果

            var gridBrush = new SolidColorBrush(Color.FromArgb(gridOpacity, gridColor.R, gridColor.G, gridColor.B));
            gridBrush.Freeze();
            var pen = new Pen(gridBrush, 0.5);
            pen.Freeze();

            // 用单个 DrawingVisual 一次画完：旧实现每次 new 上百个 Line 塞进视觉树，
            // 1920×1080 约 100 个 FrameworkElement 参与 measure/arrange/render，
            // 拖间距滑块时还要整批重建。现在视觉树固定 1 个节点、只有 1 次绘制指令。
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                if (_gridPaperType == 1)
                {
                    // 横线：仅水平线（信纸/笔记本样式）
                    for (double y = 0; y <= height; y += _gridSpacingY)
                    {
                        dc.DrawLine(pen, new Point(0, y), new Point(width, y));
                    }
                }
                else if (_gridPaperType == 2)
                {
                    // 四线格：每组 4 条水平线（组内间距 = 垂直间距），组间留 1.5 倍间距，
                    // 常用于拼音/英文书写练习
                    double band = _gridSpacingY;
                    double period = 3 * band + band * 1.5;
                    for (double groupStart = 0; groupStart <= height; groupStart += period)
                    {
                        for (int k = 0; k < 4; k++)
                        {
                            double y = groupStart + k * band;
                            if (y > height) break;
                            dc.DrawLine(pen, new Point(0, y), new Point(width, y));
                        }
                    }
                }
                else
                {
                    // 方格：横竖交织网格（默认）
                    for (double x = 0; x <= width; x += _gridSpacingX)
                    {
                        dc.DrawLine(pen, new Point(x, 0), new Point(x, height));
                    }
                    for (double y = 0; y <= height; y += _gridSpacingY)
                    {
                        dc.DrawLine(pen, new Point(0, y), new Point(width, y));
                    }
                }
            }

            EnsureGridPaperVisualHost(width, height);
            _gridPaperVisualHost.ReplaceVisual(visual);
        }

        private Helpers.VisualCanvas _gridPaperVisualHost;

        /// <summary>
        /// Canvas 不会给子元素布局尺寸（子元素 ArrangeSize 为 0），因此 VisualCanvas 必须显式
        /// Measure/Arrange 到画布尺寸，否则视觉内容会被按 0 尺寸裁剪掉、网格看起来"消失"。
        /// </summary>
        private void EnsureGridPaperVisualHost(double width, double height)
        {
            if (_gridPaperVisualHost == null)
            {
                // VisualCanvas 的构造函数需要初始 visual，先给一个空 DrawingVisual，
                // 随后 ReplaceVisual 换成真正的网格。
                _gridPaperVisualHost = new Helpers.VisualCanvas(new DrawingVisual())
                {
                    IsHitTestVisible = false,
                    Focusable = false
                };
                GridPaperCanvas.Children.Clear();
                GridPaperCanvas.Children.Add(_gridPaperVisualHost);
            }

            if (Math.Abs(_gridPaperVisualHost.Width - width) > 0.5) _gridPaperVisualHost.Width = width;
            if (Math.Abs(_gridPaperVisualHost.Height - height) > 0.5) _gridPaperVisualHost.Height = height;
            _gridPaperVisualHost.Measure(new Size(width, height));
            _gridPaperVisualHost.Arrange(new Rect(0, 0, width, height));
        }

        /// <summary>
        /// 方格纸 Canvas 尺寸改变事件 - 在布局完成后绘制
        /// </summary>
        private void GridPaperCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_isGridPaperEnabled && GridPaperCanvas != null)
            {
                DrawGridPaper();
            }
        }

        public void RefreshGridPaper()
        {
            if (_isGridPaperEnabled && GridPaperCanvas != null && GridPaperCanvas.Visibility == Visibility.Visible)
            {
                DrawGridPaper();
            }
        }
    }
}
