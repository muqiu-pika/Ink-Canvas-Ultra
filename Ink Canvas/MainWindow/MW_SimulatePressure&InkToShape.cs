using Ink_Canvas.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using Point = System.Windows.Point;

namespace Ink_Canvas
{
    public partial class MainWindow : Window
    {
        StrokeCollection newStrokes = new StrokeCollection();
        List<Circle> circles = new List<Circle>();
        const double LINE_STRAIGHTEN_THRESHOLD = 0.20;

        List<RectangleGuideLine> rectangleGuideLines = new List<RectangleGuideLine>();

        // 顿笔拉直状态已迁移至 MW_InkStraighten.cs 的会话式实现（_inkStraightenSessions）

        const double RECTANGLE_ENDPOINT_THRESHOLD = 30.0;
        const double RECTANGLE_ANGLE_THRESHOLD = 15.0;

        class RectangleGuideLine
        {
            public Stroke OriginalStroke { get; set; }
            public Point StartPoint { get; set; }
            public Point EndPoint { get; set; }
            public DateTime CreatedTime { get; set; }
            public double Angle { get; set; }
            public bool IsHorizontal { get; set; }
            public bool IsVertical { get; set; }

            public RectangleGuideLine(Stroke stroke, Point start, Point end)
            {
                OriginalStroke = stroke;
                StartPoint = start;
                EndPoint = end;
                CreatedTime = DateTime.Now;

                double deltaX = end.X - start.X;
                double deltaY = end.Y - start.Y;
                Angle = Math.Atan2(deltaY, deltaX);

                double angleDegrees = Math.Abs(Angle * 180.0 / Math.PI);
                double angleThreshold = Settings.InkToShape.RectangleAngleThreshold;
                IsHorizontal = angleDegrees < angleThreshold || angleDegrees > (180 - angleThreshold);
                IsVertical = Math.Abs(angleDegrees - 90) < angleThreshold;
            }
        }

        //此函数中的所有代码版权所有 WXRIW，在其他项目中使用前必须提前联系（wxriw@outlook.com），谢谢！
        private void inkCanvas_StrokeCollected(object sender, InkCanvasStrokeCollectedEventArgs e)
        {
            try
            {
                inkCanvas.Opacity = 1;

                // 插件自绘图形期间：任何漏网提交的笔迹都不得留在画布上。
                // 这是最后一道闸门——触摸拖动残留墨迹的兜底（预览层/原生收集/同步提交
                // 三条路径都已在前置环节拦截，这里再剥一次确保绝不残留）。
                // 例外：插件正式写入图形（PluginCommitBypassGuard）也走这条事件——
                // 不豁免会把刚完成的多边形/立体图形当场剥掉（完成即整体消失）。
                if (PluginInkPreviewSuppressed && !PluginCommitBypassGuard)
                {
                    try
                    {
                        if (e?.Stroke != null && inkCanvas.Strokes.Contains(e.Stroke))
                            inkCanvas.Strokes.Remove(e.Stroke);
                    }
                    catch { }
                    return;
                }

                // 顿笔拉直：会话已触发但原生笔画仍被收集提交时（时序边缘），在此把原始笔画替换为直线
                try
                {
                    if (TryApplyPendingInkStraighten(e.Stroke)) return;
                }
                catch { }

                // 新写了一笔：上一条弧的控制点收起（如果这一笔自己也被识别成弧，会重新显示）。
                // 弧自己 CommitArcEdit 走 Strokes.Add 不触发 StrokeCollected，这里不会误伤；
                // 仍加 committing 标志兜底，防止任何路径把弧提交当成新笔迹而收起控制点。
                try { if (!_arcCommittingStroke) { _arcHideReason = "new-stroke"; HideArcHandles(); } } catch { }
                // 这一笔若是「点按控制点外来确认曲线」留下的墨点，去掉它
                try { TryRemoveArcDismissTap(e.Stroke); } catch { }

                if (Settings.InkToShape.IsInkToShapeEnabled && !Environment.Is64BitProcess)
                {
                    // 形状识别是收笔后异步投递的（Background 优先级）。若识别排队期间
                    // 画布被换掉（切页/切模式），这一笔已经不属于当前画布了，
                    // 此时再做形状转换会把结果写进【新】页——表现为「笔迹跑到别的页」。
                    // 用画布代次号识别这种「画布已换」的情况，直接放弃本次识别。
                    int canvasGeneration = _canvasGeneration;
                    async void InkToShapeProcess()
                    {
                        try
                        {
                            if (canvasGeneration != _canvasGeneration) return;
                            var currentStroke = e.Stroke;
                            if (Settings.Canvas.AutoStraightenLine && IsPotentialStraightLine(currentStroke))
                            {
                                Point startPoint = currentStroke.StylusPoints[0].ToPoint();
                                Point endPoint = currentStroke.StylusPoints[currentStroke.StylusPoints.Count - 1].ToPoint();

                                bool shouldStraighten = ShouldStraightenLine(currentStroke);
                                if (shouldStraighten && Settings.Canvas.LineEndpointSnapping && (Settings.InkToShape.IsInkToShapeRectangle || Settings.InkToShape.IsInkToShapeTriangle))
                                {
                                    var snapped = GetSnappedEndpoints(startPoint, endPoint);
                                    if (snapped != null)
                                    {
                                        startPoint = snapped[0];
                                        endPoint = snapped[1];
                                    }
                                }

                                if (shouldStraighten)
                                {
                                    StylusPointCollection straightLinePoints = CreateStraightLine(startPoint, endPoint);
                                    var straightStroke = new Stroke(straightLinePoints)
                                    {
                                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                                    };
                                    SetNewBackupOfStroke();
                                    _currentCommitType = CommitReason.ShapeRecognition;
                                    inkCanvas.Strokes.Remove(currentStroke);
                                    inkCanvas.Strokes.Add(straightStroke);
                                    _currentCommitType = CommitReason.UserInput;
                                    if (newStrokes.Contains(currentStroke))
                                    {
                                        newStrokes.Remove(currentStroke);
                                        newStrokes.Add(straightStroke);
                                    }
                                    currentStroke = straightStroke;
                                }
                            }

                            newStrokes.Add(currentStroke);
                            if (newStrokes.Count > 4) newStrokes.RemoveAt(0);
                            for (int i = 0; i < newStrokes.Count; i++)
                            {
                                if (!inkCanvas.Strokes.Contains(newStrokes[i])) newStrokes.RemoveAt(i--);
                            }
                            for (int i = 0; i < circles.Count; i++)
                            {
                                if (!inkCanvas.Strokes.Contains(circles[i].Stroke)) {
                                    // 自动修复：若该圆的Stroke点数过少（如小于3），则判定为异常直线，移除
                                    if (circles[i].Stroke.StylusPoints.Count < 3) {
                                        inkCanvas.Strokes.Remove(circles[i].Stroke);
                                        circles.RemoveAt(i);
                                        i--;
                                        continue;
                                    }
                                    circles.RemoveAt(i);
                                    i--;
                                }
                            }
                            ProcessRectangleGuideLines(currentStroke);
                            var strokeReco = new StrokeCollection();
                            // 先把要分析的前缀几何/索引在 UI 上备份，再把数值交给专用 STA 线程调用 COM。
                            // 在 await 之前处于 UI 上下文，不把 WPF 对象交给工作线程；await 后可继续写 UI。
                            var candidates = new List<Stroke[]>();
                            bool suffixAllStraight = true;
                            bool[] potentialStraight = new bool[newStrokes.Count];
                            for (int i = 0; i < newStrokes.Count; i++)
                                potentialStraight[i] = newStrokes[i].StylusPoints.Count >= 10 && IsPotentialStraightLine(newStrokes[i]);
                            for (int i = newStrokes.Count - 1; i >= 0; i--)
                            {
                                if (!potentialStraight[i]) suffixAllStraight = false;
                                if (suffixAllStraight) continue;
                                var suffix = new Stroke[newStrokes.Count - i];
                                // 与原同步循环一致：后缀按「最新 → 最旧」降序进入识别器。
                                for (int j = 0; j < suffix.Length; j++) suffix[j] = newStrokes[newStrokes.Count - 1 - j];
                                candidates.Add(suffix);
                            }
                            var request = new List<Stroke[]>(candidates.Count + 1) { newStrokes.Cast<Stroke>().ToArray() };
                            request.AddRange(candidates);
                            // 分析期间用户可能继续落笔或撤销；await 返回后仍只应用当前页同一组墨迹的结果。
                            var responses = new ShapeAnalysisResult[request.Count];
                            for (int i = 0; i < request.Count; i++)
                            {
                                if (canvasGeneration != _canvasGeneration || newStrokes.Count == 0 || !inkCanvas.Strokes.Contains(request[i][0])) return;
                                try { responses[i] = await InkShapeAnalysisWorker.AnalyzeAsync(new StrokeCollection(request[i])); }
                                catch { return; } // 分析失败仅保留原笔画，不打断确认事件或后续书写。
                                if (canvasGeneration != _canvasGeneration || !newStrokes.SequenceEqual(request[0])
                                    || !inkCanvas.Strokes.Contains(request[i][0])
                                    || responses[i] != null && !responses[i].Matches(new StrokeCollection(request[i])))
                                    return;
                            }
                            if (!newStrokes.SequenceEqual(request[0]) || canvasGeneration != _canvasGeneration) return;
                            var result = responses[0];
                            for (int i = 1; i < responses.Length; i++)
                            {
                                var newResult = responses[i];
                                if (newResult != null && newResult.InkDrawingNode != null &&
                                    (newResult.InkDrawingNode.GetShapeName() == "Circle" || newResult.InkDrawingNode.GetShapeName() == "Ellipse"))
                                { result = newResult; break; }
                            }
                            // 弧形（抛物线、圆弧等）：引擎不认识开放的曲线，这里对刚收的这一笔做纯几何识别，
                            // 通过就替换成过 起点／顶点／终点 的曲线，并显示这三个控制点供拖动调整；
                            // 不通过的保持原样，继续走引擎的形状识别。
                            if (Settings.InkToShape.IsInkToShapeParabola && currentStroke != null &&
                                inkCanvas.Strokes.Contains(currentStroke))
                            {
                                // 曲线门限要跟着「直线拉直灵敏度」走，两者之间必须留死区，
                                // 否则手绘直线会被误判成曲线（详见 InkRecognizeHelper 的说明）。
                                InkRecognizeHelper.RefreshArcThreshold(Settings.InkToShape.LineStraightenSensitivity);
                                var arcFit = InkRecognizeHelper.TryFitArc(currentStroke);
                                if (arcFit != null && arcFit.Points != null && arcFit.Points.Count > 1)
                                {
                                    var arcStroke = new Stroke(new StylusPointCollection(arcFit.Points))
                                    {
                                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                                    };
                                    SetNewBackupOfStroke();
                                    _currentCommitType = CommitReason.ShapeRecognition;
                                    inkCanvas.Strokes.Remove(currentStroke);
                                    inkCanvas.Strokes.Add(arcStroke);
                                    _currentCommitType = CommitReason.UserInput;
                                    GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
                                    newStrokes = new StrokeCollection();
                                    ShowArcHandles(arcFit, arcStroke);
                                    return;
                                }
                            }
                            // 正六边形（苯环）：引擎判为 Hexagon 时拉正；手绘略抖/圆角的六边形常被引擎判成 Circle，
                            // 这里用几何拟合兜底抢在「圆」之前处理。只拉「本来就接近正」的，不够正的保持原样
                            //（若引擎判的是 Circle，则仍按原流程走圆识别）。
                            if (Settings.InkToShape.IsInkToShapeHexagon && result != null && result.InkDrawingNode != null)
                            {
                                var hexName = result.InkDrawingNode.GetShapeName();
                                bool isHexCandidate = hexName == "Hexagon" || hexName == "Circle";
                                // 只处理单笔：多笔被引擎合并成一个 Hexagon 时（如带双键短线的凯库勒式），整体替换会吞掉其余笔迹
                                if (isHexCandidate && result.InkDrawingNode.Strokes != null && result.InkDrawingNode.Strokes.Count == 1)
                                {
                                    var hexPoints = InkRecognizeHelper.TryFitRegularHexagon(
                                        result.InkDrawingNode.Strokes[0], result.InkDrawingNode.HotPoints);
                                    if (hexPoints != null)
                                    {
                                        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                                        foreach (Point hp in hexPoints)
                                        {
                                            if (hp.X < minX) minX = hp.X;
                                            if (hp.X > maxX) maxX = hp.X;
                                            if (hp.Y < minY) minY = hp.Y;
                                            if (hp.Y > maxY) maxY = hp.Y;
                                        }
                                        // 太小的不转（与圆一致，避免把书写中的小符号改掉）
                                        if (Math.Max(maxX - minX, maxY - minY) >= 75)
                                        {
                                            var hexStroke = new Stroke(new StylusPointCollection(hexPoints))
                                            {
                                                DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                                            };
                                            SetNewBackupOfStroke();
                                            _currentCommitType = CommitReason.ShapeRecognition;
                                            inkCanvas.Strokes.Remove(result.InkDrawingNode.Strokes);
                                            inkCanvas.Strokes.Add(hexStroke);
                                            _currentCommitType = CommitReason.UserInput;
                                            GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
                                            newStrokes = new StrokeCollection();
                                            return;
                                        }
                                    }
                                }
                            }
                            // 修正：防止result为null或InkDrawingNode为null时抛出异常
                            if (result != null && result.InkDrawingNode != null && result.InkDrawingNode.GetShapeName() == "Circle" && Settings.InkToShape.IsInkToShapeCircle)
                            {
                                var shape = result.InkDrawingNode.GetShape();
                                if (shape.Width > 75)
                                {
                                    foreach (Circle circle in circles)
                                    {
                                        if (Math.Abs(result.Centroid.X - circle.Centroid.X) / shape.Width < 0.12 &&
                                            Math.Abs(result.Centroid.Y - circle.Centroid.Y) / shape.Width < 0.12)
                                        {
                                            result.Centroid = circle.Centroid;
                                            break;
                                        }
                                        else
                                        {
                                            double d = (result.Centroid.X - circle.Centroid.X) * (result.Centroid.X - circle.Centroid.X) +
                                               (result.Centroid.Y - circle.Centroid.Y) * (result.Centroid.Y - circle.Centroid.Y);
                                            d = Math.Sqrt(d);
                                            double x = shape.Width / 2.0 + circle.R - d;
                                            if (Math.Abs(x) / shape.Width < 0.1)
                                            {
                                                double sinTheta = (result.Centroid.Y - circle.Centroid.Y) / d;
                                                double cosTheta = (result.Centroid.X - circle.Centroid.X) / d;
                                                double newX = result.Centroid.X + x * cosTheta;
                                                double newY = result.Centroid.Y + x * sinTheta;
                                                result.Centroid = new Point(newX, newY);
                                            }
                                            x = Math.Abs(circle.R - shape.Width / 2.0) - d;
                                            if (Math.Abs(x) / shape.Width < 0.1)
                                            {
                                                double sinTheta = (result.Centroid.Y - circle.Centroid.Y) / d;
                                                double cosTheta = (result.Centroid.X - circle.Centroid.X) / d;
                                                double newX = result.Centroid.X + x * cosTheta;
                                                double newY = result.Centroid.Y + x * sinTheta;
                                                result.Centroid = new Point(newX, newY);
                                            }
                                        }
                                    }

                                    Point iniP = new Point(result.Centroid.X - shape.Width / 2, result.Centroid.Y - shape.Height / 2);
                                    Point endP = new Point(result.Centroid.X + shape.Width / 2, result.Centroid.Y + shape.Height / 2);
                                    var pointList = GenerateEllipseGeometry(iniP, endP);
                                    var point = new StylusPointCollection(pointList);
                                    var stroke = new Stroke(point)
                                    {
                                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                                    };
                                    circles.Add(new Circle(result.Centroid, shape.Width / 2.0, stroke));
                                    SetNewBackupOfStroke();
                                    _currentCommitType = CommitReason.ShapeRecognition;
                                    inkCanvas.Strokes.Remove(result.InkDrawingNode.Strokes);
                                    inkCanvas.Strokes.Add(stroke);
                                    _currentCommitType = CommitReason.UserInput;
                                    newStrokes = new StrokeCollection();
                                }
                            }
                            else if (result != null && result.InkDrawingNode != null && result.InkDrawingNode.GetShapeName().Contains("Ellipse") && Settings.InkToShape.IsInkToShapeCircle)
                            {
                                var shape = result.InkDrawingNode.GetShape();
                                var p = result.InkDrawingNode.HotPoints;
                                double a = GetDistance(p[0], p[2]) / 2; //长半轴
                                double b = GetDistance(p[1], p[3]) / 2; //短半轴
                                if (a < b)
                                {
                                    double t = a;
                                    a = b;
                                    b = t;
                                }

                                result.Centroid = new Point((p[0].X + p[2].X) / 2, (p[0].Y + p[2].Y) / 2);
                                bool needRotation = true;

                                if (shape.Width > 75 || shape.Height > 75 && p.Count == 4)
                                {
                                    Point iniP = new Point(result.Centroid.X - shape.Width / 2, result.Centroid.Y - shape.Height / 2);
                                    Point endP = new Point(result.Centroid.X + shape.Width / 2, result.Centroid.Y + shape.Height / 2);

                                    foreach (Circle circle in circles)
                                    {
                                        if (Math.Abs(result.Centroid.X - circle.Centroid.X) / a < 0.2 &&
                                            Math.Abs(result.Centroid.Y - circle.Centroid.Y) / a < 0.2)
                                        {
                                            result.Centroid = circle.Centroid;
                                            iniP = new Point(result.Centroid.X - shape.Width / 2, result.Centroid.Y - shape.Height / 2);
                                            endP = new Point(result.Centroid.X + shape.Width / 2, result.Centroid.Y + shape.Height / 2);

                                            if (Math.Abs(a - circle.R) / a < 0.2)
                                            {
                                                if (shape.Width >= shape.Height)
                                                {
                                                    iniP.X = result.Centroid.X - circle.R;
                                                    endP.X = result.Centroid.X + circle.R;
                                                    iniP.Y = result.Centroid.Y - b;
                                                    endP.Y = result.Centroid.Y + b;
                                                }
                                                else
                                                {
                                                    iniP.Y = result.Centroid.Y - circle.R;
                                                    endP.Y = result.Centroid.Y + circle.R;
                                                    iniP.X = result.Centroid.X - a;
                                                    endP.X = result.Centroid.X + a;
                                                }
                                            }
                                            break;
                                        }
                                        else if (Math.Abs(result.Centroid.X - circle.Centroid.X) / a < 0.2)
                                        {
                                            double sinTheta = Math.Abs(circle.Centroid.Y - result.Centroid.Y) / circle.R;
                                            double cosTheta = Math.Sqrt(1 - sinTheta * sinTheta);
                                            double newA = circle.R * cosTheta;
                                            if (circle.R * sinTheta / circle.R < 0.9 && a / b > 2 && Math.Abs(newA - a) / newA < 0.3)
                                            {
                                                iniP.X = circle.Centroid.X - newA;
                                                endP.X = circle.Centroid.X + newA;
                                                iniP.Y = result.Centroid.Y - newA / 5;
                                                endP.Y = result.Centroid.Y + newA / 5;

                                                double topB = endP.Y - iniP.Y;

                                                SetNewBackupOfStroke();
                                                _currentCommitType = CommitReason.ShapeRecognition;
                                                inkCanvas.Strokes.Remove(result.InkDrawingNode.Strokes);
                                                newStrokes = new StrokeCollection();

                                                var _pointList = GenerateEllipseGeometry(iniP, endP, false, true);
                                                var _point = new StylusPointCollection(_pointList);
                                                var _stroke = new Stroke(_point)
                                                {
                                                    DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                                                };
                                                var _dashedLineStroke = GenerateDashedLineEllipseStrokeCollection(iniP, endP, true, false);
                                                StrokeCollection strokes = new StrokeCollection()
                                                {
                                                    _stroke,
                                                    _dashedLineStroke
                                                };
                                                inkCanvas.Strokes.Add(strokes);
                                                _currentCommitType = CommitReason.UserInput;
                                                return;
                                            }
                                        }
                                        else if (Math.Abs(result.Centroid.Y - circle.Centroid.Y) / a < 0.2)
                                        {
                                            double cosTheta = Math.Abs(circle.Centroid.X - result.Centroid.X) / circle.R;
                                            double sinTheta = Math.Sqrt(1 - cosTheta * cosTheta);
                                            double newA = circle.R * sinTheta;
                                            if (circle.R * sinTheta / circle.R < 0.9 && a / b > 2 && Math.Abs(newA - a) / newA < 0.3)
                                            {
                                                iniP.X = result.Centroid.X - newA / 5;
                                                endP.X = result.Centroid.X + newA / 5;
                                                iniP.Y = circle.Centroid.Y - newA;
                                                endP.Y = circle.Centroid.Y + newA;
                                                needRotation = false;
                                            }
                                        }
                                    }

                                    var newPoints = FixPointsDirection(p[0], p[2]);
                                    p[0] = newPoints[0];
                                    p[2] = newPoints[1];
                                    newPoints = FixPointsDirection(p[1], p[3]);
                                    p[1] = newPoints[0];
                                    p[3] = newPoints[1];

                                    var pointList = GenerateEllipseGeometry(iniP, endP);
                                    var point = new StylusPointCollection(pointList);
                                    var stroke = new Stroke(point)
                                    {
                                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                                    };

                                    if (needRotation)
                                    {
                                        Matrix m = new Matrix();
                                        FrameworkElement fe = e.Source as FrameworkElement;
                                        double tanTheta = (p[2].Y - p[0].Y) / (p[2].X - p[0].X);
                                        double theta = Math.Atan(tanTheta);
                                        m.RotateAt(theta * 180.0 / Math.PI, result.Centroid.X, result.Centroid.Y);
                                        stroke.Transform(m, false);
                                    }

                                    SetNewBackupOfStroke();
                                    _currentCommitType = CommitReason.ShapeRecognition;
                                    inkCanvas.Strokes.Remove(result.InkDrawingNode.Strokes);
                                    inkCanvas.Strokes.Add(stroke);
                                    _currentCommitType = CommitReason.UserInput;
                                    GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
                                    newStrokes = new StrokeCollection();
                                }
                            }
                            else if (result != null && result.InkDrawingNode != null && result.InkDrawingNode.GetShapeName().Contains("Triangle") && Settings.InkToShape.IsInkToShapeTriangle)
                            {
                                var shape = result.InkDrawingNode.GetShape();
                                var p = result.InkDrawingNode.HotPoints;
                                if ((Math.Max(Math.Max(p[0].X, p[1].X), p[2].X) - Math.Min(Math.Min(p[0].X, p[1].X), p[2].X) >= 100 ||
                                    Math.Max(Math.Max(p[0].Y, p[1].Y), p[2].Y) - Math.Min(Math.Min(p[0].Y, p[1].Y), p[2].Y) >= 100) && result.InkDrawingNode.HotPoints.Count == 3)
                                {
                                    var newPoints = FixPointsDirection(p[0], p[1]);
                                    p[0] = newPoints[0];
                                    p[1] = newPoints[1];
                                    newPoints = FixPointsDirection(p[0], p[2]);
                                    p[0] = newPoints[0];
                                    p[2] = newPoints[1];
                                    newPoints = FixPointsDirection(p[1], p[2]);
                                    p[1] = newPoints[0];
                                    p[2] = newPoints[1];

                                    var pointList = p.ToList();
                                    //pointList.Add(p[0]);
                                    var point = new StylusPointCollection(pointList);
                                    var stroke = new Stroke(GenerateFakePressureTriangle(point))
                                    {
                                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                                    };
                                    SetNewBackupOfStroke();
                                    _currentCommitType = CommitReason.ShapeRecognition;
                                    inkCanvas.Strokes.Remove(result.InkDrawingNode.Strokes);
                                    inkCanvas.Strokes.Add(stroke);
                                    _currentCommitType = CommitReason.UserInput;
                                    GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
                                    newStrokes = new StrokeCollection();
                                }
                            }
                            else if (result != null && result.InkDrawingNode != null &&
                                (result.InkDrawingNode.GetShapeName().Contains("Rectangle") ||
                                 result.InkDrawingNode.GetShapeName().Contains("Diamond") ||
                                 result.InkDrawingNode.GetShapeName().Contains("Parallelogram") ||
                                 result.InkDrawingNode.GetShapeName().Contains("Square") ||
                                 result.InkDrawingNode.GetShapeName().Contains("Trapezoid")) &&
                                Settings.InkToShape.IsInkToShapeRectangle)
                            {
                                var shape = result.InkDrawingNode.GetShape();
                                var p = result.InkDrawingNode.HotPoints;
                                if ((Math.Max(Math.Max(Math.Max(p[0].X, p[1].X), p[2].X), p[3].X) - Math.Min(Math.Min(Math.Min(p[0].X, p[1].X), p[2].X), p[3].X) >= 100 ||
                                    Math.Max(Math.Max(Math.Max(p[0].Y, p[1].Y), p[2].Y), p[3].Y) - Math.Min(Math.Min(Math.Min(p[0].Y, p[1].Y), p[2].Y), p[3].Y) >= 100) && result.InkDrawingNode.HotPoints.Count == 4)
                                {
                                    var newPoints = FixPointsDirection(p[0], p[1]);
                                    p[0] = newPoints[0];
                                    p[1] = newPoints[1];
                                    newPoints = FixPointsDirection(p[1], p[2]);
                                    p[1] = newPoints[0];
                                    p[2] = newPoints[1];
                                    newPoints = FixPointsDirection(p[2], p[3]);
                                    p[2] = newPoints[0];
                                    p[3] = newPoints[1];
                                    newPoints = FixPointsDirection(p[3], p[0]);
                                    p[3] = newPoints[0];
                                    p[0] = newPoints[1];

                                    var pointList = p.ToList();
                                    pointList.Add(p[0]);
                                    var point = new StylusPointCollection(pointList);
                                    var stroke = new Stroke(GenerateFakePressureRectangle(point))
                                    {
                                        DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
                                    };
                                    SetNewBackupOfStroke();
                                    _currentCommitType = CommitReason.ShapeRecognition;
                                    inkCanvas.Strokes.Remove(result.InkDrawingNode.Strokes);
                                    inkCanvas.Strokes.Add(stroke);
                                    _currentCommitType = CommitReason.UserInput;
                                    GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
                                    newStrokes = new StrokeCollection();
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            try { LogHelper.WriteLogToFile("形状识别异步应用失败 | " + ex.ToString(), LogHelper.LogType.Warning); } catch { }
                        }
                    }
                    // 墨迹识别（InkAnalyzer.Analyze 是同步 COM 调用，且会对最近几笔反复分析）
                    // 在 UI 线程上开销可观：高负载/大幅面书写时会直接造成“偶见墨迹延迟”。
                    // 旧的 Background 回调只排队，等待分析仍在 UI 执行。现在重型 COM 在专属 STA 分析，
                    // 本条 UI 回调自己也不阻塞，异步回来时仍先校验页代次及每一笔身份/版本。
                    _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, (Action)InkToShapeProcess);
                }

                // 显式契约优先：预览采样阶段已实时模拟压感的笔迹，跳过旧的"收笔后按速度重算"，
                // 保证所见即所得（模拟结果恰为 0.5 时也不会被误判后二次重算）。
                if (StrokeVisual.IsPressureSimulated(e.Stroke)) return;

                var collectedPoints = e.Stroke.StylusPoints;
                if (collectedPoints == null || collectedPoints.Count == 0) return;

                // 真实硬件压感：用 0.02 阈值（与 community HasRealPressureVariation 一致），
                // 比旧的 0.501 猜测更稳健，避免真实笔压被收笔后的速度模拟覆盖。
                bool hasHardwarePressure = false;
                foreach (var sp in collectedPoints)
                {
                    if (sp.PressureFactor > 0f && Math.Abs(sp.PressureFactor - 0.5f) > 0.02f)
                    {
                        hasHardwarePressure = true;
                        break;
                    }
                }

                // 全局屏蔽压感或固定粗细：展平为 0.5 并让 WPF 忽略压感。
                if (Settings.Canvas.DisablePressure || Settings.Canvas.PenPressureWidthMode == 2)
                {
                    var flat = new StylusPointCollection(collectedPoints.Count);
                    foreach (var sp in collectedPoints)
                        flat.Add(new StylusPoint(sp.X, sp.Y, 0.5f));
                    e.Stroke.StylusPoints = flat;
                    e.Stroke.DrawingAttributes.IgnorePressure = true;
                    return;
                }

                // 硬件压感优先：真实 PressureFactor 直通，关闭 IgnorePressure，绝不在收笔后按速度覆盖。
                if (hasHardwarePressure)
                {
                    e.Stroke.DrawingAttributes.IgnorePressure = false;
                    return;
                }

                // 荧光笔不做压感模拟（保留原行为）
                if (inkColor > 100 || e.Stroke.DrawingAttributes.IsHighlighter) return;

                try
                {
                    if (e.Stroke.StylusPoints.Count > 3)
                    {
                        // 原 Random 抽 3 个点算速度：同一条笔迹每次重算种子都不同；
                        // 改为首/中/末三个确定点，同笔迹种子稳定
                        var pts = e.Stroke.StylusPoints;
                        double _speed = GetPointSpeed(pts[0].ToPoint(), pts[pts.Count / 2].ToPoint(), pts[pts.Count - 1].ToPoint());

                        RandWindow.randSeed = (int)(_speed * 100000 * 1000);
                    }
                }
                catch { }

                switch (Settings.Canvas.InkStyle)
                {
                    case 1:
                        try
                        {
                            StylusPointCollection stylusPoints = new StylusPointCollection();
                            int n = e.Stroke.StylusPoints.Count - 1;
                            string s = "";

                            for (int i = 0; i <= n; i++)
                            {
                                double speed = GetPointSpeed(e.Stroke.StylusPoints[Math.Max(i - 1, 0)].ToPoint(), e.Stroke.StylusPoints[i].ToPoint(), e.Stroke.StylusPoints[Math.Min(i + 1, n)].ToPoint());
                                s += speed.ToString() + "\t";
                                StylusPoint point = new StylusPoint();
                                if (speed >= 0.25)
                                {
                                    point.PressureFactor = (float)(0.5 - 0.3 * (Math.Min(speed, 1.5) - 0.3) / 1.2);
                                }
                                else if (speed >= 0.05)
                                {
                                    point.PressureFactor = (float)0.5;
                                }
                                else
                                {
                                    point.PressureFactor = (float)(0.5 + 0.4 * (0.05 - speed) / 0.05);
                                }
                                point.X = e.Stroke.StylusPoints[i].X;
                                point.Y = e.Stroke.StylusPoints[i].Y;
                                stylusPoints.Add(point);
                            }
                            e.Stroke.StylusPoints = stylusPoints;
                        }
                        catch
                        {

                        }
                        break;
                    case 0:
                        try
                        {
                            StylusPointCollection stylusPoints = new StylusPointCollection();
                            int n = e.Stroke.StylusPoints.Count - 1;
                            double pressure = 0.1;
                            int x = 10;
                            if (n == 1) return;
                            if (n >= x)
                            {
                                for (int i = 0; i < n - x; i++)
                                {
                                    StylusPoint point = new StylusPoint();

                                    point.PressureFactor = (float)0.5;
                                    point.X = e.Stroke.StylusPoints[i].X;
                                    point.Y = e.Stroke.StylusPoints[i].Y;
                                    stylusPoints.Add(point);
                                }
                                for (int i = n - x; i <= n; i++)
                                {
                                    StylusPoint point = new StylusPoint();

                                    point.PressureFactor = (float)((0.5 - pressure) * (n - i) / x + pressure);
                                    point.X = e.Stroke.StylusPoints[i].X;
                                    point.Y = e.Stroke.StylusPoints[i].Y;
                                    stylusPoints.Add(point);
                                }
                            }
                            else
                            {
                                for (int i = 0; i <= n; i++)
                                {
                                    StylusPoint point = new StylusPoint();

                                    point.PressureFactor = (float)(0.4 * (n - i) / n + pressure);
                                    point.X = e.Stroke.StylusPoints[i].X;
                                    point.Y = e.Stroke.StylusPoints[i].Y;
                                    stylusPoints.Add(point);
                                }
                            }
                            e.Stroke.StylusPoints = stylusPoints;
                        }
                        catch
                        {

                        }
                        break;
                    case 3: //根据 mode == 0 改写，目前暂未完成
                        try
                        {
                            StylusPointCollection stylusPoints = new StylusPointCollection();
                            int n = e.Stroke.StylusPoints.Count - 1;
                            double pressure = 0.1;
                            int x = 8;
                            if (lastTouchDownTime < lastTouchUpTime)
                            {
                                double k = (lastTouchUpTime - lastTouchDownTime) / (n + 1); // 每个点之间间隔 k 毫秒
                                x = (int)(1000 / k); // 取 1000 ms 内的点
                            }

                            if (n >= x)
                            {
                                for (int i = 0; i < n - x; i++)
                                {
                                    StylusPoint point = new StylusPoint();

                                    point.PressureFactor = (float)0.5;
                                    point.X = e.Stroke.StylusPoints[i].X;
                                    point.Y = e.Stroke.StylusPoints[i].Y;
                                    stylusPoints.Add(point);
                                }
                                for (int i = n - x; i <= n; i++)
                                {
                                    StylusPoint point = new StylusPoint();

                                    point.PressureFactor = (float)((0.5 - pressure) * (n - i) / x + pressure);
                                    point.X = e.Stroke.StylusPoints[i].X;
                                    point.Y = e.Stroke.StylusPoints[i].Y;
                                    stylusPoints.Add(point);
                                }
                            }
                            else
                            {
                                for (int i = 0; i <= n; i++)
                                {
                                    StylusPoint point = new StylusPoint();

                                    point.PressureFactor = (float)(0.4 * (n - i) / n + pressure);
                                    point.X = e.Stroke.StylusPoints[i].X;
                                    point.Y = e.Stroke.StylusPoints[i].Y;
                                    stylusPoints.Add(point);
                                }
                            }
                            e.Stroke.StylusPoints = stylusPoints;
                        }
                        catch
                        {

                        }
                        break;
                }
            }
            catch { }
        }

        private void SetNewBackupOfStroke()
        {
            lastTouchDownStrokeCollection = inkCanvas.Strokes.Clone();
            // 原此处另存一份到 strokeCollections[whiteboardIndex]，该数组全仓无读取，已移除。
            // 注意 lastTouchDownStrokeCollection 本身仍被使用（MW_TouchEvents 用它的笔迹数做比较），
            // 因此上面这一行 Clone 不能一并去掉。
        }

        public double GetDistance(Point point1, Point point2)
        {
            return Math.Sqrt((point1.X - point2.X) * (point1.X - point2.X) + (point1.Y - point2.Y) * (point1.Y - point2.Y));
        }

        public double GetPointSpeed(Point point1, Point point2, Point point3)
        {
            return (Math.Sqrt((point1.X - point2.X) * (point1.X - point2.X) + (point1.Y - point2.Y) * (point1.Y - point2.Y))
                + Math.Sqrt((point3.X - point2.X) * (point3.X - point2.X) + (point3.Y - point2.Y) * (point3.Y - point2.Y)))
                / 20;
        }

        public Point[] FixPointsDirection(Point p1, Point p2)
        {
            if (Math.Abs(p1.X - p2.X) / Math.Abs(p1.Y - p2.Y) > 8)
            {
                double x = Math.Abs(p1.Y - p2.Y) / 2;
                if (p1.Y > p2.Y)
                {
                    p1.Y -= x;
                    p2.Y += x;
                }
                else
                {
                    p1.Y += x;
                    p2.Y -= x;
                }
            }
            else if (Math.Abs(p1.Y - p2.Y) / Math.Abs(p1.X - p2.X) > 8)
            {
                double x = Math.Abs(p1.X - p2.X) / 2;
                if (p1.X > p2.X)
                {
                    p1.X -= x;
                    p2.X += x;
                }
                else
                {
                    p1.X += x;
                    p2.X -= x;
                }
            }

            return new Point[2] { p1, p2 };
        }

        public StylusPointCollection GenerateFakePressureTriangle(StylusPointCollection points)
        {
            var result = new StylusPointCollection();
            result.Add(new StylusPoint(points[0].X, points[0].Y));
            result.Add(new StylusPoint(points[1].X, points[1].Y));
            result.Add(new StylusPoint(points[2].X, points[2].Y));
            result.Add(new StylusPoint(points[0].X, points[0].Y));
            return result;
        }

        public StylusPointCollection GenerateFakePressureRectangle(StylusPointCollection points)
        {
            return points;
        }

        public Point GetCenterPoint(Point point1, Point point2)
        {
            return new Point((point1.X + point2.X) / 2, (point1.Y + point2.Y) / 2);
        }

        public StylusPoint GetCenterPoint(StylusPoint point1, StylusPoint point2)
        {
            return new StylusPoint((point1.X + point2.X) / 2, (point1.Y + point2.Y) / 2);
        }

        double GetResolutionScale()
        {
            double baseWidth = 1920.0;
            double baseHeight = 1080.0;
            double screenWidth = SystemParameters.PrimaryScreenWidth;
            double screenHeight = SystemParameters.PrimaryScreenHeight;
            double scaleW = screenWidth / baseWidth;
            double scaleH = screenHeight / baseHeight;
            return (scaleW + scaleH) / 2.0;
        }

        bool IsPotentialStraightLine(Stroke stroke)
        {
            if (stroke.StylusPoints.Count < 5) return false;
            Point start = stroke.StylusPoints.First().ToPoint();
            Point end = stroke.StylusPoints.Last().ToPoint();
            double lineLength = GetDistance(start, end);
            double adaptiveThreshold = Settings.Canvas.AutoStraightenLineThreshold * GetResolutionScale();
            if (lineLength < adaptiveThreshold) return false;
            double threshold = Math.Max(0.01, Settings.InkToShape.LineStraightenSensitivity * 0.2);
            if (stroke.StylusPoints.Count >= 10)
            {
                int quarterIdx = stroke.StylusPoints.Count / 4;
                int midIdx = stroke.StylusPoints.Count / 2;
                int threeQuarterIdx = quarterIdx * 3;
                Point quarterPoint = stroke.StylusPoints[quarterIdx].ToPoint();
                Point midPoint = stroke.StylusPoints[midIdx].ToPoint();
                Point threeQuarterPoint = stroke.StylusPoints[threeQuarterIdx].ToPoint();
                double qd = DistanceFromLineToPoint(start, end, quarterPoint);
                double md = DistanceFromLineToPoint(start, end, midPoint);
                double td = DistanceFromLineToPoint(start, end, threeQuarterPoint);
                double rel = lineLength * threshold;
                if (qd > rel || md > rel || td > rel) return false;
            }
            return true;
        }

        bool ShouldStraightenLine(Stroke stroke)
        {
            Point start = stroke.StylusPoints.First().ToPoint();
            Point end = stroke.StylusPoints.Last().ToPoint();
            double lineLength = GetDistance(start, end);
            double adaptiveThreshold = Settings.Canvas.AutoStraightenLineThreshold * GetResolutionScale();
            if (lineLength < adaptiveThreshold) return false;
            double sensitivity = Settings.InkToShape.LineStraightenSensitivity;
            double maxDeviation = 0;
            double totalDeviation = 0;
            int count = 0;
            foreach (var sp in stroke.StylusPoints)
            {
                var p = sp.ToPoint();
                double d = DistanceFromLineToPoint(start, end, p);
                if (d > maxDeviation) maxDeviation = d;
                totalDeviation += d;
                count++;
            }
            double avg = totalDeviation / Math.Max(count, 1);
            double threshold = Math.Max(0.01, sensitivity * 0.2);
            if ((maxDeviation / lineLength) > threshold) return false;
            double variance = 0;
            foreach (var sp in stroke.StylusPoints)
            {
                var p = sp.ToPoint();
                double d = DistanceFromLineToPoint(start, end, p);
                variance += (d - avg) * (d - avg);
            }
            variance /= Math.Max(count, 1);
            double varianceThreshold = threshold * lineLength * 0.25;
            if (variance > varianceThreshold) return false;
            if (stroke.StylusPoints.Count > 10)
            {
                int midIdx = stroke.StylusPoints.Count / 2;
                var mid = stroke.StylusPoints[midIdx].ToPoint();
                double midDev = DistanceFromLineToPoint(start, end, mid);
                double midThreshold = lineLength * threshold * 0.8;
                if (midDev > midThreshold) return false;
            }
            return true;
        }

        StylusPointCollection CreateStraightLine(Point start, Point end)
        {
            var points = new StylusPointCollection();
            points.Add(new StylusPoint(start.X, start.Y, 0.5f));
            double distance = GetDistance(start, end);
            if (distance > 100)
            {
                for (int i = 1; i < 3; i++)
                {
                    double r = i / 3.0;
                    Point m = new Point(start.X + (end.X - start.X) * r, start.Y + (end.Y - start.Y) * r);
                    points.Add(new StylusPoint(m.X, m.Y, 0.5f));
                }
            }
            points.Add(new StylusPoint(end.X, end.Y, 0.5f));
            return points;
        }

        double DistanceFromLineToPoint(Point lineStart, Point lineEnd, Point point)
        {
            double lineLength = GetDistance(lineStart, lineEnd);
            if (lineLength == 0) return GetDistance(point, lineStart);
            double distance = Math.Abs((lineEnd.Y - lineStart.Y) * point.X - (lineEnd.X - lineStart.X) * point.Y + lineEnd.X * lineStart.Y - lineEnd.Y * lineStart.X) / lineLength;
            return distance;
        }

        Point[] GetSnappedEndpoints(Point start, Point end)
        {
            if (!Settings.Canvas.LineEndpointSnapping) return null;
            bool startSnapped = false;
            bool endSnapped = false;
            Point snappedStart = start;
            Point snappedEnd = end;
            double snapThreshold = Settings.Canvas.LineEndpointSnappingThreshold;
            foreach (var stroke in inkCanvas.Strokes)
            {
                if (stroke.StylusPoints.Count == 0) continue;
                Point s = stroke.StylusPoints.First().ToPoint();
                Point t = stroke.StylusPoints.Last().ToPoint();
                if (!startSnapped)
                {
                    if (GetDistance(start, s) < snapThreshold)
                    {
                        snappedStart = s; startSnapped = true;
                    }
                    else if (GetDistance(start, t) < snapThreshold)
                    {
                        snappedStart = t; startSnapped = true;
                    }
                }
                if (!endSnapped)
                {
                    if (GetDistance(end, s) < snapThreshold)
                    {
                        snappedEnd = s; endSnapped = true;
                    }
                    else if (GetDistance(end, t) < snapThreshold)
                    {
                        snappedEnd = t; endSnapped = true;
                    }
                }
                if (startSnapped && endSnapped) break;
            }
            if (startSnapped || endSnapped) return new[] { snappedStart, snappedEnd };
            return null;
        }

        void ProcessRectangleGuideLines(Stroke newStroke)
        {
            if (!Settings.InkToShape.IsInkToShapeRectangle) return;
            if (!IsPotentialStraightLine(newStroke)) return;
            Point startPoint = newStroke.StylusPoints[0].ToPoint();
            Point endPoint = newStroke.StylusPoints[newStroke.StylusPoints.Count - 1].ToPoint();
            var newGuideLine = new RectangleGuideLine(newStroke, startPoint, endPoint);
            CleanupExpiredGuideLines();
            rectangleGuideLines.Add(newGuideLine);
            CheckForRectangleFormation();
        }

        void CleanupExpiredGuideLines()
        {
            var expireTime = DateTime.Now.AddSeconds(-30);
            for (int i = rectangleGuideLines.Count - 1; i >= 0; i--)
            {
                var guideLine = rectangleGuideLines[i];
                if (guideLine.CreatedTime < expireTime || !inkCanvas.Strokes.Contains(guideLine.OriginalStroke))
                {
                    rectangleGuideLines.RemoveAt(i);
                }
            }
        }

        void CheckForRectangleFormation()
        {
            if (rectangleGuideLines.Count < 4) return;
            var rectangleLines = FindRectangleLines();
            if (rectangleLines != null && rectangleLines.Count == 4)
            {
                CreateRectangleFromLines(rectangleLines);
            }
        }

        List<RectangleGuideLine> FindRectangleLines()
        {
            var sortedLines = rectangleGuideLines.OrderByDescending(l => l.CreatedTime).ToList();
            for (int i = 0; i < sortedLines.Count - 3; i++)
            {
                for (int j = i + 1; j < sortedLines.Count - 2; j++)
                {
                    for (int k = j + 1; k < sortedLines.Count - 1; k++)
                    {
                        for (int l = k + 1; l < sortedLines.Count; l++)
                        {
                            var lines = new List<RectangleGuideLine> { sortedLines[i], sortedLines[j], sortedLines[k], sortedLines[l] };
                            if (CanFormRectangle(lines)) return lines;
                        }
                    }
                }
            }
            return null;
        }

        bool CanFormRectangle(List<RectangleGuideLine> lines)
        {
            if (lines.Count != 4) return false;
            var horizontalLines = lines.Where(l => l.IsHorizontal).ToList();
            var verticalLines = lines.Where(l => l.IsVertical).ToList();
            if (horizontalLines.Count != 2 || verticalLines.Count != 2) return false;
            return CheckEndpointConnections(horizontalLines, verticalLines);
        }

        bool CheckEndpointConnections(List<RectangleGuideLine> horizontalLines, List<RectangleGuideLine> verticalLines)
        {
            var intersectionPoints = new List<Point>();
            foreach (var hLine in horizontalLines)
            {
                foreach (var vLine in verticalLines)
                {
                    var intersection = GetLineIntersection(hLine, vLine);
                    if (intersection.HasValue)
                    {
                        if (IsPointNearLineEndpoints(intersection.Value, hLine) && IsPointNearLineEndpoints(intersection.Value, vLine))
                        {
                            intersectionPoints.Add(intersection.Value);
                        }
                    }
                }
            }
            return intersectionPoints.Count >= 4;
        }

        Point? GetLineIntersection(RectangleGuideLine line1, RectangleGuideLine line2)
        {
            double x1 = line1.StartPoint.X, y1 = line1.StartPoint.Y;
            double x2 = line1.EndPoint.X, y2 = line1.EndPoint.Y;
            double x3 = line2.StartPoint.X, y3 = line2.StartPoint.Y;
            double x4 = line2.EndPoint.X, y4 = line2.EndPoint.Y;
            double denom = (x1 - x2) * (y3 - y4) - (y1 - y2) * (x3 - x4);
            if (Math.Abs(denom) < 1e-10) return null;
            double t = ((x1 - x3) * (y3 - y4) - (y1 - y3) * (x3 - x4)) / denom;
            double intersectionX = x1 + t * (x2 - x1);
            double intersectionY = y1 + t * (y2 - y1);
            return new Point(intersectionX, intersectionY);
        }

        bool IsPointNearLineEndpoints(Point point, RectangleGuideLine line)
        {
            double distToStart = GetDistance(point, line.StartPoint);
            double distToEnd = GetDistance(point, line.EndPoint);
            double endpointThreshold = Settings.InkToShape.RectangleEndpointThreshold;
            return distToStart <= endpointThreshold || distToEnd <= endpointThreshold;
        }

        void CreateRectangleFromLines(List<RectangleGuideLine> lines)
        {
            var corners = CalculateRectangleCorners(lines);
            if (corners == null || corners.Count != 4) return;
            var pointList = new List<Point>(corners) { corners[0] };
            var point = new StylusPointCollection(pointList);
            var rectangleStroke = new Stroke(GenerateFakePressureRectangle(point))
            {
                DrawingAttributes = inkCanvas.DefaultDrawingAttributes.Clone()
            };
            SetNewBackupOfStroke();
            _currentCommitType = CommitReason.ShapeRecognition;
            foreach (var line in lines)
            {
                if (inkCanvas.Strokes.Contains(line.OriginalStroke))
                {
                    inkCanvas.Strokes.Remove(line.OriginalStroke);
                }
            }
            inkCanvas.Strokes.Add(rectangleStroke);
            _currentCommitType = CommitReason.UserInput;
            foreach (var line in lines) rectangleGuideLines.Remove(line);
            newStrokes = new StrokeCollection();
        }

        List<Point> CalculateRectangleCorners(List<RectangleGuideLine> lines)
        {
            var horizontalLines = lines.Where(l => l.IsHorizontal).ToList();
            var verticalLines = lines.Where(l => l.IsVertical).ToList();
            if (horizontalLines.Count != 2 || verticalLines.Count != 2) return null;
            var corners = new List<Point>();
            foreach (var h in horizontalLines)
            {
                foreach (var v in verticalLines)
                {
                    var intersection = GetLineIntersection(h, v);
                    if (intersection.HasValue) corners.Add(intersection.Value);
                }
            }
            if (corners.Count != 4) return null;
            return SortRectangleCorners(corners);
        }

        List<Point> SortRectangleCorners(List<Point> corners)
        {
            if (corners.Count != 4) return corners;
            double centerX = corners.Average(p => p.X);
            double centerY = corners.Average(p => p.Y);
            var center = new Point(centerX, centerY);
            return corners.OrderBy(p => Math.Atan2(p.Y - center.Y, p.X - center.X)).ToList();
        }
    }
}
