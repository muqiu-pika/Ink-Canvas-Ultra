using Microsoft.Win32;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Ink_Canvas.Helpers
{
    /// <summary>
    /// 「文档转照片」插件的 Windows 打开方式管理（唯一权威）。
    ///
    /// 重要背景（Windows 10/11）：
    ///   文档类型(.doc/.docx/.pdf/.xls/.xlsx)的「默认打开程序」保存在
    ///   HKCU\...\FileExts\&lt;ext&gt;\UserChoice，带系统级 ACL(Deny SetValue) 与 Hash 签名。
    ///   实测确认：写 shell\open\command、SetAppAsDefault(All)、改/删 UserChoice 键
    ///   均被系统忽略或拒绝，程序无法静默把某格式设为默认。这是微软的防劫持设计。
    ///
    /// 因此本类的职责收敛为「把本程序登记为合法候选」：
    ///   - RegisterApplication()：注册 ProgID / Applications&lt;exe&gt; / OpenWithProgids /
    ///     Capabilities + RegisteredApplications（全部 HKCU，无需管理员，幂等）。
    ///     注册后用户在文件上右键「打开方式」即可看到 Ink Canvas Ultra 并设为默认，
    ///     由 Windows 自己写 UserChoice，稳定长期有效。
    ///   - Apply()：开关开启时调用，仅注册候选，不弹任何设置页。
    ///   - Remove()：开关关闭/插件禁用/卸载时撤销上述注册，仅删本程序条目，
    ///     保留 WPS / Word 等其他程序的关联。
    ///   - SyncNow()：按插件存在/启用/兼容状态与设置开关决定注册或撤销。
    /// </summary>
    public static class DocumentFileAssociationHelper
    {
        /// <summary>文档转照片插件的唯一 Id，用于启动时判定插件是否存在/启用。</summary>
        public const string PluginId = "ink-canvas.document-to-image";

        private static readonly string[] Extensions = { ".doc", ".docx", ".pdf", ".xls", ".xlsx" };
        private const string ExeFileName = "Ink Canvas Ultra.exe";
        private const string SettingKey = "autoLaunchOnFileOpen";

        // 注册到「默认应用」候选列表中的应用标识与 Capabilities 路径
        private const string AppRegName = "InkCanvasUltra.Document";
        private const string CapabilitiesKey = @"Software\Classes\InkCanvasUltra.Document.Capabilities";
        private const string ProgIdPrefix = "InkCanvasUltra.Document.";

        // UserChoice 原值备份（用于撤销时引导用户恢复；不尝试直接写受保护键）
        private static string BackupFilePath => Path.Combine(App.UserDataPath, "DocumentFileAssociations.json");

        #region Windows Shell COM 接口

        // IApplicationAssociationRegistration（查询当前默认 / 是否本程序为默认）
        [ComImport, Guid("4e530b0a-e611-4c77-a3ac-9031d022281b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IApplicationAssociationRegistration
        {
            void QueryCurrentDefault([MarshalAs(UnmanagedType.LPWStr)] string query, int atQueryType, int alQueryLevel, out IntPtr association);
            void QueryAppIsDefault([MarshalAs(UnmanagedType.LPWStr)] string query, int atQueryType, int alQueryLevel, [MarshalAs(UnmanagedType.LPWStr)] string appRegistryName, out bool isDefault);
            void QueryAppIsDefaultAll(int alQueryLevel, [MarshalAs(UnmanagedType.LPWStr)] string appRegistryName, out bool isDefault);
            void SetAppAsDefault([MarshalAs(UnmanagedType.LPWStr)] string appRegistryName, [MarshalAs(UnmanagedType.LPWStr)] string set, int atSetType);
            void SetAppAsDefaultAll([MarshalAs(UnmanagedType.LPWStr)] string appRegistryName);
            void ClearUserAssociations();
        }

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int context, ref Guid iid, out IntPtr result);

        private const int AT_FILEEXTENSION = 0;
        private const int AL_EFFECTIVE = 1;      // 用户级生效值（含 UserChoice）
        private const int AL_MACHINE = 0;

        private static IApplicationAssociationRegistration GetAar()
        {
            Guid clsid = new Guid("591209c7-767b-42b2-9fba-44ee4615f2c7");
            Guid iid = new Guid("4e530b0a-e611-4c77-a3ac-9031d022281b");
            IntPtr p;
            int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out p);
            if (hr != 0 || p == IntPtr.Zero) return null;
            return (IApplicationAssociationRegistration)Marshal.GetObjectForIUnknown(p);
        }

        #endregion

        private static string GetExePath()
        {
            try
            {
                string path = Path.Combine(App.RootPath, ExeFileName);
                if (File.Exists(path)) return path;
            }
            catch { }
            try
            {
                string path = Assembly.GetEntryAssembly()?.Location;
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
            }
            catch { }
            return null;
        }

        /// <summary>每个扩展名对应的 ProgID，例如 InkCanvasUltra.Document.pdf。</summary>
        private static string ProgIdFor(string ext) => ProgIdPrefix + ext.TrimStart('.').ToLowerInvariant();

        /// <summary>每种格式在资源管理器里显示的友好类型名。</summary>
        private static string DisplayNameFor(string ext)
        {
            switch (ext.ToLowerInvariant())
            {
                case ".doc":
                case ".docx": return "Word 文档";
                case ".xls":
                case ".xlsx": return "Excel 工作表";
                case ".pdf": return "PDF 文档";
                default: return "Ink Canvas Ultra 文档";
            }
        }

        /// <summary>
        /// 把每种格式的专用图标提取到用户数据目录，返回 扩展名 → ico 路径。
        ///
        /// 图标以 Content 形式随程序复制到 &lt;exe目录&gt;\Resources\Icons\file-*.ico，
        /// 提取到用户目录而非直接引用安装目录，可避免升级或换安装路径后
        /// DefaultIcon 指向失效、图标变白。
        /// </summary>
        /// <param name="baseDir">主程序所在目录（由调用方传入，避免依赖 App.RootPath / EntryAssembly）。</param>
        private static Dictionary<string, string> EnsureFormatIcons(string baseDir)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string targetDir = Path.Combine(App.UserDataPath, "FileIcons");
                if (!Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir);

                foreach (string ext in Extensions)
                {
                    string fileName = "file-" + ext.TrimStart('.').ToLowerInvariant();
                    string target = Path.Combine(targetDir, fileName + ".ico");

                    // 目标已存在且大小合理就复用，避免每次启动都写盘
                    bool needWrite = true;
                    try
                    {
                        var ti = new FileInfo(target);
                        if (ti.Exists && ti.Length > 512) needWrite = false;
                    }
                    catch { }

                    if (needWrite && !string.IsNullOrEmpty(baseDir))
                    {
                        try
                        {
                            string physical = Path.Combine(baseDir, "Resources", "Icons", fileName + ".ico");
                            if (File.Exists(physical)) File.Copy(physical, target, true);
                        }
                        catch { }
                    }

                    if (File.Exists(target)) result[ext] = target;
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"准备文档格式图标失败: {ex.Message}", LogHelper.LogType.Trace);
            }
            return result;
        }

        /// <summary>
        /// 注册标准 ProgID 与 Capabilities，让 Ink Canvas Ultra 出现在 Windows「默认应用」候选列表。
        /// HKCU 用户级写入，无需管理员；幂等。
        /// </summary>
        public static void RegisterApplication(string exePath = null)
        {
            if (string.IsNullOrEmpty(exePath)) exePath = GetExePath();
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                LogHelper.WriteLogToFile("注册文档打开方式失败：未找到主程序路径", LogHelper.LogType.Warning);
                return;
            }

            try
            {
                string exeName = Path.GetFileName(exePath);
                // 显式带 --open-document：软件未运行时也由系统按此命令直接拉起，
                // 并把文件路径作为参数传入（兼容旧版直接传 "%1" 的注册项）。
                string cmdValue = "\"" + exePath + "\" --open-document \"%1\"";

                // 先把每种格式的专用图标落到用户数据目录，供 DefaultIcon 引用。
                // 放在用户目录而不是 exe 同目录，可避免升级/换安装路径后图标路径失效。
                string exeDir = null;
                try { exeDir = Path.GetDirectoryName(exePath); } catch { }
                var iconPaths = EnsureFormatIcons(exeDir);

                // 1) 为每个文档类型注册 ProgID（HKCU\Software\Classes\<ProgID>）
                foreach (string ext in Extensions)
                {
                    string progId = ProgIdFor(ext);
                    string baseKey = @"Software\Classes\" + progId;

                    using (var k = Registry.CurrentUser.CreateSubKey(baseKey))
                    {
                        if (k == null) continue;
                        k.SetValue(null, DisplayNameFor(ext), RegistryValueKind.String);
                        k.SetValue("ApplicationName", "Ink Canvas Ultra", RegistryValueKind.String);
                        k.SetValue("ApplicationDescription", "用 Ink Canvas Ultra 打开并自动转换为图片", RegistryValueKind.String);
                    }
                    using (var k = Registry.CurrentUser.CreateSubKey(baseKey + @"\shell\open\command"))
                    {
                        k?.SetValue(null, cmdValue, RegistryValueKind.String);
                    }
                    using (var k = Registry.CurrentUser.CreateSubKey(baseKey + @"\DefaultIcon"))
                    {
                        // 优先用该格式专属图标；图标缺失时退回主程序图标
                        string icon = iconPaths.TryGetValue(ext, out string p) && !string.IsNullOrEmpty(p)
                            ? "\"" + p + "\",0"
                            : "\"" + exePath + "\",0";
                        k?.SetValue(null, icon, RegistryValueKind.String);
                    }

                    // 关键：把 ProgID 加入该扩展名的「打开方式」候选列表（只增不删，保留其他程序的条目）
                    using (var owp = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ext + @"\OpenWithProgids"))
                    {
                        owp?.SetValue(progId, string.Empty, RegistryValueKind.String);
                    }
                }

                // 2) 注册 Applications\<exe>：这是「打开方式」列表按可执行文件识别程序的必要条件
                string appKey = @"Software\Classes\Applications\" + exeName;
                using (var k = Registry.CurrentUser.CreateSubKey(appKey + @"\shell\open\command"))
                {
                    k?.SetValue(null, cmdValue, RegistryValueKind.String);
                }
                using (var k = Registry.CurrentUser.CreateSubKey(appKey + @"\SupportedTypes"))
                {
                    if (k != null)
                        foreach (string ext in Extensions)
                            k.SetValue(ext, string.Empty, RegistryValueKind.String);
                }
                using (var k = Registry.CurrentUser.CreateSubKey(appKey))
                {
                    k?.SetValue("FriendlyAppName", "Ink Canvas Ultra", RegistryValueKind.String);
                }

                // 3) 注册 Capabilities（键名必须是 FileAssociations，值必须是 ProgID）
                using (var caps = Registry.CurrentUser.CreateSubKey(CapabilitiesKey))
                {
                    if (caps != null)
                    {
                        caps.SetValue("ApplicationName", "Ink Canvas Ultra", RegistryValueKind.String);
                        caps.SetValue("ApplicationDescription", "打开 Word / Excel / PDF 文档并自动转换为图片", RegistryValueKind.String);
                        foreach (string ext in Extensions)
                        {
                            using (var fa = caps.CreateSubKey(@"FileAssociations"))
                                fa?.SetValue(ext, ProgIdFor(ext), RegistryValueKind.String);
                        }
                    }
                }
                using (var regApps = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications", true)
                                    ?? Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
                {
                    regApps?.SetValue(AppRegName, CapabilitiesKey, RegistryValueKind.String);
                }

                NotifyShell();
                LogHelper.WriteLogToFile("已注册文档打开方式候选应用（Ink Canvas Ultra）", LogHelper.LogType.Event);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"注册文档打开方式候选应用失败: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        /// <summary>
        /// 查询某扩展名的当前默认程序是否已经是本程序的 ProgID。
        /// </summary>
        private static bool IsDefaultFor(string ext)
        {
            try
            {
                var aar = GetAar();
                if (aar == null) return false;
                IntPtr ptr;
                aar.QueryCurrentDefault(ext, AT_FILEEXTENSION, AL_EFFECTIVE, out ptr);
                if (ptr == IntPtr.Zero) return false;
                string current = Marshal.PtrToStringUni(ptr);
                Marshal.FreeCoTaskMem(ptr);
                if (string.IsNullOrEmpty(current)) return false;
                return current.StartsWith(ProgIdPrefix, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>5 种文档类型是否都已设为本程序为默认（全部为 true 才不再引导）。</summary>
        private static bool IsDefaultForAll()
        {
            return Extensions.All(IsDefaultFor);
        }


        /// <summary>
        /// 开关开启：注册「打开方式」候选（ProgID / Applications / OpenWithProgids / Capabilities）。
        ///
        /// 不再自动打开 Windows 设置页。原因是 Win10/11 的默认关联（UserChoice）带 ACL 与 Hash
        /// 保护，程序无法静默设为默认，而弹设置页需要用户在一堆列表里自己找，体验差。
        /// 现在只负责把本程序登记为候选，由用户自行「右键文件 → 打开方式 → 选择默认打开方式」
        /// 完成一次授权（Windows 自己写 UserChoice，稳定且长期有效）。
        /// </summary>
        public static void Apply(string exePath = null)
        {
            RegisterApplication(exePath);

            LogHelper.WriteLogToFile(
                IsDefaultForAll()
                    ? "文档打开方式已是 Ink Canvas Ultra"
                    : "已注册文档打开方式候选；用户可通过右键「打开方式」设为默认",
                LogHelper.LogType.Trace);
        }

        /// <summary>
        /// 软件正在退出：此时插件 Shutdown 里触发的 Remove() 不应撤销注册。
        /// 否则正常关闭后 ProgID 被删，而 UserChoice 仍指向它（悬空），
        /// 软件未运行时双击文档无法拉起本程序——与「关闭状态下打开文档自动启动」相悖。
        /// 注册只在插件被禁用/卸载/开关关闭时撤销（这些路径不经过 PluginHost.ShutdownAll）。
        /// </summary>
        public static bool IsApplicationExiting { get; private set; }

        /// <summary>由 PluginHost.ShutdownAll 在卸载插件前调用。</summary>
        public static void NotifyApplicationExiting()
        {
            IsApplicationExiting = true;
        }

        /// <summary>
        /// 开关关闭 / 插件禁用 / 卸载：撤销我们注册的 ProgID 与 Capabilities。
        /// Windows 的 UserChoice 无法被程序静默改回，这里不强行写受保护键；
        /// 撤销候选注册后，系统在用户下次「打开方式」时不再显示本程序入口，
        /// 若当前默认仍指向本程序，则打开设置页引导用户改回原程序。
        /// </summary>
        public static void Remove()
        {
            // 软件退出：保留注册，保证下次关闭状态下双击文档仍能拉起本程序
            if (IsApplicationExiting) return;

            try
            {
                // 记录关闭前是否仍以我们为默认（用于决定是否引导恢复）
                bool wasDefault = Extensions.Any(IsDefaultFor);

                // 删除我们注册的 ProgID 与 Capabilities（不动 UserChoice 与其他程序的关联）
                foreach (string ext in Extensions)
                {
                    try
                    {
                        // 仅移除自己在 OpenWithProgids 中的条目，保留 WPS/Word 等其他程序
                        using (var owp = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + ext + @"\OpenWithProgids", true))
                            owp?.DeleteValue(ProgIdFor(ext), false);
                    }
                    catch { }
                    try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\" + ProgIdFor(ext), false); }
                    catch { }
                }

                // 删除 Applications\<exe> 注册（仅本程序的键，不影响其他程序）
                try
                {
                    string exePath = GetExePath();
                    if (!string.IsNullOrEmpty(exePath))
                        Registry.CurrentUser.DeleteSubKeyTree(
                            @"Software\Classes\Applications\" + Path.GetFileName(exePath), false);
                }
                catch { }

                try { Registry.CurrentUser.DeleteSubKeyTree(CapabilitiesKey, false); } catch { }
                try
                {
                    using (var regApps = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications", true))
                        regApps?.DeleteValue(AppRegName, false);
                }
                catch { }

                // 清理旧的兼容键（早期版本写过 shell\open\command，现已被系统忽略，但保留清理避免残留）
                foreach (string ext in Extensions)
                {
                    try
                    {
                        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + ext + @"\shell\open\command", true))
                        {
                            string current = key?.GetValue(null) as string;
                            if (!string.IsNullOrEmpty(current) &&
                                current.IndexOf(ExeFileName, StringComparison.OrdinalIgnoreCase) >= 0)
                                key.DeleteValue(null, false);
                        }
                    }
                    catch { }
                }

                NotifyShell();
                LogHelper.WriteLogToFile("已撤销文档打开方式候选注册", LogHelper.LogType.Event);

                // 权限只做撤销：不打开设置页打扰用户。
                // 注意：撤销后 ProgID 已不存在，若 UserChoice 仍指向本程序则成为悬空关联，
                // 双击文档无法启动本程序——因此软件退出时不走这里（见 IsApplicationExiting）。
                if (wasDefault)
                {
                    LogHelper.WriteLogToFile(
                        "撤销后当前默认仍指向 Ink Canvas Ultra（关联已悬空），请在文件右键菜单重新选择打开方式",
                        LogHelper.LogType.Trace);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"撤销文档打开方式失败: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        /// <summary>读取插件设置中的开关；设置文件不存在（全新安装）时视为默认开启。</summary>
        private static bool IsEnabledInSettings(string pluginDir)
        {
            try
            {
                if (string.IsNullOrEmpty(pluginDir)) return true;
                string settingsFile = Path.Combine(pluginDir, "settings.ini");
                if (!File.Exists(settingsFile)) return true;

                foreach (string raw in File.ReadAllLines(settingsFile))
                {
                    string line = raw == null ? string.Empty : raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    if (string.Equals(line.Substring(0, eq).Trim(), SettingKey, StringComparison.OrdinalIgnoreCase))
                        return line.Substring(eq + 1).Trim() != "0";
                }
                return true;
            }
            catch { return true; }
        }

        /// <summary>
        /// 按当前插件状态同步：已安装+启用+兼容+开关开启 → 注册候选并按需引导；
        /// 其余情况 → 撤销候选注册。
        /// </summary>
        public static void SyncNow()
        {
            try
            {
                var host = Plugins.PluginHost.Instance;
                if (host == null) return;

                var plugin = host.GetAllInstalledPlugins()
                    .FirstOrDefault(p => string.Equals(p.Manifest?.Id, PluginId, StringComparison.OrdinalIgnoreCase));

                bool active = plugin != null && plugin.IsEnabled && plugin.IsCompatible;
                if (active && IsEnabledInSettings(plugin.Directory))
                    Apply(GetExePath());
                else
                    Remove();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"同步文档打开方式失败: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        /// <summary>启动时自检入口。</summary>
        public static void SyncOnStartup() => SyncNow();

        private static void NotifyShell()
        {
            try
            {
                SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
        }

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
        private const int SHCNE_ASSOCCHANGED = 0x08000000;
        private const uint SHCNF_IDLIST = 0x0000;

        // 保留：备份文件读取兼容早期版本（现仅用于诊断，不再作为恢复依据）
        private static Dictionary<string, string> LoadBackup()
        {
            try
            {
                if (!File.Exists(BackupFilePath)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                return JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(BackupFilePath))
                       ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            catch { return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); }
        }
    }
}
