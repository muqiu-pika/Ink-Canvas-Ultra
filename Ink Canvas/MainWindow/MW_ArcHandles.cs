using Ink_Canvas.Helpers;
using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Point = System.Windows.Point;

namespace Ink_Canvas
{
    // 弧形识别后的控制点：收笔识别出一条弧时，在起点／顶点／终点显示三个可拖动的小圆点，
    // 拖动时按三个控制点重建曲线（InkRecognizeHelper.BuildArcCurve），松手后提交到画布。
    // 用户开始任何别的操作（写新的笔迹、擦除、撤销、切换工具）时控制点消失。
    public partial class MainWindow
    {
        private const double ArcHandleSize = 14;

        private ArcFitResult _arcEdit;            // 当前可调整的弧：三个控制点 + 曲线所在坐标系的方向
        private Stroke _arcEditStroke;            // 画布上对应的曲线笔迹（拖动期间不在画布上，为 null）
        private Stroke _arcEditStrokeBeforeDrag;  // 本次拖动开始前的曲线笔迹，供撤销回到拖动前的形状
        private DrawingAttributes _arcEditAttributes;
        private int _arcDraggingHandle = -1;      // 0 起点 / 1 顶点 / 2 终点；-1 表示没有在拖动

        // 正在把弧曲线写回画布的标志。CommitArcEdit 里 Strokes.Add 会同步触发 StrokesOnStrokesChanged，
        // 那里面「e.Added.Count > 0 就 HideArcHandles」会把刚松手提交的曲线控制点立刻收起，
        // 表现为「松手没临时固定住」。用这个标志精确豁免弧自己的这一次 Add。
        private bool _arcCommittingStroke;

        private int ArcHandleIndex(object sender)
        {
            if (ReferenceEquals(sender, ArcHandleStart)) return 0;
            if (ReferenceEquals(sender, ArcHandleApex)) return 1;
            if (ReferenceEquals(sender, ArcHandleEnd)) return 2;
            return -1;
        }

        /// <summary>控制点命中半径：点中心 14px + 一点容差，按像素算。</summary>
        private const double ArcHandleHitRadius = ArcHandleSize / 2 + 6;

        /// <summary>
        /// 按坐标判断按下的是哪个控制点（0 起点 / 1 顶点 / 2 终点），没命中返回 -1。
        /// 为什么不能只靠 sender：WPF 的鼠标捕获不会在抬起后自动释放，若捕获残留在上一个点上，
        /// 下一次按下会被路由给那个旧点，sender 指向的就不是用户实际按住的点。用坐标判定才可靠。
        /// </summary>
        private int ArcHandleIndexAt(Point position)
        {
            if (_arcEdit == null) return -1;
            int best = -1;
            double bestDist = ArcHandleHitRadius;
            void Try(Point center, int index)
            {
                double d = (position - center).Length;
                if (d <= bestDist) { bestDist = d; best = index; }
            }
            Try(_arcEdit.Start, 0);
            Try(_arcEdit.Apex, 1);
            Try(_arcEdit.End, 2);
            return best;
        }

        private void ShowArcHandles(ArcFitResult fit, Stroke curveStroke)
        {
            if (fit == null || curveStroke == null) return;
            _arcEdit = fit;
            _arcEditStroke = curveStroke;
            _arcEditStrokeBeforeDrag = null;
            _arcEditAttributes = curveStroke.DrawingAttributes.Clone();
            _arcDraggingHandle = -1;
            _arcDragSource = null;
            // 上一次交互可能留下了鼠标/触摸捕获，先清掉，保证新一轮的三个点都能正常接收按下
            ReleaseArcHandleCaptures();
            ArcPreviewLine.Visibility = Visibility.Collapsed;
            ArcHandlesCanvas.Visibility = Visibility.Visible;
            // 刚识别出来时不默认选中任何点：三个点全是白色，用户按住哪个哪个才变蓝
            SetArcHandlesLook(-1);
            PositionArcHandles();
            ArcTrace($"show start=({fit.Start.X:F0},{fit.Start.Y:F0}) apex=({fit.Apex.X:F0},{fit.Apex.Y:F0}) end=({fit.End.X:F0},{fit.End.Y:F0})");
        }

        private void HideArcHandles()
        {
            if (_arcEdit == null) return;
            ArcTrace($"hide reason={_arcHideReason ?? "?"} dragging={_arcDraggingHandle}");
            _arcHideReason = null;
            // 拖动中途被打断（控制点被隐藏）：把曲线放回画布，不留一条悬空的预览线
            if (_arcDraggingHandle >= 0 && _arcEdit.Points != null) CommitArcEdit(false);
            _arcEdit = null;
            _arcEditStroke = null;
            _arcEditStrokeBeforeDrag = null;
            _arcDraggingHandle = -1;
            _arcDragSource = null;
            ReleaseArcHandleCaptures();
            ArcHandlesCanvas.Visibility = Visibility.Collapsed;
            ArcPreviewLine.Visibility = Visibility.Collapsed;
            SetArcHandlesLook(-1);
        }

        // 调试追踪：控制点的开始拖动／提交／隐藏写到 %TEMP%\InkCanvasArcHandles.log（只在设置了环境变量 ICU_ARC_TRACE=1 时写）。
        // 这段交互无法在开发机上自动验证，出问题时靠它还原事件顺序。
        private string _arcHideReason;
        private string _arcDragSource;                      // 当前拖动认的那一种输入："stylus" / "touch" / "mouse"
        private DateTime _arcIgnoreMouseUntil = DateTime.MinValue;

        private static void ArcTrace(string message)
        {
            try
            {
                if (Environment.GetEnvironmentVariable("ICU_ARC_TRACE") != "1") return;
                File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "InkCanvasArcHandles.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine);
            }
            catch { }
        }

        private void PositionArcHandles()
        {
            if (_arcEdit == null) return;
            PlaceArcHandle(ArcHandleStart, _arcEdit.Start);
            PlaceArcHandle(ArcHandleApex, _arcEdit.Apex);
            PlaceArcHandle(ArcHandleEnd, _arcEdit.End);
        }

        private void PlaceArcHandle(FrameworkElement handle, Point center)
        {
            // 本命名空间里有同名的设置类 Ink_Canvas.Canvas，这里要用 WPF 的 Canvas
            System.Windows.Controls.Canvas.SetLeft(handle, center.X - ArcHandleSize / 2);
            System.Windows.Controls.Canvas.SetTop(handle, center.Y - ArcHandleSize / 2);
        }

        private static readonly SolidColorBrush ArcHandleBlueBrush = new SolidColorBrush(Color.FromRgb(0x1a, 0x73, 0xe8));

        /// <summary>
        /// 控制点外观：平时全是白底蓝边；正在被拖动的那个（activeIndex）变成蓝底白边。activeIndex = -1 表示没有在拖动。
        /// </summary>
        private void SetArcHandlesLook(int activeIndex)
        {
            SetArcHandleLook(ArcHandleStart, activeIndex == 0);
            SetArcHandleLook(ArcHandleApex, activeIndex == 1);
            SetArcHandleLook(ArcHandleEnd, activeIndex == 2);
        }

        private static void SetArcHandleLook(Ellipse handle, bool active)
        {
            handle.Fill = active ? ArcHandleBlueBrush : Brushes.White;
            handle.Stroke = active ? Brushes.White : ArcHandleBlueBrush;
        }

        private void BeginArcHandleDrag(object sender, Point position, string source)
        {
            // 不再要求 _arcEditStroke 非空：控制点是否可拖只取决于 _arcEdit（三个控制点还在）。
            if (_arcEdit == null) return;
            // 目标点按【指针坐标】判定，不按 sender：鼠标捕获残留在旧点上时 sender 是旧点。
            int index = ArcHandleIndexAt(position);
            if (index < 0) index = ArcHandleIndex(sender);   // 坐标判定不到时退回 sender（容错）
            if (index < 0) return;
            // 同一个手势会同时触发手写笔、触摸、鼠标三套事件。只认最先到的那一种输入，
            // 拖动期间其余输入的事件一律忽略，否则两套事件交错会让「松手」被另一套事件的按下覆盖
            if (_arcDraggingHandle >= 0) return;
            // 注意：这里【不】检查 _arcIgnoreMouseUntil。
            // 那个窗口只是为了吞掉「笔抬起后补发的鼠标按下」，它绝不该挡住用户真正去按另一个控制点：
            // 一旦挡住，松手后就拖不动第二个点，表现为「临时固定后无法继续调整」。
            // 补发事件与真实按下在时序上无法可靠区分，但「按在控制点上」的语义是明确的——一律接受。

            _arcDraggingHandle = index;
            _arcDragSource = source;
            // 先把曲线从画布上摘掉，拖动期间用预览线显示。
            // 摘掉和松手时写回都用 ShapeRecognition 类型：撤销系统把「先移除、后新增」配成一对记录，
            // 这样撤销一次就回到拖动前的曲线，而不是整条弧消失
            _arcEditStrokeBeforeDrag = _arcEditStroke;
            Stroke strokeOnCanvas = _arcEditStroke;
            _arcEditStroke = null;
            _currentCommitType = CommitReason.ShapeRecognition;
            try
            {
                if (strokeOnCanvas != null && inkCanvas.Strokes.Contains(strokeOnCanvas))
                    inkCanvas.Strokes.Remove(strokeOnCanvas);
            }
            catch { }
            _currentCommitType = CommitReason.UserInput;

            if (_arcEditAttributes != null)
            {
                ArcPreviewLine.Stroke = new SolidColorBrush(_arcEditAttributes.Color);
                ArcPreviewLine.StrokeThickness = Math.Max(1, Math.Min(_arcEditAttributes.Width, _arcEditAttributes.Height));
                ArcPreviewLine.Opacity = _arcEditAttributes.IsHighlighter ? 0.4 : 1.0;
            }
            ArcPreviewLine.Points = new PointCollection(_arcEdit.Points);
            ArcPreviewLine.Visibility = Visibility.Visible;
            SetArcHandlesLook(index);
            ArcTrace($"begin handle={index} src={source} at=({position.X:F0},{position.Y:F0})");

            MoveArcHandle(index, position);
        }

        private void MoveArcHandle(int index, Point position)
        {
            if (_arcEdit == null) return;
            if (index == 0) _arcEdit.Start = position;
            else if (index == 1) _arcEdit.Apex = position;
            else _arcEdit.End = position;

            // 控制点拖到让曲线退化（两端点在该坐标系里重合）时保留上一次的有效曲线。
            // 先调整坐标系方向让顶点落在中间控制点上：中间点只有拖它才动，拖端点时它不会飘
            InkRecognizeHelper.RefineArcAngle(_arcEdit);
            var points = InkRecognizeHelper.BuildArcCurve(_arcEdit);
            if (points != null)
            {
                // 曲线的范围始终覆盖三个控制点（BuildArcCurve 里不夹取），控制点永远在曲线上、不会瞬移
                _arcEdit.Points = points;
                ArcPreviewLine.Points = new PointCollection(points);
            }
            PositionArcHandles();
        }

        /// <summary>
        /// 结束一次拖动并把当前曲线提交到画布。
        /// keepHandles = false 时提交后不再显示控制点。
        /// </summary>
        private void CommitArcEdit(bool keepHandles)
        {
            ArcFitResult fit = _arcEdit;
            if (fit == null || fit.Points == null || _arcEditAttributes == null)
            {
                _arcDraggingHandle = -1;
                ArcPreviewLine.Visibility = Visibility.Collapsed;
                return;
            }

            var stroke = new Stroke(new StylusPointCollection(fit.Points))
            {
                DrawingAttributes = _arcEditAttributes.Clone()
            };

            _arcEditStroke = null;
            SetNewBackupOfStroke();
            // 置标志：这次 Strokes.Add 是弧自己的提交，StrokesOnStrokesChanged 必须放过，
            // 否则刚松手的曲线立刻被当成「新笔迹」收起控制点。
            _arcCommittingStroke = true;
            _currentCommitType = CommitReason.ShapeRecognition;
            try
            {
                inkCanvas.Strokes.Add(stroke);
            }
            catch { }
            _currentCommitType = CommitReason.UserInput;
            _arcCommittingStroke = false;

            string dragSource = _arcDragSource;
            _arcDraggingHandle = -1;
            _arcDragSource = null;
            _arcEditStrokeBeforeDrag = null;
            ArcPreviewLine.Visibility = Visibility.Collapsed;
            // 释放捕获：无论走哪条收尾路径（MouseUp/TouchUp/StylusUp/失焦/出界），
            // 都必须把捕获还回去，否则下一次按别的控制点时事件仍被旧点接收。
            ReleaseArcHandleCaptures();
            SetArcHandlesLook(-1);   // 松手：这个点变回白色，停在当前位置
            // 松手后短暂屏蔽「点画布=确认」：手写笔/触摸抬起后系统会补发一对鼠标按下/抬起，
            // 纯鼠标操作在 CaptureMouse 释放瞬间也可能带出一次 MouseDown。若不屏蔽，
            // 这次按下会被当成「点控制点外=完成曲线」，控制点立刻收走 —— 表现为「松手就固定、没临时固定住」。
            // 纯鼠标窗口短一些（不影响用户马上主动点外部确认），笔/触摸长一些（补发事件更慢）。
            _arcIgnoreMouseUntil = DateTime.UtcNow.AddMilliseconds(
                dragSource != null && dragSource != "mouse" ? 600 : 200);
            ArcTrace($"commit src={dragSource ?? "-"} keep={keepHandles} start=({fit.Start.X:F0},{fit.Start.Y:F0}) apex=({fit.Apex.X:F0},{fit.Apex.Y:F0}) end=({fit.End.X:F0},{fit.End.Y:F0})");

            if (keepHandles)
            {
                _arcEditStroke = stroke;
                PositionArcHandles();
            }
            else
            {
                _arcEdit = null;
                ArcHandlesCanvas.Visibility = Visibility.Collapsed;
            }
        }

        #region 控制点事件

        /// <summary>
        /// 控制点显示期间，在画布任意位置按下（鼠标或手写笔）= 确认当前曲线，控制点收起。
        /// 必须用 Preview（隧道）事件并挂在 inkCanvas 上：书写模式下 InkCanvas 会在内部处理掉 MouseDown，
        /// 手写笔更是只产生 Stylus 事件，普通 MouseDown 根本收不到。
        /// </summary>
        private void inkCanvas_PreviewMouseDown_ArcHandles(object sender, MouseButtonEventArgs e)
        {
            if (_arcEdit == null) return;
            // 正在拖动控制点时无视：手写笔/触摸抬起后系统会补发一对鼠标按下/抬起，
            // 如果这时把「按下」当成「点画布确认」会把刚松手的曲线彻底固定、控制点全收起。
            if (_arcDraggingHandle >= 0) return;
            if (DateTime.UtcNow < _arcIgnoreMouseUntil) return;
            // 落在控制点附近的按下不是「点外部确认」。鼠标捕获可能已残留在某个控制点上，
            // 事件先被控制点吃掉、也可能漏到这里；无论哪条路，按在点上都必须算「拖点」而不是「确认」。
            if (ArcHandleIndexAt(e.GetPosition(inkCanvas)) >= 0) return;
            _arcHideReason = "pointer-down(mouse)";
            HideArcHandles();
            _arcDismissTapPending = true;
        }

        private void inkCanvas_PreviewStylusDown_ArcHandles(object sender, StylusDownEventArgs e)
        {
            if (_arcEdit == null) return;
            if (_arcDraggingHandle >= 0) return;
            // 同上：按在控制点上不是「确认」，而是拖这个点
            if (ArcHandleIndexAt(e.GetPosition(inkCanvas)) >= 0) return;
            _arcHideReason = "pointer-down(stylus/touch)";
            HideArcHandles();
            _arcDismissTapPending = true;
        }

        private bool _arcDismissTapPending;

        /// <summary>
        /// 收笔时调用：如果这一笔是「为确认曲线而在控制点外点按」产生的，并且只是个点（没有拉开距离），
        /// 就把它从画布上去掉——这次点击的含义是确认，不是写字。
        /// </summary>
        private void TryRemoveArcDismissTap(Stroke stroke)
        {
            if (!_arcDismissTapPending) return;
            _arcDismissTapPending = false;
            if (stroke == null || stroke.StylusPoints.Count == 0) return;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (StylusPoint sp in stroke.StylusPoints)
            {
                if (sp.X < minX) minX = sp.X;
                if (sp.X > maxX) maxX = sp.X;
                if (sp.Y < minY) minY = sp.Y;
                if (sp.Y > maxY) maxY = sp.Y;
            }
            if (Math.Max(maxX - minX, maxY - minY) > 8) return;
            if (!inkCanvas.Strokes.Contains(stroke)) return;
            _currentCommitType = CommitReason.CodeInput;
            try
            {
                inkCanvas.Strokes.Remove(stroke);
            }
            catch { }
            _currentCommitType = CommitReason.UserInput;
        }

        /// <summary>按下位置对应的控制点元素（0 起点 / 1 顶点 / 2 终点），用于把捕获设在真正被拖的那个点上。</summary>
        private UIElement ArcHandleElementAt(int index)
        {
            if (index == 0) return ArcHandleStart;
            if (index == 1) return ArcHandleApex;
            if (index == 2) return ArcHandleEnd;
            return null;
        }

        private void ArcHandle_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_arcEdit == null) return;
            var position = e.GetPosition(inkCanvas);
            // 落在点上的按下才处理；落到别处（捕获把外部点击也路由进来）交回画布，不当成拖点
            if (ArcHandleIndexAt(position) < 0) return;
            // 上一次拖动可能把捕获留在某个点上：先统一释放，保证这一次的捕获不冲突
            ReleaseArcHandleCaptures();
            BeginArcHandleDrag(sender, position, "mouse");
            // 捕获要设在【实际被拖的那个点】上，不能设在 sender：
            // 旧捕获残留时事件会被路由给上一个点，sender 就不是用户按住的点。
            if (_arcDragSource == "mouse" && _arcDraggingHandle >= 0)
            {
                var target = ArcHandleElementAt(_arcDraggingHandle);
                if (target != null) target.CaptureMouse();
            }
            e.Handled = true;
        }

        /// <summary>
        /// 释放三个控制点上遗留的鼠标/触摸/手写笔捕获。
        /// 松手后必须释放，否则下一次按别的控制点时事件仍被旧点接收，拖的永远是旧点。
        /// 触摸用 Capture(null, TouchCapture) 清空：.NET Framework 的 UIElement 没有 IsTouchCaptured /
        /// CapturedTouchDevice（那是 .NET Core 才有的），只能按输入类型统一释放。
        /// </summary>
        private void ReleaseArcHandleCaptures()
        {
            foreach (var handle in new UIElement[] { ArcHandleStart, ArcHandleApex, ArcHandleEnd })
            {
                if (handle == null) continue;
                try { if (handle.IsMouseCaptured) handle.ReleaseMouseCapture(); } catch { }
                try { if (handle.IsStylusCaptured) handle.ReleaseStylusCapture(); } catch { }
                try
                {
                    // TouchCapture 清空该元素上所有触摸捕获；没有捕获时调用也无副作用
                    Mouse.Capture(null);
                }
                catch { }
            }
        }

        private void ArcHandle_MouseMove(object sender, MouseEventArgs e)
        {
            // 只认「当前拖动的那一种输入」和「确实在拖」，不看 sender：
            // 捕获可能落在别的控制点上，sender 不一定是正在拖的那个点。
            if (_arcDragSource != "mouse" || _arcDraggingHandle < 0) return;
            MoveArcHandle(_arcDraggingHandle, e.GetPosition(inkCanvas));
            e.Handled = true;
        }

        private void ArcHandle_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_arcDragSource != "mouse" || _arcDraggingHandle < 0) return;
            MoveArcHandle(_arcDraggingHandle, e.GetPosition(inkCanvas));
            CommitArcEdit(true);
            e.Handled = true;
        }

        private void ArcHandle_LostMouseCapture(object sender, MouseEventArgs e)
        {
            // 拖动途中失去鼠标捕获（窗口失焦等）：按当前位置收尾，别让曲线停在「只有预览线」的状态
            if (_arcDragSource == "mouse" && _arcDraggingHandle >= 0) CommitArcEdit(true);
        }

        private void ArcHandle_TouchDown(object sender, TouchEventArgs e)
        {
            if (_arcEdit == null) return;
            var position = e.GetTouchPoint(inkCanvas).Position;
            if (ArcHandleIndexAt(position) < 0) return;
            ReleaseArcHandleCaptures();
            BeginArcHandleDrag(sender, position, "touch");
            // 捕获设在真正被拖的点上（同 MouseDown 的理由：sender 可能不是用户按住的点）
            if (_arcDragSource == "touch" && _arcDraggingHandle >= 0)
            {
                var target = ArcHandleElementAt(_arcDraggingHandle);
                if (target != null) target.CaptureTouch(e.TouchDevice);
            }
            e.Handled = true;
        }

        private void ArcHandle_TouchMove(object sender, TouchEventArgs e)
        {
            if (_arcDragSource != "touch" || _arcDraggingHandle < 0) return;
            MoveArcHandle(_arcDraggingHandle, e.GetTouchPoint(inkCanvas).Position);
            e.Handled = true;
        }

        private void ArcHandle_TouchUp(object sender, TouchEventArgs e)
        {
            if (_arcDragSource != "touch" || _arcDraggingHandle < 0) return;
            MoveArcHandle(_arcDraggingHandle, e.GetTouchPoint(inkCanvas).Position);
            CommitArcEdit(true);
            e.Handled = true;
        }

        // 手写笔：产生的是独立的 Stylus 事件。普通元素上由手写笔提升出来的鼠标事件要等抬笔才触发，
        // 拖动过程收不到 MouseMove——只挂鼠标事件时，用手写笔拖控制点表现为「拖不动」。
        // 手指触摸同样会先产生一轮 Stylus 事件，所以触摸的拖动通常是以 "stylus" 开始、以 StylusUp 结束的，
        // 随后的 TouchUp 因为输入种类不符被忽略——两套事件各走各的，不会把同一次拖动结束两次。
        private void ArcHandle_StylusDown(object sender, StylusDownEventArgs e)
        {
            if (_arcEdit == null) return;
            var position = e.GetPosition(inkCanvas);
            if (ArcHandleIndexAt(position) < 0) return;
            ReleaseArcHandleCaptures();
            BeginArcHandleDrag(sender, position, "stylus");
            if (_arcDragSource == "stylus" && _arcDraggingHandle >= 0)
            {
                var target = ArcHandleElementAt(_arcDraggingHandle);
                if (target != null) target.CaptureStylus();
            }
            e.Handled = true;
        }

        private void ArcHandle_StylusMove(object sender, StylusEventArgs e)
        {
            if (_arcDragSource != "stylus" || _arcDraggingHandle < 0) return;
            MoveArcHandle(_arcDraggingHandle, e.GetPosition(inkCanvas));
            e.Handled = true;
        }

        private void ArcHandle_StylusUp(object sender, StylusEventArgs e)
        {
            if (_arcDragSource != "stylus" || _arcDraggingHandle < 0) return;
            MoveArcHandle(_arcDraggingHandle, e.GetPosition(inkCanvas));
            CommitArcEdit(true);
            e.Handled = true;
        }

        private void ArcHandle_StylusOutOfRange(object sender, StylusEventArgs e)
        {
            // 手写笔抬离感应范围时没有收到 StylusUp（被系统或别的窗口抢走）：按当前位置收尾
            if (_arcDragSource == "stylus" && _arcDraggingHandle >= 0) CommitArcEdit(true);
        }

        #endregion
    }
}
