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
    ///   任何程序试图静默改写 UserChoice 或旧式 shell\open\command 都会被 Windows 忽略/重置。
    ///   唯一稳定、受系统支持的做法是：
    ///     1) 为本程序注册标准 ProgID 与 Capabilities，使其出现在「默认应用」候选列表；
    ///     2) 打开 Windows 官方「设置默认应用」页面，由用户点一次完成授权（系统写入 UserChoice）。
    ///
    /// 本类职责：
    ///   - RegisterApplication()：注册 ProgID + Capabilities（幂等，HKCU 用户级，无需管理员）。
    ///   - EnsureDefaultAssociation()：开关开启时调用；若尚未设为默认，打开设置页引导用户确认。
    ///   - IsDefaultForAll()：查询是否已经把 5 种文档都设为本程序（避免重复弹窗）。
    ///   - SyncNow()：按插件存在/启用/兼容状态与设置开关决定是否引导设置；
    ///     开关关闭/插件禁用/卸载时，撤销我们注册的 ProgID 覆盖，让系统回到原状。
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

        // IApplicationAssociationRegistrationUI（打开官方默认应用设置页）
        [ComImport, Guid("1f76a169-f994-40ac-8fc8-0959e8874710"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IApplicationAssociationRegistrationUI
        {
            [PreserveSig]
            int LaunchAdvancedAssociationUI([MarshalAs(UnmanagedType.LPWStr)] string appRegistryName);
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
                string cmdValue = "\"" + exePath + "\" \"%1\"";

                // 1) 为每个文档类型注册 ProgID（HKCU\Software\Classes\<ProgID>）
                foreach (string ext in Extensions)
                {
                    string progId = ProgIdFor(ext);
                    string baseKey = @"Software\Classes\" + progId;

                    using (var k = Registry.CurrentUser.CreateSubKey(baseKey))
                    {
                        if (k == null) continue;
                        k.SetValue(null, "Ink Canvas Ultra 文档", RegistryValueKind.String);  // 展示名
                        k.SetValue("ApplicationName", "Ink Canvas Ultra", RegistryValueKind.String);
                        k.SetValue("ApplicationDescription", "用 Ink Canvas Ultra 打开并自动转换为图片", RegistryValueKind.String);
                    }
                    using (var k = Registry.CurrentUser.CreateSubKey(baseKey + @"\shell\open\command"))
                    {
                        k?.SetValue(null, cmdValue, RegistryValueKind.String);
                    }
                    using (var k = Registry.CurrentUser.CreateSubKey(baseKey + @"\DefaultIcon"))
                    {
                        k?.SetValue(null, "\"" + exePath + "\",0", RegistryValueKind.String);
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
        /// 打开 Windows 官方「设置默认应用」页面，定位到 Ink Canvas Ultra，由用户点一次完成授权。
        /// 这是 Windows 10/11 上唯一受支持、可持久生效的方式。
        /// </summary>
        private static void OpenDefaultAppsSettings()
        {
            try
            {
                Guid clsid = new Guid("b33a3dc0-0676-11e9-bc42-526af7764f64"); // ApplicationAssociationRegistrationUI
                Guid iid = new Guid("1f76a169-f994-40ac-8fc8-0959e8874710");
                IntPtr p;
                int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out p);
                if (hr != 0 || p == IntPtr.Zero)
                {
                    // 回退：直接打开「默认应用」设置页
                    System.Diagnostics.Process.Start("ms-settings:defaultapps");
                    return;
                }
                var ui = (IApplicationAssociationRegistrationUI)Marshal.GetObjectForIUnknown(p);
                try
                {
                    int r = ui.LaunchAdvancedAssociationUI(AppRegName);
                    if (r != 0)
                        System.Diagnostics.Process.Start("ms-settings:defaultapps"); // 非 S_OK 时回退
                }
                finally
                {
                    Marshal.ReleaseComObject(ui);
                }
            }
            catch
            {
                try { System.Diagnostics.Process.Start("ms-settings:defaultapps"); } catch { }
            }
        }

        /// <summary>
        /// 开关开启：注册候选应用；若当前不是默认，则打开设置页引导用户确认。
        /// 节流：每个会话最多引导一次，且 24 小时内最多引导一次（避免反复弹窗打扰；
        /// 用户若已完成设置，IsDefaultForAll() 为真则永久不再引导）。
        /// </summary>
        private static bool _guidedThisSession = false;
        private const int GuideCooldownHours = 24;
        private static string LastGuideFile => Path.Combine(App.UserDataPath, "DocumentAssociationLastGuide.txt");

        private static bool ShouldGuide()
        {
            if (_guidedThisSession) return false;
            try
            {
                if (File.Exists(LastGuideFile))
                {
                    DateTime last;
                    if (DateTime.TryParse(File.ReadAllText(LastGuideFile), out last) &&
                        DateTime.Now - last < TimeSpan.FromHours(GuideCooldownHours))
                        return false;
                }
            }
            catch { }
            return true;
        }

        private static void MarkGuided()
        {
            _guidedThisSession = true;
            try
            {
                string dir = Path.GetDirectoryName(LastGuideFile);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(LastGuideFile, DateTime.Now.ToString("O"));
            }
            catch { }
        }

        public static void Apply(string exePath = null)
        {
            RegisterApplication(exePath);

            if (IsDefaultForAll())
            {
                LogHelper.WriteLogToFile("文档打开方式已是 Ink Canvas Ultra，无需引导", LogHelper.LogType.Trace);
                return;
            }

            if (!ShouldGuide()) return;

            LogHelper.WriteLogToFile("文档打开方式尚未设为默认，打开 Windows 设置页引导用户确认", LogHelper.LogType.Event);
            MarkGuided();
            OpenDefaultAppsSettings();
        }

        /// <summary>
        /// 开关关闭 / 插件禁用 / 卸载：撤销我们注册的 ProgID 与 Capabilities。
        /// Windows 的 UserChoice 无法被程序静默改回，这里不强行写受保护键；
        /// 撤销候选注册后，系统在用户下次「打开方式」时不再显示本程序入口，
        /// 若当前默认仍指向本程序，则打开设置页引导用户改回原程序。
        /// </summary>
        public static void Remove()
        {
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

                // 若当前默认仍是我们，引导用户到设置页改回（每个会话最多一次）
                if (wasDefault && !_guidedThisSession)
                {
                    _guidedThisSession = true;
                    System.Diagnostics.Process.Start("ms-settings:defaultapps");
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
