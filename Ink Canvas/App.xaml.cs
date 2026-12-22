using Ink_Canvas.Helpers;
using iNKORE.UI.WPF.Modern.Controls;
using System;
using System.Linq;
using System.IO;
using System.IO.Pipes;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Windows;
using MessageBox = System.Windows.MessageBox;
using Microsoft.Win32;

namespace Ink_Canvas
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        public const string VideoPresenterLaunchArgument = "--video-presenter";
        public const string SingleInstancePipeName = "Ink_Canvas_Ultra_CommandPipe";
        public const string ActivateVideoPresenterCommand = "activate-video-presenter";

        System.Threading.Mutex mutex;

        public static string[] StartArgs = null;
        public static string RootPath = Environment.GetEnvironmentVariable("APPDATA") + "\\Ink Canvas\\";

        /// <summary>
        /// 用户数据目录（始终可写），用于存放 Settings.json 等需要持久化的用户数据。
        /// 即使程序被安装到 Program Files 等需要管理员权限才能写入的目录，
        /// 该路径仍然可由当前用户写入，避免设置静默保存失败的问题。
        /// </summary>
        public static string UserDataPath = Environment.GetEnvironmentVariable("APPDATA") + "\\Ink Canvas\\";
        private static bool _userDataPathInitialized = false;

        public static string DefaultAutoSavedStrokesLocation =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Ink Canvas");

        public static bool IsForeignUserProfilePath(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return false;

                string currentProfile = Environment.GetEnvironmentVariable("USERPROFILE");
                if (string.IsNullOrEmpty(currentProfile)) return false;
                if (path.StartsWith(currentProfile, StringComparison.OrdinalIgnoreCase)) return false;

                const string usersMarker = @"\Users\";
                int usersIdx = path.IndexOf(usersMarker, StringComparison.OrdinalIgnoreCase);
                if (usersIdx < 0) return false;

                int afterUsers = usersIdx + usersMarker.Length;
                int nextSlash = path.IndexOf('\\', afterUsers);
                if (nextSlash < 0) return false;

                // 取出 <盘>:\Users\<用户名> 段，本机不存在该用户目录才视为外来配置
                string foreignProfile = path.Substring(0, nextSlash);
                return !Directory.Exists(foreignProfile);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 初始化 UserDataPath 并在首次启动时把旧版本遗留在 exe 目录下的 Settings.json 迁移过来。
        /// 必须在 App_Startup 中 RootPath 被重新赋值之后调用。
        /// </summary>
        public static void InitializeUserDataPath()
        {
            if (_userDataPathInitialized) return;
            _userDataPathInitialized = true;
            try
            {
                if (!Directory.Exists(UserDataPath))
                {
                    Directory.CreateDirectory(UserDataPath);
                }

                string legacySettings = RootPath + "Settings.json";
                string newUserSettings = UserDataPath + "Settings.json";
                // 仅当新位置不存在、旧位置存在且二者路径不同时迁移，避免覆盖新位置已有的设置
                if (!File.Exists(newUserSettings)
                    && File.Exists(legacySettings)
                    && !string.Equals(
                        System.IO.Path.GetFullPath(legacySettings).TrimEnd('\\'),
                        System.IO.Path.GetFullPath(newUserSettings).TrimEnd('\\'),
                        StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        File.Copy(legacySettings, newUserSettings, false);
                        LogHelper.NewLog("Migrated Settings.json from exe directory to user data directory: "
                                         + newUserSettings);
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile(
                            "Failed to migrate Settings.json: " + ex.Message,
                            LogHelper.LogType.Error);
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile(
                    "InitializeUserDataPath failed: " + ex.Message,
                    LogHelper.LogType.Error);
            }
        }

        public enum StartupMode
        {
            Normal,
            Whiteboard,
            Camera,
            WhiteboardAndCamera
        }

        public static StartupMode CurrentStartupMode = StartupMode.Normal;

        public App()
        {
            // 必须在任何窗口/资源创建之前执行：全局关闭 iNKORE 的 MaximizedWindowFixer。
            // 详见 DisableMaximizedWindowFixer 注释（PInvokeStackImbalance 根治）。
            DisableMaximizedWindowFixer();
            InitializeWpfStylusSafetySettings();
            this.Startup += new StartupEventHandler(App_Startup);
            this.DispatcherUnhandledException += App_DispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += CurrentDomain_UnobservedTaskException;
            // 正常退出前有限等待在途的后台崩溃 dump 写完，避免弹窗提示路径下进程退出截断 dump
            this.Exit += (s, e) => Helpers.CrashDumpHelper.WaitForPendingDump(2000);
            // 部分设备（Win10 / 旧显卡驱动）上 Mica/Acrylic 背景合成失败，窗口内容渲染成纯黑
            //（用户反馈"窗口变黑"）。全局兜底：任何窗口 Loaded 时检查 XAML 声明的背景类型，
            // 设备不支持该类型则移除 backdrop，回退为普通窗口（由窗口/内容 Border 的背景着色）
            EventManager.RegisterClassHandler(typeof(Window), Window.LoadedEvent,
                new RoutedEventHandler(App_WindowLoadedSafeBackdrop), true);
        }

        private void App_WindowLoadedSafeBackdrop(object sender, RoutedEventArgs e)
        {
            try
            {
                var window = sender as Window;
                if (window == null) return;
                var declared = (iNKORE.UI.WPF.Modern.Helpers.Styles.BackdropType)
                    window.GetValue(iNKORE.UI.WPF.Modern.Controls.Helpers.WindowHelper.SystemBackdropTypeProperty);
                if (declared != iNKORE.UI.WPF.Modern.Helpers.Styles.BackdropType.None
                    && !iNKORE.UI.WPF.Modern.Helpers.Styles.BackdropHelper.IsSupported(declared))
                {
                    iNKORE.UI.WPF.Modern.Helpers.Styles.BackdropHelper.Remove(window);
                }
            }
            catch { }
        }

        /// <summary>
        /// 后台 Task 的未观察异常：默认行为仅在 GC 终结时抛出。这里只记录日志并标记已观察，
        /// 避免被某些宿主环境升级为进程崩溃；不改变任务本身的结果。
        /// </summary>
        private void CurrentDomain_UnobservedTaskException(object sender, System.Threading.Tasks.UnobservedTaskExceptionEventArgs e)
        {
            try
            {
                LogHelper.NewLog("UnobservedTaskException: " + e.Exception);
            }
            catch { }
            e.SetObserved();
        }

        /// <summary>
        /// 根治 iNKORE.UI.WPF.Modern 的 PInvokeStackImbalance（官方 issue #13）：
        /// 该库 MaximizedWindowFixer 内部的 GetWindowPlacement P/Invoke 签名错误（按值传结构体，
        /// 而 Win32 需要指针），x86 下触发 MDA 栈不对称。库的 TheWindowStyle 默认把
        /// WindowHelper.FixMaximizedWindow 设为 True，从而给窗口挂载该 fixer。
        /// 这里在依赖属性元数据层用 CoerceValueCallback 把该属性的有效值强制固定为 false，
        /// 优先级高于任何样式 setter，覆盖本程序窗口以及插件动态创建的窗口。
        /// </summary>
        private static void DisableMaximizedWindowFixer()
        {
            try
            {
                var dp = iNKORE.UI.WPF.Modern.Controls.Helpers.WindowHelper.FixMaximizedWindowProperty;
                // 保留库的 PropertyChangedCallback（OnFixMaximizedWindowChanged）——
                // 它在收到 false 时会 ClearValue(MaximizedWindowFixer)，主动卸载已挂载的 fixer。
                dp.OverrideMetadata(
                    typeof(Window),
                    new PropertyMetadata(false, null, (d, baseValue) => false));
            }
            catch
            {
                // 覆盖失败不应阻断启动；各窗口 XAML 的本地值 False 作为兜底。
            }
        }

        private static void InitializeWpfStylusSafetySettings()
        {
            try
            {
                AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.DisableStylusAndTouchSupport", false);
                AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", false);
            }
            catch { }
        }

        private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            try
            {
                if (e.ExceptionObject is Exception ex)
                {
                    LogHelper.NewLog("Non-UI thread unhandled exception: " + ex.ToString());
                }
                else
                {
                    LogHelper.NewLog("Non-UI thread unhandled exception (unknown type)");
                }
                // 崩溃日志立即同步落盘：后台线程/损坏状态异常后进程可能被硬终止，
                // ProcessExit 不保证触发，必须在这里等日志真正写盘后再做 dump 与重启。
                try { LogHelper.Flush(); } catch { }
                // 崩溃现场保留：写本地 MiniDump（不联网），供事后用 WinDbg/VS 分析
                Helpers.CrashDumpHelper.TryWriteDump("unhandled", e.ExceptionObject as Exception);
            }
            catch { }

            // 后台线程 / 损坏状态异常（ACCESS_VIOLATION 等）不经过 UI 线程的
            // DispatcherUnhandledException，若不做处理则进程直接终止：既不会触发
            // “崩溃静默重启”，也不会写入 RestartReason.txt，导致重启后无法弹出恢复询问。
            // 因此这里同样执行：保存会话快照 → 写静默重启标记 → 重启新进程。
            try
            {
                var mw = Application.Current?.MainWindow as Ink_Canvas.MainWindow;
                TrySnapshotRestartAndExit(mw, "silent");
            }
            catch { }
        }

        /// <summary>连续（快速）崩溃时允许的自动重启次数上限：超过后不再自动重启，避免"启动即崩"引发的无限重启死循环。</summary>
        private const int MaxConsecutiveCrashRestarts = 3;

        /// <summary>应用健康运行多少秒后把崩溃重启计数清零（避免把正常的手动重启计入）。</summary>
        private const int CrashRestartCounterResetSeconds = 45;

        /// <summary>本次会话是否已因"连续崩溃"而放弃自动重启（供崩溃处理器决定是否提示并结束进程）。</summary>
        private static bool _crashRestartSuppressed;

        /// <summary>崩溃重启计数文件：放在用户数据目录，不依赖设置文件是否已成功加载。</summary>
        private static string CrashRestartCounterFile
        {
            get { return Path.Combine(UserDataPath, "CrashRestartCount.txt"); }
        }

        private static int ReadCrashRestartCount()
        {
            try
            {
                if (!File.Exists(CrashRestartCounterFile)) return 0;
                int count;
                return int.TryParse(File.ReadAllText(CrashRestartCounterFile).Trim(), out count) && count > 0 ? count : 0;
            }
            catch { return 0; }
        }

        private static void WriteCrashRestartCount(int count)
        {
            try
            {
                if (!Directory.Exists(UserDataPath)) Directory.CreateDirectory(UserDataPath);
                File.WriteAllText(
                    CrashRestartCounterFile,
                    count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch { }
        }

        /// <summary>
        /// 应用已健康运行一段时间后清零崩溃重启计数。
        /// 必须"延迟"清零而不是"启动即清零"：当主窗口构造失败时崩溃发生在启动后零点几秒内，
        /// 若启动就清零则计数永远为 0，防抖会完全失效。
        /// </summary>
        private void ScheduleCrashRestartCounterReset()
        {
            try
            {
                var timer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(CrashRestartCounterResetSeconds)
                };
                timer.Tick += (s, e) =>
                {
                    try
                    {
                        timer.Stop();
                        WriteCrashRestartCount(0);
                    }
                    catch { }
                };
                timer.Start();
            }
            catch { }
        }

        private bool TrySnapshotRestartAndExit(Ink_Canvas.MainWindow mw, string reason)
        {
            bool silentRestart = true;
            if (Ink_Canvas.MainWindow.Settings?.Advanced != null)
            {
                silentRestart = Ink_Canvas.MainWindow.Settings.Advanced.IsEnableSilentRestartOnCrash;
            }
            if (!silentRestart) return false;

            // 0) 记录本次崩溃并判定是否还能继续自动重启
            int crashCount = ReadCrashRestartCount() + 1;
            WriteCrashRestartCount(crashCount);
            _crashRestartSuppressed = crashCount > MaxConsecutiveCrashRestarts;

            // 1) 先写 reason（最轻量，确保重启后能识别“需要恢复询问”）；放弃重启时无此必要
            if (!_crashRestartSuppressed)
            {
                WriteRestartReason(reason);
            }

            // 2) 尽量在进程终止前把快照落盘（后台线程需要切到 UI 线程访问画布）
            if (mw != null)
            {
                try
                {
                    if (Dispatcher.CheckAccess())
                    {
                        try { mw.SaveLastSessionSnapshot(); } catch { }
                    }
                    else
                    {
                        try { Dispatcher.BeginInvoke(new Action(() => { try { mw.SaveLastSessionSnapshot(); } catch { } })); } catch { }
                        // BeginInvoke 不等待；进程即将终止，交给编辑器尽可能排队的动作执行。
                    }
                }
                catch { }
            }

            // 3) 已判定为"连续崩溃"：不再重启，交回调用方提示用户并结束进程
            if (_crashRestartSuppressed)
            {
                LogHelper.WriteLogToFile(
                    $"连续 {crashCount} 次崩溃重启，已停止自动重启（避免无限重启循环）。"
                    + "请把日志反馈给开发者，排查第一次崩溃的原因。",
                    LogHelper.LogType.Error);
                // 此分支直接返回、不再重启，进程随后退出：先确保这条日志落盘
                try { LogHelper.Flush(); } catch { }
                return false;
            }

            // 重启前把挂起的设置防抖落盘、后台 dump 写完、日志队列排空：崩溃路径不再经过 Window_Closed 的正常收尾
            try { Ink_Canvas.MainWindow.SaveSettingsToFileNow(); } catch { }
            try { Helpers.CrashDumpHelper.WaitForPendingDump(3000); } catch { }
            try { Helpers.LogHelper.Flush(); } catch { }

            try { RestartApplication(); } catch { }
            return true;
        }

        private void WriteRestartReason(string reason)
        {
            try
            {
                // 空值防护：崩溃路径下 MainWindow 可能只构造了一半，Settings.Automation 也可能还没实例化
                string location = Ink_Canvas.MainWindow.Settings?.Automation?.AutoSavedStrokesLocation;
                string autoPath = !string.IsNullOrEmpty(location)
                    ? location
                    : DefaultAutoSavedStrokesLocation;
                var basePath = autoPath + @"\Auto Saved - Session";
                try { if (!Directory.Exists(basePath)) Directory.CreateDirectory(basePath); } catch { }
                File.WriteAllText(basePath + @"\RestartReason.txt", reason);
            }
            catch { }
        }

        private void App_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            try
            {
                LogHelper.NewLog("UI thread unhandled exception: " + e.Exception?.ToString() ?? "Unknown exception");
                // 崩溃日志先同步落盘（上限 2 秒），确保进程被硬终止时日志仍在
                try { LogHelper.Flush(); } catch { }

                // 参考 community：InkCanvas.DynamicRenderer 在后台线程访问 RootVisual 时会抛
                // “调用线程无法访问此对象/because another thread owns it”。这是 WPF 已知问题，
                // 不影响文档状态；吞掉并继续运行，避免复杂笔迹/快速切换工具时静默重启。
                if (e.Exception is InvalidOperationException invalidOpEx)
                {
                    string msg = invalidOpEx.Message ?? "";
                    string stack = invalidOpEx.StackTrace ?? "";
                    if (msg.Contains("调用线程无法访问此对象") || msg.Contains("because another thread owns it")
                        || stack.Contains("DynamicRenderer") || stack.Contains("CompositionTarget.get_RootVisual"))
                    {
                        LogHelper.WriteLogToFile("检测到 DynamicRenderer 线程访问异常（已安全处理）: " + invalidOpEx.Message, LogHelper.LogType.Warning);
                        e.Handled = true;
                        return;
                    }
                }
                // 崩溃现场保留：后台写本地 MiniDump（一次性，后续异常由守卫跳过）。
                // 后台执行避免编码/写盘阻塞 UI 线程；重启前由 TrySnapshotRestartAndExit 有限等待、
                // 正常退出由 Application.Exit 有限等待，保证 dump 完整落盘。
                Helpers.CrashDumpHelper.TryWriteDumpAsync("ui", e.Exception);
            }
            catch { }

            try
            {
                var mw = Application.Current?.MainWindow as Ink_Canvas.MainWindow;
                if (mw != null)
                {
                    // 复用共享逻辑：写理由 → 保存快照 → 重启。若已静默重启走 e.Handled=true 直接返回。
                    if (TrySnapshotRestartAndExit(mw, "silent"))
                    {
                        e.Handled = true;
                        return;
                    }
                }
            }
            catch { }

            try
            {
                var mw2 = Application.Current?.MainWindow as Ink_Canvas.MainWindow;
                if (mw2 != null)
                {
                    Ink_Canvas.MainWindow.ShowNewMessage("抱歉，出现未预期的异常，可能导致 Ink Canvas 画板运行不稳定。\n建议保存墨迹后重启应用。", true);
                }
                else
                {
                    MessageBoxHelper.Show("抱歉，出现未预期的异常，可能导致 Ink Canvas 画板运行不稳定。\n建议保存墨迹后重启应用。", "Ink Canvas", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch
            {
                try { MessageBoxHelper.Show("抱歉，出现未预期的异常，应用可能运行不稳定。\n建议保存墨迹后重启应用。", "Ink Canvas", MessageBoxButton.OK, MessageBoxImage.Warning); } catch { }
            }
            e.Handled = true;

            // 连续崩溃时上面已放弃自动重启：提示过后直接结束进程，
            // 否则会留下一个"没有可用窗口"的僵尸进程，用户只能手动去任务管理器结束。
            if (_crashRestartSuppressed)
            {
                try { Shutdown(); } catch { }
            }
        }

        private void RestartApplication()
        {
            try
            {
                string exePath = Assembly.GetExecutingAssembly().Location;
                if (string.IsNullOrEmpty(exePath))
                {
                    try { exePath = Process.GetCurrentProcess()?.MainModule?.FileName; } catch { }
                }
                if (string.IsNullOrEmpty(exePath))
                {
                    try
                    {
                        var args0 = Environment.GetCommandLineArgs();
                        if (args0 != null && args0.Length > 0) exePath = args0[0];
                    }
                    catch { }
                }
                if (string.IsNullOrEmpty(exePath)) return;

                string args = (StartArgs != null && StartArgs.Length > 0) ? string.Join(" ", StartArgs) : string.Empty;
                // 使用 -m 允许新进程在旧进程尚未释放互斥量时启动，避免重启失败
                if (!string.IsNullOrEmpty(args)) args += " ";
                args += "-m";
                Process.Start(exePath, args);
            }
            catch { }
            finally
            {
                LogHelper.NewLog("Ink Canvas automatically restarting due to unhandled exception");
                Application.Current.Shutdown();
            }
        }

        void App_Startup(object sender, StartupEventArgs e)
        {
            // 尽早关闭 WPF "Resource not found" 调试噪音（只影响调试器输出，不影响任何运行行为）。
            // 必须在资源初始化 / MainWindow 创建之前执行，否则 TraceResourceDictionary 已开始输出。
            Helpers.SkipResourceNotFound.Install();

            /*if (!StoreHelper.IsStoreApp) */RootPath = AppDomain.CurrentDomain.SetupInformation.ApplicationBase;

            // RootPath 已就绪，初始化用户数据目录（含旧设置迁移）
            InitializeUserDataPath();

            LogHelper.NewLog(string.Format("Ink Canvas Starting (Version: {0})", Assembly.GetExecutingAssembly().GetName().Version.ToString()));

            mutex = new System.Threading.Mutex(true, "Ink_Canvas_Ultra", out bool ret);

            if (!ret && !e.Args.Contains("-m")) //-m multiple
            {
                LogHelper.NewLog("Detected existing instance");

                // 如果启动参数包含文档路径，尝试转发给已运行的实例处理
                string documentPath = e.Args.FirstOrDefault(IsDocumentFilePath);
                if (!string.IsNullOrEmpty(documentPath) && TryNotifyExistingInstance($"document-open|{documentPath}"))
                {
                    LogHelper.NewLog("Document open request sent to existing instance");
                    Environment.Exit(0);
                }

                if (IsVideoPresenterLaunchRequested(e.Args) && TryNotifyExistingInstance())
                {
                    LogHelper.NewLog("Ink Canvas activation request sent to existing instance");
                    Environment.Exit(0);
                }
                MessageBoxHelper.Show("已有一个程序实例正在运行");
                LogHelper.NewLog("Ink Canvas automatically closed");
                Environment.Exit(0);
            }

            StartArgs = e.Args;

            // 崩溃重启防抖：安排"应用健康运行若干秒后清零崩溃重启计数"。
            // 崩溃计数只在真正崩溃（TrySnapshotRestartAndExit）时自增，正常启动不会自增，
            // 因此这里延迟清零不会影响"连续崩溃"的判定。
            ScheduleCrashRestartCounterReset();

            ParseCommandLineArgs(e.Args);

            try
            {
                Helpers.ResourceDictionaryHelper.EnsureStartupThemeKeys();
            }
            catch { }
        }

        private void ParseCommandLineArgs(string[] args)
        {
            if (args == null || args.Length == 0) return;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                string lowerArg = arg.ToLower();

                // 文件关联注册命令：Ink Canvas Ultra.exe --open-document "<路径>"
                // 显式参数可避免把以 "-" 开头的文件名误判为启动开关。
                if (lowerArg == "--open-document" || lowerArg == "-o")
                {
                    if (i + 1 < args.Length && IsDocumentFilePath(args[i + 1]))
                    {
                        PendingDocumentPath = args[i + 1];
                        i++;
                    }
                    continue;
                }

                if (lowerArg.StartsWith("inkcanvasultra://"))
                {
                    string path = lowerArg.Substring("inkcanvasultra://".Length);
                    if (path.StartsWith("whiteboard"))
                    {
                        if (path.Contains("camera"))
                        {
                            CurrentStartupMode = StartupMode.WhiteboardAndCamera;
                        }
                        else
                        {
                            CurrentStartupMode = StartupMode.Whiteboard;
                        }
                    }
                    else if (path.StartsWith("camera") || path.StartsWith("video-presenter"))
                    {
                        CurrentStartupMode = StartupMode.Camera;
                    }
                    continue;
                }
                
                if (lowerArg == "--whiteboard" || lowerArg == "-w" || lowerArg == "--whiteboard-mode")
                {
                    CurrentStartupMode = StartupMode.Whiteboard;
                }
                else if (lowerArg == "--camera" || lowerArg == "-c" || lowerArg == "--video-presenter")
                {
                    CurrentStartupMode = StartupMode.Camera;
                }
                else if (lowerArg == "--whiteboard-camera" || lowerArg == "--whiteboard-and-camera")
                {
                    CurrentStartupMode = StartupMode.WhiteboardAndCamera;
                }
                else if (IsDocumentFilePath(arg))
                {
                    PendingDocumentPath = arg;
                }
            }
        }

        /// <summary>是否为插件支持的文档文件路径（Word / Excel / PDF）</summary>
        private static bool IsDocumentFilePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            return ext == ".doc" || ext == ".docx" || ext == ".xls" || ext == ".xlsx" || ext == ".pdf";
        }

        /// <summary>启动时待处理的文档文件路径（由 document-viewer 插件处理）</summary>
        public static string PendingDocumentPath { get; set; }

        public static void RegisterUriScheme()
        {
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                string protocolName = "inkcanvasultra";

                using (RegistryKey key = Registry.ClassesRoot.CreateSubKey(protocolName))
                {
                    key.SetValue("", "URL:Ink Canvas Ultra Protocol");
                    key.SetValue("URL Protocol", "");

                    using (RegistryKey shellKey = key.CreateSubKey("shell"))
                    using (RegistryKey openKey = shellKey.CreateSubKey("open"))
                    using (RegistryKey commandKey = openKey.CreateSubKey("command"))
                    {
                        commandKey.SetValue("", $"\"{exePath}\" \"%1\"");
                    }
                }

                LogHelper.NewLog("URI scheme registered successfully: inkcanvasultra://");
            }
            catch (Exception ex)
            {
                // 注册 URI 协议需要写 HKEY_CLASSES_ROOT，非管理员运行时会失败。
                // 这是可接受的降级（只影响 inkcanvasultra:// 唤起），不该报成 Error 吓人。
                LogHelper.WriteLogToFile($"Failed to register URI scheme: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        private bool TryNotifyExistingInstance(string command = null)
        {
            try
            {
                using (var client = new NamedPipeClientStream(".", SingleInstancePipeName, PipeDirection.Out))
                {
                    client.Connect(1500);
                    using (var writer = new StreamWriter(client, Encoding.UTF8, 1024, true))
                    {
                        writer.Write(command ?? ActivateVideoPresenterCommand);
                        writer.Flush();
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                LogHelper.NewLog("Failed to notify existing instance | " + ex);
                return false;
            }
        }

        private bool IsVideoPresenterLaunchRequested(string[] args)
        {
            return args != null && args.Any(arg => string.Equals(arg, VideoPresenterLaunchArgument, StringComparison.OrdinalIgnoreCase));
        }

        private void ScrollViewer_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            try
            {
                // PPT 放映或画板“选择”态下，窗口级 Window_MouseWheel 已经独占滚轮
                // （翻页 / 整页平移缩放）。这里再滚动设置页 ScrollViewer 会造成一次滚轮两种动作。
                if (Application.Current?.MainWindow is Ink_Canvas.MainWindow mw && mw.IsWheelReservedByCanvas)
                {
                    e.Handled = true;
                    return;
                }
                if (System.Windows.Forms.SystemInformation.MouseWheelScrollLines == -1)
                    e.Handled = false;
                else
                    try
                    {
                        ScrollViewerEx SenderScrollViewer = (ScrollViewerEx)sender;
                        SenderScrollViewer.ScrollToVerticalOffset(SenderScrollViewer.VerticalOffset - e.Delta * 10 * System.Windows.Forms.SystemInformation.MouseWheelScrollLines / (double)120);
                        e.Handled = true;
                    }
                    catch {  }
            }
            catch {  }
        }
    }
}
