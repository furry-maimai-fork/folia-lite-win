// shell/native/OverlayWindow.cs
// 悬浮窗（透明模式）：无边框、置顶、铺满主屏，整页透明只画可视化舞台。
// WebView2 的透明底（DefaultBackgroundColor=Transparent）把页面透明像素交给宿主窗口，
// 宿主再靠洋红 TransparencyKey 把窗口底色抠掉并以 LWA_ALPHA 做 0.2..1 的整体透明度。
// 实测（WebView2 159）：半透明光晕/抗锯齿会直接与桌面混合，而不是叠在抠图色上；同时
// 被扣色的分层窗口整块鼠标穿透（见 RemoteWindow 的注释），这正好是悬浮窗要的行为。

using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace FoliaLite.Native
{
    public sealed class OverlayWindow : IDisposable
    {
        public const string Url = "https://folia.local/index.html?mode=overlay";
        public const double MinOpacity = 0.2;
        public const double MaxOpacity = 1.0;
        private const double DefaultOpacity = 0.8;

        private readonly CoreWebView2Environment environment;
        private readonly string appData;
        private readonly string webRoot;
        private readonly string shimPath;
        private readonly object nativeBridge;
        private readonly Action<string> log;
        private readonly OverlayForm form;
        private readonly WebView2 view;
        private readonly object gate = new object();

        private CoreWebView2 core;
        private Task<bool> readyTask;
        private volatile bool ready;
        private volatile bool disposed;
        private volatile bool wantVisible;
        private volatile bool clickThrough = true;
        private double opacity = DefaultOpacity;
        private bool allowClose;

        public OverlayWindow(CoreWebView2Environment environment, string appData, string webRoot,
            string shimPath, object nativeBridge, Action<string> log)
        {
            if (environment == null) throw new ArgumentNullException("environment");
            this.environment = environment;
            this.appData = appData;
            this.webRoot = webRoot;
            this.shimPath = shimPath;
            this.nativeBridge = nativeBridge;
            this.log = log ?? (message => { });

            form = new OverlayForm();
            form.Text = "Folia 悬浮窗";
            form.AutoScaleMode = AutoScaleMode.None;
            form.FormBorderStyle = FormBorderStyle.None;
            form.ShowInTaskbar = false;
            form.TopMost = true;
            form.StartPosition = FormStartPosition.Manual;
            form.MinimizeBox = false;
            form.MaximizeBox = false;
            form.ControlBox = false;
            form.BackColor = Color.Magenta;
            form.TransparencyKey = Color.Magenta;
            form.AllowTransparency = true;
            form.Bounds = Screen.PrimaryScreen.Bounds;
            form.Opacity = DefaultOpacity;
            form.FormClosing += OnFormClosing;
            form.HandleCreated += (sender, args) => ApplyClickThroughStyle();

            view = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Transparent, TabStop = false };
            form.Controls.Add(view);

            try { SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged; } catch { }
        }

        /// <summary>底层 WinForms 窗体；仅给宿主做生命周期/调试用，别手动改它的样式。</summary>
        public Form Form { get { return form; } }
        /// <summary>WebView2 就绪后才有值；可用来 OpenDevToolsWindow / ExecuteScriptAsync 做测试。</summary>
        public CoreWebView2 Core { get { return core; } }
        public bool Ready { get { return ready; } }
        public bool Visible { get { return !form.IsDisposed && form.Visible; } }
        public bool ClickThrough { get { return clickThrough; } }
        public double Opacity { get { return opacity; } }

        /// <summary>幂等：首次调用会（在屏幕外）显示窗体、初始化 WebView2 并导航；之后返回同一个结果。</summary>
        public Task<bool> EnsureReadyAsync() { return EnsureReadyAsync(true); }

        /// <param name="reveal">false 时只预热，不把窗口搬到屏幕上（之后 ShowWindow 再显示）。</param>
        public Task<bool> EnsureReadyAsync(bool reveal)
        {
            if (reveal) wantVisible = true;
            if (disposed || form.IsDisposed) return Task.FromResult(false);
            if (form.InvokeRequired)
            {
                var tcs = new TaskCompletionSource<bool>();
                try
                {
                    form.BeginInvoke((Action)(async () =>
                    {
                        try { tcs.TrySetResult(await EnsureReadyAsync(reveal)); }
                        catch (Exception error) { log("overlay: ensure failed: " + error.Message); tcs.TrySetResult(false); }
                    }));
                }
                catch (Exception error) { log("overlay: ensure dispatch failed: " + error.Message); tcs.TrySetResult(false); }
                return tcs.Task;
            }
            lock (gate)
            {
                if (ready) return Task.FromResult(true);
                if (readyTask == null) readyTask = InitializeAsync();
                return readyTask;
            }
        }

        private async Task<bool> InitializeAsync()
        {
            try
            {
                if (disposed) return false;
                // WebView2 需要一个真正 Show 过的 HWND 才会初始化；先在屏幕外显示，免得先闪一块。
                form.StartPosition = FormStartPosition.Manual;
                form.Bounds = new Rectangle(-32000, -32000, Screen.PrimaryScreen.Bounds.Width, Screen.PrimaryScreen.Bounds.Height);
                form.Show();
                ApplyClickThroughStyle();

                var navigated = new TaskCompletionSource<bool>();
                core = await FloatingWebViews.ConfigureAsync(view, environment, appData, webRoot, shimPath,
                    nativeBridge, log, InitScript, c =>
                    {
                        c.NavigationCompleted += (sender, args) =>
                        {
                            try { navigated.TrySetResult(args.IsSuccess); } catch { }
                        };
                    });
                if (disposed) return false;

                core.Navigate(Url);
                var finished = await Task.WhenAny(navigated.Task, Task.Delay(20000)) == navigated.Task;
                var ok = finished && navigated.Task.Result;
                if (!finished) log("overlay: navigation timed out");
                if (!ok) log("overlay: navigation failed (success=" + (finished && navigated.Task.Result) + ")");
                // 给 React 首帧一点时间；这段时间仍在屏幕外，所以换到屏幕上时不会先看到空白。
                await Task.Delay(400);
                if (disposed) return false;

                ready = true;
                if (wantVisible) Reveal();
                else try { form.Hide(); } catch { }
                log("overlay: ready navigation=" + ok);
                return true;
            }
            catch (Exception error)
            {
                log("overlay: init failed: " + error.Message);
                try { if (!form.IsDisposed) form.Hide(); } catch { }
                lock (gate) { readyTask = null; }
                return false;
            }
        }

        private void Reveal()
        {
            if (disposed || form.IsDisposed) return;
            try
            {
                var bounds = Screen.PrimaryScreen.Bounds;
                if (form.Bounds != bounds) form.Bounds = bounds;
                if (!form.Visible) form.Show();
                form.TopMost = true;
                ApplyClickThroughStyle();
                form.Invalidate();
            }
            catch (Exception error) { log("overlay: show failed: " + error.Message); }
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs args)
        {
            OnUi(() =>
            {
                if (disposed || !ready) return;
                if (visibleOrPending())
                {
                    form.Bounds = Screen.PrimaryScreen.Bounds;
                    ApplyClickThroughStyle();
                }
            });
        }

        private bool visibleOrPending() { return wantVisible || form.Visible; }

        private void ApplyClickThroughStyle()
        {
            if (form.IsDisposed) return;
            // 先同步给 CreateParams 用的字段：SetClickThrough 可能在窗口句柄创建前就被调到。
            form.ClickThrough = clickThrough;
            if (!form.IsHandleCreated) return;
            var hwnd = form.Handle;
            FloatingNative.SetExStyleBits(hwnd,
                clickThrough ? FloatingNative.WsExTransparent : 0,
                clickThrough ? 0 : FloatingNative.WsExTransparent);
            FloatingNative.RefreshFrame(hwnd);
        }

        /// <summary>
        /// 运行时切换鼠标穿透。注意：TransparencyKey 分层窗口在实测里整块都不接收鼠标，
        /// 所以关掉 WS_EX_TRANSPARENT 后点击仍会落到别的窗口；悬浮窗本身没有控件，默认就是 true。
        /// </summary>
        public void SetClickThrough(bool on)
        {
            clickThrough = on;
            OnUi(ApplyClickThroughStyle);
        }

        /// <summary>整体不透明度 0.2..1（Form.Opacity；与 TransparencyKey 共存时 WebView2 仍正常渲染）。</summary>
        public void SetOpacity(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) value = DefaultOpacity;
            value = Math.Max(MinOpacity, Math.Min(MaxOpacity, value));
            opacity = value;
            OnUi(() =>
            {
                if (form.IsDisposed) return;
                try { form.Opacity = value; } catch (Exception error) { log("overlay: opacity failed: " + error.Message); }
            });
        }

        /// <summary>从 NativeBridge.state() 的 JSON 里取 overlayOpacity；不碰显隐（由宿主调 Show/HideWindow）。</summary>
        public void ApplyState(string stateJson)
        {
            var state = Json.ParseObject(stateJson);
            if (state == null) return;
            if (state.ContainsKey("overlayOpacity")) SetOpacity(Json.Num(state, "overlayOpacity", opacity));
        }

        /// <summary>重新载入悬浮窗页面（模组/背景/布局大改后由宿主调用）。</summary>
        public void ReloadOverlay()
        {
            OnUi(() =>
            {
                if (disposed) return;
                try
                {
                    if (core != null) core.Reload();
                    else if (readyTask == null) { _ = EnsureReadyAsync(wantVisible); }
                }
                catch (Exception error) { log("overlay: reload failed: " + error.Message); }
            });
        }

        /// <summary>与主窗口 PostEval 等价的通道：垫片收到 {eval} 消息后在页面里 eval。</summary>
        public void PostEval(string code)
        {
            if (string.IsNullOrEmpty(code)) return;
            OnUi(() =>
            {
                try
                {
                    if (core != null && !disposed)
                        core.PostWebMessageAsJson(new JsonObjectBuilder().Str("eval", code).ToString());
                }
                catch { }
            });
        }

        /// <summary>显示悬浮窗；还没初始化就懒启动（异步完成后再显示）。</summary>
        public void ShowWindow()
        {
            if (disposed) return;
            wantVisible = true;
            OnUi(() =>
            {
                if (disposed) return;
                if (ready) { Reveal(); return; }
                if (readyTask == null) { _ = EnsureReadyAsync(true); }
                // 正在初始化时不用做别的：InitializeAsync 结束时看 wantVisible 决定是否 Reveal。
            });
        }

        public void HideWindow()
        {
            wantVisible = false;
            OnUi(() =>
            {
                if (form.IsDisposed) return;
                try { if (form.Visible) form.Hide(); } catch { }
            });
        }

        /// <summary>安全关闭 = 隐藏（窗口保留，之后还能 ShowWindow）。</summary>
        public void CloseSafely() { HideWindow(); }

        private void OnFormClosing(object sender, FormClosingEventArgs args)
        {
            if (allowClose || disposed) return;
            // Alt+F4 / 外部 Close 只当隐藏：重建 WebView2 太贵，状态也在页面里。
            args.Cancel = true;
            wantVisible = false;
            try { form.Hide(); } catch { }
        }

        private void OnUi(Action action)
        {
            try
            {
                if (form.IsDisposed || disposed) return;
                if (form.InvokeRequired) { form.BeginInvoke(action); return; }
                action();
            }
            catch (Exception error) { log("overlay: ui dispatch failed: " + error.Message); }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
            if (form.IsDisposed) return;
            if (form.InvokeRequired)
            {
                try { form.BeginInvoke((Action)DisposeCore); } catch { }
                return;
            }
            DisposeCore();
        }

        private void DisposeCore()
        {
            allowClose = true;
            try { if (!form.IsDisposed) form.Hide(); } catch { }
            try { view.Dispose(); } catch { }
            try { form.Dispose(); } catch { }
        }

        // 透明底：WebView2 的 DefaultBackgroundColor=Transparent 只会把页面透明像素交给宿主；
        // 页面自己再铺任何底色都会变成不透明，所以这里在首帧前强压 html/body/#root 透明。
        private const string InitScript = @"(function () {
  function add() {
    try {
      if (document.getElementById('folia-overlay-transparent')) return;
      var style = document.createElement('style');
      style.id = 'folia-overlay-transparent';
      style.textContent = 'html,body,#root{background:transparent!important;background-color:transparent!important}';
      (document.head || document.documentElement).appendChild(style);
      if (document.documentElement) document.documentElement.style.setProperty('background', 'transparent', 'important');
      if (document.body) document.body.style.setProperty('background', 'transparent', 'important');
    } catch (e) {}
  }
  add();
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', add);
})();";

        private sealed class OverlayForm : Form
        {
            public bool ClickThrough = true;

            protected override bool ShowWithoutActivation { get { return true; } }

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= (int)(FloatingNative.WsExToolWindow | FloatingNative.WsExNoActivate);
                    if (ClickThrough) cp.ExStyle |= (int)FloatingNative.WsExTransparent;
                    return cp;
                }
            }
        }
    }
}
