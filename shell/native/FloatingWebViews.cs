// shell/native/FloatingWebViews.cs
// 悬浮窗（OverlayWindow）与妙控窗（RemoteWindow）共用的 WebView2 装配和窗口样式小工具。
// 这两个窗口是主界面之外的独立 WebView2：虚拟主机映射、FoliaNative 宿主对象、shim 和
// 本地资源过滤都要各自再装一遍，WebView2 不会从主窗口继承。

using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace FoliaLite.Native
{
    internal static class FloatingWebViews
    {
        public const string VirtualHost = "folia.local";
        public const string Origin = "https://folia.local/";

        // 与 Program.cs 的 LocalPrefixes 保持一致：这些前缀从 appData 读，其余走 webdist。
        internal static readonly string[] LocalPrefixes = { "user", "font", "video", "spectrum", "mods", "__cover" };

        public static bool IsAppUri(string uri)
        {
            return !string.IsNullOrEmpty(uri) && uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 把 WebView2 装成 Folia 的第二个页面：透明底、虚拟主机、FoliaNative 宿主对象、shim、
        /// 本地资源回调、外链拦截。返回已就绪的 CoreWebView2；导航由调用方发起。
        /// </summary>
        public static async Task<CoreWebView2> ConfigureAsync(
            WebView2 view,
            CoreWebView2Environment environment,
            string appData,
            string webRoot,
            string shimPath,
            object nativeBridge,
            Action<string> log,
            string extraInitScript,
            Action<CoreWebView2> onCore)
        {
            if (view == null) throw new ArgumentNullException("view");
            if (environment == null) throw new ArgumentNullException("environment");

            log = log ?? (message => { });

            // 透明底必须在页面首帧之前就位：否则 WebView2 会先刷一层白/黑。
            try { view.DefaultBackgroundColor = Color.Transparent; } catch { }
            await view.EnsureCoreWebView2Async(environment);
            if (view.IsDisposed || view.CoreWebView2 == null)
                throw new InvalidOperationException("WebView2 did not initialize");
            var core = view.CoreWebView2;
            try { view.DefaultBackgroundColor = Color.Transparent; } catch { }
            try { view.ZoomFactor = 1.0; } catch { }

            var settings = core.Settings;
            settings.IsStatusBarEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.IsSwipeNavigationEnabled = false;
            settings.AreDevToolsEnabled = true;
            settings.IsPasswordAutosaveEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            try { settings.IsPinchZoomEnabled = false; } catch { }

            core.SetVirtualHostNameToFolderMapping(VirtualHost, webRoot, CoreWebView2HostResourceAccessKind.DenyCors);
            if (nativeBridge != null) core.AddHostObjectToScript("FoliaNative", nativeBridge);

            foreach (var prefix in LocalPrefixes)
                core.AddWebResourceRequestedFilter(Origin + prefix + "/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (sender, args) => OnWebResourceRequested(environment, appData, args, log);

            core.NavigationStarting += (sender, args) =>
            {
                if (!IsAppUri(args.Uri))
                {
                    // 浮窗不打开浏览器：只拦下并记一笔；页面里的 openUrl 走原生桥自己开。
                    args.Cancel = true;
                    log("floating: blocked navigation " + args.Uri);
                }
            };
            core.NewWindowRequested += (sender, args) =>
            {
                args.Handled = true;
                log("floating: blocked popup " + args.Uri);
            };
            core.ProcessFailed += (sender, args) =>
            {
                log("floating: webview process failed: " + args.ProcessFailedKind);
                try
                {
                    if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited
                        || args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                    {
                        // 渲染进程被系统回收时页面会停在最后一帧；重新载入一次（状态由页面自己重拉）。
                        view.BeginInvoke((Action)(() =>
                        {
                            try { if (!view.IsDisposed && core != null) core.Reload(); } catch { }
                        }));
                    }
                }
                catch { }
            };

            var shim = File.ReadAllText(shimPath);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(shim);
            if (!string.IsNullOrEmpty(extraInitScript))
                await core.AddScriptToExecuteOnDocumentCreatedAsync(extraInitScript);

            if (onCore != null) onCore(core);
            return core;
        }

        private static void OnWebResourceRequested(CoreWebView2Environment environment, string appData,
            CoreWebView2WebResourceRequestedEventArgs args, Action<string> log)
        {
            try
            {
                var uri = new Uri(args.Request.Uri);
                if (!string.Equals(uri.Host, VirtualHost, StringComparison.OrdinalIgnoreCase)) return;
                var path = uri.AbsolutePath.TrimStart('/');
                var prefix = path.Split('/')[0];
                string file = null;
                switch (prefix)
                {
                    case "user":
                        if (path.Length > prefix.Length) file = Path.Combine(appData, "user", path.Substring("user/".Length));
                        break;
                    case "font":
                        if (path.Length > prefix.Length) file = Path.Combine(appData, "font", path.Substring("font/".Length));
                        break;
                    case "video":
                        if (path.Length > prefix.Length) file = Path.Combine(appData, "video", path.Substring("video/".Length));
                        break;
                    case "spectrum":
                        if (path.Length > prefix.Length) file = Path.Combine(appData, "spectrum", path.Substring("spectrum/".Length));
                        break;
                    case "mods":
                        if (path.Length > prefix.Length) file = Path.Combine(appData, "mods", path.Substring("mods/".Length));
                        break;
                    case "__cover":
                    {
                        if (path.Length <= prefix.Length) break;
                        var key = path.Substring("__cover/".Length);
                        var safeKey = new string(key.Where(ch => (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')).ToArray());
                        file = Path.Combine(appData, "covers", safeKey + ".img");
                        break;
                    }
                }
                if (file == null) return;

                // 只允许读 appData 下面的文件（和 Program.cs 同样的映射，多一道目录约束）。
                var root = Path.GetFullPath(appData).TrimEnd('\\') + "\\";
                file = Path.GetFullPath(file);
                if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
                {
                    args.Response = environment.CreateWebResourceResponse(null, 404, "Not Found", "");
                    return;
                }

                var bytes = File.ReadAllBytes(file);
                var stream = new MemoryStream(bytes);
                var mime = prefix == "__cover" ? SniffImage(bytes) : LocalFiles.MimeOf(file);
                var headers = "Content-Type: " + mime + "\r\nCache-Control: no-cache\r\nAccess-Control-Allow-Origin: *\r\n";
                args.Response = environment.CreateWebResourceResponse(stream, 200, "OK", headers);
            }
            catch (Exception error)
            {
                log("floating: resource failed: " + error.Message);
            }
        }

        public static string SniffImage(byte[] bytes)
        {
            if (bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50) return "image/png";
            if (bytes.Length > 8 && bytes[0] == 0x52 && bytes[1] == 0x49) return "image/webp";
            if (bytes.Length > 8 && bytes[0] == 0x47 && bytes[1] == 0x49) return "image/gif";
            return "image/jpeg";
        }

        public static Color ParseHexColor(string value, Color fallback)
        {
            if (string.IsNullOrEmpty(value)) return fallback;
            var text = value.Trim();
            if (text.StartsWith("#")) text = text.Substring(1);
            if (text.Length != 6) return fallback;
            try
            {
                var rgb = int.Parse(text, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
                return Color.FromArgb((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
            }
            catch { return fallback; }
        }
    }

    /// <summary>
    /// 浮窗用到的 Win32 窗口样式：纯用 WinForms 的 Opacity/TransparencyKey 拿不到
    /// 「只能看图、鼠标穿透」和「按圆角卡片裁窗口」这两种形态。
    /// </summary>
    internal static class FloatingNative
    {
        public const int GwlExStyle = -20;
        public const long WsExTransparent = 0x00000020L;
        public const long WsExToolWindow = 0x00000080L;
        public const long WsExLayered = 0x00080000L;
        public const long WsExNoActivate = 0x08000000L;
        public const uint LwaColorKey = 0x1;
        public const uint LwaAlpha = 0x2;

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int widthEllipse, int heightEllipse);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

        public static long GetExStyle(IntPtr hwnd)
        {
            try { return GetWindowLongPtr(hwnd, GwlExStyle).ToInt64(); } catch { return 0; }
        }

        public static void SetExStyleBits(IntPtr hwnd, long set, long clear)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                var current = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
                var next = (current | set) & ~clear;
                if (next != current) SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(next));
            }
            catch { }
        }

        /// <summary>
        /// 把窗口裁成圆角矩形。left 是可见区域在窗口内的左边界（妙控窗收起封面时左边 174px 是空的）。
        /// right/bottom 传窗口宽高 +1：GDI 区域右下边界是开区间，少 1px 会露出桌面。
        /// </summary>
        public static void SetRoundedRegion(IntPtr hwnd, int width, int height, int left, int radius)
        {
            if (hwnd == IntPtr.Zero || width <= 0 || height <= 0) return;
            try
            {
                var safeLeft = Math.Max(0, Math.Min(left, width - 1));
                var r = Math.Max(1, Math.Min(radius, Math.Min(width - safeLeft, height) / 2));
                var rgn = CreateRoundRectRgn(safeLeft, 0, width + 1, height + 1, r * 2, r * 2);
                if (rgn == IntPtr.Zero) return;
                // 成功后区域归系统所有；失败时我们自己释放。
                if (SetWindowRgn(hwnd, rgn, true) == 0)
                {
                    try { DeleteObject(rgn); } catch { }
                }
            }
            catch { }
        }

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        /// <summary>改完 GWL_EXSTYLE 后让窗口管理器重新读样式（不移动、不改 Z 序、不激活）。</summary>
        public static void RefreshFrame(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try { SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020); } catch { }
        }
    }
}
