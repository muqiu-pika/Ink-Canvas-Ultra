using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;

namespace Ink_Canvas.Helpers
{
    public class InkRecognizeHelper
    {
        private static bool AreStrokesUniform(StrokeCollection strokes)
        {
            if (strokes == null || strokes.Count == 0) return true;
            var first = strokes[0].DrawingAttributes;
            foreach (var stroke in strokes)
            {
                var attr = stroke.DrawingAttributes;
                if (attr.Color != first.Color || attr.Width != first.Width || attr.Height != first.Height)
                    return false;
            }
            return true;
        }

        public static ShapeRecognizeResult RecognizeShape(StrokeCollection strokes)
        {
            if (strokes == null || strokes.Count == 0)
                return default;

            // 新增：多段笔迹颜色或粗细不一致时不识别
            if (!AreStrokesUniform(strokes))
                return default;

            var analyzer = new InkAnalyzer();
            analyzer.AddStrokes(strokes);
            analyzer.SetStrokesType(strokes, System.Windows.Ink.StrokeType.Drawing);

            AnalysisAlternate analysisAlternate = null;
            int strokesCount = strokes.Count;
            var analysisResult = analyzer.Analyze();
            if (analysisResult.Successful)
            {
                var alternates = analyzer.GetAlternates();
                if (alternates.Count > 0)
                {
                    while ((!alternates[0].Strokes.Contains(strokes.Last()) ||
                        !IsContainShapeType(((InkDrawingNode)alternates[0].AlternateNodes[0]).GetShapeName()))
                        && strokesCount >= 2)
                    {
                        analyzer.RemoveStroke(strokes[strokes.Count - strokesCount]);
                        strokesCount--;
                        analysisResult = analyzer.Analyze();
                        if (analysisResult.Successful)
                        {
                            alternates = analyzer.GetAlternates();
                        }
                    }
                    analysisAlternate = alternates[0];
                }
            }

            analyzer.Dispose();

            if (analysisAlternate != null && analysisAlternate.AlternateNodes.Count > 0)
            {
                var node = analysisAlternate.AlternateNodes[0] as InkDrawingNode;
                return new ShapeRecognizeResult(node.Centroid, node.HotPoints, analysisAlternate, node);
            }

            return default;
        }

        public static bool IsContainShapeType(string name)
        {
            if (name.Contains("Triangle") || name.Contains("Circle") ||
                name.Contains("Rectangle") || name.Contains("Diamond") ||
                name.Contains("Parallelogram") || name.Contains("Square") ||
                name.Contains("Trapezoid") || name.Contains("Ellipse") ||
                name.Contains("Hexagon"))
            {
                return true;
            }
            return false;
        }

        #region 正六边形（苯环）几何拟合

        /// <summary>「接近正」的判定：各顶点到拟合正六边形对应顶点的最大偏差 ≤ 外接圆半径 × 此比例。</summary>
        private const double HexagonRegularTolerance = 0.20;

        /// <summary>边要足够直：边直段（内点）到鲁棒拟合直线的最大偏离 ≤ max(绝对值, 比例 × 顶点弦长)。</summary>
        private const double HexagonEdgeStraightRatio = 0.06;
        private const double HexagonEdgeStraightAbs = 5.0;

        /// <summary>边直段（内点）至少要占整条边采样点的比例：圆角化画法两端是弧段，直段太短说明角太圆，交给引擎兜底。</summary>
        private const double HexagonEdgeInlierRatio = 0.35;

        /// <summary>首尾缺口（没画拢）不超过周长的这个比例；更大缺口下闭合弦会切掉一个顶点，交给引擎拐点兜底。</summary>
        private const double HexagonMaxGapRatio = 0.10;

        /// <summary>圆形防护：边直段点到中心的平均半径 / 拟合半径 高于此值视为圆（正六边形 ≈ 0.88，圆 ≈ 1.0）。</summary>
        private const double HexagonCircleRatioGuard = 0.95;

        /// <summary>
        /// 圆形防护（入口级）：整条平滑闭环对最优拟合圆的 RMS 半径偏差 / 平均半径。
        /// 正六边形路径半径必然在 0.866R（边中）与 R（顶点）之间起伏，实测 ≥ 1.95%；
        /// 圆/近圆只有噪声与轻微 wobble，实测 ≤ 1.87%。阈值取 0.019。
        /// </summary>
        private const double HexagonCircleRmsGuard = 0.019;

        /// <summary>
        /// 边外鼓检查：正六边形（含圆角化画法）的边相对顶点弦只会向内凹或近似平直，
        /// 平均外鼓量 ≤ 弓边水平（约 4% 弦长）；圆弧 / 椭圆弧在顶点弦外侧均匀外鼓 ≥ 9% 弦长。
        /// 这是有符号判别：外鼓过大的边说明这条「边」其实是一段圆弧。
        /// </summary>
        private const double HexagonEdgeOutwardBulgeRatio = 0.07;

        /// <summary>
        /// 对一笔墨迹做正六边形拟合（纯几何，不依赖 InkAnalyzer）。
        /// 返回正六边形的 7 个点（首尾闭合）；不是六边形、或不是「接近正」的六边形时返回 null。
        ///
        /// 用途有两个：
        ///   1) 引擎判为 Hexagon 时，决定要不要拉正（只拉「本来就接近正」的）；
        ///   2) 引擎把略抖/圆角的六边形判成 Circle 时的兜底。
        /// </summary>
        /// <param name="stroke">待识别的单笔墨迹。</param>
        /// <param name="engineHotPoints">引擎给出的拐点（已按环绕顺序），几何拟合失败时用它兜底。</param>
        public static List<Point> TryFitRegularHexagon(Stroke stroke, PointCollection engineHotPoints)
        {
            try
            {
                var fitted = FitHexagonFromStroke(stroke);
                if (fitted != null) return fitted;

                // 几何拟合没通过（如缺口较大、拐点数不稳），但引擎明确给出 6 个拐点：直接按拐点判断是否接近正
                if (engineHotPoints != null && engineHotPoints.Count == 6)
                    return FitRegularFromVertices(engineHotPoints);
            }
            catch { }
            return null;
        }

        private static List<Point> FitHexagonFromStroke(Stroke stroke)
        {
            if (stroke == null) return null;

            // 去掉几乎重合的相邻点
            var raw = new List<Point>(stroke.StylusPoints.Count);
            Point last = new Point(double.NaN, double.NaN);
            foreach (StylusPoint sp in stroke.StylusPoints)
            {
                Point p = sp.ToPoint();
                if (!double.IsNaN(last.X) && (p - last).LengthSquared < 0.25) continue;
                raw.Add(p);
                last = p;
            }
            int n = raw.Count;
            if (n < 12) return null;

            double openLen = 0;
            for (int i = 1; i < n; i++) openLen += (raw[i] - raw[i - 1]).Length;
            if (openLen < 60) return null;

            // 收笔越过起点（过冲）：在后 45% 的点里找离起点最近处，截到最后一次靠近起点的地方。
            // 裁剪阈值放宽到 0.45 条边：快写苯环时常会画过头小半条边，裁不掉会在一条边上留一个往返尖刺，
            // 顶点数和直度检查都会被它带崩。
            int searchFrom = (int)(n * 0.55);
            int passIdx = n - 1;
            double passDist = double.MaxValue;
            for (int i = searchFrom; i < n; i++)
            {
                double d = (raw[i] - raw[0]).Length;
                if (d < passDist)
                {
                    passDist = d;
                    passIdx = i;
                }
            }
            if (passIdx < n - 1 && passDist <= 0.45 * openLen / 6.0) n = passIdx + 1;

            // 正好画拢：收笔点与起笔点重合，去掉重复的点，让闭环上每个位置只出现一次
            while (n > 12 && (raw[n - 1] - raw[0]).Length < 1.0) n--;

            double rawLen = 0;
            for (int i = 0; i < n; i++) rawLen += (raw[(i + 1) % n] - raw[i]).Length;
            if (rawLen < 60) return null;

            // 先按弧长重采样成均匀的点（每条边固定 24 个），再做环绕平滑压掉逐点抖动：
            // 这样无论笔迹是稀是密，平滑覆盖的弧长比例都一样，不会因点太稀把整条边磨圆。
            int rawCount = n;
            var resampled = ResampleCyclic(raw, n, rawLen);
            n = HexagonSampleCount;
            var pts = SmoothCyclic(resampled, n, 5);

            // 周长在平滑后的点上量：原始抖动会把路径长度虚增 30%~40%，用它算锚点位置会偏
            double perimeter = 0;
            for (int i = 0; i < n; i++) perimeter += (pts[(i + 1) % n] - pts[i]).Length;
            if (perimeter < 60) return null;

            // 没画拢：缺口用原始收笔点与起笔点的距离量
            // （重采样后的末点只是闭环上倒数第一个采样点，离起点恒为周长的 1/144，不能用它）
            double gap = (raw[rawCount - 1] - raw[0]).Length;
            if (gap > HexagonMaxGapRatio * perimeter)
            {
                return null;
            }

            // 入口级圆形防护：路径对最优拟合圆的起伏太小就是圆/近圆，别再往下走
            double circleRms = PathCircleRmsRatio(pts);
            if (circleRms < HexagonCircleRmsGuard)
            {
                return null;
            }

            // 把闭环拆成两段开放折线分别做 RDP（闭合图形的标准做法），起笔点在顶点上还是在边中间都能得到同一组顶点。
            // 锚点取「一组对边的中点」：不能直接用相距最远的两点（对顶点）——正六边形有一条边与对顶点连线平行，
            // 整条边到弦的距离处处相等，第一刀会被噪声决定落在边中间而不是顶点上。
            FindAnchorPair(pts, n, perimeter, out int ia, out int ib);
            int m = (ib - ia + n) % n;
            // loop：从 ia 出发沿笔迹方向绕一圈的完整序列，loop[m] = pts[ib]
            var loop = new List<Point>(n);
            for (int k = 0; k < n; k++) loop.Add(pts[(ia + k) % n]);

            // 后半圈：ib → 绕过末尾回到 ia
            var secondHalf = new List<int>(n - m + 1);
            for (int k = m; k < n; k++) secondHalf.Add(k);
            secondHalf.Add(0);

            // eps 双向搜索：拐点 > 6 说明 eps 偏小（留了噪声毛刺），>边长 1.3 倍逼近；拐点 < 6 说明 eps 偏大
            //（浅角被抹掉），×0.75 退回；两个方向都出现过时取几何平均往边界上夹，直到恰好 6 个拐点。
            double eps = Math.Max(2.0, 0.013 * perimeter);
            double epsHi = double.NaN; // 出现 <6 拐点的 eps（偏大）
            double epsLo = double.NaN; // 出现 >6 拐点的 eps（偏小）
            for (int iter = 0; iter < 24; iter++)
            {
                var keep = new bool[n];
                SimplifyRange(loop, 0, m, eps, keep);
                SimplifyIndices(loop, secondHalf, eps, keep);
                var corners = new List<int>();
                for (int k = 0; k < n; k++)
                    if (keep[k] && k != 0 && k != m) corners.Add(k); // 两端锚点在边上，不是顶点

                if (corners.Count == 6)
                {
                    return BuildHexagonFromCorners(loop, corners);
                }
                if (corners.Count > 6)
                {
                    epsLo = eps;
                    eps = double.IsNaN(epsHi) ? eps * 1.3 : Math.Sqrt(eps * epsHi);
                }
                else
                {
                    epsHi = eps;
                    eps = double.IsNaN(epsLo) ? eps * 0.75 : Math.Sqrt(eps * epsLo);
                    if (eps < 1.0) return null; // 拐点不足 6 且再放大分辨率也找不回：不是六边形
                }
            }
            return null;
        }

        private static List<Point> BuildHexagonFromCorners(List<Point> loop, List<int> corners)
        {
            int n = loop.Count;

            // 每条边做鲁棒直线拟合：圆角化画法在拐角附近是一段弧，拟合时当作离群点剔除，只用直段估方向。
            // 后面的顶点求交、直度检查、精修证据全部基于这条线和它的内点。
            var edgeCentroid = new Point[6];
            var edgeDir = new Vector[6];
            var edgeSamples = new List<Point>[6];
            var edgeInlier = new bool[6][];
            var edgeLimit = new double[6];
            for (int i = 0; i < 6; i++)
            {
                var samples = new List<Point>();
                int k = corners[i];
                int guard = 0;
                while (k != corners[(i + 1) % 6] && guard++ < n)
                {
                    samples.Add(loop[k]);
                    k = (k + 1) % n;
                }
                // 直段搜索与直度门槛共用同一个上限（按拐点弦长估计，顶点此时还没算出来），
                // 两处标准必须一致，否则窗口刚好的直段会被门槛误拒
                edgeLimit[i] = Math.Max(HexagonEdgeStraightAbs,
                    HexagonEdgeStraightRatio * (loop[corners[(i + 1) % 6]] - loop[corners[i]]).Length);
                if (!RobustFitLine(samples, edgeLimit[i], out edgeCentroid[i], out edgeDir[i], out edgeInlier[i]))
                    return null;
                edgeSamples[i] = samples;
            }

            // 相邻两条边的最小二乘直线交点 = 顶点（消除圆角/平滑带来的内缩）
            var vertices = new List<Point>(6);
            for (int i = 0; i < 6; i++)
            {
                Point cornerPoint = loop[corners[i]];
                Point q1 = edgeCentroid[(i + 5) % 6], q2 = edgeCentroid[i];
                Vector d1 = edgeDir[(i + 5) % 6], d2 = edgeDir[i];
                double cross = d1.X * d2.Y - d1.Y * d2.X;
                Point x = cornerPoint;
                if (Math.Abs(cross) >= 0.3)
                {
                    Vector diff = q2 - q1;
                    double t = (diff.X * d2.Y - diff.Y * d2.X) / cross;
                    x = q1 + t * d1;
                }

                // 交点离原来的拐点太远：不可信，退回拐点
                double span = (loop[corners[(i + 1) % 6]] - loop[corners[(i + 5) % 6]]).Length;
                if ((x - cornerPoint).Length > 0.5 * span || !IsFinitePoint(x))
                    x = cornerPoint;
                vertices.Add(x);
            }

            // 转向一致（凸）
            int sign = 0;
            for (int i = 0; i < 6; i++)
            {
                Vector e1 = vertices[(i + 1) % 6] - vertices[i];
                Vector e2 = vertices[(i + 2) % 6] - vertices[(i + 1) % 6];
                double z = e1.X * e2.Y - e1.Y * e2.X;
                if (Math.Abs(z) < 1e-6) return null;
                int s = Math.Sign(z);
                if (sign == 0) sign = s;
                else if (s != sign) return null;
            }

            // 边直度：内点残差 ≤ 上限，且内点占比、连续段长度都要够
            //（圆角化的弧段已作为离群点剔除，不再参与；纯波浪形的边内点不连续，会被连续段拦下）
            for (int i = 0; i < 6; i++)
            {
                var samples = edgeSamples[i];
                var inl = edgeInlier[i];
                int cnt = samples.Count;
                int inlierCount = 0, run = 0, bestRun = 0;
                double maxRes = 0;
                double limit = edgeLimit[i];
                for (int k = 0; k < cnt; k++)
                {
                    if (!inl[k])
                    {
                        run = 0;
                        continue;
                    }
                    inlierCount++;
                    run++;
                    if (run > bestRun) bestRun = run;
                    maxRes = Math.Max(maxRes, ResidualToLine(samples[k], edgeCentroid[i], edgeDir[i]));
                }
                if (inlierCount < Math.Max(5, HexagonEdgeInlierRatio * cnt)) { return null; }
                if (bestRun < 0.20 * cnt) { return null; }
                if (maxRes > limit) { return null; }

                // 全跨度检查：直段窗口只验收了边的中间一段，被 eps 合并掉的浅角（如把七边形当六边形）
                // 会藏在窗口外面。用「整条边的样本对顶点弦的带符号偏差」兜底，并按符号分限：
                // 合法的六边形边只可能向内凹（圆角化弧段 + 内弓 + 噪声 ≤ 20% 弦长，放宽到 25%），
                // 向外鼓只可能是「这条边其实是圆弧」或「浅角被 eps 合并」（圆弧 +13%、七边形浅角 +24%），收紧到 12%。
                // 参考弦用交点顶点：它把圆角化画法内缩的拐点恢复到尖角位置，合法六边形的边相对顶点弦呈现「向内凹」。
                Point va = vertices[i], vb = vertices[(i + 1) % 6];
                Vector chord = vb - va;
                double chordLen = chord.Length;
                if (chordLen < 1e-3) { return null; }
                Vector chordDir = chord / chordLen;
                // 环绕方向决定「外侧」法向：逆时针（有向面积为正）时外侧在行进方向右侧
                double winding = 0;
                for (int k = 0; k < 6; k++)
                {
                    Vector w1 = vertices[(k + 1) % 6] - vertices[k];
                    Vector w2 = vertices[(k + 2) % 6] - vertices[(k + 1) % 6];
                    winding += w1.X * w2.Y - w1.Y * w2.X;
                }
                double outwardSign = winding >= 0 ? 1 : -1;
                Vector nOut = new Vector(chordDir.Y * outwardSign, -chordDir.X * outwardSign);
                double bulgeSum = 0;
                double outLimit = Math.Max(2 * HexagonEdgeStraightAbs, 0.12 * chordLen);
                double inLimit = Math.Max(2 * HexagonEdgeStraightAbs, 0.25 * chordLen);
                foreach (Point p in samples)
                {
                    Vector rel = p - va;
                    double along = rel * chordDir;
                    double t = along / chordLen;
                    if (t < 0) t = 0; else if (t > 1) t = 1;
                    double sdev = (rel - t * chord) * nOut;
                    if (sdev > outLimit || -sdev > inLimit)
                    {
                        return null;
                    }
                    bulgeSum += sdev;
                }
                double bulgeMean = bulgeSum / samples.Count / chordLen;
                if (bulgeMean > HexagonEdgeOutwardBulgeRatio)
                {
                    return null;
                }
            }

            // 一步：6 顶点闭式最小二乘拟合 + 「接近正」门槛
            if (!TryFitRegular(vertices, out List<Point> stage1, out double rMean, out double stage1Dev))
                return null;
            if (stage1Dev > HexagonRegularTolerance * rMean) { return null; }

            // 圆形防护：正六边形边直段到中心的平均半径 ≈ 0.88 × 外接圆半径，圆上处处 ≈ 1.0。
            // 引擎把略圆的六边形判成 Circle 时这里要抢跑，但真圆/近圆不能被抢。
            Point hexCenter = new Point(0, 0);
            for (int i = 0; i < 6; i++)
            {
                hexCenter.X += stage1[i].X / 6;
                hexCenter.Y += stage1[i].Y / 6;
            }
            double rFit = (stage1[0] - hexCenter).Length;
            double inlierRadiusSum = 0;
            int inlierRadiusCount = 0;
            for (int i = 0; i < 6; i++)
            {
                var samples = edgeSamples[i];
                var inl = edgeInlier[i];
                for (int k = 0; k < samples.Count; k++)
                {
                    if (!inl[k]) continue;
                    inlierRadiusSum += (samples[k] - hexCenter).Length;
                    inlierRadiusCount++;
                }
            }
            if (inlierRadiusCount >= 6 && rFit > 1e-3 &&
                inlierRadiusSum / inlierRadiusCount > HexagonCircleRatioGuard * rFit)
            { return null; }

            // 二步：直段内点做高斯-牛顿精修；精修失败或校验不过就沿用一步结果（只会更好不会更差）
            var evidence = new List<Point>();
            for (int i = 0; i < 6; i++)
                for (int k = 0; k < edgeSamples[i].Count; k++)
                    if (edgeInlier[i][k]) evidence.Add(edgeSamples[i][k]);
            var refined = TryRefineRegularAgainstPoints(evidence, stage1, vertices);
            return refined ?? stage1;
        }

        /// <summary>
        /// 在边采样点里找「PCA 拟合最大残差 ≤ limit」的最长连续直段，以它作为这条边的拟合线与内点。
        /// 圆角化的弧段集中在两端，缩短窗口即可剔除；中间的毛刺点也会被窗口跳过。
        /// 用直线残差而不是弦偏差做验收：残差对噪声更稳，且弓边（整条边缓弯）不会被窗口缩短。
        /// 圆/近圆已在入口被路径圆形度防护拦下，这里不需要再防弧段。
        /// 找不到达标的窗口时退回全窗拟合，交给外层的占比/直度门槛拒绝。
        /// </summary>
        private static bool RobustFitLine(List<Point> samples, double limit, out Point centroid, out Vector dir, out bool[] inlier)
        {
            centroid = default;
            dir = default;
            inlier = null;
            int m = samples.Count;
            if (m < 6) return false;

            for (int len = m; len >= 6; len = len * 9 / 10)
            {
                for (int s = 0; s + len <= m; s++)
                {
                    double sx = 0, sy = 0;
                    for (int k = s; k < s + len; k++)
                    {
                        sx += samples[k].X;
                        sy += samples[k].Y;
                    }
                    Point c = new Point(sx / len, sy / len);
                    double sxx = 0, sxy = 0, syy = 0;
                    for (int k = s; k < s + len; k++)
                    {
                        double dx = samples[k].X - c.X, dy = samples[k].Y - c.Y;
                        sxx += dx * dx;
                        sxy += dx * dy;
                        syy += dy * dy;
                    }
                    double ang = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
                    Vector d = new Vector(Math.Cos(ang), Math.Sin(ang));
                    double maxRes = 0;
                    for (int k = s; k < s + len; k++)
                        maxRes = Math.Max(maxRes, ResidualToLine(samples[k], c, d));
                    if (maxRes > limit) continue;

                    centroid = c;
                    dir = d;
                    inlier = new bool[m];
                    for (int k = s; k < s + len; k++) inlier[k] = true;
                    return true;
                }
            }

            var all = new bool[m];
            for (int i = 0; i < m; i++) all[i] = true;
            inlier = all;
            return FitLineCore(samples, all, out centroid, out dir);
        }

        /// <summary>对 active 标记的点做主成分直线拟合。</summary>
        private static bool FitLineCore(List<Point> samples, bool[] active, out Point centroid, out Vector dir)
        {
            centroid = default;
            dir = default;
            double sx = 0, sy = 0, cnt = 0;
            for (int i = 0; i < samples.Count; i++)
            {
                if (!active[i]) continue;
                sx += samples[i].X;
                sy += samples[i].Y;
                cnt++;
            }
            if (cnt < 5) return false;
            centroid = new Point(sx / cnt, sy / cnt);
            double sxx = 0, sxy = 0, syy = 0;
            for (int i = 0; i < samples.Count; i++)
            {
                if (!active[i]) continue;
                double dx = samples[i].X - centroid.X, dy = samples[i].Y - centroid.Y;
                sxx += dx * dx;
                sxy += dx * dy;
                syy += dy * dy;
            }
            double ang = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
            dir = new Vector(Math.Cos(ang), Math.Sin(ang));
            return true;
        }

        /// <summary>点到直线的距离（dir 为单位方向）。</summary>
        private static double ResidualToLine(Point p, Point centroid, Vector dir)
        {
            double dx = p.X - centroid.X, dy = p.Y - centroid.Y;
            return Math.Abs(dx * dir.Y - dy * dir.X);
        }

        /// <summary>
        /// 二步精修：以一步拟合为初值，对（中心、边心距、朝向）做带阻尼的高斯牛顿迭代，
        /// 最小化各直段内点到其所属边的带符号距离。顶点是直线交点，会放大短边的方向误差；
        /// 直段内点才是数量最多、最可靠的证据。
        /// 精修结果偏离初值过多、或与手绘顶点的偏差过不了「接近正」门槛时返回 null（调用方沿用一步结果）。
        /// </summary>
        private static List<Point> TryRefineRegularAgainstPoints(IList<Point> evidence, List<Point> stage1, List<Point> drawnVertices)
        {
            if (evidence == null || evidence.Count < 12 || stage1 == null || drawnVertices == null ||
                stage1.Count != 7 || drawnVertices.Count != 6)
                return null;

            // 环绕方向：一律在逆时针空间里算（顺时针时把 y 取反，算完再翻回去）
            double area2 = 0;
            for (int i = 0; i < 6; i++)
            {
                Vector e1 = stage1[(i + 1) % 6] - stage1[i];
                Vector e2 = stage1[(i + 2) % 6] - stage1[(i + 1) % 6];
                area2 += e1.X * e2.Y - e1.Y * e2.X;
            }
            bool mirror = area2 < 0;

            var ev = new List<Point>(evidence.Count);
            for (int i = 0; i < evidence.Count; i++)
            {
                Point p = evidence[i];
                ev.Add(mirror ? new Point(p.X, -p.Y) : p);
            }
            var s1 = new List<Point>(7);
            for (int i = 0; i < 7; i++)
            {
                Point p = stage1[i];
                s1.Add(mirror ? new Point(p.X, -p.Y) : p);
            }

            double scx = 0, scy = 0;
            for (int i = 0; i < 6; i++)
            {
                scx += s1[i].X;
                scy += s1[i].Y;
            }
            scx /= 6;
            scy /= 6;
            double r1 = (s1[0] - new Point(scx, scy)).Length;
            if (r1 < 1e-3) return null;
            double th1 = Math.Atan2(s1[0].Y - scy, s1[0].X - scx);
            double a1 = r1 * Math.Cos(Math.PI / 6); // 边心距（内切圆半径）

            double cx = scx, cy = scy, a = a1, th = th1;
            double lambda = 1e-3;

            for (int iter = 0; iter < 6; iter++)
            {
                double jtj00 = 0, jtj01 = 0, jtj02 = 0, jtj03 = 0;
                double jtj11 = 0, jtj12 = 0, jtj13 = 0, jtj22 = 0, jtj23 = 0, jtj33 = 0;
                double g0 = 0, g1 = 0, g2 = 0, g3 = 0;
                double sse = 0;
                int used = 0;

                foreach (Point p in ev)
                {
                    double dx = p.X - cx, dy = p.Y - cy;
                    double phi = Math.Atan2(dy, dx);
                    double rel = phi - th;
                    rel -= Math.Floor(rel / (2 * Math.PI)) * 2 * Math.PI;
                    int k = (int)(rel / (Math.PI / 3));
                    if (k > 5) k = 5;
                    // 扇区两端（顶点方向）附近不参与：圆角化在该范围内自然偏离
                    if (Math.Abs(WrapAnglePi(phi - (th + k * Math.PI / 3))) < Math.PI / 18 ||
                        Math.Abs(WrapAnglePi(phi - (th + (k + 1) * Math.PI / 3))) < Math.PI / 18)
                        continue;

                    double psi = th + Math.PI / 6 + k * Math.PI / 3;
                    double nx = Math.Cos(psi), ny = Math.Sin(psi);
                    double e = nx * dx + ny * dy - a;
                    double j0 = -nx, j1 = -ny, j2 = -1.0, j3 = -ny * dx + nx * dy;
                    jtj00 += j0 * j0; jtj01 += j0 * j1; jtj02 += j0 * j2; jtj03 += j0 * j3;
                    jtj11 += j1 * j1; jtj12 += j1 * j2; jtj13 += j1 * j3;
                    jtj22 += j2 * j2; jtj23 += j2 * j3;
                    jtj33 += j3 * j3;
                    g0 += j0 * e; g1 += j1 * e; g2 += j2 * e; g3 += j3 * e;
                    sse += e * e;
                    used++;
                }

                if (used < 12) return null;

                bool improved = false;
                double stepScale = Math.Min(r1, 1e4);
                for (int trial = 0; trial < 3 && !improved; trial++)
                {
                    var A = new double[4, 4];
                    A[0, 0] = jtj00 * (1 + lambda); A[0, 1] = jtj01; A[0, 2] = jtj02; A[0, 3] = jtj03;
                    A[1, 0] = jtj01; A[1, 1] = jtj11 * (1 + lambda); A[1, 2] = jtj12; A[1, 3] = jtj13;
                    A[2, 0] = jtj02; A[2, 1] = jtj12; A[2, 2] = jtj22 * (1 + lambda); A[2, 3] = jtj23;
                    A[3, 0] = jtj03; A[3, 1] = jtj13; A[3, 2] = jtj23; A[3, 3] = jtj33 * (1 + lambda);
                    if (!Solve4(A, new[] { -g0, -g1, -g2, -g3 }, out var delta)) return null;

                    // 限步长，防止个别坏内点把解拉飞
                    delta[0] = Math.Max(-0.3 * stepScale, Math.Min(0.3 * stepScale, delta[0]));
                    delta[1] = Math.Max(-0.3 * stepScale, Math.Min(0.3 * stepScale, delta[1]));
                    delta[2] = Math.Max(-0.25 * a, Math.Min(0.25 * a, delta[2]));
                    delta[3] = Math.Max(-0.2, Math.Min(0.2, delta[3]));

                    double ncx = cx + delta[0], ncy = cy + delta[1], na = a + delta[2], nth = th + delta[3];
                    if (na <= 1e-3 || !IsFinitePoint(new Point(ncx, ncy)) || double.IsNaN(nth))
                    {
                        lambda *= 10;
                        continue;
                    }

                    double nsse = HexagonEdgeSse(ev, ncx, ncy, na, nth, out int nused);
                    if (nused >= 12 && nsse < sse)
                    {
                        cx = ncx; cy = ncy; a = na; th = nth;
                        lambda = Math.Max(lambda / 3, 1e-9);
                        improved = true;

                        if (Math.Abs(delta[0]) + Math.Abs(delta[1]) + Math.Abs(delta[2]) + Math.Abs(delta[3]) < 1e-4)
                            iter = 99; // 收敛，跳出外层
                    }
                    else
                    {
                        lambda *= 10;
                    }
                }
                if (!improved) break;
            }

            double r = a / Math.Cos(Math.PI / 6);
            if (!IsFinitePoint(new Point(cx, cy)) || double.IsNaN(th) || double.IsNaN(r) || r < 1e-3)
                return null;

            // 精修结果必须仍贴近一步拟合（防跑飞），且与手绘顶点的偏差过得了「接近正」门槛
            if (Math.Abs(r - r1) > 0.15 * r1) return null;
            if (Math.Abs(WrapAnglePi(th - th1)) > Math.PI / 12) return null;

            var dv = new List<Point>(6);
            for (int i = 0; i < 6; i++)
            {
                Point p = drawnVertices[i];
                dv.Add(mirror ? new Point(p.X, -p.Y) : p);
            }

            var refined = new List<Point>(7);
            double maxDev = 0;
            for (int i = 0; i < 6; i++)
            {
                double ang = th + i * Math.PI / 3;
                var w = new Point(cx + r * Math.Cos(ang), cy + r * Math.Sin(ang));
                maxDev = Math.Max(maxDev, (w - dv[i]).Length);
                refined.Add(w);
            }
            refined.Add(refined[0]);
            if (maxDev > HexagonRegularTolerance * r) return null;
            if (!IsFinitePoint(refined[0])) return null;

            if (!mirror) return refined;
            var back = new List<Point>(7);
            for (int i = 0; i < 7; i++)
                back.Add(new Point(refined[i].X, -refined[i].Y));
            return back;
        }

        /// <summary>给定六边形参数（中心 cx,cy、边心距 a、朝向 th），返回各内点到所属边的带符号距离平方和。</summary>
        private static double HexagonEdgeSse(IList<Point> ev, double cx, double cy, double a, double th, out int used)
        {
            double s = 0;
            used = 0;
            foreach (Point p in ev)
            {
                double dx = p.X - cx, dy = p.Y - cy;
                double phi = Math.Atan2(dy, dx);
                double rel = phi - th;
                rel -= Math.Floor(rel / (2 * Math.PI)) * 2 * Math.PI;
                int k = (int)(rel / (Math.PI / 3));
                if (k > 5) k = 5;
                if (Math.Abs(WrapAnglePi(phi - (th + k * Math.PI / 3))) < Math.PI / 18 ||
                    Math.Abs(WrapAnglePi(phi - (th + (k + 1) * Math.PI / 3))) < Math.PI / 18)
                    continue;
                double psi = th + Math.PI / 6 + k * Math.PI / 3;
                double nx = Math.Cos(psi), ny = Math.Sin(psi);
                double e = nx * dx + ny * dy - a;
                s += e * e;
                used++;
            }
            return s;
        }

        /// <summary>把角度折进 (−π, π]。</summary>
        private static double WrapAnglePi(double a)
        {
            while (a > Math.PI) a -= 2 * Math.PI;
            while (a < -Math.PI) a += 2 * Math.PI;
            return a;
        }

        /// <summary>
        /// 路径圆形度：整条闭环对最优拟合圆（Kåsa 代数拟合）的 RMS 半径偏差 / 平均半径。
        /// 正六边形路径半径在 0.866R～R 之间起伏，实测 ≥ 1.95%；圆/近圆只有噪声与轻微 wobble，≤ 1.87%。
        /// </summary>
        private static double PathCircleRmsRatio(IList<Point> pts)
        {
            int n = pts.Count;
            if (n < 12) return 1;

            // 标准 Kåsa：x² + y² + D·x + E·y + F = 0
            // 圆心 = (−D/2, −E/2)，r² = D²/4 + E²/4 − F
            double sxx = 0, sxy = 0, syy = 0, sx = 0, sy = 0, sxz = 0, syz = 0, sz = 0;
            for (int i = 0; i < n; i++)
            {
                double x = pts[i].X, y = pts[i].Y, z = x * x + y * y;
                sxx += x * x; sxy += x * y; syy += y * y;
                sx += x; sy += y;
                sxz += x * z; syz += y * z; sz += z;
            }

            var A = new double[3, 4];
            A[0, 0] = sxx; A[0, 1] = sxy; A[0, 2] = sx; A[0, 3] = -sxz;
            A[1, 0] = sxy; A[1, 1] = syy; A[1, 2] = sy; A[1, 3] = -syz;
            A[2, 0] = sx; A[2, 1] = sy; A[2, 2] = n; A[2, 3] = -sz;

            for (int col = 0; col < 3; col++)
            {
                int piv = col;
                for (int r = col + 1; r < 3; r++)
                    if (Math.Abs(A[r, col]) > Math.Abs(A[piv, col])) piv = r;
                if (Math.Abs(A[piv, col]) < 1e-9) return 1;
                if (piv != col)
                    for (int j = col; j <= 3; j++)
                    {
                        double t = A[col, j];
                        A[col, j] = A[piv, j];
                        A[piv, j] = t;
                    }
                double d = A[col, col];
                for (int j = col; j <= 3; j++) A[col, j] /= d;
                for (int r = 0; r < 3; r++)
                {
                    if (r == col) continue;
                    double f = A[r, col];
                    if (Math.Abs(f) < 1e-15) continue;
                    for (int j = col; j <= 3; j++) A[r, j] -= f * A[col, j];
                }
            }
            double D = A[0, 3], E = A[1, 3], F = A[2, 3];

            var center = new Point(-D / 2, -E / 2);
            double r2 = D * D / 4 + E * E / 4 - F;
            if (r2 <= 1e-6 || double.IsNaN(center.X) || double.IsNaN(center.Y)) return 1;

            double sum = 0, sum2 = 0;
            for (int i = 0; i < n; i++)
            {
                double d = (pts[i] - center).Length;
                sum += d;
                sum2 += d * d;
            }
            // 基准半径用实测平均距离：Kåsa 代数拟合对多边形路径会系统性高估半径，
            // 用拟合半径当基准会算出负方差
            double rMean = sum / n;
            if (rMean < 1e-3) return 1;
            double rms = Math.Sqrt(Math.Max(0, sum2 / n - rMean * rMean));
            return rms / rMean;
        }

        /// <summary>4×4 线性方程组高斯消元（部分主元）。</summary>
        private static bool Solve4(double[,] A, double[] b, out double[] x)
        {
            x = null;
            var m = new double[4, 5];
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 4; j++) m[i, j] = A[i, j];
                m[i, 4] = b[i];
            }
            for (int col = 0; col < 4; col++)
            {
                int piv = col;
                for (int r = col + 1; r < 4; r++)
                    if (Math.Abs(m[r, col]) > Math.Abs(m[piv, col])) piv = r;
                if (Math.Abs(m[piv, col]) < 1e-12) return false;
                if (piv != col)
                    for (int j = col; j <= 4; j++)
                    {
                        double t = m[col, j];
                        m[col, j] = m[piv, j];
                        m[piv, j] = t;
                    }
                double d = m[col, col];
                for (int j = col; j <= 4; j++) m[col, j] /= d;
                for (int r = 0; r < 4; r++)
                {
                    if (r == col) continue;
                    double f = m[r, col];
                    if (Math.Abs(f) < 1e-15) continue;
                    for (int j = col; j <= 4; j++) m[r, j] -= f * m[col, j];
                }
            }
            x = new double[4];
            for (int i = 0; i < 4; i++) x[i] = m[i, 4];
            return true;
        }

        private static bool IsFinitePoint(Point p)
        {
            return !(double.IsNaN(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.X) || double.IsInfinity(p.Y));
        }

        /// <summary>
        /// 由 6 个按环绕顺序排列的顶点拟合正六边形（对中心、半径、朝向做闭式最小二乘）。
        /// 模型顶点 = center + u·e^(i·dir·i·π/3)，对 (center, u) 是线性最小二乘；
        /// 六次单位根性质（Σcosψ = Σsinψ = 0）使法方程解耦：center = 顶点均值，
        /// u = (1/6)·Σ (v_i−center)·e^(−i·dir·i·π/3)，比「半径取均值、相位取圆均值」更贴近最优解。
        /// 顶点与拟合结果偏差过大（不够「接近正」）时返回 null。
        /// </summary>
        private static List<Point> FitRegularFromVertices(IList<Point> v)
        {
            if (!TryFitRegular(v, out List<Point> fitted, out double rMean, out double maxDev)) return null;
            return maxDev > HexagonRegularTolerance * rMean ? null : fitted;
        }

        private static bool TryFitRegular(IList<Point> v, out List<Point> fitted, out double rMean, out double maxDev)
        {
            fitted = null;
            rMean = 0;
            maxDev = 0;
            if (v == null || v.Count != 6) return false;

            double cx = 0, cy = 0;
            for (int i = 0; i < 6; i++)
            {
                cx += v[i].X;
                cy += v[i].Y;
            }
            var center = new Point(cx / 6, cy / 6);

            // 环绕方向：有向面积
            double area2 = 0;
            for (int i = 0; i < 6; i++)
            {
                Vector e1 = v[i] - center;
                Vector e2 = v[(i + 1) % 6] - center;
                area2 += e1.X * e2.Y - e1.Y * e2.X;
            }
            double dirSign = area2 >= 0 ? 1 : -1;

            double ux = 0, uy = 0;
            for (int i = 0; i < 6; i++)
            {
                double ang = dirSign * i * Math.PI / 3;
                double c = Math.Cos(ang), s = Math.Sin(ang);
                double dx = v[i].X - center.X, dy = v[i].Y - center.Y;
                ux += dx * c + dy * s;
                uy += -dx * s + dy * c;
                rMean += Math.Sqrt(dx * dx + dy * dy);
            }
            ux /= 6;
            uy /= 6;
            rMean /= 6;
            double r = Math.Sqrt(ux * ux + uy * uy);
            if (r < 1e-3) return false;
            double theta = Math.Atan2(uy, ux);

            fitted = new List<Point>(7);
            for (int i = 0; i < 6; i++)
            {
                double ang = theta + dirSign * i * Math.PI / 3;
                var w = new Point(center.X + r * Math.Cos(ang), center.Y + r * Math.Sin(ang));
                maxDev = Math.Max(maxDev, (w - v[i]).Length);
                fitted.Add(w);
            }
            fitted.Add(fitted[0]);
            return true;
        }

        /// <summary>重采样后的闭环点数（每条边 24 个）。</summary>
        private const int HexagonSampleCount = 144;

        /// <summary>把闭环按弧长均匀重采样成 count 个点（下标 0 仍对应起笔点）。</summary>
        private static List<Point> ResampleCyclic(List<Point> raw, int n, double perimeter)
        {
            // 到各点（含回到起点的闭合段）的累计弧长
            var cum = new double[n + 1];
            for (int i = 0; i < n; i++) cum[i + 1] = cum[i] + (raw[(i + 1) % n] - raw[i]).Length;
            cum[n] = perimeter;

            var result = new List<Point>(HexagonSampleCount);
            int seg = 0;
            for (int k = 0; k < HexagonSampleCount; k++)
            {
                double target = perimeter * k / HexagonSampleCount;
                while (seg < n - 1 && cum[seg + 1] < target) seg++;
                double len = cum[seg + 1] - cum[seg];
                double t = len > 1e-9 ? (target - cum[seg]) / len : 0;
                Point a = raw[seg];
                Point b = raw[(seg + 1) % n];
                result.Add(a + t * (b - a));
            }
            return result;
        }

        /// <summary>环绕平滑（下标按环长取模），用于压掉逐点抖动。</summary>
        private static List<Point> SmoothCyclic(List<Point> raw, int n, int window)
        {
            int half = window / 2;
            var result = new List<Point>(n);
            for (int i = 0; i < n; i++)
            {
                double sx = 0, sy = 0;
                for (int k = -half; k <= half; k++)
                {
                    int idx = (i + k + n) % n;
                    sx += raw[idx].X;
                    sy += raw[idx].Y;
                }
                result.Add(new Point(sx / window, sy / window));
            }
            return result;
        }

        /// <summary>
        /// 选两个锚点把闭环拆成两段：先找相距最远的两点（近似一对对顶点），再各沿笔迹倒退半个边长，
        /// 落到它们各自前面那条边的中点上——六边形里这两条边正好相对。
        /// </summary>
        private static void FindAnchorPair(List<Point> pts, int n, double perimeter, out int ia, out int ib)
        {
            int step = Math.Max(1, n / 48);
            int ip = 0, iq = 0;
            double best = -1;
            for (int i = 0; i < n; i += step)
            {
                for (int j = i + step; j < n; j += step)
                {
                    double d = (pts[i] - pts[j]).LengthSquared;
                    if (d > best)
                    {
                        best = d;
                        ip = i;
                        iq = j;
                    }
                }
            }

            // 粗搜是隔点采样的，在两点各自附近再精搜一遍
            for (int round = 0; round < 2; round++)
            {
                for (int k = -step; k <= step; k++)
                {
                    int cand = (ip + k + n) % n;
                    if ((pts[cand] - pts[iq]).LengthSquared > best)
                    {
                        best = (pts[cand] - pts[iq]).LengthSquared;
                        ip = cand;
                    }
                }
                for (int k = -step; k <= step; k++)
                {
                    int cand = (iq + k + n) % n;
                    if ((pts[ip] - pts[cand]).LengthSquared > best)
                    {
                        best = (pts[ip] - pts[cand]).LengthSquared;
                        iq = cand;
                    }
                }
            }

            double half = perimeter / 12.0;
            ia = WalkBackward(pts, n, ip, half);
            ib = WalkBackward(pts, n, iq, half);
            if (ia == ib) ib = (ib + 1) % n;
        }

        /// <summary>从 from 出发沿笔迹方向倒退，返回弧长最接近 target 的点下标。</summary>
        private static int WalkBackward(List<Point> pts, int n, int from, double target)
        {
            double acc = 0;
            int idx = from;
            int guard = 0;
            while (acc < target && guard++ < n)
            {
                int prev = (idx - 1 + n) % n;
                double d = (pts[prev] - pts[idx]).Length;
                if (acc + d > target && (target - acc) < (acc + d - target)) break; // 已越过目标且当前点更近
                acc += d;
                idx = prev;
            }
            return idx;
        }

        /// <summary>Ramer–Douglas–Peucker（迭代实现，避免深递归）：保留 [start, end] 内偏离弦超过 eps 的点。</summary>
        private static void SimplifyRange(List<Point> pts, int start, int end, double eps, bool[] keep)
        {
            var indices = new List<int>(end - start + 1);
            for (int i = start; i <= end; i++) indices.Add(i);
            SimplifyIndices(pts, indices, eps, keep);
        }

        private static void SimplifyIndices(List<Point> pts, List<int> indices, double eps, bool[] keep)
        {
            int count = indices.Count;
            if (count < 2) return;
            keep[indices[0]] = true;
            keep[indices[count - 1]] = true;

            var stack = new Stack<KeyValuePair<int, int>>();
            stack.Push(new KeyValuePair<int, int>(0, count - 1));
            while (stack.Count > 0)
            {
                var range = stack.Pop();
                int lo = range.Key, hi = range.Value;
                if (hi - lo < 2) continue;

                Point a = pts[indices[lo]];
                Point b = pts[indices[hi]];
                double maxD = 0;
                int maxI = -1;
                for (int i = lo + 1; i < hi; i++)
                {
                    double d = DistanceToSegment(pts[indices[i]], a, b);
                    if (d > maxD)
                    {
                        maxD = d;
                        maxI = i;
                    }
                }
                if (maxI >= 0 && maxD > eps)
                {
                    keep[indices[maxI]] = true;
                    stack.Push(new KeyValuePair<int, int>(lo, maxI));
                    stack.Push(new KeyValuePair<int, int>(maxI, hi));
                }
            }
        }

        private static double DistanceToSegment(Point p, Point a, Point b)
        {
            Vector ab = b - a;
            double len2 = ab.LengthSquared;
            if (len2 < 1e-9) return (p - a).Length;
            double t = ((p - a) * ab) / len2;
            if (t < 0) t = 0;
            else if (t > 1) t = 1;
            Point proj = a + t * ab;
            return (p - proj).Length;
        }

        #endregion

    }

    public enum RecognizeLanguage
    {
        SimplifiedChinese = 0x0804,
        TraditionalChinese = 0x7c03,
        English = 0x0809
    }

    public class ShapeRecognizeResult
    {
        public ShapeRecognizeResult(Point centroid, PointCollection hotPoints, AnalysisAlternate analysisAlternate, InkDrawingNode node)
        {
            Centroid = centroid;
            HotPoints = hotPoints;
            AnalysisAlternate = analysisAlternate;
            InkDrawingNode = node;
        }

        public AnalysisAlternate AnalysisAlternate { get; }

        public Point Centroid { get; set; }

        public PointCollection HotPoints { get; }

        public InkDrawingNode InkDrawingNode { get; }
    }

    //        return result;
    //    }

    //        return null;
    //    }

    //用于自动控制其他形状相对于圆的位置

    public class Circle
    {
        public Circle(Point centroid, double r, Stroke stroke)
        {
            Centroid = centroid;
            R = r;
            Stroke = stroke;
        }

        public Point Centroid { get; set; }

        public double R { get; set; }

        public Stroke Stroke { get; set; }
    }
}
