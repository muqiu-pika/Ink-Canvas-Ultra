using Ink_Canvas.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml.Linq;
using System.Windows.Threading;
using Point = System.Windows.Point;

namespace Ink_Canvas
{
    public partial class MainWindow : Window
    {
        #region Multi-Touch

        bool isInMultiTouchMode = false;
        private void BorderMultiTouchMode_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (isInMultiTouchMode)
            {
                inkCanvas.StylusDown -= MainWindow_StylusDown;
                inkCanvas.StylusMove -= MainWindow_StylusMove;
                inkCanvas.StylusUp -= MainWindow_StylusUp;
                inkCanvas.TouchDown -= MainWindow_TouchDown;
                inkCanvas.TouchDown += Main_Grid_TouchDown;
                inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                isInMultiTouchMode = false;
            }
            else
            {
                inkCanvas.StylusDown += MainWindow_StylusDown;
                inkCanvas.StylusMove += MainWindow_StylusMove;
                inkCanvas.StylusUp += MainWindow_StylusUp;
                inkCanvas.TouchDown += MainWindow_TouchDown;
                inkCanvas.TouchDown -= Main_Grid_TouchDown;
                inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                isInMultiTouchMode = true;
                LogHelper.WriteLogToFile("多指书写模式已激活（预览路径挂载）", LogHelper.LogType.Trace);
            }
        }

        private void MainWindow_TouchDown(object sender, TouchEventArgs e)
        {
            try
            {
                // 插件自绘图形（多边形/立体图形等）期间：输入归插件所有，
                // 宿主不得切橡皮/切墨迹/改写 EditingMode（否则吞掉的闭合点击会在宿主侧变成幽灵墨迹或模式跳变）
                if (PluginInkPreviewSuppressed) return;
                UpdateInputActivityTimestamp();
                if (inkCanvas.EditingMode == InkCanvasEditingMode.EraseByPoint
                    || inkCanvas.EditingMode == InkCanvasEditingMode.EraseByStroke
                    || inkCanvas.EditingMode == InkCanvasEditingMode.Select) return;

                if (!isHidingSubPanelsWhenInking)
                {
                    isHidingSubPanelsWhenInking = true;
                    HideSubPanels();
                }

                // 统一走 GetTouchBoundWidth：四边红外(IsQuadIR)需用宽高几何平均估计接触宽度，
                // 直接取 Bounds.Width 会让该模式下的宽触点识别失准（与另一条主分支行为不一致）
                double boundWidth = GetTouchBoundWidth(e);
                if ((Settings.Advanced.TouchMultiplier != 0 || !Settings.Advanced.IsSpecialScreen)
                    && (boundWidth > BoundsWidth))
                {
                    if (drawingShapeMode == 0 && forceEraser) return;
                    // 手掌误触保护：正在用笔书写（或刚写完）时的宽触点视为手掌/手指误触，不切橡皮擦
                    if (ShouldIgnoreTouchAsPalm()) return;
                    // 记录擦除前的工具（手指擦除是一次性手势，抬起后恢复），避免画布此后一直是橡皮擦
                    RecordFingerEraserMode();
                    double EraserThresholdValue = Settings.Startup.IsEnableNibMode ? Settings.Advanced.NibModeBoundsWidthThresholdValue : Settings.Advanced.FingerModeBoundsWidthThresholdValue;
                    if (boundWidth > BoundsWidth * EraserThresholdValue)
                    {
                        boundWidth *= (Settings.Startup.IsEnableNibMode ? Settings.Advanced.NibModeBoundsWidthEraserSize : Settings.Advanced.FingerModeBoundsWidthEraserSize);
                        if (Settings.Advanced.IsSpecialScreen) boundWidth *= Settings.Advanced.TouchMultiplier;
                        inkCanvas.EraserShape = new EllipseStylusShape(boundWidth, boundWidth);
                        TouchDownPointsList[e.TouchDevice.Id] = InkCanvasEditingMode.EraseByPoint;
                        inkCanvas.EditingMode = InkCanvasEditingMode.EraseByPoint;
                    }
                    else
                    {
                        inkCanvas.EraserShape = new EllipseStylusShape(5, 5);
                        inkCanvas.EditingMode = InkCanvasEditingMode.EraseByStroke;
                    }
                }
                else
                {
                    inkCanvas.EraserShape = forcePointEraser ? new EllipseStylusShape(50, 50) : new EllipseStylusShape(5, 5);
                    TouchDownPointsList[e.TouchDevice.Id] = InkCanvasEditingMode.None;
                    inkCanvas.EditingMode = InkCanvasEditingMode.None;
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("MainWindow_TouchDown error | " + ex, LogHelper.LogType.Error);
            }
        }

        private void MainWindow_StylusDown(object sender, StylusDownEventArgs e)
        {
            int stylusDeviceId = e.StylusDevice.Id;
            try
            {
                UpdateInputActivityTimestamp();
                MarkPenContact();

                bool isPreviewInput = ShouldHandleStylusInputAsPreview(e);
                // 无论走哪个分支都必须登记本设备的预览状态：
                // 否则上一笔（或被打断的一笔）残留在字典里的"墨迹预览"状态，
                // 会让下一次落在橡皮擦/选择/图形等非笔工具上的触摸继续走预览层，
                // 在抬笔时被提交成画笔墨迹（快速操作切换工具时尤其容易复现）。
                bool isInkPreview = !isLaserPointerEnabled
                    && !forceEraser
                    && !PluginInkPreviewSuppressed
                    && drawingShapeMode == 0
                    && inkCanvas.EditingMode != InkCanvasEditingMode.EraseByPoint
                    && inkCanvas.EditingMode != InkCanvasEditingMode.EraseByStroke
                    && inkCanvas.EditingMode != InkCanvasEditingMode.Select;

                if (!isInkPreview)
                {
                    // 非墨迹工具：登记为"非预览"，触摸不再进入墨迹预览层
                    TouchDownPointsList[stylusDeviceId] = inkCanvas.EditingMode;
                    StylusPreviewModeByDeviceId[stylusDeviceId] = false;
                    return;
                }

                // 真手写笔（非触摸）走 InkCanvas 原生落笔，落笔前必须先确认画布处于可落笔状态：
                // 触摸/双指手势流程会把 EditingMode 临时置为 None，若因此残留，
                // 笔会完全写不上（表现为"写了一笔没反应"）。登记的 id 要在恢复模式之后再加，
                // 否则会被自己的"触摸进行中"判断挡回来。
                if (!isPreviewInput)
                {
                    EnsurePenInkModeAvailable();
                }

                TouchDownPointsList[stylusDeviceId] = InkCanvasEditingMode.None;
                StylusPreviewModeByDeviceId[stylusDeviceId] = isPreviewInput;

                // 预览层必须从"落笔点"就开始收集：
                // StylusMove 里才首次创建预览的话，落笔点到第一个移动点之间的那一小段会缺失，
                // 交接成真笔迹时线头会往后缩一截（看起来就是写完瞬间"跳一下"）。
                if (isPreviewInput)
                {
                    var strokeVisual = GetStrokeVisual(stylusDeviceId);
                    var downPoints = e.GetStylusPoints(inkCanvas);
                    if (downPoints != null && downPoints.Count > 0)
                    {
                        bool added = false;
                        foreach (var p in downPoints)
                        {
                            if (strokeVisual.Add(new StylusPoint(p.X, p.Y, p.PressureFactor))) added = true;
                        }
                        if (added) strokeVisual.RedrawThrottled();
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("MainWindow_StylusDown error | " + ex, LogHelper.LogType.Error);
            }
        }

        /// <summary>
        /// 手写笔落笔前的兜底：如果画布因为触摸/手势流程残留为 None（笔会完全写不上），
        /// 在没有进行中的触摸时恢复成 Ink。
        /// 激光笔、用户主动选的橡皮擦、选择模式、图形绘制等有明确意图的状态一律不动。
        /// </summary>
        private void EnsurePenInkModeAvailable()
        {
            try
            {
                if (inkCanvas == null) return;
                if (isLaserPointerEnabled) return;       // 激光态必须保持 None（否则激光轨迹外会同时落笔迹）
                if (forceEraser) return;                 // 用户主动选了橡皮擦工具
                if (drawingShapeMode != 0) return;       // 图形绘制由专用逻辑接管
                if (PluginInkPreviewSuppressed) return;  // 插件自绘图形期间：保持 None，不恢复成 Ink
                if (inkCanvas.EditingMode != InkCanvasEditingMode.None) return;
                if (dec != null && dec.Count > 0) return;                       // 触摸/手势进行中
                if (TouchDownPointsList != null && TouchDownPointsList.Count > 0) return;

                inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
            }
            catch { }
        }

        /// <summary>
        /// 触摸抬起事件处理 - 将预览笔迹添加到画布
        /// </summary>
        private void MainWindow_StylusUp(object sender, StylusEventArgs e)
        {
            int stylusDeviceId = e.StylusDevice.Id;
            try
            {
                MarkPenContact();
                // 插件自绘图形期间：不提交任何墨迹（预览层与兜底路径都不得写入画布）
                if (PluginInkPreviewSuppressed)
                {
                    return;
                }
                if (!ShouldHandleStylusPreview(stylusDeviceId))
                {
                    return;
                }

                // 激光笔已开启（例如接触过程中才打开激光笔）：丢弃本笔预览，不写入画布，
                // 否则激光轨迹消失后画布上会残留这条笔迹
                if (isLaserPointerEnabled)
                {
                    return;
                }

                // 本笔开始后工具被切换（手势中被切到橡皮擦/选择等，TouchDown 会改写登记）：
                // 预览片段不能作为画笔墨迹提交，否则手掌擦除/快速切换工具时
                // 会在画布上留下一段多余的笔迹
                if (GetTouchDownPointsList(stylusDeviceId) != InkCanvasEditingMode.None)
                {
                    return;
                }

                try
                {
                    StrokeCollection strokeCollection = null;
                    VisualCanvas visualCanvas = null;
                    if (StrokeVisualList.TryGetValue(stylusDeviceId, out var visual))
                    {
                        // 抬笔事件同样带着"最后一批触笔点"。必须先补进预览层再交接：
                        // 否则真笔迹比画出来的短一截，线尾会在交接瞬间缩回去（看起来像"消失一下又出现"）。
                        var upPoints = e.GetStylusPoints(inkCanvas);
                        if (upPoints != null && upPoints.Count > 0)
                        {
                            bool added = false;
                            foreach (var p in upPoints)
                            {
                                if (visual.Add(new StylusPoint(p.X, p.Y, p.PressureFactor))) added = true;
                            }
                            if (added) visual.Redraw();   // 马上要交接，直接同步重绘，确保预览是"完整一笔"
                        }

                        strokeCollection = visual.StrokeCollection;
                        visualCanvas = GetVisualCanvas(stylusDeviceId);
                    }

                    // 预览层里有这一笔：先把预览笔画加入 inkCanvas 真笔迹，再移除预览层：
                    // 两个操作在同一帧内连续完成（WPF 在事件栈返回后才统一渲染），
                    // 避免原先"先移除预览再 await 5ms 再加真笔迹"造成的停笔瞬间墨迹消失再出现的闪烁。
                    if (strokeCollection != null && strokeCollection.Count > 0)
                    {
                        // 顿笔拉直延迟提交：已触发的会话在收笔时直接提交直线并丢弃原始预览笔迹
                        //（参考 Artistry 的 TryCommitDeferredInkStraightenByPointer 集成方式）
                        var deferredStraightenStrokes = new HashSet<Stroke>();
                        foreach (var s in strokeCollection)
                        {
                            bool committedByStraighten = false;
                            try { committedByStraighten = TryCommitDeferredInkStraightenByPointer(stylusDeviceId, s); }
                            catch (Exception straightenEx)
                            {
                                // 顿笔拉直是可选修饰特性：失败只丢弃拉直效果，不影响笔迹本身
                                LogHelper.WriteLogToFile("顿笔拉直提交失败 | " + straightenEx.Message, LogHelper.LogType.Trace);
                            }
                            if (committedByStraighten)
                            {
                                deferredStraightenStrokes.Add(s);
                                continue;
                            }
                            inkCanvas.Strokes.Add(s);
                        }

                        if (visualCanvas != null)
                        {
                            inkCanvas.Children.Remove(visualCanvas);
                        }
                        // 跨线程渲染：交接瞬间清空渲染线程侧的活动段预览，避免与真笔迹短暂叠加
                        try { visual?.FinishPreview(); } catch { }

                        foreach (var s in strokeCollection)
                        {
                            if (deferredStraightenStrokes.Contains(s)) continue; // 直线已由拉直会话提交
                            try
                            {
                                inkCanvas_StrokeCollected(inkCanvas, new InkCanvasStrokeCollectedEventArgs(s));
                            }
                            catch (Exception ex)
                            {
                                // 墨迹核心路径：压感/形状识别失败要留痕
                                LogHelper.WriteLogToFile("笔迹收笔处理失败 | " + ex.Message, LogHelper.LogType.Warning);
                            }
                        }
                    }
                    else
                    {
                        CommitStylusPointsFallback(e);
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile(ex.ToString(), LogHelper.LogType.Error);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile(ex.ToString(), LogHelper.LogType.Error);
            }
            finally
            {
                CleanupTrackedStylus(stylusDeviceId);
            }
        }

        /// <summary>
        /// 兜底提交：预览层里没有这一笔时，用手抬事件自带的触笔点直接生成一条笔迹，避免整笔丢失。
        /// </summary>
        private void CommitStylusPointsFallback(StylusEventArgs e)
        {
            try
            {
                var points = e?.GetStylusPoints(inkCanvas);
                if (points == null || points.Count == 0) return;

                var stroke = new Stroke(points, inkCanvas.DefaultDrawingAttributes.Clone());
                inkCanvas.Strokes.Add(stroke);
                try
                {
                    inkCanvas_StrokeCollected(inkCanvas, new InkCanvasStrokeCollectedEventArgs(stroke));
                }
                catch (Exception ex)
                {
                    // 墨迹核心路径：压感/形状识别失败要留痕
                    LogHelper.WriteLogToFile("fallback 笔迹收笔处理失败 | " + ex.Message, LogHelper.LogType.Warning);
                }

                LogHelper.WriteLogToFile("Stylus stroke committed by fallback (no preview visual)", LogHelper.LogType.Info);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("CommitStylusPointsFallback error | " + ex, LogHelper.LogType.Error);
            }
        }

        #region 落笔后墨迹"消失/跳动"审计（诊断）

        /// <summary>最近落到画布上的笔迹 → 落地时间，用于发现"刚写完就被移走"的情况。</summary>
        private readonly Dictionary<Stroke, DateTime> _recentDrawnStrokes = new Dictionary<Stroke, DateTime>();
        private bool _strokeLossAuditHooked;

        private void HookStrokeLossAudit()
        {
            if (_strokeLossAuditHooked) return;
            _strokeLossAuditHooked = true;
            try
            {
                inkCanvas.Strokes.StrokesChanged += (s, e) =>
                {
                    try
                    {
                        int beforeCount = inkCanvas.Strokes.Count - e.Added.Count + e.Removed.Count;

                        foreach (Stroke added in e.Added)
                        {
                            _recentDrawnStrokes[added] = DateTime.Now;
                        }

                        foreach (Stroke removed in e.Removed)
                        {
                            DateTime drawnAt;
                            if (!_recentDrawnStrokes.TryGetValue(removed, out drawnAt)) continue;

                            double ageMs = (DateTime.Now - drawnAt).TotalMilliseconds;
                            if (ageMs > 1500) continue;   // 早就画上的笔迹被移除属正常（清空/撤销/擦除/翻页）

                            // 只移走一条、且总数真的变少 → 像是"这一笔凭空消失"；等量替换或批量操作按 Event 记
                            bool looksLikeSingleLoss = e.Removed.Count == 1 && inkCanvas.Strokes.Count < beforeCount;
                            LogHelper.WriteLogToFile(
                                $"Stroke loss audit | 一条刚画上 {ageMs:F0}ms 的笔迹被移出画布"
                                + $"（同批新增 {e.Added.Count} / 移除 {e.Removed.Count}，总数 {beforeCount} → {inkCanvas.Strokes.Count}"
                                + $"，opacity={inkCanvas.Opacity:F2}，visible={inkCanvas.Visibility}，mode={inkCanvas.EditingMode}）",
                                looksLikeSingleLoss ? LogHelper.LogType.Warning : LogHelper.LogType.Event);
                        }

                        // 清理过期记录，避免字典无限增长
                        if (_recentDrawnStrokes.Count > 256)
                        {
                            var expired = new List<Stroke>();
                            foreach (var kv in _recentDrawnStrokes)
                            {
                                if ((DateTime.Now - kv.Value).TotalMilliseconds > 5000) expired.Add(kv.Key);
                            }
                            foreach (var stroke in expired) _recentDrawnStrokes.Remove(stroke);
                        }
                    }
                    catch
                    {
                        // ignore：笔迹去重字典的清理是尽力而为的内部簿记，失败无副作用
                    }
                };
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("HookStrokeLossAudit failed | " + ex.Message, LogHelper.LogType.Warning);
            }
        }

        #endregion

        private void MainWindow_StylusMove(object sender, StylusEventArgs e)
        {
            try
            {
                // 插件自绘图形期间：输入归插件所有，预览层不再追加任何点。
                // 若 StylusDown 早于插件进入绘制状态（先落笔、后点工具等时序），
                // 这里会把残留的预览笔迹一并丢弃，避免拖动时"批注出一段墨迹"。
                if (PluginInkPreviewSuppressed)
                {
                    try { CleanupTrackedStylus(e?.StylusDevice?.Id ?? -1); } catch { }
                    return;
                }
                int stylusDeviceId = e.StylusDevice.Id;
                if (!ShouldHandleStylusPreview(stylusDeviceId)) return;
                if (GetTouchDownPointsList(stylusDeviceId) != InkCanvasEditingMode.None) return;
                var strokeVisual = GetStrokeVisual(stylusDeviceId);
                var stylusPointCollection = e.GetStylusPoints(inkCanvas);
                if (stylusPointCollection == null) return;
                bool hasNewPoint = false;
                foreach (var stylusPoint in stylusPointCollection)
                {
                    // Add 内部会对过近的冗余点做过滤（返回 false），
                    // 全部被过滤时不为本帧安排重绘，避免空帧全量重绘的 CPU/GC 开销。
                    if (strokeVisual.Add(new StylusPoint(stylusPoint.X, stylusPoint.Y, stylusPoint.PressureFactor)))
                        hasNewPoint = true;
                }
                if (hasNewPoint) strokeVisual.RedrawThrottled();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("MainWindow_StylusMove error | " + ex, LogHelper.LogType.Error);
                try { CleanupTrackedStylus(e?.StylusDevice?.Id ?? -1); } catch { }
            }
        }

        private StrokeVisual GetStrokeVisual(int id)
        {
            if (StrokeVisualList.TryGetValue(id, out var visual))
            {
                return visual;
            }

            var strokeVisual = new StrokeVisual(inkCanvas.DefaultDrawingAttributes.Clone());
            StrokeVisualList[id] = strokeVisual;
            var visualCanvas = new VisualCanvas(strokeVisual);
            strokeVisual.HostCanvas = visualCanvas; // 增量渲染：封存的分段笔迹追加到预览容器
            VisualCanvasList[id] = visualCanvas;
            inkCanvas.Children.Add(visualCanvas);

            return strokeVisual;
        }

        private VisualCanvas GetVisualCanvas(int id)
        {
            if (VisualCanvasList.TryGetValue(id, out var visualCanvas))
            {
                return visualCanvas;
            }
            return null;
        }

        private InkCanvasEditingMode GetTouchDownPointsList(int id)
        {
            if (TouchDownPointsList.TryGetValue(id, out var inkCanvasEditingMode))
            {
                return inkCanvasEditingMode;
            }
            return inkCanvas.EditingMode;
        }

        private bool ShouldHandleStylusInputAsPreview(StylusEventArgs e)
        {
            try
            {
                return e?.StylusDevice?.TabletDevice?.Type != TabletDeviceType.Stylus;
            }
            catch
            {
                return false;
            }
        }

        private bool ShouldHandleStylusPreview(int id)
        {
            return StylusPreviewModeByDeviceId.TryGetValue(id, out bool shouldHandle) && shouldHandle;
        }

        private void CleanupTrackedStylus(int stylusDeviceId)
        {
            // 跨线程渲染：清理轨迹时同步清空渲染线程侧预览内容
            StrokeVisual trackedVisual;
            if (StrokeVisualList.TryGetValue(stylusDeviceId, out trackedVisual) && trackedVisual != null)
            {
                try { trackedVisual.FinishPreview(); } catch { }
            }
            try
            {
                if (VisualCanvasList.TryGetValue(stylusDeviceId, out var visualCanvas) && visualCanvas != null)
                {
                    inkCanvas.Children.Remove(visualCanvas);
                }
            }
            catch { }

            StrokeVisualList.Remove(stylusDeviceId);
            VisualCanvasList.Remove(stylusDeviceId);
            TouchDownPointsList.Remove(stylusDeviceId);
            StylusPreviewModeByDeviceId.Remove(stylusDeviceId);

            if (StrokeVisualList.Count == 0
                && VisualCanvasList.Count == 0
                && TouchDownPointsList.Count == 0
                && StylusPreviewModeByDeviceId.Count == 0)
            {
                StrokeVisualList.Clear();
                VisualCanvasList.Clear();
                TouchDownPointsList.Clear();
                StylusPreviewModeByDeviceId.Clear();
            }
        }

        private Dictionary<int, InkCanvasEditingMode> TouchDownPointsList { get; } = new Dictionary<int, InkCanvasEditingMode>();
        private Dictionary<int, StrokeVisual> StrokeVisualList { get; } = new Dictionary<int, StrokeVisual>();
        private Dictionary<int, VisualCanvas> VisualCanvasList { get; } = new Dictionary<int, VisualCanvas>();
        private Dictionary<int, bool> StylusPreviewModeByDeviceId { get; } = new Dictionary<int, bool>();

        /// <summary>
        /// 插件自绘图形（多边形/立体图形等）期间为 true：主程序不收集触摸/笔的墨迹预览层，
        /// 避免拖动取点时既显示插件图形又提交一条真墨迹。由 IPluginHost.SetInkPreviewSuppressed 设置。
        /// </summary>
        internal volatile bool PluginInkPreviewSuppressed;

        /// <summary>宿主画布是否处于"插件自绘图形"接管状态。</summary>
        internal bool IsPluginInkPreviewSuppressed => PluginInkPreviewSuppressed;

        /// <summary>
        /// 切换「插件接管输入」状态。进入接管（true）时做一次彻底清理，堵住
        /// 「先落笔、后点工具」的时序缝隙——那时触摸设备已被登记为"可提交墨迹"，
        /// 只靠后续事件的抑制标记拦不住已经排队/正在进行的提交，表现为拖动后残留一段墨迹。
        /// </summary>
        internal void SetPluginInkSuppression(bool suppressed)
        {
            PluginInkPreviewSuppressed = suppressed;

            if (!suppressed)
            {
                // 解除接管：摘掉最后防线钩子
                try
                {
                    if (_pluginSuppressGuardHooked)
                    {
                        inkCanvas.Strokes.StrokesChanged -= OnStrokesChangedWhileSuppressed;
                        _pluginSuppressGuardHooked = false;
                    }
                }
                catch { }
                return;
            }

            try
            {
                // ① 丢弃所有进行中的预览笔迹：连带移除预览容器，抬指时不会被交接成真笔迹
                foreach (int id in new List<int>(StrokeVisualList.Keys))
                {
                    try { CleanupTrackedStylus(id); } catch { }
                }
                StrokeVisualList.Clear();
                VisualCanvasList.Clear();
                TouchDownPointsList.Clear();
                StylusPreviewModeByDeviceId.Clear();

                // ② 多指手势状态复位：避免残留手势在收尾时把模式改回 Ink
                dec.Clear();
                twoFingerGestureType = TwoFingerGestureType.None;
                translateAccum = new Vector(0, 0);
                inkCanvas.Opacity = 1;

                // ③ 画布立即进入不可书写状态：即使有事件漏到原生墨迹收集也写不进去
                inkCanvas.EditingMode = InkCanvasEditingMode.None;

                // ④ 最后防线：抑制期间任何新增笔迹（原生 InkCanvas 收集、预览交接、
                //    拉直/识别回写等所有路径）都即时移除。
                //    这是"触摸拖动残留墨迹"最彻底的兜底——不管上游哪条路漏了，画布上都不会留下笔迹。
                if (!_pluginSuppressGuardHooked)
                {
                    inkCanvas.Strokes.StrokesChanged += OnStrokesChangedWhileSuppressed;
                    _pluginSuppressGuardHooked = true;
                }
            }
            catch { }
        }

        /// <summary>抑制期内的墨迹兜底：新增的笔迹立即移除。</summary>
        private bool _pluginSuppressGuardHooked;
        private bool _removingSuppressedStrokes;

        /// <summary>
        /// 插件提交图形（ReplaceStrokes）期间为 true：兜底钩子豁免，
        /// 否则会把插件刚写入的图形立刻当成"残留墨迹"移除（图形完成即消失）。
        /// </summary>
        internal volatile bool PluginCommitBypassGuard;

        private void OnStrokesChangedWhileSuppressed(object sender, StrokeCollectionChangedEventArgs e)
        {
            if (!PluginInkPreviewSuppressed) return;
            if (PluginCommitBypassGuard) return;
            if (_removingSuppressedStrokes) return;
            if (e == null || e.Added == null || e.Added.Count == 0) return;

            try
            {
                _removingSuppressedStrokes = true;
                foreach (Stroke s in new List<Stroke>(e.Added))
                {
                    try { if (inkCanvas.Strokes.Contains(s)) inkCanvas.Strokes.Remove(s); } catch { }
                }
            }
            catch { }
            finally { _removingSuppressedStrokes = false; }
        }

        #endregion

        int lastTouchDownTime = 0, lastTouchUpTime = 0;

        Point iniP = new Point(0, 0);
        private bool forcePointEraser = true;

        /// <summary>
        /// 宽触点手指擦除是一次性手势：记录切换成橡皮擦之前的工具模式与橡皮形状，手指抬起后原样恢复。
        /// 否则画布会一直停留在橡皮擦模式，随后用笔书写也会被执行成擦除（“一直处于橡皮擦状态”）。
        /// </summary>
        private InkCanvasEditingMode fingerEraserPreviousMode = InkCanvasEditingMode.Ink;
        private StylusShape fingerEraserPreviousShape = null;
        private bool isFingerEraserModeActive = false;

        #region 手掌误触保护（用笔书写时的手指/手掌触点不切橡皮擦）

        /// <summary>最近一次真实手写笔输入的时刻（Environment.TickCount）</summary>
        private int _lastPenInputTickCount;

        /// <summary>
        /// 挂载手写笔活动监听。必须在窗口 Preview 阶段，才能拿到最早的原始输入。
        /// 只用于「手掌误触保护」，不改动任何输入行为。
        /// </summary>
        private void InitializePenActivityTracking()
        {
            PreviewStylusDown += (s, e) => MarkPenInputActivityIfPen(e.StylusDevice);
            PreviewStylusMove += (s, e) => MarkPenInputActivityIfPen(e.StylusDevice);
            PreviewStylusUp += (s, e) => MarkPenInputActivityIfPen(e.StylusDevice);
        }

        private void MarkPenInputActivityIfPen(StylusDevice device)
        {
            try
            {
                var type = device?.TabletDevice?.Type;
                // 触摸会以 TabletDeviceType.Touch 上报，那些事件不代表「用笔书写」，
                // 不能记入，否则会把手指擦除功能一起挡掉
                if (type == TabletDeviceType.Touch) return;
                _lastPenInputTickCount = Environment.TickCount;
            }
            catch { }
        }

        /// <summary>最近 windowMs 毫秒内是否有手写笔输入</summary>
        private bool HasRecentPenInput(int windowMs = 500)
        {
            int elapsed = unchecked(Environment.TickCount - _lastPenInputTickCount);
            return elapsed >= 0 && elapsed <= windowMs;
        }

        /// <summary>
        /// 最近一次"笔触着屏/离屏"（落下或抬起）的时刻。
        /// 与 _lastPenInputTickCount 的区别：这里只记接触事件、不含悬停移动，
        /// 用于在"笔刚落下/刚抬起"的那一瞬间避免设备恢复流程抢断笔画（悬停不该阻挡恢复）。
        /// </summary>
        private int _lastPenContactTickCount;

        private void MarkPenContact()
        {
            try { _lastPenContactTickCount = Environment.TickCount; } catch { }
        }

        /// <summary>最近的 windowMs 内手写笔是否刚接触/离开过屏幕</summary>
        private bool HasRecentPenContact(int windowMs = 150)
        {
            int elapsed = unchecked(Environment.TickCount - _lastPenContactTickCount);
            return elapsed >= 0 && elapsed <= windowMs;
        }

        /// <summary>当前是否有手写笔画正在进行（墨迹画布持有手写笔捕获）</summary>
        private bool IsPenStrokeInProgress()
        {
            try
            {
                var stylus = Stylus.Captured as Visual;
                if (stylus != null && (ReferenceEquals(stylus, inkCanvas) || inkCanvas.IsAncestorOf(stylus))) return true;
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 手掌误触保护：正在用笔书写（或刚写完）时，画布上的宽触点多半是手掌/手指误触。
        /// 此时若按宽触点规则切成橡皮擦，正在写的笔迹会被立刻当成擦除对象（表现为
        /// “写着写着突然变成橡皮擦、写不上去，过一会儿才恢复”），因此直接忽略该触点。
        /// </summary>
        private bool ShouldIgnoreTouchAsPalm()
        {
            return IsPenStrokeInProgress() || HasRecentPenInput();
        }

        #endregion

        /// <summary>
        /// 记录即将开始的宽触点手指擦除手势（仅在当前不是橡皮擦工具时记录一次）
        /// </summary>
        private void RecordFingerEraserMode()
        {
            if (inkCanvas.EditingMode == InkCanvasEditingMode.EraseByPoint ||
                inkCanvas.EditingMode == InkCanvasEditingMode.EraseByStroke)
            {
                return;
            }
            fingerEraserPreviousMode = inkCanvas.EditingMode;
            fingerEraserPreviousShape = inkCanvas.EraserShape;
            isFingerEraserModeActive = true;
        }

        /// <summary>
        /// 手指抬起后结束一次性手指擦除手势：把工具恢复成擦除前的模式与橡皮形状。
        /// 只恢复模式不恢复形状会让橡皮尺寸残留为手势期间的触点大小（面积擦/墨迹擦被"污染"）。
        /// </summary>
        private void EndFingerEraserModeIfNeeded()
        {
            if (!isFingerEraserModeActive) return;
            isFingerEraserModeActive = false;
            var previousShape = fingerEraserPreviousShape;
            fingerEraserPreviousShape = null;

            // 用户主动选择了橡皮擦工具（forceEraser）时不恢复，保持连续擦除
            if (forceEraser) return;

            if (inkCanvas.EditingMode == InkCanvasEditingMode.EraseByPoint ||
                inkCanvas.EditingMode == InkCanvasEditingMode.EraseByStroke)
            {
                inkCanvas.EditingMode = fingerEraserPreviousMode;
                if (previousShape != null)
                {
                    inkCanvas.EraserShape = previousShape;
                }
            }
        }

        private void Main_Grid_TouchDown(object sender, TouchEventArgs e)
        {
            try
            {
                // 插件自绘图形（多边形/立体图形等）期间：输入归插件所有，
                // 宿主不得把画布切回 Ink/橡皮模式（避免吞掉的闭合点击在宿主侧产生幽灵墨迹）
                if (PluginInkPreviewSuppressed) return;
                UpdateInputActivityTimestamp();
                if (!isHidingSubPanelsWhenInking)
                {
                    isHidingSubPanelsWhenInking = true;
                    HideSubPanels();
                }

                if (NeedUpdateIniP())
                {
                    iniP = e.GetTouchPoint(inkCanvas).Position;
                }
                if (drawingShapeMode == 9 && isFirstTouchCuboid == false)
                {
                    MouseTouchMove(iniP);
                }
                inkCanvas.Opacity = 1;
                double boundsWidth = GetTouchBoundWidth(e);
                // 启用特殊屏幕且触摸倍数为 0 时禁用橡皮
                if ((Settings.Advanced.TouchMultiplier != 0 || !Settings.Advanced.IsSpecialScreen)
                    && (boundsWidth > BoundsWidth))
                {
                    if (drawingShapeMode == 0 && forceEraser) return;
                    // 手掌误触保护：正在用笔书写（或刚写完）时的宽触点视为手掌/手指误触，
                    // 不切橡皮擦，避免正在写的笔迹被立即擦除（“写着写着突然变成橡皮擦”）
                    if (ShouldIgnoreTouchAsPalm()) return;
                    if (drawingShapeMode != 0) return;
                    // 记录擦除前的工具（手指擦除是一次性手势，抬起后恢复），避免画布此后一直是橡皮擦
                    RecordFingerEraserMode();
                    double EraserThresholdValue = Settings.Startup.IsEnableNibMode ? Settings.Advanced.NibModeBoundsWidthThresholdValue : Settings.Advanced.FingerModeBoundsWidthThresholdValue;
                    if (boundsWidth > BoundsWidth * EraserThresholdValue)
                    {
                        boundsWidth *= (Settings.Startup.IsEnableNibMode ? Settings.Advanced.NibModeBoundsWidthEraserSize : Settings.Advanced.FingerModeBoundsWidthEraserSize);
                        if (Settings.Advanced.IsSpecialScreen) boundsWidth *= Settings.Advanced.TouchMultiplier;
                        inkCanvas.EraserShape = new EllipseStylusShape(boundsWidth, boundsWidth);
                        inkCanvas.EditingMode = InkCanvasEditingMode.EraseByPoint;
                    }
                    else
                    {
                        // 在白板模式下(currentMode == 1)不启用PPT翻页手势控制
                        // 注意：dec.Count 在 TouchDown 事件中可能还未更新，因此不依赖它做判断
                        if (BtnPPTSlideShowEnd.Visibility == Visibility.Visible && currentMode != 1 && inkCanvas.Strokes.Count == 0 && Settings.PowerPointSettings.IsEnableFingerGestureSlideShowControl)
                        {
                            inkCanvas.EditingMode = InkCanvasEditingMode.GestureOnly;
                            inkCanvas.Opacity = 0.1;
                        }
                        else
                        {
                            inkCanvas.EraserShape = new EllipseStylusShape(5, 5);
                            inkCanvas.EditingMode = InkCanvasEditingMode.EraseByStroke;
                        }
                    }
                }
                else
                {
                    inkCanvas.EraserShape = forcePointEraser ? new EllipseStylusShape(50, 50) : new EllipseStylusShape(5, 5);
                    if (forceEraser) return;
                    // 保持选择状态：当前处于选择模式时不强行切回笔
                    if (inkCanvas.EditingMode != InkCanvasEditingMode.Select)
                    {
                        inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Main_Grid_TouchDown error | " + ex, LogHelper.LogType.Error);
            }
        }

        public double GetTouchBoundWidth(TouchEventArgs e)
        {
            var args = e.GetTouchPoint(null).Bounds;
            if (!Settings.Advanced.IsQuadIR) return args.Width;
            else return Math.Sqrt(args.Width * args.Height);
        }

        private List<int> dec = new List<int>();
        Point centerPoint;
        InkCanvasEditingMode lastInkCanvasEditingMode = InkCanvasEditingMode.Ink;
        bool isSingleFingerDragMode = false;
        enum TwoFingerGestureType { None, Translate, Scale, Rotate }
        TwoFingerGestureType twoFingerGestureType = TwoFingerGestureType.None;

        double translateDeadzone = 5.0;
        double pinchDeadzone = 0.03;
        double rotateDeadzone = 2.0;
        Vector translateAccum = new Vector(0, 0);
        double translateApplyThreshold = 2.0;

        private const int gestureSmoothingWindow = 8;
        private Queue<Vector> scaleHistory = new Queue<Vector>();
        private Queue<double> rotateHistory = new Queue<double>();
        private Queue<Vector> translateHistory = new Queue<Vector>();

        private void ResetTouchState()
        {
            dec.Clear();
            foreach (var visualCanvas in VisualCanvasList.Values.ToList())
            {
                if (visualCanvas != null)
                {
                    inkCanvas.Children.Remove(visualCanvas);
                }
            }
            TouchDownPointsList.Clear();
            StrokeVisualList.Clear();
            VisualCanvasList.Clear();
            StylusPreviewModeByDeviceId.Clear();
            twoFingerGestureType = TwoFingerGestureType.None;
            translateAccum = new Vector(0, 0);
            inkCanvas.Opacity = 1;
            // 触摸状态整体重置后，挂起的一次性手指擦除恢复不再有意义
            isFingerEraserModeActive = false;
            // 激光笔开启期间不能改回墨迹：否则画布会在激光态下重新收集笔迹，
            // 出现"激光轨迹消失后画布上残留笔迹"。激光关闭时 SetLaserPointerEnabled 会恢复原模式。
            if (!forceEraser && !isLaserPointerEnabled && !PluginInkPreviewSuppressed)
            {
                inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
            }

            scaleHistory.Clear();
            rotateHistory.Clear();
            translateHistory.Clear();
        }

        private void inkCanvas_PreviewTouchDown(object sender, TouchEventArgs e)
        {
            // 弧形控制点显示期间，在控制点之外的任意位置触摸 = 确认当前曲线，控制点收起。
            // 松手后的短暂窗口内忽略触摸抬笔补发的事件，避免刚松手就被当成「点外部确认」。
            try { if (_arcEdit != null && _arcDraggingHandle < 0 && DateTime.UtcNow >= _arcIgnoreMouseUntil) HideArcHandles(); } catch { }
            try
            {
                dec.Add(e.TouchDevice.Id);
                if (dec.Count == 1)
                {
                    TouchPoint touchPoint = e.GetTouchPoint(inkCanvas);
                    centerPoint = touchPoint.Position;

                    lastTouchDownStrokeCollection = inkCanvas.Strokes.Clone();

                    // 顿笔拉直改由 MW_InkStraighten 的会话机制管理（inkCanvas_StylusDownForStraighten），
                    // 这里不再维护旧的事后检测状态
                }
                if (dec.Count > 1 || isSingleFingerDragMode || !Settings.Gesture.IsEnableTwoFingerGesture)
                {
                    if (isInMultiTouchMode || !Settings.Gesture.IsEnableTwoFingerGesture) return;
                    if (inkCanvas.EditingMode != InkCanvasEditingMode.None && inkCanvas.EditingMode != InkCanvasEditingMode.Select)
                    {
                        lastInkCanvasEditingMode = inkCanvas.EditingMode;
                        inkCanvas.EditingMode = InkCanvasEditingMode.None;
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("inkCanvas_PreviewTouchDown error | " + ex, LogHelper.LogType.Error);
            }
        }

        private void inkCanvas_PreviewTouchUp(object sender, TouchEventArgs e)
        {
            try
            {
                if (dec.Count > 1)
                {
                    // 插件自绘图形期间不得恢复成可书写模式，否则会重新收集墨迹
                    if (!PluginInkPreviewSuppressed && inkCanvas.EditingMode == InkCanvasEditingMode.None)
                    {
                        inkCanvas.EditingMode = lastInkCanvasEditingMode;
                    }
                }
                dec.Remove(e.TouchDevice.Id);
                inkCanvas.Opacity = 1;
                if (dec.Count == 0)
                {
                    twoFingerGestureType = TwoFingerGestureType.None;
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("inkCanvas_PreviewTouchUp error | " + ex, LogHelper.LogType.Error);
            }
        }
        private void inkCanvas_ManipulationStarting(object sender, ManipulationStartingEventArgs e)
        {
            e.Mode = ManipulationModes.All;
        }

        private void inkCanvas_ManipulationInertiaStarting(object sender, ManipulationInertiaStartingEventArgs e)
        {

        }

        private void Main_Grid_ManipulationCompleted(object sender, ManipulationCompletedEventArgs e)
        {
            if (e.Manipulators.Count() == 0)
            {
                if (forceEraser) return;
                // 插件自绘图形期间不得恢复成可书写模式（保持 None，由插件收尾时还原）
                if (PluginInkPreviewSuppressed) return;
                // 保持选择状态：当前处于选择模式时不强行切回笔
                if (inkCanvas.EditingMode != InkCanvasEditingMode.Select)
                {
                    inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                }
                twoFingerGestureType = TwoFingerGestureType.None;
                translateAccum = new Vector(0, 0);
                
                scaleHistory.Clear();
                rotateHistory.Clear();
                translateHistory.Clear();
            }
        }
        
        // 手势平滑处理方法 - 滑动窗口平均
        private Vector ApplyGestureSmoothing(Vector value, Queue<Vector> history)
        {
            history.Enqueue(value);
            if (history.Count > gestureSmoothingWindow)
            {
                history.Dequeue();
            }
            
            double avgX = 0, avgY = 0;
            int weight = 1;
            int totalWeight = 0;
            
            foreach (Vector v in history)
            {
                avgX += v.X * weight;
                avgY += v.Y * weight;
                totalWeight += weight;
                weight++;
            }
            
            avgX /= totalWeight;
            avgY /= totalWeight;
            
            return new Vector(avgX, avgY);
        }
        
        // 手势平滑处理方法 - 滑动窗口平均
        private double ApplyGestureSmoothing(double value, Queue<double> history)
        {
            history.Enqueue(value);
            if (history.Count > gestureSmoothingWindow)
            {
                history.Dequeue();
            }
            
            double avg = 0;
            int weight = 1;
            int totalWeight = 0;
            
            foreach (double v in history)
            {
                avg += v * weight;
                totalWeight += weight;
                weight++;
            }
            avg /= totalWeight;
            
            return avg;
        }
        
        private DateTime lastManipulationTime = DateTime.MinValue;
        private const int manipulationThrottleMs = 10; // 提高帧率，减少快速缩放时的延迟

        private void Main_Grid_ManipulationDelta(object sender, ManipulationDeltaEventArgs e)
        {
            if ((DateTime.Now - lastManipulationTime).TotalMilliseconds < manipulationThrottleMs)
            {
                return;
            }
            lastManipulationTime = DateTime.Now;

            if (isInMultiTouchMode || !Settings.Gesture.IsEnableTwoFingerGesture) return;
            // 在白板模式下(currentMode == 1)，手势应该遵循常规设置，不受PPT设置限制
            if ((dec.Count >= 2 && (currentMode == 1 || Settings.PowerPointSettings.IsEnableTwoFingerGestureInPresentationMode || BtnPPTSlideShowEnd.Visibility != Visibility.Visible)) || isSingleFingerDragMode)
            {
                Matrix m = new Matrix();
                ManipulationDelta md = e.DeltaManipulation;
                Vector trans = md.Translation;
                double rotate = md.Rotation;
                Vector scale = md.Scale;
                Point center = GetMatrixTransformCenterPoint(e.ManipulationOrigin, e.Source as FrameworkElement);
                
                trans = ApplyGestureSmoothing(trans, translateHistory);
                rotate = ApplyGestureSmoothing(rotate, rotateHistory);
                // 修正缩放平滑处理，使用Vector类型的历史队列
                scale = ApplyGestureSmoothing(scale, scaleHistory);
                
                double scaleDelta = Math.Max(Math.Abs(scale.X - 1.0), Math.Abs(scale.Y - 1.0));
                double transDelta = Math.Sqrt(trans.X * trans.X + trans.Y * trans.Y);
                double rotateDelta = Math.Abs(rotate);
                if (twoFingerGestureType == TwoFingerGestureType.None)
                {
                    if (Settings.Gesture.IsEnableTwoFingerZoom && scaleDelta > pinchDeadzone)
                    {
                        twoFingerGestureType = TwoFingerGestureType.Scale;
                        translateAccum = new Vector(0, 0);
                    }
                    else if (Settings.Gesture.IsEnableTwoFingerRotation && rotateDelta > rotateDeadzone)
                    {
                        twoFingerGestureType = TwoFingerGestureType.Rotate;
                        translateAccum = new Vector(0, 0);
                    }
                    else if (Settings.Gesture.IsEnableTwoFingerTranslate && transDelta > translateDeadzone)
                    {
                        twoFingerGestureType = TwoFingerGestureType.Translate;
                    }
                }
                else if (Settings.Gesture.AutoSwitchTwoFingerGesture)
                {
                    if (Settings.Gesture.IsEnableTwoFingerZoom && scaleDelta > pinchDeadzone && twoFingerGestureType != TwoFingerGestureType.Scale)
                    {
                        twoFingerGestureType = TwoFingerGestureType.Scale;
                        translateAccum = new Vector(0, 0);
                    }
                    else if (Settings.Gesture.IsEnableTwoFingerRotation && rotateDelta > rotateDeadzone && twoFingerGestureType != TwoFingerGestureType.Rotate)
                    {
                        twoFingerGestureType = TwoFingerGestureType.Rotate;
                        translateAccum = new Vector(0, 0);
                    }
                    else if (Settings.Gesture.IsEnableTwoFingerTranslate && transDelta > translateDeadzone && twoFingerGestureType != TwoFingerGestureType.Translate)
                    {
                        twoFingerGestureType = TwoFingerGestureType.Translate;
                    }
                }
                List<UIElement> elements = InkCanvasElementsHelper.GetAllElements(inkCanvas);
                if (twoFingerGestureType == TwoFingerGestureType.Scale)
                {
                    if (Settings.Gesture.IsEnableTwoFingerZoom)
                    {
                m.ScaleAt(scale.X, scale.Y, center.X, center.Y);
                foreach (UIElement element in elements)
                {
                    // 为每个元素创建独立矩阵，将画布坐标系的缩放中心转换为元素本地坐标
                    double left = InkCanvas.GetLeft(element);
                    double top = InkCanvas.GetTop(element);
                    if (double.IsNaN(left)) left = 0;
                    if (double.IsNaN(top)) top = 0;
                    Matrix elementMatrix = new Matrix();
                    elementMatrix.ScaleAt(scale.X, scale.Y, center.X - left, center.Y - top);
                    ApplyElementMatrixTransform(element, elementMatrix);
                }
                
                foreach (Stroke stroke in inkCanvas.Strokes)
                {
                    stroke.Transform(m, false);
                    try
                    {
                        // 使用平滑的缩放因子，避免笔迹宽度突变
                        double scaleFactor = Math.Max(scale.X, scale.Y);
                        // 限制缩放因子的变化范围，避免快速缩放时的抖动
                        double maxScaleChange = 0.1; // 每次缩放最大变化10%
                        scaleFactor = Math.Max(1 - maxScaleChange, Math.Min(scaleFactor, 1 + maxScaleChange));
                        stroke.DrawingAttributes.Width *= scaleFactor;
                        stroke.DrawingAttributes.Height *= scaleFactor;
                    }
                    catch { }
                }
                    }
                }
                else if (twoFingerGestureType == TwoFingerGestureType.Rotate)
                {
                    if (Settings.Gesture.IsEnableTwoFingerRotation)
                    {
                        m.RotateAt(rotate, center.X, center.Y);
                        foreach (UIElement element in elements)
                        {
                            // 为每个元素创建独立矩阵，将画布坐标系的旋转中心转换为元素本地坐标
                            double left = InkCanvas.GetLeft(element);
                            double top = InkCanvas.GetTop(element);
                            if (double.IsNaN(left)) left = 0;
                            if (double.IsNaN(top)) top = 0;
                            Matrix elementMatrix = new Matrix();
                            elementMatrix.RotateAt(rotate, center.X - left, center.Y - top);
                            ApplyElementMatrixTransform(element, elementMatrix);
                        }
                        foreach (Stroke stroke in inkCanvas.Strokes)
                        {
                            stroke.Transform(m, false);
                        }
                    }
                }
                else if (twoFingerGestureType == TwoFingerGestureType.Translate)
                {
                    if (Settings.Gesture.IsEnableTwoFingerTranslate)
                    {
                        translateAccum = new Vector(translateAccum.X + trans.X, translateAccum.Y + trans.Y);
                        double length = Math.Sqrt(translateAccum.X * translateAccum.X + translateAccum.Y * translateAccum.Y);
                        if (length >= translateApplyThreshold)
                        {
                            m.Translate(translateAccum.X, translateAccum.Y);
                            foreach (UIElement element in elements)
                            {
                                ApplyElementMatrixTransform(element, m);
                            }
                            foreach (Stroke stroke in inkCanvas.Strokes)
                            {
                                stroke.Transform(m, false);
                            }
                            translateAccum = new Vector(0, 0);
                        }
                    }
                }
                foreach (Circle circle in circles)
                {
                    circle.R = GetDistance(circle.Stroke.StylusPoints[0].ToPoint(), circle.Stroke.StylusPoints[circle.Stroke.StylusPoints.Count / 2].ToPoint()) / 2;
                    circle.Centroid = new Point(
                        (circle.Stroke.StylusPoints[0].X + circle.Stroke.StylusPoints[circle.Stroke.StylusPoints.Count / 2].X) / 2,
                        (circle.Stroke.StylusPoints[0].Y + circle.Stroke.StylusPoints[circle.Stroke.StylusPoints.Count / 2].Y) / 2
                    );
                }
            }
        }
    }
}
