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
    /// <summary>承载静态网格、选择抬升以及实时墨迹子视觉的轻量 FrameworkElement。</summary>
    public class VisualCanvas : FrameworkElement
    {
        private readonly List<Visual> _visuals = new List<Visual>();

        protected override Visual GetVisualChild(int index) => _visuals[index];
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

        /// <summary>整体替换静态层内容，避免反复增删视觉树。</summary>
        public void ReplaceVisual(Visual visual)
        {
            if (visual == null) return;
            if (_visuals.Count == 0) { AddVisual(visual); return; }
            var old = _visuals[0];
            if (ReferenceEquals(old, visual)) return;
            RemoveVisualChild(old);
            _visuals.Clear();
            _visuals.Add(visual);
            AddVisualChild(visual);
        }
    }

    /// <summary>
    /// 多点触摸提升为手写时的免费预览层。它只负责显示：页面模型里仍是一条完整 Stroke，
    /// 由上层在抬笔时一次提交。UI 不逐帧创建 WPF 笔/画布，也不等待渲染线程回执；
    /// 渲染线程按"已确认块 + 小活动尾段"工作，新点只给它自己的尾段带来开销。
    /// 真实手写笔仍由原生 InkCanvas 处理，本类不改变其压力、预测和收笔行为。
    /// </summary>
    public class StrokeVisual : DrawingVisual
    {
        internal const int ActiveTailPoints = 24;
        internal const int ConfirmedBlockPoints = 32;

        public static readonly Guid PressureSimulatedPropertyId =
            new Guid("7F4C9E12-3A6B-4D58-B2E1-9C0D5A8F6E74");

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

        public StrokeVisual() : this(new DrawingAttributes
        {
            Color = Colors.Red,
            Width = 3,
            Height = 3
        }) { }

        public StrokeVisual(DrawingAttributes drawingAttributes)
        {
            _drawingAttributes = drawingAttributes;
        }

        public Stroke Stroke { get; set; }
        private Stroke _currentStroke;
        private readonly StrokeCollection _strokes = new StrokeCollection();
        private StylusPoint? _lastPoint;
        private int _lastTick = -1;
        private const double MaxGapDistance = 100.0;
        private const int ShortTimeMs = 30;
        private const double MinPointDistance = 0.6;
        private bool _redrawScheduled;

        private const double SimulatedPressureMin = 0.05;
        private static readonly double[] SpeedFirWeights = { 0.05, 0.05, 0.1, 0.8 };
        private readonly List<double> _speedHistory = new List<double>(SpeedFirWeights.Length);

        private const bool EnableInkPrediction = true;
        private const double PredictionStepMs = 8.0;
        private const int MaxPredictedPoints = 2;
        private const double MaxPredictedLengthPx = 12.0;
        private const double PredictionOpacity = 0.4;
        private const double PredictionStallMs = 50.0;
        private readonly List<int> _pointTicks = new List<int>();

        internal PreviewSurface _surface;
        private HostVisual _hostVisual;
        private readonly List<PreviewSurface> _surfaces = new List<PreviewSurface>();
        private readonly List<HostVisual> _hosts = new List<HostVisual>();
        private bool _localPreviewVisible;
        private bool _finished;
        private readonly DrawingAttributes _drawingAttributes;

        public VisualCanvas HostCanvas { get; set; }
        public StrokeCollection StrokeCollection => _strokes;

        /// <summary>加入一个采样点，返回是否真的增长了逻辑笔迹。</summary>
        public bool Add(StylusPoint point)
        {
            if (_finished) return false;
            int now = Environment.TickCount;
            if (_currentStroke == null)
            {
                BeginNewStroke(point, now);
                _lastPoint = point;
                _lastTick = now;
                return true;
            }

            double dist = 0;
            int dt = 0;
            if (_lastPoint.HasValue)
            {
                var lp = _lastPoint.Value;
                double dx = point.X - lp.X;
                double dy = point.Y - lp.Y;
                dist = Math.Sqrt(dx * dx + dy * dy);
                dt = _lastTick < 0 ? 0 : now - _lastTick;
            }

            if (dt >= 0 && dt <= ShortTimeMs && dist >= MaxGapDistance)
            {
                // 断笔是逻辑边界，新的一笔从这里开始；分段始终由渲染器内部完成。
                _surface = null;
                _hostVisual = null;
                BeginNewStroke(point, now);
            }
            else if (_lastPoint.HasValue && dist < MinPointDistance)
            {
                _lastPoint = point;
                _lastTick = now;
                return false;
            }
            else
            {
                bool simulated = ShouldSimulatePressure(point);
                _currentStroke.StylusPoints.Add(ApplySimulatedPressure(point, dist, dt));
                if (simulated) MarkPressureSimulated(_currentStroke);
                _pointTicks.Add(now);
            }
            _lastPoint = point;
            _lastTick = now;
            return true;
        }

        private void BeginNewStroke(StylusPoint point, int now)
        {
            RetireCurrentSurface();
            var collection = new StylusPointCollection { point };
            _currentStroke = new Stroke(collection) { DrawingAttributes = _drawingAttributes };
            _strokes.Add(_currentStroke);
            if (Stroke == null) Stroke = _currentStroke;
            _pointTicks.Clear();
            _pointTicks.Add(now);
            _speedHistory.Clear();
        }

        private void RetireCurrentSurface()
        {
            if (_surface == null && _hostVisual == null) return;
            var surface = _surface;
            var host = _hostVisual;
            _surface = null;
            _hostVisual = null;
            if (surface != null) InkPreviewRenderer.Retire(surface, true);
            _surfaces.Remove(surface);
            if (host != null)
            {
                try { Children.Remove(host); } catch { }
                _hosts.Remove(host);
            }
        }

        private static bool HasRealPressureVariation(StylusPoint point)
        {
            float p = point.PressureFactor;
            return !float.IsNaN(p) && !float.IsInfinity(p) && p > 0f && Math.Abs(p - 0.5f) > 0.02f;
        }

        private bool ShouldSimulatePressure(StylusPoint point)
        {
            var canvas = MainWindow.Settings?.Canvas;
            if (canvas == null || canvas.DisablePressure) return false;
            if (_drawingAttributes.IsHighlighter) return false;
            if (HasRealPressureVariation(point)) return false;
            if (canvas.PenPressureWidthMode == 2) return false;
            if (canvas.PenPressureWidthMode == 1) return true;
            return canvas.InkStyle == 1;
        }

        /// <summary>原有实时速率笔锋算法，保留 FIR 平滑与硬件笔压直通。</summary>
        private StylusPoint ApplySimulatedPressure(StylusPoint point, double dist, int dt)
        {
            if (!ShouldSimulatePressure(point)) return point;
            double speed = dt > 0 ? dist / dt : 0.0;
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
            double pressure;
            if (smoothed >= 0.25) pressure = 0.5 - 0.3 * (Math.Min(smoothed, 1.5) - 0.3) / 1.2;
            else if (smoothed >= 0.05) pressure = 0.5;
            else pressure = 0.5 + 0.4 * (0.05 - smoothed) / 0.05;
            pressure = Math.Max(SimulatedPressureMin, Math.Min(1.0, pressure));
            point.PressureFactor = (float)pressure;
            return point;
        }

        private void EnsurePreviewSurface()
        {
            if (_surface != null) return;
            if (_hostVisual != null) return;
            if (!InkPreviewRenderer.IsUsable || PresentationSource.FromVisual(this) == null) return;
            if (InkPreviewRenderer.HasFailed) { DiscardPreviewHosts(); return; }
            var host = new HostVisual();
            var surface = new PreviewSurface(host);
            _hostVisual = host;
            _surface = surface;
            _hosts.Add(host);
            _surfaces.Add(surface);
            try { Children.Add(host); } catch { }
            InkPreviewRenderer.Register(surface, () => InkPreviewRenderer.Retire(surface, false));
        }

        private void DiscardPreviewHosts()
        {
            var surfaces = new List<PreviewSurface>(_surfaces);
            _surfaces.Clear();
            foreach (var item in surfaces) InkPreviewRenderer.Retire(item, false);
            foreach (var host in _hosts)
            {
                try { Children.Remove(host); } catch { }
            }
            _hosts.Clear();
            _surface = null;
            _hostVisual = null;
            if (_localPreviewVisible) HideLocalPreview();
        }

        /// <summary>异步刷新活动预览；合并到 UI 的 Render 优先级，一帧只读取一次最新点。</summary>
        public void RedrawThrottled()
        {
            if (_redrawScheduled) return;
            _redrawScheduled = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                _redrawScheduled = false;
                if (_finished) return;
                try
                {
                    if (InkPreviewRenderer.IsUsable)
                    {
                        EnsurePreviewSurface();
                        if (PostCurrentFrame()) return;
                    }
                    RedrawOnUiThread();
                }
                catch (Exception ex)
                {
                    LogOnce("预览更新失败: " + ex.Message);
                    RedrawOnUiThread();
                }
            }));
        }

        /// <summary>向渲染线程交付增量快照。UI 不等待，是否会合入在途帧由渲染器负责。</summary>
        public void Redraw()
        {
            if (_finished) return;
            if (InkPreviewRenderer.IsUsable)
            {
                EnsurePreviewSurface();
                if (InkPreviewRenderer.IsUsable && PostCurrentFrame()) return;
            }
            RedrawOnUiThread();
        }

        private bool PostCurrentFrame()
        {
            if (_surface == null || _surface.Closed || _currentStroke == null) return false;
            var pts = _currentStroke.StylusPoints;
            if (pts == null || pts.Count == 0) return false;
            // 渲染器确认后的前一个点作为接缝锚点；只复制尚未确认的新点和小段活动尾部。
            int confirmed = _surface.ConfirmedCount;
            int baseIndex = Math.Max(0, Math.Min(confirmed, pts.Count) - 1);
            int total = pts.Count;
            var frame = new PreviewFrame
            {
                BaseIndex = baseIndex,
                TotalCount = total,
                Points = new StylusPoint[total - baseIndex],
                Ticks = new int[total - baseIndex],
                Color = _drawingAttributes.Color,
                Width = _drawingAttributes.Width,
                Height = _drawingAttributes.Height,
                FitToCurve = _drawingAttributes.FitToCurve,
                IgnorePressure = _drawingAttributes.IgnorePressure,
                IsHighlighter = _drawingAttributes.IsHighlighter,
                IsRectangle = _drawingAttributes.StylusTip == StylusTip.Rectangle,
                TipTransform = _drawingAttributes.StylusTipTransform
            };
            for (int i = baseIndex; i < total; i++)
            {
                frame.Points[i - baseIndex] = pts[i];
                frame.Ticks[i - baseIndex] = i < _pointTicks.Count ? _pointTicks[i] : 0;
            }
            if (!InkPreviewRenderer.Post(_surface, frame)) return false;
            HideLocalPreview();
            return true;
        }

        private void HideLocalPreview()
        {
            if (!_localPreviewVisible) return;
            using (RenderOpen()) { }
            _localPreviewVisible = false;
        }

        private void RedrawOnUiThread()
        {
            try
            {
                using (var dc = RenderOpen())
                {
                    if (_currentStroke == null || _currentStroke.StylusPoints.Count == 0) return;
                    _currentStroke.Draw(dc);
                    _localPreviewVisible = true;
                    if (EnableInkPrediction) DrawPredictedTip(dc);
                }
            }
            catch (Exception ex) { LogOnce("预览回退绘制失败: " + ex.Message); }
        }

        private void LogOnce(string message)
        {
            if (_lastRenderErrorLogged) return;
            _lastRenderErrorLogged = true;
            try { LogHelper.WriteLogToFile(message, LogHelper.LogType.Warning); } catch { }
        }
        private bool _lastRenderErrorLogged;

        private void DrawPredictedTip(DrawingContext dc)
        {
            if (_currentStroke == null || _pointTicks.Count != _currentStroke.StylusPoints.Count) return;
            DrawPredictedTipCore(dc, _currentStroke.StylusPoints, _pointTicks.ToArray(),
                _drawingAttributes.Color, _drawingAttributes.Width);
        }

        internal static void DrawPredictedTipCore(DrawingContext dc, IList<StylusPoint> points, int[] ticks,
            Color color, double baseWidth)
        {
            if (points == null || ticks == null || points.Count < 3 || ticks.Length != points.Count) return;
            int i2 = points.Count - 1, i1 = points.Count - 2, i0 = points.Count - 3;
            double dt1 = ticks[i1] - ticks[i0];
            double dt2 = ticks[i2] - ticks[i1];
            double avgDt = (dt1 + dt2) / 2.0;
            if (avgDt <= 0 || avgDt > PredictionStallMs) return;
            var p0 = points[i0]; var p1 = points[i1]; var p2 = points[i2];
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
                    x = nx; y = ny;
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
        /// 抬笔时通知渲染器回收本笔槽位：只异步清视觉/释桥，不等回执。
        /// 上层已在本事件同一帧提交真笔迹并摘除预览容器，因此不存在可见的等待窗口。
        /// </summary>
        public void FinishPreview()
        {
            if (_finished) return;
            _finished = true;
            _redrawScheduled = false;
            var surfaces = new List<PreviewSurface>(_surfaces);
            _surfaces.Clear();
            _surface = null;
            bool reusable = false;
            if (surfaces.Count == 1 && _hosts.Count == 1 && _hosts[0] == surfaces[0].Host)
            {
                reusable = InkPreviewRenderer.Retire(surfaces[0], true);
            }
            if (!reusable)
            {
                foreach (var surface in surfaces) InkPreviewRenderer.Retire(surface, true);
                foreach (var host in _hosts)
                {
                    try { Children.Remove(host); } catch { }
                }
                _hosts.Clear();
                _hostVisual = null;
            }
            // 正常路径：槽位在渲染线程上清空后被回收。回退路径的本地预览也要显式清掉。
            if (_localPreviewVisible) HideLocalPreview();
            if (InkPreviewRenderer.HasFailed) DiscardPreviewHosts();
        }

        public static void ShutdownPreviewRenderer() => InkPreviewRenderer.Shutdown();

        public static implicit operator Stroke(StrokeVisual v) => throw new NotImplementedException();
    }

    internal sealed class PreviewFrame
    {
        public int BaseIndex;
        public int TotalCount;
        public StylusPoint[] Points;
        public int[] Ticks;
        public Color Color;
        public double Width;
        public double Height;
        public bool FitToCurve;
        public bool IgnorePressure;
        public bool IsHighlighter;
        public bool IsRectangle;
        public Matrix TipTransform;
        public int ConfirmedAfter;
    }

    internal sealed class PreviewSurface
    {
        public PreviewSurface(HostVisual host) { Host = host; }
        public readonly HostVisual Host;
        public VisualTarget Target;
        public ContainerVisual Root;
        public ContainerVisual Confirmed;
        public DrawingVisual Active;
        public DrawingAttributes Attributes;
        public int ConfirmedCount;
        public PreviewFrame Pending;
        public bool Queued;
        public bool Ready;
        public bool Closed;
        public bool InitRequested;
        public bool Released;
        public Action OnFailure;

        public long FramesDropped;
    }

    /// <summary>
    /// 进程内唯一的预览渲染线程。槽位随笔画创建，但线程和调度器常驻；
    /// 追加点批量打包，最新帧覆盖未处理的旧帧。只有这个类使用渲染线程对象。
    /// </summary>
    internal static class InkPreviewRenderer
    {
        private static readonly object Gate = new object();
        private static Dispatcher _dispatcher;
        private static bool _failed;
        private static bool _shutdown;
        private static int _frameErrorLogged;

        public static bool IsUsable => !_failed && !_shutdown;
        public static bool HasFailed => _failed;


        private static Dispatcher EnsureDispatcher()
        {
            if (_failed || _shutdown) return null;
            Dispatcher existing;
            lock (Gate)
            {
                if (_failed || _shutdown) return null;
                existing = _dispatcher;
                if (existing != null) return existing;
            }
            // 绝不在持 Gate 时等待渲染线程：它需要同一把锁来发布自己的 Dispatcher。
            using (var ready = new ManualResetEventSlim(false))
            {
                try
                {
                    var thread = new Thread(() =>
                    {
                        try
                        {
                            var dispatcher = Dispatcher.CurrentDispatcher;
                            lock (Gate)
                            {
                                if (_shutdown) return;
                                _dispatcher = dispatcher;
                            }
                            ready.Set();
                            Dispatcher.Run();
                        }
                        catch (Exception ex)
                        {
                            lock (Gate) { _failed = true; }
                            DebugLog("InkPreviewRenderer 线程异常: " + ex.Message);
                            ready.Set();
                        }
                    })
                    { Name = "InkPreviewRenderer", IsBackground = true, Priority = ThreadPriority.AboveNormal };
                    thread.SetApartmentState(ApartmentState.STA);
                    thread.Start();
                    ready.Wait(500);
                }
                catch (Exception ex)
                {
                    lock (Gate) { _failed = true; }
                    DebugLog("InkPreviewRenderer 启动失败: " + ex.Message);
                }
            }
            lock (Gate) { return _dispatcher; }
        }

        public static void Register(PreviewSurface surface, Action onFailure)
        {
            if (surface == null) return;
            lock (surface)
            {
                if (surface.InitRequested || surface.Closed) return;
                surface.InitRequested = true;
                surface.OnFailure = onFailure;
            }
            var dispatcher = EnsureDispatcher();
            if (dispatcher == null) { FailSurface(surface); return; }
            try
            {
                var initAction = new Action(() =>
                {
                    lock (surface)
                    {
                        if (surface.Closed) return;
                        try
                        {
                            surface.Target = new VisualTarget(surface.Host);
                            surface.Root = new ContainerVisual();
                            surface.Confirmed = new ContainerVisual();
                            surface.Active = new DrawingVisual();
                            surface.Root.Children.Add(surface.Confirmed);
                            surface.Root.Children.Add(surface.Active);
                            surface.Target.RootVisual = surface.Root;
                            surface.Ready = true;
                        }
                        catch (Exception ex)
                        {
                            DebugLog("预览桥接失败，回退 UI 绘制: " + ex.ToString());
                            surface.Closed = true;
                        }
                    }
                });
                // 第一次创建跨线程桥只需短暂等待（单次 < 1ms）；失败或超时后正常走 UI 回退。
                if (!dispatcher.HasShutdownStarted) dispatcher.Invoke(initAction, DispatcherPriority.Send, System.Threading.CancellationToken.None, TimeSpan.FromMilliseconds(500));
                else FailSurface(surface);
            }
            catch (TimeoutException) { }
            catch (Exception ex) { DebugLog("预览桥接投递失败: " + ex.ToString()); }
            bool ready;
            lock (surface) ready = surface.Ready && !surface.Closed;
            if (!ready) FailSurface(surface);
        }

        private static void FailSurface(PreviewSurface surface)
        {
            Action onFailure;
            lock (surface)
            {
                if (surface.Closed) return;
                surface.Closed = true;
                surface.Pending = null;
                onFailure = surface.OnFailure;
            }
            try { onFailure?.Invoke(); } catch { }
        }

        /// <summary>UI 线程打包新帧；若尚有未发布日期帧则只替换最新待渲染帧。</summary>
        public static bool Post(PreviewSurface surface, PreviewFrame frame)
        {
            if (surface == null || frame == null) return false;
            lock (surface)
            {
                if (surface.Closed || !surface.Ready || _dispatcher == null || _failed) return false;
                if (surface.Pending != null) surface.FramesDropped++;
                surface.Pending = frame;
                if (surface.Queued) return true;
                surface.Queued = true;
            }
            try
            {
                var drainAction = new Action(() => Drain(surface));
                _dispatcher.BeginInvoke(DispatcherPriority.Render, drainAction);
                return true;
            }
            catch
            {
                lock (surface)
                {
                    surface.Queued = false;
                    if (surface.Pending == frame) surface.Pending = null;
                }
                return false;
            }
        }

        /// <summary>取消待处理帧并回收槽位；wait=true 时同步等待渲染线程清空，保证真笔迹不与旧预览叠加。</summary>
        public static bool Retire(PreviewSurface surface, bool wait)
        {
            if (surface == null) return true;
            lock (surface)
            {
                surface.Closed = true;
                surface.Pending = null;
            }
            var dispatcher = _dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted) return false;
            try
            {
                var releaseAction = new Action(() => Release(surface));
                if (wait)
                {
                    var done = new ManualResetEventSlim(false);
                    dispatcher.Invoke(new Action(() => { try { releaseAction(); } finally { done.Set(); } }),
                        DispatcherPriority.Send, System.Threading.CancellationToken.None, TimeSpan.FromMilliseconds(500));
                    if (!done.IsSet)
                    {
                        lock (Gate) { _failed = true; }
                        DebugLog("预览清理超时，全局回退 UI 线程渲染");
                        return false;
                    }
                    return true;
                }
                dispatcher.BeginInvoke(DispatcherPriority.Send, releaseAction);
                return false;
            }
            catch
            {
                lock (Gate) { _failed = true; }
                return false;
            }
        }

        private static void Release(PreviewSurface surface)
        {
            lock (surface)
            {
                if (surface.Released) return;
                surface.Released = true;
                try
                {
                    using (surface.Active?.RenderOpen()) { }
                    surface.Confirmed?.Children.Clear();
                    surface.Root?.Children.Clear();
                    surface.Target?.Dispose();
                }
                catch (Exception ex) { DebugLog("预览槽位释放失败: " + ex.Message); }
                surface.Target = null;
                surface.Root = null;
                surface.Confirmed = null;
                surface.Active = null;
                surface.Attributes = null;
                surface.Ready = false;
            }
        }

        private static void Drain(PreviewSurface surface)
        {
            while (true)
            {
                PreviewFrame frame;
                lock (surface)
                {
                    if (surface.Closed || !surface.Ready)
                    {
                        surface.Queued = false;
                        surface.Pending = null;
                        return;
                    }
                    frame = surface.Pending;
                    surface.Pending = null;
                    if (frame == null) { surface.Queued = false; return; }
                }
                try
                {
                    int committed = Render(surface, frame);
                    lock (surface)
                    {
                        if (committed > 0) surface.ConfirmedCount = Math.Max(surface.ConfirmedCount, committed);
                    }
                }
                catch (Exception ex)
                {
                    if (Interlocked.Exchange(ref _frameErrorLogged, 1) == 0)
                        DebugLog("预览帧失败，保留 UI 回退: " + ex.Message);
                    lock (Gate) { _failed = true; }
                    lock (surface) { surface.Closed = true; surface.Pending = null; surface.Queued = false; }
                    Release(surface);
                    var onFailure = surface.OnFailure;
                    try { onFailure?.Invoke(); } catch { }
                    return;
                }
            }
        }

        /// <summary>返回本帧实际提交的确认点数；返回 0 表示本帧未绘制，不能推进 ConfirmedCount。</summary>
        private static int Render(PreviewSurface surface, PreviewFrame frame)
        {
            if (frame.Points == null || frame.BaseIndex < 0) return 0;
            int total = frame.TotalCount;
            // 已确认块按 32 点提交。尾段 24 + 一次封块最多 31 点，因此核销到每帧可用点数的
            // 最大 32 对齐点（已封块，但不跨过本帧的末尾）。活动段始终保留至少约 24 点。
            int confirmedAfter = total >= StrokeVisual.ActiveTailPoints
                ? (total / StrokeVisual.ConfirmedBlockPoints) * StrokeVisual.ConfirmedBlockPoints
                : 0;
            frame.ConfirmedAfter = confirmedAfter;
            int oldConfirmed = surface.ConfirmedCount;
            if (frame.BaseIndex > total - 1 || oldConfirmed - 1 > frame.BaseIndex)
            {
                // 槽位不跨笔复用。在途帧本就可能晚于 UI 读取到确认数；
                // 无法映射的帧直接跳过，下一帧只送更新点，绝不能用错位索引建形。
                return 0;
            }
            var attributes = surface.Attributes;
            if (attributes == null)
            {
                attributes = new DrawingAttributes();
                surface.Attributes = attributes;
            }
            attributes.Color = frame.Color;
            attributes.Width = frame.Width;
            attributes.Height = frame.Height;
            attributes.FitToCurve = frame.FitToCurve;
            attributes.IgnorePressure = frame.IgnorePressure;
            attributes.IsHighlighter = frame.IsHighlighter;
            attributes.StylusTip = frame.IsRectangle ? StylusTip.Rectangle : StylusTip.Ellipse;
            attributes.StylusTipTransform = frame.TipTransform;

            if (confirmedAfter > oldConfirmed)
            {
                int anchor = oldConfirmed > 0 ? oldConfirmed - 1 : 0;
                if (anchor < frame.BaseIndex || confirmedAfter > frame.BaseIndex + frame.Points.Length)
                {
                    // UI 读到旧确认数时可能晚到：只再推进到该帧实际携带的最后一块（32 个点一块，SSize 最大 31）。
                    // 过度推进会让后续帧重放已封存的块，形成断点/重复段；因此只消费有块边界的最后一块。
                    if (confirmedAfter - 32 >= oldConfirmed) confirmedAfter -= 32;
                    else confirmedAfter = oldConfirmed;
                }
            }
            if (confirmedAfter > oldConfirmed)
            {
                int anchor = oldConfirmed > 0 ? oldConfirmed - 1 : 0;
                var chunk = new StylusPointCollection(confirmedAfter - anchor);
                for (int i = anchor; i < confirmedAfter; i++) chunk.Add(frame.Points[i - frame.BaseIndex]);
                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen())
                {
                    new Stroke(chunk) { DrawingAttributes = attributes }.Draw(dc);
                }
                surface.Confirmed.Children.Add(dv);
                surface.ConfirmedCount = confirmedAfter;
            }

            int activeAnchor = confirmedAfter > 0 ? confirmedAfter - 1 : 0;
            if (activeAnchor < frame.BaseIndex || activeAnchor >= total) return confirmedAfter > oldConfirmed ? confirmedAfter : 0;
            int tailCount = total - activeAnchor;
            if (tailCount > frame.BaseIndex + frame.Points.Length - activeAnchor) return confirmedAfter > oldConfirmed ? confirmedAfter : 0;
            var active = new StylusPointCollection(tailCount);
            for (int i = activeAnchor; i < total; i++) active.Add(frame.Points[i - frame.BaseIndex]);
            using (var dc = surface.Active.RenderOpen())
            {
                new Stroke(active) { DrawingAttributes = attributes }.Draw(dc);
                if (active.Count >= 3)
                {
                    // 预测只用尾三点，避免为整笔克隆时间戳。
                    var lastPts = new StylusPoint[3];
                    var lastTicks = new int[3];
                    for (int j = 0; j < 3; j++)
                    {
                        lastPts[j] = active[active.Count - 3 + j];
                        int logical = total - 3 + j;
                        int index = logical - frame.BaseIndex;
                        if (index < 0 || index >= frame.Ticks.Length || frame.Ticks[index] <= 0)
                        {
                            lastTicks = null;
                            break;
                        }
                        lastTicks[j] = frame.Ticks[index];
                    }
                    if (lastTicks != null) StrokeVisual.DrawPredictedTipCore(dc, lastPts, lastTicks, frame.Color, frame.Width);
                }
            }
            return confirmedAfter > oldConfirmed ? confirmedAfter : 0;
        }

        private static void DebugLog(string message)
        {
            try { LogHelper.WriteLogToFile(message, LogHelper.LogType.Warning); } catch { }
        }

        public static void Shutdown()
        {
            Dispatcher dispatcher;
            lock (Gate)
            {
                _shutdown = true;
                dispatcher = _dispatcher;
                _dispatcher = null;
            }
            try { dispatcher?.InvokeShutdown(); } catch { }
        }
    }
}
