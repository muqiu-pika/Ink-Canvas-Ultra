using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ink_Canvas.Helpers;
using Newtonsoft.Json;

namespace Ink_Canvas.Plugins
{
    public class PluginHost : IPluginHost
    {
        public static PluginHost Instance { get; private set; }

        // ===== 主程序版本与插件最低版本校验 =====
        /// <summary>主程序（ICU）程序集版本，作为插件 minHostVersion 比较基准。缓存一次，避免每次加载都反射。</summary>
        private static readonly Version HostVersion =
            typeof(PluginHost).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);

        /// <summary>
        /// 判断主程序版本是否满足插件要求的最低版本（manifest.minHostVersion）。
        /// 规则：minHostVersion 为空 → 不限制（兼容）；解析失败 → 放行并告警（fail-open，避免清单笔误导致插件永久无法加载）；
        /// 当前版本 &lt; 最低要求 → 不兼容。
        /// </summary>
        public static bool IsHostVersionCompatible(string minHostVersion)
        {
            if (string.IsNullOrWhiteSpace(minHostVersion)) return true;
            if (!Version.TryParse(minHostVersion, out var min))
            {
                LogHelper.WriteLogToFile($"plugin 的 minHostVersion 非法: {minHostVersion}", LogHelper.LogType.Warning);
                return true;
            }
            return HostVersion.CompareTo(min) >= 0;
        }

        public static bool IsHostVersionCompatible(PluginManifest manifest)
            => IsHostVersionCompatible(manifest?.MinHostVersion);

        /// <summary>若主程序版本不满足插件要求，返回需要的版本字符串；满足则返回 null（用于 UI 提示）。</summary>
        public static string GetRequiredHostVersionIfIncompatible(string minHostVersion)
            => IsHostVersionCompatible(minHostVersion) ? null : minHostVersion;

        private readonly Window _mainWindow;
        private readonly string _pluginsRoot;           // Plugins 根目录
        private readonly List<LoadedPlugin> _loaded = new List<LoadedPlugin>();
        private readonly Dictionary<string, PluginEntryPoint> _routeTable = new Dictionary<string, PluginEntryPoint>(StringComparer.OrdinalIgnoreCase);

        // ===== 主程序能力委托（由 MainWindow 注入，避免硬耦合） =====
        private readonly PluginHostOptions _opts;
        private readonly string _pluginsStateFile;      // plugins.json 启用状态持久化
        private readonly string _pendingDeleteFile;     // .pending-delete.json：运行期删不掉的插件目录，下次启动再删
        private readonly Dictionary<string, bool> _enabledState = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        // ===== 插件注册跟踪（用于 UnloadPlugin 时自动清理） =====
        // 当前正在加载的 pluginId（在 LoadPluginFromDirectory 期间设置，RegisterRouteHandler/RegisterSelectionControlBar 时关联）
        private string _currentLoadingPluginId;
        // route -> pluginId（插件通过 RegisterRouteHandler 注册的路由，按 pluginId 跟踪）
        private readonly Dictionary<string, string> _routeOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // pluginId -> 插件注册的选择控制条 UI 列表
        private readonly Dictionary<string, List<UIElement>> _pluginControlBars = new Dictionary<string, List<UIElement>>(StringComparer.OrdinalIgnoreCase);
        // pluginId -> 插件在插件工坊里显示的设置面板工厂
        private readonly Dictionary<string, Func<UIElement>> _pluginSettingsPanels = new Dictionary<string, Func<UIElement>>(StringComparer.OrdinalIgnoreCase);
        // pluginId -> 插件注册的「图形」面板工具（RegisterShapeTool，供 UnloadPlugin 自动清理）
        private readonly Dictionary<string, List<RegisteredShapeTool>> _pluginShapeTools = new Dictionary<string, List<RegisteredShapeTool>>(StringComparer.OrdinalIgnoreCase);

        private sealed class RegisteredShapeTool
        {
            public string Id;
            public int Order;
            public Func<UIElement> Factory;
        }

        public event EventHandler ApplicationExiting;
        public event EventHandler<BoardModeChangedEventArgs> BoardModeChanged;
        public event EventHandler<PluginElementSelectionChangedEventArgs> ElementSelectionChanged;
        public event EventHandler<PluginElementEventArgs> ElementRemoved;
        public event EventHandler<PluginElementEventArgs> ElementTransformed;
        public event EventHandler PenColorsChanged;
        public event EventHandler<PenSlotEditRequestedEventArgs> PenSlotEditRequested;

        /// <summary>画布底色变化（应用/恢复）</summary>
        public event EventHandler CanvasBackgroundChanged;

        /// <summary>已安装 plugin 列表或启用状态发生变化时触发，供插件工坊 UI 刷新</summary>
        public event EventHandler PluginListChanged;

        // ===== 路由处理委托 =====
        // 主程序内建处理器
        private readonly Dictionary<string, Func<PluginEntryPoint, object, bool>> _builtinRouteHandlers =
            new Dictionary<string, Func<PluginEntryPoint, object, bool>>(StringComparer.OrdinalIgnoreCase);
        // plugin 注册的处理器（优先级高于内建）
        private readonly Dictionary<string, Func<object, bool>> _pluginRouteHandlers =
            new Dictionary<string, Func<object, bool>>(StringComparer.OrdinalIgnoreCase);

        // 缓存已从插件目录解析加载的程序集，避免重复读取文件
        private readonly Dictionary<string, Assembly> _resolvedAssemblies = new Dictionary<string, Assembly>();
        // 记录每个缓存程序集的实际来源路径，用于插件覆盖安装/卸载时按目录失效缓存
        private readonly Dictionary<string, string> _resolvedAssemblyPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private PluginHost(Window mainWindow, PluginHostOptions options)
        {
            _mainWindow = mainWindow;
            _opts = options ?? new PluginHostOptions();
            _pluginsRoot = App.RootPath + "Plugins\\";
            _pluginsStateFile = Path.Combine(_pluginsRoot, "plugins.json");
            _pendingDeleteFile = Path.Combine(_pluginsRoot, ".pending-delete.json");
            LoadEnabledState();

            // 订阅程序集解析失败事件，使 Assembly.Load(byte[]) 加载的插件能解析自身目录内的依赖 DLL
            AppDomain.CurrentDomain.AssemblyResolve += CurrentDomain_AssemblyResolve;
        }

        /// <summary>
        /// 当插件通过 Assembly.Load(byte[]) 加载后，其依赖项不会自动从插件目录解析。
        /// 此处遍历 Plugins 下各插件目录，按程序集名称（含版本无关的简单名称匹配）加载依赖 DLL。
        /// </summary>
        private Assembly CurrentDomain_AssemblyResolve(object sender, ResolveEventArgs args)
        {
            try
            {
                var requestedName = new AssemblyName(args.Name);
                string simpleName = requestedName.Name;

                lock (_resolvedAssemblies)
                {
                    if (_resolvedAssemblies.TryGetValue(simpleName, out var cached))
                        return cached;
                }

                if (!Directory.Exists(_pluginsRoot))
                {
                    LogHelper.WriteLogToFile($"AssemblyResolve：插件目录不存在 {_pluginsRoot}", LogHelper.LogType.Trace);
                    return null;
                }
                LogHelper.WriteLogToFile($"AssemblyResolve 缓存未命中: {simpleName}，开始遍历插件目录", LogHelper.LogType.Trace);

                foreach (var pluginDir in Directory.GetDirectories(_pluginsRoot, "*", SearchOption.TopDirectoryOnly))
                {
                    string candidatePath = Path.Combine(pluginDir, simpleName + ".dll");
                    if (!File.Exists(candidatePath))
                        continue;

                    try
                    {
                        // LoadFrom 而非 Assembly.Load(byte[])：字节加载的程序集没有代码基址，
                        // 程序集内 WPF 窗口的 InitializeComponent（pack URI 的 BAML 资源解析）会失败。
                        // LoadFrom 保留代码基址；文件锁定由 .pending-delete 机制兜底
                        // （卸载/更新时删不掉则记录、下次启动清理）。
                        var asm = Assembly.LoadFrom(candidatePath);
                        lock (_resolvedAssemblies)
                        {
                            _resolvedAssemblies[simpleName] = asm;
                            // 记录来源路径，供插件覆盖安装/卸载时按目录失效缓存，
                            // 否则覆盖安装后依赖 DLL 仍会命中旧程序集缓存，需重启才生效。
                            _resolvedAssemblyPaths[simpleName] = candidatePath;
                        }
                        LogHelper.WriteLogToFile($"已从插件目录解析依赖: {simpleName} -> {candidatePath}", LogHelper.LogType.Trace);
                        return asm;
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile($"解析插件依赖失败 [{candidatePath}]: {ex.Message}", LogHelper.LogType.Error);
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"AssemblyResolve 处理异常 [{args.Name}]: {ex.Message}", LogHelper.LogType.Error);
            }

            return null;
        }

        /// <summary>
        /// 按插件目录使程序集缓存失效：覆盖安装/卸载后，该目录下解析过的依赖程序集
        /// 必须从缓存移除，才能保证下一次 AssemblyResolve 重新从磁盘加载新版本的 DLL。
        /// </summary>
        public void InvalidateAssemblyCacheForPlugin(string pluginDir)
        {
            try
            {
                if (string.IsNullOrEmpty(pluginDir)) return;
                string normalized = pluginDir.TrimEnd('\\', '/') + "\\";

                lock (_resolvedAssemblies)
                {
                    var toRemove = _resolvedAssemblyPaths
                        .Where(kv => kv.Value.StartsWith(normalized, StringComparison.OrdinalIgnoreCase))
                        .Select(kv => kv.Key)
                        .ToList();
                    foreach (var key in toRemove)
                    {
                        _resolvedAssemblies.Remove(key);
                        _resolvedAssemblyPaths.Remove(key);
                    }
                    if (toRemove.Count > 0)
                    {
                        LogHelper.WriteLogToFile($"程序集缓存失效 [{pluginDir}]: {toRemove.Count} 个依赖程序集将重新加载", LogHelper.LogType.Trace);
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"使程序集缓存失效失败 [{pluginDir}]: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        /// <summary>初始化全局唯一 PluginHost 实例。仅应调用一次。</summary>
        public static PluginHost Initialize(Window mainWindow, PluginHostOptions options = null)
        {
            if (Instance != null) return Instance;
            Instance = new PluginHost(mainWindow, options);
            return Instance;
        }

        public string PluginDirectory => _pluginsRoot;
        public string HostRootPath => App.RootPath;
        public Window MainWindow => _mainWindow;

        public void Log(string message, PluginLogLevel logLevel = PluginLogLevel.Info)
        {
            LogHelper.WriteLogToFile(message, ToLogHelperType(logLevel));
        }

        private static LogHelper.LogType ToLogHelperType(PluginLogLevel level)
        {
            switch (level)
            {
                case PluginLogLevel.Trace: return LogHelper.LogType.Trace;
                case PluginLogLevel.Warning: return LogHelper.LogType.Warning;
                case PluginLogLevel.Error: return LogHelper.LogType.Error;
                case PluginLogLevel.Event: return LogHelper.LogType.Event;
                default: return LogHelper.LogType.Info;
            }
        }

        public void ShowNotification(string message)
        {
            try
            {
                (_mainWindow as MainWindow)?.ShowNotificationAsync(message);
            }
            catch { }
        }

        // ===== 插件路由异常熔断 =====
        // 同一插件在时间窗内路由处理器连续抛异常达阈值 → 本次会话内卸载该插件，
        // 防止坏插件反复拖垮宿主。设计取舍：
        //  1) 仅会话内卸载（UnloadPlugin），不写 plugins.json 持久化禁用——避免偶发异常
        //     导致插件被永久禁用、重启后用户以为插件"消失"；重启即可恢复，更保守。
        //  2) 计数与卸载判定在同一把锁内，避免多线程并发路由时计数错乱或重复卸载。
        //  3) 阈值放宽到 10 秒 5 次，降低对偶发/突发异常的误伤。
        private static readonly TimeSpan RouteBreakerWindow = TimeSpan.FromSeconds(10);
        private const int RouteBreakerThreshold = 5;
        private readonly object _routeBreakerLock = new object();
        private readonly Dictionary<string, RouteFailureRecord> _routeFailures =
            new Dictionary<string, RouteFailureRecord>(StringComparer.OrdinalIgnoreCase);

        private sealed class RouteFailureRecord
        {
            public int Count;
            public DateTime WindowStartUtc;
        }

        private void HandleRouteHandlerFailure(string route)
        {
            try
            {
                string pluginId;
                // 路由归属表由宿主加载/卸载流程维护（通常在 UI 线程），此处只读快照；
                // 读不到则无法归属，放弃熔断
                _routeOwners.TryGetValue(route, out pluginId);
                if (string.IsNullOrEmpty(pluginId)) return;

                bool shouldUnload = false;
                var nowUtc = DateTime.UtcNow;
                lock (_routeBreakerLock)
                {
                    RouteFailureRecord record;
                    if (!_routeFailures.TryGetValue(pluginId, out record))
                    {
                        record = new RouteFailureRecord { WindowStartUtc = nowUtc };
                        _routeFailures[pluginId] = record;
                    }

                    if (nowUtc - record.WindowStartUtc > RouteBreakerWindow)
                    {
                        record.WindowStartUtc = nowUtc;
                        record.Count = 0;
                    }
                    record.Count++;
                    if (record.Count >= RouteBreakerThreshold)
                    {
                        _routeFailures.Remove(pluginId);
                        shouldUnload = true;
                    }
                }
                if (!shouldUnload) return;

                // 达到阈值：仅本次会话卸载，不持久化禁用（重启可恢复）。
                // UnloadPlugin 会调用 Shutdown 并移除该插件全部路由/UI，防止坏路由被继续调用。
                LogHelper.WriteLogToFile(
                    $"plugin 异常频繁，已在本会话卸载 [{pluginId}]（{RouteBreakerThreshold} 次异常 / {RouteBreakerWindow.TotalSeconds:0} 秒，路由 {route}）；重启软件可重新加载",
                    LogHelper.LogType.Warning);
                try { ShowNotification($"插件 {pluginId} 异常频繁，已在本次会话中卸载（重启软件可恢复）"); } catch { }
                try { UnloadPlugin(pluginId); } catch { }
            }
            catch
            {
                // 熔断兜底逻辑自身不应再抛出
            }
        }

        public bool TriggerRoute(string route, object parameter = null)
        {
            if (string.IsNullOrEmpty(route)) return false;

            if (_pluginRouteHandlers.TryGetValue(route, out var pluginHandler))
            {
                try { return pluginHandler(parameter); } catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"plugin 路由处理器异常 [{route}]: {ex.Message}", LogHelper.LogType.Error);
                    HandleRouteHandlerFailure(route);
                }
            }

            // 主程序内建路由不一定由插件 manifest 的 entryPoints 声明（如 board-mode、
            // document-open-presentation）。只要注册过内置处理器就应可直接触发，
            // 否则 IsRouteAvailable 为 false，插件侧会误以为能力不可用。
            if (_builtinRouteHandlers.TryGetValue(route, out var handler))
            {
                _routeTable.TryGetValue(route, out var ep);
                return handler(ep, parameter);
            }
            return false;
        }

        public void RegisterRouteHandler(string route, Func<object, bool> handler)
        {
            if (string.IsNullOrEmpty(route) || handler == null) return;
            _pluginRouteHandlers[route] = handler;
            // 关联到当前正在加载的 pluginId，供 UnloadPlugin 自动清理
            if (!string.IsNullOrEmpty(_currentLoadingPluginId))
            {
                _routeOwners[route] = _currentLoadingPluginId;
            }
        }

        public void UnregisterRouteHandler(string route)
        {
            if (string.IsNullOrEmpty(route)) return;
            _pluginRouteHandlers.Remove(route);
            _routeOwners.Remove(route);
        }

        public InkCanvas GetInkCanvas()
        {
            try { return _opts.GetInkCanvas?.Invoke(); } catch { }
            return null;
        }

        public IReadOnlyList<UIElement> GetSelectedElements()
        {
            try { return _opts.GetSelectedElements?.Invoke() ?? new List<UIElement>(); } catch { }
            return new List<UIElement>();
        }

        public void CommitElementInsertHistory(UIElement element)
        {
            try { _opts.CommitElementInsertHistory?.Invoke(element); } catch { }
        }

        public void SetInkPreviewSuppressed(bool suppressed)
        {
            try { _opts.SetInkPreviewSuppressed?.Invoke(suppressed); } catch { }
        }

        public bool ReplaceStrokes(StrokeCollection toRemove, StrokeCollection toAdd)
        {
            try
            {
                var fn = _opts.ReplaceStrokes;
                if (fn == null) return false;
                return fn(toRemove, toAdd);
            }
            catch { }
            return false;
        }

        public string AutoSavedStrokesLocation
        {
            get
            {
                try { return _opts.GetAutoSavedStrokesLocation?.Invoke() ?? string.Empty; } catch { }
                return string.Empty;
            }
        }

        public int PhotoClarityDpi
        {
            get
            {
                try { return _opts.GetPhotoClarityDpi?.Invoke() ?? 150; } catch { }
                return 150;
            }
        }

        public void AddCapturedPhoto(BitmapImage image, string filePath = null)
        {
            try { _opts.AddCapturedPhoto?.Invoke(image, filePath); } catch { }
        }

        public void UpdateCapturedPhoto(string filePath, BitmapImage newImage)
        {
            try { _opts.UpdateCapturedPhoto?.Invoke(filePath, newImage); } catch { }
        }

        public bool ReplaceDocumentImageOnCanvas(string filePath, BitmapImage newImage)
        {
            try { return _opts.ReplaceDocumentImageOnCanvas?.Invoke(filePath, newImage) ?? false; } catch { }
            return false;
        }

        public int GetCurrentPageIndex()
        {
            try { return _opts.GetCurrentPageIndex?.Invoke() ?? 0; } catch { }
            return 0;
        }

        public bool RestoreDocumentPageIfSaved(string sourceFilePath)
        {
            try { return _opts.RestoreDocumentPageIfSaved?.Invoke(sourceFilePath) ?? false; } catch { }
            return false;
        }

        public bool HasCapturedPhotoForFile(string sourceFilePath)
        {
            try { return _opts.HasCapturedPhotoForFile?.Invoke(sourceFilePath) ?? false; } catch { }
            return false;
        }

        public void RegisterSelectionControlBar(UIElement controlBar)
        {
            try
            {
                _opts.RegisterSelectionControlBar?.Invoke(controlBar);
                // 关联到当前正在加载的 pluginId，供 UnloadPlugin 自动清理
                if (!string.IsNullOrEmpty(_currentLoadingPluginId))
                {
                    if (!_pluginControlBars.TryGetValue(_currentLoadingPluginId, out var list))
                    {
                        list = new List<UIElement>();
                        _pluginControlBars[_currentLoadingPluginId] = list;
                    }
                    if (!list.Contains(controlBar)) list.Add(controlBar);
                }
            }
            catch { }
        }

        public void UnregisterSelectionControlBar(UIElement controlBar)
        {
            try
            {
                _opts.UnregisterSelectionControlBar?.Invoke(controlBar);
                // 从所有 pluginId 的列表中移除
                foreach (var kv in _pluginControlBars)
                {
                    kv.Value.Remove(controlBar);
                }
            }
            catch { }
        }

        public IReadOnlyList<ToolbarReorderGroup> GetReorderableToolbarGroups()
        {
            try { return _opts.GetReorderableToolbarGroups?.Invoke() ?? new List<ToolbarReorderGroup>(); } catch { }
            return new List<ToolbarReorderGroup>();
        }

        public bool ApplyToolbarOrder(string placement, IReadOnlyList<string> orderedItemIds)
        {
            try { return _opts.ApplyToolbarOrder?.Invoke(placement, orderedItemIds) ?? false; } catch { }
            return false;
        }

        public void ResetToolbarPlacement(string placement)
        {
            try { _opts.ResetToolbarPlacement?.Invoke(placement); } catch { }
        }

        public void SetToolbarHidden(string placement, IReadOnlyList<string> hiddenItemIds)
        {
            try { _opts.SetToolbarHidden?.Invoke(placement, hiddenItemIds); } catch { }
        }

        public IReadOnlyList<HotkeyActionInfo> GetHotkeyActions()
        {
            try { return _opts.GetHotkeyActions?.Invoke() ?? new List<HotkeyActionInfo>(); } catch { }
            return new List<HotkeyActionInfo>();
        }

        public bool SetHotkey(string actionId, string combo)
        {
            try { return _opts.SetHotkey?.Invoke(actionId, combo) ?? false; } catch { }
            return false;
        }

        public bool ResetHotkey(string actionId)
        {
            try { return _opts.ResetHotkey?.Invoke(actionId) ?? false; } catch { }
            return false;
        }

        public void ResetAllHotkeys()
        {
            try { _opts.ResetAllHotkeys?.Invoke(); } catch { }
        }

        public IReadOnlyList<HotkeyActionInfo> GetConflictingHotkeys(string actionId, string combo)
        {
            try { return _opts.GetConflictingHotkeys?.Invoke(actionId, combo) ?? new List<HotkeyActionInfo>(); } catch { }
            return new List<HotkeyActionInfo>();
        }

        public void SuspendHotkeys()
        {
            try { _opts.SuspendHotkeys?.Invoke(); } catch { }
        }

        public void ResumeHotkeys()
        {
            try { _opts.ResumeHotkeys?.Invoke(); } catch { }
        }

        public void RegisterSettingsPanel(Func<UIElement> panelFactory)
        {
            try
            {
                if (string.IsNullOrEmpty(_currentLoadingPluginId) || panelFactory == null) return;
                _pluginSettingsPanels[_currentLoadingPluginId] = panelFactory;
            }
            catch { }
        }

        public void UnregisterSettingsPanel()
        {
            try
            {
                if (string.IsNullOrEmpty(_currentLoadingPluginId)) return;
                _pluginSettingsPanels.Remove(_currentLoadingPluginId);
            }
            catch { }
        }

        public void RegisterShapeTool(string id, int order, Func<UIElement> toolFactory)
        {
            try
            {
                if (string.IsNullOrEmpty(id) || toolFactory == null) return;
                if (string.IsNullOrEmpty(_currentLoadingPluginId)) return;

                var reg = new RegisteredShapeTool { Id = id, Order = order, Factory = toolFactory };
                if (!_pluginShapeTools.TryGetValue(_currentLoadingPluginId, out var list))
                {
                    list = new List<RegisteredShapeTool>();
                    _pluginShapeTools[_currentLoadingPluginId] = list;
                }
                list.Add(reg);

                _opts.RegisterShapeTool?.Invoke(id, order, toolFactory);
            }
            catch { }
        }

        public void UnregisterShapeTool(string id)
        {
            try
            {
                _opts.UnregisterShapeTool?.Invoke(id);
                foreach (var kv in _pluginShapeTools)
                {
                    kv.Value.RemoveAll(t => string.Equals(t.Id, id, StringComparison.Ordinal));
                }
            }
            catch { }
        }

        public void HideShapePanelIfNotPinned()
        {
            try { _opts.HideShapePanelIfNotPinned?.Invoke(); } catch { }
        }

        public void RefreshShapeToolLayout()
        {
            try { _opts.RefreshShapeToolLayout?.Invoke(); } catch { }
        }

        /// <summary>获取指定 plugin 在插件工坊里使用的设置面板工厂（未注册返回 null）。</summary>
        public Func<UIElement> GetSettingsPanelFactory(string pluginId)
        {
            if (string.IsNullOrEmpty(pluginId)) return null;
            return _pluginSettingsPanels.TryGetValue(pluginId, out var factory) ? factory : null;
        }

        // 以下 4 个事件触发器统一包 try/catch：插件订阅者的未捕获异常不再击穿主程序
        //（与 RaisePenColorsChanged / TriggerRoute 的防护对齐）

        public void RaiseBoardModeChanged(int newMode)
        {
            try { BoardModeChanged?.Invoke(this, new BoardModeChangedEventArgs { NewMode = newMode }); }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("plugin BoardModeChanged 处理器异常 | " + ex.Message, LogHelper.LogType.Warning);
            }
        }

        public void RaiseElementSelectionChanged(IReadOnlyList<UIElement> selected)
        {
            try { ElementSelectionChanged?.Invoke(this, new PluginElementSelectionChangedEventArgs { SelectedElements = selected }); }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("plugin ElementSelectionChanged 处理器异常 | " + ex.Message, LogHelper.LogType.Warning);
            }
        }

        public void RaiseElementRemoved(UIElement element)
        {
            try { ElementRemoved?.Invoke(this, new PluginElementEventArgs { Element = element }); }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("plugin ElementRemoved 处理器异常 | " + ex.Message, LogHelper.LogType.Warning);
            }
        }

        public void RaiseElementTransformed(UIElement element)
        {
            try { ElementTransformed?.Invoke(this, new PluginElementEventArgs { Element = element }); }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("plugin ElementTransformed 处理器异常 | " + ex.Message, LogHelper.LogType.Warning);
            }
        }

        public void RaisePenColorsChanged()
        {
            try { PenColorsChanged?.Invoke(this, EventArgs.Empty); } catch { }
        }

        public bool RaisePenSlotEditRequested(int slotIndex)
        {
            var handler = PenSlotEditRequested;
            if (handler == null) return false;

            var args = new PenSlotEditRequestedEventArgs { SlotIndex = slotIndex };
            try { handler(this, args); }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("PenSlotEditRequested handler failed | " + ex.Message, LogHelper.LogType.Warning);
            }

            if (!args.Handled)
            {
                // 有监听者但未处理：记 Trace 便于排查，不打扰用户
                LogHelper.WriteLogToFile($"色块修改请求未被处理（slot={slotIndex}）", LogHelper.LogType.Trace);
            }
            return args.Handled;
        }

        public IReadOnlyList<PenColorSlotInfo> GetPenColorSlots()
        {
            try
            {
                if (_opts.GetPenColorSlots != null) return _opts.GetPenColorSlots();
            }
            catch { }
            return new List<PenColorSlotInfo>();
        }

        public bool SetPenColorSlot(int slotIndex, Color color)
        {
            try
            {
                if (_opts.SetPenColorSlot != null) return _opts.SetPenColorSlot(slotIndex, color);
            }
            catch { }
            return false;
        }

        public void ResetPenColorSlot(int slotIndex)
        {
            try { _opts.ResetPenColorSlot?.Invoke(slotIndex); } catch { }
        }

        public void ResetPenColors()
        {
            try { _opts.ResetPenColors?.Invoke(); } catch { }
        }

        public Color? PickColor(Color initial, string title = null, string subtitle = null)
        {
            try
            {
                if (_opts.PickColor != null) return _opts.PickColor(initial, title, subtitle);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("取色窗口调用失败 | " + ex.Message, LogHelper.LogType.Warning);
            }
            return null;
        }

        public Color CanvasBackgroundColor        {
            get
            {
                try
                {
                    if (_opts.GetCanvasBackgroundColor != null) return _opts.GetCanvasBackgroundColor();
                }
                catch { }
                return Color.FromRgb(0xF2, 0xF2, 0xF2);
            }
        }

        public bool IsCanvasBackgroundCustomized
        {
            get
            {
                try
                {
                    if (_opts.IsCanvasBackgroundCustomized != null) return _opts.IsCanvasBackgroundCustomized();
                }
                catch { }
                return false;
            }
        }

        public bool IsCanvasGridVisible
        {
            get
            {
                try
                {
                    if (_opts.IsCanvasGridVisible != null) return _opts.IsCanvasGridVisible();
                }
                catch { }
                return false;
            }
        }

        public bool SetCanvasBackgroundColor(Color color)
        {
            try
            {
                if (_opts.SetCanvasBackgroundColor != null) return _opts.SetCanvasBackgroundColor(color);
            }
            catch { }
            return false;
        }

        public void ResetCanvasBackgroundColor()
        {
            try { _opts.ResetCanvasBackgroundColor?.Invoke(); } catch { }
        }

        public void RaiseCanvasBackgroundChanged()
        {
            try { CanvasBackgroundChanged?.Invoke(this, EventArgs.Empty); } catch { }
        }

        public int CurrentPenColorIndex
        {
            get
            {
                try
                {
                    if (_opts.GetCurrentPenColorIndex != null) return _opts.GetCurrentPenColorIndex();
                }
                catch { }
                return -1;
            }
        }

        public bool SelectPenColor(int slotIndex)
        {
            try
            {
                if (_opts.SelectPenColor != null) return _opts.SelectPenColor(slotIndex);
            }
            catch { }
            return false;
        }

        public int DefaultPenColorIndex
        {
            get
            {
                try
                {
                    if (_opts.GetDefaultPenColorIndex != null) return _opts.GetDefaultPenColorIndex();
                }
                catch { }
                return -1;
            }
            set
            {
                try { _opts.SetDefaultPenColorIndex?.Invoke(value); } catch { }
            }
        }

        public int DefaultDesktopPenColorIndex
        {
            get
            {
                try
                {
                    if (_opts.GetDefaultDesktopPenColorIndex != null) return _opts.GetDefaultDesktopPenColorIndex();
                }
                catch { }
                return -1;
            }
            set
            {
                try { _opts.SetDefaultDesktopPenColorIndex?.Invoke(value); } catch { }
            }
        }

        public int DefaultBoardLightPenColorIndex
        {
            get
            {
                try
                {
                    if (_opts.GetDefaultBoardLightPenColorIndex != null) return _opts.GetDefaultBoardLightPenColorIndex();
                }
                catch { }
                return -1;
            }
            set
            {
                try { _opts.SetDefaultBoardLightPenColorIndex?.Invoke(value); } catch { }
            }
        }

        public int DefaultBoardDarkPenColorIndex
        {
            get
            {
                try
                {
                    if (_opts.GetDefaultBoardDarkPenColorIndex != null) return _opts.GetDefaultBoardDarkPenColorIndex();
                }
                catch { }
                return -1;
            }
            set
            {
                try { _opts.SetDefaultBoardDarkPenColorIndex?.Invoke(value); } catch { }
            }
        }

        private void RaisePluginListChanged()
        {
            try { PluginListChanged?.Invoke(this, EventArgs.Empty); } catch { }
        }

        /// <summary>扫描 Plugins 根目录下所有子目录，加载其中已启用的 plugin</summary>
        public void LoadAll()
        {
            try
            {
                if (!Directory.Exists(_pluginsRoot))
                {
                    Directory.CreateDirectory(_pluginsRoot);
                    return;
                }

                // 先清理"上次运行期删不掉"的插件目录：此刻插件还没被加载，文件未占用，删除才可能成功。
                // 必须早于下面的目录扫描，否则被登记删除的插件会被重新加载。
                PurgePendingDeleteDirs();

                var incompatibleSkipped = new List<string>();
                foreach (var dir in Directory.GetDirectories(_pluginsRoot, "*", SearchOption.TopDirectoryOnly))
                {
                    var manifest = TryReadManifest(dir);
                    if (manifest == null) continue;

                    // 启动时默认全部启用，除非 plugins.json 显式禁用
                    bool enabled;
                    if (!_enabledState.TryGetValue(manifest.Id, out enabled))
                    {
                        enabled = true;
                        _enabledState[manifest.Id] = true;
                    }
                    if (enabled)
                    {
                        // 版本不兼容：跳过加载并登记，供启动后提示用户
                        if (!IsHostVersionCompatible(manifest))
                        {
                            incompatibleSkipped.Add(manifest.Name);
                            continue;
                        }
                        LoadPluginFromDirectory(dir);
                    }
                }

                if (incompatibleSkipped.Count > 0)
                {
                    // 手动放入/启用的高版本插件被静默忽略，给出可见提示
                    try
                    {
                        string names = string.Join("、", incompatibleSkipped);
                        if (_mainWindow is MainWindow mw)
                        {
                            // LoadAll 在 MainWindow 构造阶段执行，此时窗口尚未显示：
                            // 直接 ShowNotificationAsync 会在窗口可见前就结束/被启动流程覆盖，用户看不到。
                            // 改为延迟到界面空闲（窗口已显示）后再提示，并多等几秒避开其它启动通知。
                            mw.Dispatcher.BeginInvoke((Action)(async () =>
                            {
                                await Task.Delay(3000);
                                try { mw.ShowNotificationAsync($"以下插件因需要更高版本软件而无法加载：{names}。请升级后才能使用。"); } catch { }
                            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"PluginHost.LoadAll 失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>运行时加载指定 id 的 plugin（若已加载则视为成功返回 true，避免调用方误判为失败而把启用状态写反）</summary>
        public bool LoadPlugin(string pluginId)
        {
            if (string.IsNullOrEmpty(pluginId)) return false;

            if (_loaded.Any(p => string.Equals(p.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            var dir = FindPluginDirectory(pluginId);
            if (dir == null) return false;

            LoadPluginFromDirectory(dir);
            RaisePluginListChanged();
            return _loaded.Any(p => string.Equals(p.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>软卸载指定 id 的 plugin：调用 Shutdown、解绑事件、移除路由/UI、从已加载列表移除</summary>
        public bool UnloadPlugin(string pluginId)
        {
            if (string.IsNullOrEmpty(pluginId)) return false;

            var idx = _loaded.FindIndex(x => string.Equals(x.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;

            var p = _loaded[idx];
            try
            {
                p.Instance?.Shutdown();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"plugin Shutdown 异常 [{p.Manifest.Id}]: {ex.Message}", LogHelper.LogType.Error);
            }

            // 设置面板注销：Shutdown 里的 UnregisterSettingsPanel() 依赖 _currentLoadingPluginId
            // （仅在加载期间有值，卸载时为空），实际不会生效——这里按 id 显式移除，
            // 避免已卸载/禁用的插件在工坊里仍能打开设置面板（其开关还能改注册表/设置文件）
            _pluginSettingsPanels.Remove(pluginId);

            if (p.Manifest.EntryPoints != null)
            {
                foreach (var ep in p.Manifest.EntryPoints)
                {
                    if (string.IsNullOrWhiteSpace(ep?.Route)) continue;
                    _routeTable.Remove(ep.Route);
                    _pluginRouteHandlers.Remove(ep.Route);
                    _routeOwners.Remove(ep.Route);
                }
            }

            // 自动清理：插件通过 RegisterRouteHandler 注册但未在 manifest 中声明的路由
            var extraRoutes = _routeOwners
                .Where(kv => string.Equals(kv.Value, pluginId, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();
            foreach (var route in extraRoutes)
            {
                _routeTable.Remove(route);
                _pluginRouteHandlers.Remove(route);
                _routeOwners.Remove(route);
            }

            // 自动清理：插件通过 RegisterSelectionControlBar 注册但未在 Shutdown 中反注册的 UI
            if (_pluginControlBars.TryGetValue(pluginId, out var bars))
            {
                foreach (var bar in bars.ToList())
                {
                    try { _opts.UnregisterSelectionControlBar?.Invoke(bar); }
                    catch (Exception ex) { LogHelper.WriteLogToFile($"自动移除插件 UI 失败 [{pluginId}]: {ex.Message}", LogHelper.LogType.Warning); }
                }
                _pluginControlBars.Remove(pluginId);
            }

            _pluginSettingsPanels.Remove(pluginId);

            // 自动清理：插件通过 RegisterShapeTool 注册但未在 Shutdown 中反注册的图形面板工具
            if (_pluginShapeTools.TryGetValue(pluginId, out var shapeTools))
            {
                foreach (var tool in shapeTools.ToList())
                {
                    try { _opts.UnregisterShapeTool?.Invoke(tool.Id); }
                    catch (Exception ex) { LogHelper.WriteLogToFile($"自动移除图形面板工具失败 [{pluginId}/{tool.Id}]: {ex.Message}", LogHelper.LogType.Warning); }
                }
                _pluginShapeTools.Remove(pluginId);
            }

            _loaded.RemoveAt(idx);
            LogHelper.WriteLogToFile($"plugin 已软卸载: {p.Manifest.Id}", LogHelper.LogType.Event);
            RaisePluginListChanged();
            return true;
        }

        /// <summary>
        /// 彻底卸载并删除指定 plugin：软卸载（若已加载）→ 清理启用状态 → 使程序集缓存失效 → 删除插件目录。
        /// 不兼容（未加载）的插件同样可删除；返回是否成功删除目录。
        /// </summary>
        public bool UninstallPlugin(string pluginId)
        {
            if (string.IsNullOrEmpty(pluginId)) return false;

            var dir = FindPluginDirectory(pluginId);
            if (dir == null) return false;

            // 已加载则先软卸载（未加载如"版本不兼容"时 UnloadPlugin 返回 false，但无需因此失败）
            UnloadPlugin(pluginId);

            // 清理启用状态并持久化，避免重装同名插件时仍沿用旧的禁用记录
            _enabledState.Remove(pluginId);
            SaveEnabledState();

            // 使该目录解析过的依赖程序集缓存失效（若之后重新安装同目录插件，需从磁盘重新加载 DLL）
            InvalidateAssemblyCacheForPlugin(dir);

            if (!TryDeletePluginDir(dir))
            {
                // 目录暂时删不掉（插件内原生依赖仍被本进程占用）：
                // 已登记为"待删除"，下次启动时会被清掉；这里仍要刷新清单让 UI 反映状态变化。
                RaisePluginListChanged();
                return false;
            }

            RaisePluginListChanged();
            LogHelper.WriteLogToFile($"plugin 已卸载删除: {pluginId}", LogHelper.LogType.Event);
            return true;
        }

        /// <summary>
        /// 删除插件目录。插件内的原生依赖（如 documenttoimage 的 pdfium.dll）一旦被本进程
        /// LoadLibrary 加载，运行期就无法删除（表现为"对路径 xxx 的访问被拒绝"）。
        /// 因此这里先做"GC + 终结器回收 + 短暂重试"，尽量在本进程内删掉；
        /// 仍失败则登记到 .pending-delete.json，交由下次启动（此时文件尚未被加载）删除。
        /// </summary>
        private bool TryDeletePluginDir(string dir)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (!Directory.Exists(dir)) return true;
                    Directory.Delete(dir, recursive: true);
                    return true;
                }
                catch (Exception ex)
                {
                    if (attempt == 2)
                    {
                        AddPendingDeleteDir(dir);
                        LogHelper.WriteLogToFile(
                            $"删除 plugin 目录失败（文件可能仍被本进程占用，已登记为待删除，将在下次启动时删除）[{dir}]: {ex.Message}",
                            LogHelper.LogType.Warning);
                        return false;
                    }

                    // 软卸载只解除托管引用，原生 DLL 的句柄要等一次 GC + 终结器回收后才可能释放
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    System.Threading.Thread.Sleep(120);
                }
            }
            return false;
        }

        // ===== 待删除插件目录（运行期删不掉，延后到下次启动） =====

        private List<string> ReadPendingDeleteDirs()
        {
            try
            {
                if (!File.Exists(_pendingDeleteFile)) return new List<string>();
                var list = JsonConvert.DeserializeObject<List<string>>(
                    File.ReadAllText(_pendingDeleteFile, System.Text.Encoding.UTF8));
                return list ?? new List<string>();
            }
            catch
            {
                return new List<string>();
            }
        }

        private void WritePendingDeleteDirs(List<string> dirs)
        {
            try
            {
                if (dirs == null || dirs.Count == 0)
                {
                    if (File.Exists(_pendingDeleteFile)) File.Delete(_pendingDeleteFile);
                    return;
                }

                if (!Directory.Exists(_pluginsRoot)) Directory.CreateDirectory(_pluginsRoot);
                File.WriteAllText(
                    _pendingDeleteFile,
                    JsonConvert.SerializeObject(dirs, Formatting.Indented),
                    System.Text.Encoding.UTF8);
            }
            catch { }
        }

        private void AddPendingDeleteDir(string dir)
        {
            try
            {
                var dirs = ReadPendingDeleteDirs();
                if (!dirs.Any(d => string.Equals(d, dir, StringComparison.OrdinalIgnoreCase)))
                {
                    dirs.Add(dir);
                }
                WritePendingDeleteDirs(dirs);
            }
            catch { }
        }

        /// <summary>
        /// 启动时清理上次遗留的"待删除插件目录"。
        /// 必须在扫描/加载插件之前执行：此时本进程还没加载插件里的 DLL，文件未被占用，删除才能真正成功。
        /// 仍删不掉的（例如被其它进程占用）保留记录，等下一次启动继续尝试。
        /// </summary>
        private void PurgePendingDeleteDirs()
        {
            try
            {
                var dirs = ReadPendingDeleteDirs();
                if (dirs.Count == 0) return;

                var remain = new List<string>();
                foreach (var dir in dirs)
                {
                    if (string.IsNullOrWhiteSpace(dir)) continue;
                    if (!Directory.Exists(dir)) continue;   // 已经删掉了

                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        LogHelper.WriteLogToFile($"已删除上次未删掉的 plugin 目录: {dir}", LogHelper.LogType.Event);
                    }
                    catch (Exception ex)
                    {
                        remain.Add(dir);
                        LogHelper.WriteLogToFile($"启动时删除 plugin 目录仍失败 [{dir}]: {ex.Message}", LogHelper.LogType.Warning);
                    }
                }

                WritePendingDeleteDirs(remain);
            }
            catch { }
        }

        /// <summary>查询某个 plugin 的启用状态（默认启用）</summary>
        public bool IsPluginEnabled(string pluginId)
        {
            if (string.IsNullOrEmpty(pluginId)) return false;
            return _enabledState.TryGetValue(pluginId, out var enabled) ? enabled : true;
        }

        /// <summary>
        /// 设置 plugin 启用状态并持久化；true → LoadPlugin，false → UnloadPlugin。
        /// 返回是否成功（启用时不兼容/加载失败会回滚启用状态并返回 false，供 UI 提示）。
        /// </summary>
        public bool SetPluginEnabled(string pluginId, bool enabled)
        {
            if (string.IsNullOrEmpty(pluginId)) return false;

            if (enabled)
            {
                bool ok = LoadPlugin(pluginId);
                if (ok)
                {
                    _enabledState[pluginId] = true;
                    SaveEnabledState();
                }
                else
                {
                    // 未成功加载（如版本不兼容）：不持久化启用，使 UI 可见其仍为禁用且可标"不兼容"
                    _enabledState[pluginId] = false;
                    SaveEnabledState();
                }
                return ok;
            }
            else
            {
                _enabledState[pluginId] = false;
                SaveEnabledState();
                UnloadPlugin(pluginId);
                return true;
            }
        }

        /// <summary>查询某个 plugin 是否已加载（运行时活动）</summary>
        public bool IsPluginLoaded(string pluginId)
        {
            if (string.IsNullOrEmpty(pluginId)) return false;
            return _loaded.Any(p => string.Equals(p.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        }

        // ===== 主程序向 PluginHost 注册内建路由处理器 =====

        public void RegisterRouteHandler(string route, Func<PluginEntryPoint, object, bool> handler)
        {
            if (string.IsNullOrEmpty(route) || handler == null) return;
            _builtinRouteHandlers[route] = handler;
        }

        /// <summary>查询某个路由是否可用（含声明式入口点或插件运行时注册的处理器）</summary>
        public bool IsRouteAvailable(string route)
        {
            if (string.IsNullOrEmpty(route)) return false;
            return _routeTable.ContainsKey(route)
                || _pluginRouteHandlers.ContainsKey(route)
                || _builtinRouteHandlers.ContainsKey(route);
        }

        /// <summary>获取所有已加载 plugin 的 manifest</summary>
        public IReadOnlyList<PluginManifest> GetLoadedManifests()
        {
            return _loaded.Select(p => p.Manifest).ToList();
        }

        /// <summary>获取所有已安装 plugin 的 manifest（含禁用状态），用于插件工坊展示</summary>
        /// <summary>插件是否已安装（不论启用/加载状态）</summary>
        public bool IsPluginInstalled(string pluginId)
        {
            if (string.IsNullOrEmpty(pluginId)) return false;
            try
            {
                foreach (var info in GetAllInstalledPlugins())
                {
                    if (info.Manifest != null &&
                        string.Equals(info.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 插件是否活跃：已安装 + 已启用 + 加载成功 + 版本兼容。
        /// 主程序 UI 用它条件切换入口（如装了「自定义画笔颜色」插件后，
        /// 「墨迹选项」深/浅色切换按钮变成设置颜色入口）。
        /// </summary>
        public bool IsPluginActive(string pluginId)
        {
            if (string.IsNullOrEmpty(pluginId)) return false;
            try
            {
                foreach (var info in GetAllInstalledPlugins())
                {
                    if (info.Manifest != null &&
                        string.Equals(info.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase))
                    {
                        return info.IsEnabled && info.IsLoaded && info.IsCompatible;
                    }
                }
            }
            catch { }
            return false;
        }

        public IReadOnlyList<InstalledPluginInfo> GetAllInstalledPlugins()
        {
            var result = new List<InstalledPluginInfo>();
            if (!Directory.Exists(_pluginsRoot)) return result;

            foreach (var dir in Directory.GetDirectories(_pluginsRoot, "*", SearchOption.TopDirectoryOnly))
            {
                var manifest = TryReadManifest(dir);
                if (manifest == null) continue;

                result.Add(new InstalledPluginInfo
                {
                    Manifest = manifest,
                    Directory = dir,
                    IsEnabled = IsPluginEnabled(manifest.Id),
                    IsLoaded = IsPluginLoaded(manifest.Id),
                    IsCompatible = IsHostVersionCompatible(manifest)
                });
            }
            return result;
        }

        private PluginManifest TryReadManifest(string pluginDir)
        {
            try
            {
                string manifestFile = Path.Combine(pluginDir, "plugin.icplugin");
                if (!File.Exists(manifestFile)) return null;
                string json = File.ReadAllText(manifestFile, System.Text.Encoding.UTF8);
                return JsonConvert.DeserializeObject<PluginManifest>(json);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"plugin manifest 读取失败 [{pluginDir}]: {ex.Message}", LogHelper.LogType.Warning);
                return null;
            }
        }

        private string FindPluginDirectory(string pluginId)
        {
            if (!Directory.Exists(_pluginsRoot)) return null;
            foreach (var dir in Directory.GetDirectories(_pluginsRoot, "*", SearchOption.TopDirectoryOnly))
            {
                var manifest = TryReadManifest(dir);
                if (manifest != null && string.Equals(manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase))
                {
                    return dir;
                }
            }
            return null;
        }

        private void LoadPluginFromDirectory(string pluginDir)
        {
            try
            {
                var manifest = TryReadManifest(pluginDir);
                if (manifest == null || string.IsNullOrWhiteSpace(manifest.Id))
                {
                    LogHelper.WriteLogToFile($"plugin manifest 无效 [{pluginDir}]", LogHelper.LogType.Warning);
                    return;
                }

                // 最低主程序版本校验：主程序版本低于插件要求时跳过加载（不进 _loaded，避免被误判为已加载而拒绝重装）
                if (!IsHostVersionCompatible(manifest))
                {
                    LogHelper.WriteLogToFile(
                        $"plugin 因主程序版本过低跳过加载: {manifest.Id} 需要主程序 ≥ {manifest.MinHostVersion}，当前 {HostVersion}",
                        LogHelper.LogType.Warning);
                    return;
                }

                if (_loaded.Any(p => string.Equals(p.Manifest.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    LogHelper.WriteLogToFile($"plugin 已加载，跳过: {manifest.Id}", LogHelper.LogType.Trace);
                    return;
                }

                if (manifest.EntryPoints != null)
                {
                    foreach (var ep in manifest.EntryPoints)
                    {
                        if (string.IsNullOrWhiteSpace(ep?.Route)) continue;
                        _routeTable[ep.Route] = ep;
                    }
                }

                IPlugin pluginInstance = null;
                if (!string.IsNullOrWhiteSpace(manifest.EntryAssembly) && !string.IsNullOrWhiteSpace(manifest.EntryClass))
                {
                    string asmPath = Path.Combine(pluginDir, manifest.EntryAssembly);
                    if (!File.Exists(asmPath))
                    {
                        LogHelper.WriteLogToFile($"plugin 入口程序集不存在: {asmPath}", LogHelper.LogType.Warning);
                    }
                    else
                    {
                        try
                        {
                            // 用 LoadFrom 而非 Assembly.Load(byte[])：字节加载的程序集没有代码基址，
                            // 插件内 WPF 窗口的 InitializeComponent（pack URI 的 BAML 资源解析）必然
                            // 失败（表现为"不具有由 URI 识别的资源"）。LoadFrom 保留代码基址，
                            // XAML/资源正常；由此产生的文件锁定由 .pending-delete 机制兜底。
                            // 同时缓存到 _resolvedAssemblies：WPF 资源解析会按程序集全名再次
                            // Assembly.Load，届时经 AssemblyResolve 命中这里返回的同一实例。
                            var asm = Assembly.LoadFrom(asmPath);
                            lock (_resolvedAssemblies)
                            {
                                _resolvedAssemblies[Path.GetFileNameWithoutExtension(asmPath)] = asm;
                                _resolvedAssemblyPaths[Path.GetFileNameWithoutExtension(asmPath)] = asmPath;
                            }
                            LogHelper.WriteLogToFile($"已加载入口程序集并缓存: {asmPath}", LogHelper.LogType.Trace);
                            var type = asm.GetType(manifest.EntryClass, throwOnError: false);
                            if (type == null || !typeof(IPlugin).IsAssignableFrom(type))
                            {
                                LogHelper.WriteLogToFile($"plugin 入口类无效: {manifest.EntryClass}", LogHelper.LogType.Warning);
                            }
                            else
                            {
                                pluginInstance = (IPlugin)Activator.CreateInstance(type);
                                // 设置当前加载上下文，让 RegisterRouteHandler/RegisterSelectionControlBar
                                // 能自动关联到该 pluginId
                                _currentLoadingPluginId = manifest.Id;
                                try
                                {
                                    pluginInstance.Initialize(this);
                                }
                                finally
                                {
                                    _currentLoadingPluginId = null;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            LogHelper.WriteLogToFile($"plugin 初始化失败 [{manifest.Id}]: {ex.Message}", LogHelper.LogType.Error);
                        }
                    }
                }

                // Initialize 失败（pluginInstance == null）时不添加到 _loaded，
                // 否则后续 LoadPlugin 会误判为"已加载"而拒绝重新加载
                if (pluginInstance == null && !string.IsNullOrWhiteSpace(manifest.EntryAssembly))
                {
                    // 清理已注册的声明式入口点（因为插件实际未成功加载）
                    if (manifest.EntryPoints != null)
                    {
                        foreach (var ep in manifest.EntryPoints)
                        {
                            if (string.IsNullOrWhiteSpace(ep?.Route)) continue;
                            _routeTable.Remove(ep.Route);
                        }
                    }
                    LogHelper.WriteLogToFile($"plugin 入口实例创建失败，未添加到已加载列表 [{manifest.Id}]", LogHelper.LogType.Warning);
                    return;
                }

                _loaded.Add(new LoadedPlugin
                {
                    Manifest = manifest,
                    Directory = pluginDir,
                    Instance = pluginInstance
                });

                LogHelper.WriteLogToFile($"plugin 已加载: {manifest.Id} v{manifest.Version}", LogHelper.LogType.Event);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"LoadPluginFromDirectory 失败 [{pluginDir}]: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>关闭所有 plugin 并触发 ApplicationExiting 事件</summary>
        public void ShutdownAll()
        {
            try
            {
                // 软件退出：插件 Shutdown 里的清理不得撤销文档打开方式注册，
                // 否则下次关闭状态下双击文档无法拉起本程序。
                DocumentFileAssociationHelper.NotifyApplicationExiting();

                ApplicationExiting?.Invoke(this, EventArgs.Empty);

                foreach (var p in _loaded)
                {
                    try { p.Instance?.Shutdown(); }
                    catch (Exception ex) { LogHelper.WriteLogToFile($"plugin 关闭异常 [{p.Manifest.Id}]: {ex.Message}", LogHelper.LogType.Error); }
                }
                _loaded.Clear();
                _routeTable.Clear();
                _pluginRouteHandlers.Clear();
                _routeOwners.Clear();
                _pluginControlBars.Clear();
                _pluginSettingsPanels.Clear();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"PluginHost.ShutdownAll 失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        private void LoadEnabledState()
        {
            try
            {
                if (!File.Exists(_pluginsStateFile)) return;
                string json = File.ReadAllText(_pluginsStateFile, System.Text.Encoding.UTF8);
                var dict = JsonConvert.DeserializeObject<Dictionary<string, bool>>(json);
                if (dict != null)
                {
                    foreach (var kv in dict) _enabledState[kv.Key] = kv.Value;
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"读取 plugins.json 失败: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        private void SaveEnabledState()
        {
            try
            {
                if (!Directory.Exists(_pluginsRoot))
                    Directory.CreateDirectory(_pluginsRoot);
                string json = JsonConvert.SerializeObject(_enabledState, Formatting.Indented);
                File.WriteAllText(_pluginsStateFile, json, System.Text.Encoding.UTF8);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"写入 plugins.json 失败: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        private class LoadedPlugin
        {
            public PluginManifest Manifest { get; set; }
            public string Directory { get; set; }
            public IPlugin Instance { get; set; }
        }
    }

    /// <summary>主程序注入 PluginHost 的能力委托集合</summary>
    public class PluginHostOptions
    {
        public Func<InkCanvas> GetInkCanvas { get; set; }
        public Func<IReadOnlyList<UIElement>> GetSelectedElements { get; set; }
        public Action<UIElement> CommitElementInsertHistory { get; set; }
        public Func<StrokeCollection, StrokeCollection, bool> ReplaceStrokes { get; set; }
        public Action<bool> SetInkPreviewSuppressed { get; set; }
        public Func<string> GetAutoSavedStrokesLocation { get; set; }
        public Func<int> GetPhotoClarityDpi { get; set; }
        public Action<BitmapImage, string> AddCapturedPhoto { get; set; }
        public Action<string, BitmapImage> UpdateCapturedPhoto { get; set; }
        public Func<string, BitmapImage, bool> ReplaceDocumentImageOnCanvas { get; set; }
        public Func<int> GetCurrentPageIndex { get; set; }
        public Func<string, bool> RestoreDocumentPageIfSaved { get; set; }
        public Func<string, bool> HasCapturedPhotoForFile { get; set; }
        public Action<UIElement> RegisterSelectionControlBar { get; set; }
        public Action<UIElement> UnregisterSelectionControlBar { get; set; }

        // 「图形」面板通用扩展点（浮动栏 + 白板栏）
        public Action<string, int, Func<UIElement>> RegisterShapeTool { get; set; }
        public Action<string> UnregisterShapeTool { get; set; }
        public Action HideShapePanelIfNotPinned { get; set; }
        public Action RefreshShapeToolLayout { get; set; }
        public Func<IReadOnlyList<ToolbarReorderGroup>> GetReorderableToolbarGroups { get; set; }
        public Func<string, IReadOnlyList<string>, bool> ApplyToolbarOrder { get; set; }
        public Action<string> ResetToolbarPlacement { get; set; }
        public Action<string, IReadOnlyList<string>> SetToolbarHidden { get; set; }
        public Func<IReadOnlyList<HotkeyActionInfo>> GetHotkeyActions { get; set; }
        public Func<string, string, bool> SetHotkey { get; set; }
        public Func<string, bool> ResetHotkey { get; set; }
        public Action ResetAllHotkeys { get; set; }
        public Func<string, string, IReadOnlyList<HotkeyActionInfo>> GetConflictingHotkeys { get; set; }
        public Action SuspendHotkeys { get; set; }
        public Action ResumeHotkeys { get; set; }

        // 画笔颜色调色板（普通色 0-8 + 荧光笔 101-106）
        public Func<IReadOnlyList<PenColorSlotInfo>> GetPenColorSlots { get; set; }
        public Func<int, Color, bool> SetPenColorSlot { get; set; }
        public Action<int> ResetPenColorSlot { get; set; }
        public Action ResetPenColors { get; set; }
        public Func<int> GetCurrentPenColorIndex { get; set; }
        public Func<int, bool> SelectPenColor { get; set; }
        public Func<int> GetDefaultPenColorIndex { get; set; }
        public Action<int> SetDefaultPenColorIndex { get; set; }
        public Func<int> GetDefaultDesktopPenColorIndex { get; set; }
        public Action<int> SetDefaultDesktopPenColorIndex { get; set; }
        public Func<int> GetDefaultBoardLightPenColorIndex { get; set; }
        public Action<int> SetDefaultBoardLightPenColorIndex { get; set; }
        public Func<int> GetDefaultBoardDarkPenColorIndex { get; set; }
        public Action<int> SetDefaultBoardDarkPenColorIndex { get; set; }

        // 画布底色（插件自定义，主程序负责渲染）
        public Func<Color, string, string, Color?> PickColor { get; set; }
        public Func<Color> GetCanvasBackgroundColor { get; set; }
        public Func<bool> IsCanvasBackgroundCustomized { get; set; }
        public Func<bool> IsCanvasGridVisible { get; set; }
        public Func<Color, bool> SetCanvasBackgroundColor { get; set; }
        public Action ResetCanvasBackgroundColor { get; set; }
    }

    /// <summary>已安装 plugin 信息（含启用/加载状态），用于插件工坊展示</summary>
    public class InstalledPluginInfo
    {
        public PluginManifest Manifest { get; set; }
        public string Directory { get; set; }
        public bool IsEnabled { get; set; }
        public bool IsLoaded { get; set; }
        /// <summary>主程序版本是否满足该插件要求的最低版本（false 时不应启用/加载）</summary>
        public bool IsCompatible { get; set; }
    }
}
