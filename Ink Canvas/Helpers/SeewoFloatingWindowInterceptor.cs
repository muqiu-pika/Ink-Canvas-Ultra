using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;

namespace Ink_Canvas.Helpers
{
    /// <summary>
    /// 希沃悬浮窗拦截/查杀器。移植自 community 的 FloatingWindowInterceptor，聚焦希沃悬浮窗：
    /// 白板3/5/5C、品课教师端、PPT 小工具、桌面画笔/侧栏。
    /// 原理：定时枚举窗口（含子窗口），按 进程名+类名+标题+样式+尺寸 精确匹配，命中后隐藏窗口（不结束进程），停止时恢复。
    /// 防误杀要点：白板5/5C 精确样式 0x16080000 + 550x200 等比/DPI，不加全屏变体；
    /// 四段式隐藏；失败冷却 30/60/180 秒 + 日志节流。
    /// 线程池驱动（System.Threading.Timer），共享字典 lock 保护；通知通过事件回传。
    /// </summary>
    internal sealed class SeewoFloatingWindowInterceptor : IDisposable
    {
        #region Win32

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern uint GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(IntPtr hdc, int nIndex);

        private const int SW_HIDE = 0;
        private const int SW_SHOWNOACTIVATE = 4;
        private const int SW_RESTORE = 9;
        private const int SW_FORCEMINIMIZE = 11;
        private const int GWL_STYLE = -16;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SWP_HIDEWINDOW = 0x0080;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const int LOGPIXELSX = 88;
        private const int LOGPIXELSY = 90;
        #endregion

        #region Rules
        private enum StyleMatch { Exact, Subset }
        private enum SizeKind { Exact, Scale, DpiScale }
        private enum RuleType { WB3, WB5, WB5C, PincoSide, PincoDraw, PincoBoard, PptTool, DeskAnnotation, DeskSide }

        private sealed class SizeV { public SizeKind Kind; public int W, H; }
        private sealed class Rule
        {
            public RuleType Type;
            public string Proc, Cls, Title, Desc;
            public bool ExactCls, ExactTitle, HasStyle;
            public uint Style;
            public StyleMatch StyleMatchType = StyleMatch.Exact;
            public List<SizeV> Sizes = new List<SizeV>();
            public readonly HashSet<IntPtr> Found = new HashSet<IntPtr>();
        }

        private static Rule Mk(RuleType t, string proc, string cls, string title, string desc,
            bool exactCls = false, bool exactTitle = false)
        {
            return new Rule { Type = t, Proc = proc, Cls = cls, Title = title, Desc = desc,
                ExactCls = exactCls, ExactTitle = exactTitle };
        }

        private readonly List<Rule> _rules = BuildRules();
        private static List<Rule> BuildRules()
        {
            int sw = (int)SystemParameters.PrimaryScreenWidth, sh = (int)SystemParameters.PrimaryScreenHeight;
            var list = new List<Rule>();

            var wb3 = Mk(RuleType.WB3, "EasiNote", "HwndWrapper[EasiNote.exe;;", "Note", "希沃白板3 桌面悬浮窗", exactTitle: true);
            wb3.HasStyle = true; wb3.Style = 0x160F0000;
            wb3.Sizes.Add(new SizeV { Kind = SizeKind.Exact, W = sw, H = sh });
            list.Add(wb3);

            var wb5 = Mk(RuleType.WB5, "EasiNote", "HwndWrapper[EasiNote;;", "", "希沃白板5 桌面悬浮窗");
            wb5.HasStyle = true; wb5.Style = 0x16080000; wb5.StyleMatchType = StyleMatch.Exact;
            wb5.Sizes.Add(new SizeV { Kind = SizeKind.DpiScale, W = 550, H = 200 });
            wb5.Sizes.Add(new SizeV { Kind = SizeKind.Scale, W = 550, H = 200 });
            list.Add(wb5);

            var wb5c = Mk(RuleType.WB5C, "EasiNote5C", "HwndWrapper[EasiNote5C;;", "", "希沃白板5C 桌面悬浮窗");
            wb5c.HasStyle = true; wb5c.Style = 0x16080000; wb5c.StyleMatchType = StyleMatch.Exact;
            wb5c.Sizes.Add(new SizeV { Kind = SizeKind.DpiScale, W = 550, H = 200 });
            wb5c.Sizes.Add(new SizeV { Kind = SizeKind.Scale, W = 550, H = 200 });
            list.Add(wb5c);

            var pinS = Mk(RuleType.PincoSide, "ClassIn", "Chrome_WidgetWin_1", "希沃品课——appBar",
                "希沃品课教师端 桌面悬浮窗", exactCls: true, exactTitle: true);
            pinS.HasStyle = true; pinS.Style = 0x16CF0000;
            list.Add(pinS);

            var pinD = Mk(RuleType.PincoDraw, "ClassIn", "Chrome_WidgetWin_1", "希沃品课——integration",
                "希沃品课教师端 画笔悬浮窗", exactCls: true, exactTitle: true);
            pinD.HasStyle = true; pinD.Style = 0x14020000;
            list.Add(pinD);

            var pinB = Mk(RuleType.PincoBoard, "BoardService", "HwndWrapper[BoardService;;", "", "希沃品课教师端 桌面画板");
            pinB.HasStyle = true; pinB.Style = 0x16080000;
            pinB.Sizes.Add(new SizeV { Kind = SizeKind.Exact, W = sw, H = sh });
            list.Add(pinB);

            list.Add(Mk(RuleType.PptTool, "PPTService", "HwndWrapper[PPTService.exe;;", "", "希沃PPT小工具"));
            list.Add(Mk(RuleType.DeskAnnotation, "DesktopAnnotation", "HwndWrapper[DesktopAnnotation.exe;;", "", "希沃桌面 画笔悬浮窗"));
            list.Add(Mk(RuleType.DeskSide, "ResidentSideBar", "HwndWrapper[ResidentSideBar.exe;;", "ResidentSideBar", "希沃桌面 侧栏悬浮窗"));
            return list;
        }
        #endregion

        #region State
        private readonly object _lock = new object();
        private readonly Timer _timer;
        private readonly Dictionary<IntPtr, RuleType> _intercepted = new Dictionary<IntPtr, RuleType>();
        private readonly Dictionary<IntPtr, RECT> _original = new Dictionary<IntPtr, RECT>();
        private readonly Dictionary<IntPtr, Fail> _failed = new Dictionary<IntPtr, Fail>();
        private bool _running, _disposed;
        private readonly EnumWindowsProc _cb;
        private sealed class Fail { public int Count; public DateTime NextRetryUtc; }

        public event EventHandler<string> WindowIntercepted;
        public bool IsRunning => _running;

        public SeewoFloatingWindowInterceptor()
        {
            _cb = EnumCb;
            _timer = new Timer(Scan, null, Timeout.Infinite, Timeout.Infinite);
        }

        public void Start(int intervalMs = 5000)
        {
            if (_running) return;
            _running = true;
            _timer.Change(0, Math.Max(intervalMs, 2000));
            Log("已启动");
        }

        public void Stop()
        {
            if (!_running) return;
            _running = false;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            RestoreAll();
            Log("已停止");
        }

        public void ScanOnce() => Scan(null);

        public int InterceptedCount { get { lock (_lock) return _intercepted.Count; } }
        #endregion

        #region Scan & Match
        private void Scan(object state)
        {
            if (!_running) return;
            lock (_lock)
            {
                if (!_running) return;
                try
                {
                    Cleanup();
                    foreach (var r in _rules) r.Found.Clear();
                    EnumWindows(_cb, IntPtr.Zero);
                    foreach (var rule in _rules)
                    {
                        foreach (var h in rule.Found)
                        {
                            if (_failed.TryGetValue(h, out var f) && DateTime.UtcNow < f.NextRetryUtc) continue;
                            if (!_intercepted.ContainsKey(h) || Visible(h)) Intercept(h, rule);
                        }
                    }
                }
                catch (Exception ex) { Log("扫描出错: " + ex.Message); }
            }
        }

        private bool EnumCb(IntPtr h, IntPtr l)
        {
            try
            {
                EnumChildWindows(h, _cb, l);
                if (!IsWindow(h) || !IsWindowVisible(h)) return true;
                foreach (var r in _rules) if (Match(h, r)) r.Found.Add(h);
            }
            catch { }
            return true;
        }

        private bool Match(IntPtr h, Rule r)
        {
            try
            {
                if (!IsWindow(h)) return false;
                if (!string.IsNullOrEmpty(r.Proc) &&
                    !string.Equals(ProcName(h), r.Proc, StringComparison.OrdinalIgnoreCase)) return false;
                if (!string.IsNullOrEmpty(r.Cls))
                {
                    string cls = ReadCls(h);
                    bool ok = r.ExactCls ? cls.Equals(r.Cls, StringComparison.OrdinalIgnoreCase)
                        : cls.IndexOf(r.Cls, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!ok) return false;
                }
                if (!string.IsNullOrEmpty(r.Title))
                {
                    string t = ReadText(h);
                    bool ok = r.ExactTitle ? t.Equals(r.Title, StringComparison.OrdinalIgnoreCase)
                        : t.IndexOf(r.Title, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!ok) return false;
                }
                if (r.HasStyle)
                {
                    uint style = unchecked((uint)GetWindowLong(h, GWL_STYLE));
                    bool ok = r.StyleMatchType == StyleMatch.Subset
                        ? (style & r.Style) == r.Style : style == r.Style;
                    if (!ok) return false;
                }
                if (r.Sizes.Count > 0) return r.Sizes.Any(s => SizeMatch(h, s));
                return true;
            }
            catch { return false; }
        }

        private bool SizeMatch(IntPtr h, SizeV s)
        {
            if (!Bounds(h, out var rc)) return false;
            int w = rc.Right - rc.Left, ht = rc.Bottom - rc.Top;
            if (w <= 0 || ht <= 0 || s.W <= 0 || s.H <= 0) return false;
            switch (s.Kind)
            {
                case SizeKind.Exact: return w == s.W && ht == s.H;
                case SizeKind.Scale: return Math.Abs((double)w / s.W - (double)ht / s.H) <= 0.03;
                case SizeKind.DpiScale:
                    IntPtr dc = GetDC(h);
                    if (dc == IntPtr.Zero) return false;
                    try
                    {
                        double dpi = (GetDeviceCaps(dc, LOGPIXELSX) + GetDeviceCaps(dc, LOGPIXELSY)) / 2.0;
                        double sc = dpi / 96.0;
                        return Math.Abs((int)(s.W * sc) - w) <= 2 && Math.Abs((int)(s.H * sc) - ht) <= 2;
                    }
                    finally { ReleaseDC(h, dc); }
                default: return false;
            }
        }

        private static bool Bounds(IntPtr h, out RECT rc)
        {
            rc = new RECT();
            if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out rc, Marshal.SizeOf(typeof(RECT))) == 0
                && rc.Right > rc.Left && rc.Bottom > rc.Top) return true;
            return GetWindowRect(h, out rc);
        }

        private static bool Visible(IntPtr h)
        {
            if (!IsWindow(h) || !IsWindowVisible(h) || IsIconic(h)) return false;
            if (Bounds(h, out var r) && (r.Right <= -10000 || r.Bottom <= -10000 || r.Left <= -10000 || r.Top <= -10000))
                return false;
            return true;
        }

        private static string ProcName(IntPtr h)
        {
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0) return string.Empty;
            try { using (var p = Process.GetProcessById((int)pid)) return p.ProcessName; }
            catch { return string.Empty; }
        }
        private static string ReadText(IntPtr h)
        {
            var sb = new StringBuilder(256);
            int n = GetWindowText(h, sb, sb.Capacity);
            return n > 0 ? sb.ToString(0, Math.Min(n, sb.Length)) : string.Empty;
        }
        private static string ReadCls(IntPtr h)
        {
            var sb = new StringBuilder(256);
            int n = GetClassName(h, sb, sb.Capacity);
            return n > 0 ? sb.ToString(0, Math.Min(n, sb.Length)) : string.Empty;
        }
        #endregion

        #region Hide & Restore
        private void Intercept(IntPtr h, Rule r)
        {
            try
            {
                if (!IsWindow(h) || !Visible(h))
                {
                    _intercepted.Remove(h); _original.Remove(h); _failed.Remove(h);
                    return;
                }
                if (!_original.ContainsKey(h) && Bounds(h, out var cur) && cur.Left > -10000 && cur.Top > -10000)
                    _original[h] = cur;

                for (int i = 0; i < 3; i++)
                {
                    ShowWindow(h, SW_HIDE);
                    if (!IsWindowVisible(h)) break;
                    SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_HIDEWINDOW);
                    if (!IsWindowVisible(h)) break;
                    if (i < 2) Thread.Sleep(50);
                }
                if (Visible(h)) { ShowWindow(h, SW_FORCEMINIMIZE); if (IsIconic(h)) ShowWindow(h, SW_HIDE); }
                if (Visible(h)) SetWindowPos(h, IntPtr.Zero, -32000, -32000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

                if (Visible(h))
                {
                    if (!_failed.TryGetValue(h, out var f)) _failed[h] = f = new Fail();
                    f.Count++;
                    int cd = f.Count == 1 ? 30 : f.Count == 2 ? 60 : 180;
                    f.NextRetryUtc = DateTime.UtcNow.AddSeconds(cd);
                    if (f.Count <= 2 || f.Count % 10 == 0) Log($"隐藏失败 {r.Desc} (0x{h.ToInt64():X8})，{cd}秒后重试");
                    return;
                }
                _failed.Remove(h);
                if (!_intercepted.ContainsKey(h))
                {
                    _intercepted[h] = r.Type;
                    Log("已隐藏 " + r.Desc);
                    try { WindowIntercepted?.Invoke(this, r.Desc); } catch { }
                }
            }
            catch (Exception ex) { Log("隐藏出错: " + ex.Message); }
        }

        private void RestoreAll()
        {
            lock (_lock) foreach (var h in new List<IntPtr>(_intercepted.Keys)) Restore(h);
        }

        private bool Restore(IntPtr h)
        {
            if (!_intercepted.ContainsKey(h)) return false;
            if (IsWindow(h))
            {
                if (_original.TryGetValue(h, out var o))
                {
                    SetWindowPos(h, IntPtr.Zero, o.Left, o.Top, o.Right - o.Left, o.Bottom - o.Top,
                        SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                    _original.Remove(h);
                }
                ShowWindow(h, SW_RESTORE);
                ShowWindow(h, SW_SHOWNOACTIVATE);
                SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }
            _intercepted.Remove(h); _original.Remove(h); _failed.Remove(h);
            return true;
        }

        private void Cleanup()
        {
            foreach (var h in _intercepted.Keys.Where(x => !IsWindow(x)).ToList()) { _intercepted.Remove(h); _original.Remove(h); }
            foreach (var h in _failed.Keys.Where(x => !IsWindow(x)).ToList()) _failed.Remove(h);
        }
        #endregion

        private static void Log(string m)
        {
            try { LogHelper.WriteLogToFile("[希沃悬浮窗拦截] " + m, LogHelper.LogType.Event); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            Stop();
            _timer?.Dispose();
            _disposed = true;
        }
    }
}
