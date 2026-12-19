// shell/native/WallpaperHost.cs
// 壁纸模式：把主窗口以子窗口挂进桌面图标下面的 WorkerW 层，退出时还原成普通窗口。
// 探测顺序照抄上游 folia-wallpaper-helper（Seelen UI / Lively 的经典 + 24H2 raised 双探测）：
//   classic：找到带 SHELLDLL_DefView 的顶层窗口，取 Z 序在它后面的 WorkerW；
//   raised ：Win11 24H2+，Progman 持 DefView，WorkerW 是 Progman 的直接子窗口；
//   两者都没有时才向 Progman 发 0x052C（已有 WorkerW 还重发会让 Explorer 重建整层，挂进去的窗口会被连带销毁）；
//   最后兜底直接挂到 Progman。
// 必须在主窗体的 UI 线程调用；退出前请 Detach（或 Dispose），否则桌面可能残留最后一帧。
// 注意：这里故意不碰 Form.ShowInTaskbar。WinForms 的 ShowInTaskbar setter 在句柄已存在时会 RecreateHandle，
// 会重建主窗体 HWND（挂在里面的 WebView2 跟着遭殃）。壁纸模式下任务栏按钮由 WS_CHILD 父窗口关系自然处理，
// Detach 时把保存的原始窗口样式原样套回去（句柄全程不变）。

using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace FoliaLite.Native
{
    /// <summary>
    /// 把 MainForm 挂到桌面壁纸层（WorkerW / Progman）。
    /// 用法：var host = new WallpaperHost(); host.Attach(form); ... host.Detach(form);
    /// 所有成员都应在窗体所属的 UI 线程调用；Dispose 会解挂并还原窗体（窗体本身不 Dispose）。
    /// </summary>
    public sealed class WallpaperHost : IDisposable
    {
        // ---- Win32 常量 ----
        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const long WS_CHILD = 0x40000000L;
        private const long WS_POPUP = 0x80000000L;
        private const long WS_CLIPSIBLINGS = 0x04000000L;
        private const long WS_CAPTION = 0x00C00000L;
        private const long WS_THICKFRAME = 0x00040000L;
        private const long WS_MINIMIZEBOX = 0x00020000L;
        private const long WS_MAXIMIZEBOX = 0x00010000L;
        private const long WS_SYSMENU = 0x00080000L;
        private const long WS_EX_TOPMOST = 0x00000008L;
        private const long WS_EX_ACCEPTFILES = 0x00000010L;
        private const long WS_EX_WINDOWEDGE = 0x00000100L;
        private const long WS_EX_APPWINDOW = 0x00040000L;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SMTO_NORMAL = 0x0000;
        private const uint RDW_INVALIDATE = 0x0001;
        private const uint RDW_ERASE = 0x0004;
        private const uint RDW_ALLCHILDREN = 0x0080;
        private const uint RDW_UPDATENOW = 0x0100;
        private const uint SPI_SETDESKWALLPAPER = 0x0014;
        private const uint SPIF_UPDATEINIFILE = 0x0001;
        private const uint SPIF_SENDCHANGE = 0x0002;
        private static readonly IntPtr HWND_TOP = IntPtr.Zero;
        private static readonly IntPtr HWND_BOTTOM = new IntPtr(1);

        private Form form;
        private IntPtr host;
        private IntPtr attachedHwnd;
        private bool attached;
        private bool disposed;
        private bool hostIsProgman;

        // 挂载前保存的原始窗体状态；重复 Attach/Detach 时用来恢复。
        private long savedStyle;
        private long savedExStyle;
        private Rectangle savedBounds;
        private FormWindowState savedWindowState;
        private FormBorderStyle savedBorderStyle;
        private bool savedTopMost;

        /// <summary>当前是否挂在壁纸层（会校验父窗口仍是挂载时的宿主）。</summary>
        public bool IsAttached
        {
            get
            {
                if (!attached || form == null || form.IsDisposed) return false;
                try
                {
                    if (!form.IsHandleCreated || !IsWindow(form.Handle)) return false;
                    return GetParent(form.Handle) == host && IsWindow(host);
                }
                catch { return false; }
            }
        }

        /// <summary>当前的 WorkerW（或兜底 Progman）句柄；未挂载时为 IntPtr.Zero。</summary>
        public IntPtr HostHandle { get { return attached ? host : IntPtr.Zero; } }

        /// <summary>挂载方式：classic（Win10/早期 Win11 的 WorkerW 兄弟窗口）/ raised（Win11 24H2+ 的 Progman 子 WorkerW）/ progman（兜底）。</summary>
        public string HostMode { get; private set; }

        /// <summary>最近一次失败的原因（成功或未失败时为 null）。</summary>
        public string LastError { get; private set; }

        /// <summary>
        /// 把 form 铺到它所在的显示器上并挂进壁纸层。成功返回 true；失败时会尽量把窗体恢复原样后返回 false。
        /// 可重复调用：已挂载到同一窗体时只重设几何；父窗口失效（如 Explorer 重启）后会重新探测并重新挂载。
        /// </summary>
        public bool Attach(Form target)
        {
            LastError = null;
            if (disposed) { LastError = "WallpaperHost has been disposed"; return false; }
            if (target == null) { LastError = "form is null"; return false; }
            if (target.IsDisposed) { LastError = "form is disposed"; return false; }

            bool sameForm = attached && ReferenceEquals(form, target);
            if (sameForm && target.IsHandleCreated && IsWindow(target.Handle)
                && GetParent(target.Handle) == host && IsWindow(host))
            {
                Rectangle again = ResolveTargetBounds(target);
                return PlaceInHost(target, host, hostIsProgman, again);
            }

            if (attached && !sameForm) Detach();

            // 同一窗体但父窗口失效（Explorer 重启等）：保留最初保存的原始状态，重新探测再挂。
            bool keepSaved = attached && sameForm;
            if (!keepSaved)
            {
                if (!target.IsHandleCreated)
                {
                    try { var unused = target.Handle; } catch { }
                }
                if (!target.IsHandleCreated) { LastError = "form handle is not created"; return false; }
                SaveState(target);
            }

            Rectangle bounds = ResolveTargetBounds(target);
            string mode;
            IntPtr newHost = FindWallpaperHost(out mode);
            if (newHost == IntPtr.Zero)
            {
                LastError = "WorkerW / Progman not found";
                if (!keepSaved) { form = null; attached = false; ClearSaved(); }
                return false;
            }

            form = target;
            host = newHost;
            HostMode = mode;
            hostIsProgman = mode == "progman";
            attached = true;

            try
            {
                if (!ApplyAttach(target, newHost, hostIsProgman, bounds))
                {
                    if (LastError == null) LastError = "failed to attach window into wallpaper host";
                    try { Detach(); } catch { }
                    return false;
                }
                attachedHwnd = target.Handle;
                return true;
            }
            catch (Exception error)
            {
                LastError = error.Message;
                try { Detach(); } catch { }
                return false;
            }
        }

        /// <summary>
        /// 从壁纸层摘下来并还原窗体。传入 form 时只解挂该窗体（不同窗体时忽略）；不传则解挂当前窗体。
        /// 可重复调用。
        /// </summary>
        public void Detach(Form target = null)
        {
            if (!attached || form == null) return;
            if (target != null && !ReferenceEquals(target, form)) return;

            Form f = form;
            IntPtr oldHost = host;
            bool oldHostIsProgman = hostIsProgman;
            try
            {
                if (!f.IsDisposed)
                {
                    if (!f.IsHandleCreated)
                    {
                        try { var unused = f.Handle; } catch { }
                    }
                    if (f.IsHandleCreated)
                    {
                        IntPtr hwnd = f.Handle;
                        // 1) 先从 WorkerW 摘出来（SetParent 的返回值是旧父窗口，顶层窗口时是 NULL，不能当失败判据）。
                        SetParent(hwnd, IntPtr.Zero);

                        // 2) 先套回保存的顶层样式，再改 WinForms 属性。
                        // 不动 ShowInTaskbar：它的 setter 会重建 HWND；句柄全程保持同一个，WebView2 才不受影响。
                        ApplyRawStyle(hwnd, savedStyle, savedExStyle, false);
                        f.FormBorderStyle = savedBorderStyle;
                        f.TopMost = savedTopMost;
                        hwnd = f.Handle;
                        ApplyRawStyle(hwnd, savedStyle, savedExStyle, false);

                        // 3) 先显示再恢复位置/状态。原来最小化的窗体恢复成普通窗口（不要让它留在最小化）。
                        f.Show();
                        f.WindowState = FormWindowState.Normal;
                        f.Bounds = savedBounds;
                        if (savedWindowState == FormWindowState.Maximized)
                        {
                            f.WindowState = FormWindowState.Maximized;
                        }
                        hwnd = f.Handle;
                        ApplyRawStyle(hwnd, savedStyle, savedExStyle, false);

                        if (savedWindowState == FormWindowState.Maximized)
                        {
                            SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0,
                                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
                        }
                        else
                        {
                            SetWindowPos(hwnd, HWND_TOP, savedBounds.X, savedBounds.Y, savedBounds.Width, savedBounds.Height,
                                SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
                        }
                        f.Invalidate();
                        f.Activate();
                        try { f.BringToFront(); } catch { }
                    }
                }
            }
            catch (Exception error)
            {
                LastError = error.Message;
            }
            finally
            {
                if (oldHost != IntPtr.Zero) RefreshDesktop(oldHost, oldHostIsProgman);
                ResetState();
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            try { if (attached) Detach(); } catch { }
            disposed = true;
        }

        /// <summary>
        /// 已挂载时立刻让桌面重画当前壁纸。实测在壁纸模式里只调用主窗体 Hide() 不会触发 WorkerW 重绘，
        /// 桌面会残留最后一帧；HideToTray 之类的路径在 Hide() 之后调用一下即可擦掉。
        /// </summary>
        public void RepaintDesktop()
        {
            if (!attached || host == IntPtr.Zero) return;
            RefreshDesktop(host, hostIsProgman);
        }

        // ------------------------------------------------------------------ 状态

        private void SaveState(Form target)
        {
            IntPtr hwnd = target.Handle;
            savedStyle = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            savedExStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            savedWindowState = target.WindowState;
            savedBorderStyle = target.FormBorderStyle;
            savedTopMost = target.TopMost;
            savedBounds = target.WindowState == FormWindowState.Normal ? target.Bounds : target.RestoreBounds;
            if (savedBounds.Width <= 0 || savedBounds.Height <= 0) savedBounds = target.Bounds;
            form = target;
            target.FormClosed += OnFormClosed;
        }

        private void OnFormClosed(object sender, FormClosedEventArgs e)
        {
            if (!ReferenceEquals(sender, form)) return;
            // 窗体已销毁：不能再碰它的句柄，清掉状态即可（桌面局部由桌面自己重绘）。
            attached = false;
            form = null;
            host = IntPtr.Zero;
            attachedHwnd = IntPtr.Zero;
            ClearSaved();
        }

        private void ResetState()
        {
            if (form != null)
            {
                try { form.FormClosed -= OnFormClosed; } catch { }
            }
            attached = false;
            form = null;
            host = IntPtr.Zero;
            attachedHwnd = IntPtr.Zero;
            hostIsProgman = false;
            ClearSaved();
        }

        private void ClearSaved()
        {
            savedStyle = 0;
            savedExStyle = 0;
            savedBounds = Rectangle.Empty;
            savedWindowState = FormWindowState.Normal;
            savedBorderStyle = FormBorderStyle.Sizable;
            savedTopMost = false;
        }

        // ------------------------------------------------------------------ 挂载 / 几何

        private static Rectangle ResolveTargetBounds(Form target)
        {
            try
            {
                Screen screen = Screen.FromControl(target);
                if (screen != null) return screen.Bounds;
            }
            catch { }
            try { return Screen.PrimaryScreen.Bounds; } catch { }
            return new Rectangle(0, 0, 1920, 1080);
        }

        private bool ApplyAttach(Form target, IntPtr newHost, bool usingProgman, Rectangle bounds)
        {
            // 最大化/最小化的窗体先还原成 Normal，才能安全地改边框与父窗口。
            if (target.WindowState != FormWindowState.Normal) target.WindowState = FormWindowState.Normal;
            // 只改 FormBorderStyle / TopMost：这两个不会重建 HWND。
            // 不设 ShowInTaskbar=false（setter 会 RecreateHandle，把主窗体里的 WebView2 一起连累）。
            target.TopMost = false;
            target.FormBorderStyle = FormBorderStyle.None;

            IntPtr hwnd = target.Handle;
            if (hwnd == IntPtr.Zero) { LastError = "form handle became zero"; return false; }

            long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            style |= WS_CHILD;
            style &= ~(WS_POPUP | WS_CLIPSIBLINGS | WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU);
            SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));

            long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            ex &= ~(WS_EX_APPWINDOW | WS_EX_WINDOWEDGE | WS_EX_TOPMOST | WS_EX_ACCEPTFILES);
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));

            SetParent(hwnd, newHost);
            if (GetParent(hwnd) != newHost)
            {
                LastError = "SetParent failed (win32 " + Marshal.GetLastWin32Error() + ")";
                return false;
            }

            return PlaceInHost(target, newHost, usingProgman, bounds);
        }

        /// <summary>把已挂进宿主的窗口铺到目标屏幕（坐标要换算成宿主的客户区坐标）。</summary>
        private bool PlaceInHost(Form target, IntPtr newHost, bool usingProgman, Rectangle bounds)
        {
            IntPtr hwnd = target.Handle;
            if (hwnd == IntPtr.Zero || newHost == IntPtr.Zero) return false;
            if (GetParent(hwnd) != newHost) return false;

            POINT origin = new POINT { X = bounds.Left, Y = bounds.Top };
            ScreenToClient(newHost, ref origin);

            // 图标层（经典桌面里是另一个 WorkerW；兜底 Progman 时是它的 DefView 子窗口）必须留在我们上面：
            // 挂 WorkerW 时放到兄弟最上层（和其他壁纸软件一样后到先得），兜底挂 Progman 时放到最底层。
            IntPtr insertAfter = usingProgman ? HWND_BOTTOM : HWND_TOP;
            bool ok = SetWindowPos(hwnd, insertAfter, origin.X, origin.Y, bounds.Width, bounds.Height,
                SWP_NOACTIVATE | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
            if (!ok)
            {
                LastError = "SetWindowPos failed (win32 " + Marshal.GetLastWin32Error() + ")";
                return false;
            }
            try { target.Invalidate(); target.Update(); } catch { }
            return true;
        }

        private static void ApplyRawStyle(IntPtr hwnd, long style, long exStyle, bool frameChanged)
        {
            SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
            uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE;
            if (frameChanged) flags |= SWP_FRAMECHANGED;
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, flags);
        }

        private static void RefreshDesktop(IntPtr oldHost, bool hostIsProgman)
        {
            try
            {
                // 让 WorkerW 把残留的最后一帧擦掉（摘走窗口后该区域不一定自动失效）。
                InvalidateRect(oldHost, IntPtr.Zero, true);
                UpdateWindow(oldHost);
                RedrawWindow(oldHost, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_UPDATENOW);
                if (hostIsProgman)
                {
                    IntPtr progman = FindProgman();
                    if (progman != IntPtr.Zero && progman != oldHost)
                    {
                        InvalidateRect(progman, IntPtr.Zero, true);
                        UpdateWindow(progman);
                    }
                }
                // 实测 Win10 19045：单靠 InvalidateRect / RedrawWindow 桌面不会重画（文字残影留在壁纸上），
                // 必须照上游 helper 的做法再让系统重刷一次当前壁纸（SPI_SETDESKWALLPAPER + NULL = 重读当前壁纸）。
                SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, IntPtr.Zero, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
            }
            catch { }
        }

        // ------------------------------------------------------------------ 探测 WorkerW / Progman

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        /// <summary>按上游顺序探测：classic → raised；都没有才发 0x052C 并重试；最后兜底 Progman。</summary>
        private static IntPtr FindWallpaperHost(out string mode)
        {
            IntPtr w = ProbeClassicWorkerW();
            if (w != IntPtr.Zero) { mode = "classic"; return w; }

            w = ProbeRaisedWorkerW();
            if (w != IntPtr.Zero) { mode = "raised"; return w; }

            IntPtr progman = FindProgman();
            if (progman == IntPtr.Zero) { mode = "none"; return IntPtr.Zero; }

            // 只有确认没有任何 WorkerW 时才发：对已经存在 WorkerW 的桌面重发 0x052C 会让 Explorer 重建整层。
            try
            {
                IntPtr unused;
                SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(0x1), SMTO_NORMAL, 1000, out unused);
            }
            catch { }

            // WorkerW 是 Explorer 异步建出来的：10 × 100ms 重试（和上游一致）。
            for (int attempt = 0; attempt < 10; attempt++)
            {
                Thread.Sleep(100);
                w = ProbeClassicWorkerW();
                if (w != IntPtr.Zero) { mode = "classic"; return w; }
                w = ProbeRaisedWorkerW();
                if (w != IntPtr.Zero) { mode = "raised"; return w; }
            }

            // 实在找不到 WorkerW：兜底挂到 Progman（放到最底，DefView 图标仍在上面）。
            mode = "progman";
            return progman;
        }

        /// <summary>经典布局：顶层找带 SHELLDLL_DefView 的窗口，再找 Z 序在它后面的、本身不带 DefView 的 WorkerW。</summary>
        private static IntPtr ProbeClassicWorkerW()
        {
            IntPtr found = IntPtr.Zero;
            try
            {
                EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
                {
                    if (FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero) return true;
                    IntPtr worker = FindWorkerWAfter(hwnd);
                    if (worker != IntPtr.Zero)
                    {
                        found = worker;
                        return false; // 找到就停止枚举（EnumWindows 会返回 false，这里以此为准）
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return found;
        }

        private static IntPtr FindWorkerWAfter(IntPtr after)
        {
            IntPtr cursor = after;
            for (int guard = 0; guard < 64; guard++)
            {
                IntPtr worker = FindWindowEx(IntPtr.Zero, cursor, "WorkerW", null);
                if (worker == IntPtr.Zero) return IntPtr.Zero;
                // 带 SHELLDLL_DefView 的是图标层（要留在上面），不能当壁纸宿主。
                if (FindWindowEx(worker, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero) return worker;
                cursor = worker;
            }
            return IntPtr.Zero;
        }

        /// <summary>Win11 24H2+ 抬升桌面：Progman 持有 DefView，WorkerW 是它的直接子窗口（Explorer 侧异步建立）。</summary>
        private static IntPtr ProbeRaisedWorkerW()
        {
            try
            {
                IntPtr progman = FindProgman();
                if (progman == IntPtr.Zero) return IntPtr.Zero;
                if (FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero) return IntPtr.Zero;
                return FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
            }
            catch { return IntPtr.Zero; }
        }

        private static IntPtr FindProgman()
        {
            try
            {
                IntPtr progman = FindWindow("Progman", null);
                if (progman != IntPtr.Zero) return progman;
                // FindWindow 在某些 shell 状态下找不到时，按类名枚举兜底。
                IntPtr found = IntPtr.Zero;
                EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
                {
                    if (ClassNameOf(hwnd) == "Progman") { found = hwnd; return false; }
                    return true;
                }, IntPtr.Zero);
                return found;
            }
            catch { return IntPtr.Zero; }
        }

        private static string ClassNameOf(IntPtr hwnd)
        {
            try
            {
                StringBuilder sb = new StringBuilder(64);
                int n = GetClassName(hwnd, sb, sb.Capacity);
                return n > 0 ? sb.ToString(0, n) : string.Empty;
            }
            catch { return string.Empty; }
        }

        // ------------------------------------------------------------------ P/Invoke

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);
        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);
        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);
        [DllImport("user32.dll")]
        private static extern bool UpdateWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
    }
}