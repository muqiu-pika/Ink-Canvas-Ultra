using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Linq;
using System.Windows.Media;

namespace Ink_Canvas.Helpers
{
    /// <summary>分析结果的可跨线程部分：只有数值、名称与索引，不携带 COM 节点。</summary>
    internal sealed class InkShapeData
    {
        internal int[] StrokeIndices;
        public string ShapeName;
        public Point Centroid;
        public double[] HotX, HotY;
        public double Width, Height;
    }

        /// <summary>UI 线程上的分析结果，对外保留原来的节点访问方式；Centroid 可被后续圆/椭圆合并逻辑调整。</summary>
    public sealed class ShapeAnalysisResult
    {
        internal ShapeAnalysisResult(InkShapeData data, IList<Stroke> inputs)
        {
            Centroid = data.Centroid;
            var hot = new PointCollection(data.HotX.Length);
            for (int i = 0; i < data.HotX.Length; i++) hot.Add(new Point(data.HotX[i], data.HotY[i]));
            InkDrawingNode = new ShapeAnalysisNode(data, inputs, hot);
        }
        public Point Centroid { get; set; }
        public ShapeAnalysisNode InkDrawingNode { get; private set; }
        private Stroke[] _inputs;
        private double[][] _x, _y;
        private float[][] _pressure;
        private bool[] _isHighlighter;
        internal ShapeAnalysisResult() { }
        internal ShapeAnalysisResult Bind(InkShapeData data, Stroke[] inputs, double[][] x, double[][] y, float[][] pressure,
            double[] widths, double[] heights, bool[] ignorePressure, Matrix[] transforms, int[] tips, bool[] fitToCurve, Color[] colors,
            bool[] isHighlighter)
        {
            Centroid = data.Centroid;
            var hot = new PointCollection(data.HotX.Length);
            for (int i = 0; i < data.HotX.Length; i++) hot.Add(new Point(data.HotX[i], data.HotY[i]));
            InkDrawingNode = new ShapeAnalysisNode(data, inputs, hot);
            _inputs = inputs; _x = x; _y = y; _pressure = pressure;
            _widths = widths; _heights = heights; _ignorePressure = ignorePressure;
            _transforms = transforms; _tips = tips; _fitToCurve = fitToCurve; _colors = colors;
            _isHighlighter = isHighlighter;
            return this;
        }
        private double[] _widths, _heights;
        private bool[] _ignorePressure, _fitToCurve;
        private Matrix[] _transforms;
        private int[] _tips;
        private Color[] _colors;

        /// <summary>返回时验证原 Stroke 标识、XY 值与压力；期间改写、删除或重排都会让旧分析失效。</summary>
        internal bool Matches(StrokeCollection live)
        {
            if (live == null || _inputs == null || _x == null || _inputs.Length != _x.Length) return false;
            if (live.Count != _inputs.Length) return false;
            for (int i = 0; i < _inputs.Length; i++)
            {
                if (_inputs[i] == null || !live.Contains(_inputs[i])) return false;
                // 任务排队期间属性也可能被修改；任何影响识别或替换效果的显示属性变化都弃用旧结果。
                var a = _inputs[i].DrawingAttributes;
                if (a.Color != _colors[i] || a.Width != _widths[i] || a.Height != _heights[i] || a.IgnorePressure != _ignorePressure[i]
                    || a.StylusTipTransform != _transforms[i] || (int)a.StylusTip != _tips[i] || a.FitToCurve != _fitToCurve[i]
                    || a.IsHighlighter != _isHighlighter[i]) return false;
                var pts = _inputs[i].StylusPoints;
                if (pts.Count != _x[i].Length || pts.Count != _pressure[i].Length) return false;
                for (int j = 0; j < pts.Count; j++)
                {
                    if (pts[j].X != _x[i][j] || pts[j].Y != _y[i][j]
                        || pts[j].PressureFactor != _pressure[i][j]) return false;
                }
            }
            return true;
        }
    }
    public sealed class ShapeAnalysisNode
    {
        private readonly InkShapeData _data;
        private readonly PointCollection _hotPoints;
        internal ShapeAnalysisNode(InkShapeData data, IList<Stroke> inputs, PointCollection hotPoints)
        {
            _data = data; _hotPoints = hotPoints; ShapeName = data.ShapeName;
            var matched = new StrokeCollection();
            foreach (int index in data.StrokeIndices) matched.Add(inputs[index]);
            Strokes = matched;
        }
        public string ShapeName { get; private set; }
        public string GetShapeName() => ShapeName;
        public ShapeBounds GetShape() => new ShapeBounds { Width = _data.Width, Height = _data.Height };
        public PointCollection HotPoints { get { return _hotPoints; } }
        public StrokeCollection Strokes { get; private set; }
    }
    public sealed class ShapeBounds { public double Width { get; set; } public double Height { get; set; } }

    /// <summary>
    /// 所有形状 COM 分析只在单一时常驻 STA 线程上执行；UI 线程只拷贝数值输入、等待完成后应用。
    /// 输入的三笔/四笔每次从原始 Stroke 重新构建；不把 InkCanvas/Stroke/COM 引用交给工作线程。
    /// </summary>
    internal static class InkShapeAnalysisWorker
    {
        private sealed class WorkItem
        {
            public double[][] X, Y;
            public float[][] Pressure;
            public Color[] Colors;
            public double[] Widths, Heights;
            public bool[] IgnorePressure, FitToCurve;
            public Matrix[] Matrix;
            public int[] StylusTip;
            public bool[] IsHighlighter;
            public TaskCompletionSource<InkShapeData> Completion;
        }
        private static readonly object Gate = new object();
        private static readonly Queue<WorkItem> Pending = new Queue<WorkItem>();
        private static Thread _worker;
        private static bool _failed;
        private static int _failedLogged;
        internal static Exception _workerFailure;
        private static readonly InkShapeData ShapeDataDropped = new InkShapeData();

        /// <summary>异步入队后返回，UI 线程不等待后台 COM；续体由 WPF Dispatcher 回到原上下文。</summary>
        internal static Task<ShapeAnalysisResult> AnalyzeAsync(StrokeCollection strokes)
        {
            if (strokes == null || strokes.Count == 0) return Task.FromResult<ShapeAnalysisResult>(null);
            var task = new TaskCompletionSource<ShapeAnalysisResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            StartAnalysis(strokes, task);
            return task.Task;
        }
        private static void StartAnalysis(StrokeCollection strokes, TaskCompletionSource<ShapeAnalysisResult> task)
        {
            // 数据集与显示属性快照都在 UI 线程一次拷贝；worker 不接触调用方的 Stroke。
            var model = new ShapeAnalysisResult();
            var inputs = new Stroke[strokes.Count];
            var colors = new Color[strokes.Count];
            var item = new WorkItem
            {
                X = new double[strokes.Count][], Y = new double[strokes.Count][], Pressure = new float[strokes.Count][],
                Colors = new Color[strokes.Count],
                Widths = new double[strokes.Count], Heights = new double[strokes.Count], IgnorePressure = new bool[strokes.Count],
                 Matrix = new Matrix[strokes.Count], StylusTip = new int[strokes.Count], FitToCurve = new bool[strokes.Count],
                 IsHighlighter = new bool[strokes.Count],
                 Completion = new TaskCompletionSource<InkShapeData>(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            for (int i = 0; i < strokes.Count; i++)
            {
                Stroke stroke = strokes[i]; inputs[i] = stroke;
                if (stroke == null) { task.TrySetResult(null); return; }
                var attributes = stroke.DrawingAttributes;
                item.Colors[i] = attributes.Color;
                colors[i] = attributes.Color;
                item.Widths[i] = attributes.Width; item.Heights[i] = attributes.Height; item.IgnorePressure[i] = attributes.IgnorePressure;
                item.Matrix[i] = attributes.StylusTipTransform; item.StylusTip[i] = (int)attributes.StylusTip; item.FitToCurve[i] = attributes.FitToCurve;
                item.IsHighlighter[i] = attributes.IsHighlighter;
                var pts = stroke.StylusPoints;
                item.X[i] = new double[pts.Count]; item.Y[i] = new double[pts.Count]; item.Pressure[i] = new float[pts.Count];
                for (int j = 0; j < pts.Count; j++)
                {
                    StylusPoint p = pts[j]; item.X[i][j] = p.X; item.Y[i][j] = p.Y; item.Pressure[i][j] = p.PressureFactor;
                }
            }
            // COM 只在预热的专用 STA 执行；调用方 Task 的续体由同步上下文调度回来。
            if (!EnsureWorker()) { task.TrySetResult(null); return; }
            // 对最新测试/待处理项设有限队列有界，不影响正在执行的分析；调用端会核验结果是否仍有效。
            lock (Gate)
            {
                while (Pending.Count >= 16) Pending.Dequeue().Completion.TrySetResult(ShapeDataDropped);
                Pending.Enqueue(item); Monitor.Pulse(Gate);
            }
            // 工作线程发布值数据后，由 UI SynchronizationContext 创建结果对象。
            // 不在 worker 的 Task 上调 ConfigureAwait(true)，也不让 UI awaiter 进入 COM 同步上下文。
            var frameContext = SynchronizationContext.Current;
            item.Completion.Task.ContinueWith(completed => {
                try
                {
                    InkShapeData data = completed.Status == TaskStatus.RanToCompletion ? completed.Result : null;
                    if (completed.IsFaulted) task.TrySetException(completed.Exception.InnerExceptions);
                    else if (completed.IsCanceled) task.TrySetCanceled();
                    else if (data == null || ReferenceEquals(data, ShapeDataDropped)) task.TrySetResult(null);
                    else
                    {
                        Action finish = () => {
                            try { task.TrySetResult(model.Bind(data, inputs, item.X, item.Y, item.Pressure, item.Widths, item.Heights,
                                item.IgnorePressure, item.Matrix, item.StylusTip, item.FitToCurve, colors, item.IsHighlighter)); }
                            catch (Exception ex) { task.TrySetException(ex); }
                        };
                        if (frameContext != null) frameContext.Post(_ => finish(), null); else finish();
                    }
                }
                catch (Exception ex) { task.TrySetException(ex); }
            }, TaskContinuationOptions.ExecuteSynchronously);

        }
        private static bool EnsureWorker()
        {
            lock (Gate)
            {
                if (_failed) return false;
                if (_worker != null) return true;
                _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "InkShapeAnalysis" };
                _worker.SetApartmentState(ApartmentState.STA);
                _worker.Start();
                return true;
            }
        }
        private static void WorkerLoop()
        {
            WorkItem active = null;
            try
            {
                while (true)
                {
                    WorkItem item;
                    lock (Gate)
                    {
                        while (Pending.Count == 0) Monitor.Wait(Gate);
                        item = Pending.Dequeue();
                    }
                    active = item;
                    InkShapeData data = Analyze(item);
                    active = null;
                    item.Completion.TrySetResult(data);
                }
            }
            catch (Exception ex)
            {
                if (active != null) active.Completion.TrySetException(ex);
                _workerFailure = ex;
                _failed = true;
                lock (Gate) { while (Pending.Count > 0) Pending.Dequeue().Completion.TrySetResult(null); }
                if (Interlocked.Exchange(ref _failedLogged, 1) == 0)
                {
                    try { LogHelper.WriteLogToFile("形状分析 STA 工作线程不可用，保留原笔画: " + ex.Message, LogHelper.LogType.Warning); } catch { }
                }
            }
        }
        private static bool Supported(string name)
        {
            return name.Contains("Triangle") || name.Contains("Circle") || name.Contains("Rectangle") || name.Contains("Diamond")
                || name.Contains("Parallelogram") || name.Contains("Square") || name.Contains("Trapezoid")
                || name.Contains("Ellipse") || name.Contains("Hexagon");
        }
        private static InkShapeData Analyze(WorkItem item)
        {
            try { return AnalyzeCore(item); }
            catch
            {
                // 单次识别失败只影响这一笔，不让常驻 STA 线程永久失效。
                return null;
            }
        }
        private static InkShapeData AnalyzeCore(WorkItem item)
        {
            // 与同步识别相同：颜色或粗细不同的多笔组合不进入引擎，保留原墨迹。比较原始 double。
            for (int i = 1; i < item.Widths.Length; i++)
                if (item.Colors[i] != item.Colors[0] || item.Widths[i] != item.Widths[0] || item.Heights[i] != item.Heights[0]) return null;

            var strokes = new StrokeCollection();
            var origins = new Dictionary<Stroke, int>();
            for (int i = 0; i < item.X.Length; i++)
            {
                var points = new StylusPointCollection(item.X[i].Length);
                for (int j = 0; j < item.X[i].Length; j++)
                    points.Add(new StylusPoint(item.X[i][j], item.Y[i][j], item.Pressure[i][j]));
                var stroke = new Stroke(points);
                var da = new DrawingAttributes
                {
                    Color = item.Colors[i],
                    Width = item.Widths[i],
                    Height = item.Heights[i],
                    IgnorePressure = item.IgnorePressure[i],
                    StylusTipTransform = item.Matrix[i],
                    StylusTip = (StylusTip)item.StylusTip[i],
                    FitToCurve = item.FitToCurve[i],
                    IsHighlighter = item.IsHighlighter[i]
                };
                stroke.DrawingAttributes = da;
                origins[stroke] = i;
                strokes.Add(stroke);
            }
            using (var analyzer = new InkAnalyzer())
            {
                analyzer.AddStrokes(strokes);
                analyzer.SetStrokesType(strokes, StrokeType.Drawing);
                AnalysisAlternate alternate = null;
                int count = strokes.Count;
                var result = analyzer.Analyze();
                if (result.Successful)
                {
                    var alternates = analyzer.GetAlternates();
                    if (alternates.Count > 0)
                    {
                        while ((!alternates[0].Strokes.Contains(strokes[strokes.Count - 1])
                            || alternates[0].AlternateNodes.Count == 0
                            || !Supported(((InkDrawingNode)alternates[0].AlternateNodes[0]).GetShapeName())) && count >= 2)
                        {
                            analyzer.RemoveStroke(strokes[strokes.Count - count]);
                            count--;
                            result = analyzer.Analyze();
                            if (result.Successful) alternates = analyzer.GetAlternates();
                        }
                        alternate = alternates[0];
                    }
                }
                if (alternate == null || alternate.AlternateNodes.Count == 0) return null;
                var node = alternate.AlternateNodes[0] as InkDrawingNode;
                if (node == null || node.Strokes == null) return null;
                var indices = new List<int>();
                foreach (Stroke s in node.Strokes) { int original; if (origins.TryGetValue(s, out original)) indices.Add(original); }
                if (indices.Count == 0) return null;
                var rect = node.GetShape();
                if (rect == null) return null;
                var hot = node.HotPoints;
                double[] hx = new double[hot == null ? 0 : hot.Count], hy = new double[hot == null ? 0 : hot.Count];
                for (int i = 0; i < hx.Length; i++) { hx[i] = hot[i].X; hy[i] = hot[i].Y; }
                Point centroid = node.Centroid;
                string shapeName = node.GetShapeName();
                double width = rect.Width, height = rect.Height;
                // COM 节点、HotPoints 和矩形都只在此 STA 使用，随后释放 analyzer；对外只有复制的数值。
                return new InkShapeData { StrokeIndices = indices.ToArray(), ShapeName = shapeName,
                    Centroid = centroid, Width = width, Height = height, HotX = hx, HotY = hy };
            }
        }
    }
}
