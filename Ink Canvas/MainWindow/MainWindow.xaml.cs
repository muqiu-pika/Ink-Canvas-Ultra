using Ink_Canvas.Helpers;
using Ink_Canvas.Models;
using iNKORE.UI.WPF.Modern;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Windows.Markup;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Drawing;
using System.Windows.Threading;
using System.Windows.Interop;
using File = System.IO.File;
using MessageBox = System.Windows.MessageBox;

namespace Ink_Canvas
{
    public partial class MainWindow : System.Windows.Window
    {
        #region Window Initialization

        public MainWindow()
        {
            // 必须在 InitializeComponent 之前补齐主题键，否则会刷出大量 Resource not found
            Helpers.ResourceDictionaryHelper.EnsureStartupThemeKeys();

            InitializeComponent();

            try
            {
                System.ComponentModel.DependencyPropertyDescriptor
                    .FromProperty(Window.TopmostProperty, typeof(MainWindow))
                    .AddValueChanged(this, (s, e) => Helpers.PopupWindowLayerHelper.SyncTopmostToOwner());

                // 启动兜底维护：周期性扫描所有已打开窗口并对齐置顶状态，
                // 保证即使将来新增窗口忘了登记，也不会掉到画板/浮动栏之下
                Helpers.PopupWindowLayerHelper.StartMaintenance();
            }
            catch { }

            InitializeStartupModes();

            // VideoControlContainer 保留为插件插槽，由视频控件 plugin 通过 host.RegisterSelectionControlBar 注册

            try { inkCanvas.SelectionChanged += InkCanvas_SelectionChanged_ForPlugins; } catch { }

            // 激光笔：输入监听 + 按钮初始视觉（轨迹层为独立的 LaserPointerCanvas，不参与页面数据）
            InitializeLaserPointer();

            // 顿笔拉直：Stylus 会话事件 + 窗口 Preview 抬笔兜底（MW_InkStraighten.cs）
            InitializeInkStraighten();

            // 弧形控制点：拖动与「按下=确认」全部挂在窗口级 Preview 阶段。
            // 必须挂在 Window 上而不是 inkCanvas 上——三个控制点 Ellipse 是 inkCanvas 的兄弟而非后代，
            // 挂在 inkCanvas 上的 Preview handler 对它们根本不触发（详见 MW_ArcHandles.cs）。
            //
            // 顺序说明：窗口级 Preview handler 按订阅顺序执行，且激光笔的 handler 会把事件标记
            // Handled（隧道事件一旦 Handled，同级后续 handler 与整个冒泡阶段都会被跳过）。
            // 弧形 handler 排在激光笔之后，这样开启激光笔时「按下=确认曲线」会被激光笔接管，
            // 行为与「激光笔开启时输入全部归激光笔」一致。
            // 拖动控制点不受影响：激光笔的 IsInInkCanvasArea 只认 inkCanvas/选区层，
            // 命中控制点 Ellipse 时它会直接返回、不会标记 Handled，事件仍能到达 Ellipse。
            InitializeArcHandles();

            // 墨迹选项色块的修改颜色交互：鼠标右键 / 触摸长按 → PenSlotEditRequested 事件
            // （由「自定义画笔颜色」插件响应；未安装插件时无人订阅，行为与旧版一致）
            InitializePenPaletteEditGestures();

            // 手写笔活动监听：用于手掌误触保护（用笔书写时的手指/手掌触点不切橡皮擦）
            InitializePenActivityTracking();

            // 「图形」面板统一网格：无论是否安装插件都要格子状对齐
            //（Loaded 优先级排队，等 MW_FloatBar/MW_Board 子控件加载完成后再摆）
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RefreshShapePanelSizing));

            BlackboardLeftSide.Visibility = Visibility.Collapsed;
            BlackboardCenterSide.Visibility = Visibility.Collapsed;
            BlackboardRightSide.Visibility = Visibility.Collapsed;

            BorderTools.Visibility = Visibility.Collapsed;
            BoardBorderTools.Visibility = Visibility.Collapsed;
            PenPalette.Visibility = Visibility.Collapsed;
            BoardPenPalette.Visibility = Visibility.Collapsed;
            BoardDeleteIcon.Visibility = Visibility.Collapsed;
            BoardGridPaperBorder.Visibility = Visibility.Collapsed;

            BtnPPTSlideShowEnd.Visibility = Visibility.Collapsed;
            PPTNavigationBottomLeft.Visibility = Visibility.Collapsed;
            PPTNavigationBottomRight.Visibility = Visibility.Collapsed;
            PPTNavigationSidesLeft.Visibility = Visibility.Collapsed;
            PPTNavigationSidesRight.Visibility = Visibility.Collapsed;

            TwoFingerGestureBorder.Visibility = Visibility.Collapsed;
            BoardTwoFingerGestureBorder.Visibility = Visibility.Collapsed;
            BorderDrawShape.Visibility = Visibility.Collapsed;
            BoardBorderDrawShape.Visibility = Visibility.Collapsed;

            // 图形面板高度自适应：按内容实际需求撑开高度并保持底边位置，避免面板底部内容被裁切
            InitShapePanelAutoHeight();

            GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;

            // 选中覆盖层一旦被折叠，同步隐藏圈选设置框与折叠小按钮（避免残留）
            try
            {
                System.ComponentModel.DependencyPropertyDescriptor.FromProperty(UIElement.VisibilityProperty, typeof(UIElement))
                    .AddValueChanged((UIElement)GridInkCanvasSelectionCover, (s, e2) =>
                    {
                        if (GridInkCanvasSelectionCover != null &&
                            GridInkCanvasSelectionCover.Visibility != Visibility.Visible)
                        {
                            if (BorderStrokeSelectionControl != null) BorderStrokeSelectionControl.Visibility = Visibility.Collapsed;
                            if (BorderStrokeSelectionExpand != null) BorderStrokeSelectionExpand.Visibility = Visibility.Collapsed;
                        }
                    });
            }
            catch { }

            ViewboxFloatingBar.Margin = new Thickness((SystemParameters.WorkArea.Width - 284) / 2, SystemParameters.WorkArea.Height - 60, -2000, -200);
            ViewboxFloatingBarMarginAnimation();

            try
            {
                if (File.Exists("Log.txt"))
                {
                    FileInfo fileInfo = new FileInfo("Log.txt");
                    long fileSizeInKB = fileInfo.Length / 1024;
                    if (fileSizeInKB > 512)
                    {
                        try
                        {
                            File.Delete("Log.txt");
                            LogHelper.WriteLogToFile("The Log.txt file has been successfully deleted. Original file size: " + fileSizeInKB + " KB", LogHelper.LogType.Info);
                        }
                        catch (Exception ex)
                        {
                            LogHelper.WriteLogToFile(ex + " | Can not delete the Log.txt file. File size: " + fileSizeInKB + " KB", LogHelper.LogType.Error);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile(ex.ToString(), LogHelper.LogType.Error);
            }

            InitTimers();
            timeMachine.OnRedoStateChanged += TimeMachine_OnRedoStateChanged;
            timeMachine.OnUndoStateChanged += TimeMachine_OnUndoStateChanged;
            inkCanvas.Strokes.StrokesChanged += StrokesOnStrokesChanged;

            Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChangedForDpiFix;
            DpiChanged += MainWindow_DpiChangedForDpiFix;
            SizeChanged += MainWindow_SizeChangedForDpiFix;
            try
            {
                if (File.Exists("SpecialVersion.ini")) SpecialVersionResetToSuggestion_Click();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile(ex.ToString(), LogHelper.LogType.Error);
            }

            CheckColorTheme(true);

            this.SizeChanged += MainWindow_SizeChanged;
            // 焦点/尺寸变化会触发浮动栏位置重排；统一在重排之后按模式落定工具栏图层，
            // 避免 PPT 放映中进入白板后打开/关闭设置窗口时桌面浮动栏重新露出。
            this.Activated += (s, e) => ApplyToolbarLayoutForCurrentMode();
            this.SizeChanged += (s, e) =>
                Dispatcher.BeginInvoke(new Action(ApplyToolbarLayoutForCurrentMode), DispatcherPriority.Loaded);

            // 提前初始化内置快捷键，确保插件加载(Initialize)时即可查询/重绑定快捷键
            RegisterGlobalHotkeys();

            InitializePluginSystem();
        }

        /// <summary>
        /// 初始化 plugin 系统：创建 PluginHost、注入主程序能力、加载 Plugins 目录下所有 plugin、
        /// 注册主程序内建路由处理器、根据已安装的 plugin 显示对应入口按钮。
        /// </summary>
        private void InitializePluginSystem()
        {
            try
            {
                var opts = new Plugins.PluginHostOptions
                {
                    GetInkCanvas = () => inkCanvas,
                    GetSelectedElements = () =>
                    {
                        var list = new List<UIElement>();
                        foreach (var el in inkCanvas.GetSelectedElements())
                            list.Add(el);
                        return list;
                    },
                    CommitElementInsertHistory = el => timeMachine.CommitElementInsertHistory(el),
                    ReplaceStrokes = ReplaceStrokesFromPlugin,
                    SetInkPreviewSuppressed = suppressed => SetPluginInkSuppression(suppressed),
                    GetAutoSavedStrokesLocation = () => Settings.Automation.AutoSavedStrokesLocation,
                    GetPhotoClarityDpi = () => Settings.Automation.PhotoClarityDpi,
                    AddCapturedPhoto = (image, filePath) => Dispatcher.Invoke(() => AddCapturedPhotoInternal(image, filePath)),
                    UpdateCapturedPhoto = (filePath, newImage) => Dispatcher.Invoke(() => UpdateCapturedPhotoInternal(filePath, newImage)),
                    ReplaceDocumentImageOnCanvas = (filePath, newImage) => Dispatcher.Invoke(() => ReplaceDocumentImageOnCanvasInternal(filePath, newImage)),
                    GetCurrentPageIndex = () => GetCurrentPageIndex(),
                    RestoreDocumentPageIfSaved = (filePath) => Dispatcher.Invoke(() => RestoreDocumentPageIfSavedInternal(filePath)),
                    HasCapturedPhotoForFile = (filePath) =>
                    {
                        return Dispatcher.Invoke(() =>
                        {
                            if (string.IsNullOrEmpty(filePath)) return false;
                            // 仅检查照片列表（内存）中是否已有该文档的照片。
                            // 磁盘缓存有效性与同名修改检测由 OpenDocumentWithPhotoCache 在触发转换前完成，
                            // 此处若再按磁盘文件判断会导致需要重新转换的文档被错误跳过。
                            if (capturedPhotos.Any(p =>
                                !string.IsNullOrEmpty(p.SourceFilePath) &&
                                string.Equals(StripChunkSuffix(p.SourceFilePath), filePath, StringComparison.OrdinalIgnoreCase)))
                            {
                                return true;
                            }
                            return false;
                        });
                    },
                    RegisterSelectionControlBar = bar =>
                    {
                        Dispatcher.Invoke(() =>
                        {
                            try
                            {
                                if (VideoControlContainer != null)
                                {
                                    var panel = VideoControlContainer as Panel;
                                    if (panel != null && !panel.Children.Contains(bar))
                                    {
                                        panel.Children.Add(bar);
                                    }
                                }
                            }
                            catch { }
                        });
                    },
                    // 「图形」面板通用扩展点：浮动栏 + 白板栏
                    RegisterShapeTool = (id, order, factory) =>
                        Dispatcher.Invoke(() => RegisterPluginShapeTool(id, order, factory)),
                    UnregisterShapeTool = (id) =>
                        Dispatcher.Invoke(() => UnregisterPluginShapeTool(id)),
                    HideShapePanelIfNotPinned = () =>
                        Dispatcher.Invoke(() => HideShapePanelIfNotPinnedInternal()),
                    RefreshShapeToolLayout = () =>
                        Dispatcher.Invoke(() => RefreshShapePanelSizing()),
                    UnregisterSelectionControlBar = bar =>
                    {
                        Dispatcher.Invoke(() =>
                        {
                            try
                            {
                                if (VideoControlContainer != null)
                                {
                                    var panel = VideoControlContainer as Panel;
                                    if (panel != null && panel.Children.Contains(bar))
                                    {
                                        panel.Children.Remove(bar);
                                    }
                                }
                            }
                            catch { }
                        });
                    },
                    // 内置快捷键重绑定（供「自定义快捷键」插件调用）
                    GetHotkeyActions = () =>
                    {
                        return Dispatcher.Invoke(() =>
                            (IReadOnlyList<HotkeyActionInfo>)HotkeyService.GetActions());
                    },
                    SetHotkey = (actionId, combo) =>
                    {
                        return Dispatcher.Invoke(() => HotkeyService.SetHotkey(actionId, combo));
                    },
                    ResetHotkey = (actionId) =>
                    {
                        return Dispatcher.Invoke(() => HotkeyService.ResetHotkey(actionId));
                    },
                    ResetAllHotkeys = () =>
                    {
                        Dispatcher.Invoke(() => HotkeyService.ResetAllHotkeys());
                    },
                    GetConflictingHotkeys = (actionId, combo) =>
                    {
                        return Dispatcher.Invoke(() =>
                            (IReadOnlyList<HotkeyActionInfo>)HotkeyService.GetConflictingHotkeys(actionId, combo));
                    },
                    SuspendHotkeys = () =>
                    {
                        Dispatcher.Invoke(() => HotkeyService.SuspendAll());
                    },
                    ResumeHotkeys = () =>
                    {
                        Dispatcher.Invoke(() => HotkeyService.ResumeAll());
                    },
                    // 工具栏按钮排序（供「工具栏按钮排序」插件调用）
                    GetReorderableToolbarGroups = () =>
                    {
                        return Dispatcher.Invoke((Func<IReadOnlyList<Plugins.ToolbarReorderGroup>>)BuildToolbarReorderGroups);
                    },
                    ApplyToolbarOrder = (placement, orderedIds) =>
                    {
                        return Dispatcher.Invoke(() => ApplyToolbarOrderInternal(placement, orderedIds));
                    },
                    ResetToolbarPlacement = (placement) =>
                    {
                        Dispatcher.Invoke(() => ResetToolbarPlacementInternal(placement));
                    },
                    SetToolbarHidden = (placement, hiddenIds) =>
                    {
                        Dispatcher.Invoke(() => SetToolbarHiddenInternal(placement, hiddenIds));
                    },
                    // 画笔颜色调色板（供「自定义画笔颜色」插件调用；不装插件时走内置颜色）
                    GetPenColorSlots = () =>
                    {
                        return Dispatcher.Invoke((Func<IReadOnlyList<Plugins.PenColorSlotInfo>>)BuildPenColorSlots);
                    },
                    SetPenColorSlot = (slotIndex, color) =>
                    {
                        return Dispatcher.Invoke(() =>
                        {
                            if (!IsValidPenColorSlot(slotIndex)) return false;
                            SetCustomPenColor(slotIndex, color);
                            return true;
                        });
                    },
                    ResetPenColorSlot = (slotIndex) =>
                    {
                        Dispatcher.Invoke(() => ResetCustomPenColor(slotIndex));
                    },
                    ResetPenColors = () =>
                    {
                        Dispatcher.Invoke(() => ResetAllCustomPenColors());
                    },
                    GetCurrentPenColorIndex = () =>
                    {
                        return Dispatcher.Invoke(() => inkColor);
                    },
                    SelectPenColor = (slotIndex) =>
                    {
                        return Dispatcher.Invoke(() =>
                        {
                            if (!IsValidPenColorSlot(slotIndex)) return false;
                            CheckLastColor(slotIndex);
                            return true;
                        });
                    },
                    GetDefaultPenColorIndex = () => Settings.Canvas?.DefaultPenColorIndex ?? -1,
                    SetDefaultPenColorIndex = (slotIndex) =>
                    {
                        Dispatcher.Invoke(() => ApplyDefaultPenColorSetting(slotIndex));
                    },
                    // 三种默认笔色（浮动栏/批注、白板亮底、白板暗底；-1 = 跟随内置默认）
                    GetDefaultDesktopPenColorIndex = () => Settings.Canvas?.DefaultDesktopPenColorIndex ?? -1,
                    SetDefaultDesktopPenColorIndex = (slotIndex) =>
                    {
                        Dispatcher.Invoke(() => ApplyDefaultDesktopPenColorSetting(slotIndex));
                    },
                    GetDefaultBoardLightPenColorIndex = () => Settings.Canvas?.DefaultBoardLightPenColorIndex ?? -1,
                    SetDefaultBoardLightPenColorIndex = (slotIndex) =>
                    {
                        Dispatcher.Invoke(() => ApplyDefaultBoardLightPenColorSetting(slotIndex));
                    },
                    GetDefaultBoardDarkPenColorIndex = () => Settings.Canvas?.DefaultBoardDarkPenColorIndex ?? -1,
                    SetDefaultBoardDarkPenColorIndex = (slotIndex) =>
                    {
                        Dispatcher.Invoke(() => ApplyDefaultBoardDarkPenColorSetting(slotIndex));
                    },
                    // 画布底色（供「自定义颜色」插件调用；主程序负责渲染与派生，插件负责持久化）
                    PickColor = (initial, title, subtitle) => Dispatcher.Invoke(
                        () => ColorPickerWindow.Pick(initial, title, subtitle, this)),
                    GetCanvasBackgroundColor = () => Dispatcher.Invoke(() => CurrentCanvasBackground),
                    IsCanvasBackgroundCustomized = () => Dispatcher.Invoke(() => HasCustomCanvasBackground),
                    IsCanvasGridVisible = () => Dispatcher.Invoke(() => IsGridPaperVisibleNow),
                    SetCanvasBackgroundColor = (color) =>
                    {
                        return Dispatcher.Invoke(() => SetCanvasBackgroundColorCore(color));
                    },
                    ResetCanvasBackgroundColor = () =>
                    {
                        Dispatcher.Invoke(() => ResetCanvasBackgroundColorCore());
                    }
                };

                var host = Plugins.PluginHost.Initialize(this, opts);

                // 订阅 PluginListChanged：插件加载/卸载后动态刷新入口按钮可见性
                host.PluginListChanged += Host_PluginListChanged;

                // 注册主程序内建路由处理器：video-presenter → 显示视频展台侧栏
                host.RegisterRouteHandler("video-presenter", (entryPoint, parameter) =>
                {
                    try
                    {
                        ShowVideoPresenterSidebar();
                        return true;
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile($"video-presenter 路由处理失败: {ex.Message}", LogHelper.LogType.Error);
                        return false;
                    }
                });

                // 内置路由：打开插件工坊。供插件在自身损坏/未正确安装、需要用户重装时
                // 通过 TriggerRoute 自动跳转（与设置页、浮动栏入口共用同一打开逻辑）
                host.RegisterRouteHandler("settings:plugin-workshop", (entryPoint, parameter) =>
                {
                    try
                    {
                        OpenPluginWorkshopWindow();
                        return true;
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile($"settings:plugin-workshop 路由处理失败: {ex.Message}", LogHelper.LogType.Error);
                        return false;
                    }
                });

                // 内置路由：document-open-presentation → 文档打开后的统一呈现。
                // 进入白板模式后展开左侧栏（照片列表/视频展台），供文件关联打开与
                // 文档转照片插件转换完成两条路径共用；是否跳转由插件设置决定。
                host.RegisterRouteHandler("document-open-presentation", (entryPoint, parameter) =>
                {
                    try
                    {
                        return Dispatcher.Invoke(() =>
                        {
                            try
                            {
                                if (!ShouldJumpToWhiteboardAfterDocumentOpen()) return false;
                                if (currentMode != 1)
                                {
                                    ImageBlackboard_Click(null, null);
                                }
                                if (currentMode != 1) return false;

                                // 等模式切换的首帧布局完成后再展开，避免被进入白板时的
                                // 隐藏逻辑（ImageBlackboard_Click 开头会收起侧栏）覆盖。
                                Dispatcher.BeginInvoke(new Action(() =>
                                {
                                    try
                                    {
                                        if (currentMode == 1) ShowVideoPresenterSidebar();
                                        LogHelper.WriteLogToFile(
                                            $"document-open-presentation 完成: mode={currentMode}, sidebar={VideoPresenterSidebar?.Visibility}",
                                            LogHelper.LogType.Trace);
                                    }
                                    catch { }
                                }), DispatcherPriority.Background);
                                return true;
                            }
                            catch (Exception ex)
                            {
                                LogHelper.WriteLogToFile($"document-open-presentation 路由处理失败: {ex.Message}", LogHelper.LogType.Error);
                                return false;
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile($"document-open-presentation 路由调度失败: {ex.Message}", LogHelper.LogType.Error);
                        return false;
                    }
                });

                // 内置路由：board-mode → 切换白板/桌面批注模式（参数 "whiteboard" / "desktop"）。
                // 供插件使用（如文档转照片插件在转换完成后跳转白板）。
                host.RegisterRouteHandler("board-mode", (entryPoint, parameter) =>
                {
                    try
                    {
                        return Dispatcher.Invoke(() =>
                        {
                            try
                            {
                                var target = parameter as string;
                                if (target == "whiteboard")
                                {
                                    if (currentMode != 1)
                                    {
                                        ImageBlackboard_Click(null, null);
                                    }
                                    return true;
                                }
                                if (target == "desktop")
                                {
                                    if (currentMode != 0)
                                    {
                                        BtnSwitch_Click(null, null);
                                    }
                                    return true;
                                }
                                return false;
                            }
                            catch (Exception ex)
                            {
                                LogHelper.WriteLogToFile($"board-mode 路由处理失败: {ex.Message}", LogHelper.LogType.Error);
                                return false;
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile($"board-mode 路由调度失败: {ex.Message}", LogHelper.LogType.Error);
                        return false;
                    }
                });

                host.LoadAll();

                // 启动时单向同步视频展台桌面快捷方式：
                // 仅在插件未安装 / 已禁用 / 版本不兼容时清理残留，插件已启用但快捷方式缺失时不重建。
                VideoPresenterShortcutHelper.SyncOnStartup();

                // 启动时自检文档打开方式：根据「文档转照片」插件是否存在/启用/兼容及设置开关自动调整。
                // 插件被卸载/禁用/版本不兼容或开关关闭时清理残留关联，避免指向失效入口。
                DocumentFileAssociationHelper.SyncOnStartup();

                // 根据已安装的 plugin 显示对应入口按钮
                UpdatePluginBasedButtonVisibility();

                // 启动参数携带的文档延迟到 Window_Loaded 中处理（需等待设置加载完成以确定缓存路径）

                LogHelper.WriteLogToFile($"plugin 系统初始化完成，已加载 {host.GetLoadedManifests().Count} 个 plugin", LogHelper.LogType.Event);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"plugin 系统初始化失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>InkCanvas 选择集变化时通知 plugin（替代原 InkCanvas_VideoSelectionChanged）</summary>
        private void InkCanvas_SelectionChanged_ForPlugins(object sender, EventArgs e)
        {
            try
            {
                var host = Plugins.PluginHost.Instance;
                if (host == null) return;
                var selected = inkCanvas.GetSelectedElements().ToList();
                host.RaiseElementSelectionChanged(selected);
            }
            catch { }
        }

        /// <summary>PluginListChanged 事件处理：在 UI 线程上刷新入口按钮可见性与侧栏模式</summary>
        private void Host_PluginListChanged(object sender, EventArgs e)
        {
            try
            {
                Dispatcher.Invoke(() =>
                {
                    UpdatePluginBasedButtonVisibility();
                    // 「自定义画笔颜色」插件的安装/卸载/启用/禁用会改变「墨迹选项」
                    // 深/浅色切换按钮的形态（设置颜色入口 ↔ 主题切换），及时刷新
                    try { UpdateColorThemeSwitchButtonVisual(); } catch { }
                    // 插件加载完成的时机上色块控件必然已就绪：这里补挂右键/长按手势，
                    // 兜住"构造期/Loaded 时控件未就绪导致部分色块没有改色交互"的设备
                    try { InitializePenPaletteEditGestures(); } catch { }
                    if (VideoPresenterSidebar != null && VideoPresenterSidebar.Visibility == Visibility.Visible)
                    {
                        var host = Plugins.PluginHost.Instance;
                        bool vpAvailable = host != null && host.IsRouteAvailable("video-presenter");
                        UpdateSidebarMode(vpAvailable);
                        if (vpAvailable) cameraDeviceManager?.RefreshCameraDevices();
                    }
                });
            }
            catch { }
        }

        /// <summary>
        /// 根据已安装/启用的 plugin 动态刷新主程序入口按钮的可见性与外观。
        /// 在以下时机调用：
        ///   - InitializePluginSystem 初始化完成时
        ///   - PluginListChanged 事件触发时（插件加载/卸载/启用/禁用/安装）
        /// </summary>
        private void UpdatePluginBasedButtonVisibility()
        {
            try
            {
                var host = Plugins.PluginHost.Instance;
                if (host == null) return;

                if (BtnVideoPresenter != null)
                {
                    BtnVideoPresenter.Visibility = Visibility.Visible;
                    bool vpAvailable = host.IsRouteAvailable("video-presenter");
                    if (IconVideoPresenter != null)
                    {
                        // &#xe714; = 摄像头/视频图标；&#xe8b9; = 照片图标
                        IconVideoPresenter.Glyph = vpAvailable ? "\ue714" : "\ue8b9";
                    }
                    if (TextVideoPresenter != null)
                    {
                        TextVideoPresenter.Text = vpAvailable ? "视频展台" : "照片列表";
                    }
                }
            }
            catch { }
        }

        private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (VideoPresenterSidebar.Visibility == Visibility.Visible)
            {
                AutoCalculatePhotoAreaHeight();
            }
        }

        // DPI / 分辨率变化后，浮动栏可能落在屏幕外；延迟检查并在必要时拉回可见区域。
        private DispatcherTimer _dpiDisplayFixTimer;
        private bool _dpiDisplayFixPending;

        private void ScheduleDpiDisplayFix()
        {
            if (Settings?.Advanced?.IsEnableDpiDisplayFix != true || _dpiDisplayFixPending) return;
            _dpiDisplayFixPending = true;
            if (_dpiDisplayFixTimer == null)
            {
                _dpiDisplayFixTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(300)
                };
                _dpiDisplayFixTimer.Tick += (s, e) =>
                {
                    _dpiDisplayFixTimer.Stop();
                    _dpiDisplayFixPending = false;
                    TryFixFloatingBarAfterDisplayChange();
                };
            }
            _dpiDisplayFixTimer.Start();
        }

        private void SystemEvents_DisplaySettingsChangedForDpiFix(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(ScheduleDpiDisplayFix));
        }

        private void MainWindow_DpiChangedForDpiFix(object sender, DpiChangedEventArgs e)
        {
            if (e.OldDpi.DpiScaleX == e.NewDpi.DpiScaleX || e.OldDpi.DpiScaleY == e.NewDpi.DpiScaleY) return;
            ScheduleDpiDisplayFix();
        }

        private void MainWindow_SizeChangedForDpiFix(object sender, SizeChangedEventArgs e)
        {
            if (IsLoaded && (e.NewSize.Width < e.PreviousSize.Width || e.NewSize.Height < e.PreviousSize.Height))
                ScheduleDpiDisplayFix();
        }

        private void TryFixFloatingBarAfterDisplayChange()
        {
            try
            {
                if (Settings?.Advanced?.IsEnableDpiDisplayFix != true) return;
                if (!IsLoaded || ViewboxFloatingBar == null || ViewboxFloatingBar.Visibility != Visibility.Visible) return;
                if (isFloatingBarFolded || BtnPPTSlideShowEnd.Visibility == Visibility.Visible || currentMode == 1) return;
                if (!Helpers.IsOutsideOfScreenHelper.IsOutsideOfScreen(ViewboxFloatingBar)) return;

                // 锁定坐标已失效，回退到自动居中计算；用户下次拖动可重新锁定。
                pointDesktop = new System.Windows.Point(-1, -1);
                Settings.Appearance.FloatingBarPositionLockedX = double.NaN;
                Settings.Appearance.FloatingBarPositionLockedY = double.NaN;
                ViewboxFloatingBarMarginAnimation();
                ShowNotificationAsync("检测到 DPI/分辨率变化，已自动修正浮动栏位置");
                SaveSettingsToFile();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("DPI/分辨率变化修正浮动栏失败 | " + ex.Message, LogHelper.LogType.Warning);
            }
        }

        #endregion

        #region Ink Canvas Functions

        DrawingAttributes drawingAttributes;
        private void loadPenCanvas()
        {
            try
            {
                drawingAttributes = inkCanvas.DefaultDrawingAttributes;
                drawingAttributes.Color = Colors.Red;

                drawingAttributes.Height = 2.5;
                drawingAttributes.Width = 2.5;
                // 参考 community：WPF InkCanvas 默认 IgnorePressure=true 会丢弃 PressureFactor，
                // 导致触控笔粗细恒定。统一按压感策略打开，让压力真正生效。
                ApplyPressureSettings();

                if (!PluginInkPreviewSuppressed)
                    inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                inkCanvas.Gesture += InkCanvas_Gesture;
            }
            catch { }
        }

        /// <summary>是否应让 WPF 忽略压感（仅全局屏蔽/固定粗细时忽略）。</summary>
        private bool IsPressureDisabled()
        {
            var c = Settings?.Canvas;
            return c != null && (c.DisablePressure || c.PenPressureWidthMode == 2);
        }

        /// <summary>把压感策略同步到 InkCanvas 与预览层共用的 DrawingAttributes。</summary>
        private void ApplyPressureSettings()
        {
            bool ignore = IsPressureDisabled();
            if (inkCanvas?.DefaultDrawingAttributes != null)
            {
                inkCanvas.DefaultDrawingAttributes.IgnorePressure = ignore;
                inkCanvas.DefaultDrawingAttributes.FitToCurve = false;
            }
            if (drawingAttributes != null)
            {
                drawingAttributes.IgnorePressure = ignore;
                drawingAttributes.FitToCurve = false;
            }
        }

        private void InkCanvas_Gesture(object sender, InkCanvasGestureEventArgs e)
        {
            ReadOnlyCollection<GestureRecognitionResult> gestures = e.GetGestureRecognitionResults();
            try
            {
                foreach (GestureRecognitionResult gest in gestures)
                {
                    // 在白板模式下(currentMode == 1)不响应PPT翻页手势
                    if (BtnPPTSlideShowEnd.Visibility == Visibility.Visible && currentMode != 1)
                    {
                        if (gest.ApplicationGesture == ApplicationGesture.Left)
                        {
                            BtnPPTSlidesDown_Click(null, null);
                        }
                        if (gest.ApplicationGesture == ApplicationGesture.Right)
                        {
                            BtnPPTSlidesUp_Click(null, null);
                        }
                    }
                }
            }
            catch { }
        }

		private void InkCanvas_EditingModeChanged(object sender, RoutedEventArgs e)
        {
			if (!(sender is InkCanvas inkCanvas1)) return;
            SetCursorBasedOnEditingMode(inkCanvas1);
            if (inkCanvas1.EditingMode == InkCanvasEditingMode.Ink && !_isCancellingActiveStroke) forcePointEraser = !forcePointEraser;

            // 激光笔开启期间画布必须保持 None（不收集任何笔迹）。
            // 其它流程（改颜色、画完图形回到笔、清空后恢复画笔等）会把编辑模式改回 Ink，
            // 触摸输入的「触笔」事件激光笔不拦截，于是会在激光轨迹淡出后留下普通笔迹线条。
            // 这里统一兜底改回 None；激光关闭时由 SetLaserPointerEnabled 恢复原模式。
            if (isLaserPointerEnabled && inkCanvas1.EditingMode != InkCanvasEditingMode.None && !_isRevertingLaserEditingMode)
            {
                try
                {
                    _isRevertingLaserEditingMode = true;
                    inkCanvas1.EditingMode = InkCanvasEditingMode.None;
                }
                catch { }
                finally
                {
                    _isRevertingLaserEditingMode = false;
                }
            }
        }

        /// <summary>正在把激光态下被误改的编辑模式改回 None，用于避免 EditingModeChanged 递归</summary>
        private bool _isRevertingLaserEditingMode;

        #endregion Ink Canvas Functions

        #region Definations and Loading

        public static Settings Settings = new Settings();
        public static string settingsFileName = "Settings.json";
        bool isLoaded = false;
        bool _isLoadingSettings = false;

        internal static bool _settingsReadyForSave = false;

        /// <summary>「启动早期保存被拦截」日志只记一次，避免每次启动/每次保存刷日志</summary>
        internal static bool _startupSaveBlockedLogged = false;

        private ObservableCollection<CapturedImage> capturedPhotos = new ObservableCollection<CapturedImage>();
        // 侧栏照片选中状态（使用时间戳标识当前选中照片）
        private string selectedPhotoTimestamp = null;
        
        private Dictionary<string, int> photoPageMapping = new Dictionary<string, int>(); // 记录照片时间戳与页码的关联
        private Dictionary<int, string> pageDocumentMapping = new Dictionary<int, string>(); // 记录页码与文档来源路径的关联
        private System.Windows.Controls.Image currentPhotoImage; // 当前显示的照片元素

        // 元素命名计数器：确保同一毫秒内创建的多个元素（如文档瓦片）名称唯一，避免 XAML 序列化/恢复时命名冲突
        private static int _photoNameSequence = 0;
        private static string GeneratePhotoName()
        {
            int seq = System.Threading.Interlocked.Increment(ref _photoNameSequence);
            return "photo_" + DateTime.Now.ToString("yyyyMMdd_HH_mm_ss_fff") + "_" + seq.ToString();
        }

        // 快照只存最后一份成功生成的“纯文档瓦片页”元素串；每页有独立签名和版本。
        private sealed class DocumentElementsCacheEntry
        {
            public string Fingerprint;
            public string FingerprintAfter;
            public string Xaml;
            public string Folder;
            public int Page;
            public string SourcePath;
        }
        private DocumentElementsCacheEntry _cachedDocumentElements;
        private int _documentElementsCacheHits;
        private int _documentElementsCacheMisses;
        // 文档页笔迹自动保存防抖 Timer
        private Timer _documentPageSaveTimer;
        private int _pendingDocumentSavePageIndex = -1;
        // 进行中的文档页后台写盘任务，退出时等待全部完成，避免异步写盘被进程终止导致丢失
        private readonly object _pendingSaveTasksLock = new object();
        private readonly System.Collections.Generic.List<System.Threading.Tasks.Task> _pendingSaveTasks =
            new System.Collections.Generic.List<System.Threading.Tasks.Task>();
        // 进行中的 .icart 后台写盘任务（手动保存/截图自动保存），退出时等待完成
        private readonly object _pendingStrokeSaveTasksLock = new object();
        private readonly System.Collections.Generic.List<System.Threading.Tasks.Task> _pendingStrokeSaveTasks =
            new System.Collections.Generic.List<System.Threading.Tasks.Task>();
        // 照片列表交互：右键/长按弹出的操作覆盖层
        private FrameworkElement _activePhotoActionOverlay;
        private bool _isReorderingPhotos = false;
        private int _photoReorderSourceIndex = -1;
        private int _photoReorderTargetIndex = -1;
        private Border _reorderIndicatorLine;
        private DispatcherTimer _reorderAutoScrollTimer;
        private int _reorderAutoScrollDirection = 0; // -1 上, 0 停止, 1 下
        // 画板拖拽插入指示器（Adorner 实现虚线框）
        private DragInsertionAdorner _photoDragInsertionAdorner;
        private bool shouldLaunchIntoVideoPresenterMode;
        private bool hasAppliedVideoPresenterStartupMode;
        private bool shouldOpenVideoPresenterAfterBoardSwitch;
        private CancellationTokenSource singleInstanceCommandServerCancellationTokenSource;
        private Task singleInstanceCommandServerTask;
        private HwndSource inputDeviceMessageSource;
        private bool isInputDeviceRecoveryScheduled;
        private const int WM_DEVICECHANGE = 0x0219;
        private const int WM_ACTIVATEAPP = 0x001C;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_POWERBROADCAST = 0x0218;
        private IntPtr _devNotifyHandle;
        private DispatcherTimer _inputWatchdogTimer;
        private int _lastInputActivityTickCount;
        private const int InputWatchdogTimeoutMs = 5000;
        private static readonly Guid GUID_DEVINTERFACE_HID = new Guid("4D1E55B2-F16F-11CF-88CB-001111000030");

        [StructLayout(LayoutKind.Sequential)]
        private struct DEV_BROADCAST_DEVICEINTERFACE
        {
            public int dbcc_size;
            public int dbcc_devicetype;
            public int dbcc_reserved;
            public Guid dbcc_classguid;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 255)]
            public string dbcc_name;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr RegisterDeviceNotification(IntPtr hRecipient, IntPtr notificationFilter, int flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterDeviceNotification(IntPtr handle);

        private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
        private const int DBT_DEVTYP_DEVICEINTERFACE = 0x00000005;
        private const int DBT_DEVICEARRIVAL = 0x8000;
        private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
        private const int DBT_DEVNODES_CHANGED = 0x0007;

        private void InitializeStartupModes()
        {
            shouldLaunchIntoVideoPresenterMode = HasStartArgument(
                App.VideoPresenterLaunchArgument,
                "/video-presenter",
                "-video-presenter",
                "-vp",
                "/vp");
        }

        private bool HasStartArgument(params string[] argumentNames)
        {
            if (App.StartArgs == null || argumentNames == null || argumentNames.Length == 0) return false;
            return App.StartArgs.Any(arg =>
                !string.IsNullOrWhiteSpace(arg) &&
                argumentNames.Any(argumentName => string.Equals(arg, argumentName, StringComparison.OrdinalIgnoreCase)));
        }

        private void ShowVideoPresenterSidebar()
        {
            if (VideoPresenterSidebar == null) return;
            VideoPresenterSidebar.Visibility = Visibility.Visible;

            // 根据视频展台插件是否可用，切换侧栏内容
            var host = Plugins.PluginHost.Instance;
            bool vpAvailable = host != null && host.IsRouteAvailable("video-presenter");
            UpdateSidebarMode(vpAvailable);

            if (vpAvailable)
            {
                cameraDeviceManager?.RefreshCameraDevices();
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    AutoCalculatePhotoAreaHeight();
                }
                catch { }
            }), DispatcherPriority.Background);
        }

        private void UpdateSidebarMode(bool videoPresenterAvailable)
        {
            try
            {
                if (SidebarTitleTextBlock != null)
                {
                    SidebarTitleTextBlock.Text = videoPresenterAvailable ? "视频展台" : "照片列表";
                }

                if (CameraDeviceBorder != null)
                {
                    CameraDeviceBorder.Visibility = videoPresenterAvailable ? Visibility.Visible : Visibility.Collapsed;
                }

                if (BtnCapturePhoto != null)
                {
                    BtnCapturePhoto.Visibility = videoPresenterAvailable ? Visibility.Visible : Visibility.Collapsed;
                }

                // 插入媒体按钮始终显示（取代原实时矫正开关位置）
                // 旋转按钮始终保留（对照片列表中的图片也有用）
            }
            catch { }
        }

        private void ActivateCurrentWindow()
        {
            try
            {
                if (WindowState == WindowState.Minimized)
                {
                    WindowState = WindowState.Normal;
                }
                Show();
                Activate();
                WindowFocusHelper.EnsureWindowFocus(this);
            }
            catch { }
        }

        private void ActivateVideoPresenterMode()
        {
            shouldLaunchIntoVideoPresenterMode = true;
            shouldOpenVideoPresenterAfterBoardSwitch = true;
            ActivateCurrentWindow();

            if (currentMode != 1)
            {
                ImageBlackboard_Click(null, null);
                return;
            }

            CompletePendingVideoPresenterActivation();
        }

        private void CompletePendingVideoPresenterActivation()
        {
            if (!shouldOpenVideoPresenterAfterBoardSwitch || currentMode != 1) return;

            shouldOpenVideoPresenterAfterBoardSwitch = false;
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                await Task.Delay(150);
                ShowVideoPresenterSidebar();
                ActivateCurrentWindow();
            }), DispatcherPriority.Background);
        }

        private void StartSingleInstanceCommandServer()
        {
            if (singleInstanceCommandServerTask != null) return;

            singleInstanceCommandServerCancellationTokenSource = new CancellationTokenSource();
            singleInstanceCommandServerTask = Task.Run(() => ListenForSingleInstanceCommandsAsync(singleInstanceCommandServerCancellationTokenSource.Token));
        }

        private void StopSingleInstanceCommandServer()
        {
            try
            {
                singleInstanceCommandServerCancellationTokenSource?.Cancel();
            }
            catch { }
        }

        private async Task ListenForSingleInstanceCommandsAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                NamedPipeServerStream pipeServer = null;
                try
                {
                    pipeServer = new NamedPipeServerStream(App.SingleInstancePipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await pipeServer.WaitForConnectionAsync(cancellationToken);

                    using (pipeServer)
                    using (var reader = new StreamReader(pipeServer, Encoding.UTF8))
                    {
                        string command = await reader.ReadToEndAsync();
                        if (string.IsNullOrWhiteSpace(command)) continue;

                        await Dispatcher.BeginInvoke(new Action(() => HandleSingleInstanceCommand(command.Trim())));
                    }
                }
                catch (OperationCanceledException)
                {
                    try { pipeServer?.Dispose(); } catch { }
                    break;
                }
                catch (Exception ex)
                {
                    try { pipeServer?.Dispose(); } catch { }
                    LogHelper.WriteLogToFile("Single instance command server error | " + ex, LogHelper.LogType.Error);
                }
            }
        }

        private void HandleSingleInstanceCommand(string command)
        {
            ActivateCurrentWindow();

            if (string.Equals(command, App.ActivateVideoPresenterCommand, StringComparison.OrdinalIgnoreCase))
            {
                ActivateVideoPresenterMode();
                return;
            }

            const string documentOpenPrefix = "document-open|";
            if (command.StartsWith(documentOpenPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string filePath = command.Substring(documentOpenPrefix.Length);
                if (!string.IsNullOrWhiteSpace(filePath) && System.IO.File.Exists(filePath))
                {
                    try
                    {
                        // 文件关联触发的自动打开：插件「自动转换」关闭时仅启动软件、不转换
                        if (!ShouldAutoConvertDocument())
                        {
                            ShowNotificationAsync("文档自动转换已在插件设置中关闭，已忽略该文件");
                            return;
                        }
                        // 先查本地转换缓存，已缓存则直接加载照片，未转换/已修改则触发插件转换
                        OpenDocumentWithPhotoCache(filePath);
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile($"处理单实例文档打开命令失败: {ex.Message}", LogHelper.LogType.Error);
                    }
                }
                return;
            }
        }

        /// <summary>
        /// 文档自动转换开关（由文档转照片插件提供，对应插件设置中的「自动转换」）。
        /// 插件未安装/路由不可用时保持默认（自动转换），仅影响文件关联触发的自动打开路径；
        /// 手动「打开文档」按钮不受此开关影响。
        /// </summary>
        private bool ShouldAutoConvertDocument()
        {
            try
            {
                var host = Plugins.PluginHost.Instance;
                if (host == null || !host.IsRouteAvailable("document-autoconvert")) return true;
                return host.TriggerRoute("document-autoconvert");
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// 文档打开后是否进入白板并展开左侧栏（由文档转照片插件的
        /// 「转换完成后跳转到白板模式」开关决定；插件未安装时保持默认开启）。
        /// </summary>
        private bool ShouldJumpToWhiteboardAfterDocumentOpen()
        {
            try
            {
                var host = Plugins.PluginHost.Instance;
                if (host == null || !host.IsRouteAvailable("document-jump-whiteboard")) return true;
                return host.TriggerRoute("document-jump-whiteboard");
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// 缓存命中时也要走与转换完成相同的呈现流程：进入白板并展开左侧栏。
        /// </summary>
        private void ApplyDocumentOpenPresentation()
        {
            try
            {
                if (!ShouldJumpToWhiteboardAfterDocumentOpen()) return;

                var host = Plugins.PluginHost.Instance;
                if (host != null && host.IsRouteAvailable("document-open-presentation"))
                {
                    host.TriggerRoute("document-open-presentation");
                    return;
                }

                if (currentMode != 1) ImageBlackboard_Click(null, null);
                if (currentMode == 1) ShowVideoPresenterSidebar();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"应用文档打开呈现失败: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        private void ApplyStartupModes()
        {
            if (!shouldLaunchIntoVideoPresenterMode || hasAppliedVideoPresenterStartupMode) return;
            hasAppliedVideoPresenterStartupMode = true;
            ActivateVideoPresenterMode();
        }

        private void HookInputDeviceNotifications()
        {
            if (inputDeviceMessageSource != null) return;

            try
            {
                var interopHelper = new WindowInteropHelper(this);
                if (interopHelper.Handle == IntPtr.Zero) return;

                inputDeviceMessageSource = HwndSource.FromHwnd(interopHelper.Handle);
                inputDeviceMessageSource?.AddHook(MainWindowWndProc);

                RegisterHidDeviceNotification(interopHelper.Handle);
                StartInputWatchdog();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Hook input device notifications failed | " + ex, LogHelper.LogType.Error);
            }
        }

        private void RegisterHidDeviceNotification(IntPtr hwnd)
        {
            try
            {
                if (_devNotifyHandle != IntPtr.Zero)
                {
                    UnregisterDeviceNotification(_devNotifyHandle);
                    _devNotifyHandle = IntPtr.Zero;
                }

                var dbi = new DEV_BROADCAST_DEVICEINTERFACE
                {
                    dbcc_size = Marshal.SizeOf(typeof(DEV_BROADCAST_DEVICEINTERFACE)),
                    dbcc_devicetype = DBT_DEVTYP_DEVICEINTERFACE,
                    dbcc_reserved = 0,
                    dbcc_classguid = GUID_DEVINTERFACE_HID,
                    dbcc_name = null
                };

                IntPtr buffer = Marshal.AllocHGlobal(dbi.dbcc_size);
                try
                {
                    Marshal.StructureToPtr(dbi, buffer, true);
                    _devNotifyHandle = RegisterDeviceNotification(hwnd, buffer, DEVICE_NOTIFY_WINDOW_HANDLE);
                    if (_devNotifyHandle == IntPtr.Zero)
                    {
                        LogHelper.WriteLogToFile("RegisterDeviceNotification failed, error: " + Marshal.GetLastWin32Error(), LogHelper.LogType.Warning);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Register HID device notification failed | " + ex, LogHelper.LogType.Error);
            }
        }

        private void StartInputWatchdog()
        {
            try
            {
                if (_inputWatchdogTimer != null) return;

                _lastInputActivityTickCount = Environment.TickCount;
                _inputWatchdogTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(2000)
                };
                _inputWatchdogTimer.Tick += InputWatchdogTimer_Tick;
                _inputWatchdogTimer.Start();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Start input watchdog failed | " + ex, LogHelper.LogType.Error);
            }
        }

        private void InputWatchdogTimer_Tick(object sender, EventArgs e)
        {
            try
            {
                int now = Environment.TickCount;
                int elapsed = now - _lastInputActivityTickCount;

                if (isMouseDown && elapsed > InputWatchdogTimeoutMs)
                {
                    // 仅在窗口处于活动状态时执行恢复（含 inkCanvas.Focus()），
                    // 避免软件在后台时反复抢占其它软件的键盘焦点导致无法打字
                    if (IsActive)
                    {
                        LogHelper.WriteLogToFile("Input watchdog detected stuck input state (isMouseDown), forcing recovery", LogHelper.LogType.Warning);
                        ScheduleInputDeviceRecovery();
                    }
                    // 无论是否活动，都重置状态和时间戳，防止看门狗持续触发
                    isMouseDown = false;
                    UpdateInputActivityTimestamp();
                }
            }
            catch { }
        }

        private void UpdateInputActivityTimestamp()
        {
            try
            {
                _lastInputActivityTickCount = Environment.TickCount;
            }
            catch { }
        }

        private void UnhookInputDeviceNotifications()
        {
            try
            {
                if (_inputWatchdogTimer != null)
                {
                    _inputWatchdogTimer.Stop();
                    _inputWatchdogTimer.Tick -= InputWatchdogTimer_Tick;
                    _inputWatchdogTimer = null;
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Stop input watchdog failed | " + ex, LogHelper.LogType.Error);
            }

            try
            {
                if (_devNotifyHandle != IntPtr.Zero)
                {
                    UnregisterDeviceNotification(_devNotifyHandle);
                    _devNotifyHandle = IntPtr.Zero;
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Unregister device notification failed | " + ex, LogHelper.LogType.Error);
            }

            if (inputDeviceMessageSource == null) return;

            try
            {
                inputDeviceMessageSource.RemoveHook(MainWindowWndProc);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Unhook input device notifications failed | " + ex, LogHelper.LogType.Error);
            }
            finally
            {
                inputDeviceMessageSource = null;
            }
        }

        private IntPtr MainWindowWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            switch (msg)
            {
                case WM_DEVICECHANGE:
                    int eventType = wParam.ToInt32();
                    if (eventType == DBT_DEVICEARRIVAL || eventType == DBT_DEVICEREMOVECOMPLETE || eventType == DBT_DEVNODES_CHANGED)
                    {
                        ScheduleInputDeviceRecovery();
                    }
                    break;
                case WM_ACTIVATEAPP:
                    if (wParam == IntPtr.Zero)
                    {
                        // 应用失去焦点：需要释放输入捕获，让其它程序（PPT/WPS/浏览器等）能拿到笔/鼠标。
                        // 但此前是无条件释放 —— 如果此刻正写着一笔，Stylus.Capture(null) /
                        // Mouse.Capture(null) 会当场把这一笔掐断，表现为"写了一笔没反应，再写下一笔又好了"。
                        // 改为：有进行中的输入时等这一笔结束后再释放（见 ReleaseInputCapturesWhenIdle）。
                        ReleaseInputCapturesWhenIdle();
                        UpdateInputActivityTimestamp();
                    }
                    else
                    {
                        ScheduleInputDeviceRecovery();
                    }
                    break;
                case WM_POWERBROADCAST:
                    ScheduleInputDeviceRecovery();
                    break;
                case WM_DISPLAYCHANGE:
                    // 分辨率/DPI 变化（接投影、PPT 放映结束回切、远程桌面等）：最大化窗口不会
                    // 跟着新的显示器尺寸重排，会留下一条露出任务栏的空隙——
                    // 表现为"任务栏重叠在白板上方"，重启后（重新按当前分辨率布局）才正常。
                    ScheduleDisplayChangeRecovery();
                    break;
            }

            return IntPtr.Zero;
        }

        private bool isDisplayChangeRecoveryScheduled = false;

        /// <summary>
        /// 显示器分辨率/DPI 变化后的恢复：重新最大化窗口以重建全屏边界，并刷新布局与缩放。
        /// 延迟到 Background 优先级执行，避免在 WM_DISPLAYCHANGE 处理过程中同步改变窗口状态。
        /// </summary>
        private void ScheduleDisplayChangeRecovery()
        {
            if (!isLoaded || isDisplayChangeRecoveryScheduled) return;

            isDisplayChangeRecoveryScheduled = true;
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    // 等系统先把显示器拓扑/工作区更新完再重排
                    await Task.Delay(200);
                    LogHelper.WriteLogToFile("显示分辨率变化，重建窗口全屏边界", LogHelper.LogType.Info);

                    // 最大化状态下 WPF 不会按新分辨率重算窗口边界：Normal → Maximized 强制重排
                    WindowState = WindowState.Normal;
                    WindowState = WindowState.Maximized;
                    UpdateLayout();

                    // 重新对齐浮动栏边距与整体缩放，避免按钮停留在旧屏幕坐标
                    try { ApplyScaling(); } catch { }
                    try { TouchLockFix.ReRegisterTouchWindow(this); } catch { }
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile("显示分辨率变化恢复失败 | " + ex.Message, LogHelper.LogType.Warning);
                }
                finally
                {
                    isDisplayChangeRecoveryScheduled = false;
                }
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void ScheduleInputDeviceRecovery()
        {
            if (!isLoaded || isInputDeviceRecoveryScheduled) return;

            isInputDeviceRecoveryScheduled = true;
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    // 稍作延迟，等待系统先完成设备增删事件广播。
                    await Task.Delay(150);
                    RecoverFromInputDeviceChange();
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile("Input device recovery scheduling failed | " + ex, LogHelper.LogType.Error);
                }
                finally
                {
                    isInputDeviceRecoveryScheduled = false;
                }
            }), DispatcherPriority.Background);
        }

        /// <summary>
        /// 当前是否有进行中的输入（正在书写的笔画 / 触摸 / 拖拽）。
        /// 用于避免输入设备恢复流程在笔画中途抢断输入。
        /// 若返回 true，说明用户正在书写，此时不应释放捕获或重注册触摸窗口。
        /// </summary>
        private bool IsInputEngaged()
        {
            try
            {
                if (isMouseDown) return true;
                // 手写笔刚落下/刚抬起的一瞬间：WPF 可能还没建立捕获，各状态字典也还是空的，
                // 但用户已经在写了。这里用一个很短的时间窗兜住，避免设备恢复在这一瞬抢断笔画。
                if (HasRecentPenContact()) return true;
                // dec / 预览字典覆盖了触摸预览笔画（非手写笔）的进行中状态
                if (dec != null && dec.Count > 0) return true;
                if (TouchDownPointsList != null && TouchDownPointsList.Count > 0) return true;
                if (StrokeVisualList != null && StrokeVisualList.Count > 0) return true;
                if (inkCanvas == null) return false;

                // WPF 原生手写笔/鼠标笔画（未走预览字典）进行中时，墨迹画布持有捕获
                var mouse = Mouse.Captured as Visual;
                if (mouse != null && (ReferenceEquals(mouse, inkCanvas) || inkCanvas.IsAncestorOf(mouse))) return true;
                var stylus = Stylus.Captured as Visual;
                if (stylus != null && (ReferenceEquals(stylus, inkCanvas) || inkCanvas.IsAncestorOf(stylus))) return true;
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 释放鼠标/触笔/触摸捕获（应用失去焦点时调用）。
        /// 若无进行中的输入则立即释放；否则延迟到这一笔结束后再释放，
        /// 避免把用户正在写的笔画掐断（"写了一笔没反应"）。
        /// </summary>
        private void ReleaseInputCapturesWhenIdle()
        {
            try
            {
                if (!IsInputEngaged())
                {
                    try { Mouse.Capture(null); Stylus.Capture(null); TouchStack_ClearAllCaptures(); } catch { }
                    isMouseDown = false;
                    return;
                }

                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    try
                    {
                        // 最多等 3 秒（每 50ms 检查一次），笔画结束后立即释放
                        for (int i = 0; i < 60; i++)
                        {
                            await Task.Delay(50);
                            if (!IsInputEngaged()) break;
                        }
                        try { Mouse.Capture(null); Stylus.Capture(null); TouchStack_ClearAllCaptures(); } catch { }
                        isMouseDown = false;
                    }
                    catch { }
                }), DispatcherPriority.Background);
            }
            catch { }
        }

        /// <summary>
        /// 触控优化：把指定视觉子树中的所有 Slider 设为 IsMoveToPointEnabled=True，
        /// 并禁用触摸"长按手势/轻拂"（否则按住滑块会被识别成长按/轻拂而无法拖动）。
        /// 滑块按住期间会暂时关闭所在 ScrollViewer 的触摸平移，避免整页上下滑动抢占拖拽。
        /// 仅设属性/事件，不改模板与外观。
        /// </summary>
        private static void SetTouchFriendlySliders(DependencyObject root)
        {
            try
            {
                int count = VisualTreeHelper.GetChildrenCount(root);
                for (int i = 0; i < count; i++)
                {
                    var child = VisualTreeHelper.GetChild(root, i);
                    if (child is Slider slider)
                    {
                        slider.IsMoveToPointEnabled = true;
                        slider.MinHeight = 36;
                        Stylus.SetIsPressAndHoldEnabled(slider, false);
                        Stylus.SetIsFlicksEnabled(slider, false);
                        slider.PreviewStylusDown += Slider_PressStart;
                        slider.PreviewStylusUp += Slider_PressEnd;
                        slider.StylusUp += Slider_PressEnd;
                        slider.LostStylusCapture += Slider_PressEnd;
                    }
                    SetTouchFriendlySliders(child);
                }
            }
            catch { }
        }

        private static void Slider_PressStart(object sender, StylusEventArgs e)
        {
            try
            {
                var slider = sender as Slider;
                if (slider == null) return;
                var sv = FindAncestorScrollViewer(slider);
                if (sv == null) return;
                if (slider.Tag == null) slider.Tag = sv.PanningMode;
                sv.PanningMode = PanningMode.None; // 屏蔽触摸平移，避免整页上下滑动抢占拖拽
            }
            catch { }
        }

        private static void Slider_PressEnd(object sender, StylusEventArgs e)
        {
            try
            {
                var slider = sender as Slider;
                if (slider == null) return;
                var sv = FindAncestorScrollViewer(slider);
                if (sv == null || slider.Tag == null) return;
                sv.PanningMode = (PanningMode)slider.Tag;
                slider.Tag = null;
            }
            catch { }
        }

        private static ScrollViewer FindAncestorScrollViewer(DependencyObject obj)
        {
            var cur = obj as DependencyObject;
            while (cur != null)
            {
                if (cur is ScrollViewer sv) return sv;
                cur = VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur);
            }
            return null;
        }

        private void RecoverFromInputDeviceChange()
        {
            LogHelper.WriteLogToFile("Input device change detected, starting recovery...", LogHelper.LogType.Info);

            if (IsInputEngaged())
            {
                LogHelper.WriteLogToFile("Input recovery skipped: drawing/touch/drag input in progress", LogHelper.LogType.Info);
                return;
            }

            try
            {
                Mouse.Capture(null);
                TouchStack_ClearAllCaptures();
                Stylus.Capture(null);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Release input capture failed | " + ex, LogHelper.LogType.Error);
            }

            try
            {
                isMouseDown = false;
                isInMultiTouchMode = Settings.Gesture?.IsEnableMultiTouchMode ?? false;
                isSingleFingerDragMode = false;
                twoFingerGestureActive = false;
                ResetGestureCumulativeTracking();
                dec.Clear();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Reset input state flags failed | " + ex, LogHelper.LogType.Error);
            }

            try
            {
                ResetTouchState();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Reset touch state after device change failed | " + ex, LogHelper.LogType.Error);
            }

            try
            {
                // 激光笔开启期间 editingMode 必须是 None（否则激光轨迹之外会同时落笔迹），
                // 输入设备恢复流程不能把它改回 Ink。
                // 插件自绘图形（多边形/立体图形）期间同样不能改回 Ink：改回后触摸拖动
                // 会直接落原生墨迹（表现为拖动中出现残留墨迹）。
                if (inkCanvas != null && !forceEraser && !isLaserPointerEnabled
                    && !PluginInkPreviewSuppressed)
                {
                    inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Reset InkCanvas editing mode failed | " + ex, LogHelper.LogType.Error);
            }

            try
            {
                TouchLockFix.ReRegisterTouchWindow(this);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Re-register touch window after device change failed | " + ex, LogHelper.LogType.Error);
            }

            try
            {
                inkCanvas?.Focus();
            }
            catch { }

            LogHelper.WriteLogToFile("Input device recovery completed", LogHelper.LogType.Info);
        }

        private void TouchStack_ClearAllCaptures()
        {
            try
            {
                if (inkCanvas != null)
                {
                    inkCanvas.ReleaseAllTouchCaptures();
                    inkCanvas.ReleaseMouseCapture();
                    inkCanvas.ReleaseStylusCapture();
                }
            }
            catch { }
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // 构造期色块控件可能未就绪（挂载数为 0）：Loaded 后补挂「墨迹选项」色块的
            // 右键/长按改色交互（内部幂等，已挂载过则直接返回）
            InitializePenPaletteEditGestures();

            loadPenCanvas();
            LoadSettings(true);

            if (Environment.Is64BitProcess && GroupBoxInkRecognition != null)
            {
                GroupBoxInkRecognition.Visibility = Visibility.Collapsed;
            }

            ThemeManager.Current.ApplicationTheme = ApplicationTheme.Light;
            SystemEvents_UserPreferenceChanged(null, null);

            if (AppVersionTextBlock != null)
                AppVersionTextBlock.Text = AutoUpdateHelper.GetDisplayVersion();

            LogHelper.WriteLogToFile("Ink Canvas Loaded", LogHelper.LogType.Event);

            // 设置窗口预构建：应用空闲时后台解析 170KB XAML 并填充控件，
            // 用户点击"设置"时从缓存秒开（原先每次打开都要同步冷构建，明显卡顿）
            SchedulePrebuildSettingsWindow();

            // 测试钩子：设置 ICU_TEST_OPENSETTINGS=1 时，启动 8 秒后自动打开设置窗口（无头验证打开耗时）
            try
            {
                if (Environment.GetEnvironmentVariable("ICU_TEST_OPENSETTINGS") == "1")
                {
                    var openSettingsTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
                    openSettingsTimer.Tick += (s2, e2) =>
                    {
                        try { openSettingsTimer.Stop(); OpenSettingsWindow(); } catch { }
                    };
                    openSettingsTimer.Start();
                }
            }
            catch { }

            // 测试钩子：设置 ICU_TEST_MULTITOUCH=1 时，启动后自动进入多指书写模式，
            // 用于无头自动化验证墨迹预览/跨线程渲染管线（普通用户环境变量不存在，行为不变）
            try
            {
                if (Environment.GetEnvironmentVariable("ICU_TEST_MULTITOUCH") == "1")
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        try
                        {
                            if (!isInMultiTouchMode) BorderMultiTouchMode_MouseUp(null, null);
                        }
                        catch (Exception engageEx)
                        {
                            LogHelper.WriteLogToFile("测试钩子激活多指模式失败 | " + engageEx.Message, LogHelper.LogType.Warning);
                        }
                    }));
                }
            }
            catch { }

            InitializeCameraDeviceManager();

            // 初始化笔迹图库：把「我的图库」区块挂进两个图形面板，并监听落笔插入
            InitInkGallery();

            // 为照片列表 StackPanel 绑定排序与隐藏覆盖层的事件
            try
            {
                object spObj = CapturedPhotosStackPanel;
                if (spObj is StackPanel sp)
                {
                    sp.PreviewMouseMove += CapturedPhotosStackPanel_PreviewMouseMove;
                    sp.PreviewMouseUp += CapturedPhotosStackPanel_PreviewMouseUp;
                    sp.PreviewTouchMove += CapturedPhotosStackPanel_PreviewTouchMove;
                    sp.PreviewTouchUp += CapturedPhotosStackPanel_PreviewTouchUp;
                }
            }
            catch { }

            isLoaded = true;
            StartSingleInstanceCommandServer();
            RegisterGlobalHotkeys();
            // 窗口句柄此时才可用，真正注册内置（含插件已改写的）快捷键
            HotkeyService?.SyncRegistrations();

            // 启动即检查自动更新（无需打开设置窗口），仅执行一次
            if (!_startupUpdateChecked)
            {
                _startupUpdateChecked = true;
                if (Settings.Startup.IsAutoUpdate) AutoUpdate();
            }
            timerFixFloatingBarZOrder?.Start();
            HookInputDeviceNotifications();

            TouchLockFix.ReRegisterTouchWindow(this);


            // 诊断用：审计"刚写完就被移出画布"的笔迹（正常情况下不产生日志）
            HookStrokeLossAudit();

            // 面积擦轨迹采样：手势结束时补擦快速滑动漏检的笔迹
            InitializeAreaEraseSweepTracking();

            // 触控优化：主界面（含浮动栏、白板等内嵌控件）中所有滑块支持点击轨道即定位，
            // 触屏上便于直接拖动，免去精确抓取极小缩略块。仅设属性，不改外观。
            SetTouchFriendlySliders(this);

            PromptRestoreLastSessionOnStartup();

            // 注意：启动时不再扫描磁盘照片填充照片列表，照片列表保持初始空状态。
            // 文档照片仅在「打开文档」时从该文档的缓存文件夹加载（或重新转换后放入）。

            TryShowInitialSetupWizard();

            // 软件刚更新完（版本变化）时展示一次「版本更新」窗口（延迟到启动弹窗都处理完之后）
            TryShowChangeLogOnVersionChange();

            ApplyStartupModes();

            // 启动参数携带的文档（文件关联触发）：插件「自动转换」关闭时仅启动软件、不转换
            if (!string.IsNullOrEmpty(App.PendingDocumentPath))
            {
                try
                {
                    string pendingDoc = App.PendingDocumentPath;
                    App.PendingDocumentPath = null;
                    if (!ShouldAutoConvertDocument())
                    {
                        ShowNotificationAsync("文档自动转换已在插件设置中关闭，已忽略该文件");
                    }
                    else
                    {
                        // 先查本地转换缓存，已缓存则直接加载照片，未转换/已修改则触发插件转换
                        OpenDocumentWithPhotoCache(pendingDoc);
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"启动时处理文档参数失败: {ex.Message}", LogHelper.LogType.Error);
                }
            }

        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            LogHelper.WriteLogToFile("Ink Canvas closing", LogHelper.LogType.Event);
            // 关闭前立即保存当前文档页的笔迹/元素，避免防抖计时器窗口期内的书写内容丢失。
            // sync=true：同步写盘并等待完成，确保进程终止前 .icstk/.xaml 已完整写入对应文件夹，
            // 防止异步后台写盘任务在进程退出时被中断导致文档照片/笔迹未保存。
            try { SaveDocumentPageIfNeeded(CurrentWhiteboardIndex, sync: true); } catch { }
            // 等待其余白板页（换页/防抖时触发）的后台写盘任务全部完成，避免退出时被中断丢失
            try { WaitForPendingDocumentSaves(); } catch { }
            // 等待进行中的 .icart 后台写盘任务（手动保存/截图自动保存）完成
            try { WaitForPendingStrokeSaves(); } catch { }
            if (!CloseIsFromButton && Settings.Advanced.IsSecondConfimeWhenShutdownApp)
            {
                e.Cancel = true;
                if (MessageBoxHelper.Show("是否继续关闭 Ink Canvas 画板，这将丢失当前未保存的工作。", "Ink Canvas 画板", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
                {
                    if (MessageBoxHelper.Show("真的狠心关闭 Ink Canvas 画板吗？", "Ink Canvas 画板", MessageBoxButton.OKCancel, MessageBoxImage.Error) == MessageBoxResult.OK)
                    {
                        if (MessageBoxHelper.Show("是否取消关闭 Ink Canvas 画板？", "Ink Canvas 画板", MessageBoxButton.OKCancel, MessageBoxImage.Error) != MessageBoxResult.OK)
                        {
                            e.Cancel = false;
                        }
                    }
                }
            }
            if (e.Cancel)
            {
                LogHelper.WriteLogToFile("Ink Canvas closing cancelled", LogHelper.LogType.Event);
            }
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            LogHelper.WriteLogToFile("Ink Canvas closed", LogHelper.LogType.Event);
            // 退出前强制落盘设置（含取消挂起的防抖）：防止 500ms 窗口期内的设置变更随进程退出丢失
            try { SaveSettingsToFileNow(); } catch { }
            // 关闭被缓存/隐藏的设置窗口：隐藏窗口在 WPF 中仍属“已打开”，
            // 不显式关闭会阻止应用退出（默认 ShutdownMode 为 OnLastWindowClose），内存也无法释放
            try { CloseCachedSettingsWindow(); } catch { }
            try { CloseRemainingOwnedWindows(); } catch { }
            // 停止并释放所有后台定时器：System.Timers.Timer 的 Elapsed 处理函数持有本窗口引用，
            // 若窗口关闭后仍在运行，会阻止主窗口与其可视化树、以及各附属窗口被回收。
            StopAllBackgroundTimers();
            // 关闭跨线程墨迹预览的渲染线程
            try { Helpers.StrokeVisual.ShutdownPreviewRenderer(); } catch { }
            // 反订阅全局系统事件（应用级事件链会持有本窗口引用）
            try { Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged; } catch { }
            try { Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplaySettingsChangedForDpiFix; } catch { }
            try { _dpiDisplayFixTimer?.Stop(); } catch { }
            UnhookInputDeviceNotifications();
            StopSingleInstanceCommandServer();
            // 通知所有 plugin 主程序即将退出
            try { Plugins.PluginHost.Instance?.ShutdownAll(); } catch { }
            RemoveCameraFrame();
            cameraDeviceManager?.Dispose();
            // 释放照片列表大图内存并主动回收，减少退出/关闭时的内存占用
            try { ReleaseAllCapturedPhotoMemory(); } catch { }
            // 原先此处有 GC.Collect()+WaitForPendingFinalizers：进程即将退出，UI 线程上的
            // 阻塞式全量收集毫无收益（可减 10-50ms 的关闭卡顿），已移除。
            // 运行期后台线程的延迟收集见 WindowMemoryHelper.ScheduleRelease。
        }

        /// <summary>
        /// 停止并释放本窗口的所有后台定时器（System.Timers.Timer 与 DispatcherTimer）。
        /// 定时器一旦停止并反注册 Elapsed/Tick 处理函数，窗口引用即断开，可被正常回收。
        /// </summary>
        private void StopAllBackgroundTimers()
        {
            try { timerCheckPPT?.Stop(); timerCheckPPT?.Dispose(); } catch { }
            // 希沃悬浮窗拦截：停止并恢复所有已隐藏窗口
            DisposeSeewoFloatingInterceptor();
            try { timerKillProcess?.Stop(); timerKillProcess?.Dispose(); } catch { }
            try { timerCheckAutoFold?.Stop(); timerCheckAutoFold?.Dispose(); } catch { }
            try { timerFixFloatingBarZOrder?.Stop(); timerFixFloatingBarZOrder?.Dispose(); } catch { }
            try { timerCheckAutoUpdateWithSilence?.Stop(); timerCheckAutoUpdateWithSilence?.Dispose(); } catch { }
            try { _inputWatchdogTimer?.Stop(); } catch { }
            try { _documentPageSaveTimer?.Dispose(); } catch { }
            try { cameraFrameTimer?.Stop(); } catch { }
            try { _reorderAutoScrollTimer?.Stop(); } catch { }
        }

        /// <summary>
        /// 关闭除主窗口之外仍然打开（含隐藏）的所有本程序窗口，确保退出时资源被逐个释放。
        /// 每个窗口的 OnClosed/Closing 里会停止各自的计时器、动画与外设资源。
        /// </summary>
        private void CloseRemainingOwnedWindows()
        {
            var windows = Application.Current?.Windows;
            if (windows == null) return;

            foreach (var window in windows.OfType<System.Windows.Window>().Where(w => !ReferenceEquals(w, this)).ToList())
            {
                try
                {
                    window.Owner = null;
                    window.Close();
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"关闭附属窗口失败({window.GetType().Name}): {ex.Message}", LogHelper.LogType.Error);
                }
            }
        }

        /// <summary>释放照片列表中所有已落盘照片的全尺寸大图内存（缩略图与文件路径保留）。</summary>
        private void ReleaseAllCapturedPhotoMemory()
        {
            try
            {
                foreach (var photo in capturedPhotos)
                {
                    if (photo != null && !photo.IsVideo && !photo.IsImageReleased)
                    {
                        photo.ReleaseImageMemory();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"释放照片内存失败: {ex.Message}");
            }
        }

        #endregion Definations and Loading

        private void PromptRestoreLastSessionOnStartup()
        {
            try
            {
                string basePath = Settings.Automation.AutoSavedStrokesLocation + @"\Auto Saved - Session";
                string reasonPath = basePath + @"\RestartReason.txt";
                string reason = null;
                try
                {
                    if (File.Exists(reasonPath))
                    {
                        reason = File.ReadAllText(reasonPath).Trim().ToLowerInvariant();
                        try { File.Delete(reasonPath); } catch { }
                    }
                }
                catch { }
                if (string.IsNullOrEmpty(reason) || (reason != "settings" && reason != "silent" && reason != "crash")) return;
                string metaPath = basePath + @"\SessionMeta.txt";
                string icartPath = basePath + @"\LastSession.icart";
                // 只要元信息存在即说明曾保存过会话（reason 标记为 silent/crash/settings），就应弹出恢复询问；
                // 即使 icart 快照因保存失败而缺失，也应让用户看到恢复流程（恢复失败时由分支给出提示），
                // 而不应在此处静默返回导致“崩溃重启后毫无提示”。
                if (!File.Exists(metaPath)) return;

                // 空快照（没有任何笔迹/元素，content=0）不弹恢复询问：
                // 恢复也不会有任何可见变化，只会让用户困惑（"弹了但点了没反应"）。
                // 旧版元信息没有 content 字段时视为有内容，保持原行为。
                try
                {
                    bool hasSnapshotContent = true;
                    foreach (var metaLine in File.ReadAllLines(metaPath))
                    {
                        var metaKv = metaLine.Split('=');
                        if (metaKv.Length == 2 && metaKv[0].Trim().Equals("content", StringComparison.OrdinalIgnoreCase))
                        {
                            hasSnapshotContent = metaKv[1].Trim() != "0";
                            break;
                        }
                    }
                    if (!hasSnapshotContent) return;
                }
                catch { }

                var notificationWindow = new YesOrNoNotificationWindow("检测到上次会话快照，是否恢复？",
                    yesAction: () =>
                    {
                        try
                        {
                            ConfirmRestoreSession();
                            
                            int metaMode = currentMode;
                            int metaWhiteboardIndex = CurrentWhiteboardIndex;
                            int metaPpt = 0;
                            try
                            {
                                var lines = File.ReadAllLines(metaPath);
                                foreach (var line in lines)
                                {
                                    var kv = line.Split('=');
                                    if (kv.Length == 2)
                                    {
                                        string key = kv[0].Trim().ToLowerInvariant();
                                        string val = kv[1].Trim();
                                        if (key == "mode") int.TryParse(val, out metaMode);
                                        else if (key == "whiteboard") int.TryParse(val, out metaWhiteboardIndex);
                                        else if (key == "ppt") int.TryParse(val, out metaPpt);
                                        else if (key == "whiteboard_total") int.TryParse(val, out WhiteboardTotalCount);
                                    }
                                }
                            }
                            catch { }

                            if (metaMode != currentMode)
                            {
                                ImageBlackboard_Click(null, null);
                            }

                            bool ok = OpenLastSessionSnapshotIfExists();
                            if (ok)
                            {
                                CurrentWhiteboardIndex = metaWhiteboardIndex;
                                try
                                {
                                    string basePath2 = Settings.Automation.AutoSavedStrokesLocation + @"\Auto Saved - Session";
                                    string pagesDir = System.IO.Path.Combine(basePath2, "pages");
                                    if (System.IO.Directory.Exists(pagesDir))
                                    {
                                        int count = 0;
                                        foreach (var d in System.IO.Directory.GetDirectories(pagesDir)) count++;
                                        if (count > 0) WhiteboardTotalCount = count;
                                        UpdateIndexInfoDisplay();
                                    }
                                }
                                catch { }
                                ShowNotificationAsync("已恢复上次会话快照", true);
                                try { LoadLastSessionPhotosToSidebarAndBind(); } catch { }
                                // 不再从磁盘照片目录合并已保存照片；文档照片按需通过打开文档加载
                            }
                            else
                            {
                                ShowNotificationAsync("会话快照恢复失败", true);
                            }
                        }
                        catch { }
                    },
                    noAction: () => { });

                Helpers.WindowMemoryHelper.ReleaseOnClose(notificationWindow);
                notificationWindow.Show();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("Prompt restore last session failed | " + ex.ToString(), LogHelper.LogType.Error);
            }
        }

        private void LoadLastSessionPhotosToSidebarAndBind()
        {
            try
            {
                string basePath = Settings.Automation.AutoSavedStrokesLocation + @"\Auto Saved - Session";
                string pagesDir = System.IO.Path.Combine(basePath, "pages");
                if (!System.IO.Directory.Exists(pagesDir)) return;

                capturedPhotos.Clear();
                photoPageMapping.Clear();

                foreach (var dir in System.IO.Directory.GetDirectories(pagesDir))
                {
                    int.TryParse(System.IO.Path.GetFileName(dir), out int pageIndex);
                    string elementsPath = System.IO.Path.Combine(dir, "elements.xaml");
                    if (!System.IO.File.Exists(elementsPath)) continue;
                    try
                    {
                        using (var fs = new System.IO.FileStream(elementsPath, System.IO.FileMode.Open))
                        {
                            if (System.Windows.Markup.XamlReader.Load(fs) is System.Windows.Controls.InkCanvas loadedCanvas)
                            {
                                foreach (System.Windows.UIElement child in loadedCanvas.Children)
                                {
                                    if (child is System.Windows.Controls.Image image)
                                    {
                                        string candidate = null;
                                        string sourceFilePath = null;
                                        try
                                        {
                                            string tagPath = image.Tag as string;
                                            if (!string.IsNullOrEmpty(tagPath) && tagPath.StartsWith("File Dependency"))
                                            {
                                                candidate = System.IO.Path.Combine(dir, tagPath.Replace('/', '\\'));
                                            }
                                            else if (image.Source is System.Windows.Media.Imaging.BitmapImage bmi && bmi.UriSource != null)
                                            {
                                                candidate = bmi.UriSource.LocalPath;
                                                string tryLocal = System.IO.Path.Combine(dir, "File Dependency", System.IO.Path.GetFileName(candidate));
                                                if (System.IO.File.Exists(tryLocal)) candidate = tryLocal;
                                            }

                                            if (!string.IsNullOrEmpty(tagPath) && IsDocumentFilePath(StripChunkSuffix(tagPath)))
                                            {
                                                sourceFilePath = tagPath;
                                            }
                                        }
                                        catch { }

                                        if (!string.IsNullOrEmpty(candidate) && System.IO.File.Exists(candidate))
                                        {
                                            try
                                            {
                                                var bi = new System.Windows.Media.Imaging.BitmapImage();
                                                bi.BeginInit();
                                                bi.UriSource = new Uri(candidate, UriKind.Absolute);
                                                bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                                                bi.EndInit();
                                                bi.Freeze();
                                                var ci = sourceFilePath != null
                                                    ? new Ink_Canvas.Models.CapturedImage(bi, candidate, sourceFilePath)
                                                    : new Ink_Canvas.Models.CapturedImage(bi, candidate);

                                                bool exists = capturedPhotos.Any(p => (!string.IsNullOrEmpty(p.FilePath) && p.FilePath == candidate) || p.Timestamp == ci.Timestamp);
                                                if (!exists)
                                                {
                                                    capturedPhotos.Insert(0, ci);
                                                }
                                                if (!string.IsNullOrEmpty(ci.Timestamp))
                                                {
                                                    photoPageMapping[ci.Timestamp] = pageIndex;
                                                }
                                                // 文档照片：同时建立页码与文档来源的映射
                                                if (!string.IsNullOrEmpty(sourceFilePath))
                                                {
                                                    pageDocumentMapping[pageIndex] = sourceFilePath;
                                                }
                                            }
                                            catch { }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }

                UpdateCapturedPhotosDisplay();
                try { UpdatePhotoSelectionIndicators(); } catch { }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"加载上次会话照片并绑定失败: {ex.Message}");
            }
        }

        private void BtnVideoPresenter_Click(object sender, RoutedEventArgs e)
        {
            if (VideoPresenterSidebar.Visibility == Visibility.Visible)
            {
                VideoPresenterSidebar.Visibility = Visibility.Collapsed;
                // 注意：不再自动移除摄像头画面，让用户手动控制画面显示
                // 摄像头画面会继续显示在白板中，即使侧栏被隐藏
            }
            else
            {
                ShowVideoPresenterSidebar();
            }
        }

        private void BtnCloseVideoPresenter_Click(object sender, RoutedEventArgs e)
        {
            VideoPresenterSidebar.Visibility = Visibility.Collapsed;
            // 注意：不再自动移除摄像头画面，让用户手动控制画面显示
            // 摄像头画面会继续显示在白板中，即使侧栏被隐藏
        }

        private CameraDeviceManager cameraDeviceManager;
        private System.Windows.Controls.Image currentCameraImage;
        private Dictionary<int, System.Windows.Controls.Image> cameraFramesByPage = new Dictionary<int, System.Windows.Controls.Image>();
        private DispatcherTimer cameraFrameTimer;
        // 摄像头帧的可复用像素缓冲：替代原先「每帧 PNG 编码再解码」的取帧方式。
        // 稳态下每帧零分配，仅在分辨率或像素格式变化时重建缓冲与 WriteableBitmap。
        private readonly CameraFrameBuffer cameraFrameBuffer = new CameraFrameBuffer();
        // 上一帧尚未提交完成时置 true，用于在 UI 繁忙时丢弃中间帧，
        // 避免 Dispatcher 回调排队堆积并长期持有帧引用。
        private bool cameraFrameBusy;

        #region Photo Capture Functions

        private DateTime lastCaptureTime = DateTime.MinValue;
        private const int CAPTURE_COOLDOWN_MS = 1000; // 1秒冷却时间

        private void BtnCapturePhoto_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if ((DateTime.Now - lastCaptureTime).TotalMilliseconds < CAPTURE_COOLDOWN_MS)
                {
                    Console.WriteLine("拍照功能冷却中，请稍后再试");
                    return;
                }

                if (cameraDeviceManager == null)
                {
                    MessageBoxHelper.Show("摄像头设备管理器未初始化", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                var frame = cameraDeviceManager.GetFrameCopy();
                if (frame == null)
                {
                    MessageBoxHelper.Show("未获取到摄像头画面", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                lastCaptureTime = DateTime.Now;

                double rotationAngle = 0;
                if (currentCameraImage != null && currentCameraImage.RenderTransform is TransformGroup tg)
                {
                    foreach (var t in tg.Children)
                    {
                        if (t is RotateTransform rt)
                        {
                            rotationAngle += rt.Angle;
                        }
                    }
                }

                // 在后台线程中处理图像转换
                Task.Run(() =>
                {
                    try
                    {
                        using (frame)
                        {
                            if (rotationAngle != 0)
                            {
                                System.Drawing.RotateFlipType rotateFlipType = System.Drawing.RotateFlipType.RotateNoneFlipNone;
                                if (rotationAngle % 360 == 90 || rotationAngle % 360 == -270)
                                    rotateFlipType = System.Drawing.RotateFlipType.Rotate90FlipNone;
                                else if (rotationAngle % 360 == 180 || rotationAngle % 360 == -180)
                                    rotateFlipType = System.Drawing.RotateFlipType.Rotate180FlipNone;
                                else if (rotationAngle % 360 == 270 || rotationAngle % 360 == -90)
                                    rotateFlipType = System.Drawing.RotateFlipType.Rotate270FlipNone;
                                frame.RotateFlip(rotateFlipType);
                            }
                            Bitmap toSave = frame;
                            var bitmapImage = ConvertBitmapToBitmapImage(toSave);
                            if (!ReferenceEquals(toSave, frame))
                            {
                                toSave.Dispose();
                            }
                            if (bitmapImage != null)
                            {
                                Dispatcher.BeginInvoke(new Action(() =>
                                {
                                    AddCapturedPhoto(bitmapImage);
                                }));
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"拍照处理失败: {ex.Message}");
                    }
                });
            }
            catch (Exception ex)
            {
                MessageBoxHelper.Show($"拍照失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnRotateImage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var rotatableElements = GetRotatableElementsOnCurrentPage();
                
                if (rotatableElements.Count == 0)
                {
                    Console.WriteLine("当前页面没有可旋转的图像元素");
                    return;
                }

                // 如果有多个可旋转元素，优先旋转最近添加的或当前选中的
                UIElement elementToRotate = rotatableElements[rotatableElements.Count - 1]; // 默认旋转最后一个
                
                var selectedElements = InkCanvasElementsHelper.GetSelectedElements(inkCanvas);
                if (selectedElements.Count > 0)
                {
                    // 如果有选中的元素，优先旋转选中的第一个图像元素
                    var selectedImage = selectedElements.FirstOrDefault(el => el is System.Windows.Controls.Image || el is MediaElement);
                    if (selectedImage != null && rotatableElements.Contains(selectedImage))
                    {
                        elementToRotate = selectedImage;
                    }
                }
                
                RotateImageElement(elementToRotate, 90);
                
                Console.WriteLine($"图像已向右旋转90度，元素类型: {elementToRotate.GetType().Name}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"旋转图像失败: {ex.Message}");
            }
        }

        private void RotateImageElement(UIElement imageElement, double angle)
        {
            if (!(imageElement is FrameworkElement frameworkElement)) return;
            
            if (!(frameworkElement.RenderTransform is TransformGroup transformGroup))
            {
                transformGroup = new TransformGroup();
                frameworkElement.RenderTransform = transformGroup;
            }

            if (!ElementsInitialHistory.ContainsKey(frameworkElement.Name))
            {
                ElementsInitialHistory[frameworkElement.Name] = transformGroup.Clone();
            }

            // 计算元素的实际中心位置
            // 获取元素的边界框，考虑现有的变换
            var bounds = frameworkElement.TransformToVisual(inkCanvas).TransformBounds(new System.Windows.Rect(0, 0, frameworkElement.ActualWidth, frameworkElement.ActualHeight));
            double centerX = bounds.Left + bounds.Width / 2;
            double centerY = bounds.Top + bounds.Height / 2;

            var rotateTransform = new RotateTransform(angle, centerX, centerY);
            
            transformGroup.Children.Add(rotateTransform);

            // 记录变换历史（使用与MW_SelectionGestures.cs相同的方式）
            if (ElementsManipulationHistory == null)
            {
                ElementsManipulationHistory = new Dictionary<string, Tuple<object, TransformGroup>>();
            }
            
            ElementsManipulationHistory[frameworkElement.Name] =
                new Tuple<object, TransformGroup>(ElementsInitialHistory[frameworkElement.Name], transformGroup.Clone());
            
            timeMachine.CommitStrokeManipulationHistory(null, ElementsManipulationHistory);
        }

        private BitmapImage ConvertBitmapToBitmapImage(Bitmap bitmap)
        {
            try
            {
                using (var memory = new MemoryStream())
                {
                    bitmap.Save(memory, System.Drawing.Imaging.ImageFormat.Bmp);
                    memory.Position = 0;

                    var bitmapImage = new BitmapImage();
                    bitmapImage.BeginInit();
                    bitmapImage.StreamSource = memory;
                    bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
                    bitmapImage.EndInit();
                    bitmapImage.Freeze();

                    return bitmapImage;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"图像转换失败: {ex.Message}");
                return null;
            }
        }

        private void AddCapturedPhoto(BitmapImage image)
        {
            AddCapturedPhoto(image, null);
        }

        private void AddCapturedPhoto(BitmapImage image, string sourceFilePath)
        {
            try
            {
                string path = SaveBitmapImageToPhotoFile(image, sourceFilePath);
                var capturedImage = string.IsNullOrEmpty(path)
                    ? new CapturedImage(image)
                    : new CapturedImage(image, path, sourceFilePath);
                capturedPhotos.Insert(0, capturedImage);
                UpdateCapturedPhotosDisplay();

                // 照片已落盘，释放全尺寸大图以节省内存（缩略图与尺寸缓存保留，
                // 之后插入画板时由 CreateBitmapImageFromFileOrMemory 从磁盘重新加载）
                if (!capturedImage.IsVideo && !string.IsNullOrEmpty(path))
                {
                    capturedImage.ReleaseImageMemory();
                }

                // 拍照后不立即插入照片到白板，等待用户点击照片按钮后再插入
                Console.WriteLine($"照片已保存到相册，时间戳: {capturedImage.Timestamp}");
                Console.WriteLine("请点击照片按钮将照片插入白板");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"添加照片失败: {ex.Message}");
            }
        }

        private void AddCapturedPhotoInternal(BitmapImage image, string sourceFilePath)
        {
            // 文档照片：先写入/替换本地缓存（photo.png + photo.meta，与文档笔迹同文件夹），再进入照片列表
            // （分块照片的 sourceFilePath 形如「文档路径#块序号」，需剥离块序号后按文档识别）
            if (!string.IsNullOrEmpty(sourceFilePath) && IsDocumentFilePath(StripChunkSuffix(sourceFilePath)))
            {
                // 分块瓦片（路径带 #块序号）：不写入同名的 photo.png 缓存（避免互相覆盖），
                // 改为走普通文件保存路径，每张瓦片存为独立文件，由 CapturedImage.FilePath 分别引用。
                // 缓存仅用于无块序号的文档主照片（源文件路径本身即为文档路径）。
                if (sourceFilePath.Contains("#"))
                {
                    // 分块瓦片：除保存到照片列表外，同时写入文档级缓存（chunk_{N}.png + photo.meta），
                    // 记录文档修改信息，使下次打开可从硬盘直接加载，仅当文档被修改时才重新转换。
                    SaveDocumentChunkToCache(sourceFilePath, image);
                    AddCapturedPhoto(image, sourceFilePath);
                    return;
                }

                string cachedPath = SaveDocumentPhotoToCache(sourceFilePath, image);

                // 去重：同一 sourceFilePath 只保留一张照片（同名文档重新转换时更新图片与缓存路径）
                var existing = capturedPhotos.FirstOrDefault(p =>
                    !string.IsNullOrEmpty(p.SourceFilePath) &&
                    string.Equals(p.SourceFilePath, sourceFilePath, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.UpdateImage(image, cachedPath ?? existing.FilePath);
                    UpdateCapturedPhotosDisplay();
                    Console.WriteLine($"文档照片已存在，更新图片: {sourceFilePath}");
                    return;
                }

                if (!string.IsNullOrEmpty(cachedPath))
                {
                    var ci = new CapturedImage(image, cachedPath, sourceFilePath);
                    capturedPhotos.Insert(0, ci);
                    UpdateCapturedPhotosDisplay();
                    // 文档主照片已写入缓存，释放全尺寸大图以节省内存
                    if (!ci.IsVideo) ci.ReleaseImageMemory();
                    Console.WriteLine($"文档照片已缓存并加入照片列表: {sourceFilePath}");
                    return;
                }
            }
            AddCapturedPhoto(image, sourceFilePath);
        }

        private bool IsDocumentFilePath(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return false;
            string ext = System.IO.Path.GetExtension(filePath).ToLowerInvariant();
            return ext == ".docx" || ext == ".xls" || ext == ".xlsx" || ext == ".pdf";
        }

        private static string StripChunkSuffix(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return filePath;
            int idx = filePath.LastIndexOf('#');
            return idx >= 0 ? filePath.Substring(0, idx) : filePath;
        }

        /// <summary>解析文档分块照片的块序号（"文档路径#N" → N；无块序号返回 0）。</summary>
        private static int GetChunkIndex(string sourceFilePath)
        {
            if (string.IsNullOrEmpty(sourceFilePath)) return 0;
            int idx = sourceFilePath.LastIndexOf('#');
            if (idx < 0 || idx == sourceFilePath.Length - 1) return 0;
            if (int.TryParse(sourceFilePath.Substring(idx + 1), out int n)) return n;
            return 0;
        }

        /// <summary>
        /// 清洗 XAML 文本中重复的 photo_ 元素名称，为后续同名元素附加自增序号，保证名称唯一。
        /// 旧版保存文件可能因同毫秒多瓦片而含重复名称，整体 XamlReader.Load 会因此抛
        /// 「不能在此范围中注册重复的名称」异常。此方法仅作用于 photo_ 前缀的名称，
        /// 不影响其它元素（如视频 MediaElement 的命名）。
        /// </summary>
        private static string SanitizeDuplicatePhotoNames(string xaml)
        {
            if (string.IsNullOrEmpty(xaml)) return xaml;

            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            var pattern = new System.Text.RegularExpressions.Regex(
                "(Name=\\\"photo_[0-9]{8}_[0-9]{2}_[0-9]{2}_[0-9]{2}_[0-9]{3}\\\")");

            return pattern.Replace(xaml, m =>
            {
                string name = m.Groups[1].Value;
                if (seen.TryGetValue(name, out int count))
                {
                    seen[name] = count + 1;
                    // 追加自增序号，形式如 photo_..._222_1、photo_..._222_2 等
                    string baseName = name.Substring(0, name.Length - 1); // 去掉尾引号
                    return baseName + "_" + (count + 1) + "\"";
                }
                seen[name] = 0;
                return m.Value;
            });
        }

        /// <summary>
        /// 获取同一文档的所有分块照片，按块序号升序排列。
        /// 分块照片来源标识为「文档路径#块序号」，据此归并同一文档。
        /// </summary>
        private List<CapturedImage> GetDocumentTiles(string docPath)
        {
            if (string.IsNullOrEmpty(docPath)) return new List<CapturedImage>();
            return capturedPhotos
                .Where(p => !string.IsNullOrEmpty(p.SourceFilePath) &&
                            string.Equals(StripChunkSuffix(p.SourceFilePath), docPath, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => GetChunkIndex(p.SourceFilePath))
                .ToList();
        }

        private bool ReinsertDocumentPhotosFromMemory(int pageIndex)
        {
            try
            {
                if (!pageDocumentMapping.TryGetValue(pageIndex, out string sourceFilePath) ||
                    string.IsNullOrEmpty(sourceFilePath))
                {
                    LogHelper.WriteLogToFile($"[诊断] 内存重建失败：页 {pageIndex} 无文档映射", LogHelper.LogType.Trace);
                    return false;
                }
                string docPath = StripChunkSuffix(sourceFilePath);
                if (string.IsNullOrEmpty(docPath) || !IsDocumentFilePath(docPath))
                {
                    LogHelper.WriteLogToFile($"[诊断] 内存重建失败：页 {pageIndex} 文档无效 {docPath}", LogHelper.LogType.Trace);
                    return false;
                }

                var tiles = GetDocumentTiles(docPath);
                if (tiles.Count == 0)
                {
                    LogHelper.WriteLogToFile($"[诊断] 内存重建失败：页 {pageIndex} 文档 {docPath} 无内存瓦片 (capturedPhotos={capturedPhotos.Count})", LogHelper.LogType.Trace);
                    return false;
                }

                // 按瓦片总高度铺开展示：以最大瓦片宽度为基准水平居中，顶部对齐
                int maxW = tiles.Max(t => t.PixelWidth);
                double canvasWidth = inkCanvas.ActualWidth;
                if (canvasWidth <= 0) canvasWidth = SystemParameters.PrimaryScreenWidth;
                double left = Math.Round(Math.Max(0, (canvasWidth - maxW) / 2.0));
                double top = 0;

                System.Windows.Controls.Image firstTileImg = null;
                for (int ti = 0; ti < tiles.Count; ti++)
                {
                    var tile = tiles[ti];
                    var tileImg = new System.Windows.Controls.Image
                    {
                        Source = CreateBitmapImageFromFileOrMemory(tile),
                        Width = tile.PixelWidth,
                        Height = tile.PixelHeight,
                        Name = GeneratePhotoName(),
                        Tag = tile.SourceFilePath,
                        SnapsToDevicePixels = true,
                        UseLayoutRounding = true
                    };
                    System.Windows.Media.RenderOptions.SetBitmapScalingMode(tileImg, System.Windows.Media.BitmapScalingMode.HighQuality);
                    InkCanvas.SetLeft(tileImg, left);
                    InkCanvas.SetTop(tileImg, Math.Round(top));
                    inkCanvas.Children.Add(tileImg);
                    if (firstTileImg == null) firstTileImg = tileImg;
                    photoPageMapping[tile.Timestamp] = pageIndex;
                    top += tile.PixelHeight;
                }

                currentPhotoImage = firstTileImg;
                // 与 XAML 恢复路径保持一致：按当前画布宽度统一重算瓦片位置
                RecenterDocumentTilesOnCanvas(sourceFilePath);
                Console.WriteLine($"从内存照片重建文档瓦片完成: {tiles.Count} 张, 文档: {docPath}, 总高度: {Math.Round(top)}px");
                return true;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"从内存照片重建文档瓦片失败: {ex.Message}", Helpers.LogHelper.LogType.Error);
                return false;
            }
        }

        /// <summary>
        /// 换页/重进白板时，从内存照片列表重建文档页瓦片的带异常保护包装。
        /// 返回是否成功重建了照片。
        /// </summary>
        private bool ReinsertDocumentPhotosFromMemorySafe(int pageIndex)
        {
            try
            {
                return ReinsertDocumentPhotosFromMemory(pageIndex);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"从内存重建文档瓦片（安全包装）失败: {ex.Message}", Helpers.LogHelper.LogType.Error);
                return false;
            }
        }

        /// <summary>判断当前画布上是否已存在指定文档的任意瓦片照片元素。</summary>
        private bool HasDocumentTilesOnCurrentPage(string docPath)
        {
            if (inkCanvas == null || string.IsNullOrEmpty(docPath)) return false;
            foreach (var child in inkCanvas.Children)
            {
                if (child is System.Windows.Controls.Image img && img.Tag is string tag && !string.IsNullOrEmpty(tag))
                {
                    if (string.Equals(StripChunkSuffix(tag), docPath, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 更新照片列表中对应 sourceFilePath 的文档照片。不存在则新增。
        /// </summary>
        private void UpdateCapturedPhotoInternal(string sourceFilePath, BitmapImage newImage)
        {
            try
            {
                if (string.IsNullOrEmpty(sourceFilePath) || newImage == null) return;

                var existing = capturedPhotos.FirstOrDefault(p =>
                    !string.IsNullOrEmpty(p.SourceFilePath) &&
                    string.Equals(p.SourceFilePath, sourceFilePath, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    // 刷新时同步保存新图片并更新文件路径，避免后续加载到过期的旧照片文件
                    // 文档照片写入专属缓存（替换原 photo.png 并刷新 meta 修改记录）
                    string newPath = IsDocumentFilePath(StripChunkSuffix(sourceFilePath))
                        ? SaveDocumentPhotoToCache(sourceFilePath, newImage)
                        : SaveBitmapImageToPhotoFile(newImage, sourceFilePath);
                    existing.UpdateImage(newImage, newPath);
                    UpdateCapturedPhotosDisplay();
                    Console.WriteLine($"已更新文档照片: {sourceFilePath}");
                }
                else
                {
                    AddCapturedPhoto(newImage, sourceFilePath);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"UpdateCapturedPhoto 失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 替换画板上对应 sourceFilePath 的文档图片源，保留 Left/Top 位置、宽度及其他内容不变。
        /// </summary>
        private bool ReplaceDocumentImageOnCanvasInternal(string sourceFilePath, BitmapImage newImage)
        {
            try
            {
                if (string.IsNullOrEmpty(sourceFilePath) || newImage == null) return false;

                bool replaced = false;
                foreach (UIElement child in inkCanvas.Children)
                {
                    if (child is System.Windows.Controls.Image img &&
                        img.Tag is string tag &&
                        string.Equals(tag, sourceFilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        double oldWidth = img.Width;
                        double oldLeft = InkCanvas.GetLeft(img);
                        double oldTop = InkCanvas.GetTop(img);

                        img.Source = newImage;

                        // 保持原宽度不变，按新图片宽高比调整高度；保留 Left/Top。
                        // 尺寸取整到像素，避免子像素模糊。
                        if (oldWidth > 0 && newImage.PixelWidth > 0)
                        {
                            img.Width = Math.Round(oldWidth);
                            img.Height = Math.Round(oldWidth * newImage.PixelHeight / newImage.PixelWidth);
                        }
                        else
                        {
                            img.Width = newImage.PixelWidth;
                            img.Height = newImage.PixelHeight;
                        }

                        InkCanvas.SetLeft(img, Math.Round(oldLeft));
                        InkCanvas.SetTop(img, Math.Round(oldTop));

                        replaced = true;
                    }
                }

                if (replaced)
                {
                    Console.WriteLine($"已替换画板文档图片: {sourceFilePath}");
                    // 若当前页面正是该文档页，立即更新保存文件中的图片
                    int currentPage = GetCurrentPageIndex();
                    if (pageDocumentMapping.TryGetValue(currentPage, out string mappedPath) &&
                        string.Equals(mappedPath, sourceFilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        SaveDocumentPageIfNeeded(currentPage);
                    }
                }
                return replaced;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ReplaceDocumentImageOnCanvas 失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 对文档页笔迹/元素的变更进行防抖自动保存。
        /// </summary>
        private void ScheduleDocumentPageSave(int pageIndex)
        {
            _pendingDocumentSavePageIndex = pageIndex;
            if (_documentPageSaveTimer == null)
            {
                _documentPageSaveTimer = new Timer(_ =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        int page = _pendingDocumentSavePageIndex;
                        if (page >= 0)
                        {
                            _pendingDocumentSavePageIndex = -1;
                            SaveDocumentPageIfNeeded(page); // 取快照时最新页优先，防止把后一页的内容写入旧页。
                        }
                    });
                }, null, Timeout.Infinite, Timeout.Infinite);
            }
            _documentPageSaveTimer.Change(1500, Timeout.Infinite);
        }

        private void SaveDocumentPageIfNeeded(int pageIndex, bool sync = false)
        {
            try
            {
                // 该页已被显式保存，取消防抖队列中针对该页的待保存项，
                // 避免翻页后防抖触发时把新页内容误写入旧文档的保存文件
                if (_pendingDocumentSavePageIndex == pageIndex) _pendingDocumentSavePageIndex = -1;

                if (!pageDocumentMapping.TryGetValue(pageIndex, out string sourceFilePath) ||
                    string.IsNullOrEmpty(sourceFilePath) ||
                    !IsDocumentFilePath(StripChunkSuffix(sourceFilePath)))
                {
                    _cachedDocumentElements = null; // 文档页退出到普通批注时不再保留大页快照。
                    return;
                }

                string folderPath = GetDocumentPageFolderPath(sourceFilePath);
                if (string.IsNullOrEmpty(folderPath)) return;

                if (!Directory.Exists(folderPath))
                    Directory.CreateDirectory(folderPath);
                // 切换页面前读取的旧页快照在离开文档映射后失效。
                if (!sync && pageIndex != CurrentWhiteboardIndex) { _cachedDocumentElements = null; return; }

                string baseFilePath = System.IO.Path.Combine(folderPath, pageIndex.ToString("0000"));
                string strokesFilePath = baseFilePath + ".icstk";
                string elementsFilePath = baseFilePath + ".xaml";

                // 清理同文档下其他页码的旧保存文件，避免页码变化后恢复到过期的旧笔迹
                try
                {
                    foreach (var f in Directory.GetFiles(folderPath, "*.icstk"))
                    {
                        if (!string.Equals(f, strokesFilePath, StringComparison.OrdinalIgnoreCase))
                            File.Delete(f);
                    }
                    foreach (var f in Directory.GetFiles(folderPath, "*.xaml"))
                    {
                        if (!string.Equals(f, elementsFilePath, StringComparison.OrdinalIgnoreCase))
                            File.Delete(f);
                    }
                }
                catch { }

                // 序列化墨迹（与 PPT 的 .icstk 格式一致，均为 ISF 字节流）
                byte[] strokesBytes;
                using (var ms = new System.IO.MemoryStream())
                {
                    inkCanvas.Strokes.Save(ms);
                    strokesBytes = ms.ToArray();
                }

                // 文档瓦片页的控件属性没变时无需克隆整棵元素树；元素签名与快照写入时的值绑定。
                // 任何非冻结瓦片/额外控件/内存位图都走原序列化，不推断插件或活跃媒体。
                string elementsXaml;
                string elementsFingerprint;
                string elementsFingerprintAfter;
                var serializableCanvas = default(InkCanvas);
                bool candidate = DocumentElementsFingerprint.TryCompute(inkCanvas, out elementsFingerprint);
                var cached = _cachedDocumentElements;
                bool reusedCache = candidate && cached != null && cached.Xaml != null
                    && string.Equals(cached.Folder, folderPath, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(cached.SourcePath, sourceFilePath, StringComparison.Ordinal)
                    && cached.Page == pageIndex && string.Equals(cached.FingerprintAfter, elementsFingerprint, StringComparison.Ordinal);
                if (reusedCache)
                {
                    elementsXaml = cached.Xaml; elementsFingerprintAfter = elementsFingerprint;
                    _documentElementsCacheHits++;
                }
                else
                {
                    _documentElementsCacheMisses++;
                    _cachedDocumentElements = null; // 不保留旧世代，候选不连续时尽快释放快照。
                    serializableCanvas = CreateSerializableCanvasForSnapshot();
                    using (var msXaml = new System.IO.MemoryStream())
                    {
                        XamlWriter.Save(serializableCanvas, msXaml);
                        elementsXaml = System.Text.Encoding.UTF8.GetString(msXaml.ToArray());
                    }
                    elementsFingerprintAfter = null;
                    // 重算指纹，只要序列化期间当前 UI 值发生变化就不缓存半更新值。
                    if (candidate && DocumentElementsFingerprint.TryCompute(inkCanvas, out elementsFingerprintAfter)
                        && string.Equals(elementsFingerprint, elementsFingerprintAfter, StringComparison.Ordinal)
                        && elementsXaml != null && !elementsXaml.Contains("BitmapSource") && !elementsXaml.Contains("StreamSource"))
                    {
                        _cachedDocumentElements = new DocumentElementsCacheEntry
                        {
                            Fingerprint = elementsFingerprint, FingerprintAfter = elementsFingerprintAfter,
                            Xaml = elementsXaml, Folder = folderPath, Page = pageIndex, SourcePath = sourceFilePath
                        };
                    }
                }
                // 非候选页及候选首次生成时，要正常收集原文件依赖。命中的缓存仅有冻结 URI 瓦片，
                // 不再克隆第二棵控件树；未命中时用刚创建保存的 clone，不重复做 XAML 序列化。
                System.Collections.Generic.List<string> dependencyFiles = new System.Collections.Generic.List<string>();
                if (!reusedCache)
                    dependencyFiles = CollectDocumentPageDependencyFiles(serializableCanvas);

                // 后台线程仅做磁盘写入（含依赖文件拷贝），不再访问任何 UI 对象。
                // sync=true（软件退出时）改为同步写盘，确保进程终止前文件已完整落盘，
                // 避免退出时后台写盘任务尚未完成导致 .icstk/.xaml 丢失或半写。
                if (sync)
                {
                    SaveDocumentPageDataSync(strokesBytes, elementsXaml, folderPath, strokesFilePath, elementsFilePath, dependencyFiles);
                }
                else
                {
                    SaveDocumentPageDataAsync(strokesBytes, elementsXaml, folderPath, strokesFilePath, elementsFilePath, dependencyFiles);
                }

                if (reusedCache)
                    LogHelper.WriteLogToFile($"文档页已自动保存: {strokesFilePath}（笔迹 {inkCanvas.Strokes.Count}，元素 {inkCanvas.Children.Count}；元素快照命中 {_documentElementsCacheHits} 次 / 重算 {_documentElementsCacheMisses} 次）", LogHelper.LogType.Trace);
                else LogHelper.WriteLogToFile($"文档页已自动保存: {strokesFilePath}（笔迹 {inkCanvas.Strokes.Count}，元素 {inkCanvas.Children.Count}）", LogHelper.LogType.Trace);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"保存文档页内容失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>
        /// 在后台线程将已序列化的墨迹字节与 XAML 文本原子写入磁盘。
        /// 序列化的工作（StrokeCollection.Save / XamlWriter.Save）必须在 UI 线程完成
        /// （InkCanvas 及其子元素为 DispatcherObject，不能跨线程访问），
        /// 本方法仅负责纯磁盘 IO，不再触碰任何 UI 对象，避免跨线程异常与「流已关闭」异常。
        /// </summary>
        private void SaveDocumentPageDataAsync(
            byte[] strokesBytes, string elementsXaml, string folderPath,
            string strokesFilePath, string elementsFilePath, System.Collections.Generic.List<string> dependencyFiles)
        {
            var task = System.Threading.Tasks.Task.Run(() =>
                SaveDocumentPageDataSync(strokesBytes, elementsXaml, folderPath, strokesFilePath, elementsFilePath, dependencyFiles));
            // 跟踪后台写盘任务，退出时等待全部完成，防止进程终止时写盘被中断导致数据丢失
            lock (_pendingSaveTasksLock) { _pendingSaveTasks.Add(task); }
            task.ContinueWith(t =>
            {
                lock (_pendingSaveTasksLock) { _pendingSaveTasks.Remove(t); }
            }, TaskContinuationOptions.ExecuteSynchronously);
        }

        /// <summary>
        /// 等待所有进行中的文档页后台写盘任务完成（软件退出前调用）。
        /// </summary>
        private void WaitForPendingDocumentSaves()
        {
            System.Threading.Tasks.Task[] tasks;
            lock (_pendingSaveTasksLock) { tasks = _pendingSaveTasks.ToArray(); }
            if (tasks.Length == 0) return;
            try
            {
                System.Threading.Tasks.Task.WaitAll(tasks, 3000);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"等待文档页保存任务完成超时/异常: {ex.Message}", LogHelper.LogType.Trace);
            }
        }

        /// <summary>
        /// 跟踪一个 .icart 后台写盘任务（完成即自动移出列表）。
        /// </summary>
        private void TrackPendingStrokeSave(System.Threading.Tasks.Task task)
        {
            if (task == null) return;
            lock (_pendingStrokeSaveTasksLock)
            {
                _pendingStrokeSaveTasks.Add(task);
                _pendingStrokeSaveTasks.RemoveAll(t => t.IsCompleted);
            }
            task.ContinueWith(t =>
            {
                lock (_pendingStrokeSaveTasksLock) { _pendingStrokeSaveTasks.Remove(t); }
            }, TaskContinuationOptions.ExecuteSynchronously);
        }

        /// <summary>
        /// 等待所有进行中的 .icart 后台写盘任务完成（软件退出前调用）。
        /// </summary>
        private void WaitForPendingStrokeSaves()
        {
            System.Threading.Tasks.Task[] tasks;
            lock (_pendingStrokeSaveTasksLock) { tasks = _pendingStrokeSaveTasks.ToArray(); }
            if (tasks.Length == 0) return;
            try
            {
                System.Threading.Tasks.Task.WaitAll(tasks, 3000);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"等待墨迹保存任务完成超时/异常: {ex.Message}", LogHelper.LogType.Trace);
            }
        }

        /// <summary>
        /// 将已序列化的墨迹字节与 XAML 文本原子写入磁盘（纯磁盘 IO，不访问任何 UI 对象）。
        /// 供异步（后台线程）与同步（软件退出时）两种方式复用。
        /// </summary>
        private void SaveDocumentPageDataSync(
            byte[] strokesBytes, string elementsXaml, string folderPath,
            string strokesFilePath, string elementsFilePath, System.Collections.Generic.List<string> dependencyFiles)
        {
            try
            {
                // 原子写入墨迹：先写 .tmp，Flush 落盘后替换正式文件，
                // 避免进程中途退出导致 .icstk 截断
                if (strokesBytes != null && strokesBytes.Length > 0)
                {
                    string tmpStrokesPath = strokesFilePath + ".tmp";
                    using (var fs = new FileStream(tmpStrokesPath, FileMode.Create, FileAccess.Write))
                    {
                        fs.Write(strokesBytes, 0, strokesBytes.Length);
                        fs.Flush(true);
                    }
                    if (File.Exists(strokesFilePath)) File.Delete(strokesFilePath);
                    File.Move(tmpStrokesPath, strokesFilePath);
                }

                // 原子写入元素 XAML：同样先写 .tmp 再替换
                if (!string.IsNullOrEmpty(elementsXaml))
                {
                    string tmpFilePath = elementsFilePath + ".tmp";
                    using (var fs = new FileStream(tmpFilePath, FileMode.Create, FileAccess.Write))
                    using (var sw = new StreamWriter(fs, System.Text.Encoding.UTF8))
                    {
                        sw.Write(elementsXaml);
                        sw.Flush();
                        fs.Flush(true);
                    }
                    if (File.Exists(elementsFilePath)) File.Delete(elementsFilePath);
                    File.Move(tmpFilePath, elementsFilePath);
                }

                // 依赖文件（图像/媒体源）复制到 File Dependency 子文件夹。
                // 文档分块照片已在 CollectDocumentPageDependencyFiles 中剔除（其源即持久化缓存文件）。
                if (dependencyFiles != null && dependencyFiles.Count > 0)
                {
                    string dependencyFolder = System.IO.Path.Combine(folderPath, "File Dependency");
                    if (!Directory.Exists(dependencyFolder))
                        Directory.CreateDirectory(dependencyFolder);
                    foreach (var src in dependencyFiles)
                    {
                        try
                        {
                            if (File.Exists(src))
                            {
                                string destPath = System.IO.Path.Combine(dependencyFolder, System.IO.Path.GetFileName(src));
                                File.Copy(src, destPath, true);
                            }
                        }
                        catch (Exception copyEx)
                        {
                            LogHelper.WriteLogToFile($"复制依赖文件失败 [{src}]: {copyEx.Message}", LogHelper.LogType.Error);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"保存文档页失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>
        /// 在 UI 线程收集需要复制到 File Dependency 子文件夹的依赖文件（图像/媒体源路径）。
        /// 仅收集路径字符串，不执行磁盘 IO，因此可在 UI 线程安全调用。
        /// 关键：剔除「文档分块照片」——其源已经是持久化的缓存文件（photo.png / chunk_*.png），
        /// 保存的 .xaml 直接引用该缓存路径，无需复制整张长图（避免卡顿与重复存储）。
        /// </summary>
        private System.Collections.Generic.List<string> CollectDocumentPageDependencyFiles(InkCanvas serializableCanvas)
        {
            var list = new System.Collections.Generic.List<string>();
            try
            {
                foreach (UIElement element in serializableCanvas.Children)
                {
                    if (element is System.Windows.Controls.Image image && image.Source is BitmapImage bitmapImage && bitmapImage.UriSource != null)
                    {
                        string tag = image.Tag as string;
                        // 文档分块照片（Tag 形如「文档路径#块序号」）：源已持久化，跳过拷贝
                        if (!string.IsNullOrEmpty(tag) && IsDocumentFilePath(StripChunkSuffix(tag)))
                            continue;
                        try { list.Add(bitmapImage.UriSource.LocalPath); } catch { }
                    }
                    else if (element is MediaElement mediaElement && mediaElement.Source != null)
                    {
                        try { list.Add(mediaElement.Source.LocalPath); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"收集文档页依赖文件失败: {ex.Message}", LogHelper.LogType.Error);
            }
            return list;
        }

        private string FindDocumentPageBasePath(string folderPath, int pageIndex)
        {
            if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath))
                return null;

            string basePath = System.IO.Path.Combine(folderPath, pageIndex.ToString("0000"));
            if (File.Exists(basePath + ".icstk") || File.Exists(basePath + ".xaml"))
                return basePath;

            // 2. 回退：搜索文件夹内任意页文件
            try
            {
                foreach (var f in Directory.GetFiles(folderPath, "*.icstk"))
                {
                    return System.IO.Path.Combine(folderPath, System.IO.Path.GetFileNameWithoutExtension(f));
                }
                foreach (var f in Directory.GetFiles(folderPath, "*.xaml"))
                {
                    return System.IO.Path.Combine(folderPath, System.IO.Path.GetFileNameWithoutExtension(f));
                }
            }
            catch { }
            return null;
        }

        private bool RestoreDocumentPageIfSavedInternal(string sourceFilePath)
        {
            try
            {
                if (string.IsNullOrEmpty(sourceFilePath))
                    return false;

                string folderPath = GetDocumentPageFolderPath(sourceFilePath);
                if (string.IsNullOrEmpty(folderPath)) return false;

                int pageIndex = GetCurrentPageIndex();
                // 页码可能因重启变化，回退搜索文件夹内任意页文件
                string basePathName = FindDocumentPageBasePath(folderPath, pageIndex);
                if (basePathName == null)
                    return false;

                pageDocumentMapping[pageIndex] = sourceFilePath;
                // 清空当前页已有内容，然后从文件恢复（与 PPT 检测到已有墨迹后加载的行为一致）
                RestoreDocumentPageIfAvailable(pageIndex);

                // 若照片列表中没有该文档的照片，从画布上恢复的图片中提取并添加到侧栏
                if (!capturedPhotos.Any(p =>
                    !string.IsNullOrEmpty(p.SourceFilePath) &&
                    string.Equals(p.SourceFilePath, sourceFilePath, StringComparison.OrdinalIgnoreCase)))
                {
                    TryRestorePhotoToSidebarFromCanvas(sourceFilePath);
                }
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"RestoreDocumentPageIfSaved 失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 从当前画布上查找 Tag 匹配 sourceFilePath 的文档图片，将其添加到照片侧栏。
        /// 用于照片列表被清空但画布已从文件恢复的场景。
        /// </summary>
        private void TryRestorePhotoToSidebarFromCanvas(string sourceFilePath)
        {
            try
            {
                if (string.IsNullOrEmpty(sourceFilePath)) return;
                foreach (UIElement child in inkCanvas.Children)
                {
                    if (child is System.Windows.Controls.Image img &&
                        img.Tag is string tag &&
                        string.Equals(tag, sourceFilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        if (img.Source is BitmapSource bs)
                        {
                            // 转为 BitmapImage 并添加到侧栏
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(bs));
                            using (var ms = new MemoryStream())
                            {
                                encoder.Save(ms);
                                ms.Position = 0;
                                var bi = new BitmapImage();
                                bi.BeginInit();
                                bi.CacheOption = BitmapCacheOption.OnLoad;
                                bi.StreamSource = ms;
                                bi.EndInit();
                                bi.Freeze();
                                AddCapturedPhoto(bi, sourceFilePath);
                            }
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"从画布恢复照片到侧栏失败: {ex.Message}");
            }
        }

        private bool RestoreDocumentPageIfAvailable(int pageIndex)
        {
            try
            {
                if (!pageDocumentMapping.TryGetValue(pageIndex, out string sourceFilePath) ||
                    string.IsNullOrEmpty(sourceFilePath))
                {
                    LogHelper.WriteLogToFile($"[诊断] 文档页恢复：页 {pageIndex} 无文档映射，跳过", LogHelper.LogType.Trace);
                    return false;
                }

                string folderPath = GetDocumentPageFolderPath(sourceFilePath);
                if (string.IsNullOrEmpty(folderPath)) return false;

                // 页码可能因重启变化，回退搜索文件夹内任意页文件
                string baseFilePath = FindDocumentPageBasePath(folderPath, pageIndex);
                if (baseFilePath == null)
                {
                    LogHelper.WriteLogToFile($"[诊断] 文档页恢复：页 {pageIndex} 文件夹 {folderPath} 找不到页文件", LogHelper.LogType.Trace);
                    return false;
                }

                string strokesFilePath = baseFilePath + ".icstk";
                string elementsFilePath = baseFilePath + ".xaml";

                // 换页/重进时，SaveDocumentPageIfNeeded 是异步后台写盘，可能还未完成。
                // 等待 .xaml/.icstk 正式文件出现且对应 .tmp 消失（写盘完成），
                // 避免读到半写的旧文件或误判“磁盘恢复失败”而走内存重建。
                // 退出白板后立即重进时，等待能给后台写盘留出完成时间，保证走完整的 XAML 恢复路径。
                bool hasStrokes = false;
                bool hasElements = false;
                DateTime saveDeadline = DateTime.UtcNow.AddMilliseconds(1500);
                while (DateTime.UtcNow < saveDeadline)
                {
                    hasStrokes = File.Exists(strokesFilePath);
                    hasElements = File.Exists(elementsFilePath);
                    bool strokesReady = hasStrokes && !File.Exists(strokesFilePath + ".tmp");
                    bool elementsReady = hasElements && !File.Exists(elementsFilePath + ".tmp");
                    // 两个文件都就绪（或题图文件已就绪）即视为保存完成
                    if (elementsReady && strokesReady) break;
                    if (hasStrokes || hasElements) break; // 已有文件，不再等待
                    System.Threading.Thread.Sleep(60);
                }
                if (!hasStrokes && !hasElements) return false;

                // 先加载到临时对象，全部成功后再替换画布。
                // 避免加载中途失败时已插入的照片被清空、随后空内容又覆盖保存文件。
                StrokeCollection loadedStrokes = null;
                var loadedElements = new List<UIElement>();

                if (hasStrokes)
                {
                    using (var fs = new FileStream(strokesFilePath, FileMode.Open, FileAccess.Read))
                    {
                        loadedStrokes = new StrokeCollection(fs);
                    }
                }

                if (hasElements)
                {
                    string xamlText;
                    using (var fs = new FileStream(elementsFilePath, FileMode.Open, FileAccess.Read))
                    using (var sr = new StreamReader(fs))
                    {
                        xamlText = sr.ReadToEnd();
                    }

                    // 旧版保存文件可能因同毫秒多瓦片而含重复的 photo_ 名称，
                    // 整体加载会因「在此范围中注册重复的名称」抛异常，
                    // 先在文本层面为每个 photo_ 名称附加自增序号，保证唯一后再解析。
                    xamlText = SanitizeDuplicatePhotoNames(xamlText);

                    InkCanvas loadedCanvas = null;
                    try
                    {
                        using (var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xamlText)))
                        {
                            loadedCanvas = XamlReader.Load(ms) as InkCanvas;
                        }
                    }
                    catch (Exception topEx)
                    {
                        LogHelper.WriteLogToFile($"恢复文档页整体加载失败: {topEx.Message}", LogHelper.LogType.Warning);
                        // 整体解析失败说明 XAML 文件损坏（如后台写入时进程退出导致被截断）。
                        // 不直接删除原文件，改为将损坏文件移动或另存为 .corrupt 以便后续人工分析与恢复，防止数据丢失。
                        try
                        {
                            string corruptPath = elementsFilePath + ".corrupt";
                            if (File.Exists(elementsFilePath))
                            {
                                try
                                {
                                    File.Move(elementsFilePath, corruptPath);
                                    LogHelper.WriteLogToFile($"已移动损坏的文档页元素文件到: {corruptPath}", LogHelper.LogType.Warning);
                                }
                                catch
                                {
                                    // 如果无法移动，尝试以读取到的文本保存为 .corrupt，然后删除原文件以避免重复报错
                                    File.WriteAllText(corruptPath, xamlText ?? string.Empty, System.Text.Encoding.UTF8);
                                    LogHelper.WriteLogToFile($"无法移动文件，已将 XAML 内容另存为: {corruptPath}", LogHelper.LogType.Warning);
                                    try { File.Delete(elementsFilePath); } catch { }
                                }
                            }
                            else
                            {
                                File.WriteAllText(corruptPath, xamlText ?? string.Empty, System.Text.Encoding.UTF8);
                                LogHelper.WriteLogToFile($"已将损坏的 XAML 内容保存为: {corruptPath}", LogHelper.LogType.Warning);
                            }
                        }
                        catch (Exception ex2)
                        {
                            LogHelper.WriteLogToFile($"处理损坏文档页文件时出错: {ex2.Message}", LogHelper.LogType.Warning);
                        }
                    }

                    if (loadedCanvas != null)
                    {
                        foreach (UIElement child in loadedCanvas.Children)
                        {
                            try
                            {
                                var xaml = XamlWriter.Save(child);
                                UIElement clonedChild = (UIElement)XamlReader.Parse(xaml);
                                if (clonedChild is System.Windows.Controls.Image image)
                                {
                                    FixLoadedImageSource(image, folderPath);
                                    // 兜底：文档照片图片源失效时，强制使用缓存的 photo.png
                                    if (image.Name != null && image.Name.StartsWith("photo_") &&
                                        !HasValidImageSource(image) && IsDocumentFilePath(StripChunkSuffix(sourceFilePath)))
                                    {
                                        TrySetImageSourceFromDocumentCache(image, sourceFilePath);
                                    }
                                }
                                if (clonedChild is MediaElement mediaElement)
                                {
                                    mediaElement.LoadedBehavior = MediaState.Manual;
                                    mediaElement.UnloadedBehavior = MediaState.Manual;
                                    mediaElement.Loaded += (_, __) => { mediaElement.Play(); };
                                }
                                loadedElements.Add(clonedChild);
                            }
                            catch (Exception childEx)
                            {
                                LogHelper.WriteLogToFile($"恢复文档页子元素失败: {childEx.Message}", LogHelper.LogType.Warning);
                            }
                        }
                    }
                }

                // 文档页必须包含照片：若恢复内容中没有照片元素（保存文件为空/损坏），
                // 用缓存的 photo.png 重建居中的照片元素，保证文档页一定能显示照片
                bool hasPhotoElement = false;
                foreach (var el in loadedElements)
                {
                    if (el is System.Windows.Controls.Image img && img.Name != null && img.Name.StartsWith("photo_"))
                    {
                        hasPhotoElement = true;
                        break;
                    }
                }
                if (!hasPhotoElement && IsDocumentFilePath(StripChunkSuffix(sourceFilePath)))
                {
                    string docPathForRebuild = StripChunkSuffix(sourceFilePath);
                    // 多块瓦片长图：必须展开所有瓦片，单张 CreateDocumentPhotoImageElement 只能构造一张，
                    // 会导致其他瓦片丢失（表现为“照片消失”）。这里复用瓦片插入逻辑展开所有瓦片。
                    var tilesForRebuild = GetDocumentTiles(docPathForRebuild);
                    if (tilesForRebuild.Count > 1)
                    {
                        int maxW = tilesForRebuild.Max(t => t.PixelWidth);
                        double canvasWidth = inkCanvas.ActualWidth;
                        if (canvasWidth <= 0) canvasWidth = SystemParameters.PrimaryScreenWidth;
                        double left = Math.Round(Math.Max(0, (canvasWidth - maxW) / 2.0));
                        double top = 0;
                        foreach (var tile in tilesForRebuild)
                        {
                            var tileImg = new System.Windows.Controls.Image
                            {
                                Source = CreateBitmapImageFromFileOrMemory(tile),
                                Width = tile.PixelWidth,
                                Height = tile.PixelHeight,
                                Name = GeneratePhotoName(),
                                Tag = tile.SourceFilePath,
                                SnapsToDevicePixels = true,
                                UseLayoutRounding = true
                            };
                            System.Windows.Media.RenderOptions.SetBitmapScalingMode(tileImg, System.Windows.Media.BitmapScalingMode.HighQuality);
                            InkCanvas.SetLeft(tileImg, left);
                            InkCanvas.SetTop(tileImg, Math.Round(top));
                            loadedElements.Add(tileImg);
                            top += tile.PixelHeight;
                        }
                        LogHelper.WriteLogToFile($"文档页保存内容缺少照片元素，已从内存瓦片重建 {tilesForRebuild.Count} 张瓦片: {docPathForRebuild}", LogHelper.LogType.Trace);
                    }
                    else
                    {
                        var rebuilt = CreateDocumentPhotoImageElement(sourceFilePath);
                        if (rebuilt != null)
                        {
                            loadedElements.Add(rebuilt);
                            LogHelper.WriteLogToFile($"文档页保存内容缺少照片元素，已从缓存重建: {sourceFilePath}", LogHelper.LogType.Trace);
                        }
                    }
                }

                if (loadedStrokes == null && loadedElements.Count == 0) return false;

                // 全部加载完成，替换当前画布内容。
                // 必须标记为 CodeInput：进入白板/换页时模式切换过渡窗口已开启，
                // 若不标记，恢复的笔迹会被 StrokesOnStrokesChanged 误判为“残留用户笔迹”而拦截删除（白板笔迹消失）。
                _currentCommitType = CommitReason.CodeInput;
                inkCanvas.Strokes.Clear();
                inkCanvas.Children.Clear();
                currentPhotoImage = null;
                currentCameraImage = null;

                if (loadedStrokes != null)
                {
                    inkCanvas.Strokes.Add(loadedStrokes);
                }
                foreach (var el in loadedElements)
                {
                    // 恢复 currentPhotoImage 引用，确保后续翻页/操作能正确识别画板上的照片
                    if (el is System.Windows.Controls.Image img && img.Name != null && img.Name.StartsWith("photo_"))
                    {
                        currentPhotoImage = img;
                    }
                    inkCanvas.Children.Add(el);
                }
                _currentCommitType = CommitReason.UserInput;

                // 文档页恢复后，重进白板时画布宽度可能与插入时不同，
                // 沿用 XAML 中保存的 Left 会导致瓦片水平偏移。按当前画布宽度
                // 重新计算文档瓦片的水平居中位置，垂直方向按顺序累加堆叠。
                RecenterDocumentTilesOnCanvas(sourceFilePath);

                // 该页使用文件作为真相，清空内存历史避免 RestoreStrokes 重复加载
                TimeMachineHistories[pageIndex] = null;

                LogHelper.WriteLogToFile($"已恢复文档页内容: {baseFilePath}（笔迹 {inkCanvas.Strokes.Count}，元素 {inkCanvas.Children.Count}，元素文件 {Path.GetFileName(elementsFilePath)}）", LogHelper.LogType.Trace);
                return true;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"恢复文档页内容失败: {ex.Message}", LogHelper.LogType.Error);
                return false;
            }
        }

        /// <summary>
        /// 将画布上属于指定文档路径的所有瓦片照片按当前画布宽度重新水平居中，
        /// 并按 child 顺序自顶向下垂直堆叠。重进白板时画布尺寸可能与插入时不同，
        /// 直接使用 XAML 中保存的 Left 会导致水平偏移；这里统一重算。
        /// </summary>
        private void RecenterDocumentTilesOnCanvas(string sourceFilePath)
        {
            try
            {
                if (inkCanvas == null) return;
                string docPath = StripChunkSuffix(sourceFilePath);
                if (string.IsNullOrEmpty(docPath) || !IsDocumentFilePath(docPath)) return;

                // 按 child 顺序收集所有属于该文档的瓦片 Image（保持原垂直顺序）
                var tiles = new List<System.Windows.Controls.Image>();
                foreach (var child in inkCanvas.Children)
                {
                    if (child is System.Windows.Controls.Image img &&
                        img.Tag is string tag &&
                        !string.IsNullOrEmpty(tag) &&
                        string.Equals(StripChunkSuffix(tag), docPath, StringComparison.OrdinalIgnoreCase))
                    {
                        tiles.Add(img);
                    }
                }
                if (tiles.Count == 0) return;

                // 水平居中以最宽瓦片为基准，垂直方向按当前 child 顺序累加高度
                double maxW = 0;
                foreach (var t in tiles)
                {
                    double w = t.Width > 0 ? t.Width : (t.Source as BitmapSource)?.PixelWidth ?? 0;
                    if (w > maxW) maxW = w;
                }
                if (maxW <= 0) return;

                double canvasWidth = inkCanvas.ActualWidth;
                if (canvasWidth <= 0)
                {
                    // 进入白板时画布可能尚未完成布局，ActualWidth 为 0。
                    // 等待一次 LayoutUpdated 后再重算，避免用主屏宽度误算导致水平偏移。
                    EventHandler layoutHandler = null;
                    layoutHandler = (s, e) =>
                    {
                        if (inkCanvas.ActualWidth <= 0) return;
                        inkCanvas.LayoutUpdated -= layoutHandler;
                        RecenterDocumentTilesOnCanvas(sourceFilePath);
                    };
                    inkCanvas.LayoutUpdated += layoutHandler;
                    return;
                }
                double left = Math.Round(Math.Max(0, (canvasWidth - maxW) / 2.0));
                double top = 0;
                foreach (var t in tiles)
                {
                    double h = t.Height > 0 ? t.Height : (t.Source as BitmapSource)?.PixelHeight ?? 0;
                    InkCanvas.SetLeft(t, left);
                    InkCanvas.SetTop(t, Math.Round(top));
                    top += h;
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"重定位文档瓦片位置失败: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        /// <summary>
        /// 修正从文件加载的 Image 源路径。
        /// 若指定了 baseFolder，则优先在该文件夹及其 File Dependency 子文件夹中查找。
        /// </summary>
        private void FixLoadedImageSource(System.Windows.Controls.Image image, string baseFolder = null)
        {
            try
            {
                if (!(image.Source is BitmapImage bmi)) return;

                var uri = bmi.UriSource;
                bool needFix = uri == null || (uri != null && !File.Exists(uri.LocalPath));
                if (!needFix) return;

                string candidate = null;
                string tagPath = image.Tag as string;
                if (!string.IsNullOrEmpty(tagPath))
                {
                    if (!string.IsNullOrEmpty(baseFolder))
                    {
                        candidate = System.IO.Path.Combine(baseFolder, tagPath.Replace('/', '\\'));
                        if (!File.Exists(candidate))
                        {
                            candidate = System.IO.Path.Combine(baseFolder, "File Dependency", System.IO.Path.GetFileName(tagPath));
                        }
                    }
                    if (string.IsNullOrEmpty(candidate) || !File.Exists(candidate))
                    {
                        candidate = System.IO.Path.Combine(Settings.Automation.AutoSavedStrokesLocation, tagPath.Replace('/', '\\'));
                        if (!File.Exists(candidate))
                        {
                            candidate = System.IO.Path.Combine(Settings.Automation.AutoSavedStrokesLocation, "File Dependency", System.IO.Path.GetFileName(tagPath));
                        }
                    }
                }

                if ((candidate == null || !File.Exists(candidate)) && uri != null)
                {
                    string fname = System.IO.Path.GetFileName(uri.LocalPath);
                    if (!string.IsNullOrEmpty(fname))
                    {
                        if (!string.IsNullOrEmpty(baseFolder))
                        {
                            var fd = System.IO.Path.Combine(baseFolder, "File Dependency");
                            var tryPath = System.IO.Path.Combine(fd, fname);
                            if (File.Exists(tryPath)) candidate = tryPath;
                        }
                        if (candidate == null || !File.Exists(candidate))
                        {
                            var fd = System.IO.Path.Combine(Settings.Automation.AutoSavedStrokesLocation, "File Dependency");
                            var tryPath = System.IO.Path.Combine(fd, fname);
                            if (File.Exists(tryPath)) candidate = tryPath;
                        }
                    }
                }

                if (candidate != null && File.Exists(candidate))
                {
                    var bi2 = new BitmapImage();
                    bi2.BeginInit();
                    bi2.UriSource = new Uri(candidate, UriKind.Absolute);
                    bi2.CacheOption = BitmapCacheOption.OnLoad;
                    bi2.EndInit();
                    bi2.Freeze();
                    image.Source = bi2;
                }
            }
            catch { }
        }

        /// <summary>
        /// 获取指定文档来源路径对应的保存文件夹。
        /// 文件夹结构：AutoSavedStrokesLocation\Auto Saved - Documents\{safeFileName}
        /// </summary>
        private string GetDocumentPageFolderPath(string sourceFilePath)
        {
            if (string.IsNullOrEmpty(sourceFilePath)) return null;
            string safeFileName = SanitizePathSegment(System.IO.Path.GetFileNameWithoutExtension(sourceFilePath));
            if (string.IsNullOrEmpty(safeFileName)) safeFileName = "Untitled";
            return System.IO.Path.Combine(
                Settings.Automation.AutoSavedStrokesLocation,
                "Auto Saved - Documents",
                safeFileName);
        }

        private enum DocumentPhotoCacheState
        {
            Missing,
            Valid,
            /// <summary>同名同路径文档，但文件内容已被修改，需要重新转换并替换原照片（保留笔迹）</summary>
            ModifiedSameDocument,
            /// <summary>同名但来源路径不同的另一份文档，需要重新转换并清除旧笔迹</summary>
            DifferentDocument
        }

        public void OpenDocumentWithPhotoCache(string filePath)
        {
            try
            {
                LogHelper.WriteLogToFile($"OpenDocumentWithPhotoCache 入口: {filePath}", LogHelper.LogType.Trace);
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return;

                // 1. 内存照片列表中已有该文档照片，无需重复加载/转换
                //    （分块照片来源路径带 "#块序号"，需剥离后按文档识别）
                if (capturedPhotos.Any(p =>
                    !string.IsNullOrEmpty(p.SourceFilePath) &&
                    string.Equals(StripChunkSuffix(p.SourceFilePath), filePath, StringComparison.OrdinalIgnoreCase)))
                {
                    ShowNotificationAsync("该文档照片已在照片列表中", true);
                    ApplyDocumentOpenPresentation();
                    return;
                }

                var cacheState = GetDocumentPhotoCacheState(filePath);
                LogHelper.WriteLogToFile($"OpenDocumentWithPhotoCache 缓存状态: {cacheState}", LogHelper.LogType.Trace);
                if (cacheState == DocumentPhotoCacheState.Valid)
                {
                    // 2. 已转换过且未修改：直接从缓存文件夹加载到照片列表
                    if (TryLoadDocumentPhotoFromCache(filePath))
                    {
                        // 让插件继续监视该文档的外部修改（不触发转换）
                        try { Plugins.PluginHost.Instance?.TriggerRoute("document-watch", filePath); } catch { }
                        ShowNotificationAsync("已从本地缓存加载该文档照片", true);
                        ApplyDocumentOpenPresentation();
                        return;
                    }
                }
                else if (cacheState == DocumentPhotoCacheState.DifferentDocument)
                {
                    // 同名但路径不同的另一份文档：清除旧文档保存的笔迹/元素，避免串用
                    ClearDocumentPageSavedFiles(filePath);
                }
                else if (cacheState == DocumentPhotoCacheState.ModifiedSameDocument)
                {
                    // 同名文档已修改：移除内存中该文档的旧照片并清理旧分块缓存，
                    // 确保重新转换后照片列表与磁盘缓存一致（保留笔迹，笔迹由文档页保存文件管理）
                    RemoveDocumentPhotosFromList(filePath);
                    ClearDocumentChunkCache(filePath);
                }

                // 3. 未转换 / 已修改（ModifiedSameDocument 会重新转换并替换原照片，保留笔迹）
                var host = Plugins.PluginHost.Instance;
                if (host == null || !host.IsRouteAvailable("document-open"))
                {
                    MessageBoxHelper.Show("未安装文档查看器插件，请前往插件工坊安装。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                LogHelper.WriteLogToFile("OpenDocumentWithPhotoCache 触发 document-open 路由", LogHelper.LogType.Trace);
                host.TriggerRoute("document-open", filePath);
                LogHelper.WriteLogToFile("OpenDocumentWithPhotoCache document-open 路由已返回（转换线程已启动）", LogHelper.LogType.Trace);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"打开文档（缓存检查）失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>文档转换照片的缓存文件路径（存放在对应文档的保存文件夹内）</summary>
        private string GetDocumentPhotoCacheFilePath(string sourceFilePath)
        {
            string folder = GetDocumentPageFolderPath(sourceFilePath);
            return string.IsNullOrEmpty(folder) ? null : System.IO.Path.Combine(folder, "photo.png");
        }

        /// <summary>文档某分块瓦片的缓存文件路径（chunk_{N}.png，N 为块序号）</summary>
        private string GetDocumentChunkCacheFilePath(string sourceFilePath)
        {
            // 传入的是带 "#块序号" 的来源路径
            if (string.IsNullOrEmpty(sourceFilePath)) return null;
            int chunkIndex = GetChunkIndex(sourceFilePath);
            string folder = GetDocumentPageFolderPath(StripChunkSuffix(sourceFilePath));
            return string.IsNullOrEmpty(folder) ? null : System.IO.Path.Combine(folder, $"chunk_{chunkIndex}.png");
        }

        /// <summary>文档转换缓存的元信息文件路径（记录来源路径、最后修改时间、文件长度）</summary>
        private string GetDocumentPhotoMetaFilePath(string sourceFilePath)
        {
            string folder = GetDocumentPageFolderPath(sourceFilePath);
            return string.IsNullOrEmpty(folder) ? null : System.IO.Path.Combine(folder, "photo.meta");
        }

        /// <summary>
        /// 判断文档照片的本地缓存状态：不存在 / 有效 / 同名文档已修改 / 同名不同文档。
        /// 支持两类缓存：单块文档使用 photo.png；多块文档使用 chunk_0.png / chunk_1.png ...。
        /// </summary>
        private DocumentPhotoCacheState GetDocumentPhotoCacheState(string sourceFilePath)
        {
            try
            {
                string metaPath = GetDocumentPhotoMetaFilePath(sourceFilePath);
                if (string.IsNullOrEmpty(metaPath) || !File.Exists(metaPath))
                {
                    return DocumentPhotoCacheState.Missing;
                }

                // 判断是单块（photo.png）还是多块（chunk_*.png）缓存
                string photoPath = GetDocumentPhotoCacheFilePath(sourceFilePath);
                bool hasSinglePhoto = !string.IsNullOrEmpty(photoPath) && File.Exists(photoPath);
                string folder = GetDocumentPageFolderPath(sourceFilePath);
                var chunkFiles = (hasSinglePhoto == false && !string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                    ? Directory.GetFiles(folder, "chunk_*.png")
                    : new string[0];

                if (!hasSinglePhoto && chunkFiles.Length == 0)
                {
                    return DocumentPhotoCacheState.Missing;
                }

                var lines = File.ReadAllLines(metaPath);
                if (lines.Length < 3) return DocumentPhotoCacheState.Missing;

                // 同名但来源路径不同：视为另一份文档
                string savedSource = lines[0].Trim();
                if (!string.Equals(savedSource, sourceFilePath, StringComparison.OrdinalIgnoreCase))
                {
                    return DocumentPhotoCacheState.DifferentDocument;
                }

                // 同名同路径：对比最后修改时间与文件长度，判断文档是否被修改过
                var fi = new FileInfo(sourceFilePath);
                long savedTicks = long.TryParse(lines[1].Trim(), out long t) ? t : 0;
                long savedLength = long.TryParse(lines[2].Trim(), out long l) ? l : -1;
                if (savedTicks == fi.LastWriteTimeUtc.Ticks && savedLength == fi.Length)
                {
                    return DocumentPhotoCacheState.Valid;
                }
                return DocumentPhotoCacheState.ModifiedSameDocument;
            }
            catch
            {
                return DocumentPhotoCacheState.Missing;
            }
        }

        /// <summary>从本地缓存文件夹加载文档照片到照片列表（不重新转换）。支持单块（photo.png）与多块（chunk_*.png）缓存。</summary>
        private bool TryLoadDocumentPhotoFromCache(string sourceFilePath)
        {
            try
            {
                string photoPath = GetDocumentPhotoCacheFilePath(sourceFilePath);
                if (!string.IsNullOrEmpty(photoPath) && File.Exists(photoPath))
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.UriSource = new Uri(photoPath, UriKind.Absolute);
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.EndInit();
                    bi.Freeze();

                    var ci = new CapturedImage(bi, photoPath, sourceFilePath);
                    capturedPhotos.Insert(0, ci);
                    // 侧栏仅显示文档图标+文件名，全分辨率位图无需常驻，立即释放以节省内存
                    // （之后插入画板时由 CreateBitmapImageFromFileOrMemory 从缓存文件按需重新加载）
                    if (!ci.IsVideo) ci.ReleaseImageMemory();
                    UpdateCapturedPhotosDisplay();
                    Console.WriteLine($"已从缓存加载文档照片: {sourceFilePath}");
                    return true;
                }

                // 多块文档：加载所有 chunk_*.png，按块序号升序加入照片列表
                string folder = GetDocumentPageFolderPath(sourceFilePath);
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return false;

                var chunkPaths = Directory.GetFiles(folder, "chunk_*.png")
                    .OrderBy(f => GetChunkIndexFromFileName(Path.GetFileName(f)))
                    .ToList();
                if (chunkPaths.Count == 0) return false;

                foreach (var chunkPath in chunkPaths)
                {
                    int chunkIndex = GetChunkIndexFromFileName(Path.GetFileName(chunkPath));
                    string chunkSource = $"{sourceFilePath}#{chunkIndex}";
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.UriSource = new Uri(chunkPath, UriKind.Absolute);
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.EndInit();
                    bi.Freeze();

                    var ci = new CapturedImage(bi, chunkPath, chunkSource);
                    capturedPhotos.Insert(0, ci);
                    // 侧栏仅显示文档图标+文件名，全分辨率位图无需常驻，立即释放以节省内存
                    if (!ci.IsVideo) ci.ReleaseImageMemory();
                    Console.WriteLine($"已从缓存加载文档分块照片: {chunkSource}");
                }

                UpdateCapturedPhotosDisplay();
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"从缓存加载文档照片失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>从缓存文件名（chunk_{N}.png）解析块序号 N。</summary>
        private static int GetChunkIndexFromFileName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return 0;
            string name = Path.GetFileNameWithoutExtension(fileName);
            if (name.StartsWith("chunk_") && int.TryParse(name.Substring("chunk_".Length), out int idx))
                return idx;
            return 0;
        }

        private string SaveDocumentPhotoToCache(string sourceFilePath, BitmapImage image)
        {
            try
            {
                if (string.IsNullOrEmpty(sourceFilePath) || image == null) return null;
                string folderPath = GetDocumentPageFolderPath(sourceFilePath);
                if (string.IsNullOrEmpty(folderPath)) return null;
                if (!Directory.Exists(folderPath)) Directory.CreateDirectory(folderPath);

                string photoPath = GetDocumentPhotoCacheFilePath(sourceFilePath);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using (var fs = new FileStream(photoPath, FileMode.Create, FileAccess.Write))
                {
                    encoder.Save(fs);
                }

                // 元信息：用于下次打开时判断同名文档是否已被修改
                try
                {
                    var fi = new FileInfo(sourceFilePath);
                    File.WriteAllLines(GetDocumentPhotoMetaFilePath(sourceFilePath), new[]
                    {
                        sourceFilePath,
                        fi.LastWriteTimeUtc.Ticks.ToString(),
                        fi.Length.ToString()
                    });
                }
                catch { }

                return photoPath;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"保存文档照片缓存失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 将文档分块瓦片写入本地缓存（chunk_{N}.png，N 为块序号），
        /// 并写入 photo.meta（来源路径 + 最后修改时间 + 文件长度）用于同名修改检测。
        /// 使多块文档下次打开时可直接从硬盘加载，仅当文档被修改时才重新转换。
        /// </summary>
        private string SaveDocumentChunkToCache(string chunkSourceFilePath, BitmapImage image)
        {
            try
            {
                if (string.IsNullOrEmpty(chunkSourceFilePath) || image == null) return null;
                string docPath = StripChunkSuffix(chunkSourceFilePath);
                string chunkPath = GetDocumentChunkCacheFilePath(chunkSourceFilePath);
                if (string.IsNullOrEmpty(chunkPath)) return null;

                string folderPath = GetDocumentPageFolderPath(docPath);
                if (string.IsNullOrEmpty(folderPath)) return null;
                if (!Directory.Exists(folderPath)) Directory.CreateDirectory(folderPath);

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using (var fs = new FileStream(chunkPath, FileMode.Create, FileAccess.Write))
                {
                    encoder.Save(fs);
                }

                // 元信息：用于下次打开时判断同名文档是否已被修改
                try
                {
                    var fi = new FileInfo(docPath);
                    File.WriteAllLines(GetDocumentPhotoMetaFilePath(docPath), new[]
                    {
                        docPath,
                        fi.LastWriteTimeUtc.Ticks.ToString(),
                        fi.Length.ToString()
                    });
                }
                catch { }

                Console.WriteLine($"已保存文档分块缓存: {chunkPath}");
                return chunkPath;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"保存文档分块缓存失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>清除指定文档文件夹下已保存的笔迹/元素文件（同名不同文档时使用，避免串用旧笔迹）</summary>
        private void ClearDocumentPageSavedFiles(string sourceFilePath)
        {
            try
            {
                string folderPath = GetDocumentPageFolderPath(sourceFilePath);
                if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath)) return;
                foreach (var f in Directory.GetFiles(folderPath, "*.icstk")) File.Delete(f);
                foreach (var f in Directory.GetFiles(folderPath, "*.xaml")) File.Delete(f);
            }
            catch { }
        }

        /// <summary>从照片列表中移除指定文档的所有照片（含分块瓦片），用于文档被修改后重新转换前清理旧照片。</summary>
        private void RemoveDocumentPhotosFromList(string sourceFilePath)
        {
            try
            {
                if (string.IsNullOrEmpty(sourceFilePath)) return;
                var toRemove = capturedPhotos
                    .Where(p => !string.IsNullOrEmpty(p.SourceFilePath) &&
                                string.Equals(StripChunkSuffix(p.SourceFilePath), sourceFilePath, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var photo in toRemove)
                {
                    capturedPhotos.Remove(photo);
                    // 若移除的是当前选中的照片，清理选中状态
                    if (!string.IsNullOrEmpty(selectedPhotoTimestamp) && selectedPhotoTimestamp == photo.Timestamp)
                    {
                        selectedPhotoTimestamp = null;
                    }
                }
                if (toRemove.Count > 0)
                {
                    UpdateCapturedPhotosDisplay();
                    Console.WriteLine($"已从照片列表移除文档旧照片: {sourceFilePath}（{toRemove.Count} 张）");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"移除文档旧照片失败: {ex.Message}");
            }
        }

        /// <summary>清除指定文档文件夹下的旧分块缓存（chunk_*.png），用于文档被修改后重新转换前清理旧缓存。</summary>
        private void ClearDocumentChunkCache(string sourceFilePath)
        {
            try
            {
                string folderPath = GetDocumentPageFolderPath(sourceFilePath);
                if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath)) return;
                foreach (var f in Directory.GetFiles(folderPath, "chunk_*.png")) File.Delete(f);
                // 单块缓存 photo.png 也一并清理，避免与新生成的分块缓存混用
                string photoPath = GetDocumentPhotoCacheFilePath(sourceFilePath);
                if (!string.IsNullOrEmpty(photoPath) && File.Exists(photoPath)) File.Delete(photoPath);
            }
            catch { }
        }

        private void CenterAndScaleDocumentPhoto(FrameworkElement element)
        {
            double canvasWidth = inkCanvas.ActualWidth;
            if (canvasWidth <= 0) canvasWidth = SystemParameters.PrimaryScreenWidth;

            // 保持原始尺寸，不缩放，保证清晰。
            // 坐标取整到像素，避免子像素对齐导致图片被 WPF 隐式反锯齿而模糊。
            double left = Math.Round((canvasWidth - element.Width) / 2);
            double top = 0;
            InkCanvas.SetLeft(element, Math.Max(0, left));
            InkCanvas.SetTop(element, Math.Max(0, top));

            if (element.Width > 0) element.Width = Math.Round(element.Width);
            if (element.Height > 0) element.Height = Math.Round(element.Height);
        }

        /// <summary>检查图片元素是否具有可显示的有效图像源</summary>
        private bool HasValidImageSource(System.Windows.Controls.Image image)
        {
            try
            {
                if (image?.Source is BitmapImage bi)
                {
                    if (bi.UriSource != null) return File.Exists(bi.UriSource.LocalPath);
                    return bi.PixelWidth > 0;
                }
                if (image?.Source is BitmapSource bs) return bs.PixelWidth > 0;
                return false;
            }
            catch { return false; }
        }

        /// <summary>图片源失效时，强制使用文档缓存的 photo.png 作为图像源</summary>
        private void TrySetImageSourceFromDocumentCache(System.Windows.Controls.Image image, string sourceFilePath)
        {
            try
            {
                string cachePath = GetDocumentPhotoCacheFilePath(sourceFilePath);
                if (string.IsNullOrEmpty(cachePath) || !File.Exists(cachePath)) return;
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.UriSource = new Uri(cachePath, UriKind.Absolute);
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();
                image.Source = bi;
            }
            catch { }
        }

        /// <summary>
        /// 从文档缓存的 photo.png 重建居中的照片元素。
        /// 用于恢复内容中缺失照片元素（保存文件损坏/为空）时兜底，保证文档页一定能显示照片。
        /// </summary>
        private System.Windows.Controls.Image CreateDocumentPhotoImageElement(string sourceFilePath)
        {
            try
            {
                string cachePath = GetDocumentPhotoCacheFilePath(sourceFilePath);
                if (string.IsNullOrEmpty(cachePath) || !File.Exists(cachePath)) return null;
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.UriSource = new Uri(cachePath, UriKind.Absolute);
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();

                var imageElement = new System.Windows.Controls.Image
                {
                    Source = bi,
                    Width = bi.PixelWidth,
                    Height = bi.PixelHeight,
                    Name = GeneratePhotoName(),
                    Tag = sourceFilePath,
                    Stretch = Stretch.Uniform,
                    SnapsToDevicePixels = true,
                    UseLayoutRounding = true
                };
                RenderOptimizationHelper.EnableHighQualityCaching(imageElement);
                CenterAndScaleDocumentPhoto(imageElement);
                return imageElement;
            }
            catch { return null; }
        }

        private void UpdateCapturedPhotosDisplay()
        {
            try
            {
                object capturedPhotosStackPanelObject = CapturedPhotosStackPanel;
                if (!(capturedPhotosStackPanelObject is StackPanel capturedPhotosStackPanel)) return;

                capturedPhotosStackPanel.Children.Clear();

                // 已展示过的文档路径集合：同一文档只显示一个条目（文档名 + 文件类型图标），
                // 其余分块瓦片不再单独占位，点击该条目时自动插入该文档的全部图片。
                var shownDocuments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var photo in capturedPhotos)
                {
                    // 文档照片：归并为单一文档条目，列表只显示文档名与文件类型图标
                    if (IsDocumentPhoto(photo))
                    {
                        string docPath = StripChunkSuffix(photo.SourceFilePath);
                        if (string.IsNullOrEmpty(docPath) || shownDocuments.Contains(docPath)) continue;
                        shownDocuments.Add(docPath);

                        var docButton = CreateDocumentPhotoButton(docPath);
                        if (docButton != null)
                        {
                            capturedPhotosStackPanel.Children.Add(docButton);
                        }
                        continue;
                    }

                    var photoButton = CreatePhotoButton(photo);
                    capturedPhotosStackPanel.Children.Add(photoButton);
                }

                if (BtnClearAllContent != null)
                {
                    BtnClearAllContent.Visibility = capturedPhotos.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"更新照片显示失败: {ex.Message}");
            }
        }

        // 仅同步侧栏照片的选中显示（不插入/删除画面），用于翻页或其他外部触发
        private void UpdatePhotoSelectionIndicators()
        {
            try
            {
                int currentPage = GetCurrentPageIndex();
                string timestampOnThisPage = null;

                foreach (var kvp in photoPageMapping)
                {
                    if (kvp.Value == currentPage)
                    {
                        timestampOnThisPage = kvp.Key;
                        break; // 每页最多一张照片
                    }
                }

                if (!string.IsNullOrEmpty(timestampOnThisPage) && capturedPhotos.Any(p => p.Timestamp == timestampOnThisPage))
                {
                    selectedPhotoTimestamp = timestampOnThisPage;
                }
                else
                {
                    selectedPhotoTimestamp = null; // 当前页没有关联照片或相册中不存在该照片
                }

                UpdateCapturedPhotosDisplay();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"同步照片选中显示失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 为文档照片创建侧栏条目：只显示文档名称与文件类型图标（不逐张显示分块瓦片）。
        /// 点击该条目时自动将该文档的全部图片插入画板。
        /// </summary>
        private Button CreateDocumentPhotoButton(string docPath)
        {
            try
            {
                var tiles = GetDocumentTiles(docPath);
                if (tiles.Count == 0) return null;

                // 以第一张瓦片作为代表（时间戳/缩略图复用现有照片流程）
                var firstTile = tiles[0];
                bool isSelected = selectedPhotoTimestamp != null && selectedPhotoTimestamp == firstTile.Timestamp;

                string ext = System.IO.Path.GetExtension(docPath).ToLowerInvariant();
                string extLabel = ext.TrimStart('.').ToUpperInvariant();
                string docName = System.IO.Path.GetFileName(docPath);
                if (docName.Length > 24) docName = docName.Substring(0, 21) + "...";

                var iconColor = System.Windows.Media.Color.FromRgb(0x2E, 0x7D, 0x32); // 默认绿色
                if (ext == ".docx" || ext == ".doc") iconColor = System.Windows.Media.Color.FromRgb(0x2B, 0x57, 0xA1); // Word 蓝
                else if (ext == ".xls" || ext == ".xlsx") iconColor = System.Windows.Media.Color.FromRgb(0x1E, 0x7B, 0x3C); // Excel 绿
                else if (ext == ".pdf") iconColor = System.Windows.Media.Color.FromRgb(0xC6, 0x2A, 0x2A); // PDF 红

                var iconBorder = new Border
                {
                    Width = 60,
                    Height = 70,
                    CornerRadius = new CornerRadius(6),
                    Background = new SolidColorBrush(iconColor),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = extLabel,
                        Foreground = System.Windows.Media.Brushes.White,
                        FontSize = 20,
                        FontWeight = FontWeights.Bold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };

                var nameText = new TextBlock
                {
                    Text = docName,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE0, 0xE0, 0xE0, 0xE0)),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 6, 0, 0)
                };

                var contentStack = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                contentStack.Children.Add(iconBorder);
                contentStack.Children.Add(nameText);

                var defaultBorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0x80, 0x80, 0x80));
                var button = new Button
                {
                    Width = 230,
                    Height = 160,
                    Margin = new Thickness(3),
                    Background = System.Windows.Media.Brushes.Transparent,
                    BorderThickness = isSelected ? new Thickness(4) : new Thickness(1),
                    BorderBrush = isSelected ? System.Windows.Media.Brushes.SkyBlue : defaultBorderBrush,
                    Content = contentStack,
                    Tag = docPath
                };

                // 点击：自动插入该文档全部图片（分块瓦片按坐标拼接）
                button.Click += (s, e) =>
                {
                    selectedPhotoTimestamp = firstTile.Timestamp;
                    UpdateCapturedPhotosDisplay();

                    if (photoPageMapping.ContainsKey(firstTile.Timestamp))
                    {
                        int targetPage = photoPageMapping[firstTile.Timestamp];
                        Console.WriteLine($"文档 {docPath} 已存在于页码 {targetPage}，正在跳转...");
                        SwitchToPage(targetPage);
                    }
                    else
                    {
                        Console.WriteLine($"插入文档全部图片: {docPath}（{tiles.Count} 块）");
                        SwitchToNextBoardAndInsertPhoto(firstTile);
                    }
                };

                return button;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"创建文档照片条目失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 创建照片列表右上角的"视频"角标。
        /// 调用方需把它放在缩略图之后添加（或设置更高的 ZIndex），否则角标会被缩略图图层盖住。
        /// </summary>
        private static Border CreateVideoBadge()
        {
            var badge = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 5, 5, 0),
                Padding = new Thickness(5, 2, 5, 2),
                CornerRadius = new CornerRadius(4),
                IsHitTestVisible = false, // 角标不参与命中测试，点击穿透到下方的照片按钮
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xCC, 0xE8, 0x3E, 0x3E))
            };

            var badgeContent = new StackPanel { Orientation = Orientation.Horizontal };
            badgeContent.Children.Add(new TextBlock
            {
                Text = "\uE714",
                FontFamily = (System.Windows.Media.FontFamily)Application.Current.TryFindResource("FluentIconFontFamily"),
                FontSize = 10,
                Foreground = System.Windows.Media.Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 2, 0)
            });
            badgeContent.Children.Add(new TextBlock
            {
                Text = "视频",
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = System.Windows.Media.Brushes.White,
                VerticalAlignment = VerticalAlignment.Center
            });
            badge.Child = badgeContent;
            return badge;
        }

        private Button CreatePhotoButton(CapturedImage photo)
        {
            bool isSelected = selectedPhotoTimestamp != null && selectedPhotoTimestamp == photo.Timestamp;

            var defaultBorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0x80, 0x80, 0x80));
            var image = new System.Windows.Controls.Image
            {
                Source = photo.Thumbnail,
                Stretch = Stretch.Uniform,
                Width = 220,
                Height = 140,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            // 提升缩放质量，减少缩略图缩放时的模糊；配合渲染缓存避免每次重绘都重算
            RenderOptimizationHelper.EnableHighQualityCaching(image);

            var checkOverlay = new TextBlock
            {
                Text = "☑",
                Foreground = System.Windows.Media.Brushes.SkyBlue,
                FontSize = 30,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed
            };

            var contentGrid = new Grid();

            contentGrid.Children.Add(image);

            System.Windows.Controls.Panel.SetZIndex(checkOverlay, 1);
            contentGrid.Children.Add(checkOverlay);

            // 视频条目：右上角添加视频标记徽章。
            // 必须在 image 之后添加（并显式设置 ZIndex），否则会被后加入的缩略图图层盖住。
            if (photo.IsVideo)
            {
                var badge = CreateVideoBadge();
                System.Windows.Controls.Panel.SetZIndex(badge, 2);
                contentGrid.Children.Add(badge);
            }

            // 操作覆盖层（排序 + 删除），初始隐藏
            // 3 秒自动隐藏计时器
            var autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            bool overlayShown = false;
            Grid actionOverlay = null;
            Button button = null;

            var longPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            bool _touchActive = false;       // 触摸序列进行中
            bool _longPressFired = false;    // 长按已触发（显示覆盖层）
            bool _longPressReleased = false; // 长按松手后等待自动隐藏（抑制 Click 事件）
            bool _moved = false;             // 已触发拖拽
            DateTime _lastLongPressTime = DateTime.MinValue; // 上次触发长按覆盖层的时间，用于防抖
            System.Windows.Point _downPos = new System.Windows.Point();
            const int TouchMoveThreshold = 25;

            // 强制释放按钮占用的所有输入捕获（触摸/鼠标/手写笔），避免 suppressed 事件导致输入被卡住
            Action releaseAllCaptures = () =>
            {
                try { button?.ReleaseAllTouchCaptures(); } catch { }
                try { button?.ReleaseMouseCapture(); } catch { }
                try { button?.ReleaseStylusCapture(); } catch { }
            };

            Action<bool> showOverlay = (startAutoHide) =>
            {
                HideActivePhotoActionOverlay();
                actionOverlay.Visibility = Visibility.Visible;
                _activePhotoActionOverlay = actionOverlay;
                overlayShown = true;
                autoHideTimer.Stop();
                if (startAutoHide) autoHideTimer.Start();
            };

            Action hideOverlay = () =>
            {
                actionOverlay.Visibility = Visibility.Collapsed;
                if (_activePhotoActionOverlay == actionOverlay)
                    _activePhotoActionOverlay = null;
                overlayShown = false;
                autoHideTimer.Stop();
                // 重置所有交互状态标志，避免覆盖层被外部隐藏后残留状态导致下一次长按异常
                _touchActive = false;
                _longPressFired = false;
                _longPressReleased = false;
                _moved = false;
                // 释放可能残留的输入捕获，防止输入被卡住
                releaseAllCaptures();
            };

            actionOverlay = CreatePhotoActionOverlay(photo, hideOverlay);
            actionOverlay.Tag = new Action(hideOverlay);
            // 操作层置于最上层：长按/右键时完整盖住缩略图与角标
            System.Windows.Controls.Panel.SetZIndex(actionOverlay, 3);
            contentGrid.Children.Add(actionOverlay);

            // 点击覆盖层背景（两个按钮之外）→ 隐藏
            actionOverlay.PreviewMouseLeftButtonDown += (s, e) =>
            {
                if (e.OriginalSource == actionOverlay)
                {
                    hideOverlay();
                    e.Handled = true;
                }
            };

            // 触屏：点击覆盖层背景（两个按钮之外）→ 隐藏
            actionOverlay.PreviewTouchDown += (s, e) =>
            {
                if (e.OriginalSource == actionOverlay)
                {
                    hideOverlay();
                    e.Handled = true;
                }
            };

            button = new Button
            {
                Width = 230,
                Height = 160,
                Margin = new Thickness(3),
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = isSelected ? new Thickness(4) : new Thickness(1),
                BorderBrush = isSelected ? System.Windows.Media.Brushes.SkyBlue : defaultBorderBrush,
                Content = contentGrid,
                Tag = photo.Timestamp
            };

            Action performClick = () =>
            {
                if (photo.IsVideo)
                {
                    var host = Plugins.PluginHost.Instance;
                    if (host == null || !host.IsRouteAvailable("video-insert"))
                    {
                        MessageBoxHelper.Show("视频控件 plugin 不可用，无法插入视频。请在插件工坊中启用 videocontrols。",
                            "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                    selectedPhotoTimestamp = photo.Timestamp;
                    UpdateCapturedPhotosDisplay();
                    // 与照片插入一致：先新建一页，切换过去，再把视频插入到新页
                    BtnWhiteBoardAdd_Click(null, null);
                    host.TriggerRoute("video-insert", photo.VideoFilePath);
                    Console.WriteLine($"视频已在新页面通过路由插入：{photo.VideoFilePath}");
                    return;
                }

                selectedPhotoTimestamp = photo.Timestamp;
                UpdateCapturedPhotosDisplay();

                if (photoPageMapping.ContainsKey(photo.Timestamp))
                {
                    int targetPage = photoPageMapping[photo.Timestamp];
                    Console.WriteLine($"照片 {photo.Timestamp} 已存在于页码 {targetPage}，正在跳转...");
                    SwitchToPage(targetPage);
                    Console.WriteLine($"已跳转到页码 {targetPage}，照片已存在，无需重新插入");
                }
                else
                {
                    Console.WriteLine("直接切换到下一页插入照片");
                    SwitchToNextBoardAndInsertPhoto(photo);
                }
            };

            autoHideTimer.Tick += (ts, te) =>
            {
                autoHideTimer.Stop();
                _longPressReleased = false;
                hideOverlay();
            };

            longPressTimer.Tick += (ts, te) =>
            {
                longPressTimer.Stop();
                if (!_moved && !_longPressFired)
                {
                    // 防抖：避免重复快速触发长按覆盖层
                    if ((DateTime.Now - _lastLongPressTime).TotalMilliseconds < 300) return;
                    _longPressFired = true;
                    _lastLongPressTime = DateTime.Now;
                    showOverlay(false);
                }
            };

            button.PreviewMouseRightButtonDown += (s, e) =>
            {
                showOverlay(true);
                e.Handled = true;
            };

            // === 触屏处理 ===
            // 始终设置 e.Handled = true 以完全抑制触摸到鼠标的提升，避免幽灵鼠标事件
            button.PreviewTouchDown += (s, e) =>
            {
                if (overlayShown)
                {
                    // 本按钮覆盖层已显示：不启动长按检测，让事件继续隧穿到覆盖层内的按钮
                    // （sortBtn/deleteBtn 的 PreviewTouchDown 会处理）
                    return;
                }

                HideActivePhotoActionOverlay();

                _touchActive = true;
                _longPressFired = false;
                _longPressReleased = false;
                _moved = false;
                _downPos = e.GetTouchPoint(button).Position;
                e.TouchDevice.Capture(button, CaptureMode.SubTree);

                longPressTimer.Stop();
                longPressTimer.Start();
                e.Handled = true;
            };

            button.PreviewTouchMove += (s, e) =>
            {
                if (!_touchActive || _longPressFired) return;

                var currentPos = e.GetTouchPoint(button).Position;
                double dx = Math.Abs(currentPos.X - _downPos.X);
                double dy = Math.Abs(currentPos.Y - _downPos.Y);

                bool outsideSidebar = false;
                try
                {
                    object sidebarObj = VideoPresenterSidebar;
                    if (sidebarObj is FrameworkElement sidebar && sidebar.IsVisible)
                    {
                        var sidebarPos = e.GetTouchPoint(sidebar).Position;
                        if (sidebarPos.X < 0 || sidebarPos.X > sidebar.ActualWidth ||
                            sidebarPos.Y < 0 || sidebarPos.Y > sidebar.ActualHeight)
                        {
                            outsideSidebar = true;
                        }
                    }
                }
                catch { }

                if (!_moved)
                {
                    bool shouldDrag = outsideSidebar || dx > TouchMoveThreshold || dy > TouchMoveThreshold;
                    if (shouldDrag)
                    {
                        _moved = true;
                        longPressTimer.Stop();
                        // 必须先标记事件已处理并释放捕获，再进入拖拽模态循环
                        e.Handled = true;
                        try { e.TouchDevice.Capture(null); } catch { }
                        releaseAllCaptures();
                        if (!photo.IsVideo)
                        {
                            var data = new DataObject("CapturedPhoto", photo);
                            try
                            {
                                DragDrop.DoDragDrop(button, data, DragDropEffects.Copy);
                            }
                            finally
                            {
                                // 拖拽模态循环结束后强制清理状态，避免其他区域触摸手势失效
                                _touchActive = false;
                                releaseAllCaptures();
                                // 某些触屏设备在拖拽后会出现触摸锁死，重新注册触摸窗口以恢复
                                TouchLockFix.ReRegisterTouchWindow(this);
                            }
                        }
                    }
                }
            };

            button.PreviewTouchUp += (s, e) =>
            {
                e.Handled = true;

                try { e.TouchDevice.Capture(null); } catch { }
                releaseAllCaptures();
                longPressTimer.Stop();

                if (!_touchActive) return;
                _touchActive = false;

                if (_longPressFired)
                {
                    _longPressReleased = true;
                    autoHideTimer.Stop();
                    autoHideTimer.Start();
                    // 某些触屏设备在长按时会出现触摸锁死，重新注册触摸窗口以恢复
                    TouchLockFix.ReRegisterTouchWindow(this);
                    return;
                }

                if (_moved)
                {
                    _moved = false;
                    return;
                }

                performClick();
            };

            button.PreviewMouseLeftButtonDown += (s, e) =>
            {
                if (_touchActive) return;
                if (overlayShown)
                {
                    // 覆盖层已显示：标记以跳过松手时的选中（覆盖层自身会处理隐藏）
                    _moved = true;
                    return;
                }

                HideActivePhotoActionOverlay();

                _moved = false;
                _longPressFired = false;
                _longPressReleased = false;
                _downPos = e.GetPosition(null);
                longPressTimer.Stop();
                longPressTimer.Start();
            };

            button.PreviewMouseMove += (s, e) =>
            {
                if (_touchActive) return;
                if (e.LeftButton != MouseButtonState.Pressed || _moved) return;

                System.Windows.Point cur = e.GetPosition(null);
                if (Math.Abs(cur.X - _downPos.X) > SystemParameters.MinimumHorizontalDragDistance ||
                    Math.Abs(cur.Y - _downPos.Y) > SystemParameters.MinimumVerticalDragDistance)
                {
                    _moved = true;
                    longPressTimer.Stop();
                    if (!photo.IsVideo)
                    {
                        var data = new DataObject("CapturedPhoto", photo);
                        DragDrop.DoDragDrop(button, data, DragDropEffects.Copy);
                    }
                }
            };

            button.PreviewMouseLeftButtonUp += (s, e) =>
            {
                if (_touchActive) return;
                longPressTimer.Stop();
                // 抑制 Button.Click，由本方法直接处理选中逻辑
                e.Handled = true;

                if (_longPressFired)
                {
                    // 长按松手：保持覆盖层显示，启动 3 秒自动隐藏
                    _longPressReleased = true;
                    autoHideTimer.Stop();
                    autoHideTimer.Start();
                    return;
                }

                if (_moved)
                {
                    _moved = false;
                    return;
                }

                performClick();
            };

            // Button.Click 回退路径：键盘激活（Enter/Space）或未被抑制的提升事件
            button.Click += (sender, e) =>
            {
                // 长按松手后 WPF 可能产生多次提升的 Click 事件（StylusUp + 鼠标提升）
                // _longPressReleased 持续抑制，直到 autoHideTimer 触发 hideOverlay 或下一次按下
                if (_longPressReleased) return;
                if (_longPressFired || _touchActive || _moved) return;
                performClick();
            };

            return button;
        }

        /// <summary>创建照片操作覆盖层（排序 + 删除两个圆形按钮）</summary>
        private Grid CreatePhotoActionOverlay(CapturedImage photo, Action hideOverlay)
        {
            var overlay = new Grid
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x99, 0x00, 0x00, 0x00)),
                Visibility = Visibility.Collapsed
            };

            var btnPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var sortBtn = CreateCircularActionButton("\uE8CB", "#4A90D9");
            sortBtn.PreviewMouseLeftButtonDown += (s, e) =>
            {
                hideOverlay();
                StartPhotoReorder(photo, null);
                e.Handled = true;
            };
            sortBtn.PreviewTouchDown += (s, e) =>
            {
                hideOverlay();
                StartPhotoReorder(photo, e.TouchDevice);
                e.Handled = true;
            };
            btnPanel.Children.Add(sortBtn);

            btnPanel.Children.Add(new Border { Width = 20 });

            var deleteBtn = CreateCircularActionButton("\uE74D", "#E83E3E");
            deleteBtn.PreviewMouseLeftButtonDown += (s, e) =>
            {
                hideOverlay();
                DeletePhotoFromList(photo);
                e.Handled = true;
            };
            deleteBtn.PreviewTouchDown += (s, e) =>
            {
                hideOverlay();
                DeletePhotoFromList(photo);
                e.Handled = true;
            };
            btnPanel.Children.Add(deleteBtn);

            overlay.Children.Add(btnPanel);
            return overlay;
        }

        /// <summary>创建圆形操作按钮（Border 实现，支持 CornerRadius）</summary>
        private Border CreateCircularActionButton(string glyph, string hexColor)
        {
            var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hexColor);
            var border = new Border
            {
                Width = 42,
                Height = 42,
                CornerRadius = new CornerRadius(21),
                Background = new SolidColorBrush(color),
                Cursor = Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var icon = new TextBlock
            {
                Text = glyph,
                FontFamily = (System.Windows.Media.FontFamily)Application.Current.TryFindResource("FluentIconFontFamily"),
                FontSize = 18,
                Foreground = System.Windows.Media.Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            border.Child = icon;
            return border;
        }

        private void HideActivePhotoActionOverlay()
        {
            if (_activePhotoActionOverlay != null)
            {
                if (_activePhotoActionOverlay.Tag is Action hideAction)
                    hideAction();
                else
                    _activePhotoActionOverlay.Visibility = Visibility.Collapsed;
                _activePhotoActionOverlay = null;
            }
        }

        private void DeletePhotoFromList(CapturedImage photo)
        {
            try
            {
                capturedPhotos.Remove(photo);
                photoPageMapping.Remove(photo.Timestamp);
                if (selectedPhotoTimestamp == photo.Timestamp)
                    selectedPhotoTimestamp = null;
                UpdateCapturedPhotosDisplay();
                Console.WriteLine($"已从照片列表删除: {photo.Timestamp}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"删除照片失败: {ex.Message}");
            }
        }

        /// <summary>开始照片手动排序（按下排序按钮后进入拖拽排序模式）</summary>
        private void StartPhotoReorder(CapturedImage photo, TouchDevice touchDevice)
        {
            int idx = capturedPhotos.IndexOf(photo);
            if (idx < 0) return;
            _photoReorderSourceIndex = idx;
            _photoReorderTargetIndex = idx;
            _isReorderingPhotos = true;

            // 先创建蓝色插入指示线（CaptureMouse 会同步派发 PreviewMouseMove，
            // 此时 UpdateReorderIndicatorPosition 需要 _reorderIndicatorLine 已实例化）
            if (_reorderIndicatorLine == null)
            {
                _reorderIndicatorLine = new Border
                {
                    Height = 3,
                    CornerRadius = new CornerRadius(1.5),
                    Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4A, 0x90, 0xD9)),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Margin = new Thickness(0, 0, 0, 0),
                    IsHitTestVisible = false
                };
            }

            // 初始放置指示线（在捕获鼠标前，避免同步 MouseMove 时状态不一致）
            UpdateReorderIndicatorPosition();

            object spObj = CapturedPhotosStackPanel;
            if (spObj is StackPanel sp)
            {
                sp.CaptureMouse();
                if (touchDevice != null)
                {
                    touchDevice.Capture(sp, CaptureMode.SubTree);
                }
            }

            if (_reorderAutoScrollTimer == null)
            {
                _reorderAutoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                _reorderAutoScrollTimer.Tick += ReorderAutoScrollTimer_Tick;
            }
            _reorderAutoScrollDirection = 0;
            _reorderAutoScrollTimer.Start();
        }

        /// <summary>自动滚动计时器：在列表顶部/底部边缘时自动滚动</summary>
        private void ReorderAutoScrollTimer_Tick(object sender, EventArgs e)
        {
            if (!_isReorderingPhotos) return;
            object svObj = CapturedPhotosScrollViewer;
            if (!(svObj is ScrollViewer sv)) return;

            if (_reorderAutoScrollDirection < 0)
            {
                sv.ScrollToVerticalOffset(Math.Max(0, sv.VerticalOffset - 15));
            }
            else if (_reorderAutoScrollDirection > 0)
            {
                sv.ScrollToVerticalOffset(sv.VerticalOffset + 15);
            }
        }

        private void UpdateReorderIndicatorPosition()
        {
            if (!_isReorderingPhotos) return;
            if (_reorderIndicatorLine == null) return;
            object spObj = CapturedPhotosStackPanel;
            if (!(spObj is StackPanel sp)) return;

            if (sp.Children.Contains(_reorderIndicatorLine))
                sp.Children.Remove(_reorderIndicatorLine);

            // _photoReorderTargetIndex 是数据索引（照片在列表中的位置）
            // 转换为视觉索引（在 sp.Children 中的插入位置）
            int dataCount = 0;
            int visualInsertIndex = sp.Children.Count;
            for (int i = 0; i < sp.Children.Count; i++)
            {
                if (dataCount == _photoReorderTargetIndex)
                {
                    visualInsertIndex = i;
                    break;
                }
                // 跳过非照片元素（不应存在），计数照片按钮
                dataCount++;
            }
            if (visualInsertIndex > sp.Children.Count) visualInsertIndex = sp.Children.Count;
            sp.Children.Insert(visualInsertIndex, _reorderIndicatorLine);
        }

        /// <summary>照片列表鼠标移动：手动排序时实时调整蓝线位置 + 自动滚动</summary>
        private void CapturedPhotosStackPanel_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isReorderingPhotos || _photoReorderSourceIndex < 0) return;
            object spObj = CapturedPhotosStackPanel;
            if (!(spObj is StackPanel sp)) return;
            object svObj = CapturedPhotosScrollViewer;
            if (!(svObj is ScrollViewer sv)) return;

            System.Windows.Point pos = e.GetPosition(sp);

            // 自动滚动检测：在 ScrollViewer 视口顶部/底部边缘时滚动
            System.Windows.Point svPos = e.GetPosition(sv);
            double edgeThreshold = 50;
            if (svPos.Y < edgeThreshold)
                _reorderAutoScrollDirection = -1;
            else if (svPos.Y > sv.ActualHeight - edgeThreshold)
                _reorderAutoScrollDirection = 1;
            else
                _reorderAutoScrollDirection = 0;

            // 收集所有照片按钮（排除指示线）及其中线位置
            var photoItems = new List<(int visualIndex, double midY)>();
            for (int i = 0; i < sp.Children.Count; i++)
            {
                if (sp.Children[i] == _reorderIndicatorLine) continue;
                if (sp.Children[i] is FrameworkElement child)
                {
                    double top = child.TransformToAncestor(sp).Transform(new System.Windows.Point(0, 0)).Y;
                    double mid = top + child.ActualHeight / 2;
                    photoItems.Add((i, mid));
                }
            }

            // 计算目标插入位置（基于照片中线判定上/下）
            // targetVisualIndex 指示线应插入到 sp.Children 的位置（视觉索引）
            int targetVisualIndex = sp.Children.Count; // 默认末尾
            foreach (var item in photoItems)
            {
                // 鼠标在该照片中线以上 → 蓝线显示在该照片上方
                if (pos.Y < item.midY)
                {
                    targetVisualIndex = item.visualIndex;
                    break;
                }
            }

            int targetDataIndex = 0;
            for (int i = 0; i < targetVisualIndex; i++)
            {
                if (sp.Children[i] != _reorderIndicatorLine) targetDataIndex++;
            }

            if (targetDataIndex != _photoReorderTargetIndex)
            {
                _photoReorderTargetIndex = targetDataIndex;
                UpdateReorderIndicatorPosition();
            }
        }

        /// <summary>照片列表鼠标释放：结束手动排序并同步数据</summary>
        private void CapturedPhotosStackPanel_PreviewMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_isReorderingPhotos)
            {
                _isReorderingPhotos = false;
                _reorderAutoScrollTimer.Stop();
                _reorderAutoScrollDirection = 0;

                object spObj = CapturedPhotosStackPanel;
                if (spObj is StackPanel sp)
                {
                    if (sp.IsMouseCaptured) sp.ReleaseMouseCapture();

                    if (sp.Children.Contains(_reorderIndicatorLine))
                        sp.Children.Remove(_reorderIndicatorLine);

                    // 计算实际目标数据索引
                    // _photoReorderTargetIndex 是纯数据索引（不含指示线）
                    int actualTarget = _photoReorderTargetIndex;
                    // 源在目标之前时，移除源后目标索引需要减 1
                    if (_photoReorderSourceIndex < actualTarget) actualTarget--;

                    if (actualTarget >= 0 && actualTarget < capturedPhotos.Count && actualTarget != _photoReorderSourceIndex)
                    {
                        var photo = capturedPhotos[_photoReorderSourceIndex];
                        capturedPhotos.RemoveAt(_photoReorderSourceIndex);
                        capturedPhotos.Insert(actualTarget, photo);
                        Console.WriteLine($"照片排序：从 {_photoReorderSourceIndex} 移动到 {actualTarget}");
                    }
                }
                _photoReorderSourceIndex = -1;
                _photoReorderTargetIndex = -1;
                UpdateCapturedPhotosDisplay();
            }
            // 仅在左键点击空白区域（而非按钮上）时隐藏覆盖层
            // 注意：StackPanel 无背景，非捕获状态下仅当事件源是子元素时才会触发此处
            // 按钮自身的 PreviewMouseUp 已通过 e.Handled=true 阻止冒泡
            if (e.ChangedButton == MouseButton.Left && e.OriginalSource == sender)
            {
                HideActivePhotoActionOverlay();
            }
        }

        /// <summary>照片列表触摸移动：手动排序时实时调整蓝线位置 + 自动滚动</summary>
        private void CapturedPhotosStackPanel_PreviewTouchMove(object sender, TouchEventArgs e)
        {
            if (!_isReorderingPhotos || _photoReorderSourceIndex < 0) return;
            object spObj = CapturedPhotosStackPanel;
            if (!(spObj is StackPanel sp)) return;
            object svObj = CapturedPhotosScrollViewer;
            if (!(svObj is ScrollViewer sv)) return;

            System.Windows.Point pos = e.GetTouchPoint(sp).Position;

            // 自动滚动检测：在 ScrollViewer 视口顶部/底部边缘时滚动
            System.Windows.Point svPos = e.GetTouchPoint(sv).Position;
            double edgeThreshold = 50;
            if (svPos.Y < edgeThreshold)
                _reorderAutoScrollDirection = -1;
            else if (svPos.Y > sv.ActualHeight - edgeThreshold)
                _reorderAutoScrollDirection = 1;
            else
                _reorderAutoScrollDirection = 0;

            // 收集所有照片按钮（排除指示线）及其中线位置
            var photoItems = new List<(int visualIndex, double midY)>();
            for (int i = 0; i < sp.Children.Count; i++)
            {
                if (sp.Children[i] == _reorderIndicatorLine) continue;
                if (sp.Children[i] is FrameworkElement child)
                {
                    double top = child.TransformToAncestor(sp).Transform(new System.Windows.Point(0, 0)).Y;
                    double mid = top + child.ActualHeight / 2;
                    photoItems.Add((i, mid));
                }
            }

            int targetVisualIndex = sp.Children.Count; // 默认末尾
            foreach (var item in photoItems)
            {
                // 触摸点在该照片中线以上 → 蓝线显示在该照片上方
                if (pos.Y < item.midY)
                {
                    targetVisualIndex = item.visualIndex;
                    break;
                }
            }

            int targetDataIndex = 0;
            for (int i = 0; i < targetVisualIndex; i++)
            {
                if (sp.Children[i] != _reorderIndicatorLine) targetDataIndex++;
            }

            if (targetDataIndex != _photoReorderTargetIndex)
            {
                _photoReorderTargetIndex = targetDataIndex;
                UpdateReorderIndicatorPosition();
            }
        }

        /// <summary>照片列表触摸释放：结束手动排序并同步数据</summary>
        private void CapturedPhotosStackPanel_PreviewTouchUp(object sender, TouchEventArgs e)
        {
            if (_isReorderingPhotos)
            {
                _isReorderingPhotos = false;
                _reorderAutoScrollTimer.Stop();
                _reorderAutoScrollDirection = 0;

                object spObj = CapturedPhotosStackPanel;
                if (spObj is StackPanel sp)
                {
                    // 强制释放所有输入捕获：排序模式启动时同时 CaptureMouse + Capture(touchDevice)，
                    // 某些情况下仅释放当前 TouchDevice 仍会导致鼠标/其他触摸捕获残留，从而全局触摸失灵
                    try { sp.ReleaseAllTouchCaptures(); } catch { }
                    if (e.TouchDevice.Captured == sp) sp.ReleaseTouchCapture(e.TouchDevice);
                    if (sp.IsMouseCaptured) sp.ReleaseMouseCapture();
                    try { sp.ReleaseStylusCapture(); } catch { }

                    if (sp.Children.Contains(_reorderIndicatorLine))
                        sp.Children.Remove(_reorderIndicatorLine);

                    int actualTarget = _photoReorderTargetIndex;
                    if (_photoReorderSourceIndex < actualTarget) actualTarget--;

                    if (actualTarget >= 0 && actualTarget < capturedPhotos.Count && actualTarget != _photoReorderSourceIndex)
                    {
                        var photo = capturedPhotos[_photoReorderSourceIndex];
                        capturedPhotos.RemoveAt(_photoReorderSourceIndex);
                        capturedPhotos.Insert(actualTarget, photo);
                        Console.WriteLine($"照片排序：从 {_photoReorderSourceIndex} 移动到 {actualTarget}");
                    }
                }
                _photoReorderSourceIndex = -1;
                _photoReorderTargetIndex = -1;
                UpdateCapturedPhotosDisplay();
                // 重新注册触摸窗口，修复某些触屏设备在排序操作后出现的触摸锁死
                TouchLockFix.ReRegisterTouchWindow(this);
            }
            // 仅当触摸释放于空白区域（而非按钮上）时隐藏覆盖层
            if (e.OriginalSource == sender)
            {
                HideActivePhotoActionOverlay();
            }
        }

        private void inkCanvas_DragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent("CapturedPhoto"))
            {
                e.Effects = DragDropEffects.Copy;
                var photo = e.Data.GetData("CapturedPhoto") as CapturedImage;
                var size = ComputePhotoDisplaySize(photo);
                ShowPhotoDragIndicator(e.GetPosition(inkCanvas), size);
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }
            e.Handled = true;
        }

        private void inkCanvas_DragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent("CapturedPhoto"))
            {
                e.Effects = DragDropEffects.Copy;
                var photo = e.Data.GetData("CapturedPhoto") as CapturedImage;
                var size = ComputePhotoDisplaySize(photo);
                ShowPhotoDragIndicator(e.GetPosition(inkCanvas), size);
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }
            e.Handled = true;
        }

        private void inkCanvas_DragLeave(object sender, DragEventArgs e)
        {
            HidePhotoDragIndicator();
            e.Handled = true;
        }

        /// <summary>画板拖拽释放：在当前位置插入照片并绑定页码</summary>
        private void inkCanvas_Drop(object sender, DragEventArgs e)
        {
            HidePhotoDragIndicator();
            if (e.Data.GetDataPresent("CapturedPhoto"))
            {
                var photo = e.Data.GetData("CapturedPhoto") as CapturedImage;
                if (photo != null)
                {
                    System.Windows.Point pos = e.GetPosition(inkCanvas);
                    InsertPhotoToCanvasAtPosition(photo, pos);
                }
            }
            e.Handled = true;
        }

        /// <summary>计算照片插入画板后的实际显示尺寸（与 InsertPhotoToCanvasAtPosition 一致）</summary>
        private System.Windows.Size ComputePhotoDisplaySize(CapturedImage photo)
        {
            try
            {
                double w, h;
                if (photo != null && photo.PixelWidth > 0)
                {
                    w = photo.PixelWidth;
                    h = photo.PixelHeight;
                }
                else
                {
                    // 视频或无原始尺寸：使用 16:9 默认比例
                    w = 640;
                    h = 360;
                }

                double maxWidth = inkCanvas.ActualWidth * 0.5;
                double maxHeight = inkCanvas.ActualHeight * 0.5;
                if (maxWidth <= 0) maxWidth = 400;
                if (maxHeight <= 0) maxHeight = 300;

                double scale = Math.Min(maxWidth / w, maxHeight / h);
                if (scale < 1.0)
                {
                    w *= scale;
                    h *= scale;
                }
                return new System.Windows.Size(w, h);
            }
            catch
            {
                return new System.Windows.Size(300, 200);
            }
        }

        /// <summary>显示拖拽插入虚线指示器（使用 Adorner 确保拖拽期间可见）</summary>
        private void ShowPhotoDragIndicator(System.Windows.Point position, System.Windows.Size indicatorSize)
        {
            try
            {
                if (_photoDragInsertionAdorner == null)
                {
                    AdornerLayer layer = AdornerLayer.GetAdornerLayer(inkCanvas);
                    if (layer == null)
                    {
                        Console.WriteLine("无法获取 inkCanvas 的 AdornerLayer");
                        return;
                    }
                    _photoDragInsertionAdorner = new DragInsertionAdorner(inkCanvas);
                    layer.Add(_photoDragInsertionAdorner);
                }
                _photoDragInsertionAdorner.SetSize(indicatorSize.Width, indicatorSize.Height);
                _photoDragInsertionAdorner.SetPosition(position);
                _photoDragInsertionAdorner.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"显示拖拽指示器失败: {ex.Message}");
            }
        }

        private void HidePhotoDragIndicator()
        {
            if (_photoDragInsertionAdorner != null)
            {
                _photoDragInsertionAdorner.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>在画板指定位置插入照片并绑定到当前页码</summary>
        private async void InsertPhotoToCanvasAtPosition(CapturedImage photo, System.Windows.Point position)
        {
            try
            {
                int currentPage = GetCurrentPageIndex();

                // 多次拖入只记录最后一次插入的页面（覆盖旧映射）
                if (photoPageMapping.ContainsKey(photo.Timestamp))
                {
                    int existingPage = photoPageMapping[photo.Timestamp];
                    if (existingPage != currentPage)
                    {
                        Console.WriteLine($"照片 {photo.Timestamp} 从页面 {existingPage} 重新绑定到页面 {currentPage}");
                    }
                }

                // 不清除页面上已有的媒体内容，仅追加新照片
                // 仅更新当前照片引用（旧引用保留在画布上不受影响）

                var imageElement = new System.Windows.Controls.Image
                {
                    Source = CreateBitmapImageFromFileOrMemory(photo, forceOnLoad: !IsDocumentPhoto(photo)),
                    Width = photo.PixelWidth,
                    Height = photo.PixelHeight,
                    Name = GeneratePhotoName(),
                    Tag = photo.SourceFilePath,
                    SnapsToDevicePixels = true,
                    UseLayoutRounding = true
                };
                RenderOptimizationHelper.EnableHighQualityCaching(imageElement);

                // 缩放到合理大小（以鼠标位置为中心）
                // 文档照片无论如何都不调整缩放比例，保持原始尺寸，避免按比例缩小导致模糊
                if (!IsDocumentPhoto(photo))
                {
                    double maxWidth = inkCanvas.ActualWidth * 0.5;
                    double maxHeight = inkCanvas.ActualHeight * 0.5;
                    double scale = Math.Min(maxWidth / imageElement.Width, maxHeight / imageElement.Height);
                    if (scale < 1.0)
                    {
                        imageElement.Width *= scale;
                        imageElement.Height *= scale;
                    }
                }

                // 文档照片：瓦片化前端拼接（拖拽时以鼠标位置为长图顶部，水平居中）
                if (IsDocumentPhoto(photo))
                {
                    string docPath = StripChunkSuffix(photo.SourceFilePath);
                    var tiles = GetDocumentTiles(docPath);
                    if (tiles.Count > 0)
                    {
                        int maxW = tiles.Max(t => t.PixelWidth);
                        double tileLeft = Math.Round(Math.Max(0, position.X - maxW / 2.0));
                        double tileTop = Math.Max(0, position.Y - 20);

                        // 分批后台解码 + 插入（后台 OnLoad 完整解码，渲染线程零解码开销，画质不变）
                        var firstTileImg = await InsertDocumentTilesCoreAsync(
                            tiles, tileLeft, tileTop, currentPage, docPath, restoreAfterInsert: false);
                        if (firstTileImg != null)
                        {
                            currentPhotoImage = firstTileImg;
                            timeMachine.CommitElementInsertHistory(firstTileImg);
                        }
                        selectedPhotoTimestamp = tiles[0].Timestamp;
                        UpdateCapturedPhotosDisplay();
                        SaveDocumentPageIfNeeded(currentPage);
                        Console.WriteLine($"文档照片瓦片化（拖拽）插入完成: {tiles.Count} 张, 文档: {docPath}");
                        ShowNotificationAsync($"文档照片插入完成（{tiles.Count} 张）", true);
                        return;
                    }
                }

                double left = position.X - imageElement.Width / 2;
                double top = position.Y - imageElement.Height / 2;
                if (left < 0) left = 0;
                if (top < 0) top = 0;

                InkCanvas.SetLeft(imageElement, left);
                InkCanvas.SetTop(imageElement, top);
                inkCanvas.Children.Add(imageElement);

                currentPhotoImage = imageElement;
                photoPageMapping[photo.Timestamp] = currentPage;
                Console.WriteLine($"照片已通过拖拽插入到页面 {currentPage}，位置({left},{top})");

                if (IsDocumentPhoto(photo))
                {
                    pageDocumentMapping[currentPage] = StripChunkSuffix(photo.SourceFilePath);
                }

                timeMachine.CommitElementInsertHistory(imageElement);

                // 自动框选拖入的照片，便于直接拖动/缩放调整
                SelectInsertedElement(imageElement);

                selectedPhotoTimestamp = photo.Timestamp;
                UpdateCapturedPhotosDisplay();

                // 文档照片插入后，保存当前页全部内容
                if (IsDocumentPhoto(photo))
                {
                    SaveDocumentPageIfNeeded(currentPage);
                }
            }
            catch (Exception ex)
            {
                MessageBoxHelper.Show($"拖拽插入照片失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task<System.Windows.Controls.Image> InsertDocumentTilesCoreAsync(
            List<CapturedImage> tiles, double left, double topStart, int currentPage, string docPath, bool restoreAfterInsert)
        {
            int tileTotal = tiles.Count;
            int tileDone = 0;
            const int batchSize = 4;
            // 预解码内存护栏：累计已解码像素超过该值后，剩余瓦片退回 OnDemand（渲染时解码），
            // 防止极端大文档（数百页）一次性驻留全部解码位图导致内存失控。
            // 由 1.5GB 降为 512MB：常用文档预解码足够，超大文档超出部分按需解码，峰值内存显著下降
            const long maxPrewarmBytes = 512 * 1024 * 1024;
            long prewarmedBytes = 0;

            System.Windows.Controls.Image firstImg = null;
            double top = topStart;

            for (int ti = 0; ti < tileTotal; ti++)
            {
                // 用户已切走页面：中止插入，剩余瓦片不再添加
                if (GetCurrentPageIndex() != currentPage)
                {
                    Console.WriteLine($"插入文档瓦片时检测到页面切换，中止剩余插入: {docPath}（已完成 {tileDone}/{tileTotal}）");
                    break;
                }

                var tile = tiles[ti];

                System.Windows.Media.Imaging.BitmapImage source;
                if (prewarmedBytes < maxPrewarmBytes)
                {
                    // 后台线程完整解码（OnLoad + Freeze），分辨率与原文件一致，UI/渲染线程零解码开销
                    source = await System.Threading.Tasks.Task.Run(
                        () => CreateBitmapImageFromFileOrMemory(tile, forceOnLoad: true));
                    try { prewarmedBytes += (long)source.PixelWidth * source.PixelHeight * 4; } catch { }
                }
                else
                {
                    // 超出预解码护栏：退回 OnDemand，渲染时再解码
                    source = CreateBitmapImageFromFileOrMemory(tile);
                }

                var tileImg = new System.Windows.Controls.Image
                {
                    Source = source,
                    Width = tile.PixelWidth,
                    Height = tile.PixelHeight,
                    Name = GeneratePhotoName(),
                    Tag = tile.SourceFilePath,
                    SnapsToDevicePixels = true,
                    UseLayoutRounding = true
                };
                System.Windows.Media.RenderOptions.SetBitmapScalingMode(tileImg, System.Windows.Media.BitmapScalingMode.HighQuality);
                InkCanvas.SetLeft(tileImg, left);
                InkCanvas.SetTop(tileImg, Math.Round(top));
                inkCanvas.Children.Add(tileImg);

                if (firstImg == null) firstImg = tileImg;

                // 所有瓦片的时间戳关联到同一页码，点击任意瓦片都能跳转到正确页面
                photoPageMapping[tile.Timestamp] = currentPage;
                top += tile.PixelHeight;
                tileDone++;

                // 每批插入后让出 UI 线程处理渲染与输入，并反馈进度
                if (tileDone % batchSize == 0)
                {
                    ShowNotificationAsync($"正在插入文档照片 {tileDone}/{tileTotal}", true);
                    try { inkCanvas.UpdateLayout(); } catch { }
                    await System.Threading.Tasks.Task.Delay(1);
                }
            }

            // 记录文档页关联（使用原始文档路径，不含块序号），供后续保存/恢复使用
            pageDocumentMapping[currentPage] = docPath;

            // 文档页保存/恢复：点击插入路径需要恢复该页之前保存的笔迹
            if (restoreAfterInsert && GetCurrentPageIndex() == currentPage)
            {
                bool restored = RestoreDocumentPageIfAvailable(currentPage);
                if (!restored)
                {
                    SaveDocumentPageIfNeeded(currentPage);
                }
            }

            return firstImg;
        }

        private bool IsDocumentPhoto(CapturedImage photo)
        {
            // 分块照片的来源路径带 "#块序号"，剥离后按文档识别
            return photo != null && IsDocumentFilePath(StripChunkSuffix(photo.SourceFilePath));
        }

        private async void InsertPhotoToCanvas(CapturedImage photo)
        {
            try
            {
                // 去重判断：检查当前页面是否已经有该照片
                int currentPage = GetCurrentPageIndex();
                
                if (photoPageMapping.ContainsKey(photo.Timestamp))
                {
                    int existingPage = photoPageMapping[photo.Timestamp];
                    
                    // 如果照片已经存在于当前页面，则不再插入
                    if (existingPage == currentPage)
                    {
                        Console.WriteLine($"照片 {photo.Timestamp} 已经存在于当前页面 {currentPage}，跳过插入操作");
                        return;
                    }
                    else
                    {
                        // 如果照片存在于其他页面，更新映射关系到当前页面
                        photoPageMapping[photo.Timestamp] = currentPage;
                        Console.WriteLine($"照片 {photo.Timestamp} 从页面 {existingPage} 移动到页面 {currentPage}");
                    }
                }
                
                if (HasPhotoOnCurrentPage() || HasCameraFrameOnCurrentPage())
                {
                    Console.WriteLine($"当前页面 {currentPage} 已有照片或摄像头画面，将移除现有元素并插入新照片");
                    
                    if (currentPhotoImage != null)
                    {
                        inkCanvas.Children.Remove(currentPhotoImage);
                        currentPhotoImage = null;
                    }
                    
                    if (currentCameraImage != null)
                    {
                        inkCanvas.Children.Remove(currentCameraImage);
                        currentCameraImage = null;
                    }
                    
                    ClearPhotoElementsFromCanvas();
                    
                    ClearCameraElementsFromCanvas();
                }

                var imageElement = new System.Windows.Controls.Image
                {
                    Source = CreateBitmapImageFromFileOrMemory(photo, forceOnLoad: !IsDocumentPhoto(photo)),
                    Width = photo.PixelWidth,
                    Height = photo.PixelHeight,
                    Name = GeneratePhotoName(),
                    Tag = photo.SourceFilePath,
                    SnapsToDevicePixels = true,
                    UseLayoutRounding = true
                };
                RenderOptimizationHelper.EnableHighQualityCaching(imageElement);

                if (IsDocumentPhoto(photo))
                {
                    // 文档照片：瓦片化前端拼接
                    // 从源文件路径剥离块序号，获取原始文档路径
                    string docPath = StripChunkSuffix(photo.SourceFilePath);

                    // 该文档的瓦片已经存在于当前页 → 跳过
                    if (HasDocumentTilesOnCurrentPage(docPath))
                    {
                        Console.WriteLine($"文档照片 {docPath} 已存在于当前页面 {currentPage}，跳过重复插入");
                        selectedPhotoTimestamp = photo.Timestamp;
                        UpdateCapturedPhotosDisplay();
                        return;
                    }

                    if (currentPhotoImage != null) { inkCanvas.Children.Remove(currentPhotoImage); currentPhotoImage = null; }
                    if (currentCameraImage != null) { inkCanvas.Children.Remove(currentCameraImage); currentCameraImage = null; }
                    ClearPhotoElementsFromCanvas();
                    ClearCameraElementsFromCanvas();

                    var tiles = GetDocumentTiles(docPath);
                    if (tiles.Count == 0)
                    {
                        // 未找到该文档的分块瓦片（如单块文档），退化到单张插入：仅设置位置，交由统一逻辑添加
                        Console.WriteLine($"未找到文档 {docPath} 的分块瓦片，退化到单张插入");
                        CenterAndScaleDocumentPhoto(imageElement);
                    }
                    else
                    {
                        // 该文档的瓦片已存在 → 已有去重逻辑，此处直接异步插入
                        // 计算所有瓦片的最大宽度，以此为基准水平居中
                        int maxW = tiles.Max(t => t.PixelWidth);
                        double canvasWidth = inkCanvas.ActualWidth;
                        if (canvasWidth <= 0) canvasWidth = SystemParameters.PrimaryScreenWidth;
                        double left = Math.Round(Math.Max(0, (canvasWidth - maxW) / 2.0));

                        // 分批后台解码 + 插入（后台 OnLoad 完整解码，渲染线程零解码开销，画质不变）
                        var firstImg = await InsertDocumentTilesCoreAsync(
                            tiles, left, 0, currentPage, docPath, restoreAfterInsert: true);
                        if (firstImg != null)
                        {
                            currentPhotoImage = firstImg;
                            timeMachine.CommitElementInsertHistory(firstImg);
                        }

                        Console.WriteLine($"文档照片瓦片化插入完成: {tiles.Count} 张, 文档: {docPath}");

                        selectedPhotoTimestamp = tiles[0].Timestamp;
                        UpdateCapturedPhotosDisplay();

                        try { inkCanvas.UpdateLayout(); } catch { }
                        Console.WriteLine($"文档照片瓦片已成功插入白板: {docPath}");
                        ShowNotificationAsync($"文档照片插入完成（{tiles.Count} 张）", true);
                        return; // 已处理完毕，跳过后续单张照片逻辑
                    }
                }
                else
                {
                    // 非文档照片（拍照 / 视频展台拍摄）：居中缩放延后到下方布局完成后执行，
                    // 此处只给一个左上角基准位置，避免用尚未生效的画布尺寸算出负偏移。
                    InkCanvas.SetLeft(imageElement, 0);
                    InkCanvas.SetTop(imageElement, 0);
                }

                // 添加到画布（非文档照片，或文档照片退化到单张插入时执行到这里）
                inkCanvas.Children.Add(imageElement);

                // 强制立即布局与渲染，避免新建页面插入的图片不显示
                try
                {
                    imageElement.UpdateLayout();
                    inkCanvas.UpdateLayout();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"照片插入后布局更新失败: {ex.Message}");
                }

                if (!IsDocumentPhoto(photo))
                {
                    CenterAndFitMedia(imageElement);
                }

                currentPhotoImage = imageElement;

                photoPageMapping[photo.Timestamp] = currentPage;
                Console.WriteLine($"照片已记录到页码: {currentPage}");

                // 记录文档页关联（单张文档照片时使用原始路径；非文档照片无此关联）
                if (IsDocumentPhoto(photo))
                {
                    pageDocumentMapping[currentPage] = StripChunkSuffix(photo.SourceFilePath);
                }

                timeMachine.CommitElementInsertHistory(imageElement);

                Console.WriteLine($"照片已成功插入白板: {photo.Timestamp}");

                // 自动框选新插入的照片，便于直接拖动/缩放调整
                SelectInsertedElement(imageElement);

                selectedPhotoTimestamp = photo.Timestamp;
                UpdateCapturedPhotosDisplay();

                // 文档照片插入后，若该页此前已有保存的笔迹/元素，则优先恢复；否则保存当前页
                if (IsDocumentPhoto(photo))
                {
                    bool restored = RestoreDocumentPageIfAvailable(currentPage);
                    if (!restored)
                    {
                        SaveDocumentPageIfNeeded(currentPage);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBoxHelper.Show($"插入照片失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        #endregion

        private void AutoCalculatePhotoAreaHeight()
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (VideoPresenterSidebar.ActualHeight <= 0) return;
                        object capturedPhotosScrollViewerObject = CapturedPhotosScrollViewer;
                        object capturedPhotosBorderObject = CapturedPhotosBorder;
                        object capturedPhotosTitleTextBlockObject = CapturedPhotosTitleTextBlock;

                        if (!(capturedPhotosScrollViewerObject is ScrollViewer capturedPhotosScrollViewer) ||
                            !(capturedPhotosBorderObject is Border capturedPhotosBorder) ||
                            !(capturedPhotosTitleTextBlockObject is TextBlock capturedPhotosTitleTextBlock))
                        {
                            return;
                        }

                        double borderInnerHeight = capturedPhotosBorder.ActualHeight
                                                   - capturedPhotosBorder.Padding.Top
                                                   - capturedPhotosBorder.Padding.Bottom;

                        if (borderInnerHeight <= 0) return;

                        double titleHeight = capturedPhotosTitleTextBlock.ActualHeight
                                             + capturedPhotosTitleTextBlock.Margin.Top
                                             + capturedPhotosTitleTextBlock.Margin.Bottom;

                        double maxScrollViewerHeight = borderInnerHeight - titleHeight;

                        if (maxScrollViewerHeight > 0)
                        {
                            capturedPhotosScrollViewer.MaxHeight = maxScrollViewerHeight;
                        }

                        Console.WriteLine($"照片区域高度计算完成: 照片区域高度={maxScrollViewerHeight}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"自动计算照片区域高度失败: {ex.Message}");
                    }
                }), System.Windows.Threading.DispatcherPriority.Background);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"自动计算照片区域高度失败: {ex.Message}");
            }
        }

        private void InitializeCameraDeviceManager()
        {
            cameraDeviceManager = new CameraDeviceManager(this);
            cameraDeviceManager.RefreshCameraDevices();
            
            cameraFrameTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(33) // ~30fps
            };
            cameraFrameTimer.Tick += CameraFrameTimer_Tick;
            
            UpdateCapturePhotoButtonState();
        }

        // 摄像头控制按钮功能已移除，仅保留设备选择功能

        // 插入摄像头画面到白板
        // 注意：方法体没有任何 await（原先的 async 修饰会在部分编译器配置下报 CS1998），保持同步
        public void InsertCameraFrameToCanvas()
        {
            if (cameraDeviceManager == null) return;

            int currentPage = GetCurrentPageIndex();
            if (cameraFramesByPage.TryGetValue(currentPage, out var existing) && existing != null)
            {
                if (!inkCanvas.Children.Contains(existing))
                {
                    if (HasPhotoOnCurrentPage() || HasCameraFrameOnCurrentPage())
                    {
                        Console.WriteLine($"当前页面 {currentPage} 已有照片或摄像头画面，将切换到下一页插入");
                        // 如果当前页面已有照片或摄像头画面，切换到下一页插入
                        SwitchToNextBoardAndInsertCameraFrame();
                        return;
                    }
                    
                    currentCameraImage = existing;
                    inkCanvas.Children.Add(existing);
                }
                else
                {
                    currentCameraImage = existing;
                }
                cameraFrameTimer?.Start();
                UpdateCapturePhotoButtonState();
                try { cameraDeviceManager?.BindCurrentCameraToPage(currentPage); } catch (Exception ex) { Console.WriteLine($"绑定摄像头设备到页码 {currentPage} 失败: {ex.Message}"); }
                try { cameraDeviceManager?.HandlePageChanged(GetCurrentPageIndex()); } catch (Exception ex) { Console.WriteLine($"插入摄像头画面后刷新设备选中显示失败: {ex.Message}"); }
                return;
            }

            // 直接切换到下一页插入，不再判断当前页面是否有内容
            Console.WriteLine($"直接切换到下一页插入摄像头画面");
            SwitchToNextBoardAndInsertCameraFrame();
        }

        public bool HasCameraFrameOnCurrentPage()
        {
            // 首先检查currentCameraImage引用
            if (currentCameraImage != null) return true;
            
            // 如果currentCameraImage为null，再检查画布上是否有摄像头画面元素
            if (inkCanvas != null)
            {
                foreach (var child in inkCanvas.Children)
                {
                    if (child is System.Windows.Controls.Image image && 
                        image.Name != null && 
                        image.Name.StartsWith("camera_"))
                    {
                        // 找到摄像头画面元素，更新currentCameraImage引用
                        currentCameraImage = image;
                        return true;
                    }
                }
            }
            
            return false;
        }
        
        public void UpdateCapturePhotoButtonState()
        {
            if (BtnCapturePhoto == null) return;

            bool hasCameraFrame = HasCameraFrameOnCurrentPage();
            BtnCapturePhoto.IsEnabled = hasCameraFrame;

            if (hasCameraFrame)
            {
                BtnCapturePhoto.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.SkyBlue);
            }
            else
            {
                BtnCapturePhoto.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(160, 160, 160));
            }
        }
        
        public void BtnClearAllContent_Click(object sender, RoutedEventArgs e)
        {
            var notificationWindow = new YesOrNoNotificationWindow(
                "确定要清除所有白板内容吗？此操作不可恢复。",
                yesAction: () =>
                {
                    try
                    {
                        ClearAllWhiteboardContent();
                        ShowNotificationAsync("所有内容已清除", true);
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile($"清除所有内容失败: {ex.Message}", LogHelper.LogType.Error);
                        MessageBoxHelper.Show($"清除内容时发生错误: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                },
                noAction: () => { });

            Helpers.WindowMemoryHelper.ReleaseOnClose(notificationWindow);
            notificationWindow.Show();
        }

        // 导入文档按钮点击事件：先查本地转换缓存，需要转换时再由 document-viewer 插件处理
        public void BtnImportDocument_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Filter = "Office 文档|*.docx;*.xls;*.xlsx;*.pdf|Word 文档|*.docx|Excel 工作簿|*.xls;*.xlsx|PDF 文档|*.pdf|所有文件|*.*",
                    Title = "选择要导入的文档",
                    Multiselect = false
                };
                if (dialog.ShowDialog(this) == true)
                {
                    // 先查找本地转换缓存：已转换且未修改则直接加载照片；未转换或已修改则自动转换
                    OpenDocumentWithPhotoCache(dialog.FileName);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"导入文档失败: {ex.Message}", LogHelper.LogType.Error);
                MessageBoxHelper.Show($"导入文档时发生错误: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ClearAllWhiteboardContent()
        {
            // 1. 清除摄像头设备选中状态并停止摄像头
            try
            {
                cameraDeviceManager?.ClearDeviceSelection();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"清除摄像头设备选中状态失败: {ex.Message}");
            }

            cameraFrameTimer?.Stop();

            for (int i = 0; i < TimeMachineHistories.Length; i++)
            {
                TimeMachineHistories[i] = null;
            }

            timeMachine?.ClearStrokeHistory();

            // 5. 清除当前画布上的所有墨迹和元素
            _currentCommitType = CommitReason.ClearingCanvas;
            inkCanvas.Strokes.Clear();
            inkCanvas.Children.Clear();
            _currentCommitType = CommitReason.UserInput;

            CurrentWhiteboardIndex = 1;
            WhiteboardTotalCount = 1;

            TimeMachineHistories[1] = new TimeMachineHistory[0];

            // 8. 清除照片列表和页面映射（含文档页映射，否则关闭时会把空画布误存进文档保存文件）
            capturedPhotos.Clear();
            photoPageMapping.Clear();
            pageDocumentMapping.Clear();
            selectedPhotoTimestamp = null;

            cameraFramesByPage.Clear();
            currentCameraImage = null;
            currentPhotoImage = null;
            // 释放摄像头帧缓冲（含 WriteableBitmap），避免清空画布后仍长期占着一整帧像素内存
            cameraFrameBuffer.Reset();

            ElementsInitialHistory.Clear();

            // 10. 恢复默认画笔状态（如果在白板模式下），不展开墨迹选项面板
            if (currentMode == 1)
            {
                try
                {
                    loadPenCanvas();
                    if (!PluginInkPreviewSuppressed)
                        inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                    drawingShapeMode = 0;
                    forceEraser = false;
                    forcePointEraser = false;
                    InkCanvas_EditingModeChanged(inkCanvas, null);
                    CancelSingleFingerDragMode();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"恢复默认画笔状态失败: {ex.Message}");
                }
            }

            UpdateCapturedPhotosDisplay();
            UpdateIndexInfoDisplay();
            UpdateCapturePhotoButtonState();

            // 13. 确保导航至第一页并恢复页面内容
            try
            {
                RestoreStrokes(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"恢复第一页内容失败: {ex.Message}");
            }

            Console.WriteLine("所有白板内容已清除并恢复至默认状态");
        }

        public bool HasPhotoOnCurrentPage()
        {
            // 首先检查currentPhotoImage引用
            if (currentPhotoImage != null) return true;
            
            // 如果currentPhotoImage为null，再检查画布上是否有照片元素
            if (inkCanvas != null)
            {
                foreach (var child in inkCanvas.Children)
                {
                    if (child is System.Windows.Controls.Image image && 
                        image.Name != null && 
                        image.Name.StartsWith("photo_"))
                    {
                        // 找到照片元素，更新currentPhotoImage引用
                        currentPhotoImage = image;
                        return true;
                    }
                }
            }
            
            return false;
        }

        private BitmapImage CreateBitmapImageFromFileOrMemory(CapturedImage photo, bool forceOnLoad = false)
        {
            try
            {
                if (!string.IsNullOrEmpty(photo.FilePath) && File.Exists(photo.FilePath))
                {
                    // 分块照片量很大时使用 OnDemand 仅在渲染时解码像素，避免内存激增。
                    // 单张照片插入（forceOnLoad=true）必须 OnLoad 立即完整解码并冻结：
                    // 否则 OnDemand 会延迟到渲染线程异步解码，若插入后相机被停掉、UI 不再产生新的
                    // 渲染失效，异步解码完成的像素就永远不会被绘制，表现就是"页面翻过去了但画板上没有照片"。
                    BitmapCacheOption cacheOption = forceOnLoad ? BitmapCacheOption.OnLoad : BitmapCacheOption.OnDemand;

                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.UriSource = new Uri(photo.FilePath, UriKind.Absolute);
                    bi.CacheOption = cacheOption;
                    bi.EndInit();
                    bi.Freeze();
                    return bi;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"从文件加载照片失败 [{photo.FilePath}]: {ex.Message}");
            }

            // 文件不存在或加载失败时，从内存图像创建一份在 UI 线程完整初始化的冻结副本，
            // 避免后台线程创建的 BitmapImage 直接作为 Source 时出现渲染延迟或不显示的问题。
            try
            {
                if (photo.Image != null && photo.Image.PixelWidth > 0)
                {
                    BitmapCacheOption memoryCacheOption = forceOnLoad ? BitmapCacheOption.OnLoad : BitmapCacheOption.OnDemand;

                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(photo.Image));
                    using (var ms = new System.IO.MemoryStream())
                    {
                        encoder.Save(ms);
                        ms.Position = 0;
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.StreamSource = ms;
                        bi.CacheOption = memoryCacheOption;
                        bi.EndInit();
                        bi.Freeze();
                        return bi;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"从内存复制照片失败: {ex.Message}");
            }

            return photo.Image;
        }

        private string SaveBitmapImageToPhotoFile(BitmapImage image, string sourceFilePath = null)
        {
            try
            {
                string baseDir = Settings.Automation.AutoSavedStrokesLocation + @"\Auto Saved - Photos";
                if (Settings.Automation.IsSaveScreenshotsInDateFolders)
                {
                    baseDir += @"\" + DateTime.Now.ToString("yyyy-MM-dd");
                }
                if (!Directory.Exists(baseDir)) Directory.CreateDirectory(baseDir);
                string suffix = string.IsNullOrEmpty(sourceFilePath)
                    ? string.Empty
                    : "_" + System.IO.Path.GetFileNameWithoutExtension(sourceFilePath);
                string fileName = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss-fff") + suffix + ".png";
                string path = System.IO.Path.Combine(baseDir, fileName);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
                {
                    encoder.Save(fs);
                }
                // 文档照片：写入 .src 伴随文件记录原始文档路径，以便重启后恢复 SourceFilePath
                // （分块照片的路径带 "#块序号"，剥离后仍识别为文档，保证写入 .src）
                if (!string.IsNullOrEmpty(sourceFilePath) && IsDocumentFilePath(StripChunkSuffix(sourceFilePath)))
                {
                    try
                    {
                        File.WriteAllText(path + ".src", sourceFilePath);
                    }
                    catch { }
                }
                return path;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"保存照片失败: {ex.Message}");
                return null;
            }
        }

        private void LoadSavedPhotosToSidebar()
        {
            try
            {
                string baseDir = Settings.Automation.AutoSavedStrokesLocation + @"\Auto Saved - Photos";
                var dirs = new List<string>();
                if (Directory.Exists(baseDir))
                {
                    dirs.Add(baseDir);
                    try
                    {
                        foreach (var d in Directory.GetDirectories(baseDir)) dirs.Add(d);
                    }
                    catch { }
                }
                foreach (var dir in dirs)
                {
                    foreach (var file in Directory.GetFiles(dir, "*.png"))
                    {
                        try
                        {
                            // 去重：跳过已加载的照片（按 FilePath 匹配）
                            if (capturedPhotos.Any(p => !string.IsNullOrEmpty(p.FilePath) &&
                                string.Equals(p.FilePath, file, StringComparison.OrdinalIgnoreCase)))
                                continue;

                            var bi = new BitmapImage();
                            bi.BeginInit();
                            bi.UriSource = new Uri(file, UriKind.Absolute);
                            bi.CacheOption = BitmapCacheOption.OnLoad;
                            bi.EndInit();
                            bi.Freeze();

                            string sourceFilePath = null;
                            try
                            {
                                string srcFile = file + ".src";
                                if (File.Exists(srcFile))
                                {
                                    sourceFilePath = File.ReadAllText(srcFile).Trim();
                                    if (string.IsNullOrEmpty(sourceFilePath)) sourceFilePath = null;
                                }
                            }
                            catch { }

                            if (!string.IsNullOrEmpty(sourceFilePath) &&
                                capturedPhotos.Any(p => !string.IsNullOrEmpty(p.SourceFilePath) &&
                                    string.Equals(p.SourceFilePath, sourceFilePath, StringComparison.OrdinalIgnoreCase)))
                                continue;

                            var ci = sourceFilePath != null
                                ? new CapturedImage(bi, file, sourceFilePath)
                                : new CapturedImage(bi, file);
                            capturedPhotos.Insert(0, ci);
                        }
                        catch { }
                    }
                }
                UpdateCapturedPhotosDisplay();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"加载已保存照片失败: {ex.Message}");
            }
        }

        private List<UIElement> GetRotatableElementsOnCurrentPage()
        {
            var rotatableElements = new List<UIElement>();

            foreach (var element in inkCanvas.Children)
            {
                if (element is System.Windows.Controls.Image imageElement)
                {
                    if (imageElement.Name.StartsWith("camera_") || 
                        imageElement.Name.StartsWith("photo_") || 
                        imageElement.Name.StartsWith("img_"))
                    {
                        rotatableElements.Add(imageElement);
                    }
                }
                else if (element is MediaElement mediaElement)
                {
                    if (mediaElement.Name.StartsWith("media_"))
                    {
                        rotatableElements.Add(mediaElement);
                    }
                }
            }

            return rotatableElements;
        }
        
        // 检测当前页面是否有摄像头画面或照片（两者只要有一种就返回true）
        public bool HasCameraFrameOrPhotoOnCurrentPage()
        {
            return HasCameraFrameOnCurrentPage() || HasPhotoOnCurrentPage();
        }

        private void ClearPhotoElementsFromCanvas()
        {
            try
            {
                if (inkCanvas == null) return;
                
                var photoElements = new List<System.Windows.Controls.Image>();
                
                foreach (var child in inkCanvas.Children)
                {
                    if (child is System.Windows.Controls.Image image && 
                        image.Name != null && 
                        image.Name.StartsWith("photo_"))
                    {
                        photoElements.Add(image);
                    }
                }
                
                foreach (var photoElement in photoElements)
                {
                    inkCanvas.Children.Remove(photoElement);
                }
                
                currentPhotoImage = null;
                
                Console.WriteLine($"已清除画布上的 {photoElements.Count} 个照片元素");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"清除照片元素失败: {ex.Message}");
            }
        }

        private void HandlePhotoDisplayOnPageChange(int newPageIndex)
        {
            try
            {
                // 若当前页为文档页且已从文件恢复完整内容，则不再重复插入照片，仅同步侧栏选中
                if (pageDocumentMapping.TryGetValue(newPageIndex, out string docSourcePath) &&
                    !string.IsNullOrEmpty(docSourcePath))
                {
                    string folderPath = GetDocumentPageFolderPath(docSourcePath);
                    string baseFilePath = FindDocumentPageBasePath(folderPath, newPageIndex);
                    if (baseFilePath != null)
                    {
                        var photo = capturedPhotos.FirstOrDefault(p =>
                            !string.IsNullOrEmpty(p.SourceFilePath) &&
                            string.Equals(p.SourceFilePath, docSourcePath, StringComparison.OrdinalIgnoreCase));
                        if (photo != null)
                        {
                            selectedPhotoTimestamp = photo.Timestamp;
                            UpdateCapturedPhotosDisplay();
                            Console.WriteLine($"页码 {newPageIndex} 的文档页已从文件恢复，跳过重复插入照片");
                            return;
                        }
                    }
                }

                if (currentPhotoImage != null)
                {
                    inkCanvas.Children.Remove(currentPhotoImage);
                    currentPhotoImage = null;
                }

                bool hasPhotoOnNewPage = false;

                // 遍历photoPageMapping字典，查找与新页面关联的照片
                foreach (var kvp in photoPageMapping)
                {
                    if (kvp.Value == newPageIndex)
                    {
                        hasPhotoOnNewPage = true;

                        var photo = capturedPhotos.FirstOrDefault(p => p.Timestamp.Equals(kvp.Key));
                        if (photo != null)
                        {
                            InsertPhotoToCanvas(photo);
                            Console.WriteLine($"页码 {newPageIndex} 上的照片已恢复显示");
                            selectedPhotoTimestamp = photo.Timestamp;
                            UpdateCapturedPhotosDisplay();
                        }
                        break; // 每个页面最多只能有一张照片
                    }
                }

                if (!hasPhotoOnNewPage)
                {
                    Console.WriteLine($"页码 {newPageIndex} 上没有关联的照片");
                    selectedPhotoTimestamp = null;
                    UpdateCapturedPhotosDisplay();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"处理页面切换时的照片显示失败: {ex.Message}");
            }
        }

        public int GetCurrentPageIndex()
        {
            return CurrentWhiteboardIndex;
        }

        public void SwitchToNextBoardAndInsertCameraFrame()
        {
            try
            {
                // 直接调用BtnWhiteBoardAdd_Click方法，确保能正确添加新页面
                BtnWhiteBoardAdd_Click(null, null);
                int targetPage = GetCurrentPageIndex();
                
                // 延迟一小段时间确保白板切换完成，然后直接插入摄像头画面，避免递归调用
                System.Threading.Tasks.Task.Delay(300).ContinueWith(_ =>
                {
                    Dispatcher.BeginInvoke(new Action(async () =>
                    {
                        if (cameraDeviceManager == null) return;

                        if (GetCurrentPageIndex() != targetPage)
                        {
                            SwitchToPage(targetPage);
                        }

                        int currentPage = targetPage;
                        if (cameraFramesByPage.TryGetValue(currentPage, out var existing) && existing != null)
                        {
                            if (!inkCanvas.Children.Contains(existing))
                            {
                                currentCameraImage = existing;
                                inkCanvas.Children.Add(existing);
                            }
                            else
                            {
                                currentCameraImage = existing;
                            }
                            cameraFrameTimer?.Start();
                            UpdateCapturePhotoButtonState();
                            try { cameraDeviceManager?.BindCurrentCameraToPage(currentPage); } catch (Exception ex) { Console.WriteLine($"绑定摄像头设备到页码 {currentPage} 失败: {ex.Message}"); }
                            try { cameraDeviceManager?.HandlePageChanged(currentPage); } catch (Exception ex) { Console.WriteLine($"插入摄像头画面后刷新设备选中显示失败: {ex.Message}"); }
                            return;
                        }

                        ClearCameraElementsFromCanvas();

                        bool frameInserted = false;
                        for (int i = 0; i < 5; i++)
                        {
                            var frame = cameraDeviceManager.GetFrameCopy();
                            if (frame != null)
                            {
                                // 直接在UI线程上执行插入操作
                                // 转换Bitmap到BitmapImage
                                var bitmapImage = await Task.Run(() =>
                                {
                                    using (var memoryStream = new MemoryStream())
                                    {
                                        frame.Save(memoryStream, System.Drawing.Imaging.ImageFormat.Png);
                                        memoryStream.Position = 0;

                                        var bitmap = new BitmapImage();
                                        bitmap.BeginInit();
                                        bitmap.StreamSource = memoryStream;
                                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                                        bitmap.EndInit();
                                        bitmap.Freeze();

                                        return bitmap;
                                    }
                                });

                                currentCameraImage = new System.Windows.Controls.Image
                                {
                                    Source = bitmapImage,
                                    Width = bitmapImage.PixelWidth,
                                    Height = bitmapImage.PixelHeight,
                                    Name = "camera_" + DateTime.Now.ToString("yyyyMMdd_HH_mm_ss_fff")
                                };

                                CenterAndScaleElement(currentCameraImage);

                                InkCanvas.SetLeft(currentCameraImage, 0);
                                InkCanvas.SetTop(currentCameraImage, 0);
                                inkCanvas.Children.Add(currentCameraImage);

                                timeMachine.CommitElementInsertHistory(currentCameraImage);
                                try
                                {
                                    cameraFramesByPage[currentPage] = currentCameraImage;
                                    cameraDeviceManager?.BindCurrentCameraToPage(currentPage);
                                }
                                catch { }

                                frame.Dispose();
                                frameInserted = true;
                                cameraFrameTimer?.Start();
                                UpdateCapturePhotoButtonState();
                                break;
                            }
                            await System.Threading.Tasks.Task.Delay(500);
                        }

                        if (!frameInserted)
                        {
                            Console.WriteLine("无法获取摄像头画面，可能是摄像头未初始化完成");
                        }

                        try
                        {
                            cameraDeviceManager?.HandlePageChanged(currentPage);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"插入摄像头画面后刷新设备选中显示失败: {ex.Message}");
                        }
                    }));
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"切换到下一页并插入摄像头画面失败: {ex.Message}");
            }
        }
        
        public async void SwitchToNextBoardAndInsertPhoto(CapturedImage photo)
        {
            try
            {
                // 直接调用BtnWhiteBoardAdd_Click方法，确保能正确添加新页面
                BtnWhiteBoardAdd_Click(null, null);
                int targetPage = GetCurrentPageIndex();
                
                await System.Threading.Tasks.Task.Delay(300);

                if (GetCurrentPageIndex() != targetPage)
                {
                    SwitchToPage(targetPage);
                }

                InsertPhotoToCanvas(photo);

                // 插入后同步一次摄像头设备侧栏选中显示（仅视觉同步，不触发逻辑）
                try
                {
                    cameraDeviceManager?.HandlePageChanged(targetPage);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"插入照片后刷新摄像头设备选中显示失败: {ex.Message}");
                }

                // 插入后再次同步侧栏选中显示，保证首次插入场景视觉稳定
                try
                {
                    UpdatePhotoSelectionIndicators();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"插入照片后刷新侧栏选中显示失败: {ex.Message}");
                }
            }
            catch (Exception ex)
            {
                MessageBoxHelper.Show($"切换到下一页并插入照片失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        public void SwitchToPage(int pageIndex)
        {
            try
            {
                int currentPage = GetCurrentPageIndex();
                if (pageIndex != currentPage)
                {
                    // 跳转页面前先排空残留输入并开启过渡窗口，再取消进行中笔画，避免卡顿时延迟提交的笔迹落到错误的页面
                    BeginBoardModeSwitch();
                    CancelInProgressStroke();

                    SaveStrokes(false);
                    SaveDocumentPageIfNeeded(currentPage);

                    ClearStrokes(true);

                    currentCameraImage = null;
                    currentPhotoImage = null;

                    CurrentWhiteboardIndex = pageIndex;

                    // 优先尝试恢复文档页；未恢复再尝试会话恢复与墨迹历史
                    bool documentRestored = false;
                    try { documentRestored = RestoreDocumentPageIfAvailable(pageIndex); } catch { }
                    if (!documentRestored)
                    {
                        try { RestorePageFromDiskIfAvailable(pageIndex); } catch { }
                        RestoreStrokes(false);
                    }

                    HandlePhotoDisplayOnPageChange(pageIndex);
                    // 再次仅刷新侧栏选中状态，确保视觉完全同步
                    UpdatePhotoSelectionIndicators();
                    
                    cameraDeviceManager?.HandlePageChanged(pageIndex);
                    
                    UpdateIndexInfoDisplay();
                    UpdateCapturePhotoButtonState();
                    
                    Console.WriteLine($"已成功切换到页码: {pageIndex}");
                }
                else
                {
                    Console.WriteLine($"当前已在页码: {pageIndex}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"切换到页码 {pageIndex} 失败: {ex.Message}");
            }
        }

        public void RemoveCameraFrame()
        {
            // 不停止定时器，以便翻页后可以继续使用
            
            // 移除页面上所有摄像头画面元素，避免残留导致重复
            ClearCameraElementsFromCanvas();
            
            UpdateCapturePhotoButtonState();
        }

        private void ClearCameraElementsFromCanvas()
        {
            try
            {
                if (inkCanvas == null) return;
                var cameraElements = new List<System.Windows.Controls.Image>();
                foreach (var child in inkCanvas.Children)
                {
                    if (child is System.Windows.Controls.Image image &&
                        image.Name != null &&
                        image.Name.StartsWith("camera_"))
                    {
                        cameraElements.Add(image);
                    }
                }
                foreach (var img in cameraElements)
                {
                    inkCanvas.Children.Remove(img);
                }
                currentCameraImage = null;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"清除摄像头画面元素失败: {ex.Message}");
            }
        }

        private async void CameraFrameTimer_Tick(object sender, EventArgs e)
        {
            if (cameraDeviceManager == null) return;

            // 上一帧尚未提交完成则丢弃本帧：只保留最新一帧。
            // 这样既能避免 UI 繁忙时 Dispatcher 回调排队堆积并长期持有帧引用，
            // 也省去处理已过期中间帧的 CPU 与拷贝开销。
            if (cameraFrameBusy) return;

            try
            {
                if (currentCameraImage == null)
                {
                    foreach (var child in inkCanvas.Children)
                    {
                        if (child is System.Windows.Controls.Image image &&
                            image.Name != null &&
                            image.Name.StartsWith("camera_"))
                        {
                            currentCameraImage = image;
                            break;
                        }
                    }
                }

                if (currentCameraImage == null)
                {
                    cameraFrameTimer?.Stop();
                    return;
                }

                cameraFrameBusy = true;

                // 后台线程：在帧锁内把当前帧像素直接拷进可复用缓冲，全程不新建 Bitmap。
                // 旧实现在这里先调 GetFrameCopy()（在 UI 线程上 new 一整张全分辨率 Bitmap），
                // 再交给 UpdateCameraFrameAsync 做一次全图 PNG 编码 + BitmapImage 解码，
                // 等于每帧两次大块分配；现在两者都被消除，稳态下每帧零分配。
                int frameWidth = 0;
                int frameHeight = 0;
                bool filled = await Task.Run(() =>
                {
                    var buffer = cameraFrameBuffer;
                    if (!cameraDeviceManager.TryFillFrameBuffer(buffer)) return false;
                    frameWidth = buffer.Width;
                    frameHeight = buffer.Height;
                    return frameWidth > 0 && frameHeight > 0;
                });

                if (!filled) return;
                if (currentCameraImage == null) return;

                // await 之后已回到 UI 线程：在此创建/更新 WriteableBitmap 并写入像素。
                // WriteableBitmap 是 DispatcherObject，创建与 WritePixels 都必须在 UI 线程，
                // 所以提交动作不能放进上面的后台任务里。
                if (cameraFrameBuffer.Commit(frameWidth, frameHeight))
                {
                    var source = cameraFrameBuffer.Bitmap;
                    if (!ReferenceEquals(currentCameraImage.Source, source))
                    {
                        currentCameraImage.Source = source;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"摄像头画面定时器更新失败: {ex.Message}");
            }
            finally
            {
                cameraFrameBusy = false;
            }
        }

        private async Task InsertCameraFrameAsync(Bitmap frame)
        {
            try
            {
                var bitmapImage = await Task.Run(() =>
                {
                    using (var memoryStream = new MemoryStream())
                    {
                        frame.Save(memoryStream, System.Drawing.Imaging.ImageFormat.Png);
                        memoryStream.Position = 0;

                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.StreamSource = memoryStream;
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.EndInit();
                        bitmap.Freeze();

                        return bitmap;
                    }
                });

                currentCameraImage = new System.Windows.Controls.Image
                {
                    Source = bitmapImage,
                    Width = bitmapImage.PixelWidth,
                    Height = bitmapImage.PixelHeight,
                    Name = "camera_" + DateTime.Now.ToString("yyyyMMdd_HH_mm_ss_fff")
                };

                CenterAndScaleElement(currentCameraImage);

                InkCanvas.SetLeft(currentCameraImage, 0);
                InkCanvas.SetTop(currentCameraImage, 0);
                inkCanvas.Children.Add(currentCameraImage);

                timeMachine.CommitElementInsertHistory(currentCameraImage);
                try
                {
                    var page = GetCurrentPageIndex();
                    cameraFramesByPage[page] = currentCameraImage;
                }
                catch { }
            }
            catch (Exception ex)
            {
                MessageBoxHelper.Show($"插入摄像头画面失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// 侧栏"插入媒体"按钮：支持一次选中多个图片/视频文件，
        /// 导入后每个文件在照片列表中单独占一格（一张照片/一个视频 = 一格）。
        /// </summary>
        private void BtnInsertMediaInSidebar_Click(object sender, RoutedEventArgs e)
        {
            // 实时检查视频控件 plugin 是否可用
            var host = Plugins.PluginHost.Instance;
            bool videoAvailable = host != null && host.IsRouteAvailable("video-insert");

            string filter;
            if (videoAvailable)
            {
                filter = "图片/视频 (*.jpg;*.jpeg;*.png;*.bmp;*.mp4;*.avi;*.wmv)|*.jpg;*.jpeg;*.png;*.bmp;*.mp4;*.avi;*.wmv|图片 (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp|视频 (*.mp4;*.avi;*.wmv)|*.mp4;*.avi;*.wmv";
            }
            else
            {
                filter = "图片 (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp";
            }

            // Multiselect：允许同时打开多张照片/多个视频，每个文件对应照片列表中的一格
            var openFileDialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = filter,
                Multiselect = true
            };
            // 传入 owner：使对话框成为主窗口的 owned window，
            // 否则在置顶的画板/弹出窗口之下，文件对话框会显示不出来
            if (openFileDialog.ShowDialog(this) != true) return;

            string[] selectedFiles = openFileDialog.FileNames;
            if (selectedFiles == null || selectedFiles.Length == 0) return;

            var imageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp" };
            var videoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".avi", ".wmv" };

            int imageCount = 0;
            int videoCount = 0;
            var failedFiles = new List<string>();
            bool videoPluginMissing = false;

            // 逆序遍历：导入方法统一插入到列表头部，逆序可让照片列表中的顺序与选择顺序一致
            for (int i = selectedFiles.Length - 1; i >= 0; i--)
            {
                string filePath = selectedFiles[i];
                if (string.IsNullOrWhiteSpace(filePath)) continue;

                string ext = (System.IO.Path.GetExtension(filePath) ?? string.Empty).ToLowerInvariant();

                if (imageExts.Contains(ext))
                {
                    if (AddImportedImageToPhotoList(filePath)) imageCount++;
                    else failedFiles.Add(filePath);
                }
                else if (videoExts.Contains(ext))
                {
                    if (!videoAvailable)
                    {
                        videoPluginMissing = true;
                        continue;
                    }
                    if (AddImportedVideoToPhotoList(filePath)) videoCount++;
                    else failedFiles.Add(filePath);
                }
                else
                {
                    failedFiles.Add(filePath);
                }
            }

            // 汇总提示（不逐条弹窗，避免选中大量文件时被打断）
            int totalCount = imageCount + videoCount;
            if (totalCount > 0)
            {
                string summary = (imageCount > 0 && videoCount > 0)
                    ? $"已导入 {imageCount} 张图片、{videoCount} 个视频到照片列表"
                    : (imageCount > 0
                        ? $"已导入 {imageCount} 张图片到照片列表"
                        : $"已导入 {videoCount} 个视频到照片列表");
                ShowNotificationAsync(summary);
            }

            if (failedFiles.Count > 0)
            {
                if (totalCount > 0)
                {
                    // 部分失败：只提示数量，避免打断连续导入
                    ShowNotificationAsync($"另有 {failedFiles.Count} 个文件导入失败");
                }
                else
                {
                    string detail = string.Join("\n", failedFiles.Take(8).Select(System.IO.Path.GetFileName));
                    if (failedFiles.Count > 8) detail += $"\n……等共 {failedFiles.Count} 个文件";
                    MessageBoxHelper.Show($"以下文件导入失败：\n{detail}", "插入媒体", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            else if (videoPluginMissing && totalCount == 0)
            {
                MessageBoxHelper.Show("未安装视频控件 plugin，无法导入视频。请到插件工坊安装 videocontrols。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        /// <summary>将导入的图片加入照片列表（每张图片单独占一格）</summary>
        /// <returns>导入成功返回 true，失败返回 false</returns>
        private bool AddImportedImageToPhotoList(string filePath)
        {
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.UriSource = new Uri(filePath, UriKind.Absolute);
                bitmap.EndInit();
                bitmap.Freeze();

                var captured = new CapturedImage(bitmap, filePath);
                EnsureUniqueTimestamp(captured);
                capturedPhotos.Insert(0, captured);
                UpdateCapturedPhotosDisplay();
                return true;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"导入图片到照片列表失败 [{filePath}]：{ex.Message}", LogHelper.LogType.Error);
                return false;
            }
        }

        /// <summary>
        /// 保证照片时间戳全局唯一。
        /// Timestamp 被用作照片列表 / 页码映射的主键，批量导入时多张照片可能落在同一毫秒内，
        /// 若主键重复会导致选中、插入、换页绑定串到同一张照片上。
        /// </summary>
        private void EnsureUniqueTimestamp(CapturedImage captured)
        {
            try
            {
                if (captured == null) return;
                var used = new HashSet<string>(capturedPhotos.Select(p => p.Timestamp).Where(t => !string.IsNullOrEmpty(t)), StringComparer.Ordinal);
                if (!used.Contains(captured.Timestamp)) return;

                string baseTimestamp = captured.Timestamp;
                int index = 1;
                string candidate;
                do
                {
                    candidate = $"{baseTimestamp}-{index++}";
                }
                while (used.Contains(candidate));
                captured.SetTimestamp(candidate);
            }
            catch { }
        }

        /// <summary>
        /// 将导入的视频加入照片列表（每个视频单独占一格）：
        /// 先用占位图占位，再异步解码首帧替换缩略图，失败时保持占位图。
        /// </summary>
        /// <returns>导入成功返回 true，失败返回 false</returns>
        private bool AddImportedVideoToPhotoList(string videoFilePath)
        {
            try
            {
                var placeholder = CapturedImage.CreateVideoPlaceholderThumbnail();
                var captured = new CapturedImage(placeholder, videoFilePath, isVideo: true);
                EnsureUniqueTimestamp(captured);
                capturedPhotos.Insert(0, captured);
                UpdateCapturedPhotosDisplay();

                // 真正解码视频并截取第一帧作为缩略图（保留“视频”角标样式）
                TryLoadVideoFirstFrame(videoFilePath, captured);
                return true;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"导入视频到照片列表失败 [{videoFilePath}]：{ex.Message}", LogHelper.LogType.Error);
                return false;
            }
        }

        /// <summary>
        /// 解码视频并截取第一帧作为照片列表缩略图（保留“视频”角标样式）。
        /// MediaPlayer 是 DispatcherObject，必须在 UI 线程创建并通过事件驱动等待 MediaOpened；
        /// 此前在后台线程创建时消息循环未启动，MediaOpened 永不触发，缩略图会一直停留在占位图。
        /// 这里改为：UI 线程创建 → 等待 MediaOpened（带超时）→ 定位到 0 秒 → 渲染首帧。
        /// </summary>
        private async void TryLoadVideoFirstFrame(string videoFilePath, CapturedImage captured)
        {
            MediaPlayer player = null;
            try
            {
                if (string.IsNullOrWhiteSpace(videoFilePath) || !System.IO.File.Exists(videoFilePath)) return;

                player = new MediaPlayer
                {
                    ScrubbingEnabled = true, // 允许未播放时定位到指定位置并渲染该帧
                    IsMuted = true,
                    Volume = 0
                };

                var openedCompletionSource = new TaskCompletionSource<bool>();

                EventHandler openedHandler = (s, args) => openedCompletionSource.TrySetResult(true);
                EventHandler<ExceptionEventArgs> failedHandler = (s, args) =>
                    openedCompletionSource.TrySetException(
                        args?.ErrorException ?? new Exception("媒体打开失败"));

                player.MediaOpened += openedHandler;
                player.MediaFailed += failedHandler;
                player.Open(new Uri(videoFilePath, UriKind.Absolute));

                var finishedTask = await Task.WhenAny(openedCompletionSource.Task, Task.Delay(5000)).ConfigureAwait(true);
                if (finishedTask != openedCompletionSource.Task)
                {
                    LogHelper.WriteLogToFile($"提取视频首帧超时：{videoFilePath}", LogHelper.LogType.Error);
                    return;
                }

                await openedCompletionSource.Task.ConfigureAwait(true);

                player.MediaOpened -= openedHandler;
                player.MediaFailed -= failedHandler;

                player.Pause();
                player.Position = TimeSpan.Zero;
                await Task.Delay(300).ConfigureAwait(true);

                double originalWidth = player.NaturalVideoWidth;
                double originalHeight = player.NaturalVideoHeight;
                if (originalWidth <= 0 || originalHeight <= 0)
                {
                    LogHelper.WriteLogToFile($"视频无有效视频流：{videoFilePath}", LogHelper.LogType.Error);
                    return;
                }

                // 依据视频原始宽高比例生成缩略图（最长边 320px，保持纵横比）
                double scale = Math.Min(320.0 / originalWidth, 320.0 / originalHeight);
                int thumbnailWidth = Math.Max(1, (int)(originalWidth * scale));
                int thumbnailHeight = Math.Max(1, (int)(originalHeight * scale));

                // 将解码出的首帧绘制到 DrawingVisual
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    dc.DrawVideo(player, new Rect(0, 0, thumbnailWidth, thumbnailHeight));
                }

                // 渲染成位图（MediaPlayer 在 UI 线程，DrawVideo 才能拿到已解码的画面）
                var renderTarget = new RenderTargetBitmap(thumbnailWidth, thumbnailHeight, 96, 96, PixelFormats.Pbgra32);
                renderTarget.Render(visual);

                // 编码为 PNG 再解码成 BitmapImage：避免持有 RenderTargetBitmap 的渲染资源，
                // 同时与照片列表其它条目保持同一类型
                BitmapImage frame;
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(renderTarget));
                using (var ms = new MemoryStream())
                {
                    encoder.Save(ms);
                    ms.Position = 0;

                    frame = new BitmapImage();
                    frame.BeginInit();
                    frame.StreamSource = ms;
                    frame.CacheOption = BitmapCacheOption.OnLoad;
                    frame.EndInit();
                    frame.Freeze();
                }

                captured.UpdateImage(frame);
                UpdateCapturedPhotosDisplay();
            }
            catch (Exception ex)
            {
                // 失败时保持占位缩略图，不影响导入结果
                LogHelper.WriteLogToFile($"提取视频 {videoFilePath} 首帧失败：{ex.Message}", LogHelper.LogType.Error);
            }
            finally
            {
                try
                {
                    if (player != null)
                    {
                        player.Close();
                        if (player.CanFreeze) player.Freeze();
                    }
                }
                catch { }
            }
        }

        private void FindCurrentCameraImage()
        {
            currentCameraImage = null;
            foreach (var child in inkCanvas.Children)
            {
                if (child is System.Windows.Controls.Image image && 
                    image.Name != null && 
                    image.Name.StartsWith("camera_"))
                {
                    currentCameraImage = image;
                    break;
                }
            }
        }

        /// <summary>拖拽插入位置的虚线框 Adorner，确保拖拽期间始终可见</summary>
        private class DragInsertionAdorner : Adorner
        {
            private readonly System.Windows.Media.Pen _pen;
            private readonly System.Windows.Media.Brush _fill;
            private System.Windows.Point _position;
            private double _indicatorWidth = 220;
            private double _indicatorHeight = 140;

            public DragInsertionAdorner(UIElement adornedElement) : base(adornedElement)
            {
                var strokeColor = System.Windows.Media.Color.FromRgb(0x4A, 0x90, 0xD9);
                _pen = new System.Windows.Media.Pen(new SolidColorBrush(strokeColor), 2);
                _pen.DashStyle = new DashStyle(new double[] { 5, 3 }, 0);
                _pen.Freeze();
                _fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x22, 0x4A, 0x90, 0xD9));
                _fill.Freeze();
                IsHitTestVisible = false;
            }

            public void SetPosition(System.Windows.Point pos)
            {
                _position = pos;
                InvalidateVisual();
            }

            public void SetSize(double width, double height)
            {
                _indicatorWidth = width;
                _indicatorHeight = height;
                InvalidateVisual();
            }

            protected override void OnRender(DrawingContext drawingContext)
            {
                double x = _position.X - _indicatorWidth / 2;
                double y = _position.Y - _indicatorHeight / 2;
                var rect = new System.Windows.Rect(x, y, _indicatorWidth, _indicatorHeight);
                drawingContext.DrawRoundedRectangle(_fill, _pen, rect, 4, 4);
            }
        }
    }
}
