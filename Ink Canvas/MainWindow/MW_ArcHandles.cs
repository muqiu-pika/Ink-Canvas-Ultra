using Ink_Canvas.Helpers;
using System;
using System.Collections.Generic;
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

        /// <summary>
        /// 画布正在被整体换掉（切页 / 切模式）时为 true。
        /// 这段时间里绝不能把弧线回写进画布：写进去的笔迹会被算到【新】页名下，
        /// 而它本来属于【旧】页——这正是「曲线识别后没确认就切页，笔迹跑到别的页」的根因。
        /// </summary>
        private bool _arcCanvasSwapInProgress;

        /// <summary>
        /// 画布代次号：每次画布内容被整体换掉（ClearStrokes）就 +1。
        /// 异步排队的形状识别（InkToShapeProcess）会带上投递时的代次号，
        /// 执行时若发现代次已变，说明画布已经换过了，本次识别必须放弃——
        /// 否则识别结果会被写进新的一页，表现为「笔迹跑到别的页」。
        /// </summary>
        internal int _canvasGeneration;

        /// <summary>
        /// 本次拖动认定的输入种类。一次手势只会由最先落下的那一种输入发起，
        /// 但 Move/Up 只接受同一种输入，避免 Windows 上「触摸→触笔→鼠标」三套事件互相打断。
        /// </summary>
        private enum ArcPointerKind
        {
            None,
            Mouse,
            Stylus,
            Touch
        }

        private ArcPointerKind _arcPointerKind = ArcPointerKind.None;

        /// <summary>
        /// 抓取偏移：按下点与控制点中心的差。
        /// 手指/鼠标按下时通常并不精确落在控制点正中心，若直接用按下点当新位置，
        /// 控制点会在按下瞬间「跳」一小段（表现为抖动）。
        /// </summary>
        private Vector _arcGrabOffset;

        /// <summary>
        /// 本次弧线拖动前、从画布上摘掉的那一笔（撤销时要把它换回来）。
        ///
        /// 必须单独存，不能复用 MW_TimeMachine 里那个全局的 ReplacedStroke：
        /// 那个字段是窗口级的，任何一次「以 ShapeRecognition 提交方式移除笔画」都会写它
        /// （包括异步的形状识别路径）。若弧线提交时该字段已被别的识别改写，
        /// 撤销弧线就会把【别人的】笔画换回来 —— 撤销记录配错对象。
        /// </summary>
        private Stroke _arcReplacedStroke;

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

        /// <summary>
        /// 控制点当前所在的位置（画面坐标）。三个控制点里被拖动的那个由 _arcDraggingHandle 指定。
        /// </summary>
        private Point ArcHandlePoint(int index)
        {
            if (_arcEdit == null) return default;
            if (index == 0) return _arcEdit.Start;
            if (index == 1) return _arcEdit.Apex;
            return _arcEdit.End;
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
            // 拖动中途被打断（控制点被隐藏）：把曲线放回画布，不留一条悬空的预览线。
            // 但画布正在被整体换掉时【不能】回写：那一笔会落到新页上，而它本来属于旧页。
            // 切页路径已由 CommitPendingArcBeforeCanvasSwap 提前落定。
            if (_arcDraggingHandle >= 0 && _arcEdit.Points != null && !_arcCanvasSwapInProgress)
                CommitArcEdit(false);
            _arcEdit = null;
            _arcEditStroke = null;
            _arcEditStrokeBeforeDrag = null;
            _arcDraggingHandle = -1;
            _arcDragSource = null;
            _arcPointerKind = ArcPointerKind.None;
            ReleaseArcHandleCaptures();
            ArcHandlesCanvas.Visibility = Visibility.Collapsed;
            ArcPreviewLine.Visibility = Visibility.Collapsed;
            SetArcHandlesLook(-1);
        }

        /// <summary>
        /// 画布变换烘焙进真实几何时，同步变换弧形控制点的坐标。
        /// 曲线笔迹的几何被 matrix 改写了，控制点与采样点必须跟着变，
        /// 否则控制点会脱离曲线（继续拖动会按旧坐标重建出错的曲线）。
        /// </summary>
        internal void TransformArcHandles(Matrix matrix)
        {
            try
            {
                if (_arcEdit == null) return;
                if (matrix == null || matrix.IsIdentity) return;
                _arcEdit.Start = matrix.Transform(_arcEdit.Start);
                _arcEdit.Apex = matrix.Transform(_arcEdit.Apex);
                _arcEdit.End = matrix.Transform(_arcEdit.End);
                if (_arcEdit.Points != null && _arcEdit.Points.Count > 0)
                {
                    var transformed = new List<Point>(_arcEdit.Points.Count);
                    foreach (var p in _arcEdit.Points) transformed.Add(matrix.Transform(p));
                    _arcEdit.Points = transformed;
                    if (ArcPreviewLine.Visibility == Visibility.Visible)
                    {
                        ArcPreviewLine.Points = new PointCollection(transformed);
                    }
                }
                PositionArcHandles();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("变换弧形控制点失败 | " + ex.Message, LogHelper.LogType.Warning);
            }
        }

        /// <summary>
        /// 挂接弧形控制点的窗口级输入处理。构造函数调用一次。
        ///
        /// 为什么全部走窗口级 Preview（隧道）：
        ///  · 拖动过程中控制点会被移动到新位置，光标下的元素不再是原来的 Ellipse，
        ///    绑定在 Ellipse 上的冒泡 Move/Up 收不到事件 → 「按住不动」。
        ///    Preview 始终沿 Window→源 完整路由，不受元素移动影响。
        ///  · 三个 Ellipse 与 inkCanvas 平级，inkCanvas 上的 Preview handler 对它们不触发，
        ///    「按在控制点上=拖点而不是确认」的保护必须放在窗口级才有效。
        /// </summary>
        private void InitializeArcHandles()
        {
            try
            {
                PreviewMouseDown += Window_PreviewMouseDown_ArcHandles;
                PreviewStylusDown += Window_PreviewStylusDown_ArcHandles;
                PreviewTouchDown += Window_PreviewTouchDown_ArcHandles;

                PreviewMouseMove += ArcWindow_PreviewMouseMove;
                PreviewMouseUp += ArcWindow_PreviewMouseUp;
                PreviewStylusMove += ArcWindow_PreviewStylusMove;
                PreviewStylusUp += ArcWindow_PreviewStylusUp;
                PreviewTouchMove += ArcWindow_PreviewTouchMove;
                PreviewTouchUp += ArcWindow_PreviewTouchUp;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("InitializeArcHandles failed | " + ex.Message, LogHelper.LogType.Warning);
            }
        }

        /// <summary>
        /// 画布即将被整体换掉（切页 / 进出白板 / 切浮动栏模式）时调用：把「待确认的弧」落定。
        ///
        /// 为什么必须在切页前落定：
        ///  · 未拖动时：弧线已经在画布上，但控制点还开着。此时若直接 ClearStrokes，
        ///    清除动作会触发 StrokesOnStrokesChanged 的弧形守卫 → HideArcHandles；
        ///    而 HideArcHandles 在【拖动中】会调用 CommitArcEdit(false) 把曲线重新 Add 回画布——
        ///    那一笔已经落在正在被清空的画布上，于是归属到了【新】页。
        ///  · 拖动中：曲线已被摘到画布外（画布上没有它）。若不先写回，
        ///    SaveStrokes 取不到它 → 弧线在原页彻底丢失；而稍后的抬起事件又会把它 Add 到新页。
        ///
        /// 落定后弧线以正常的 ShapeRecognition 记录留在【原页】画布上，
        /// 随后的 SaveStrokes 把它收进该页的基线与撤销栈，行为与用户「点一下确认」完全一致。
        /// </summary>
        internal void CommitPendingArcBeforeCanvasSwap()
        {
            try
            {
                if (_arcEdit == null) return;
                ArcTrace($"commit-before-swap dragging={_arcDraggingHandle}");
                if (_arcDraggingHandle >= 0)
                {
                    // 拖动中：曲线已不在画布上，必须先写回，否则原页会丢掉这一笔。
                    CommitArcEdit(false);
                }
                _arcHideReason = "canvas-swap";
                HideArcHandles();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("切页前落定弧线失败 | " + ex.Message, LogHelper.LogType.Warning);
            }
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

        private bool BeginArcHandleDrag(object sender, Point position, string source)
        {
            // 不再要求 _arcEditStroke 非空：控制点是否可拖只取决于 _arcEdit（三个控制点还在）。
            if (_arcEdit == null) return false;
            // 目标点按【指针坐标】判定，不按 sender：鼠标捕获残留在旧点上时 sender 是旧点。
            int index = ArcHandleIndexAt(position);
            if (index < 0) index = ArcHandleIndex(sender);   // 坐标判定不到时退回 sender（容错）
            if (index < 0) return false;
            // 同一个手势会同时触发手写笔、触摸、鼠标三套事件。只认最先到的那一种输入，
            // 拖动期间其余输入的事件一律忽略，否则两套事件交错会让「松手」被另一套事件的按下覆盖。
            // 注意：这里【必须】在返回 false 之前不动任何捕获状态——否则另一套输入的按下
            // 会把刚刚建立的捕获清掉，拖动随即失效（表现为「按住了但拖不动」）。
            if (_arcDraggingHandle >= 0) return false;
            // 注意：这里【不】检查 _arcIgnoreMouseUntil。
            // 那个窗口只是为了吞掉「笔抬起后补发的鼠标按下」，它绝不该挡住用户真正去按另一个控制点：
            // 一旦挡住，松手后就拖不动第二个点，表现为「临时固定后无法继续调整」。
            // 补发事件与真实按下在时序上无法可靠区分，但「按在控制点上」的语义是明确的——一律接受。

            _arcDraggingHandle = index;
            _arcDragSource = source;
            // 记录抓取偏移：控制点不会在按下瞬间跳到按下点。
            Point center = ArcHandlePoint(index);
            _arcGrabOffset = new Vector(center.X - position.X, center.Y - position.Y);
            // 先把曲线从画布上摘掉，拖动期间用预览线显示。
            // 摘掉和松手时写回都用 ShapeRecognition 类型：撤销系统把「先移除、后新增」配成一对记录，
            // 这样撤销一次就回到拖动前的曲线，而不是整条弧消失
            _arcEditStrokeBeforeDrag = _arcEditStroke;
            Stroke strokeOnCanvas = _arcEditStroke;
            _arcEditStroke = null;
            // 记住被摘掉的那一笔：撤销时要把它换回来（不能依赖全局 ReplacedStroke，见字段注释）
            _arcReplacedStroke = strokeOnCanvas;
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

            MoveArcHandle(index, position + _arcGrabOffset);
            return true;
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
                _arcReplacedStroke = null;
                ArcPreviewLine.Visibility = Visibility.Collapsed;
                return;
            }

            // 画布正在被整体换掉时不能把弧线 Add 进去：
            // 那一笔会被算到新页名下（它本来属于旧页）。
            // 切页路径已在 CommitPendingArcBeforeCanvasSwap 里先行落定，这里只是兜底。
            if (_arcCanvasSwapInProgress)
            {
                _arcDraggingHandle = -1;
                _arcDragSource = null;
                _arcPointerKind = ArcPointerKind.None;
                _arcReplacedStroke = null;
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
            // 提交前把全局 ReplacedStroke 换成本次弧线自己的那一笔。
            // 全局字段是窗口级的：任何一次「以 ShapeRecognition 方式移除笔画」都会写它
            // （包括异步的形状识别路径）。若不隔离，弧线的撤销记录会与别人的笔画配对，
            // 撤销弧线时换回错误的笔画。
            // StrokesOnStrokesChanged 会在读取后把它置空（ShapeRecognition 分支），
            // 所以这里不恢复原值——恢复反而会把上一笔的陈旧数据留在全局里。
            bool replacedStrokeOverridden = _arcReplacedStroke != null;
            if (replacedStrokeOverridden)
            {
                ReplacedStroke = new StrokeCollection { _arcReplacedStroke };
            }
            try
            {
                inkCanvas.Strokes.Add(stroke);
            }
            catch { }
            _currentCommitType = CommitReason.UserInput;
            _arcCommittingStroke = false;
            _arcReplacedStroke = null;

            string dragSource = _arcDragSource;
            _arcDraggingHandle = -1;
            _arcDragSource = null;
            _arcPointerKind = ArcPointerKind.None;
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
        /// 判断这次按下是否落在【画布区域】（inkCanvas / 选区覆盖层 / 控制点层）内。
        ///
        /// 必须用「事件源」而不是「坐标」来区分画布与 UI：浮动栏、工具栏覆盖在画布之上，
        /// 它们的位置也在 inkCanvas 的矩形范围内，靠坐标区分不出来。
        /// 用事件源才能准确判断这次按下落在了哪个控件上。
        /// </summary>
        private bool IsArcPointerOnCanvasArea(object originalSource)
        {
            try
            {
                DependencyObject d = originalSource as DependencyObject;
                while (d != null)
                {
                    if (ReferenceEquals(d, inkCanvas) ||
                        ReferenceEquals(d, MWSelectionHost) ||
                        ReferenceEquals(d, ArcHandlesCanvas)) return true;
                    d = VisualTreeHelper.GetParent(d);
                }
                return false;
            }
            catch
            {
                // 事件源不是 Visual 时 GetParent 会抛；保守当作「不在画布上」
                return false;
            }
        }

        /// <summary>
        /// 按下点是否落在画布范围内（用坐标判定，不看事件源）。
        ///
        /// 用途：inkCanvas 不可命中时（鼠标模式下 Visibility.Collapsed 或
        /// IsHitTestVisible=false），按下会落在 Main_Grid 上，按事件源判定会误认为
        /// 「不在画布区域」，于是「点外部=确认曲线」永远不生效、控制点也永远收不掉。
        /// 坐标判定与 inkCanvas 是否可命中无关，永远可靠。
        /// </summary>
        private bool IsArcPointerOnCanvas(Point position)
        {
            if (inkCanvas == null) return false;
            double w = inkCanvas.ActualWidth;
            double h = inkCanvas.ActualHeight;
            if (w <= 0 || h <= 0) return false;
            return position.X >= 0 && position.Y >= 0 && position.X <= w && position.Y <= h;
        }

        /// <summary>
        /// 控制点显示期间，在画布任意位置按下（鼠标/手写笔/触摸）= 确认当前曲线，控制点收起。
        ///
        /// 必须挂在【窗口】的 Preview（隧道）阶段，而不是 inkCanvas 上：
        /// 三个控制点 Ellipse 是 inkCanvas 的兄弟而非后代，挂在 inkCanvas 上的 Preview handler
        /// 对它们根本不触发——按在控制点上时既不会走「确认」，也不会走「拖点」的坐标保护。
        /// 窗口级 Preview 是隧道的第一站，任何位置的按下都会经过这里。
        ///
        /// 这里【不】设 e.Handled：按在控制点上时必须让事件继续冒泡到 Ellipse 去开始拖动。
        /// </summary>
        private void Window_PreviewMouseDown_ArcHandles(object sender, MouseButtonEventArgs e)
        {
            if (_arcEdit == null) return;
            // 正在拖动控制点时无视：手写笔/触摸抬起后系统会补发一对鼠标按下/抬起，
            // 如果这时把「按下」当成「点画布确认」会把刚松手的曲线彻底固定、控制点全收起。
            if (_arcDraggingHandle >= 0) return;
            if (DateTime.UtcNow < _arcIgnoreMouseUntil) return;
            var position = e.GetPosition(inkCanvas);
            bool onCanvasSurface = IsArcPointerOnCanvasArea(e.OriginalSource);
            // 按在浮动栏/工具栏等 UI 上不是「确认曲线」，更不能标记「确认用的点击」
            if (!onCanvasSurface && !IsArcPointerOnCanvas(position)) return;
            // 落在控制点附近的按下不是「点外部确认」。按在点上一律算「拖点」而不是「确认」。
            if (ArcHandleIndexAt(position) >= 0) return;
            _arcHideReason = "pointer-down(mouse)";
            HideArcHandles();
            // 只有「确实点在画布面上」才标记确认用的点击：
            // 点工具栏按钮虽然也会确认曲线（与点画布等价），但那一笔不在画布上，
            // 不该让随后画的小墨点被当成确认点击而删掉（那是实打实的数据丢失）。
            if (onCanvasSurface)
            {
                _arcDismissTapPending = true;
                _arcDismissTapDeadline = DateTime.UtcNow.AddMilliseconds(1200);
            }
        }

        /// <summary>
        /// 手写笔/触摸的「按下=确认曲线」。同样挂在窗口级 Preview，原因同 MouseDown。
        /// </summary>
        private void Window_PreviewStylusDown_ArcHandles(object sender, StylusDownEventArgs e)
        {
            if (_arcEdit == null) return;
            if (_arcDraggingHandle >= 0) return;
            if (DateTime.UtcNow < _arcIgnoreMouseUntil) return;
            var position = e.GetPosition(inkCanvas);
            bool onCanvasSurface = IsArcPointerOnCanvasArea(e.OriginalSource);
            if (!onCanvasSurface && !IsArcPointerOnCanvas(position)) return;
            // 同上：按在控制点上不是「确认」，而是拖这个点
            if (ArcHandleIndexAt(position) >= 0) return;
            _arcHideReason = "pointer-down(stylus/touch)";
            HideArcHandles();
            if (onCanvasSurface)
            {
                _arcDismissTapPending = true;
                _arcDismissTapDeadline = DateTime.UtcNow.AddMilliseconds(1200);
            }
        }

        /// <summary>
        /// 触摸的「按下=确认曲线」。触摸在 Windows 上会先产生一轮 Stylus 事件再产生 Touch 事件，
        /// 两个分支都会走到这里：第一个把控制点收起后 _arcEdit 变为 null，第二个自然返回，
        /// 不会重复处理。
        /// </summary>
        private void Window_PreviewTouchDown_ArcHandles(object sender, TouchEventArgs e)
        {
            if (_arcEdit == null) return;
            if (_arcDraggingHandle >= 0) return;
            if (DateTime.UtcNow < _arcIgnoreMouseUntil) return;
            var position = e.GetTouchPoint(inkCanvas).Position;
            bool onCanvasSurface = IsArcPointerOnCanvasArea(e.OriginalSource);
            if (!onCanvasSurface && !IsArcPointerOnCanvas(position)) return;
            if (ArcHandleIndexAt(position) >= 0) return;
            _arcHideReason = "pointer-down(touch)";
            HideArcHandles();
            if (onCanvasSurface)
            {
                _arcDismissTapPending = true;
                _arcDismissTapDeadline = DateTime.UtcNow.AddMilliseconds(1200);
            }
        }

        private bool _arcDismissTapPending;

        /// <summary>
        /// 「确认用的点击」的有效期。只有在这个窗口内产生的那一笔短笔画才会被当成
        /// 确认点击而移除；超时的笔迹是用户正常画的内容，一律保留。
        /// </summary>
        private DateTime _arcDismissTapDeadline = DateTime.MinValue;

        /// <summary>
        /// 收笔时调用：如果这一笔是「为确认曲线而在控制点外点按」产生的，并且只是个点（没有拉开距离），
        /// 就把它从画布上去掉——这次点击的含义是确认，不是写字。
        /// </summary>
        private void TryRemoveArcDismissTap(Stroke stroke)
        {
            if (!_arcDismissTapPending) return;
            _arcDismissTapPending = false;
            if (stroke == null || stroke.StylusPoints.Count == 0) return;
            // 只有「紧跟在确认点击之后、且很短」的那一笔才是确认用的点击。
            // 时间窗口用来排除「用户确认曲线后又画了一笔小记号」的情况——
            // 那种笔迹是正常内容，绝不能删。
            if (DateTime.UtcNow > _arcDismissTapDeadline) return;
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

        /// <summary>
        /// 释放三个控制点上遗留的鼠标/触摸/手写笔捕获。
        /// 松手后必须释放，否则下一次按别的控制点时事件仍被旧点接收，拖的永远是旧点。
        ///
        /// 注意：这里【不能】调用 Mouse.Capture(null)。它是全局释放，会把 InkCanvas 自己持有的
        /// 捕获（正在书写时的墨迹采集）一起清掉，导致书写被打断；而触摸被提升为鼠标时，
        /// 触点的捕获同样挂在这条链上，一并放掉会让刚建立的拖动捕获失效——
        /// 这正是「按住了但拖不动」的根因。
        /// </summary>
        private void ReleaseArcHandleCaptures()
        {
            foreach (var handle in new UIElement[] { ArcHandleStart, ArcHandleApex, ArcHandleEnd })
            {
                if (handle == null) continue;
                try { if (handle.IsMouseCaptured) handle.ReleaseMouseCapture(); } catch { }
                try { if (handle.IsStylusCaptured) handle.ReleaseStylusCapture(); } catch { }
                try { handle.ReleaseAllTouchCaptures(); } catch { }
            }
        }

        #region 拖动事件（窗口级 Preview）

        // 为什么必须挂在 Window 的 Preview（隧道）阶段，而不是挂在三个 Ellipse 上：
        //
        // 1) 拖动时控制点本身会被 MoveArcHandle → PositionArcHandles 移动到新位置，
        //    于是光标下的元素不再是原来的那个 Ellipse。绑定在 Ellipse 上的冒泡 Move/Up
        //    收不到事件，表现为「按住不动」。
        //    Preview（隧道）事件始终沿 Window→源 的完整路径路由，无论元素有没有被移动，
        //    都能稳定收到。
        // 2) 三个 Ellipse 是 inkCanvas 的【兄弟】而非后代（MainWindow.xaml：ArcHandlesCanvas
        //    在 AdornerDecorator 之后），挂在 inkCanvas 上的 Preview handler 对它们根本不触发，
        //    「按在控制点上 = 拖点而不是确认曲线」这条保护在触摸路径上会失效。

        private void ArcWindow_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_arcPointerKind != ArcPointerKind.Mouse || _arcDraggingHandle < 0) return;
            MoveArcHandle(_arcDraggingHandle, e.GetPosition(inkCanvas) + _arcGrabOffset);
            e.Handled = true;
        }

        private void ArcWindow_PreviewMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_arcPointerKind != ArcPointerKind.Mouse || _arcDraggingHandle < 0) return;
            MoveArcHandle(_arcDraggingHandle, e.GetPosition(inkCanvas) + _arcGrabOffset);
            CommitArcEdit(true);
            e.Handled = true;
        }

        private void ArcWindow_PreviewStylusMove(object sender, StylusEventArgs e)
        {
            if (_arcPointerKind != ArcPointerKind.Stylus || _arcDraggingHandle < 0) return;
            MoveArcHandle(_arcDraggingHandle, e.GetPosition(inkCanvas) + _arcGrabOffset);
            e.Handled = true;
        }

        private void ArcWindow_PreviewStylusUp(object sender, StylusEventArgs e)
        {
            if (_arcPointerKind != ArcPointerKind.Stylus || _arcDraggingHandle < 0) return;
            MoveArcHandle(_arcDraggingHandle, e.GetPosition(inkCanvas) + _arcGrabOffset);
            CommitArcEdit(true);
            e.Handled = true;
        }

        private void ArcWindow_PreviewTouchMove(object sender, TouchEventArgs e)
        {
            if (_arcPointerKind != ArcPointerKind.Touch || _arcDraggingHandle < 0) return;
            MoveArcHandle(_arcDraggingHandle, e.GetTouchPoint(inkCanvas).Position + _arcGrabOffset);
            e.Handled = true;
        }

        private void ArcWindow_PreviewTouchUp(object sender, TouchEventArgs e)
        {
            if (_arcPointerKind != ArcPointerKind.Touch || _arcDraggingHandle < 0) return;
            MoveArcHandle(_arcDraggingHandle, e.GetTouchPoint(inkCanvas).Position + _arcGrabOffset);
            CommitArcEdit(true);
            e.Handled = true;
        }

        /// <summary>
        /// 拖动中失去鼠标捕获（窗口失焦、被其它窗口抢走等）：按当前位置收尾，
        /// 别让曲线停在「只有预览线」的状态。
        /// </summary>
        private void ArcHandle_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_arcPointerKind != ArcPointerKind.Mouse) return;
            if (_arcDraggingHandle < 0) return;
            CommitArcEdit(true);
        }

        private void ArcHandle_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_arcEdit == null) return;
            var position = e.GetPosition(inkCanvas);
            // 落在点上的按下才处理；落到别处（捕获把外部点击也路由进来）交回画布，不当成拖点
            if (ArcHandleIndexAt(position) < 0) return;
            // 关键顺序：先确认能开始拖动，成功后才建立捕获。
            // 反过来（先释放捕获再尝试拖动）会让另一套输入的按下把刚建立的捕获清掉。
            if (!BeginArcHandleDrag(sender, position, "mouse")) return;
            _arcPointerKind = ArcPointerKind.Mouse;
            // 捕获要设在【实际被拖的那个点】上，不能设在 sender：
            // 旧捕获残留时事件会被路由给上一个点，sender 就不是用户按住的点。
            var target = ArcHandleElementAt(_arcDraggingHandle);
            if (target != null) target.CaptureMouse();
            e.Handled = true;
        }

        private void ArcHandle_TouchDown(object sender, TouchEventArgs e)
        {
            if (_arcEdit == null) return;
            var position = e.GetTouchPoint(inkCanvas).Position;
            if (ArcHandleIndexAt(position) < 0) return;
            // 同 MouseDown：先开始拖动，成功后才捕获。失败时【不动】任何捕获状态，
            // 否则 Windows「触摸→提升为触笔→提升为鼠标」的三套事件会互相拆掉对方的捕获。
            if (!BeginArcHandleDrag(sender, position, "touch")) return;
            _arcPointerKind = ArcPointerKind.Touch;
            var target = ArcHandleElementAt(_arcDraggingHandle);
            if (target != null) target.CaptureTouch(e.TouchDevice);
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
            // 同 MouseDown：先开始拖动，成功后才捕获。
            if (!BeginArcHandleDrag(sender, position, "stylus")) return;
            _arcPointerKind = ArcPointerKind.Stylus;
            var target = ArcHandleElementAt(_arcDraggingHandle);
            if (target != null) target.CaptureStylus();
            e.Handled = true;
        }

        private void ArcHandle_StylusOutOfRange(object sender, StylusEventArgs e)
        {
            // 手写笔抬离感应范围时没有收到 StylusUp（被系统或别的窗口抢走）：按当前位置收尾
            if (_arcPointerKind != ArcPointerKind.Stylus) return;
            if (_arcDraggingHandle < 0) return;
            CommitArcEdit(true);
        }

        #endregion

        #endregion
    }
}
