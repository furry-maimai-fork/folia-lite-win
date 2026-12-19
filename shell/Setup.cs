// shell/Setup.cs
// Folia-Lite 的安装向导：选目录 → 拷文件 → 建快捷方式 → 写卸载项。
// 同一份 exe 带 --uninstall 就是卸载器；--silent 用于自动测试。
// 依赖检查：WebView2 Runtime 缺失时提供“下载并安装”，Node 已随包附带。

using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FoliaLiteSetup
{
    internal static class Program
    {
        internal const string AppName = "Folia-Lite";
        internal const string Version = "0.0.4";
        internal const string WebView2Key = @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        internal const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Folia-Lite";

        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (HasArg(args, "--uninstall"))
            {
                RunUninstall(HasArg(args, "--silent"));
                return;
            }

            var silent = HasArg(args, "--silent");
            var dir = ArgValue(args, "--dir");
            if (silent)
            {
                var target = string.IsNullOrEmpty(dir) ? DefaultDir() : dir;
                try
                {
                    var created = Installer.Install(target, null);
                    Console.WriteLine(created ? "installed:" + target : "failed");
                }
                catch (Exception error)
                {
                    Console.WriteLine("failed:" + error.Message);
                }
                return;
            }

            Application.Run(new SetupForm(string.IsNullOrEmpty(dir) ? DefaultDir() : dir));
        }

        internal static string DefaultDir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName);
        }

        internal static bool HasArg(string[] args, string name)
        {
            foreach (var arg in args) if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        internal static string ArgValue(string[] args, string name)
        {
            for (var index = 0; index < args.Length - 1; index += 1)
            {
                if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase)) return args[index + 1];
            }
            return null;
        }

        private static void RunUninstall(bool silent)
        {
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (silent)
            {
                Installer.Uninstall(dir);
                return;
            }
            if (MessageBox.Show("确定要卸载 " + AppName + " 吗？\n\n" + dir, AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"" + dir + "\"",
                    WindowStyle = ProcessWindowStyle.Hidden,
                    UseShellExecute = true,
                });
            }
            catch { }
            Installer.Uninstall(dir);
            MessageBox.Show("已卸载。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    internal static class Installer
    {
        internal static bool HasWebView2()
        {
            foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                try
                {
                    using (var key = root.OpenSubKey(Program.WebView2Key))
                    {
                        var value = key == null ? null : key.GetValue("pv") as string;
                        if (!string.IsNullOrEmpty(value) && value != "0.0.0.0") return true;
                    }
                }
                catch { }
            }
            return false;
        }

        internal static string PayloadDir()
        {
            return Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "payload");
        }

        // 单文件安装包：payload.zip 用 csc /resource 嵌进 Setup.exe，安装时在内存里解压。
        internal const string EmbeddedPayloadName = "FoliaLite.Payload.zip";

        internal static bool Install(string targetDir, Action<int, string> progress)
        {
            Directory.CreateDirectory(targetDir);
            var files = 0;
            using (var embedded = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmbeddedPayloadName))
            {
                if (embedded != null)
                {
                    try { files = ExtractEmbeddedPayload(embedded, targetDir, progress); }
                    catch (Exception error)
                    {
                        Log("payload extract failed: " + error);
                        MessageBox.Show("安装包解压失败：\n" + error.Message, Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return false;
                    }
                }
                else
                {
                    var payload = PayloadDir();
                    if (!Directory.Exists(payload))
                    {
                        MessageBox.Show("找不到 payload 目录：\n" + payload, Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return false;
                    }
                    var legacyFiles = Directory.GetFiles(payload, "*", SearchOption.AllDirectories);
                    var total = Math.Max(1, legacyFiles.Length);
                    var index = 0;
                    foreach (var file in legacyFiles)
                    {
                        var relative = file.Substring(payload.Length).TrimStart('\\');
                        var destination = Path.Combine(targetDir, relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(destination));
                        File.Copy(file, destination, true);
                        index += 1;
                        if (progress != null) progress((int)(index * 100L / total), relative);
                    }
                    files = legacyFiles.Length;
                }
            }

            var setupExe = Assembly.GetExecutingAssembly().Location;
            var uninstaller = Path.Combine(targetDir, "Uninstall.exe");
            try { File.Copy(setupExe, uninstaller, true); } catch { }

            // 快捷方式和卸载项属于“锦上添花”：任何一步被系统策略挡住都不应该让安装失败。
            Log("install start: " + targetDir + " files=" + files);
            Log("desktop=" + Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
            try
            {
                var desktopLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), Program.AppName + ".lnk");
                CreateShortcut(desktopLink, Path.Combine(targetDir, "Folia-Lite.exe"), targetDir);
                Log("desktop shortcut: " + File.Exists(desktopLink));
            }
            catch (Exception error) { Log("desktop shortcut failed: " + error); }

            try
            {
                var startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Program.AppName);
                Directory.CreateDirectory(startMenu);
                CreateShortcut(Path.Combine(startMenu, Program.AppName + ".lnk"),
                    Path.Combine(targetDir, "Folia-Lite.exe"), targetDir);
                Log("start menu ok");
            }
            catch (Exception error) { Log("start menu failed: " + error); }

            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(Program.UninstallKey))
                {
                    key.SetValue("DisplayName", Program.AppName);
                    key.SetValue("DisplayVersion", Program.Version);
                    key.SetValue("Publisher", "furry-maimai-fork");
                    key.SetValue("InstallLocation", targetDir);
                    key.SetValue("DisplayIcon", Path.Combine(targetDir, "Folia-Lite.exe"));
                    key.SetValue("UninstallString", "\"" + uninstaller + "\" --uninstall");
                    key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    try { key.SetValue("EstimatedSize", DirectorySize(targetDir) / 1024, RegistryValueKind.DWord); } catch { }
                }
            }
            catch (Exception error) { Log("registry failed: " + error); }

            return true;
        }

        private static int ExtractEmbeddedPayload(Stream stream, string targetDir, Action<int, string> progress)
        {
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, true))
            {
                var root = Path.GetFullPath(targetDir);
                var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? root : root + Path.DirectorySeparatorChar;
                var total = 0;
                foreach (var entry in archive.Entries)
                {
                    if (!string.IsNullOrEmpty(entry.Name)) total += 1;
                }
                total = Math.Max(1, total);
                var index = 0;
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    var relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                    var destination = Path.GetFullPath(Path.Combine(root, relative));
                    if (!destination.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("安装包内包含非法路径：" + entry.FullName);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    using (var input = entry.Open())
                    using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        input.CopyTo(output);
                    }
                    index += 1;
                    if (progress != null) progress((int)(index * 100L / total), relative);
                }
                return total;
            }
        }

        internal static void Log(string message)
        {
            try
            {
                var file = Path.Combine(Path.GetTempPath(), "folia-lite-setup.log");
                File.AppendAllText(file, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
            try { Console.WriteLine("[setup] " + message); } catch { }
        }

        internal static void Uninstall(string targetDir)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(Program.UninstallKey, true))
                {
                    if (key != null) Registry.CurrentUser.DeleteSubKeyTree(Program.UninstallKey, false);
                }
            }
            catch { }
            try { File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), Program.AppName + ".lnk")); } catch { }
            try { Directory.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Program.AppName), true); } catch { }
        }

        internal static long DirectorySize(string dir)
        {
            long total = 0;
            try
            {
                foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(file).Length; } catch { }
                }
            }
            catch { }
            return total;
        }

        private static void CreateShortcut(string linkPath, string target, string workDir)
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) throw new InvalidOperationException("WScript.Shell 不可用");
            var shell = Activator.CreateInstance(type);
            var shortcut = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { linkPath });
            shortcut.GetType().InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { target });
            shortcut.GetType().InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workDir });
            shortcut.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }

        internal static void InstallWebView2(Action<bool, string> done)
        {
            ThreadPool.QueueUserWorkItem(state =>
            {
                try
                {
                    var url = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";
                    var file = Path.Combine(Path.GetTempPath(), "MicrosoftEdgeWebview2Setup.exe");
                    using (var client = new WebClient())
                    {
                        client.Headers.Add("User-Agent", "Folia-Lite-Setup");
                        client.DownloadFile(url, file);
                    }
                    var process = Process.Start(new ProcessStartInfo
                    {
                        FileName = file,
                        Arguments = "/silent /install",
                        UseShellExecute = true,
                    });
                    process.WaitForExit(300000);
                    done(HasWebView2(), "安装程序已结束。");
                }
                catch (Exception error)
                {
                    done(false, error.Message);
                }
            });
        }
    }

    internal sealed class SetupForm : Form
    {
        private readonly TextBox dirBox;
        private readonly Label status;
        private readonly Label webViewLabel;
        private readonly Button installButton;
        private readonly Button browseButton;
        private readonly Button webViewButton;
        private readonly ProgressBar progress;
        private readonly CheckBox launchBox;

        internal SetupForm(string initialDir)
        {
            Text = "Folia-Lite 安装向导";
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            ClientSize = new Size(560, 400);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(250, 250, 252);
            Font = new Font("Microsoft YaHei UI", 9f);

            var title = new Label
            {
                Text = "安装 Folia-Lite",
                Font = new Font("Microsoft YaHei UI", 16f, FontStyle.Bold),
                Location = new Point(28, 22),
                AutoSize = true,
            };
            Controls.Add(title);

            Controls.Add(new Label
            {
                Text = "Windows 版 Folia-Lite：原版歌词界面 + 系统正在播放。安装到当前用户目录，不需要管理员权限。",
                Location = new Point(30, 62),
                Size = new Size(500, 40),
                ForeColor = Color.FromArgb(90, 90, 100),
            });

            Controls.Add(new Label { Text = "安装位置", Location = new Point(30, 118), AutoSize = true });
            dirBox = new TextBox { Text = initialDir, Location = new Point(30, 142), Width = 380 };
            Controls.Add(dirBox);
            browseButton = new Button { Text = "浏览…", Location = new Point(420, 140), Size = new Size(100, 28) };
            browseButton.Click += (sender, args) =>
            {
                using (var dialog = new FolderBrowserDialog())
                {
                    dialog.SelectedPath = dirBox.Text;
                    if (dialog.ShowDialog() == DialogResult.OK) dirBox.Text = dialog.SelectedPath;
                }
            };
            Controls.Add(browseButton);

            webViewLabel = new Label
            {
                Text = Installer.HasWebView2() ? "✓ 已安装 WebView2 运行时" : "! 未检测到 WebView2 运行时（Folia-Lite 需要它）",
                Location = new Point(30, 188),
                Size = new Size(360, 24),
                ForeColor = Installer.HasWebView2() ? Color.FromArgb(30, 140, 70) : Color.FromArgb(190, 70, 40),
            };
            Controls.Add(webViewLabel);

            webViewButton = new Button
            {
                Text = "下载并安装 WebView2",
                Location = new Point(400, 184),
                Size = new Size(120, 30),
                Visible = !Installer.HasWebView2(),
            };
            webViewButton.Click += (sender, args) =>
            {
                webViewButton.Enabled = false;
                status.Text = "正在下载 WebView2 运行时…";
                Installer.InstallWebView2((ok, message) =>
                {
                    Invoke((Action)(() =>
                    {
                        webViewButton.Enabled = true;
                        webViewLabel.Text = ok ? "✓ 已安装 WebView2 运行时" : "! WebView2 安装未完成：" + message;
                        webViewLabel.ForeColor = ok ? Color.FromArgb(30, 140, 70) : Color.FromArgb(190, 70, 40);
                        webViewButton.Visible = !ok;
                        status.Text = "";
                    }));
                });
            };
            Controls.Add(webViewButton);

            progress = new ProgressBar { Location = new Point(30, 236), Size = new Size(490, 16), Visible = false };
            Controls.Add(progress);
            status = new Label { Text = "", Location = new Point(30, 262), Size = new Size(490, 24), ForeColor = Color.FromArgb(110, 110, 120) };
            Controls.Add(status);

            launchBox = new CheckBox { Text = "安装完成后启动 Folia-Lite", Location = new Point(30, 300), AutoSize = true, Checked = true };
            Controls.Add(launchBox);

            installButton = new Button
            {
                Text = "开始安装",
                Location = new Point(330, 340),
                Size = new Size(190, 40),
                BackColor = Color.FromArgb(28, 28, 34),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
            };
            installButton.Click += (sender, args) => StartInstall();
            Controls.Add(installButton);
        }

        private void StartInstall()
        {
            var target = dirBox.Text.Trim();
            if (string.IsNullOrEmpty(target))
            {
                MessageBox.Show("请选择安装位置。", Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            installButton.Enabled = false;
            browseButton.Enabled = false;
            progress.Visible = true;
            var ok = false;
            var thread = new Thread(() =>
            {
                try
                {
                    ok = Installer.Install(target, (percent, file) =>
                {
                    try
                    {
                        Invoke((Action)(() =>
                        {
                            progress.Value = Math.Min(100, percent);
                            status.Text = "正在复制 " + file;
                        }));
                    }
                    catch { }
                    });
                }
                catch (Exception error)
                {
                    ok = false;
                    try { Invoke((Action)(() => status.Text = "安装失败：" + error.Message)); } catch { }
                }
            });
            thread.IsBackground = true;
            thread.Start();
            var timer = new System.Windows.Forms.Timer { Interval = 200 };
            timer.Tick += (sender, args) =>
            {
                if (thread.IsAlive) return;
                timer.Stop();
                if (!ok)
                {
                    installButton.Enabled = true;
                    browseButton.Enabled = true;
                    return;
                }
                progress.Value = 100;
                status.Text = "安装完成：" + target;
                if (launchBox.Checked)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo { FileName = Path.Combine(target, "Folia-Lite.exe"), WorkingDirectory = target, UseShellExecute = true });
                    }
                    catch { }
                }
                MessageBox.Show("安装完成。\n\n开始菜单和桌面快捷方式已创建。", Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();
            };
            timer.Start();
        }
    }
}
