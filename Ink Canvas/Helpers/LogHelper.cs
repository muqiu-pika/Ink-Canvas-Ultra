using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;

namespace Ink_Canvas.Helpers
{
    class LogHelper
    {
        public static string LogFile = "Log.txt";

        // 日志文件大小封顶：超过该值时截断，只保留尾部若干字节，避免长期运行日志无限增长占用磁盘。
        // 与 MainWindow 启动期“超过 512KB 整删”的清理互补：运行中长会话期间日志也能被压住。
        private const long LogFileTrimThresholdBytes = 1024 * 1024;   // 1MB 触发截断
        private const int LogFileTrimTailBytes = 512 * 1024;          // 保留最后 512KB

        // ==== 异步写日志 ====
        // 全仓 400+ 个调用点（含 StylusMove 等热路径的异常分支）原先每条日志都在调用线程
        // （多为 UI 线程）同步“开文件→写→关文件”，书写高峰期会引入毫秒级卡顿。
        // 现改为：调用线程只做格式化与入队（ConcurrentQueue，时间戳在调用线程生成，
        // 日志时间=事件时间），由常驻后台写线程批量落盘（每批只开一次文件），
        // 即常见的"入队 + 后台批量刷写"异步日志模式。
        private static readonly ConcurrentQueue<string> _pendingLines = new ConcurrentQueue<string>();
        private static readonly AutoResetEvent _enqueueSignal = new AutoResetEvent(false);
        private static readonly Thread _writerThread;

        // 写线程空闲信号：初始为空闲。写线程每批处理前 Reset、处理完（含 sw.Flush）后 Set。
        // Flush() 同时等待"队列空"与"写线程空闲"，确保退出/崩溃前所有已入队日志真正落盘，
        // 消除原先"队列空 ≠ 已刷盘"的尾部丢失窗口。
        private static readonly ManualResetEventSlim _writeIdle = new ManualResetEventSlim(true);

        // 入队上限保护：防止异常失控的日志循环把队列无限撑大（超出后丢弃新日志）
        private const int MaxPendingLines = 20000;
        private static int _pendingCount;
        // 连续失败批次计数（仅写线程访问）：持久 IO 失败时据此追加退避，避免全速热循环
        private static int _consecutiveFailures;

        static LogHelper()
        {
            _writerThread = new Thread(WriterLoop)
            {
                Name = "LogHelper.Writer",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal
            };
            _writerThread.Start();

            // 退出兜底：正常关闭、Environment.Exit、崩溃静默重启等所有退出路径都会触发
            // ProcessExit，在这里等待后台写线程排空队列，避免进程退出时丢失尾部日志。
            AppDomain.CurrentDomain.ProcessExit += (s, e) => Flush();
        }

        public static void NewLog(string str)
        {
            WriteLogToFile(str, LogType.Info);
        }

        public static void NewLog(Exception ex)
        {
            WriteLogToFile(ex.ToString(), LogType.Error);
        }

        public static void WriteLogToFile(string str, LogType logType = LogType.Info)
        {
            string strLogType = GetLogTypeLabel(logType);
            try
            {
                EnqueueLine(string.Format("{0} [{1}] {2}", DateTime.Now.ToString("O"), strLogType, str));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"LogHelper | WriteLogToFile failed: {ex}");
            }
        }

        /// <summary>
        ///     等待后台写线程把队列写尽并完成刷盘（最多 2 秒），用于退出/崩溃前确保持久化。
        ///     同时等待"队列空"与"写线程空闲"：仅队列空并不足以保证数据已落到磁盘，
        ///     因为写线程是先出队再 sw.Flush，中间存在窗口；_writeIdle 在整批处理结束后才置位。
        /// </summary>
        public static void Flush()
        {
            try
            {
                // 唤醒写线程，避免它正在 300ms 兜底等待中而 Flush 白白空等
                _enqueueSignal.Set();
                var sw = Stopwatch.StartNew();
                while ((!_pendingLines.IsEmpty || !_writeIdle.IsSet) && sw.ElapsedMilliseconds < 2000)
                {
                    Thread.Sleep(20);
                }
            }
            catch
            {
                // Flush 兜底失败不抛出：调用点多在退出/崩溃路径
            }
        }

        /// <summary>入队一行日志；队列超限时丢弃（防失控刷屏撑爆内存）。</summary>
        private static void EnqueueLine(string line)
        {
            if (Interlocked.Increment(ref _pendingCount) > MaxPendingLines)
            {
                Interlocked.Decrement(ref _pendingCount);
                return;
            }
            _pendingLines.Enqueue(line);
            _enqueueSignal.Set();
        }

        private static void WriterLoop()
        {
            while (true)
            {
                // 有新日志立即被信号唤醒；无日志时 300ms 醒来一次兜底（防止丢信号场景）
                _enqueueSignal.WaitOne(300);
                _writeIdle.Reset();
                try
                {
                    FlushBatch();
                }
                finally
                {
                    // 整批处理（含 sw.Flush）结束后才置空闲：Flush() 据此确认已落盘
                    _writeIdle.Set();
                }
            }
        }

        /// <summary>
        ///     把队列中当前积压的日志批量写入文件；整批只开一次文件。
        ///     写入失败的行重新入队（下一批重试），不再静默丢弃；为避免失控循环，
        ///     重入队的行同样受 MaxPendingLines 上限约束（复用 EnqueueLine 的计数）。
        /// </summary>
        private static void FlushBatch()
        {
            FileStream fs = null;
            StreamWriter sw = null;
            var failedLines = new List<string>();
            bool batchFailed = false;
            try
            {
                string line;
                while (_pendingLines.TryDequeue(out line))
                {
                    Interlocked.Decrement(ref _pendingCount);
                    if (batchFailed)
                    {
                        // 本批已判定失败（多为文件打开失败）：剩余行无需再尝试写，直接回收待重投
                        failedLines.Add(line);
                        continue;
                    }
                    try
                    {
                        if (fs == null)
                        {
                            var file = App.RootPath + LogFile;
                            if (!Directory.Exists(App.RootPath))
                            {
                                Directory.CreateDirectory(App.RootPath);
                            }
                            TryTrimLogFile(file);
                            // FileShare.ReadWrite 允许其他进程/线程同时读写该文件，
                            // 从根因消除“文件正由另一进程使用”的 IOException。
                            fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                            sw = new StreamWriter(fs);
                        }
                        sw.WriteLine(line);
                    }
                    catch (Exception lineEx)
                    {
                        // 单行写入失败：本行回收待重投，剩余行也一并回收（文件句柄可能已失效）
                        Debug.WriteLine($"LogHelper | FlushBatch write failed: {lineEx}");
                        failedLines.Add(line);
                        batchFailed = true;
                    }
                }
                if (sw != null && !batchFailed)
                {
                    sw.Flush();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"LogHelper | FlushBatch failed: {ex}");
                batchFailed = true;
            }
            finally
            {
                try { if (sw != null) sw.Dispose(); } catch { }
                try { if (fs != null) fs.Dispose(); } catch { }

                // 失败的行重新入队：下一批（300ms 后或新日志唤醒时）重试，不再丢失。
                // 注意：这里直接 Enqueue 而不走 EnqueueLine 的计数自增，因为出队时已 Decrement，
                // 需恢复计数以继续受上限保护。
                if (failedLines.Count > 0)
                {
                    foreach (var failed in failedLines)
                    {
                        if (Interlocked.Increment(ref _pendingCount) > MaxPendingLines)
                        {
                            Interlocked.Decrement(ref _pendingCount);
                            break; // 超限：丢弃剩余失败行，防止失控
                        }
                        _pendingLines.Enqueue(failed);
                    }
                    // 失败批次不立即 Set 信号重试：若日志目录持续不可写（磁盘满/目录被占/权限受限），
                    // "失败→重入队→立即唤醒→再失败"会退化为全速热循环，持续占用 CPU 与磁盘。
                    // 依靠 WriterLoop 的 WaitOne(300) 兜底节奏重试（约 3 次/秒）；连续失败达到阈值
                    // 后追加退避睡眠，把持久失败下的重试频率进一步压到约每 2.3 秒一次。
                    // 新日志到来仍会正常 Set 唤醒重试，不受影响。
                    _consecutiveFailures++;
                    if (_consecutiveFailures >= 10)
                    {
                        Thread.Sleep(2000);
                    }
                }
                else
                {
                    _consecutiveFailures = 0;
                }
            }
        }

        /// <summary>日志超过阈值时截断为尾部内容；失败静默，不影响本次写入。仅后台写线程调用。</summary>
        private static void TryTrimLogFile(string file)
        {
            try
            {
                var fi = new FileInfo(file);
                if (!fi.Exists || fi.Length <= LogFileTrimThresholdBytes) return;

                string tail;
                using (var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long start = Math.Max(0, src.Length - LogFileTrimTailBytes);
                    src.Seek(start, SeekOrigin.Begin);
                    // 对齐到下一行行首，避免截出半行
                    if (start > 0)
                    {
                        int b;
                        while ((b = src.ReadByte()) != -1 && b != '\n') { }
                    }
                    using (var sr = new StreamReader(src))
                    {
                        tail = sr.ReadToEnd();
                    }
                }

                File.WriteAllText(file, tail);
            }
            catch
            {
                // 截断失败不影响本次日志写入
            }
        }

        public static void WriteObjectLogToFile(object obj, LogType logType = LogType.Info)
        {
            string strLogType = GetLogTypeLabel(logType);
            try
            {
                // 反射拼串留在调用线程完成，入队的是成品文本（后台线程不做反射）
                var builder = new System.Text.StringBuilder();
                builder.Append($"{DateTime.Now:O} [{strLogType}] Object Log:");
                if (obj != null)
                {
                    Type type = obj.GetType();
                    PropertyInfo[] properties = type.GetProperties();
                    foreach (PropertyInfo property in properties)
                    {
                        object value = property.GetValue(obj, null);
                        builder.Append($"\n{property.Name}: {value}");
                    }
                }
                else
                {
                    builder.Append("\nnull");
                }
                EnqueueLine(builder.ToString());
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"LogHelper | WriteObjectLogToFile failed: {ex}");
            }
        }

        private static string GetLogTypeLabel(LogType logType)
        {
            switch (logType)
            {
                case LogType.Event:
                    return "Event";
                case LogType.Trace:
                    return "Trace";
                case LogType.Warning:
                    return "Warning";
                case LogType.Error:
                    return "Error";
                default:
                    return "Info";
            }
        }

        public enum LogType
        {
            Info,
            Trace,
            Warning,
            Error,
            Event
        }
    }
}
