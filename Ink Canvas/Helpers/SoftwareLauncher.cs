using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;

namespace Ink_Canvas.Helpers
{
    internal class SoftwareLauncher
    {
        /// <summary>
        /// 尝试启动希沃视频展台；返回是否成功唤起。
        /// 调用方可据此在软件不存在时给出「安装视频展台插件」的提示。
        /// </summary>
        public static bool LaunchEasiCamera(string softwareName)
        {
            string executablePath = FindEasiCameraExecutablePath(softwareName);
            if (string.IsNullOrEmpty(executablePath)) return false;

            try
            {
                Process.Start(executablePath);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine("启动失败: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 查找希沃视频展台（EasiCamera）的启动程序。
        /// 依次尝试：希沃产品注册表 ActualExePath → 卸载信息（64 位/32 位视图、HKLM/HKCU）→ 常见安装目录。
        /// </summary>
        private static string FindEasiCameraExecutablePath(string softwareName)
        {
            string path = FindFromSeewoRegistry();
            if (path != null) return path;

            foreach (RegistryHive hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            {
                foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    path = FindFromUninstall(hive, view, softwareName);
                    if (path != null) return path;
                }
            }

            foreach (string root in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
            })
            {
                if (string.IsNullOrEmpty(root)) continue;
                path = FindInInstallDirectory(Path.Combine(root, "Seewo", "EasiCamera"));
                if (path != null) return path;
            }

            return null;
        }

        /// <summary>
        /// 希沃产品注册表：ActualExePath 指向真实可执行文件。
        /// 希沃软件在 64 位系统下注册在 WOW6432Node，因此两个注册表视图都要查。
        /// </summary>
        private static string FindFromSeewoRegistry()
        {
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    using (RegistryKey key = hklm.OpenSubKey(@"Software\Seewo\EasiCamera"))
                    {
                        string actualExe = key?.GetValue("ActualExePath") as string;
                        if (!string.IsNullOrEmpty(actualExe) && File.Exists(actualExe)) return actualExe;
                    }
                }
                catch { }
            }
            return null;
        }

        private static string FindFromUninstall(RegistryHive hive, RegistryView view, string softwareName)
        {
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view))
                using (RegistryKey uninstall = baseKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall"))
                {
                    if (uninstall == null) return null;

                    foreach (string subkeyName in uninstall.GetSubKeyNames())
                    {
                        using (RegistryKey subkey = uninstall.OpenSubKey(subkeyName))
                        {
                            if (subkey == null) continue;

                            string displayName = subkey.GetValue("DisplayName") as string;
                            if (string.IsNullOrEmpty(displayName)) continue;

                            bool isEasiCamera = displayName.Contains(softwareName)
                                || displayName.IndexOf("EasiCamera", StringComparison.OrdinalIgnoreCase) >= 0;
                            if (!isEasiCamera) continue;

                            string path = FindInInstallDirectory(subkey.GetValue("InstallLocation") as string);
                            if (path != null) return path;

                            path = FindInInstallDirectory(GetDirectoryFromCommand(subkey.GetValue("UninstallString") as string));
                            if (path != null) return path;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>从卸载命令中取出所在目录（兼容带引号与带参数两种写法）</summary>
        private static string GetDirectoryFromCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;

            command = command.Trim();
            if (command.StartsWith("\""))
            {
                int end = command.IndexOf('"', 1);
                if (end > 1) command = command.Substring(1, end - 1);
            }
            else
            {
                int space = command.IndexOf(' ');
                if (space > 0) command = command.Substring(0, space);
            }

            try { return Path.GetDirectoryName(command); } catch { return null; }
        }

        /// <summary>在安装目录中按希沃常见布局寻找可执行文件</summary>
        private static string FindInInstallDirectory(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return null;

            string[] candidates =
            {
                Path.Combine(directory, "EasiCamera.exe"),
                Path.Combine(directory, "swenlauncher", "swenlauncher.exe"),
                Path.Combine(directory, "sweclauncher", "sweclauncher.exe"),
                Path.Combine(directory, "sweclauncher.exe")
            };

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }
    }
}
