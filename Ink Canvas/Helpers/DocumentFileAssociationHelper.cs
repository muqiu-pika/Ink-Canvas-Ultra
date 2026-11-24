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
    /// 「文档转照片」插件的 Windows 打开方式统一管理（唯一权威）。
    ///
    /// 打开插件设置中的「在 Windows 中添加打开方式（用 Ink Canvas Ultra 自动转换并打开）」时，
    /// 把 .doc/.docx/.pdf/.xls/.xlsx 的 HKCU「open\command」临时指向本程序；
    /// 关闭开关、插件被禁用/卸载、主程序启动时检测到插件缺失/禁用/不兼容时，
    /// 恢复安装前的原值（无原值则删除覆盖项，回到系统默认打开方式）。
    ///
    /// 覆盖前的原值持久化在用户数据目录（App.UserDataPath），
    /// 因此即使插件被卸载、其目录连同 settings.ini 一起被删除，仍能恢复用户的原始关联。
    /// HKCU 写入无需管理员权限。
    /// </summary>
    public static class DocumentFileAssociationHelper
    {
        /// <summary>文档转照片插件的唯一 Id，用于启动时判定插件是否存在/启用。</summary>
        public const string PluginId = "ink-canvas.document-to-image";

        private static readonly string[] Extensions = { ".doc", ".docx", ".pdf", ".xls", ".xlsx" };
        private const string ExeFileName = "Ink Canvas Ultra.exe";
        private const string SettingKey = "autoLaunchOnFileOpen";

        /// <summary>原打开方式备份文件（用户数据目录，不随插件卸载删除）。</summary>
        private static string BackupFilePath => Path.Combine(App.UserDataPath, "DocumentFileAssociations.json");

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        private const int SHCNE_ASSOCCHANGED = 0x08000000;
        private const uint SHCNF_IDLIST = 0x0000;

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

        /// <summary>命令是否指向本程序（用于幂等判定与"只删自己的关联"）。</summary>
        private static bool IsOurCommand(string command)
        {
            if (string.IsNullOrEmpty(command)) return false;
            return command.IndexOf(ExeFileName, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static Dictionary<string, string> LoadBackup()
        {
            try
            {
                if (!File.Exists(BackupFilePath))
                    return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var dict = JsonConvert.DeserializeObject<Dictionary<string, string>>(
                    File.ReadAllText(BackupFilePath));
                return dict ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private static void SaveBackup(Dictionary<string, string> backup)
        {
            try
            {
                string dir = Path.GetDirectoryName(BackupFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(BackupFilePath, JsonConvert.SerializeObject(backup, Formatting.Indented));
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"保存文档打开方式备份失败: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        /// <summary>把对应扩展名的「打开」动作指向 Ink Canvas Ultra（已是本程序则跳过，不覆盖备份）。</summary>
        public static void Apply(string exePath = null)
        {
            if (string.IsNullOrEmpty(exePath)) exePath = GetExePath();
            if (string.IsNullOrEmpty(exePath))
            {
                LogHelper.WriteLogToFile("添加文档打开方式失败：未找到主程序路径", LogHelper.LogType.Warning);
                return;
            }

            string commandValue = "\"" + exePath + "\" \"%1\"";
            var backup = LoadBackup();
            bool changed = false;

            foreach (string ext in Extensions)
            {
                try
                {
                    using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ext + @"\shell\open\command"))
                    {
                        if (key == null) continue;
                        string current = key.GetValue(null) as string;
                        if (IsOurCommand(current)) continue; // 幂等：已是本程序，不重复覆盖原值备份

                        if (!string.IsNullOrEmpty(current) && !backup.ContainsKey(ext))
                            backup[ext] = current;           // 首次覆盖前保存用户原打开方式

                        key.SetValue(null, commandValue);
                        changed = true;
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"添加文档打开方式失败 [{ext}]: {ex.Message}", LogHelper.LogType.Warning);
                }
            }

            if (changed)
            {
                SaveBackup(backup);
                NotifyShell();
                LogHelper.WriteLogToFile("已添加文档打开方式（用 Ink Canvas Ultra 打开）", LogHelper.LogType.Event);
            }
        }

        /// <summary>恢复安装前的打开方式（仅处理指向本程序的关联；无备份则删除覆盖项）。</summary>
        public static void Remove()
        {
            var backup = LoadBackup();
            bool changed = false;

            foreach (string ext in Extensions)
            {
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + ext + @"\shell\open\command", writable: true))
                    {
                        if (key == null) continue;
                        string current = key.GetValue(null) as string;
                        if (!IsOurCommand(current)) continue; // 不是我们的关联，绝不动用户/其他程序的值

                        string previous;
                        if (backup.TryGetValue(ext, out previous) && LooksLikeSafeCommand(previous))
                            key.SetValue(null, previous);
                        else
                            key.DeleteValue(null, false);      // 无备份：删除覆盖项，回落系统默认

                        changed = true;
                    }
                    backup.Remove(ext);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"恢复文档打开方式失败 [{ext}]: {ex.Message}", LogHelper.LogType.Warning);
                }
            }

            if (changed)
            {
                SaveBackup(backup);
                NotifyShell();
                LogHelper.WriteLogToFile("已移除文档打开方式（恢复系统默认）", LogHelper.LogType.Event);
            }
        }

        /// <summary>读取插件设置中的开关；设置文件不存在（全新安装）时视为默认开启。</summary>
        private static bool IsEnabledInSettings(string pluginDir)
        {
            try
            {
                if (string.IsNullOrEmpty(pluginDir)) return true;
                string settingsFile = Path.Combine(pluginDir, "settings.ini");
                if (!File.Exists(settingsFile)) return true; // 默认安装即开启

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
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// 按当前插件状态同步打开方式：
        /// 插件已安装 + 启用 + 兼容 + 设置开关开启 → 添加；其余情况（缺失/禁用/不兼容/开关关闭）→ 删除。
        /// 用于主程序启动自检，以及插件工坊安装/启用/禁用/卸载后的即时同步。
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

        /// <summary>启动时自检入口（语义别名）。</summary>
        public static void SyncOnStartup() => SyncNow();

        /// <summary>恢复值形态校验：无控制字符、长度合理。</summary>
        private static bool LooksLikeSafeCommand(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 2048) return false;
            foreach (char ch in value)
            {
                if (char.IsControl(ch)) return false;
            }
            return true;
        }

        private static void NotifyShell()
        {
            try
            {
                SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
        }
    }
}
