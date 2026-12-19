// shell/native/RemoteWindow.cs
// 妙控窗：无边框、置顶、不在任务栏；594x176 设计画布按 scale 缩放。
//
// 透明与可点击的取舍（实测 WebView2 159 / SDK 1.0.4370.26）：
//  • TransparencyKey 分层窗口会把整块窗口变成鼠标穿透（连页面上的按钮也点不到），只适合悬浮窗。
//  • 这里改用「窗口区域（SetWindowRgn 圆角矩形）+ WebView2 透明底」：卡片圆角外被窗口区域裁掉，
//    桌面直接露出来，区域内点击照常进页面。未锁定时窗口不 layered；锁定时加上
//    WS_EX_LAYERED|WS_EX_TRANSPARENT + LWA_ALPHA=255，内容照常渲染且整块鼠标穿透。
//  • 卡片在「使用中」只有右边 420px（左边 174px 是收起的封面），空闲 sleeve 才展开到 594px；
//    窗口区域跟着页面 .remote-window[data-sleeve] 切换（由本文件注入的脚本 postMessage 报告）。
//    从 420 展开到 594 时如果光标还落在左侧区域，先不展开（否则区域在光标下长出来会触发
//    mouseenter → 收回 → 再展开的来回抖）；等光标离开整窗再展开。

using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace FoliaLite.Native
{
    public sealed class RemoteWindow : IDisposable
    {
        public const string Url = "https://folia.local/index.html?page=remote";
        public const double DesignWidth = 594;
        public const double DesignHeight = 176;
        private const double CardLeft = 174;        // 收起封面时使用中卡片的左边界（设计坐标）
        private const double CornerRadius = 18;
        private const double MinScale = 0.4;
        private const double MaxScale = 2.5;
        private const double DefaultScale = 1.0;
        private const int ScreenMargin = 20;
        private static readonly Color DefaultBackColor = Color.FromArgb(15, 15, 18);

        private readonly CoreWebView2Environment environment;
        private readonly string appData;
        private readonly string webRoot;
        private readonly string shimPath;
        private readonly object nativeBridge;
        private readonly Action<string> log;
        private readonly RemoteForm form;
        private readonly WebView2 view;
        private readonly object gate = new object();
        private readonly Timer regionTimer = new Timer();

        private CoreWebView2 core;
        private Task<bool> readyTask;
        private TaskCompletionSource<bool> pageReadySignal;
        private volatile bool ready;
        private volatile bool disposed;
        private volatile bool wantVisible;
        private volatile bool locked;
        private volatile bool sleeve = true;
        private volatile bool offscreen;
        private volatile bool dragBlocked;
        private bool regionFull = true;
        private bool allowClose;
        private bool dragFallbackEnabled = true;
        private double scale = DefaultScale;
        private double opacity = 0.95;
        private Point homeLocation;

        public RemoteWindow(CoreWebView2Environment environment, string appData, string webRoot,
            string shimPath, object nativeBridge, Action<string> log)
        {
            if (environment == null) throw new ArgumentNullException("environment");
            this.environment = environment;
            this.appData = appData;
            this.webRoot = webRoot;
            this.shimPath = shimPath;
            this.nativeBridge = nativeBridge;
            this.log = log ?? (message => { });

            form = new RemoteForm();
            form.Text = "Folia 妙控窗";
            form.AutoScaleMode = AutoScaleMode.None;
            form.FormBorderStyle = FormBorderStyle.None;
            form.ShowInTaskbar = false;
            form.TopMost = true;
            form.StartPosition = FormStartPosition.Manual;
            form.MinimizeBox = false;
            form.MaximizeBox = false;
            form.ControlBox = false;
            // 卡片圆角外由窗口区域裁掉，这里只是圆角边缘/动画期间露出的底色，取卡片底色的深色。
            form.BackColor = DefaultBackColor;
            form.ClientSize = new Size((int)DesignWidth, (int)DesignHeight);
            form.FormClosing += OnFormClosing;
            form.HandleCreated += (sender, args) => { ApplyLockStyle(); ApplyRegion(); };
            form.Resize += (sender, args) => { if (!form.IsDisposed) ApplyRegion(); };

            view = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Transparent, TabStop = false };
            form.Controls.Add(view);

            regionTimer.Interval = 120;
            regionTimer.Tick += (sender, args) => OnRegionTimer();

            PlaceDefault();
            try { SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged; } catch { }
        }

        /// <summary>底层 WinForms 窗体；仅给宿主做生命周期/调试用。</summary>
        public Form Form { get { return form; } }
        public CoreWebView2 Core { get { return core; } }
        public bool Ready { get { return ready; } }
        public bool Visible { get { return !form.IsDisposed && form.Visible; } }
        public bool Locked { get { return locked; } }
        /// <summary>锁定 = 鼠标穿透（WS_EX_LAYERED|WS_EX_TRANSPARENT）。托盘解锁用。</summary>
        public bool ClickThrough { get { return locked; } }
        public double Scale { get { return scale; } }
        /// <summary>默认开启：本窗口自己处理页面 postMessage 的拖动（不依赖外层注入脚本）。</summary>
        public bool DragFallbackEnabled
        {
            get { return dragFallbackEnabled; }
            set { dragFallbackEnabled = value; }
        }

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
                        catch (Exception error) { log("remote: ensure failed: " + error.Message); tcs.TrySetResult(false); }
                    }));
                }
                catch (Exception error) { log("remote: ensure dispatch failed: " + error.Message); tcs.TrySetResult(false); }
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
                // WebView2 需要真正 Show 过的 HWND；先放到屏幕外，页面画好再搬回来。
                offscreen = true;
                regionFull = true;
                sleeve = true;
                regionTimer.Stop();
                form.Location = new Point(-32000, -32000);
                form.Show();
                ApplyLockStyle();
                ApplyRegion();

                var navigated = new TaskCompletionSource<bool>();
                pageReadySignal = new TaskCompletionSource<bool>();
                core = await FloatingWebViews.ConfigureAsync(view, environment, appData, webRoot, shimPath,
                    nativeBridge, log, InitScript, c =>
                    {
                        c.WebMessageReceived += OnWebMessage;
                        c.NavigationCompleted += (sender, args) =>
                        {
                            try { navigated.TrySetResult(args.IsSuccess); } catch { }
                        };
                    });
                if (disposed) return false;

                core.Navigate(Url);
                var navDone = await Task.WhenAny(navigated.Task, Task.Delay(20000)) == navigated.Task;
                var ok = navDone && navigated.Task.Result;
                if (!navDone) log("remote: navigation timed out");
                if (!ok) log("remote: navigation failed (success=" + (navDone && navigated.Task.Result) + ")");
                if (ok)
                {
                    // 页面脚本画完第一帧会 post ready；最多再等 1.2s。
                    await Task.WhenAny(pageReadySignal.Task, Task.Delay(1200));
                    await Task.Delay(220);
                }
                if (disposed) return false;

                ready = true;
                offscreen = false;
                form.Location = homeLocation;
                if (wantVisible) Reveal();
                else try { form.Hide(); } catch { }
                log("remote: ready navigation=" + ok);
                return true;
            }
            catch (Exception error)
            {
                log("remote: init failed: " + error.Message);
                offscreen = false;
                try { if (!form.IsDisposed) form.Hide(); } catch { }
                lock (gate) { readyTask = null; }
                return false;
            }
        }

        private void Reveal()
        {
            if (disposed || form.IsDisposed || offscreen) return;
            try
            {
                form.Location = homeLocation;
                if (!form.Visible) form.Show();
                form.TopMost = true;
                ApplyLockStyle();
                ApplyRegion();
                if (sleeve && !regionFull && !IsCursorInsideWindow()) SetRegionFull(true);
                form.Invalidate();
            }
            catch (Exception error) { log("remote: show failed: " + error.Message); }
        }

        // ---- 窗口区域：sleeve 时铺满 594，使用中只留右边 420 的圆角卡片 ----

        private void ApplyRegion()
        {
            if (form.IsDisposed || !form.IsHandleCreated) return;
            int w = form.ClientSize.Width, h = form.ClientSize.Height;
            if (w <= 0 || h <= 0) return;
            int left = regionFull ? 0 : (int)Math.Round(w * (CardLeft / DesignWidth));
            int radius = (int)Math.Round(h * (CornerRadius / DesignHeight));
            FloatingNative.SetRoundedRegion(form.Handle, w, h, left, radius);
        }

        private void SetRegionFull(bool full)
        {
            if (regionFull == full) return;
            regionFull = full;
            ApplyRegion();
        }

        private bool IsCursorInsideWindow()
        {
            try
            {
                if (!form.Visible || form.IsDisposed) return false;
                var p = Cursor.Position;
                var b = form.Bounds;
                return p.X >= b.Left && p.X < b.Right && p.Y >= b.Top && p.Y < b.Bottom;
            }
            catch { return false; }
        }

        private void OnRegionTimer()
        {
            if (disposed || form.IsDisposed) { regionTimer.Stop(); return; }
            if (!sleeve || regionFull || !form.Visible || offscreen) { regionTimer.Stop(); return; }
            if (!IsCursorInsideWindow()) { regionTimer.Stop(); SetRegionFull(true); }
        }

        private void OnSleeve(bool value)
        {
            if (disposed) return;
            sleeve = value;
            if (!value)
            {
                regionTimer.Stop();
                SetRegionFull(false);
                return;
            }
            if (regionFull) { regionTimer.Stop(); return; }
            if (!IsCursorInsideWindow()) { regionTimer.Stop(); SetRegionFull(true); }
            else if (form.Visible && !offscreen && !regionTimer.Enabled) regionTimer.Start();
        }

        // ---- 锁定（鼠标穿透）与样式 ----

        private void ApplyLockStyle()
        {
            if (form.IsDisposed || !form.IsHandleCreated) return;
            var hwnd = form.Handle;
            // 妙控窗透明度：整窗 always layered，LWA_ALPHA 让桌面从窗口后面透出来。
            // 未锁定时不设置 WS_EX_TRANSPARENT，按钮/拖动照常点击；锁定时再加穿透位。
            var alpha = (byte)Math.Max(30, Math.Min(255, Math.Round(opacity * 255.0)));
            FloatingNative.SetExStyleBits(hwnd,
                FloatingNative.WsExLayered | (locked ? FloatingNative.WsExTransparent : 0),
                locked ? 0 : FloatingNative.WsExTransparent);
            FloatingNative.SetLayeredWindowAttributes(hwnd, 0, alpha, FloatingNative.LwaAlpha);
            FloatingNative.RefreshFrame(hwnd);
        }

        /// <summary>设置整窗不透明度（0.2–1.0）；透明度设置现在真正作用于妙控窗 HWND。</summary>
        public void SetOpacity(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) value = 0.95;
            opacity = Math.Max(0.2, Math.Min(1.0, value));
            OnUi(ApplyLockStyle);
        }

        /// <summary>锁定 = 鼠标穿透（点不到按钮、拖不动），解锁恢复。运行时切换安全。</summary>
        public void SetLocked(bool value)
        {
            locked = value;
            OnUi(ApplyLockStyle);
        }

        // ---- 位置与缩放 ----

        private Point ClampPoint(Point p)
        {
            var vs = SystemInformation.VirtualScreen;
            int w = Math.Max(1, form.Width), h = Math.Max(1, form.Height);
            int maxX = Math.Max(vs.Left, vs.Right - w);
            int maxY = Math.Max(vs.Top, vs.Bottom - h);
            return new Point(Math.Max(vs.Left, Math.Min(maxX, p.X)), Math.Max(vs.Top, Math.Min(maxY, p.Y)));
        }

        private void PlaceDefault()
        {
            var area = Screen.PrimaryScreen.WorkingArea;
            homeLocation = ClampPoint(new Point(area.Right - form.Width - ScreenMargin, area.Bottom - form.Height - ScreenMargin));
            form.Location = homeLocation;
        }

        /// <summary>
        /// 缩放：窗口 = 594*scale x 176*scale，右下角（底边/右边）保持不动，默认位置贴主屏工作区右下 20px。
        /// </summary>
        public void SetScale(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0) value = DefaultScale;
            value = Math.Max(MinScale, Math.Min(MaxScale, value));
            scale = value;
            OnUi(() =>
            {
                if (disposed || form.IsDisposed) return;
                var size = new Size(
                    Math.Max(1, (int)Math.Round(DesignWidth * value)),
                    Math.Max(1, (int)Math.Round(DesignHeight * value)));
                if (form.ClientSize == size) { ApplyRegion(); return; }
                int right = homeLocation.X + form.Width;
                int bottom = homeLocation.Y + form.Height;
                form.ClientSize = size;
                homeLocation = ClampPoint(new Point(right - form.Width, bottom - form.Height));
                if (!offscreen) form.Location = homeLocation;
                ApplyRegion();
            });
        }

        /// <summary>
        /// 拖动：把窗口移动 (dx,dy) 像素（屏幕坐标），自动限制在虚拟屏幕内。
        /// 宿主/页面拖拽脚本调用。锁定时窗口不接收鼠标，但此方法仍可被原生调用。
        /// </summary>
        public void MoveBy(int dx, int dy)
        {
            if (dx == 0 && dy == 0) return;
            OnUi(() =>
            {
                if (disposed || form.IsDisposed) return;
                homeLocation = ClampPoint(new Point(homeLocation.X + dx, homeLocation.Y + dy));
                if (!offscreen) form.Location = homeLocation;
            });
        }

        // ---- 页面消息：sleeve（区域）、drag、ready ----

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            try
            {
                string raw = null;
                try { raw = args.TryGetWebMessageAsString(); } catch { }
                if (string.IsNullOrEmpty(raw) || raw.IndexOf("__foliaFloat", StringComparison.Ordinal) < 0) return;
                var msg = Json.ParseObject(raw);
                if (msg == null) return;
                var kind = Json.Str(msg, "__foliaFloat", "");
                switch (kind)
                {
                    case "sleeve":
                        var value = Json.Flag(msg, "value", false);
                        OnUi(() => OnSleeve(value));
                        break;
                    case "drag":
                        if (!dragFallbackEnabled || locked || dragBlocked) return;
                        MoveBy((int)Math.Round(Json.Num(msg, "dx")), (int)Math.Round(Json.Num(msg, "dy")));
                        break;
                    case "ready":
                        try { pageReadySignal?.TrySetResult(true); } catch { }
                        break;
                }
            }
            catch (Exception error) { log("remote: message failed: " + error.Message); }
        }

        /// <summary>页面进入可交互控件（滑杆/按钮等）时会调 setRemoteDragBlocked；宿主可接到这里暂停拖动。</summary>
        public void SetDragBlocked(bool blocked)
        {
            dragBlocked = blocked;
            OnUi(() =>
            {
                try { core?.ExecuteScriptAsync("window.__foliaFloatDragBlocked=" + (blocked ? "true" : "false") + ";"); } catch { }
            });
        }

        /// <summary>
        /// 从 NativeBridge.state() 的 JSON 里取窗口相关项：remoteWindowLocked、remoteWindowScale*
        /// （横屏用 remoteWindowScaleLandscape，竖屏用 remoteWindowScalePortrait，缺省 remoteWindowScale 1.0）
        /// 与 remoteWindowColor（卡片底色/圆角外露出的 backing）。不管显隐（宿主调 Show/HideWindow）。
        /// </summary>
        public void ApplyState(string stateJson)
        {
            var state = Json.ParseObject(stateJson);
            if (state == null) return;

            if (state.ContainsKey("remoteWindowLocked"))
                SetLocked(Json.Flag(state, "remoteWindowLocked"));

            if (state.ContainsKey("remoteWindowScale") || state.ContainsKey("remoteWindowScaleLandscape") || state.ContainsKey("remoteWindowScalePortrait"))
            {
                var baseScale = Json.Num(state, "remoteWindowScale", DefaultScale);
                if (!(baseScale > 0)) baseScale = DefaultScale;
                var landscape = Screen.PrimaryScreen.Bounds.Width >= Screen.PrimaryScreen.Bounds.Height;
                var key = landscape ? "remoteWindowScaleLandscape" : "remoteWindowScalePortrait";
                var chosen = state.ContainsKey(key) ? Json.Num(state, key, baseScale) : baseScale;
                SetScale(chosen > 0 ? chosen : baseScale);
            }

            if (state.ContainsKey("remoteWindowColor"))
            {
                var color = FloatingWebViews.ParseHexColor(Json.Str(state, "remoteWindowColor", ""), DefaultBackColor);
                OnUi(() =>
                {
                    try { if (!form.IsDisposed) form.BackColor = color; } catch { }
                });
            }

            if (state.ContainsKey("remoteWindowOpacity"))
            {
                var nextOpacity = Json.Num(state, "remoteWindowOpacity", 0.95);
                SetOpacity(nextOpacity);
            }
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

        /// <summary>重新载入妙控窗页面。</summary>
        public void ReloadWindow()
        {
            OnUi(() =>
            {
                if (disposed) return;
                try
                {
                    if (core != null) core.Reload();
                    else if (readyTask == null) { _ = EnsureReadyAsync(wantVisible); }
                }
                catch (Exception error) { log("remote: reload failed: " + error.Message); }
            });
        }

        // ---- 显隐 / 生命周期 ----

        /// <summary>显示妙控窗；还没初始化就懒启动（异步完成后再显示）。</summary>
        public void ShowWindow()
        {
            if (disposed) return;
            wantVisible = true;
            OnUi(() =>
            {
                if (disposed) return;
                if (ready) { Reveal(); return; }
                if (readyTask == null) { _ = EnsureReadyAsync(true); }
            });
        }

        public void HideWindow()
        {
            wantVisible = false;
            OnUi(() =>
            {
                try { regionTimer.Stop(); } catch { }
                if (form.IsDisposed) return;
                try { if (form.Visible) form.Hide(); } catch { }
            });
        }

        /// <summary>安全关闭 = 隐藏（窗口保留，之后还能 ShowWindow）。closeRemoteWindow 走这里。</summary>
        public void CloseSafely() { HideWindow(); }

        private void OnFormClosing(object sender, FormClosingEventArgs args)
        {
            if (allowClose || disposed) return;
            args.Cancel = true;
            wantVisible = false;
            try { regionTimer.Stop(); } catch { }
            try { form.Hide(); } catch { }
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs args)
        {
            OnUi(() =>
            {
                if (disposed || form.IsDisposed || !ready) return;
                homeLocation = ClampPoint(homeLocation);
                if (!offscreen) form.Location = homeLocation;
                ApplyRegion();
            });
        }

        private void OnUi(Action action)
        {
            try
            {
                if (form.IsDisposed || disposed) return;
                if (form.InvokeRequired) { form.BeginInvoke(action); return; }
                action();
            }
            catch (Exception error) { log("remote: ui dispatch failed: " + error.Message); }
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
            try { regionTimer.Stop(); regionTimer.Dispose(); } catch { }
            try { if (!form.IsDisposed) form.Hide(); } catch { }
            try { view.Dispose(); } catch { }
            try { form.Dispose(); } catch { }
        }

        // 页面注入：报告 data-sleeve 让宿主切窗口区域；报告首帧 ready；自己处理卡片拖动。
        // 拖动只排除交互控件（与 LiteRemotePage 的 remoteDragBlocked 名单一致），其余按下即拖。
        private const string InitScript = @"(function () {
  'use strict';
  window.__foliaFloatDragBlocked = false;
  var post = function (payload) {
    try { window.chrome.webview.postMessage(JSON.stringify(payload)); } catch (e) {}
  };

  var attached = null;
  var lastSleeve = null;
  var report = function () {
    var el = attached;
    if (!el || !el.isConnected) return;
    var value = el.getAttribute('data-sleeve') === 'true';
    if (value === lastSleeve) return;
    lastSleeve = value;
    post({ __foliaFloat: 'sleeve', value: value });
  };
  var sleeveObserver = null;
  try { sleeveObserver = new MutationObserver(report); } catch (e) {}
  var attach = function () {
    var el = document.querySelector('.remote-window');
    if (el === attached) { report(); return; }
    attached = el;
    if (!el) return;
    if (sleeveObserver) {
      sleeveObserver.disconnect();
      sleeveObserver.observe(el, { attributes: true, attributeFilter: ['data-sleeve'] });
    }
    report();
  };
  // document-created 时 documentElement 可能还不存在；之前在这里 observe 抛异常被吞掉，
  // 结果 .remote-window 插入后再也没人调 attach，sleeve 永远不报告（区域就一直铺满 594）。
  // 现在：DOMContentLoaded 后再起树监听，另加 400ms 兜底轮询（attach report 都是幂等的）。
  var treeStarted = false;
  var startTreeObserver = function () {
    if (treeStarted) return true;
    try {
      var root = document.documentElement;
      if (!root) return false;
      new MutationObserver(attach).observe(root, { childList: true, subtree: true });
      treeStarted = true;
      return true;
    } catch (e) { return false; }
  };
  var bootAttach = function () {
    attach();
    if (!startTreeObserver()) setTimeout(bootAttach, 100);
  };
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', bootAttach);
  bootAttach();
  setInterval(attach, 400);

  var announced = false;
  var announce = function () {
    if (announced) return;
    announced = true;
    post({ __foliaFloat: 'ready' });
  };
  var announceSoon = function () {
    requestAnimationFrame(function () { requestAnimationFrame(announce); });
  };
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', announceSoon);
  else announceSoon();
  setTimeout(announce, 2500);

  var BLOCKED = 'button,input,textarea,select,a,[contenteditable=""true""],[role=""button""],[role=""slider""],.remote-sheet,.remote-tools';
  var dragging = false;
  var moved = false;
  var startX = 0, startY = 0, lastX = 0, lastY = 0;
  var onDown = function (event) {
    if (event.button !== 0 || event.isPrimary === false) return;
    if (window.__foliaFloatDragBlocked) return;
    var target = event.target;
    if (!target || !target.closest) return;
    if (!target.closest('.remote-window')) return;
    if (target.closest(BLOCKED)) return;
    dragging = true;
    moved = false;
    startX = lastX = event.screenX;
    startY = lastY = event.screenY;
  };
  var onMove = function (event) {
    if (!dragging) return;
    var dx = event.screenX - lastX, dy = event.screenY - lastY;
    if (!moved) {
      if (Math.abs(event.screenX - startX) < 3 && Math.abs(event.screenY - startY) < 3) return;
      moved = true;
    }
    if (dx === 0 && dy === 0) return;
    lastX = event.screenX;
    lastY = event.screenY;
    post({ __foliaFloat: 'drag', dx: dx, dy: dy });
  };
  var onUp = function () { dragging = false; moved = false; };
  document.addEventListener('pointerdown', onDown, true);
  document.addEventListener('pointermove', onMove, true);
  document.addEventListener('pointerup', onUp, true);
  document.addEventListener('pointercancel', onUp, true);
  window.addEventListener('blur', onUp);
})();";

        private sealed class RemoteForm : Form
        {
            protected override bool ShowWithoutActivation { get { return true; } }

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= (int)FloatingNative.WsExToolWindow;
                    return cp;
                }
            }
        }
    }
}
