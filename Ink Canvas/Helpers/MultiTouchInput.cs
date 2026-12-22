using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ink_Canvas.Helpers
{
    public class VisualCanvas : FrameworkElement
    {
        // 预览层可承载多个视觉对象：活动笔段（构造传入）+ 已封存的分段笔迹。
        // 每段只渲染一次，长笔画书写时不再每帧全量重绘。
        private readonly List<Visual> _visuals = new List<Visual>();

        protected override Visual GetVisualChild(int index)
        {
            return _visuals[index];
        }

        protected override int VisualChildrenCount => _visuals.Count;

        public VisualCanvas(DrawingVisual visual)
        {
            AddVisual(visual);
            IsHitTestVisible = false;
            Focusable = false;
        }

        public void AddVisual(Visual visual)
        {
            if (visual == null) return;
            _visuals.Add(visual);
            AddVisualChild(visual);
        }

        /// <summary>
        /// 用新的视觉对象整体替换已有内容（网格纸这类"每次全量重画"的静态层用）：
        /// 避免每次 Clear + Add 造成视觉树反复增删，替换后仍只有一个子节点。
        /// </summary>
        public void ReplaceVisual(Visual visual)
        {
            if (visual == null) return;

            if (_visuals.Count == 0)
            {
                AddVisual(visual);
                return;
            }

            var old = _visuals[0];
            if (ReferenceEquals(old, visual)) return;

            RemoveVisualChild(old);
            _visuals.Clear();
            _visuals.Add(visual);
            AddVisualChild(visual);
        }
    }

    public class StrokeVisual : DrawingVisual
    {
        /// <summary>
        ///     附加属性标记：该笔迹的 PressureFactor 已在预览采样阶段实时模拟完成，
        ///     收笔处理（inkCanvas_StrokeCollected）据此跳过旧的"收笔后按速度重算压感"逻辑。
        ///     相比原先"压力值≠0.5 就当作硬件压感"的猜测，这是显式契约：
        ///     即使实时模拟结果恰为 0.5（中速区间），也不会被误判后二次重算，
        ///     从根上保证"预览所见 = 最终笔迹"一致。
        /// </summary>
        public static readonly Guid PressureSimulatedPropertyId =
            new Guid("7F4C9E12-3A6B-4D58-B2E1-9C0D5A8F6E74");

        /// <summary>给笔迹打上"压感已实时模拟"标记（供收笔处理识别）。</summary>
        public static void MarkPressureSimulated(Stroke stroke)
        {
            if (stroke == null) return;
            try
            {
                if (!stroke.ContainsPropertyData(PressureSimulatedPropertyId))
                    stroke.AddPropertyData(PressureSimulatedPropertyId, true);
            }
            catch { }
        }

        /// <summary>查询笔迹是否已在采样阶段完成压感模拟。</summary>
        public static bool IsPressureSimulated(Stroke stroke)
        {
            if (stroke == null) return false;
            try
            {
                return stroke.ContainsPropertyData(PressureSimulatedPropertyId)
                    && stroke.GetPropertyData(PressureSimulatedPropertyId) is bool flag && flag;
            }
            catch { return false; }
        }

        public StrokeVisual() : this(new DrawingAttributes()
        {
            Color = Colors.Red,
            //FitToCurve = true,
            Width = 3,
            Height = 3
        })
        {
        }

        public StrokeVisual(DrawingAttributes drawingAttributes)
        {
            _drawingAttributes = drawingAttributes;
        }

        public Stroke Stroke { set; get; }

        private Stroke _currentStroke;
        private readonly StrokeCollection _strokes = new StrokeCollection();
        private StylusPoint? _lastPoint = null;
        private int _lastTick = -1;
        private const double MaxGapDistance = 100.0;
        private const int ShortTimeMs = 30;
        private const double MinPointDistance = 0.6;
        private bool _redrawScheduled = false;

        // 增量渲染：活动笔段的点数达到阈值即"封存"为独立 DrawingVisual（只渲染一次），
        // 之后每帧节流重绘只处理活动笔段，避免长笔画时 O(n²) 的全量重绘造成墨迹延迟。
        private const int ChunkPointThreshold = 64;
        private readonly List<DrawingVisual> _sealedChunks = new List<DrawingVisual>();

        // ==== 实时模拟压感（InkStyle=1）====
        // 原先在收笔后（StrokeCollected）对整条笔迹按点速重算压感，导致"书写中看到的预览
        // 与抬笔后的最终粗细不一致"。现在点到达时实时算压感写进采样点：预览层 Stroke.Draw
        // 与最终笔迹共用同一批 StylusPoints，抬笔交接瞬间不再"变样"。
        // 速度平滑采用 FIR 加权（{0.05,0.05,0.1,0.8}，新点权重最大、旧点递减），
        // 速度→压感曲线沿用 ICU 既有的分段公式，观感与原收笔后重算一致。
        private const double SimulatedPressureMin = 0.05;
        private static readonly double[] SpeedFirWeights = { 0.05, 0.05, 0.1, 0.8 };
        private readonly List<double> _speedHistory = new List<double>(SpeedFirWeights.Length);

        // ==== 墨迹预测 ====
        // 用活动段最近 3 个真实点做一阶/二阶差分运动学外推，低透明度画 1-2 个预测点在笔尖前方。
        // 纯显示层：预测点不写入笔迹，真实点到达后整段重算，预测自然被纠偏（外推显示的通用思路）。
        // 外推参数按触笔采样率折算：约 130Hz 的采样间隔对应 1-2 个预测点@8ms 步长。
        private const bool EnableInkPrediction = true;
        private const double PredictionStepMs = 8.0;
        private const int MaxPredictedPoints = 2;
        private const double MaxPredictedLengthPx = 12.0;   // 外推长度封顶，防速度突变甩线
        private const double PredictionOpacity = 0.4;
        private const double PredictionStallMs = 50.0;      // 平均点间隔超过该值视为停笔，不预测
        private readonly List<int> _pointTicks = new List<int>();   // 活动段各点时间戳，与 StylusPoints 一一对应

        // ==== 跨线程动态渲染（专用 STA 渲染线程 + HostVisual/VisualTarget 桥接，WPF 标准跨线程视觉方案）====
        // 活动笔段的逐帧重绘从 UI 线程迁到独立渲染线程：UI 线程只做"点快照"（毫秒级），
        // 渲染线程在自己 Dispatcher 上重建预览笔迹并整帧替换。这样帧渲染不再与布局/输入
        // 竞争 UI 线程。
        // 安全设计：初始化全程非阻塞；渲染线程任何异常置 _rtBroken 全局回退，之后所有笔画
        // 走原 UI 线程重绘路径（最坏情况=改动前行为）。
        // volatile：以上字段由渲染线程写、UI 线程读（或反之），必须保证跨线程可见性，
        // 否则 JIT/CPU 缓存可能让 UI 线程长期读到旧值（如 _rtReady 永远 false 导致回退失效、
        // 或 _rtRootVisual 读到旧引用导致帧推到已失效的视觉树上）。
        private static volatile Dispatcher _rtDispatcher;      // 渲染线程 Dispatcher（懒启动）
        private static volatile bool _rtStarting;             // 渲染线程正在启动（首个1-2帧走UI线程回退）
        private static volatile bool _rtBroken;               // 渲染线程故障 → 全局回退 UI 线程渲染

        private const bool EnableCrossThreadPreview = true;   // 总开关（异常时自动失效，见 _rtBroken）

        /// <summary>渲染线程单帧数据：UI 线程产出、渲染线程消费，无共享可变对象。
        /// 绘制属性以基元字段传递（DrawingAttributes 非 Freezable、不可冻结跨线程），
        /// 渲染线程侧用基元重建 DrawingAttributes。</summary>
        private sealed class RtFrame
        {
            public StylusPoint[] Points;
            public int[] Ticks;         // 与 Points 一一对应（墨迹预测用），无时间戳时为 null
            public Color Color;
            public double Width;
            public double Height;
            public bool FitToCurve;
            public bool IgnorePressure;
            public bool IsHighlighter;
        }

        private HostVisual _rtHostVisual;      // UI 线程创建，挂为本视觉子节点（桥接到渲染线程内容）
        private volatile ContainerVisual _rtRootVisual; // 渲染线程创建（VisualTarget.RootVisual），UI 线程读
        private volatile VisualTarget _rtVisualTarget;  // 渲染线程创建并持有；是 DispatcherObject，只能在渲染线程 Dispose
        private bool _rtInitRequested;
        private volatile bool _rtReady;        // 渲染线程置 true，UI 线程读；volatile 保证交接可见
        private readonly object _rtFrameLock = new object();
        private RtFrame _rtPendingFrame;
        private bool _rtFrameQueued;
        // UI 线程同步等待渲染线程的超时上限：正常一帧渲染 <2ms，500ms 已极宽松；
        // 超时视为渲染线程不可信（慢/卡死），全局回退 UI 线程渲染，避免 UI 线程被拖住
        private const int RtInvokeTimeoutMs = 500;

        /// <summary>承载本视觉的预览容器；封存的分段笔迹会追加到这里（可为 null，仅测试场景）。</summary>
        public VisualCanvas HostCanvas { get; set; }

        public StrokeCollection StrokeCollection => _strokes;

        /// <summary>
        ///     在笔迹中添加点。
        /// </summary>
        /// <returns>true 表示本批输入中确实加入了新点，调用方据此决定是否重绘，避免空帧重绘。</returns>
        public bool Add(StylusPoint point)
        {
            var now = Environment.TickCount;

            if (_currentStroke == null)
            {
                BeginNewStroke(point, now);
                _lastPoint = point;
                _lastTick = now;
                return true;
            }

            double dist = 0.0;
            int dt = 0;
            if (_lastPoint.HasValue)
            {
                var lp = _lastPoint.Value;
                var dx = point.X - lp.X;
                var dy = point.Y - lp.Y;
                dist = Math.Sqrt(dx * dx + dy * dy);
                dt = (_lastTick < 0) ? 0 : (now - _lastTick);
            }

            // 若在极短时间内跨越了较远距离，则视为断线，开启新笔段
            if (dt >= 0 && dt <= ShortTimeMs && dist >= MaxGapDistance)
            {
                // 旧笔段不会再增长：立即封存，仅活动笔段参与后续重绘
                SealCurrentStroke(false);
                BeginNewStroke(point, now);
            }
            else if (_lastPoint.HasValue && dist < MinPointDistance)
            {
                // 去冗余：与上一实际点距离过近的采样点直接丢弃。
                // 仍刷新 _lastPoint/_lastTick（保持最新），避免误触断线判定，
                // 同时让后续点重新计算距离。分叉开的点不受影响（其 dist 已足够大）。
                _lastPoint = point;
                _lastTick = now;
                return false;
            }
            else
            {
                // 实时模拟压感命中时给本段打显式标记，收笔处理据此跳过旧的按速度重算，
                // 保证"预览=最终"（即使模拟结果恰为 0.5 也不被二次重算误伤）
                bool simulated = ShouldSimulatePressure(point);
                _currentStroke.StylusPoints.Add(ApplySimulatedPressure(point, dist, dt));
                if (simulated) MarkPressureSimulated(_currentStroke);
                _pointTicks.Add(now);

                // 达到分段阈值：封存当前笔段，并以最后一点为起点延续新笔段（视觉上无缝衔接）
                if (_currentStroke.StylusPoints.Count >= ChunkPointThreshold)
                {
                    SealCurrentStroke(true);
                }
            }

            _lastPoint = point;
            _lastTick = now;
            return true;
        }

        /// <summary>开启一个新活动笔段：清空压感平滑历史与点时间戳（与 StylusPoints 保持一一对应）。</summary>
        private void BeginNewStroke(StylusPoint point, int now)
        {
            var collection = new StylusPointCollection { point };
            _currentStroke = new Stroke(collection) { DrawingAttributes = _drawingAttributes };
            _strokes.Add(_currentStroke);
            if (Stroke == null) Stroke = _currentStroke; // 保持兼容：首段作为 Stroke 属性
            _pointTicks.Clear();
            _pointTicks.Add(now);
            _speedHistory.Clear();
        }

        /// <summary>是否存在真实硬件压感变化（与 community HasRealPressureVariation 同阈值）。</summary>
        private static bool HasRealPressureVariation(StylusPoint point)
        {
            float p = point.PressureFactor;
            return !float.IsNaN(p) && !float.IsInfinity(p) && p > 0f && Math.Abs(p - 0.5f) > 0.02f;
        }

        /// <summary>当前点/画笔是否满足实时压感模拟条件（与收笔打标共用，避免条件漂移）。</summary>
        private bool ShouldSimulatePressure(StylusPoint point)
        {
            var canvas = MainWindow.Settings?.Canvas;
            if (canvas == null || canvas.DisablePressure) return false;
            // 荧光笔不做压感模拟
            if (_drawingAttributes.IsHighlighter) return false;
            // 真实硬件压感永远直通，绝不被速度模拟覆盖
            if (HasRealPressureVariation(point)) return false;
            if (canvas.PenPressureWidthMode == 2) return false;  // 固定粗细
            if (canvas.PenPressureWidthMode == 1) return true;   // 显式模拟笔锋
            return canvas.InkStyle == 1;                          // 兼容旧「速率笔锋」
        }

        /// <summary>
        ///     实时模拟压感：InkStyle=1 且无硬件压感时，按点速度实时计算 PressureFactor 写回采样点。
        ///     预览与最终笔迹共用同一批 StylusPoints，抬笔后不再"变样"；真硬件笔压非默认值时直通不模拟。
        /// </summary>
        private StylusPoint ApplySimulatedPressure(StylusPoint point, double dist, int dt)
        {
            if (!ShouldSimulatePressure(point)) return point;

            double speed = dt > 0 ? dist / dt : 0.0;   // px/ms；dt=0 视为静止

            // FIR 平滑：速度毛刺不直接变成粗细毛刺（历史不足 4 点时按可用权重归一）
            _speedHistory.Add(speed);
            if (_speedHistory.Count > SpeedFirWeights.Length) _speedHistory.RemoveAt(0);
            double smoothed = 0, weightSum = 0;
            int offset = SpeedFirWeights.Length - _speedHistory.Count;
            for (int i = 0; i < _speedHistory.Count; i++)
            {
                smoothed += SpeedFirWeights[offset + i] * _speedHistory[i];
                weightSum += SpeedFirWeights[offset + i];
            }
            if (weightSum > 0) smoothed /= weightSum;

            // ICU InkStyle=1 既有的速度→压感分段曲线（慢=浓、快=细，观感与原收笔后重算一致）
            double pressure;
            if (smoothed >= 0.25) pressure = 0.5 - 0.3 * (Math.Min(smoothed, 1.5) - 0.3) / 1.2;
            else if (smoothed >= 0.05) pressure = 0.5;
            else pressure = 0.5 + 0.4 * (0.05 - smoothed) / 0.05;
            pressure = Math.Max(SimulatedPressureMin, Math.Min(1.0, pressure));

            point.PressureFactor = (float)pressure;
            return point;
        }

        /// <summary>
        ///     把当前活动笔段渲染为独立 DrawingVisual 并封存；seedWithLastPoint 时以最后一点延续新笔段。
        /// </summary>
        private void SealCurrentStroke(bool seedWithLastPoint)
        {
            if (_currentStroke == null) return;

            try
            {
                var chunk = new DrawingVisual();
                using (var dc = chunk.RenderOpen())
                {
                    _currentStroke.Draw(dc);
                }
                _sealedChunks.Add(chunk);
                HostCanvas?.AddVisual(chunk);
            }
            catch (Exception ex)
            {
                // 墨迹核心路径：封段失败意味着该段笔迹预览丢失，必须留痕
                LogHelper.WriteLogToFile("笔迹分段封存失败 | " + ex.Message, LogHelper.LogType.Warning);
            }

            if (seedWithLastPoint && _lastPoint.HasValue)
            {
                var collection = new StylusPointCollection { _lastPoint.Value };
                _currentStroke = new Stroke(collection) { DrawingAttributes = _drawingAttributes };
                _strokes.Add(_currentStroke);
                // 新活动段以最后一点为起点：时间戳同步重置，与 StylusPoints 保持一一对应
                _pointTicks.Clear();
                _pointTicks.Add(_lastTick);
                _speedHistory.Clear();
            }
            else
            {
                _currentStroke = null;
            }
        }

        public void Redraw()
        {
            // 渲染线程模式：活动段由渲染线程绘制，UI 线程不再重复 RenderOpen（避免同帧双重绘制）。
            // 但抬笔交接路径会调用本方法作为"同步完整重绘"：此时必须把最后一帧推到渲染线程
            // 并等待其完成，否则 _rtPendingFrame 里可能还是上一个触笔点的旧快照，
            // 交接瞬间真笔迹（含全部点）已上屏、预览却停在旧帧，出现线尾跳变/残帧。
            if (_rtReady && !_rtBroken)
            {
                PostRtFrameSync();
                return;
            }
            if (_rtBroken && _rtHostVisual != null)
            {
                // 渲染线程故障后回退 UI 线程渲染：移除桥接子视觉，避免残留的最后一帧叠加显示
                try { this.Children.Remove(_rtHostVisual); } catch { }
                _rtHostVisual = null;
                _rtReady = false;
                DisposeRtVisualTarget();
            }
            try
            {
                using (var dc = RenderOpen())
                {
                    // 已封存的笔段由各自的 DrawingVisual 呈现（只渲染一次），
                    // 这里只需重绘尚未封存的活动笔段
                    if (_currentStroke != null)
                    {
                        _currentStroke.Draw(dc);
                        if (EnableInkPrediction) DrawPredictedTip(dc);
                    }
                }
            }
            catch (Exception ex)
            {
                // 墨迹核心路径：预览重绘失败要留痕（失败后下一帧会自动重试）
                LogHelper.WriteLogToFile("笔迹预览重绘失败 | " + ex.Message, LogHelper.LogType.Warning);
            }
        }

        /// <summary>
        ///     墨迹预测：用活动段最近 3 个真实点做一阶/二阶差分运动学外推，
        ///     以低透明度把 1-2 个预测点画在笔尖前方，抵消输入管线的固有延迟。
        ///     纯显示层：不写入笔迹，真实点到达后整段重算即隐式纠偏；封段/抬笔自然消失。
        /// </summary>
        private void DrawPredictedTip(DrawingContext dc)
        {
            if (_pointTicks.Count != _currentStroke.StylusPoints.Count) return;
            DrawPredictedTipCore(dc, _currentStroke.StylusPoints, _pointTicks.ToArray(),
                _drawingAttributes.Color, _drawingAttributes.Width);
        }

        /// <summary>预测笔尖的核心实现：UI 线程回退路径与渲染线程共用（输入均为只读快照）。</summary>
        private static void DrawPredictedTipCore(DrawingContext dc, IList<StylusPoint> points, int[] ticks,
            Color color, double baseWidth)
        {
            if (points == null || ticks == null || points.Count < 3 || ticks.Length != points.Count) return;

            int i2 = points.Count - 1, i1 = points.Count - 2, i0 = points.Count - 3;
            double dt1 = ticks[i1] - ticks[i0];
            double dt2 = ticks[i2] - ticks[i1];
            double avgDt = (dt1 + dt2) / 2.0;
            // 停笔/时钟异常时不预测：外推静止的笔尖只会画出噪点
            if (avgDt <= 0 || avgDt > PredictionStallMs) return;

            var p0 = points[i0];
            var p1 = points[i1];
            var p2 = points[i2];

            // 各轴速度（相邻两窗口一阶差分的平均）与加速度（二阶差分），单位 px/ms、px/ms²
            double vx = ((p2.X - p1.X) / dt2 + (p1.X - p0.X) / dt1) / 2.0;
            double vy = ((p2.Y - p1.Y) / dt2 + (p1.Y - p0.Y) / dt1) / 2.0;
            double ax = (p2.X - 2 * p1.X + p0.X) / (dt1 * dt2);
            double ay = (p2.Y - 2 * p1.Y + p0.Y) / (dt1 * dt2);

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(p2.X, p2.Y), false, false);
                double x = p2.X, y = p2.Y, length = 0;
                for (int j = 1; j <= MaxPredictedPoints; j++)
                {
                    double t = PredictionStepMs * j;
                    double nx = p2.X + vx * t + 0.5 * ax * t * t;
                    double ny = p2.Y + vy * t + 0.5 * ay * t * t;
                    length += Math.Sqrt((nx - x) * (nx - x) + (ny - y) * (ny - y));
                    if (length > MaxPredictedLengthPx) break;
                    ctx.LineTo(new Point(nx, ny), true, false);
                    x = nx;
                    y = ny;
                }
            }
            geometry.Freeze();

            dc.PushOpacity(PredictionOpacity);
            var pen = new Pen(new SolidColorBrush(color), Math.Max(1.0, baseWidth * 0.6));
            pen.Freeze();
            dc.DrawGeometry(null, pen, geometry);
            dc.Pop();
        }

        /// <summary>
        ///     节流重绘：在渲染优先级安排一次重绘，避免每次移动都立即重绘。
        ///     渲染线程就绪时把帧推送到渲染线程（UI 线程只做快照）；未就绪/故障时回退 UI 线程重绘。
        /// </summary>
        public void RedrawThrottled()
        {
            if (_redrawScheduled) return;
            _redrawScheduled = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                _redrawScheduled = false;
                if (EnableCrossThreadPreview && !_rtBroken && !_rtReady) TryInitRtAsync();
                if (_rtReady && !_rtBroken)
                {
                    PostRtFrame();
                }
                else
                {
                    Redraw();
                }
            }));
        }

        // ==== 跨线程渲染实现 ====

        /// <summary>懒启动渲染线程（STA + 独立 Dispatcher）；启动期间前 1-2 帧走 UI 线程回退，不阻塞。</summary>
        private static void TryStartRenderThread()
        {
            if (_rtDispatcher != null || _rtBroken || _rtStarting) return;
            _rtStarting = true;
            try
            {
                var thread = new Thread(() =>
                {
                    try
                    {
                        _rtDispatcher = Dispatcher.CurrentDispatcher;
                        Dispatcher.Run();
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile("InkPreviewRenderer 线程异常，全局回退 UI 线程渲染 | " + ex.Message,
                            LogHelper.LogType.Warning);
                    }
                    finally { _rtBroken = true; }
                })
                { Name = "InkPreviewRenderer", IsBackground = true, Priority = ThreadPriority.Highest };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                LogHelper.WriteLogToFile("InkPreviewRenderer 渲染线程已启动", LogHelper.LogType.Trace);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("渲染线程启动失败，回退 UI 线程渲染 | " + ex.Message, LogHelper.LogType.Warning);
                _rtBroken = true;
            }
        }

        /// <summary>非阻塞初始化本视觉的 HostVisual/VisualTarget 桥接；未就绪期间该笔走 UI 线程回退。</summary>
        private void TryInitRtAsync()
        {
            if (_rtBroken || _rtReady || _rtInitRequested) return;
            TryStartRenderThread();
            var dispatcher = _rtDispatcher;
            if (dispatcher == null) return; // 渲染线程尚未就绪：本帧走 UI 线程回退
            _rtInitRequested = true;
            try
            {
                // HostVisual 在 UI 线程创建并挂为本视觉子节点；VisualTarget 必须在渲染线程创建
                _rtHostVisual = new HostVisual();
                this.Children.Add(_rtHostVisual);
                var host = _rtHostVisual;
                dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        var target = new VisualTarget(host);
                        _rtRootVisual = new ContainerVisual();
                        target.RootVisual = _rtRootVisual;
                        _rtVisualTarget = target;
                        _rtReady = true;
                        LogHelper.WriteLogToFile("跨线程渲染桥接就绪（HostVisual/VisualTarget）", LogHelper.LogType.Trace);
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile("跨线程渲染桥接失败，回退 UI 线程渲染 | " + ex.Message, LogHelper.LogType.Warning);
                        _rtBroken = true;
                    }
                }), DispatcherPriority.Send);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("跨线程渲染初始化失败 | " + ex.Message, LogHelper.LogType.Warning);
                _rtBroken = true;
            }
        }

        /// <summary>UI 线程：把当前活动段做成一份不可变帧快照（供异步/同步推送共用）。</summary>
        private RtFrame BuildCurrentFrame()
        {
            var pts = _currentStroke != null ? _currentStroke.StylusPoints : null;
            if (pts == null || pts.Count == 0) return null;

            var snapshot = new StylusPoint[pts.Count];
            for (int i = 0; i < pts.Count; i++) snapshot[i] = pts[i];

            int[] ticks = null;
            if (_pointTicks.Count == pts.Count)
            {
                ticks = new int[pts.Count];
                for (int i = 0; i < pts.Count; i++) ticks[i] = _pointTicks[i];
            }

            return new RtFrame
            {
                Points = snapshot,
                Ticks = ticks,
                Color = _drawingAttributes.Color,
                Width = _drawingAttributes.Width,
                Height = _drawingAttributes.Height,
                FitToCurve = _drawingAttributes.FitToCurve,
                IgnorePressure = _drawingAttributes.IgnorePressure,
                IsHighlighter = _drawingAttributes.IsHighlighter
            };
        }

        /// <summary>UI 线程：为活动段做点快照并推送到渲染线程（同帧合并，只保留最新帧）。</summary>
        private void PostRtFrame()
        {
            try
            {
                var frame = BuildCurrentFrame();
                if (frame == null) return;

                var root = _rtRootVisual;
                var dispatcher = _rtDispatcher;
                if (root == null || dispatcher == null) { _rtReady = false; return; }

                // 同帧合并：渲染线程未消费时只更新待渲染帧，避免渲染线程积压产生额外延迟
                Action renderAction = () =>
                {
                    RtFrame f;
                    lock (_rtFrameLock)
                    {
                        f = _rtPendingFrame;
                        _rtPendingFrame = null;
                        _rtFrameQueued = false;
                    }
                    RenderRtFrame(root, f);
                };
                lock (_rtFrameLock)
                {
                    _rtPendingFrame = frame;
                    if (_rtFrameQueued) return;
                    _rtFrameQueued = true;
                }
                dispatcher.BeginInvoke(renderAction, DispatcherPriority.Send);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("渲染帧推送失败，回退 UI 线程渲染 | " + ex.Message, LogHelper.LogType.Warning);
                _rtBroken = true;
                _rtReady = false;
            }
        }

        /// <summary>
        ///     抬笔交接用的同步推送：把最后一帧推到渲染线程并等待渲染完成再返回。
        ///     作废在途帧，确保渲染线程上"最后一次绘制"就是当前完整快照，
        ///     交接后真笔迹上屏时预览不会停在旧帧或残帧。渲染线程不访问任何 UI 对象，
        ///     故 UI 线程 Invoke 等待不会形成锁环；渲染线程已关闭时按故障回退处理。
        /// </summary>
        private void PostRtFrameSync()
        {
            try
            {
                var frame = BuildCurrentFrame();
                var root = _rtRootVisual;
                var dispatcher = _rtDispatcher;
                if (root == null || dispatcher == null) { _rtReady = false; return; }

                // 作废排队中的旧帧：随后执行的 renderAction 读到 null 只会清空，
                // 而本方法 Invoke 的渲染在其之后完成（同为 Send 优先级，FIFO），最终显示最新帧。
                lock (_rtFrameLock)
                {
                    _rtPendingFrame = null;
                }

                // 带超时等待：渲染线程一旦变慢/卡死，UI 线程最多等 500ms 即放弃并全局回退，
                // 避免"慢"（而非异常）场景把 UI 线程一起拖住。正常渲染一帧 <2ms，500ms 已极宽松。
                // 用完成标志而非计时判定：Invoke 超时返回时标志未置位（委托未执行完），精确无误判。
                var invokeDone = new ManualResetEventSlim(false);
                dispatcher.Invoke(new Action(() =>
                {
                    try { RenderRtFrame(root, frame); }
                    finally { invokeDone.Set(); }
                }), DispatcherPriority.Send, System.Threading.CancellationToken.None,
                    TimeSpan.FromMilliseconds(RtInvokeTimeoutMs));
                if (!invokeDone.IsSet)
                {
                    LogHelper.WriteLogToFile("渲染线程同步推送超时，全局回退 UI 线程渲染", LogHelper.LogType.Warning);
                    _rtBroken = true;
                    _rtReady = false;
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("渲染帧同步推送失败，回退 UI 线程渲染 | " + ex.Message, LogHelper.LogType.Warning);
                _rtBroken = true;
                _rtReady = false;
            }
        }

        /// <summary>渲染线程：用快照重建活动段预览并整帧替换（真实点到达即整段重算=隐式纠偏）。</summary>
        private static void RenderRtFrame(ContainerVisual root, RtFrame frame)
        {
            if (root == null) return;
            try
            {
                if (frame != null && frame.Points != null && frame.Points.Length > 0)
                {
                    // 绘制属性在渲染线程侧用基元重建（DrawingAttributes 不可冻结跨线程）
                    var attrs = new DrawingAttributes
                    {
                        Color = frame.Color,
                        Width = frame.Width,
                        Height = frame.Height,
                        FitToCurve = frame.FitToCurve,
                        IgnorePressure = frame.IgnorePressure,
                        IsHighlighter = frame.IsHighlighter
                    };
                    var dv = new DrawingVisual();
                    using (var dc = dv.RenderOpen())
                    {
                        var stroke = new Stroke(new StylusPointCollection(frame.Points))
                        {
                            DrawingAttributes = attrs
                        };
                        stroke.Draw(dc);

                        if (EnableInkPrediction && frame.Ticks != null)
                        {
                            DrawPredictedTipCore(dc, frame.Points, frame.Ticks, frame.Color, frame.Width);
                        }
                    }
                    root.Children.Clear();
                    root.Children.Add(dv);
                }
                else
                {
                    root.Children.Clear();
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("渲染线程帧渲染失败，全局回退 UI 线程渲染 | " + ex.Message, LogHelper.LogType.Warning);
                _rtBroken = true;
            }
        }

        /// <summary>
        ///     抬笔交接/清理时调用：同步清空渲染线程侧的活动段内容，避免与真笔迹短暂叠加。
        ///     用 Invoke 而非 BeginInvoke：必须等渲染线程真正清空后再让真笔迹上屏，
        ///     否则 BeginInvoke 的清空可能晚于真笔迹绘制，造成"预览+真迹"双份叠加一帧。
        /// </summary>
        public void FinishPreview()
        {
            // 渲染线程已故障/关闭时直接跳过：Redraw 早已回退 UI 线程渲染，无需再清渲染线程，
            // 此时等待只会白卡（本方法每笔会被调用 2 次，各最多等 500ms）
            if (_rtBroken) return;
            var root = _rtRootVisual;
            var dispatcher = _rtDispatcher;
            if (root == null || dispatcher == null) return;
            try
            {
                lock (_rtFrameLock) { _rtPendingFrame = null; }
                // 同步清空 + 释放本视觉的 VisualTarget：一笔一个 VisualTarget（WPF 要求用完 Dispose），
                // 在渲染线程上释放（它是 DispatcherObject，跨线程 Dispose 会抛异常）；
                // 先置空字段保证重复调用（抬笔交接 + CleanupTrackedStylus 各一次）不会二次 Dispose。
                var targetToDispose = _rtVisualTarget;
                _rtVisualTarget = null;
                // 同样带超时：渲染线程卡死时不把 UI 线程拖住；超时视为渲染线程不可信，全局回退。
                // 用完成标志而非计时判定：Invoke 超时返回时标志未置位（委托未执行完），精确无误判。
                var invokeDone = new ManualResetEventSlim(false);
                dispatcher.Invoke(new Action(() =>
                {
                    try
                    {
                        root.Children.Clear();
                        targetToDispose?.Dispose();
                    }
                    finally { invokeDone.Set(); }
                }), DispatcherPriority.Send, System.Threading.CancellationToken.None,
                    TimeSpan.FromMilliseconds(RtInvokeTimeoutMs));
                if (!invokeDone.IsSet)
                {
                    LogHelper.WriteLogToFile("渲染线程清理超时，全局回退 UI 线程渲染", LogHelper.LogType.Warning);
                    _rtBroken = true;
                    _rtReady = false;
                }
            }
            catch
            {
                // 渲染线程已关闭（应用退出竞态）时忽略：视觉树即将整体销毁，无需清理
            }
        }

        /// <summary>应用退出时关闭渲染线程（Window_Closed 调用）。</summary>
        public static void ShutdownPreviewRenderer()
        {
            try { _rtDispatcher?.InvokeShutdown(); } catch { }
        }

        /// <summary>
        ///     投递到渲染线程 Dispose 本视觉的 VisualTarget（它是 DispatcherObject，只能在创建线程释放；
        ///     渲染线程已死/不可用时放弃——此时只能靠进程退出回收，属可接受的极端场景）。
        /// </summary>
        private void DisposeRtVisualTarget()
        {
            var target = _rtVisualTarget;
            _rtVisualTarget = null;
            if (target == null) return;
            var dispatcher = _rtDispatcher;
            if (dispatcher == null) return;
            try
            {
                dispatcher.BeginInvoke(new Action(() =>
                {
                    try { target.Dispose(); } catch { }
                }), DispatcherPriority.Send);
            }
            catch { }
        }

        private readonly DrawingAttributes _drawingAttributes;

        public static implicit operator Stroke(StrokeVisual v)
        {
            throw new NotImplementedException();
        }
    }
}
