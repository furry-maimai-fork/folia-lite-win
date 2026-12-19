// shell/native/TrayController.cs
// 系统托盘：NotifyIcon + 中文菜单（显示主界面 / 妙控窗 / 解锁妙控窗 / 壁纸模式 /
// 窗口置顶 / 主窗口点击穿透（锁定） / 退出）。
// 这里只管图标、菜单和勾选状态；所有开关动作都经 TrayContext 的回调交给 Program.cs。
// 构造与 Dispose 请在 UI 线程；Refresh/ShowBalloon 可从任意线程调用（会自动回到 UI 线程）。

using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace FoliaLite.Native
{
    /// <summary>
    /// 托盘菜单的接线表：lead 在 Program.cs 里 new 一个填好回调，再交给 TrayController。
    /// 所有回调和 Get 状态都可以为 null：没有 Toggle 的菜单项会被禁用，没有 Get 的按未勾选显示。
    /// </summary>
    public sealed class TrayContext
    {
        /// <summary>主窗体（托盘回调的 UI 线程来源，也可用于「显示主界面」「退出」的兜底实现）。</summary>
        public Form Owner { get; set; }
        /// <summary>托盘提示文字，默认 "Folia-Lite"。</summary>
        public string AppName { get; set; }
        /// <summary>托盘图标路径；空则用 &lt;exe 目录&gt;/app.ico，再找不到就用 SystemIcons.Application。</summary>
        public string IconPath { get; set; }
        /// <summary>可选日志回调（回调抛异常时写一行）。</summary>
        public Action<string> Log { get; set; }

        /// <summary>显示并激活主界面（托盘左键单击、双击和「显示主界面」都会调用；请做成幂等，只显示不切换隐藏）。</summary>
        public Action ShowMain { get; set; }
        /// <summary>退出程序。</summary>
        public Action Exit { get; set; }

        /// <summary>切换妙控窗显示。与 GetRemoteVisible 配对决定勾选。</summary>
        public Action ToggleRemote { get; set; }
        public Func<bool> GetRemoteVisible { get; set; }
        /// <summary>妙控窗处于点击穿透/锁定时返回 true（可选，用于显示「解锁妙控窗」）。</summary>
        public Func<bool> GetRemoteLocked { get; set; }
        /// <summary>解除妙控窗的点击穿透/锁定（可选）。</summary>
        public Action UnlockRemote { get; set; }

        /// <summary>切换主窗口点击穿透（上游标题栏上的锁定按钮的托盘兜底）。</summary>
        public Action ToggleMainClickThrough { get; set; }
        public Func<bool> GetMainClickThrough { get; set; }
        /// <summary>主窗口窗口置顶（托盘与点击穿透联动）。</summary>
        public Action ToggleMainTopMost { get; set; }
        public Func<bool> GetMainTopMost { get; set; }

        /// <summary>切换壁纸模式。与 GetWallpaperEnabled 配对决定勾选。</summary>
        public Action ToggleWallpaper { get; set; }
        public Func<bool> GetWallpaperEnabled { get; set; }
        /// <summary>上游「透明背景」：主窗口透明底（不是另开悬浮窗）。</summary>
        public Action ToggleTransparentBackground { get; set; }
        public Func<bool> GetTransparentBackground { get; set; }

    }

    /// <summary>系统托盘图标与菜单。一个实例 = 一个图标；Dispose 会移除图标。</summary>
    public sealed class TrayController : IDisposable
    {
        private readonly TrayContext context;
        private readonly SynchronizationContext syncContext;
        private readonly ContextMenuStrip menu;
        private readonly NotifyIcon notifyIcon;
        private readonly ToolStripMenuItem showItem;
        private readonly ToolStripMenuItem remoteItem;
        private readonly ToolStripMenuItem remoteUnlockItem;
        private readonly ToolStripMenuItem mainClickThroughItem;
        private readonly ToolStripMenuItem mainTopMostItem;
        private readonly ToolStripMenuItem wallpaperItem;
        private readonly ToolStripMenuItem transparentItem;
        private readonly ToolStripMenuItem exitItem;
        private Icon ownedIcon;
        private bool disposing;

        /// <summary>用一份回调表创建托盘图标并显示。必须在 UI 线程调用。</summary>
        public TrayController(TrayContext context)
        {
            if (context == null) context = new TrayContext();
            this.context = context;
            syncContext = SynchronizationContext.Current;

            showItem = MakeItem("显示主界面", false, delegate { OpenMain(); });
            remoteItem = MakeItem("妙控窗", true, delegate { InvokeAction("toggle remote", context.ToggleRemote); });
            remoteUnlockItem = MakeItem("解锁妙控窗", false, delegate { InvokeAction("unlock remote", context.UnlockRemote); });
            mainClickThroughItem = MakeItem("主窗口点击穿透（锁定）", true, delegate { InvokeAction("toggle main click-through", context.ToggleMainClickThrough); });
            mainTopMostItem = MakeItem("窗口置顶", true, delegate { InvokeAction("toggle main topmost", context.ToggleMainTopMost); });
            wallpaperItem = MakeItem("壁纸模式", true, delegate { InvokeAction("toggle wallpaper", context.ToggleWallpaper); });
            transparentItem = MakeItem("透明背景", true, delegate { InvokeAction("toggle transparent background", context.ToggleTransparentBackground); });
            exitItem = MakeItem("退出", false, delegate { ExitApp(); });

            menu = new ContextMenuStrip();
            menu.ShowImageMargin = false;
            menu.ShowCheckMargin = true;
            menu.Opening += OnMenuOpening;
            menu.Items.Add(showItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(remoteItem);
            menu.Items.Add(remoteUnlockItem);
            menu.Items.Add(wallpaperItem);
            menu.Items.Add(transparentItem);
            menu.Items.Add(mainClickThroughItem);
            menu.Items.Add(mainTopMostItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exitItem);

            string iconPath = context.IconPath;
            if (string.IsNullOrEmpty(iconPath))
            {
                try { iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app.ico"); }
                catch { iconPath = null; }
            }
            bool iconOwned;
            Icon icon = LoadIcon(iconPath, out iconOwned);
            if (iconOwned) ownedIcon = icon;

            notifyIcon = new NotifyIcon();
            notifyIcon.Icon = icon;
            notifyIcon.Text = Truncate(context.AppName ?? "Folia-Lite", 63);
            notifyIcon.ContextMenuStrip = menu;
            notifyIcon.MouseClick += OnIconMouseClick;
            notifyIcon.Visible = true;

            RefreshCore();
        }

        /// <summary>当前菜单（只读暴露给测试/调试；一般不用碰）。</summary>
        public ContextMenuStrip Menu { get { return menu; } }

        /// <summary>按当前 Get 回调刷新所有勾选/可用/条件显示项。可从任意线程调用。</summary>
        public void Refresh()
        {
            RunOnUi(RefreshCore);
        }

        /// <summary>弹一个气泡提示（例如进入/退出壁纸模式失败时）。可从任意线程调用。</summary>
        public void ShowBalloon(string text, string title = null, ToolTipIcon icon = ToolTipIcon.Info)
        {
            RunOnUi(delegate
            {
                if (disposing) return;
                try
                {
                    notifyIcon.BalloonTipTitle = string.IsNullOrEmpty(title) ? (context.AppName ?? "Folia-Lite") : title;
                    notifyIcon.BalloonTipText = text ?? "";
                    notifyIcon.BalloonTipIcon = icon;
                    notifyIcon.ShowBalloonTip(2500);
                }
                catch { }
            });
        }

        /// <summary>移除托盘图标并释放菜单。可重复调用。</summary>
        public void Dispose()
        {
            if (disposing) return;
            disposing = true;
            try
            {
                notifyIcon.Visible = false;
                notifyIcon.MouseClick -= OnIconMouseClick;
                notifyIcon.ContextMenuStrip = null;
                notifyIcon.Dispose();
            }
            catch { }
            try
            {
                menu.Opening -= OnMenuOpening;
                menu.Dispose();
            }
            catch { }
            if (ownedIcon != null)
            {
                try { ownedIcon.Dispose(); } catch { }
                ownedIcon = null;
            }
        }

        // ------------------------------------------------------------------ 菜单项创建与点击

        private ToolStripMenuItem MakeItem(string text, bool checkable, Action click)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(text);
            if (checkable) item.CheckOnClick = false; // 勾选状态只从 Get 回调来，避免 WinForms 先自动翻转
            item.Click += delegate
            {
                if (disposing) return;
                click();
            };
            return item;
        }

        private void OnMenuOpening(object sender, CancelEventArgs e)
        {
            RefreshCore();
        }

        private void OnIconMouseClick(object sender, MouseEventArgs e)
        {
            if (disposing || e.Button != MouseButtons.Left) return;
            // 单击 / 双击都显示主界面（双击会先来一次 MouseClick，ShowMain 请保持幂等）。
            OpenMain();
        }

        private void OpenMain()
        {
            if (disposing) return;
            Action show = context.ShowMain;
            if (show != null)
            {
                InvokeAction("show main", show);
                return;
            }
            Form owner = context.Owner;
            try
            {
                if (owner != null && !owner.IsDisposed)
                {
                    if (!owner.Visible) owner.Show();
                    if (owner.WindowState == FormWindowState.Minimized) owner.WindowState = FormWindowState.Normal;
                    owner.Activate();
                    owner.BringToFront();
                }
            }
            catch (Exception error) { Log("tray show main: " + error); }
            ScheduleRefresh();
        }

        private void ExitApp()
        {
            if (disposing) return;
            Action exit = context.Exit;
            if (exit != null)
            {
                InvokeAction("exit", exit);
                return;
            }
            Form owner = context.Owner;
            try
            {
                if (owner != null && !owner.IsDisposed) owner.Close();
                else Application.Exit();
            }
            catch (Exception error) { Log("tray exit: " + error); }
        }

        private void InvokeAction(string name, Action action)
        {
            if (action == null) return;
            try { action(); }
            catch (Exception error) { Log("tray " + name + " failed: " + error); }
            ScheduleRefresh();
        }

        // ------------------------------------------------------------------ 刷新

        private void ScheduleRefresh()
        {
            if (disposing) return;
            try
            {
                Form owner = context.Owner;
                if (owner != null && owner.IsHandleCreated && !owner.IsDisposed)
                {
                    // 放到本次点击处理之后再刷新，让 Toggle 回调里的状态先落地。
                    owner.BeginInvoke((Action)RefreshCore);
                    return;
                }
            }
            catch { return; }
            RefreshCore();
        }

        private void RefreshCore()
        {
            if (disposing) return;
            try
            {
                bool hasOwner = context.Owner != null && !context.Owner.IsDisposed;
                showItem.Enabled = context.ShowMain != null || hasOwner;

                ApplyToggle(remoteItem, context.ToggleRemote, context.GetRemoteVisible);
                SetExtraItem(remoteUnlockItem, SafeGet(context.GetRemoteLocked) && context.UnlockRemote != null);

                ApplyToggle(mainClickThroughItem, context.ToggleMainClickThrough, context.GetMainClickThrough);
                ApplyToggle(mainTopMostItem, context.ToggleMainTopMost, context.GetMainTopMost);

                ApplyToggle(wallpaperItem, context.ToggleWallpaper, context.GetWallpaperEnabled);
                ApplyToggle(transparentItem, context.ToggleTransparentBackground, context.GetTransparentBackground);
                exitItem.Enabled = true;
            }
            catch (Exception error) { Log("tray refresh failed: " + error); }
        }

        private static void ApplyToggle(ToolStripMenuItem item, Action toggle, Func<bool> getter)
        {
            bool can = toggle != null;
            item.Enabled = can;
            item.Checked = can && SafeGet(getter);
        }

        private static void SetExtraItem(ToolStripMenuItem item, bool visible)
        {
            item.Available = visible;
            item.Visible = visible;
        }

        private static bool SafeGet(Func<bool> getter)
        {
            if (getter == null) return false;
            try { return getter(); } catch { return false; }
        }

        // ------------------------------------------------------------------ 线程 / 日志 / 图标

        private void RunOnUi(Action action)
        {
            if (disposing) return;
            try
            {
                Form owner = context.Owner;
                if (owner != null && owner.IsHandleCreated && !owner.IsDisposed)
                {
                    if (owner.InvokeRequired) { owner.BeginInvoke(action); return; }
                    action();
                    return;
                }
                SynchronizationContext sync = syncContext;
                if (sync != null && !ReferenceEquals(SynchronizationContext.Current, sync))
                {
                    sync.Post(delegate { action(); }, null);
                    return;
                }
            }
            catch { return; }
            action();
        }

        private void Log(string message)
        {
            Action<string> log = context.Log;
            if (log == null) return;
            try { log(message); } catch { }
        }

        private static Icon LoadIcon(string path, out bool owned)
        {
            owned = false;
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    Icon icon = new Icon(path);
                    owned = true;
                    return icon;
                }
            }
            catch { }
            return SystemIcons.Application; // 共享图标，不能 Dispose
        }

        private static string Truncate(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return text.Length <= max ? text : text.Substring(0, max);
        }
    }
}
