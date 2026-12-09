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

        #region 二次函数（抛物线）几何拟合

        /// <summary>包围盒长边至少这么大才转（与圆/六边形一致，避免把书写中的小弯钩改掉）。</summary>
        private const double ParabolaMinSize = 75.0;

        /// <summary>闭合防护：首尾缺口同时小于笔迹长度 × 此比例、且小于包围盒对角线 × 下一个比例，才视为闭合图形（圆/椭圆/乱圈）。</summary>
        private const double ParabolaMaxClosureRatio = 0.15;

        /// <summary>闭合防护的第二条件。细高抛物线首尾距离相对笔长也很小（高=2 宽时约 0.19），只靠笔长比例会误拒。</summary>
        private const double ParabolaMinGapDiagonalRatio = 0.35;

        /// <summary>
        /// 浅弧/直线下限：二次项在 x 跨度上的幅度必须 ≥ x 跨度 × 此比例，才认为是"真的一条弧"。
        ///
        /// 这个值不能孤立地定，必须与「自动拉直」的判据配套，否则两者会交叠：
        ///   · 自动拉直（MainWindow.IsPotentialStraightLine）的判据是
        ///     LineStraightenSensitivity × 0.2，默认 0.8 → 16%；弓高不到弦长 16% 的笔迹会被拉成直线；
        ///   · 曲线门限若比它低（原来固定 0.10），那么"拉直不要、又够格当弧"的手绘直线会被误判成曲线。
        ///     实测 200/400px 弦长、弓高比 0.10 起 5/5 被误判。
        ///
        /// 现在门限 = 拉直判据 × <see cref="ParabolaArcOverStraightenRatio"/>（默认 16% × 1.4 = 22.4%），
        /// 两者之间留下 16%~22.4% 的"死区"：既不拉直、也不当曲线，保持手绘原样。
        /// 门限随用户的拉直灵敏度自适应，调节灵敏度不会重新制造交叠。
        /// </summary>
        private const double ParabolaDefaultMinSagittaRatio = 0.224;

        /// <summary>
        /// 曲线门限相对「直线拉直判据」的倍数。&gt;1 保证中间必有一段谁也不认的死区；
        /// 1.4 对应默认灵敏度下 16% → 22.4%。实测低于 1.3 时直线误判开始出现。
        /// </summary>
        private const double ParabolaArcOverStraightenRatio = 1.4;

        /// <summary>当前生效的曲线门限。由形状识别管线按设置刷新，默认用内置值。</summary>
        private static double _parabolaMinSagittaRatio = ParabolaDefaultMinSagittaRatio;

        /// <summary>
        /// 按当前「直线拉直灵敏度」刷新曲线门限，确保曲线门限始终高于拉直判据、中间留出死区。
        /// 灵敏度取值 0.05~2.00，对应门限约 0.014~0.56。
        ///
        /// 关键约束：门限绝不能低于拉直判据，否则两者交叠、直线又会被误判成曲线。
        /// 因此下限取「拉直判据 × 1.1」，而不是一个固定的绝对下限——固定下限在灵敏度很小时
        /// 会反过来压到判据之下（实测灵敏度 0.20、下限 0.05 时，0.05 &lt; 判据×1.4 会被顶回，造成 1 例误判）。
        /// </summary>
        public static void RefreshArcThreshold(double lineStraightenSensitivity)
        {
            double straighten = Math.Max(0.01, lineStraightenSensitivity * 0.2);
            double ratio = straighten * ParabolaArcOverStraightenRatio;
            // 上限防止灵敏度调到极高后曲线永不可用；不再设绝对下限——下限一律由判据推导，
            // 这样任何灵敏度下门限都严格高于判据，死区必然存在。
            _parabolaMinSagittaRatio = Math.Min(ratio, 0.56);
        }

        /// <summary>近竖直直线防护：一次项幅度 > 二次项幅度 × 此比例时不认（合法抛物线最多约 1.4 倍）。</summary>
        private const double ParabolaMaxLinearRatio = 6.0;

        /// <summary>对称轴方向搜索：画面坐标里验收不过时，在 ±此角度范围内按此步长（度）粗搜对称轴方向。</summary>
        private const int ParabolaAxisStep = 10;
        private const int ParabolaAxisMaxSearch = 80;

        /// <summary>轴方向搜索时每个坐标系最多用这么多点（等间隔抽稀），验收时才用全部点。</summary>
        private const int ParabolaProbeCount = 160;

        /// <summary>转向一致性检验：笔迹等分的段数。</summary>
        private const int ParabolaTurnStations = 12;

        /// <summary>转向一致性检验：少数方向的转角合计 > max(此值, 多数方向合计 × 下一个比例) 判为有拐点。</summary>
        private const double ParabolaTurnOppositeAbs = 20.0;
        private const double ParabolaTurnOppositeRatio = 0.3;

        /// <summary>V 形防护：以最远点为界的两条臂，各自到直线的最大偏离与 RMS 偏离都小于对应门限（px，分箱均值上量）说明是两条直边。</summary>
        private const double ParabolaVShapeAbs = 3.0;
        private const double ParabolaVShapeRmsAbs = 1.6;

        /// <summary>
        /// 尖角防护：最大单段转角占总转角超过此比例即认为是 √/对勾/V 的尖角，不是弧。
        /// 真弧（圆弧/抛物线/指数/正弦单峰）转向均匀分布，实测集中度 ≤ 0.15；
        /// √/V 的转向几乎全集中在尖角，≈ 1.0。取 0.5 留足余量。
        /// </summary>
        private const double ParabolaCornerConcentration = 0.5;

        /// <summary>
        /// 尖角防护的绝对转角下限（防噪，避免把几乎笔直的轻微抖动当成尖角）。
        /// 取 8° 足够低：短臂极短的 √（如只带一个小左钩的对勾）顶点转角可能只有 9~15°，
        /// 依然要能拦住；真正的判别靠转向集中度 conc（真弧 ≤0.23，√/V ≥0.85）。
        /// </summary>
        private const double ParabolaCornerTurnAbs = 8.0;

        /// <summary>拟合优度：各点到拟合曲线的残差 RMS ≤ max(绝对值, 比例 × 包围盒长边 × 弧度放大系数)。认的是「弧」而不是严格的抛物线，所以放得宽。</summary>
        private const double ParabolaRmsRatio = 0.04;
        private const double ParabolaRmsAbs = 3.5;

        /// <summary>拟合优度：残差折算法向时允许的最大斜率。细高抛物线（高 = 2 宽）端部斜率约 16，封顶后那里按纵向残差的 1/4 计。</summary>
        private const double ParabolaSlopeCap = 4.0;

        /// <summary>拟合优度：截尾最大残差（丢掉最差 2%，容忍起收笔的小钩）≤ max(绝对值, 比例 × 包围盒长边)。</summary>
        private const double ParabolaMaxRatio = 0.10;
        private const double ParabolaMaxAbs = 11.0;

        /// <summary>
        /// 对一笔开放的墨迹做弧形识别（纯几何，不依赖 InkAnalyzer）：在合适的坐标系里做二次最小二乘，
        /// 通过验收后返回过「起点／离首尾弦最远的点／终点」的二次曲线和这三个控制点；不是弧时返回 null。
        /// 圆弧、抛物线（含对称轴倾斜的）、指数曲线、正弦单峰都认；闭合图形、直线、V 形/对勾、S 形不认。
        ///
        /// 流程：去重 → 尺寸门槛 → 搜索坐标系方向（粗搜 + 逐步精修）→ 在残差最小的坐标系里
        /// 按 x 分箱取均值 → 带鲁棒权重的二次最小二乘 → 验收（闭合/直线/V 形/残差）→ 过三点的二次曲线。
        /// </summary>
        public static ArcFitResult TryFitArc(Stroke stroke)
        {
            try
            {
                return FitParabolaFromStroke(stroke);
            }
            catch { }
            return null;
        }

        /// <summary>只取曲线采样点的简便入口（等价于 TryFitArc(stroke)?.Points）。</summary>
        public static List<Point> TryFitParabola(Stroke stroke)
        {
            var fit = TryFitArc(stroke);
            return fit?.Points;
        }

        /// <summary>
        /// 过三个控制点的二次曲线（画面坐标）。坐标系取「对称轴相对画面竖直方向旋转 angleDeg 度」，
        /// 在该坐标系里三点决定唯一的一条 y = ax² + bx + c。拖动控制点时调用它重建曲线。
        /// 中间点被限制在两端点之间（至少离两端 5% 的跨度），否则曲线会翻卷；两端点在该坐标系里重合时返回 null。
        /// </summary>
        /// <summary>
        /// 过三个控制点的二次曲线（画面坐标）。坐标系取「对称轴相对画面竖直方向旋转 angleDeg 度」，
        /// 在该坐标系里三点决定唯一的一条 y = ax² + bx + c。拖动控制点时调用它重建曲线
        ///（先调 RefineArcAngle 让顶点落在中间控制点上）。曲线的范围覆盖全部三个控制点；三点里有两点在该坐标系里重合时返回 null。
        /// </summary>
        public static List<Point> BuildArcCurve(ArcFitResult fit)
        {
            if (!TryArcFrame(fit, fit?.AngleDeg ?? 0, out var fr))
            {
                // 三点共线时二次项退化为零：换到某个坐标系后两点横坐标可能精确重合（分母为 0），
                // TryArcFrame 失败，调用方（MoveArcHandle）只能保留上一次的曲线，看起来就是中点瞬移/卡住。
                // 共线本身就是一条直线，直接按起点→中点→终点在画面坐标里给一条采样直线，谁都不动。
                // 只有真正退化（TryArcFrame 建不出曲线）时才走这里，正常抛物线不受影响。
                return AreArcControlPointsCollinear(fit) ? BuildCollinearArcLine(fit) : null;
            }
            var result = new List<Point>(81);
            const int Samples = 80;
            for (int i = 0; i <= Samples; i++)
            {
                double u = fr.Lo + (fr.Hi - fr.Lo) * i / Samples;
                double v = ArcFrameValue(ref fr, u);
                if (double.IsNaN(v) || double.IsInfinity(v)) return null;
                result.Add(ArcFrameToScreen(ref fr, u, v));
            }
            return result;
        }

        /// <summary>
        /// 三个控制点是否（近似）共线：中点到首尾连线的垂距不超过 1px。
        /// 共线时二次曲线退化成直线，没有顶点，RefineArcAngle 的「顶点贴近中间点」目标失效
        ///（ArcVertexDistance 返回 MaxValue），搜索出来的方向纯属噪声，会让曲线和中间点看起来瞬移。
        /// 这种情况按用户要求保留当前状态：方向不动、中间点不动。
        /// </summary>
        private static bool AreArcControlPointsCollinear(ArcFitResult fit)
        {
            if (fit == null) return false;
            Vector chord = fit.End - fit.Start;
            double len = chord.Length;
            if (len < 1e-6) return false; // 首尾重合不是共线退化，交给 TryArcFrame 兜底
            Vector rel = fit.Apex - fit.Start;
            double dist = Math.Abs(rel.X * chord.Y - rel.Y * chord.X) / len;
            return dist < 1.0;
        }

        /// <summary>
        /// 三点共线时的曲线：直接在画面坐标里沿「覆盖三个控制点的直线」均匀采样 81 点。
        /// 直线由最远的两个控制点确定，第三个点落在其上（共线判定保证垂距 &lt; 1px），不改动任何控制点。
        /// 这样拖动经过共线状态时预览线连续、中点留在原地。
        /// </summary>
        private static List<Point> BuildCollinearArcLine(ArcFitResult fit)
        {
            const int Samples = 80;
            var result = new List<Point>(Samples + 1);

            // 取沿 chord 方向投影最远的两个端点作为直线两端（中点拖出到两端之外时也要覆盖）
            Vector chord = fit.End - fit.Start;
            double chordLen = chord.Length;
            chord.Normalize();
            double t0 = 0, t1 = chordLen, ta = (fit.Apex - fit.Start) * chord;
            if (ta < t0) t0 = ta;
            if (ta > t1) t1 = ta;
            Point from = fit.Start + t0 * chord;
            Point to = fit.Start + t1 * chord;

            for (int i = 0; i <= Samples; i++)
            {
                double t = (double)i / Samples;
                result.Add(from + t * (to - from));
            }
            return result;
        }

        /// <summary>
        /// 调整曲线所在坐标系的方向，让曲线的顶点（最高/最低点）落在中间控制点上。
        ///
        /// ArcVertexDistance 对角度高度非凸：近共线时极度敏感（差 0.5° 可差上百像素），
        /// 从单一初值做局部下降会卡在局部极小，导致曲线顶点飞离中点（「点成一直线后点和线飘走」）。
        /// 这里用「全局粗扫找最优盆地 + 局部精修」：先在当前角度附近 ±90° 以 3° 步长扫一遍，
        /// 取 ArcVertexDistance 最小的角度作为初值，再逐步细分到 0.05°。
        /// 这样既不依赖单一初值，也不会破坏顶点偏一侧的正常抛物线。
        /// </summary>
        public static void RefineArcAngle(ArcFitResult fit)
        {
            if (fit == null) return;

            // 角度有 180° 周期性：先把 origin 规范到 [-90, 90)，再从它出发扫一个完整周期。
            // 不规范化会让角度逐帧累积漂移（跑到 ±几百度），跨 180° 时 u 轴翻转、
            // BuildArcCurve 的点序列整体反向，视觉上就是曲线「飘走/闪烁」。
            double origin = fit.AngleDeg % 180.0;
            if (origin >= 90) origin -= 180;
            if (origin < -90) origin += 180;
            double bestAngle = origin, best = double.MaxValue;
            for (double ang = origin - 90; ang <= origin + 90; ang += 2)
            {
                double v = ArcVertexDistance(fit, ang);
                // v 相等（尤其共线时 angle 与 angle±180 都令 v=0）时选离 origin 最近的，
                // 保证角度逐帧连续，不在两个等价解之间来回跳导致曲线点序列反转。
                if (v < best - 1e-6 || (Math.Abs(v - best) <= 1e-6 && Math.Abs(ang - origin) < Math.Abs(bestAngle - origin)))
                { best = v; bestAngle = ang; }
            }

            // 粗扫最优点附近做局部下降，步长 2° → … → 0.0078°。
            // 近共线时 ArcVertexDistance 对角度极敏感，需细到 0.01° 以内才能把顶点稳稳压在中点上。
            for (double step = 2.0; step >= 0.0078; step /= 2)
            {
                for (int guard = 0; guard < 20; guard++)
                {
                    double up = ArcVertexDistance(fit, bestAngle + step), down = ArcVertexDistance(fit, bestAngle - step);
                    if (up < best && up <= down) { best = up; bestAngle += step; }
                    else if (down < best) { best = down; bestAngle -= step; }
                    else break;
                }
            }
            fit.AngleDeg = bestAngle;
        }

        /// <summary>
        /// 在给定坐标系方向下，过三个控制点的二次曲线的顶点到中间控制点的距离（px）。
        /// 三点共线时曲线退化为直线、没有顶点，但中点就落在这条直线上，返回 0（不是无穷大），
        /// 免得 RefineArcAngle 在共线附近被假无穷误导、也避免调试指标误报「飘走」。
        /// 建不出曲线返回无穷大。
        /// </summary>
        public static double ArcVertexDistance(ArcFitResult fit, double angleDeg)
        {
            if (!TryArcFrame(fit, angleDeg, out var fr)) return double.MaxValue;
            if (AreArcControlPointsCollinear(fit)) return 0;
            // 在 u = −1、0、1 三处取值，解出 v(u) = A·u² + B·u + C 的二次项与一次项系数
            double vm = ArcFrameValue(ref fr, -1), v0 = ArcFrameValue(ref fr, 0), vp = ArcFrameValue(ref fr, 1);
            double A = (vp + vm) / 2 - v0, B = (vp - vm) / 2;
            if (Math.Abs(A) < 1e-9) return double.MaxValue;
            double uv = -B / (2 * A);
            if (uv < fr.Lo) uv = fr.Lo;
            else if (uv > fr.Hi) uv = fr.Hi;
            Point vertex = ArcFrameToScreen(ref fr, uv, ArcFrameValue(ref fr, uv));
            return (vertex - fit.Apex).Length;
        }

        private struct ArcFrame
        {
            public double Cs, Sn, Ox, Oy;
            public double U0, V0, U1, V1, U2, V2;
            public double D01, D12, D2;
            public double Lo, Hi;   // 曲线的横向范围（覆盖三个控制点）
        }

        /// <summary>把三个控制点转到「对称轴相对画面竖直方向旋转 angleDeg 度」的坐标系里，并做端点排序与中间点夹取。</summary>
        private static bool TryArcFrame(ArcFitResult fit, double angleDeg, out ArcFrame fr)
        {
            fr = default;
            if (fit == null) return false;
            fr.Cs = Math.Cos(angleDeg * Math.PI / 180);
            fr.Sn = Math.Sin(angleDeg * Math.PI / 180);
            fr.Ox = (fit.Start.X + fit.Apex.X + fit.End.X) / 3;
            fr.Oy = (fit.Start.Y + fit.Apex.Y + fit.End.Y) / 3;
            double sx = fit.Start.X - fr.Ox, sy = fit.Start.Y - fr.Oy;
            double ax = fit.Apex.X - fr.Ox, ay = fit.Apex.Y - fr.Oy;
            double ex = fit.End.X - fr.Ox, ey = fit.End.Y - fr.Oy;
            double u0 = sx * fr.Cs - sy * fr.Sn, v0 = sx * fr.Sn + sy * fr.Cs;
            double u1 = ax * fr.Cs - ay * fr.Sn, v1 = ax * fr.Sn + ay * fr.Cs;
            double u2 = ex * fr.Cs - ey * fr.Sn, v2 = ex * fr.Sn + ey * fr.Cs;
            if (u0 > u2)
            {
                Swap(ref u0, ref u2); Swap(ref v0, ref v2);
            }

            // 不把中间点夹进两端点之间：三点共线、中间点被拖到两端点之外时，夹取会让曲线经过另一个位置，
            // 而控制点留在原地（点不在曲线上）。改为曲线的范围始终覆盖三个控制点，谁都不跳。
            // C 形的弧也是靠这一点：两个端点在该坐标系里几乎重合，曲线要从一端绕过顶点到另一端。
            fr.U0 = u0; fr.V0 = v0; fr.U1 = u1; fr.V1 = v1; fr.U2 = u2; fr.V2 = v2;
            double d01 = (u0 - u1) * (u0 - u2), d12 = (u1 - u0) * (u1 - u2), d2 = (u2 - u0) * (u2 - u1);
            if (Math.Abs(d01) < 1e-9 || Math.Abs(d12) < 1e-9 || Math.Abs(d2) < 1e-9) return false;
            fr.D01 = d01; fr.D12 = d12; fr.D2 = d2;
            // 曲线的横向范围：三个控制点的最小到最大
            fr.Lo = Math.Min(u0, Math.Min(u1, u2));
            fr.Hi = Math.Max(u0, Math.Max(u1, u2));
            return fr.Hi - fr.Lo > 1e-3 && !double.IsNaN(fr.Hi - fr.Lo);
        }

        /// <summary>拉格朗日插值：坐标系里横坐标为 u 处的纵坐标。</summary>
        private static double ArcFrameValue(ref ArcFrame fr, double u)
        {
            double l0 = (u - fr.U1) * (u - fr.U2) / fr.D01;
            double l1 = (u - fr.U0) * (u - fr.U2) / fr.D12;
            double l2 = (u - fr.U0) * (u - fr.U1) / fr.D2;
            return fr.V0 * l0 + fr.V1 * l1 + fr.V2 * l2;
        }

        private static Point ArcFrameToScreen(ref ArcFrame fr, double u, double v)
        {
            return new Point(u * fr.Cs + v * fr.Sn + fr.Ox, -u * fr.Sn + v * fr.Cs + fr.Oy);
        }

        private static void Swap(ref double a, ref double b)
        {
            double t = a; a = b; b = t;
        }

        /// <summary>
        /// 转向一致性检验：把笔迹等分成若干段并各取质心，相邻段之间的转角有正有负，
        /// 且「少数方向」的转角合计超过 max(绝对值, 多数方向合计 × 比例) 时，认为有拐点（S 形）。
        /// </summary>
        private static bool HasInflection(List<Point> src, int n, out double totalTurn)
        {
            totalTurn = 0;
            int stations = Math.Min(ParabolaTurnStations, Math.Max(6, n / 4));
            int seg = n / stations;
            var cx = new double[stations];
            var cy = new double[stations];
            var cnt = new int[stations];
            for (int i = 0; i < n; i++)
            {
                int k = Math.Min(stations - 1, i / seg);
                cx[k] += src[i].X;
                cy[k] += src[i].Y;
                cnt[k]++;
            }
            double positive = 0, negative = 0;
            for (int k = 1; k + 1 < stations; k++)
            {
                double v1x = cx[k] / cnt[k] - cx[k - 1] / cnt[k - 1], v1y = cy[k] / cnt[k] - cy[k - 1] / cnt[k - 1];
                double v2x = cx[k + 1] / cnt[k + 1] - cx[k] / cnt[k], v2y = cy[k + 1] / cnt[k + 1] - cy[k] / cnt[k];
                double turn = Math.Atan2(v1x * v2y - v1y * v2x, v1x * v2x + v1y * v2y) * 180 / Math.PI;
                if (turn > 0) positive += turn; else negative -= turn;
            }
            double minority = Math.Min(positive, negative), majority = Math.Max(positive, negative);
            totalTurn = majority - minority;
            return minority > ParabolaTurnOppositeAbs && minority > ParabolaTurnOppositeRatio * majority;
        }

        /// <summary>
        /// 尖角检测：把笔迹等分成质心站，算相邻站之间的转角序列。
        /// 真弧的转向平滑分布，最大单段转角只占总转角一小部分；
        /// √/对勾/V 的转向集中在尖角一点，最大单段转角几乎等于总转角。
        /// 当「最大转角 ≥ ParabolaCornerTurnAbs」且「最大转角 / 总转角 ≥ ParabolaCornerConcentration」时判为尖角。
        /// 用质心站而非逐点，逐点噪声被平均掉，抗抖动。
        /// </summary>
        private static bool HasSharpCorner(List<Point> src, int n)
        {
            int stations = Math.Min(ParabolaTurnStations, Math.Max(6, n / 4));
            int seg = Math.Max(1, n / stations);
            var cx = new double[stations];
            var cy = new double[stations];
            var cnt = new int[stations];
            for (int i = 0; i < n; i++)
            {
                int k = Math.Min(stations - 1, i / seg);
                cx[k] += src[i].X;
                cy[k] += src[i].Y;
                cnt[k]++;
            }
            double maxTurn = 0, totalTurn = 0;
            for (int k = 1; k + 1 < stations; k++)
            {
                double v1x = cx[k] / cnt[k] - cx[k - 1] / cnt[k - 1], v1y = cy[k] / cnt[k] - cy[k - 1] / cnt[k - 1];
                double v2x = cx[k + 1] / cnt[k + 1] - cx[k] / cnt[k], v2y = cy[k + 1] / cnt[k + 1] - cy[k] / cnt[k];
                double turn = Math.Abs(Math.Atan2(v1x * v2y - v1y * v2x, v1x * v2x + v1y * v2y) * 180 / Math.PI);
                if (turn > maxTurn) maxTurn = turn;
                totalTurn += turn;
            }
            if (totalTurn < ParabolaCornerTurnAbs) return false;
            return maxTurn >= ParabolaCornerTurnAbs && maxTurn >= ParabolaCornerConcentration * totalTurn;
        }

        private static ArcFitResult FitParabolaFromStroke(Stroke stroke)
        {
            if (stroke == null) return null;

            // 去掉几乎重合的相邻点
            var src = new List<Point>(stroke.StylusPoints.Count);
            Point last = new Point(double.NaN, double.NaN);
            foreach (StylusPoint sp in stroke.StylusPoints)
            {
                Point p = sp.ToPoint();
                if (!IsFinitePoint(p)) continue;
                if (!double.IsNaN(last.X) && (p - last).LengthSquared < 0.25) continue;
                src.Add(p);
                last = p;
            }
            int n = src.Count;
            if (n < 12) return null;

            // 整体包围盒（与坐标系无关）
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            for (int i = 0; i < n; i++)
            {
                if (src[i].X < minX) minX = src[i].X;
                if (src[i].X > maxX) maxX = src[i].X;
                if (src[i].Y < minY) minY = src[i].Y;
                if (src[i].Y > maxY) maxY = src[i].Y;
            }
            if (!IsFinitePoint(new Point(minX, minY))) return null;
            if (Math.Max(maxX - minX, maxY - minY) < ParabolaMinSize) return null;

            // 转向一致性：一条简单的弧，切线方向沿笔迹一路转下去（圆弧、抛物线、指数曲线、超过半圆的 C 形都如此）；
            // S 形会先转过去再转回来。按笔迹等分成若干段、各段取质心后再算转角，逐点噪声被平均掉。
            // 总转角留给后面的残差门限用：弯得越多，与「一条抛物线」的差别本来就越大，门限要相应放宽。
            double totalTurn;
            if (HasInflection(src, n, out totalTurn)) return null;
            // 残差门限的放大系数：总转角每多 90° 放大一倍（170° 以内的圆弧与抛物线本就相近，几乎不放）
            double arcSlack = 1 + totalTurn / 90;

            // 对称轴方向搜索：抛物线只有换到沿对称轴的坐标系里才是 y = f(x)。
            // 不偏向竖直方向——小倾角的抛物线在画面坐标里也能勉强验收，但拟合结果会明显走样，
            // 所以一律先找残差最小的方向，再在那里完整验收。
            // 首尾几乎相接的笔迹（圆、椭圆、闭合的圈）换哪个坐标系都是闭合图形，直接放弃。
            {
                double gap = (src[n - 1] - src[0]).Length;
                double diagonal = Math.Sqrt((maxX - minX) * (maxX - minX) + (maxY - minY) * (maxY - minY));
                if (diagonal > 1e-3 && gap < ParabolaMinGapDiagonalRatio * diagonal) return null;
            }

            // 搜索用抽稀后的点（方向不需要很准的残差），验收再用全部点——这一步在收笔后执行，要省着算
            List<Point> probe = src;
            int probeStride = Math.Max(1, (n + ParabolaProbeCount - 1) / ParabolaProbeCount);
            if (probeStride > 1)
            {
                probe = new List<Point>((n + probeStride - 1) / probeStride + 1);
                for (int i = 0; i < n; i += probeStride) probe.Add(src[i]);
                if (probe[probe.Count - 1] != src[n - 1]) probe.Add(src[n - 1]);
            }
            int pn = probe.Count;

            // 粗搜：画面坐标（0°）与 ±10°…±80°；精修：在最优方向附近按 5°、2.5°…0.125° 逐步逼近。
            // 要逼近得够细：角度差零点几度就会在残差里留下系统性的小偏差
            double bestAngle = 0, bestRms = double.MaxValue;
            for (int d = 0; d <= ParabolaAxisMaxSearch; d += ParabolaAxisStep)
            {
                for (int side = 0; side <= 1; side++)
                {
                    double angle = side == 0 ? d : -d;
                    double r = FitParabolaFrame(probe, pn, angle, false, 1, out _);
                    if (r < bestRms)
                    {
                        bestRms = r;
                        bestAngle = angle;
                    }
                    if (d == 0) break;
                }
            }
            if (double.IsNaN(bestRms) || double.IsInfinity(bestRms)) return null;
            for (double step = ParabolaAxisStep / 2.0; step >= 0.125; step /= 2)
            {
                for (int side = -1; side <= 1; side += 2)
                {
                    double angle = bestAngle + side * step;
                    double r = FitParabolaFrame(probe, pn, angle, false, 1, out _);
                    if (r < bestRms)
                    {
                        bestRms = r;
                        bestAngle = angle;
                    }
                }
            }
            // 再用全部点把方向精修一遍：抽稀点上噪声会把最小值挪动零点几度，而最后验收用的是全部点，
            // 这点角度差在大图上就是几像素的系统性残差
            bestRms = FitParabolaFrame(src, n, bestAngle, false, 1, out _);
            for (double step = 1.0; step >= 0.125; step /= 2)
            {
                for (int side = -1; side <= 1; side += 2)
                {
                    double angle = bestAngle + side * step;
                    double r = FitParabolaFrame(src, n, angle, false, 1, out _);
                    if (r < bestRms)
                    {
                        bestRms = r;
                        bestAngle = angle;
                    }
                }
            }
            LastParabolaAngleDeg = bestAngle;

            FitParabolaFrame(src, n, bestAngle, true, arcSlack, out var fitted);
            return fitted;
        }

        /// <summary>诊断用：最近一次 TryFitParabola 搜索到的对称轴方向（度，相对画面竖直方向）。</summary>
        public static double LastParabolaAngleDeg;

        /// <summary>
        /// 在「对称轴相对画面竖直方向旋转 angleDeg 度」的坐标系里对一笔墨迹做二次函数拟合。
        /// 返回各原始点到拟合折线的 RMS 距离（与坐标系无关，供轴方向搜索比较）；结构性失败（点太少、拟合不出）返回 NaN。
        /// full = true 时执行全部验收，通过才有 result（曲线与三个控制点，均为画面坐标）。
        /// </summary>
        private static double FitParabolaFrame(List<Point> src, int n, double angleDeg, bool full, double arcSlack,
            out ArcFitResult result)
        {
            result = null;
            double cs = Math.Cos(angleDeg * Math.PI / 180), sn = Math.Sin(angleDeg * Math.PI / 180);

            // 先平移到包围盒中心再旋转，坐标数值小、法方程更稳；cos = 1 时直接用原点列，省一次拷贝
            List<Point> raw;
            double ox = 0, oy = 0;
            if (Math.Abs(cs - 1) < 1e-12)
            {
                raw = src;
            }
            else
            {
                double sx = 0, sy = 0;
                for (int i = 0; i < n; i++)
                {
                    sx += src[i].X;
                    sy += src[i].Y;
                }
                ox = sx / n;
                oy = sy / n;
                raw = new List<Point>(n);
                for (int i = 0; i < n; i++)
                {
                    double dx = src[i].X - ox, dy = src[i].Y - oy;
                    raw.Add(new Point(dx * cs - dy * sn, dx * sn + dy * cs));
                }
            }

            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            for (int i = 0; i < n; i++)
            {
                if (raw[i].X < minX) minX = raw[i].X;
                if (raw[i].X > maxX) maxX = raw[i].X;
                if (raw[i].Y < minY) minY = raw[i].Y;
                if (raw[i].Y > maxY) maxY = raw[i].Y;
            }
            if (!IsFinitePoint(new Point(minX, minY))) return double.NaN;

            double width = maxX - minX, height = maxY - minY;
            double size = Math.Max(width, height);
            if (size < ParabolaMinSize || width < 0.2 * ParabolaMinSize) return double.NaN;
            double diagonal = Math.Sqrt(width * width + height * height);
            // 首尾缺口（闭合判据用，检查放在拟合之后：笔迹长度本身被逐点噪声严重虚增，要用拟合曲线的长度）
            double gap = (raw[n - 1] - raw[0]).Length;

            // 最远点（近似顶点）的位置，供 V 形防护使用。
            Point chordA = raw[0], chordB = raw[n - 1];
            double chordLen = (chordB - chordA).Length;
            if (chordLen < 1e-3) return double.NaN;
            double sagitta = 0;
            int apexIdx = 0;
            for (int i = 1; i < n - 1; i++)
            {
                double d = DistanceToSegment(raw[i], chordA, chordB);
                if (d > sagitta)
                {
                    sagitta = d;
                    apexIdx = i;
                }
            }

            // 按 x 分箱取均值
            double binW = Math.Max(2.0, width / 150.0);
            int binCount = (int)(width / binW) + 1;
            var binSumX = new double[binCount];
            var binSumY = new double[binCount];
            var binCnt = new int[binCount];
            for (int i = 0; i < n; i++)
            {
                int k = (int)((raw[i].X - minX) / binW);
                if (k >= binCount) k = binCount - 1;
                binSumX[k] += raw[i].X;
                binSumY[k] += raw[i].Y;
                binCnt[k]++;
            }
            var bx = new List<double>(binCount);
            var by = new List<double>(binCount);
            for (int k = 0; k < binCount; k++)
            {
                if (binCnt[k] == 0) continue;
                bx.Add(binSumX[k] / binCnt[k]);
                by.Add(binSumY[k] / binCnt[k]);
            }
            if (bx.Count < 8) return double.NaN;
            int m = bx.Count;

            // 归一化坐标 u = (x - x0) / h，避免法方程病态
            double x0 = (minX + maxX) / 2;
            double h = Math.Max(width / 2, 1e-3);
            var bu = new List<double>(m);
            for (int i = 0; i < m; i++) bu.Add((bx[i] - x0) / h);

            // 鲁棒权重：Cauchy 型，起收笔的小钩/毛刺会被压下去
            var w = new double[m];
            var ones = new double[m];
            for (int i = 0; i < m; i++) { w[i] = 1.0; ones[i] = 1.0; }
            double[] quad = null;
            for (int iter = 0; iter < 4; iter++)
            {
                if (!FitPolynomial(bu, by, w, 2, out quad)) return double.NaN;
                var absRes = new List<double>(m);
                var res = new double[m];
                for (int i = 0; i < m; i++)
                {
                    res[i] = by[i] - PolyValue(quad, bu[i]);
                    absRes.Add(Math.Abs(res[i]));
                }
                absRes.Sort();
                double scale = Math.Max(1.0, 1.4826 * absRes[absRes.Count / 2]);
                double k = 2.5 * scale;
                for (int i = 0; i < m; i++) w[i] = 1.0 / (1.0 + (res[i] * res[i]) / (k * k));
            }
            double a = quad[2], b = quad[1], c = quad[0];
            if (!IsFinitePoint(new Point(a, b)) || !IsFinitePoint(new Point(c, 0))) return double.NaN;

            // 以下都是验收（只在 full 模式执行；轴方向搜索只要一个可比较的残差）
            // 验收的是「这是一条简单、光滑的弧」，不要求严格是抛物线——圆弧、指数曲线、正弦单峰都认，
            // 最后输出的曲线统一用过三点的二次曲线去逼近。所以这里没有针对「不是抛物线」的检查，
            // 只拦闭合图形、直线、V 形和残差过大的乱线。

            // 二次项在 x 跨度上的幅度（归一化 u ∈ [−1, 1]，u² 在两端为 1，所以幅度就是 |a|）：
            // 太小说明是直线或浅弧（直线已由自动拉直处理）
            double quadRange = Math.Abs(a);
            if (full && quadRange < _parabolaMinSagittaRatio * width) return double.NaN;

            // 一次项远大于二次项：这是近竖直的直线——x 跨度小，二次项只是噪声放大出来的。
            // 合法抛物线（含顶点偏到 15% 处的）一次项最多是二次项的约 1.4 倍
            if (full && Math.Abs(b) > ParabolaMaxLinearRatio * quadRange) return double.NaN;

            // 闭合图形不是函数图像。细高抛物线首尾距离相对曲线长度也很小（高=2 宽时约 0.19），
            // 所以还要求缺口相对包围盒也小，两个条件同时成立才算闭合
            double fitLen = 0;
            Point prevFit = new Point(minX, c);
            for (int i = 1; i <= 40; i++)
            {
                double x = minX + width * i / 40;
                Point q = new Point(x, PolyValue(quad, (x - x0) / h));
                fitLen += (q - prevFit).Length;
                prevFit = q;
            }
            if (full && gap < ParabolaMaxClosureRatio * fitLen && gap < ParabolaMinGapDiagonalRatio * diagonal) return double.NaN;

            // V 形防护：以最远点为界把笔迹分成两条臂，各自到直线的最大偏离都很小说明是两条直边拼的尖角。
            // 抛物线整条臂对直线的偏离有 px 量级以上（最小的扁平抛物线最大偏离约 4.6px、RMS 约 2px），V 形约为 0。
            // 偏离随噪声放大，所以最大值之外还要看 RMS；噪声大（每点 3px 以上）时 V 形会被放过，交给残差验收兜底。
            // 沿笔迹顺序分段取质心来算，与坐标系无关：按 x 取点的话，坐标系一斜两条臂的 x 范围就会重叠、混进对方的点。
            {
                double leftMax, leftRms, rightMax, rightRms;
                var leftArm = ChunkCentroids(raw, 0, apexIdx);
                var rightArm = ChunkCentroids(raw, apexIdx, n - 1);
                if (full &&
                    TryLineStats(leftArm, out leftMax, out leftRms) &&
                    TryLineStats(rightArm, out rightMax, out rightRms) &&
                    leftMax < ParabolaVShapeAbs && rightMax < ParabolaVShapeAbs &&
                    leftRms < ParabolaVShapeRmsAbs && rightRms < ParabolaVShapeRmsAbs)
                {
                    return double.NaN;
                }
            }

            // 尖角防护（√ / 对勾 / V 形）：
            // 上面的 V 形防护要求「两条臂都足够长、各自能测出直线」；像 √ 这种
            // 左臂很短、右臂很长（或某一条臂弯曲）的写法，短臂点数不足会让它漏过去，
            // 结果被二次曲线勉强拟合而误识别成弧。
            //
            // 更本质的判据是「转向集中度」：一条真弧（圆弧/抛物线/指数/正弦单峰）
            // 的转向平滑分布在整个笔迹上，最大单段转角只占总转角的很小比例；
            // 而 √/V 的转向几乎全部集中在尖角那一点，最大单段转角≈总转角。
            // 用质心站计算（与 HasInflection 一致），逐点噪声被平均掉。
            // 实测真弧的集中度 ≤ 0.15，√/V ≈ 1.00，取 0.5 门限有充足余量。
            if (full && HasSharpCorner(src, n))
            {
                return double.NaN;
            }

            // 对全部原始点验收：垂直残差折算成曲线法向。折算用的斜率封顶在 ParabolaSlopeCap——
            // 不封顶的话近竖直的笔迹无论怎么散都能过关（法向误差恒等于 x 方向散布）
            double slopeNorm = Math.Sqrt(1 + ParabolaSlopeCap * ParabolaSlopeCap);
            var absErr = new List<double>(n);
            double sse = 0;
            for (int i = 0; i < n; i++)
            {
                double u = (raw[i].X - x0) / h;
                double slope = (2 * a * u + b) / h;
                if (slope > ParabolaSlopeCap) slope = ParabolaSlopeCap;
                else if (slope < -ParabolaSlopeCap) slope = -ParabolaSlopeCap;
                double e = (raw[i].Y - PolyValue(quad, u)) / (Math.Abs(slope) >= ParabolaSlopeCap ? slopeNorm : Math.Sqrt(1 + slope * slope));
                absErr.Add(Math.Abs(e));
                sse += e * e;
            }
            absErr.Sort();
            double rms = Math.Sqrt(sse / n);
            double maxTrim = absErr[Math.Min(n - 1, (int)Math.Floor(0.98 * (n - 1)))];
            if (full && rms > Math.Max(ParabolaRmsAbs, ParabolaRmsRatio * arcSlack * size)) return double.NaN;
            if (full && maxTrim > Math.Max(ParabolaMaxAbs, ParabolaMaxRatio * arcSlack * size)) return double.NaN;

            // 输出：在该坐标系的 x 范围上采样（最小二乘曲线，用于搜索比较；最终输出见下面过三点的曲线）
            var curve = new List<Point>(81);
            const int Samples = 80;
            for (int i = 0; i <= Samples; i++)
            {
                double x = minX + width * i / Samples;
                curve.Add(new Point(x, PolyValue(quad, (x - x0) / h)));
            }

            // 搜索用的残差：原始点到拟合折线的距离，与坐标系无关。
            //（不能复用上面按斜率折算的残差：它在陡的坐标系里会被斜率封顶压小，搜索会偏向那些方向）
            double sumD = 0;
            int stride = Math.Max(1, n / 150);
            int used = 0;
            for (int i = 0; i < n; i += stride, used++)
            {
                double px = raw[i].X, py = raw[i].Y;
                double best = double.MaxValue;
                for (int k = 0; k < Samples; k += 2)
                {
                    Point s0 = curve[k], s1 = curve[k + 2 > Samples ? Samples : k + 2];
                    double abx = s1.X - s0.X, aby = s1.Y - s0.Y;
                    double len2 = abx * abx + aby * aby;
                    double tt = len2 > 1e-12 ? ((px - s0.X) * abx + (py - s0.Y) * aby) / len2 : 0;
                    if (tt < 0) tt = 0;
                    else if (tt > 1) tt = 1;
                    double ex = px - (s0.X + tt * abx), ey = py - (s0.Y + tt * aby);
                    double d = ex * ex + ey * ey;
                    if (d < best) best = d;
                }
                sumD += best;
            }
            double polylineRms = Math.Sqrt(sumD / Math.Max(1, used));
            if (!full) return polylineRms;

            // 最终曲线：过 起点／离首尾弦最远的点／终点 的二次曲线（都在本坐标系里取，再转回画面坐标）。
            // 三个控制点是用户画的，拖动调整时就用它们重建——BuildArcCurve 用的是同一套算法。
            Point ToScreen(Point q) => new Point(q.X * cs + q.Y * sn + ox, -q.X * sn + q.Y * cs + oy);
            // 顶点取最远点前后各两个点的平均：单个原始点的位置噪声会经曲率放大成整条曲线的偏差
            double apexX = 0, apexY = 0;
            int apexFrom = Math.Max(0, apexIdx - 2), apexTo = Math.Min(n - 1, apexIdx + 2);
            for (int i = apexFrom; i <= apexTo; i++)
            {
                apexX += raw[i].X / (apexTo - apexFrom + 1);
                apexY += raw[i].Y / (apexTo - apexFrom + 1);
            }
            Point apexScreen = ToScreen(new Point(apexX, apexY));
            var fitted = new ArcFitResult
            {
                AngleDeg = angleDeg,
                Start = src[0],
                Apex = apexScreen,
                End = src[n - 1]
            };
            RefineArcAngle(fitted);
            fitted.Points = BuildArcCurve(fitted);
            if (fitted.Points != null)
            {
                result = fitted;
                return polylineRms;
            }

            // 过三点建不出来（三点在该坐标系里退化）时退回最小二乘曲线
            var plain = new List<Point>(curve.Count);
            foreach (Point q in curve) plain.Add(ToScreen(q));
            result = new ArcFitResult { AngleDeg = angleDeg, Start = src[0], Apex = apexScreen, End = src[n - 1], Points = plain };
            return polylineRms;
        }

        /// <summary>加权多项式最小二乘：y ≈ Σ coef[i]·u^i，法方程高斯消元（部分主元）。</summary>
        private static bool FitPolynomial(List<double> u, List<double> y, double[] w, int degree, out double[] coef)
        {
            coef = null;
            int m = u.Count;
            int dim = degree + 1;
            if (m < dim + 2) return false;

            var A = new double[dim, dim + 1];
            for (int i = 0; i < m; i++)
            {
                if (!(w[i] > 0)) continue;
                // A[r, c] += w·u^(r+c)
                double pr = 1;
                for (int r = 0; r <= degree; r++)
                {
                    double pc = pr;
                    for (int c = 0; c <= degree; c++)
                    {
                        A[r, c] += w[i] * pc;
                        pc *= u[i];
                    }
                    A[r, dim] += w[i] * y[i] * pr;
                    pr *= u[i];
                }
            }

            for (int col = 0; col < dim; col++)
            {
                int piv = col;
                for (int r = col + 1; r < dim; r++)
                    if (Math.Abs(A[r, col]) > Math.Abs(A[piv, col])) piv = r;
                if (!(Math.Abs(A[piv, col]) > 1e-12)) return false;
                if (piv != col)
                    for (int j = col; j <= dim; j++)
                    {
                        double t = A[col, j];
                        A[col, j] = A[piv, j];
                        A[piv, j] = t;
                    }
                double d = A[col, col];
                for (int j = col; j <= dim; j++) A[col, j] /= d;
                for (int r = 0; r < dim; r++)
                {
                    if (r == col) continue;
                    double f = A[r, col];
                    if (Math.Abs(f) < 1e-15) continue;
                    for (int j = col; j <= dim; j++) A[r, j] -= f * A[col, j];
                }
            }
            coef = new double[dim];
            for (int i = 0; i < dim; i++) coef[i] = A[i, dim];
            return true;
        }

        private static double PolyValue(double[] coef, double u)
        {
            double v = 0;
            for (int i = coef.Length - 1; i >= 0; i--) v = v * u + coef[i];
            return v;
        }

        /// <summary>
        /// 把 raw[from..to] 沿笔迹顺序等分成若干小段，各段取质心（至多 12 段、每段至少 4 个点），用于压掉逐点噪声。
        /// 段数不足 5 时返回空表。
        /// </summary>
        private static List<Point> ChunkCentroids(List<Point> raw, int from, int to)
        {
            int count = to - from + 1;
            int chunks = Math.Min(12, count / 4);
            var result = new List<Point>(Math.Max(0, chunks));
            for (int c = 0; c < chunks; c++)
            {
                int lo = from + count * c / chunks, hi = from + count * (c + 1) / chunks;
                double sx = 0, sy = 0;
                for (int i = lo; i < hi; i++)
                {
                    sx += raw[i].X;
                    sy += raw[i].Y;
                }
                result.Add(new Point(sx / Math.Max(1, hi - lo), sy / Math.Max(1, hi - lo)));
            }
            return result;
        }

        /// <summary>对各点到其主成分直线的偏离给出最大值与 RMS；点太少返回 false。</summary>
        private static bool TryLineStats(List<Point> pts, out double maxResidual, out double rmsResidual)
        {
            maxResidual = 0;
            rmsResidual = 0;
            if (pts.Count < 5) return false;
            Point centroid;
            Vector dir;
            maxResidual = MaxLineResidual(pts, 0, pts.Count - 1, out centroid, out dir);
            double sum = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                double r = ResidualToLine(pts[i], centroid, dir);
                sum += r * r;
            }
            rmsResidual = Math.Sqrt(sum / pts.Count);
            return true;
        }

        /// <summary>对 pts[from..to] 做主成分直线拟合，返回各点到该直线的最大偏离。</summary>
        private static double MaxLineResidual(List<Point> raw, int from, int to, out Point centroid, out Vector dir)
        {
            centroid = default;
            dir = default;
            double sx = 0, sy = 0;
            int cnt = to - from + 1;
            for (int i = from; i <= to; i++)
            {
                sx += raw[i].X;
                sy += raw[i].Y;
            }
            centroid = new Point(sx / cnt, sy / cnt);
            double sxx = 0, sxy = 0, syy = 0;
            for (int i = from; i <= to; i++)
            {
                double dx = raw[i].X - centroid.X, dy = raw[i].Y - centroid.Y;
                sxx += dx * dx;
                sxy += dx * dy;
                syy += dy * dy;
            }
            double ang = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
            dir = new Vector(Math.Cos(ang), Math.Sin(ang));
            double max = 0;
            for (int i = from; i <= to; i++)
                max = Math.Max(max, ResidualToLine(raw[i], centroid, dir));
            return max;
        }

        #endregion

    }

    public enum RecognizeLanguage
    {
        SimplifiedChinese = 0x0804,
        TraditionalChinese = 0x7c03,
        English = 0x0809
    }

    /// <summary>弧形识别的结果：曲线采样点与三个控制点（均为画面坐标），以及二次曲线所在坐标系的方向。</summary>
    public class ArcFitResult
    {
        /// <summary>坐标系方向：对称轴相对画面竖直方向旋转的角度（度）。</summary>
        public double AngleDeg;

        /// <summary>曲线起点（用户落笔点）。</summary>
        public Point Start;

        /// <summary>曲线中间最高/最低的点（笔迹上离首尾弦最远的点）。</summary>
        public Point Apex;

        /// <summary>曲线终点（用户抬笔点）。</summary>
        public Point End;

        /// <summary>曲线采样点，依次连接即曲线。用 InkRecognizeHelper.BuildArcCurve(this) 可由三个控制点重建。</summary>
        public List<Point> Points;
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
