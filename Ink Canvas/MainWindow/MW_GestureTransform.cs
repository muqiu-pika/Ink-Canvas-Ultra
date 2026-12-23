using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Ink_Canvas.Helpers;

namespace Ink_Canvas
{
    /// <summary>
    /// 画布手势的「预览层」：手势期间不再逐帧烘焙笔迹几何，只维护一个矩阵。
    ///
    /// 以下实测来自原有工程注释，供设计参考（不是本次改动后的复测数据）：
    /// 3000 笔 × 120 点、Release、同一帧内：
    ///   · 已挂到 InkCanvas 上逐条 Stroke.Transform：约 1900 ms/帧
    ///   · 同一变换只改一个 MatrixTransform：            约 0.005 ms/帧
    /// 差距不是「渲染笔画多」本身，而是 InkPresenter 订阅了每一笔的 Invalidated：
    /// 任何几何改动都会触发该笔的几何缓存重建与失效重绘，代价随笔迹数线性增长，
    /// 而手势是每帧都在改，于是 O(笔迹数) × 帧率 = 肉眼可见的长时间卡死。
    ///
    /// 因此做减法：
    ///   1. 整页手势（白板双指平移/缩放/旋转）→ 只挂 inkCanvas.RenderTransform；
    ///   2. 选择手势（拖动选中的一片笔迹）→ 把选中笔迹整体"抬起"成一个 DrawingVisual，
    ///      只改该 visual 的 Transform；松手时再一次性烘焙回真实几何并重新挂回。
    /// 两者都把每帧代价变成与笔迹数无关的常数。
    /// </summary>
    public partial class MainWindow : Window
    {
        #region 整页手势预览（inkCanvas.RenderTransform）

        private readonly MatrixTransform _canvasPreviewTransform = new MatrixTransform(Matrix.Identity);

        /// <summary>尚未烘焙进几何的累计变换（inkCanvas 本地坐标系）。</summary>
        private Matrix _canvasPreviewMatrix = Matrix.Identity;

        /// <summary>手势开始前的累计变换，用于取消时回滚。</summary>
        private Matrix _canvasPreviewMatrixAtGestureStart = Matrix.Identity;

        /// <summary>整页手势期间累计的笔迹粗细缩放（旧实现每帧乘一次，会重复放大）。</summary>
        private double _canvasPreviewWidthScale = 1.0;

        private bool _canvasPreviewAttached;
        private bool _canvasPreviewDirty;
        private bool _canvasPreviewGestureActive;

        /// <summary>
        /// 一次手势内「笔宽缩放」的累计上限（几何累计缩放的同一上限）。
        ///
        /// 笔宽必须与几何用同一个上限：几何允许缩到 40 倍，若笔宽仍卡在 4 倍，
        /// 超过 4 倍的捏合后笔画的粗细比例就与几何脱节（看起来笔迹变形）。
        /// 两者同区间，笔迹的粗细比才能始终跟随缩放。
        /// </summary>
        private const double CanvasPreviewMaxWidthScalePerGesture = 40.0;

        private DispatcherTimer _canvasPreviewFlushTimer;

        internal bool IsCanvasPreviewActive => _canvasPreviewGestureActive;

        internal bool HasPendingCanvasTransform =>
            (_canvasPreviewDirty && !_canvasPreviewMatrix.IsIdentity) || _selectionPreviewActive;

        private void EnsureCanvasPreviewAttached()
        {
            if (_canvasPreviewAttached || inkCanvas == null) return;
            inkCanvas.RenderTransform = _canvasPreviewTransform;
            // 控制点层与画布共用同一个变换：否则双指手势期间
            // e.GetPosition(inkCanvas) 返回逆变换后的坐标，而 Canvas.SetLeft/SetTop 用的是
            // 未变换的 ArcHandlesCanvas 坐标，两者错位 → 控制点命中判定失败、拖不动。
            ArcHandlesCanvas.RenderTransform = _canvasPreviewTransform;
            _canvasPreviewTransform.Matrix = _canvasPreviewMatrix;
            _canvasPreviewAttached = true;
        }

        /// <summary>进入整页手势（第二根手指落下、判定要开始双指操作时）。</summary>
        internal void BeginCanvasPreviewGesture()
        {
            if (_canvasPreviewGestureActive) return;
            CancelScheduledCanvasFlush();
            _canvasPreviewGestureActive = true;
            _canvasPreviewMatrixAtGestureStart = _canvasPreviewMatrix;
            EnsureCanvasPreviewAttached();
        }

        /// <summary>在手势中累积一个增量矩阵（必须是 inkCanvas 本地坐标系）。</summary>
        internal void AccumulateCanvasPreview(Matrix delta)
        {
            if (inkCanvas == null) return;
            EnsureCanvasPreviewAttached();
            _canvasPreviewGestureActive = true;
            _canvasPreviewMatrix = Matrix.Multiply(_canvasPreviewMatrix, delta);
            _canvasPreviewTransform.Matrix = _canvasPreviewMatrix;
            _canvasPreviewDirty = true;
        }

        /// <summary>累计笔迹粗细缩放（只在烘焙时真正写回 DrawingAttributes）。</summary>
        internal void AccumulateCanvasPreviewWidthScale(double factor)
        {
            if (double.IsNaN(factor) || factor <= 0) return;
            _canvasPreviewWidthScale *= factor;
            _canvasPreviewWidthScale = Math.Max(
                1.0 / CanvasPreviewMaxWidthScalePerGesture,
                Math.Min(_canvasPreviewWidthScale, CanvasPreviewMaxWidthScalePerGesture));
        }

        /// <summary>结束整页手势：预览保留在渲染层，稍后在空闲时烘焙。</summary>
        internal void EndCanvasPreviewGesture()
        {
            if (!_canvasPreviewGestureActive) return;
            _canvasPreviewGestureActive = false;
            ScheduleIdleCanvasFlush();
        }

        /// <summary>手势被取消：回滚到手势开始前的状态。</summary>
        internal void CancelCanvasPreviewGesture()
        {
            _canvasPreviewGestureActive = false;
            _canvasPreviewMatrix = _canvasPreviewMatrixAtGestureStart;
            if (_canvasPreviewAttached) _canvasPreviewTransform.Matrix = _canvasPreviewMatrix;
            _canvasPreviewDirty = !_canvasPreviewMatrix.IsIdentity;
        }

        internal void ResetCanvasPreviewToIdentity()
        {
            _canvasPreviewMatrix = Matrix.Identity;
            _canvasPreviewMatrixAtGestureStart = Matrix.Identity;
            _canvasPreviewWidthScale = 1.0;
            if (_canvasPreviewAttached) _canvasPreviewTransform.Matrix = Matrix.Identity;
            _canvasPreviewDirty = false;
        }

        /// <summary>
        /// 空闲时把预览变换烘焙进真实几何。
        /// 放在 ApplicationIdle + 200ms 防抖：手势刚结束不打断手感，
        /// 一旦用户又开始操作就取消，等下一次空闲再补。
        /// </summary>
        private void ScheduleIdleCanvasFlush()
        {
            if (!_canvasPreviewDirty) return;

            CancelScheduledCanvasFlush();
            // 松手后的提交不是可被输入无限推迟的“空闲工作”：在最后一次手势后合批落定一次。
            var timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = InkInteractionPolicy.GestureSettleDelay
            };
            timer.Tick += (s, e) =>
            {
                CancelScheduledCanvasFlush();
                if (_canvasPreviewGestureActive) return;
                try { EnsureCanvasTransformFlushed(); } catch { }
            };
            _canvasPreviewFlushTimer = timer;
            timer.Start();
        }

        private void CancelScheduledCanvasFlush()
        {
            var timer = _canvasPreviewFlushTimer;
            if (timer == null) return;
            _canvasPreviewFlushTimer = null;
            try { timer.Stop(); } catch { }
        }

        /// <summary>
        /// 把预览层的累计变换真正写进笔迹与元素几何，然后把预览层归零。
        /// 只在"下游需要真实坐标"时才调用：保存 / 导出图片 / 切页 / 清空 / 选择 / 撤销。
        /// 代价与笔迹数成正比（一次性），绝不能放进手势帧里。
        /// </summary>
        internal void FlushCanvasTransformToStrokes()
        {
            if (!_canvasPreviewDirty || _canvasPreviewMatrix.IsIdentity)
            {
                ResetCanvasPreviewToIdentity();
                return;
            }

            var matrix = _canvasPreviewMatrix;
            var widthScale = _canvasPreviewWidthScale;
            var sw = Stopwatch.StartNew();

            try
            {
                TransformStrokesOffline(matrix, widthScale);
                ApplyCanvasMatrixToElements(matrix);
                // 弧形控制点也必须跟着变换：曲线笔迹的几何被改写了，
                // 而 _arcEdit 里的三个控制点与采样点若不跟着变，控制点就不再落在曲线上
                // （控制点会与曲线错位，且继续拖动会按旧坐标重建出错的曲线）。
                TransformArcHandles(matrix);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("烘焙画布变换失败 | " + ex.Message, LogHelper.LogType.Warning);
            }
            finally
            {
                ResetCanvasPreviewToIdentity();
            }

            sw.Stop();
            if (sw.ElapsedMilliseconds >= 150)
            {
                LogHelper.WriteLogToFile(
                    $"画布变换烘焙 {sw.ElapsedMilliseconds}ms（笔迹 {inkCanvas?.Strokes.Count ?? 0} 条）",
                    LogHelper.LogType.Event);
            }
        }

        /// <summary>
        /// 离线变换笔迹：先把整个集合从 InkCanvas 上摘下来，让 InkPresenter 的逐笔失效订阅失效，
        /// 变换完再挂回。实测同样 3000 笔，离线变换约 50ms，而挂着时是 1900ms。
        /// </summary>
        private void TransformStrokesOffline(Matrix matrix, double widthScale)
        {
            if (inkCanvas == null) return;
            if (!matrix.HasInverse) return;

            var keep = inkCanvas.Strokes;
            if (keep == null || keep.Count == 0) return;
            // 先结算此前逐笔 manipulation 历史，避免与本次仿射历史双写。
            ToCommitStrokeManipulationHistoryAfterMouseUp();

            var detached = false;
            try
            {
                inkCanvas.Strokes = new StrokeCollection();
                detached = true;
            }
            catch { }

            try
            {
                // 逐笔属性记账在这里没有意义（下面会整体补一条历史），先抑制掉
                var previousSuppress = _suppressAttributeBookkeeping;
                _suppressAttributeBookkeeping = true;
                var previousBulk = _isApplyingHistory;
                _isApplyingHistory = true;
                try
                {
                    var steps = new List<StrokeAffineTransform>(keep.Count);
                    foreach (Stroke stroke in keep)
                    {
                        var da = stroke.DrawingAttributes;
                        double w = da.Width, h = da.Height;
                        if (Math.Abs(widthScale - 1.0) > 0.001)
                        {
                            w = Math.Max(DrawingAttributes.MinWidth, Math.Min(DrawingAttributes.MaxWidth, w * widthScale));
                            h = Math.Max(DrawingAttributes.MinHeight, Math.Min(DrawingAttributes.MaxHeight, h * widthScale));
                        }
                        steps.Add(new StrokeAffineTransform
                        {
                            Stroke = stroke,
                            PointsBefore = stroke.StylusPoints?.Clone(),
                            WidthBefore = da.Width, HeightBefore = da.Height, WidthAfter = w, HeightAfter = h
                        });
                    }
                    // 点集采集器的原生批量变换保留每笔的点格式、压力、PacketDescription。
                    keep.Transform(matrix, false);
                    if (Math.Abs(widthScale - 1.0) > 0.001)
                        foreach (StrokeAffineTransform step in steps)
                        {
                            step.Stroke.DrawingAttributes.Width = step.WidthAfter;
                            step.Stroke.DrawingAttributes.Height = step.HeightAfter;
                        }
                    foreach (StrokeAffineTransform step in steps)
                        step.PointsAfter = step.Stroke.StylusPoints?.Clone();
                    timeMachine.CommitAffineStrokeHistory(steps);
                    foreach (StrokeAffineTransform step in steps)
                    {
                        StrokeInitialHistory[step.Stroke] = step.PointsAfter?.Clone() ?? new StylusPointCollection();
                        if (StrokeManipulationHistory != null) StrokeManipulationHistory.Remove(step.Stroke);
                    }
                }
                finally
                {
                    _isApplyingHistory = previousBulk;
                    _suppressAttributeBookkeeping = previousSuppress;
                }
            }
            finally
            {
                if (detached)
                {
                    try { inkCanvas.Strokes = keep; } catch { }
                }
            }
        }

        /// <summary>
        /// 为一次整页手势补撤销记录。
        /// 记录的是"变换后的点集"作为新值、用矩阵逆推的旧值不可行（会丢精度），
        /// 因此这里直接用当前点集作为基准：下一次手势再覆盖它。
        /// 代价是一次 O(总点数) 的点集克隆，发生在松手之后而不是每帧。
        /// </summary>
        private void CommitCanvasGestureHistory(StrokeCollection strokes, Matrix applied)
        {
            try
            {
                if (strokes == null || strokes.Count == 0) return;
                if (applied.IsIdentity) return;

                var inverse = applied;
                if (inverse.HasInverse)
                {
                    inverse.Invert();
                }
                else
                {
                    return;
                }

                var dict = new Dictionary<Stroke, Tuple<StylusPointCollection, StylusPointCollection>>(strokes.Count);
                foreach (Stroke stroke in strokes)
                {
                    try
                    {
                        var after = stroke.StylusPoints;
                        if (after == null) continue;
                        // 由变换后点集逆推变换前点集：与旧值等价，且不需要在手势期间保存快照
                        var before = new StylusPointCollection(after.Count);
                        foreach (StylusPoint p in after)
                        {
                            var q = inverse.Transform(p.ToPoint());
                            before.Add(new StylusPoint(q.X, q.Y, p.PressureFactor));
                        }
                        dict[stroke] = new Tuple<StylusPointCollection, StylusPointCollection>(before, after);
                    }
                    catch { }
                }

                if (dict.Count > 0)
                {
                    timeMachine.CommitStrokeManipulationHistory(dict, null);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("画布手势撤销记录失败 | " + ex.Message, LogHelper.LogType.Warning);
            }
        }

        private void ApplyCanvasMatrixToElements(Matrix matrix)
        {
            if (inkCanvas == null) return;
            foreach (UIElement element in inkCanvas.Children)
            {
                if (element is Helpers.VisualCanvas) continue; // 预览层不是页面内容
                if (element is FrameworkElement frameworkElement)
                {
                    ApplyElementMatrixTransform(frameworkElement, matrix);
                }
            }
        }

        /// <summary>下游只读几何前调用：确有未烘焙变换时先烘焙。</summary>
        internal void EnsureCanvasTransformFlushed()
        {
            if (_canvasPreviewDirty) FlushCanvasTransformToStrokes();
            if (_selectionPreviewActive) CommitSelectionPreview();
        }

        /// <summary>
        /// 新输入到来时立即落定未完成的预览。
        /// 预览期间笔迹临时不在 inkCanvas.Strokes 里，任何书写/擦除/选区操作都必须先看到真实几何，
        /// 否则会写到"缺了一片笔迹"的画布上。绝大多数情况下这里是两次布尔判断，零成本。
        /// </summary>
        private void FlushGesturePreviewBeforeInput()
        {
            if (!_canvasPreviewDirty && !_selectionPreviewActive) return;
            try { EnsureCanvasTransformFlushed(); } catch { }
        }

        #endregion

        #region 选择手势预览（选中笔迹抬升成 DrawingVisual）

        /// <summary>选择拖动期间：被抬起的原始笔迹（此时已从 inkCanvas.Strokes 移除）。</summary>
        private StrokeCollection _selectionPreviewStrokes;

        /// <summary>抬升前的原始顺序，用于松手后按原图层顺序放回。</summary>
        private StrokeCollection _selectionPreviewOrder;

        /// <summary>抬升时未变换的选区包围盒（inkCanvas 本地坐标）。</summary>
        private Rect _selectionPreviewBaseBounds;

        private DrawingVisual _selectionPreviewVisual;
        private VisualCanvas _selectionPreviewLayer;
        private MatrixTransform _selectionPreviewTransform;
        private Matrix _selectionPreviewMatrix = Matrix.Identity;

        private bool _selectionPreviewActive;

        internal bool IsSelectionPreviewActive => _selectionPreviewActive;

        /// <summary>选择交互开始前先同步落定选择预览，避免带着抬起状态进入新的选区操作。</summary>
        private void EnsureSelectionPreviewCommitted()
        {
            if (_selectionPreviewActive) CommitSelectionPreview();
        }

        /// <summary>手势期间选区包围盒：预览中返回"基础包围盒经矩阵变换后"的结果。</summary>
        private Rect CurrentSelectionBounds()
        {
            if (_selectionPreviewActive)
            {
                var b = _selectionPreviewBaseBounds;
                if (b.IsEmpty) return b;
                var p1 = _selectionPreviewMatrix.Transform(new Point(b.Left, b.Top));
                var p2 = _selectionPreviewMatrix.Transform(new Point(b.Right, b.Bottom));
                return new Rect(p1, p2);
            }
            return inkCanvas.GetSelectionBounds();
        }

        /// <summary>预览期间把选区内容整体抬到一个 DrawingVisual 上，之后每帧只改它的 Transform。</summary>
        private bool BeginSelectionPreviewForGesture()
        {
            if (_selectionPreviewActive) return true;
            if (_canvasPreviewDirty) FlushCanvasTransformToStrokes();
            StrokeCollection selected = inkCanvas.GetSelectedStrokes();
            if (selected == null || selected.Count == 0) return false;

            // 笔数太少时抬升反而更贵（要重画一遍），直接走原路径更省
            if (!InkInteractionPolicy.ShouldUseSelectionPreview(selected.Count, InkInteractionPolicy.CountPoints(selected))) return false;

            BeginSelectionPreview(selected);
            return _selectionPreviewActive;
        }

        /// <summary>预览期间把选区内容整体抬到一个 DrawingVisual 上，之后每帧只改它的 Transform。</summary>
        private void BeginSelectionPreview(StrokeCollection selected)
        {
            if (_selectionPreviewActive || inkCanvas == null) return;
            if (selected == null) selected = inkCanvas.GetSelectedStrokes();
            if (selected.Count == 0) return;

            // 与 SelectionChanged 共用同一套可视化树抑制逻辑，避免反射私有字段在
            // 不同 .NET/WPF 版本下失效，或只隐藏视觉但仍参与逐笔几何计算。
            HideInkCanvasNativeSelectionAdorner();

            try
            {
                _selectionPreviewBaseBounds = selected.GetBounds();
                _selectionPreviewMatrix = Matrix.Identity;
                _selectionPreviewWidthScale = 1.0;

                // 记录原始顺序与起始点（撤销用），此时仍是连续内存，代价与选中数成正比
                // 不能直接持有 InkCanvas.Strokes：移除选中笔迹时它会被同一实例修改，
                // 导致“原始顺序”快照被就地改写；提交时按这份集合放回会打乱图层顺序。
                _selectionPreviewOrder = new StrokeCollection();
                foreach (Stroke stroke in inkCanvas.Strokes)
                {
                    _selectionPreviewOrder.Add(stroke);
                }
                // 每次提交的一段撤销记录保存紧凑矩阵与笔宽；无须另存整份起点集。

                var visual = new DrawingVisual();
                using (DrawingContext dc = visual.RenderOpen())
                {
                    foreach (Stroke stroke in selected)
                    {
                        try { stroke.Draw(dc, stroke.DrawingAttributes); } catch { }
                    }
                }
                var transform = new MatrixTransform(Matrix.Identity);
                visual.Transform = transform;

                var layer = new VisualCanvas(visual) { IsHitTestVisible = false };

                // 抬起：从真实集合里一次性移除（批量移除是常数级开销）
                // 先置位再移除，让 StrokesOnStrokesChanged 把抬升/放回识别为预览内部操作，
                // 不对每笔做 StylusPoints.Clone() 和全量选中扫描。
                _selectionPreviewActive = true;
                SetStrokeHistoryPreviewBarrier(true);
                inkCanvas.Strokes.Remove(selected);
                inkCanvas.Children.Add(layer);

                _selectionPreviewStrokes = selected;
                _selectionPreviewVisual = visual;
                _selectionPreviewLayer = layer;
                _selectionPreviewTransform = transform;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("选择预览抬升失败 | " + ex.Message, LogHelper.LogType.Warning);
                EndSelectionPreviewAbort();
            }
        }

        /// <summary>选择手势中的增量矩阵，每帧只改一个 Transform。</summary>
        internal void AccumulateSelectionPreview(Matrix delta)
        {
            if (!_selectionPreviewActive) return;
            _selectionPreviewGeneration++;
            CancelScheduledSelectionCommit();
            _selectionPreviewMatrix = Matrix.Multiply(_selectionPreviewMatrix, delta);
            if (_selectionPreviewTransform != null) _selectionPreviewTransform.Matrix = _selectionPreviewMatrix;
        }

        internal Matrix SelectionPreviewMatrix => _selectionPreviewMatrix;

        /// <summary>选择手势中累计笔宽缩放（烘焙时一次性写回，避免每帧 ×N 次属性写入）。</summary>
        internal void AccumulateSelectionPreviewWidthScale(double factor)
        {
            if (double.IsNaN(factor) || factor <= 0) return;
            _selectionPreviewGeneration++;
            CancelScheduledSelectionCommit();
            _selectionPreviewWidthScale *= factor;
            _selectionPreviewWidthScale = Math.Max(0.05, Math.Min(_selectionPreviewWidthScale, 20.0));
        }

        private double _selectionPreviewWidthScale = 1.0;

        private DispatcherTimer _selectionCommitTimer;
        private int _selectionPreviewGeneration;
        private bool IsSelectionPreviewMatrixIdentity() => _selectionPreviewMatrix.IsIdentity && Math.Abs(_selectionPreviewWidthScale - 1.0) <= 0.001;


        /// <summary>
        /// 同步落定选择预览，避免抬出的笔迹在松手后仍停留在 inkCanvas.Strokes 之外。
        /// </summary>
        private void ScheduleSelectionPreviewCommit()
        {
            if (!_selectionPreviewActive) return;
            CancelScheduledSelectionCommit();
            try
            {
                CommitSelectionPreview();
                OnSelectionTransformCommitted();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("选择预览提交失败 | " + ex.Message, LogHelper.LogType.Warning);
                EndSelectionPreviewAbort();
            }
        }

        private void CancelScheduledSelectionCommit()
        {
            var timer = _selectionCommitTimer;
            if (timer == null) return;
            _selectionCommitTimer = null;
            try { timer.Stop(); } catch { }
        }

        /// <summary>
        /// 结束选择手势：把预览矩阵烘焙回被抬起的笔迹，按原图层顺序放回画布，
        /// 并补一条撤销记录（旧实现靠每帧 StylusPointsChanged 攒，代价极高）。
        /// </summary>
        private void CommitSelectionPreview()
        {
            if (!_selectionPreviewActive || inkCanvas == null) return;
            CancelScheduledSelectionCommit();
            var lifted = _selectionPreviewStrokes;
            var order = _selectionPreviewOrder;
            var matrix = _selectionPreviewMatrix;
            var widthScale = _selectionPreviewWidthScale;
            var sw = Stopwatch.StartNew();
            try
            {
                _currentCommitType = CommitReason.CodeInput;
                RemoveSelectionPreviewLayer();
                if (lifted != null && lifted.Count > 0 && (!matrix.IsIdentity || Math.Abs(widthScale - 1.0) > 0.001))
                {
                    if (!matrix.HasInverse)
                    {
                        EndSelectionPreviewAbort(); return;
                    }
                    bool priorApply = _isApplyingHistory;
                    bool priorSuppress = _suppressAttributeBookkeeping;
                    var priorManipulationHistory = StrokeManipulationHistory;
                    _suppressAttributeBookkeeping = true;
                    StrokeManipulationHistory = null; // 显式事务期间关闭旧的逐笔备份。
                    _isApplyingHistory = true;
                    var steps = new List<StrokeAffineTransform>(lifted.Count);
                    try
                    {
                        foreach (Stroke stroke in lifted)
                        {
                            if (stroke == null) continue;
                            var da = stroke.DrawingAttributes;
                            double w = da.Width, h = da.Height;
                            if (Math.Abs(widthScale - 1.0) > 0.001)
                            {
                                w = Math.Max(DrawingAttributes.MinWidth, Math.Min(DrawingAttributes.MaxWidth, w * widthScale));
                                h = Math.Max(DrawingAttributes.MinHeight, Math.Min(DrawingAttributes.MaxHeight, h * widthScale));
                            }
                            steps.Add(new StrokeAffineTransform
                            {
                                Stroke = stroke,
                                PointsBefore = stroke.StylusPoints?.Clone(),
                                WidthBefore = da.Width, HeightBefore = da.Height, WidthAfter = w, HeightAfter = h
                            });
                        }
                        // 点集的 Transform 采用非重分配路径，但每个笔尖的 DrawingAttributes 是独立对象。
                        // 保存的矩阵/宽度已在上方捕获，提交前把离页选中集换成新属性对象，避免原地修改
                        // 撤销记录所引用属性的实例。从新的真值克隆，直接得到本步骤的 after 值。
                        foreach (Stroke stroke in lifted)
                        {
                            if (stroke == null) continue;
                            stroke.DrawingAttributes = stroke.DrawingAttributes.Clone();
                        }
                        if (!matrix.IsIdentity) lifted.Transform(matrix, false);
                        foreach (StrokeAffineTransform step in steps)
                        {
                            step.PointsAfter = step.Stroke.StylusPoints?.Clone();
                            if (Math.Abs(widthScale - 1.0) > 0.001)
                            {
                                step.Stroke.DrawingAttributes.Width = step.WidthAfter;
                                step.Stroke.DrawingAttributes.Height = step.HeightAfter;
                            }
                        }
                        if (steps.Count > 0) timeMachine.CommitAffineStrokeHistory(steps);
                    }
                    finally
                    {
                        _isApplyingHistory = priorApply;
                        _suppressAttributeBookkeeping = priorSuppress;
                        StrokeManipulationHistory = priorManipulationHistory;
                    }
                }
                if (lifted != null && lifted.Count > 0)
                {
                    if (order == null || order.Count == 0)
                    {
                        inkCanvas.Strokes.Add(lifted);
                    }
                    else
                    {
                    // 只替换选中块在原位置：未选中的笔与 InkPresenter 不经历整个集合替换。
                    int index = 0;
                    var liftedSet = new HashSet<Stroke>(lifted);
                    foreach (Stroke original in order)
                    {
                        if (liftedSet.Contains(original))
                        {
                            if (!inkCanvas.Strokes.Contains(original))
                                inkCanvas.Strokes.Insert(Math.Min(index, inkCanvas.Strokes.Count), original);
                            index++;
                        }
                        else if (inkCanvas.Strokes.Contains(original)) index++;
                    }
                    foreach (Stroke inserted in lifted)
                    {
                        if (!inkCanvas.Strokes.Contains(inserted))
                            inkCanvas.Strokes.Add(inserted);
                    }
                    }
                    try { inkCanvas.Select(lifted); } catch { }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("提交选择预览失败 | " + ex.Message, LogHelper.LogType.Warning);
                EndSelectionPreviewAbort();
            }
            finally
            {
                var restored = lifted;
                _currentCommitType = CommitReason.UserInput;
                _selectionPreviewActive = false;
                _selectionPreviewMatrix = Matrix.Identity;
                _selectionPreviewWidthScale = 1.0;
                _selectionPreviewStrokes = null;
                _selectionPreviewOrder = null;
                // 在几何/集合都已落定之后恢复逐笔历史监听，基线是已提交的真实点集。
                if (inkCanvas != null)
                    SetStrokeHistoryPreviewBarrier(false, restored);
            }
            sw.Stop();
            if (sw.ElapsedMilliseconds >= 150)
                LogHelper.WriteLogToFile($"选择几何提交 {sw.ElapsedMilliseconds}ms（笔迹 {lifted?.Count ?? 0} 条）", LogHelper.LogType.Event);
        }
        /// <summary>放弃本次选择变换，恢复原样。</summary>
        private void EndSelectionPreviewAbort()
        {
            try
            {
                RemoveSelectionPreviewLayer();
                if (_selectionPreviewOrder != null && _selectionPreviewOrder.Count > 0)
                {
                    var restored = new StrokeCollection();
                    foreach (Stroke stroke in _selectionPreviewOrder)
                    {
                        restored.Add(stroke);
                    }
                    inkCanvas.Strokes = restored;
                }
                else if (_selectionPreviewStrokes != null && _selectionPreviewStrokes.Count > 0)
                {
                    inkCanvas.Strokes.Add(_selectionPreviewStrokes);
                }
            }
            catch { }
            finally
            {
                var restored = _selectionPreviewStrokes;
                _selectionPreviewActive = false;
                _selectionPreviewStrokes = null;
                _selectionPreviewOrder = null;
                _selectionPreviewMatrix = Matrix.Identity;
                if (inkCanvas != null) SetStrokeHistoryPreviewBarrier(false, restored);
            }
        }

        /// <summary>选择变换刚提交后刷新选框/把手/悬浮条的位置（几何已变，需要重算）。</summary>
        private void OnSelectionTransformCommitted()
        {
            try
            {
                UpdateSelectionDisplay();
                UpdateBorderStrokeSelectionControlLocation();
            }
            catch { }
        }

        private void RemoveSelectionPreviewLayer()
        {
            try
            {
                if (_selectionPreviewLayer != null)
                {
                    inkCanvas.Children.Remove(_selectionPreviewLayer);
                }
            }
            catch { }
            _selectionPreviewLayer = null;
            _selectionPreviewVisual = null;
            _selectionPreviewTransform = null;
        }

        private void CommitSelectionPreviewHistory(Dictionary<Stroke, StylusPointCollection> before)
        {
            if (before == null || before.Count == 0) return;
            try
            {
                var dict = new Dictionary<Stroke, Tuple<StylusPointCollection, StylusPointCollection>>(before.Count);
                foreach (var pair in before)
                {
                    if (pair.Key == null || pair.Value == null) continue;
                    if (!inkCanvas.Strokes.Contains(pair.Key)) continue;
                    dict[pair.Key] = new Tuple<StylusPointCollection, StylusPointCollection>(
                        pair.Value, pair.Key.StylusPoints.Clone());
                }
                if (dict.Count > 0)
                {
                    timeMachine.CommitStrokeManipulationHistory(dict, null);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("选择变换撤销记录失败 | " + ex.Message, LogHelper.LogType.Warning);
            }
        }

        #endregion
    }
}
