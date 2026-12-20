// shell/Program.cs
// Folia-Lite 的 Windows 外壳（原生版）：WebView2 窗口 + 进程内 C# 服务。
// 没有 Node、没有本地 HTTP 服务：页面从虚拟主机 https://folia.local 加载，
// window.FoliaNative 由 AddHostObjectToScript 暴露成同步对象。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using FoliaLite.Native;

namespace FoliaLite
{
    internal static class Program
    {
        internal const string AppVersion = "0.0.7";

        [STAThread]
        private static void Main(string[] args)
        {
            System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12;
            if (args != null && args.Any(arg => arg == "--selftest"))
            {
                FoliaLite.Native.SelfTest.Run();
                return;
            }
            using (var mutex = new Mutex(true, "FoliaLiteWin_SingleInstance", out var created))
            {
                if (!created)
                {
                    MessageBox.Show("Folia-Lite 已经在运行。", "Folia-Lite", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                string dataDir = null;
                for (var index = 0; index < args.Length - 1; index += 1)
                {
                    if (args[index] == "--data") dataDir = args[index + 1];
                }
                Application.Run(new MainForm(dataDir));
            }
        }
    }

    internal sealed class MainForm : Form
    {
        private static readonly Color Background = Color.FromArgb(11, 11, 15);
        // 上游「播放页透明背景」：用几乎不会出现在界面里的色键把透明像素抠成桌面。
        private static readonly Color TransparentKey = Color.FromArgb(1, 2, 3);
        private static readonly string[] LocalPrefixes = { "user", "font", "video", "spectrum", "mods", "__cover" };

        private readonly string appRoot;
        private readonly string appData;
        private readonly string webRoot;
        private readonly string shimPath;
        private readonly string iconPath;

        private WebView2 webView;
        private MediaService media;
        private LyricsManager lyrics;
        private LanService lan;
        private PlayerCapClient playerCap;
        private PlayerCapRunner playerCapRunner;
        private NativeBridge bridge;
        private System.Threading.Timer tickTimer;
        private Settings settings;
        private CoreWebView2Environment webEnvironment;
        private WallpaperHost wallpaperHost;
        private OverlayWindow overlayWindow;
        private RemoteWindow remoteWindow;
        private TrayController trayController;
        private bool allowExit;
        private bool wallpaperMode;
        private bool desktopUiInitialized;
        private bool trayHintShownThisRun;
        private bool mainClickThrough;
        private bool clickThroughHotspot;
        private System.Windows.Forms.Timer clickThroughTimer;
        private bool fullscreenMode;
        private bool transparentBackground;
        private Rectangle fullscreenBounds;
        private FormWindowState fullscreenRestoreState;
        private bool fullscreenRestoreTopMost;

        public MainForm(string dataDir = null)
        {
            appRoot = AppDomain.CurrentDomain.BaseDirectory;
            var dataOverride = string.IsNullOrEmpty(dataDir) ? Environment.GetEnvironmentVariable("FOLIA_DATA") : dataDir;
            appData = string.IsNullOrEmpty(dataOverride)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Folia-Lite-Win")
                : dataOverride;
            webRoot = Path.Combine(appRoot, "webdist");
            shimPath = Path.Combine(appRoot, "shim.js");
            Directory.CreateDirectory(appData);

            Text = "Folia-Lite";
            BackColor = Background;
            AllowTransparency = true;
            TransparencyKey = TransparentKey;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(460, 920);
            MinimumSize = new Size(380, 640);
            iconPath = Path.Combine(appRoot, "app.ico");
            if (File.Exists(iconPath))
            {
                try { Icon = new Icon(iconPath); } catch { }
            }

            Load += async (sender, args) => await StartAsync();
            FormClosing += OnFormClosing;
        }

        private void StopServices()
        {
            try { clickThroughTimer?.Stop(); } catch { }
            try { clickThroughTimer?.Dispose(); } catch { }
            clickThroughTimer = null;
            try { wallpaperHost?.Dispose(); } catch { }
            wallpaperHost = null;
            try { trayController?.Dispose(); } catch { }
            trayController = null;
            try { overlayWindow?.Dispose(); } catch { }
            overlayWindow = null;
            try { remoteWindow?.Dispose(); } catch { }
            remoteWindow = null;
            wallpaperMode = false;
            tickTimer?.Dispose();
            tickTimer = null;
            try { lan?.Dispose(); } catch { }
            lan = null;
            try { playerCap?.Dispose(); } catch { }
            playerCap = null;
            try { playerCapRunner?.Dispose(); } catch { }
            playerCapRunner = null;
            try { media?.Dispose(); } catch { }
            media = null;
        }

        private async System.Threading.Tasks.Task StartAsync()
        {
            if (!Directory.Exists(webRoot))
            {
                MessageBox.Show("找不到 webdist 目录，请重新安装。\n" + webRoot, "Folia-Lite", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
                return;
            }
            if (!File.Exists(shimPath))
            {
                MessageBox.Show("找不到 shim.js，请重新安装。\n" + shimPath, "Folia-Lite", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
                return;
            }

            settings = new Settings(appData);
            lyrics = new LyricsManager(Path.Combine(appData, "lyrics"), () => settings.Int("lyricOffsetMs"));
            var files = new LocalFiles(appData);
            var mods = new Mods(appData, settings);
            var ai = new Ai(settings);
            var fileManager = new FileManager(appData, mods);
            var aiCloud = new AiCloud(settings, appData, userAgent: "Folia-Lite-Win/" + Program.AppVersion);
            var updateChecker = new UpdateChecker(settings, Program.AppVersion);
            playerCap = new PlayerCapClient(settings, appData, Log);
            var sodaTransport = new SodaTransport(Log);
            var neteaseTransport = new NetEaseTransport(Log);
            var cdpTransport = new PlayerCdpTransport(Log);
            media = new MediaService(playerCap, sodaTransport, neteaseTransport, cdpTransport, Log);
            lan = new LanService(settings, media, lyrics, Log, Program.AppVersion);
            playerCapRunner = new PlayerCapRunner(appRoot, settings, Log, () => this);
            playerCapRunner.EnsureStarted();
            bridge = new NativeBridge(settings, media, lyrics, files, mods, ai,
                code => PostEval(code), () => RequestExit(), () => this,
                fileManager, aiCloud, updateChecker, lan, playerCap, sodaTransport, neteaseTransport, cdpTransport);
            bridge.PlayerCapRunnerStatusProvider = () => playerCapRunner != null ? playerCapRunner.LastResult : "";
            playerCap.SpectrumFrame = payload => bridge.PushSpectrum(payload);

            media.Start();
            try { lan.Start(); } catch (Exception error) { Log("lan start failed: " + error.Message); }
            playerCap.Start();
            tickTimer = new System.Threading.Timer(state => { try { bridge.Tick(); } catch { } }, null, 0, 500);

            webView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Background };
            Controls.Add(webView);

            try
            {
                webEnvironment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(appData, "webview2"));
                await webView.EnsureCoreWebView2Async(webEnvironment);
            }
            catch (Exception error)
            {
                Log("webview2 init failed: " + error);
                MessageBox.Show("WebView2 初始化失败：" + error.Message, "Folia-Lite", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
                return;
            }

            var core = webView.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
            core.Settings.AreDevToolsEnabled = true;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;

            core.SetVirtualHostNameToFolderMapping("folia.local", webRoot, CoreWebView2HostResourceAccessKind.DenyCors);
            core.AddHostObjectToScript("FoliaNative", bridge);
            foreach (var prefix in LocalPrefixes)
            {
                core.AddWebResourceRequestedFilter("https://folia.local/" + prefix + "/*", CoreWebView2WebResourceContext.All);
            }
            core.WebResourceRequested += OnWebResourceRequested;

            core.NavigationStarting += (sender, args) =>
            {
                if (!args.Uri.StartsWith("https://folia.local/", StringComparison.OrdinalIgnoreCase))
                {
                    args.Cancel = true;
                    OpenExternal(args.Uri);
                }
            };
            core.NewWindowRequested += (sender, args) =>
            {
                args.Handled = true;
                OpenExternal(args.Uri);
            };
            core.ProcessFailed += (sender, args) => Log("webview process failed: " + args.ProcessFailedKind);

            var shim = File.ReadAllText(shimPath);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(shim);
            core.Navigate("https://folia.local/index.html");
            try { InitializeDesktopUi(); } catch (Exception error) { Log("desktop ui init failed: " + error); }
            Log("started");
        }

        private void PostEval(string code)
        {
            if (string.IsNullOrEmpty(code)) return;
            try
            {
                BeginInvoke((Action)(() =>
                {
                    var message = new JsonObjectBuilder().Str("eval", code).ToString();
                    try { webView?.CoreWebView2?.PostWebMessageAsJson(message); } catch { }
                    try { overlayWindow?.PostEval(code); } catch { }
                    try { remoteWindow?.PostEval(code); } catch { }
                }));
            }
            catch { }
        }

        private void OnWebResourceRequested(object sender, CoreWebView2WebResourceRequestedEventArgs args)
        {
            try
            {
                var uri = new Uri(args.Request.Uri);
                var path = uri.AbsolutePath.TrimStart('/');
                var prefix = path.Split('/')[0];
                string file = null;
                switch (prefix)
                {
                    case "user": file = Path.Combine(appData, "user", path.Substring("user/".Length)); break;
                    case "font": file = Path.Combine(appData, "font", path.Substring("font/".Length)); break;
                    case "video": file = Path.Combine(appData, "video", path.Substring("video/".Length)); break;
                    case "spectrum": file = Path.Combine(appData, "spectrum", path.Substring("spectrum/".Length)); break;
                    case "mods": file = Path.Combine(appData, "mods", path.Substring("mods/".Length)); break;
                    case "__cover":
                    {
                        var key = path.Substring("__cover/".Length);
                        var safeKey = new string(key.Where(ch => (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')).ToArray());
                        file = Path.Combine(appData, "covers", safeKey + ".img");
                        break;
                    }
                }
                if (file == null) return;
                file = Path.GetFullPath(file);
                if (!File.Exists(file))
                {
                    args.Response = webView.CoreWebView2.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
                    return;
                }
                var bytes = File.ReadAllBytes(file);
                var stream = new MemoryStream(bytes);
                var mime = prefix == "__cover" ? SniffImage(bytes) : LocalFiles.MimeOf(file);
                var headers = "Content-Type: " + mime + "\r\nCache-Control: no-cache\r\nAccess-Control-Allow-Origin: *\r\n";
                args.Response = webView.CoreWebView2.Environment.CreateWebResourceResponse(stream, 200, "OK", headers);
            }
            catch (Exception error)
            {
                Log("resource failed: " + error.Message);
            }
        }

        private static string SniffImage(byte[] bytes)
        {
            if (bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50) return "image/png";
            if (bytes.Length > 8 && bytes[0] == 0x52 && bytes[1] == 0x49) return "image/webp";
            if (bytes.Length > 8 && bytes[0] == 0x47 && bytes[1] == 0x49) return "image/gif";
            return "image/jpeg";
        }

        private void OpenExternal(string uri)
        {
            try
            {
                if (uri.StartsWith("http://") || uri.StartsWith("https://"))
                {
                    Process.Start(new ProcessStartInfo { FileName = uri, UseShellExecute = true });
                }
            }
            catch { }
        }

        private void Log(string message)
        {
            try
            {
                var dir = Path.Combine(appData, "logs");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "shell.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // 某些受限启动环境不能写 AppData：退到系统临时目录，便于排查首次启动问题。
                try
                {
                    var alt = Path.Combine(Path.GetTempPath(), "Folia-Lite-Win");
                    Directory.CreateDirectory(alt);
                    File.AppendAllText(Path.Combine(alt, "shell.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine, Encoding.UTF8);
                }
                catch { }
            }
        }

        private void RunOnUi(Action action)
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                if (InvokeRequired) { BeginInvoke(action); return; }
                action();
            }
            catch (Exception error) { Log("ui action failed: " + error.Message); }
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (!allowExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                if (wallpaperMode)
                {
                    try { trayController?.ShowBalloon("壁纸模式运行中。可用托盘菜单显示主界面（会退出壁纸模式）或退出。", "Folia-Lite"); } catch { }
                    return;
                }
                HideToTray();
                return;
            }
            try { wallpaperHost?.Dispose(); } catch { }
            wallpaperHost = null;
            StopServices();
        }

        private void HideToTray()
        {
            try { Hide(); } catch { }
            if (wallpaperMode) { try { wallpaperHost?.RepaintDesktop(); } catch { } }
            if (!trayHintShownThisRun && trayController != null)
            {
                trayHintShownThisRun = true;
                try { trayController.ShowBalloon("Folia-Lite 仍在后台运行。右键托盘图标可打开妙控窗、悬浮窗、壁纸模式或退出。", "Folia-Lite"); } catch { }
            }
        }

        private void RequestExit()
        {
            try
            {
                if (InvokeRequired) { BeginInvoke((Action)RequestExit); return; }
                if (IsDisposed) return;
                allowExit = true;
                Close();
            }
            catch { try { allowExit = true; Close(); } catch { } }
        }

        private void ShowMainWindow()
        {
            if (wallpaperMode) ApplyWallpaper(false);
            try
            {
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Show();
                Activate();
                BringToFront();
            }
            catch { }
        }

        private void InitializeDesktopUi()
        {
            if (desktopUiInitialized) return;
            desktopUiInitialized = true;

            bridge.RemoteWindowRequested = enabled => RunOnUi(() => ApplyRemote(enabled));
            bridge.RemoteWindowRefreshRequested = () => RunOnUi(RefreshRemoteFromState);
            bridge.RemoteWindowLockRequested = locked => RunOnUi(() => ApplyRemoteLocked(locked));
            bridge.RemoteWindowDragBlockedRequested = blocked => RunOnUi(() => { try { remoteWindow?.SetDragBlocked(blocked); } catch { } });
            bridge.RemoteWindowCloseRequested = () => RunOnUi(() => { try { remoteWindow?.HideWindow(); } catch { } trayController?.Refresh(); });
            bridge.WallpaperModeRequested = enabled => RunOnUi(() => ApplyWallpaper(enabled));
            bridge.WallpaperModeProvider = () => wallpaperMode;
            bridge.TransparentBackgroundRequested = enabled => RunOnUi(() => ApplyTransparentBackground(enabled));

            // Upstream-style main-window chrome.
            bridge.MinimizeWindowRequested = () => RunOnUi(MinimizeMainWindow);
            bridge.ToggleMaximizeRequested = () => RunOnUi(ToggleMaximizeMainWindow);
            bridge.ToggleFullscreenRequested = () => RunOnUi(ToggleFullscreenMainWindow);
            bridge.CloseWindowRequested = () => RunOnUi(() => { try { Close(); } catch { } });
            bridge.OpenRemoteControlRequested = () => RunOnUi(() => ApplyRemote(!settings.Flag("remoteWindowEnabled", false)));
            bridge.BeginWindowDragRequested = BeginMainWindowDrag;
            bridge.MainWindowClickThroughRequested = enabled => RunOnUi(() => SetMainWindowClickThrough(enabled));
            bridge.WindowChromeStateProvider = GetWindowChromeState;

            InitializeTray();
            if (settings.Flag("remoteWindowEnabled", false)) ApplyRemote(true);
            // 旧版自建的全屏悬浮窗已被上游「播放页透明背景」取代，清掉遗留开关，不再建第二个窗口。
            if (settings.Flag("overlayEnabled", false)) settings.SetFlag("overlayEnabled", false);
            if (settings.Flag("wallpaperEnabled", false)) ApplyWallpaper(true);
            if (settings.Flag("transparentPlayerBackground", false)) ApplyTransparentBackground(true);
        }

        private void InitializeTray()
        {
            if (trayController != null) return;
            trayController = new TrayController(new TrayContext
            {
                Owner = this,
                AppName = "Folia-Lite",
                IconPath = iconPath,
                Log = Log,
                ShowMain = ShowMainWindow,
                Exit = RequestExit,
                ToggleRemote = () => ApplyRemote(!settings.Flag("remoteWindowEnabled", false)),
                GetRemoteVisible = () => { try { return remoteWindow != null && remoteWindow.Visible; } catch { return false; } },
                GetRemoteLocked = () => settings.Flag("remoteWindowLocked", false),
                UnlockRemote = () => ApplyRemoteLocked(false),
                ToggleMainClickThrough = () => SetMainWindowClickThrough(!mainClickThrough),
                GetMainClickThrough = () => mainClickThrough,
                ToggleMainTopMost = () => SetMainWindowTopMost(!TopMost),
                GetMainTopMost = () => { try { return TopMost; } catch { return false; } },
                ToggleWallpaper = () => ApplyWallpaper(!wallpaperMode),
                GetWallpaperEnabled = () => wallpaperMode,
                ToggleTransparentBackground = () => ApplyTransparentBackground(!transparentBackground),
                GetTransparentBackground = () => transparentBackground,
            });
            try { trayController.Refresh(); } catch { }
        }

        private void ApplyRemote(bool enabled)
        {
            settings.SetFlag("remoteWindowEnabled", enabled);
            try
            {
                if (enabled)
                {
                    if (remoteWindow == null)
                        remoteWindow = new RemoteWindow(webEnvironment, appData, webRoot, shimPath, bridge, Log);
                    remoteWindow.ApplyState(bridge.state());
                    remoteWindow.SetLocked(settings.Flag("remoteWindowLocked", false));
                    remoteWindow.ShowWindow();
                }
                else
                {
                    remoteWindow?.HideWindow();
                }
            }
            catch (Exception error) { Log("remote toggle failed: " + error.Message); }
            try { trayController?.Refresh(); } catch { }
        }

        private void ApplyRemoteLocked(bool locked)
        {
            settings.SetFlag("remoteWindowLocked", locked);
            try { remoteWindow?.SetLocked(locked); } catch { }
            try { trayController?.Refresh(); } catch { }
        }

        private void RefreshRemoteFromState()
        {
            try { if (remoteWindow != null) remoteWindow.ApplyState(bridge.state()); } catch { }
        }

        private void ApplyOverlay(bool enabled, bool allApps, double opacity, bool persist)
        {
            if (persist)
            {
                settings.SetFlag("overlayEnabled", enabled);
                settings.SetFlag("overlayAllApps", allApps);
                if (!double.IsNaN(opacity) && !double.IsInfinity(opacity))
                    settings.SetDouble("overlayOpacity", Math.Min(1, Math.Max(0.1, opacity)));
            }
            try
            {
                if (enabled)
                {
                    if (overlayWindow == null)
                        overlayWindow = new OverlayWindow(webEnvironment, appData, webRoot, shimPath, bridge, Log);
                    var value = opacity;
                    if (double.IsNaN(value) || double.IsInfinity(value)) value = settings.Double("overlayOpacity", 0.8);
                    overlayWindow.SetOpacity(value);
                    overlayWindow.SetClickThrough(settings.Flag("overlayClickThrough", true));
                    overlayWindow.ApplyState(bridge.state());
                    overlayWindow.ShowWindow();
                }
                else overlayWindow?.HideWindow();
            }
            catch (Exception error) { Log("overlay toggle failed: " + error.Message); }
            try { trayController?.Refresh(); } catch { }
        }

        // 上游「播放页透明背景」：主窗口用色键透明（不另开窗口）。WebView2 的透明底让页面透明像素
        // 露出窗体色键，Windows 的分层窗口会把这些像素抠掉并让鼠标穿透；不透明的页面内容仍可点。
        // 开启时按上游语义解除「点击穿透锁定」，避免透明之后整窗被锁住。
        private void ApplyTransparentBackground(bool enabled)
        {
            try
            {
                if (enabled && mainClickThrough) SetMainWindowClickThrough(false);
                settings.SetFlag("transparentPlayerBackground", enabled);
                transparentBackground = enabled;
                if (webView != null && !webView.IsDisposed)
                {
                    webView.DefaultBackgroundColor = enabled ? Color.Transparent : Background;
                }
                BackColor = enabled ? TransparentKey : Background;
                ApplyMainWindowClickThroughStyle();
                Invalidate(true);
                Log("transparent background: " + (enabled ? "on" : "off"));
            }
            catch (Exception error) { Log("transparent background failed: " + error.Message); }
            try { trayController?.Refresh(); } catch { }
        }

        private void ApplyWallpaper(bool enabled)
        {
            if (enabled == wallpaperMode)
            {
                settings.SetFlag("wallpaperEnabled", enabled);
                try { trayController?.Refresh(); } catch { }
                return;
            }
            if (enabled)
            {
                try
                {
                    if (wallpaperHost == null) wallpaperHost = new WallpaperHost();
                    var ok = wallpaperHost.Attach(this);
                    if (!ok)
                    {
                        Log("wallpaper attach failed: " + wallpaperHost.LastError);
                        settings.SetFlag("wallpaperEnabled", false);
                        try { trayController?.ShowBalloon("壁纸模式启用失败：" + (wallpaperHost.LastError ?? "未知错误"), "Folia-Lite", ToolTipIcon.Warning); } catch { }
                        try { trayController?.Refresh(); } catch { }
                        return;
                    }
                    wallpaperMode = true;
                    settings.SetFlag("wallpaperEnabled", true);
                    try { trayController?.ShowBalloon("壁纸模式已开启。用托盘菜单「显示主界面」或「退出」结束壁纸模式。", "Folia-Lite"); } catch { }
                }
                catch (Exception error)
                {
                    Log("wallpaper enable failed: " + error.Message);
                    wallpaperMode = false;
                    settings.SetFlag("wallpaperEnabled", false);
                    try { trayController?.Refresh(); } catch { }
                }
            }
            else
            {
                try { wallpaperHost?.Detach(this); } catch (Exception error) { Log("wallpaper detach failed: " + error.Message); }
                wallpaperMode = false;
                settings.SetFlag("wallpaperEnabled", false);
                try { Show(); Activate(); } catch { }
                try { trayController?.Refresh(); } catch { }
            }
        }

        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        private void MinimizeMainWindow()
        {
            try { WindowState = FormWindowState.Minimized; } catch { }
        }

        private void ToggleMaximizeMainWindow()
        {
            try
            {
                if (fullscreenMode) { ToggleFullscreenMainWindow(); return; }
                if (WindowState == FormWindowState.Maximized) { WindowState = FormWindowState.Normal; }
                else
                {
                    // Borderless windows would otherwise cover the taskbar when maximized.
                    MaximizedBounds = Screen.FromControl(this).WorkingArea;
                    WindowState = FormWindowState.Maximized;
                }
            }
            catch (Exception error) { Log("toggle maximize failed: " + error.Message); }
        }

        private void ToggleFullscreenMainWindow()
        {
            try
            {
                if (!fullscreenMode)
                {
                    fullscreenBounds = Bounds;
                    fullscreenRestoreState = WindowState;
                    fullscreenRestoreTopMost = TopMost;
                    if (WindowState == FormWindowState.Maximized) WindowState = FormWindowState.Normal;
                    fullscreenMode = true;
                    TopMost = true;
                    Bounds = Screen.FromControl(this).Bounds;
                }
                else
                {
                    fullscreenMode = false;
                    TopMost = fullscreenRestoreTopMost;
                    if (fullscreenRestoreState == FormWindowState.Maximized)
                    {
                        MaximizedBounds = Screen.FromControl(this).WorkingArea;
                        WindowState = FormWindowState.Maximized;
                    }
                    else
                    {
                        WindowState = FormWindowState.Normal;
                        Bounds = fullscreenBounds;
                    }
                }
            }
            catch (Exception error) { Log("toggle fullscreen failed: " + error.Message); }
        }

        private void BeginMainWindowDrag()
        {
            try
            {
                if (InvokeRequired) { Invoke((Action)BeginMainWindowDrag); return; }
                ReleaseCapture();
                SendMessage(Handle, 0xA1, (IntPtr)0x2, IntPtr.Zero); // WM_NCLBUTTONDOWN / HTCAPTION
            }
            catch (Exception error) { Log("begin window drag failed: " + error.Message); }
        }

        private void SetMainWindowClickThrough(bool enabled)
        {
            if (enabled) SetMainWindowTopMost(true);
            mainClickThrough = enabled;
            clickThroughHotspot = false;
            if (enabled)
            {
                if (clickThroughTimer == null)
                {
                    clickThroughTimer = new System.Windows.Forms.Timer { Interval = 80 };
                    clickThroughTimer.Tick += (sender, args) => PollMainClickThroughHotspot();
                }
                clickThroughTimer.Start();
            }
            else
            {
                try { clickThroughTimer?.Stop(); } catch { }
            }
            ApplyMainWindowClickThroughStyle();
            try { trayController?.Refresh(); } catch { }
        }

        private void SetMainWindowTopMost(bool enabled)
        {
            try
            {
                TopMost = enabled;
                if (enabled)
                {
                    try { BringToFront(); } catch { }
                }
            }
            catch (Exception error) { Log("set topmost failed: " + error.Message); }
            try { trayController?.Refresh(); } catch { }
        }

        private void PollMainClickThroughHotspot()
        {
            if (!mainClickThrough) return;
            try
            {
                var p = PointToClient(Cursor.Position);
                // 与上游 clickThroughUnlockHotspot 同一块区域（含全屏按钮时的 206px 宽、40px 高）。
                bool inside = p.X >= Width - 382 && p.X <= Width - 176 && p.Y >= 4 && p.Y <= 44;
                if (inside != clickThroughHotspot)
                {
                    clickThroughHotspot = inside;
                    ApplyMainWindowClickThroughStyle();
                }
            }
            catch { }
        }

        private void ApplyMainWindowClickThroughStyle()
        {
            if (!IsHandleCreated) return;
            try
            {
                long ex = GetWindowLongPtr(Handle, -20).ToInt64();
                // TransparencyKey 的色键透明永远需要 WS_EX_LAYERED；只有锁定穿透时才加
                // WS_EX_TRANSPARENT。透明像素仍由色键负责鼠标穿透，可见内容照常可点。
                ex |= 0x80000L; // WS_EX_LAYERED
                if (mainClickThrough && !clickThroughHotspot) ex |= 0x20L; // WS_EX_TRANSPARENT
                else ex &= ~0x20L;
                SetWindowLongPtr(Handle, -20, new IntPtr(ex));
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x37); // NOMOVE|NOSIZE|NOZORDER|NOACTIVATE|FRAMECHANGED
            }
            catch (Exception error) { Log("click-through style failed: " + error.Message); }
        }

        private string GetWindowChromeState()
        {
            return new JsonObjectBuilder()
                .Bool("maximized", WindowState == FormWindowState.Maximized)
                .Bool("fullscreen", fullscreenMode)
                .Bool("clickThrough", mainClickThrough)
                .Bool("hotspot", clickThroughHotspot)
                .Bool("topMost", TopMost)
                .Bool("transparent", transparentBackground)
                .ToString();
        }

        protected override void WndProc(ref Message m)
        {
            try
            {
                // Borderless main window: restore resize grips at the edges/corners. The top 6px is the
                // resize grip; the JS titlebar drag zone handles the rest (WM_NCLBUTTONDOWN/HTCAPTION).
                if (m.Msg == 0x0084 && WindowState == FormWindowState.Normal && !fullscreenMode)
                {
                    base.WndProc(ref m);
                    if ((int)m.Result == 1) // HTCLIENT
                    {
                        long lp = m.LParam.ToInt64();
                        int x = unchecked((short)(lp & 0xFFFF));
                        int y = unchecked((short)((lp >> 16) & 0xFFFF));
                        var p = PointToClient(new Point(x, y));
                        const int b = 6;
                        bool left = p.X < b, right = p.X >= ClientSize.Width - b, top = p.Y < b, bottom = p.Y >= ClientSize.Height - b;
                        if (left && top) m.Result = (IntPtr)13;       // HTTOPLEFT
                        else if (right && top) m.Result = (IntPtr)14;  // HTTOPRIGHT
                        else if (left && bottom) m.Result = (IntPtr)16; // HTBOTTOMLEFT
                        else if (right && bottom) m.Result = (IntPtr)17; // HTBOTTOMRIGHT
                        else if (left) m.Result = (IntPtr)10;         // HTLEFT
                        else if (right) m.Result = (IntPtr)11;        // HTRIGHT
                        else if (top) m.Result = (IntPtr)12;          // HTTOP
                        else if (bottom) m.Result = (IntPtr)15;       // HTBOTTOM
                    }
                    return;
                }
            }
            catch { }
            base.WndProc(ref m);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.R))
            {
                webView?.CoreWebView2?.Reload();
                return true;
            }
            if (keyData == Keys.F12)
            {
                webView?.CoreWebView2?.OpenDevToolsWindow();
                return true;
            }
            if (keyData == Keys.F11)
            {
                ToggleFullscreenMainWindow();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }
}
