using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ink_Canvas.Helpers
{
    /// <summary>
    ///     崩溃现场保留：在未处理异常路径写本地 MiniDump（不联网、不上传）。
    ///     通过 dbghelp!MiniDumpWriteDump 落一个小体积 dump（全部线程栈 + 句柄表 + 已卸载模块），
    ///     可用 WinDbg / Visual Studio 打开分析崩溃原因；连同 _info.txt（异常、版本、系统信息）
    ///     一起保留最近若干份，便于"崩溃后下次启动提供反馈"。
    /// </summary>
    internal static class CrashDumpHelper
    {
        // MINIDUMP_TYPE 标志：Normal=所有线程的调用栈；HandleData=句柄表；UnloadedModules=已卸载模块记录。
        // 刻意不用 WithFullMemory（进程内大量位图会产出数百 MB 的 dump），保持小体积、秒级完成。
        private const uint MiniDumpNormal = 0x00000000;
        private const uint MiniDumpWithHandleData = 0x00000004;
        private const uint MiniDumpWithUnloadedModules = 0x00000020;
        private const uint DumpFlags = MiniDumpNormal | MiniDumpWithHandleData | MiniDumpWithUnloadedModules;

        private const int MaxDumpFiles = 5;

        [DllImport("dbghelp.dll", SetLastError = true)]
        private static extern bool MiniDumpWriteDump(
            IntPtr hProcess,
            uint processId,
            IntPtr hFile,
            uint dumpType,
            IntPtr exceptionParam,
            IntPtr userStreamParam,
            IntPtr commentParam);

        /// <summary>一次性守卫：同一次运行最多写一份 dump，避免异常处理器被反复触发时重复落盘。</summary>
        private static int _dumpWritten;

        /// <summary>后台写 dump 的在途任务：重启/退出前用 WaitForPendingDump 有限等待，避免写一半被进程终止。</summary>
        private static Task _pendingDumpTask;

        /// <summary>
        ///     同步写崩溃 dump + 信息快照；供进程即将终止的致命路径使用
        ///     （后台任务可能随进程终止被杀，致命路径必须同步保证 dump 完整）。
        ///     全程静默，绝不影响后续的重启/提示流程。
        /// </summary>
        public static void TryWriteDump(string tag, Exception ex)
        {
            if (Interlocked.Exchange(ref _dumpWritten, 1) == 1) return;
            WriteDumpCore(tag, ex);
        }

        /// <summary>
        ///     后台写崩溃 dump：UI 线程继续运行时不阻塞（弹提示框/保存现场期间编码与写盘并行）。
        ///     重启前用 WaitForPendingDump 有限等待即可保证 dump 完整落盘。
        ///     一次性守卫在调用线程同步扣减，防止并发异常处理器重复调度。
        /// </summary>
        public static Task TryWriteDumpAsync(string tag, Exception ex)
        {
            if (Interlocked.Exchange(ref _dumpWritten, 1) == 1) return Task.CompletedTask;
            var task = Task.Run(() => WriteDumpCore(tag, ex));
            _pendingDumpTask = task;
            return task;
        }

        /// <summary>有限等待在途的后台 dump 写完（重启/退出前调用）；超时放弃，不影响重启。</summary>
        public static void WaitForPendingDump(int timeoutMs)
        {
            try { _pendingDumpTask?.Wait(timeoutMs); } catch { }
        }

        private static void WriteDumpCore(string tag, Exception ex)
        {
            try
            {
                string dir = Path.Combine(App.UserDataPath, "CrashDumps");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                string dumpPath = Path.Combine(dir, $"crash-{stamp}-{tag}.dmp");

                using (var fs = new FileStream(dumpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    bool ok;
                    try
                    {
                        using (var proc = Process.GetCurrentProcess())
                        {
                            ok = MiniDumpWriteDump(
                                proc.Handle,
                                (uint)proc.Id,
                                fs.SafeFileHandle.DangerousGetHandle(),
                                DumpFlags,
                                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                        }
                    }
                    finally
                    {
                        fs.Flush(true);
                    }

                    if (!ok)
                    {
                        // 写 dump 失败（如 dbghelp 缺失/权限）：清理半成品文件
                        Debug.WriteLine($"CrashDumpHelper | MiniDumpWriteDump failed, lasterror={Marshal.GetLastWin32Error()}");
                        try { fs.Dispose(); } catch { }
                        try { File.Delete(dumpPath); } catch { }
                        return;
                    }
                }

                try
                {
                    File.WriteAllText(dumpPath + "_info.txt", BuildInfoText(tag, ex), new UTF8Encoding(false));
                }
                catch { }

                PruneOldDumps(dir);
            }
            catch
            {
                // 崩溃路径上的兜底：写 dump 失败不影响后续重启/提示流程
            }
        }

        private static string BuildInfoText(string tag, Exception ex)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Ink Canvas Ultra 崩溃信息快照");
            sb.AppendLine("Time: " + DateTime.Now.ToString("O"));
            sb.AppendLine("Tag: " + tag);
            try
            {
                var ver = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version;
                sb.AppendLine("AppVersion: " + (ver != null ? ver.ToString() : "(unknown)"));
            }
            catch { }
            try { sb.AppendLine("Process: " + (Environment.Is64BitProcess ? "x64" : "x86")); } catch { }
            try { sb.AppendLine("CLR: " + Environment.Version); } catch { }
            try { sb.AppendLine("OS: " + Environment.OSVersion.VersionString); } catch { }
            if (ex != null)
            {
                sb.AppendLine();
                sb.AppendLine(ex.ToString());
            }
            return sb.ToString();
        }

        /// <summary>只保留最近 MaxDumpFiles 份 dump（连同各自的 _info.txt），防止磁盘被挤爆。</summary>
        private static void PruneOldDumps(string dir)
        {
            try
            {
                var files = Directory.GetFiles(dir, "crash-*.dmp");
                if (files.Length <= MaxDumpFiles) return;

                Array.Sort(files, StringComparer.OrdinalIgnoreCase); // 文件名含时间戳，字典序=时间序
                for (int i = 0; i < files.Length - MaxDumpFiles; i++)
                {
                    try { File.Delete(files[i]); } catch { }
                    try { File.Delete(files[i] + "_info.txt"); } catch { }
                }
            }
            catch { }
        }
    }
}
