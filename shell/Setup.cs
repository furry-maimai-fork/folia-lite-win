// shell/Setup.cs
// Folia-Lite 的安装向导：选目录 → 拷文件 → 建快捷方式 → 写卸载项。
// 同一份 exe 带 --uninstall 就是卸载器；--silent 用于自动测试。
// 依赖检查：WebView2 Runtime 缺失时提供“下载并安装”，Node 已随包附带。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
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
        internal const string Version = "0.0.6";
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
            // --dir is the parent folder the user selected; the installer always creates an
            // AppName subfolder inside it. It is never allowed to install directly into --dir.
            if (silent)
            {
                var parent = string.IsNullOrEmpty(dir) ? DefaultParentDir() : dir;
                try
                {
                    string installedDir;
                    var created = Installer.Install(parent, null, out installedDir);
                    Console.WriteLine(created ? "installed:" + installedDir : "failed");
                }
                catch (Exception error)
                {
                    Console.WriteLine("failed:" + error.Message);
                }
                return;
            }

            Application.Run(new SetupForm(string.IsNullOrEmpty(dir) ? DefaultParentDir() : dir));
        }

        internal static string DefaultParentDir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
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
            if (string.IsNullOrEmpty(dir))
            {
                if (silent) Console.WriteLine("failed:无法确定安装目录");
                else MessageBox.Show("无法确定安装目录，未删除任何文件。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!silent)
            {
                if (MessageBox.Show("确定要卸载 " + AppName + " 吗？\n\n" + dir +
                    "\n\n只会删除安装清单 install-manifest.txt 登记的文件，以及本安装器创建的快捷方式和卸载注册项。\n你放在该目录里的其它文件会保留。",
                    AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            }
            string message;
            var ok = Installer.Uninstall(dir, out message);
            if (!ok)
            {
                if (silent) Console.WriteLine("failed:" + message);
                else MessageBox.Show(message + "\n\n未删除任何注册文件。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // Only remove the running uninstaller itself, then try to remove the folder if it is
            // empty. Never use rmdir /s: unregistered files must survive.
            try
            {
                var uninstaller = Assembly.GetExecutingAssembly().Location;
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c ping 127.0.0.1 -n 3 > nul & del /f /q \"" + uninstaller + "\" & rmdir \"" + dir + "\" 2>nul",
                    WindowStyle = ProcessWindowStyle.Hidden,
                    UseShellExecute = true,
                });
            }
            catch { }
            if (silent) Console.WriteLine("uninstalled:" + dir);
            else MessageBox.Show("已卸载。\n\n" + message + "\n\n如果目录里还有你放入的其它文件，它们会被保留。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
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

        internal const string ManifestName = "install-manifest.txt";
        internal const string ManifestHeader = "# Folia-Lite install manifest v1";

        /// <summary>
        /// 用户选的是上级目录；安装器固定在其中创建 Folia-Lite 子文件夹。
        /// 拒绝直接选 Folia-Lite 目录、磁盘根目录或同名文件，避免安装到目录根部。
        /// </summary>
        internal static string ResolveInstallDir(string selectedDir)
        {
            var selected = (selectedDir ?? "").Trim();
            if (selected.Length == 0) throw new ArgumentException("请选择安装目录（安装器会在其中创建 Folia-Lite 文件夹）。");
            var parent = Path.GetFullPath(selected);
            if (File.Exists(parent)) throw new InvalidOperationException("所选位置是文件，请选择一个目录。");
            var trimmed = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (trimmed.Length == 0) trimmed = parent;
            var leaf = Path.GetFileName(trimmed);
            if (string.Equals(leaf, Program.AppName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请不要直接选择 Folia-Lite 文件夹；请选择它的上一级目录，安装器会自动创建 Folia-Lite 文件夹。");
            var final = Path.GetFullPath(Path.Combine(parent, Program.AppName));
            var root = (Path.GetPathRoot(final) ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(final.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("安装目录不能是磁盘根目录。");
            if (File.Exists(final)) throw new InvalidOperationException("安装路径已存在同名文件，无法创建文件夹：" + final);
            return final;
        }

        internal static bool Install(string selectedDir, Action<int, string> progress)
        {
            string finalDir;
            return Install(selectedDir, progress, out finalDir);
        }

        internal static bool Install(string selectedDir, Action<int, string> progress, out string finalDir)
        {
            finalDir = ResolveInstallDir(selectedDir);
            var targetDir = finalDir;
            Directory.CreateDirectory(targetDir);
            var installed = new List<string>();
            // 若已有旧清单：保留其中登记的相对路径，升级后仍可卸载干净；绝不枚举目录，
            // 因此用户自己放入的额外文件永远不会进入安装清单。
            installed.AddRange(ReadManifestEntries(targetDir, ManifestName));
            var files = 0;
            using (var embedded = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmbeddedPayloadName))
            {
                if (embedded != null)
                {
                    try { files = ExtractEmbeddedPayload(embedded, targetDir, progress, installed); }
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
                        installed.Add(relative);
                        index += 1;
                        if (progress != null) progress((int)(index * 100L / total), relative);
                    }
                    files = legacyFiles.Length;
                }
            }

            var setupExe = Assembly.GetExecutingAssembly().Location;
            var uninstaller = Path.Combine(targetDir, "Uninstall.exe");
            try { File.Copy(setupExe, uninstaller, true); installed.Add("Uninstall.exe"); } catch { }

            // 安装清单是卸载器的唯一删除依据：只列本次安装和旧清单登记过的相对路径。
            var manifestLines = new List<string> { ManifestHeader };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in installed)
            {
                var normalized = NormalizeRelativePath(entry);
                if (normalized != null && seen.Add(normalized)) manifestLines.Add(normalized);
            }
            if (seen.Add(ManifestName)) manifestLines.Add(ManifestName);
            try
            {
                File.WriteAllText(Path.Combine(targetDir, ManifestName), string.Join("\n", manifestLines) + "\n", new UTF8Encoding(false));
            }
            catch (Exception error)
            {
                Log("manifest write failed: " + error);
                MessageBox.Show("无法写入安装清单，安装已停止：\n" + error.Message, Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }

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

        private static int ExtractEmbeddedPayload(Stream stream, string targetDir, Action<int, string> progress, List<string> installed)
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
                    installed.Add(relative);
                    index += 1;
                    if (progress != null) progress((int)(index * 100L / total), relative);
                }
                return total;
            }
        }

        private static string NormalizeRelativePath(string relative)
        {
            if (string.IsNullOrWhiteSpace(relative)) return null;
            var value = relative.Trim().Replace('/', '\\');
            if (Path.IsPathRooted(value)) return null;
            var parts = value.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return null;
            foreach (var part in parts)
            {
                if (part == "." || part == "..") return null;
            }
            return string.Join("\\", parts);
        }

        private static List<string> ReadManifestEntries(string targetDir, string manifestName)
        {
            var result = new List<string>();
            try
            {
                var manifestPath = Path.Combine(targetDir, manifestName);
                if (!File.Exists(manifestPath)) return result;
                var lines = File.ReadAllLines(manifestPath);
                if (lines.Length == 0 || !lines[0].TrimStart('\uFEFF').StartsWith(ManifestHeader, StringComparison.Ordinal)) return result;
                for (var i = 1; i < lines.Length; i++)
                {
                    var line = lines[i].Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                    var normalized = NormalizeRelativePath(line);
                    if (normalized != null) result.Add(normalized);
                }
            }
            catch { }
            return result;
        }

        private static bool SamePath(string a, string b)
        {
            try
            {
                var left = Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var right = Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static bool ShortcutPointsInto(string linkPath, string installRoot)
        {
            try
            {
                if (!File.Exists(linkPath)) return false;
                var type = Type.GetTypeFromProgID("WScript.Shell");
                if (type == null) return false;
                var shell = Activator.CreateInstance(type);
                var shortcut = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { linkPath });
                var target = Convert.ToString(shortcut.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null));
                if (string.IsNullOrEmpty(target)) return false;
                var full = Path.GetFullPath(target);
                return full.StartsWith(installRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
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

        /// <summary>
        /// 只删除 install-manifest.txt 登记的文件、指向本安装目录的快捷方式和本程序的卸载项。
        /// 绝不递归删除目录：用户/其它程序放在安装目录里的额外文件必须保留。
        /// </summary>
        internal static bool Uninstall(string targetDir, out string message)
        {
            message = "";
            try
            {
                var root = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var volumeRoot = (Path.GetPathRoot(root) ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (root.Length == 0 || root.Length <= 3 || string.Equals(root, volumeRoot, StringComparison.OrdinalIgnoreCase))
                {
                    message = "安装目录异常（不能是磁盘根目录），已取消卸载，未删除任何文件。";
                    return false;
                }
                var manifestPath = Path.Combine(root, ManifestName);
                if (!File.Exists(manifestPath))
                {
                    message = "找不到安装清单 " + ManifestName + "，已取消卸载，未删除任何文件。";
                    return false;
                }
                var lines = File.ReadAllLines(manifestPath);
                if (lines.Length == 0 || !lines[0].TrimStart('\uFEFF').StartsWith(ManifestHeader, StringComparison.Ordinal))
                {
                    message = "安装清单格式不正确，已取消卸载，未删除任何文件。";
                    return false;
                }
                var prefix = root + Path.DirectorySeparatorChar;
                var self = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
                var removed = 0;
                var failed = 0;
                var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 1; i < lines.Length; i++)
                {
                    var relative = NormalizeRelativePath(lines[i]);
                    if (relative == null) continue;
                    var full = Path.GetFullPath(Path.Combine(root, relative));
                    if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(full, self, StringComparison.OrdinalIgnoreCase)) continue;
                    if (Directory.Exists(full)) continue;
                    var parent = Path.GetDirectoryName(full);
                    while (!string.IsNullOrEmpty(parent) && parent.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        directories.Add(parent);
                        parent = Path.GetDirectoryName(parent);
                    }
                    if (!File.Exists(full)) continue;
                    try
                    {
                        File.SetAttributes(full, FileAttributes.Normal);
                        File.Delete(full);
                        removed += 1;
                    }
                    catch (Exception error)
                    {
                        failed += 1;
                        Log("uninstall delete failed: " + full + " " + error.Message);
                    }
                }

                try
                {
                    var desktopLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), Program.AppName + ".lnk");
                    if (ShortcutPointsInto(desktopLink, root)) File.Delete(desktopLink);
                }
                catch { }
                var startMenuDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Program.AppName);
                var startMenuLink = Path.Combine(startMenuDir, Program.AppName + ".lnk");
                try { if (ShortcutPointsInto(startMenuLink, root)) File.Delete(startMenuLink); } catch { }

                var deleteRegistry = false;
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(Program.UninstallKey, false))
                    {
                        var location = key == null ? null : key.GetValue("InstallLocation") as string;
                        if (key != null && (string.IsNullOrEmpty(location) || SamePath(location, root))) deleteRegistry = true;
                    }
                    if (deleteRegistry) Registry.CurrentUser.DeleteSubKeyTree(Program.UninstallKey, false);
                }
                catch { }

                // 只删空目录（非递归）。有用户文件/其它文件时 Directory.Delete(..., false) 会抛错，
                // 该目录和文件原样保留。
                foreach (var directory in directories.OrderByDescending(d => d.Length))
                {
                    try { if (Directory.Exists(directory)) Directory.Delete(directory, false); } catch { }
                }
                try
                {
                    if (Directory.Exists(startMenuDir) && Directory.GetFileSystemEntries(startMenuDir).Length == 0)
                        Directory.Delete(startMenuDir, false);
                }
                catch { }
                message = "已删除 " + removed + " 个安装清单登记的文件"
                    + (failed > 0 ? "；有 " + failed + " 个文件未能删除（可能仍被占用），请关闭相关程序后手动删除。" : "。")
                    + "未登记的文件一律保留。";
                Log("uninstall: " + root + " removed=" + removed + " failed=" + failed);
                return true;
            }
            catch (Exception error)
            {
                message = "卸载失败：" + error.Message;
                Log("uninstall failed: " + error);
                return false;
            }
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
        private readonly Label finalDirLabel;
        private readonly Label status;
        private readonly Label webViewLabel;
        private readonly Button installButton;
        private readonly Button browseButton;
        private readonly Button webViewButton;
        private readonly ProgressBar progress;
        private readonly CheckBox launchBox;

        internal SetupForm(string initialParentDir)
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
                Text = "Windows 版 Folia-Lite：原版歌词界面 + PlayerCap hook。安装到当前用户目录，不需要管理员权限。\n安装器会在你选择的目录下创建 Folia-Lite 文件夹，再安装进去。",
                Location = new Point(30, 62),
                Size = new Size(500, 42),
                ForeColor = Color.FromArgb(90, 90, 100),
            });

            Controls.Add(new Label { Text = "选择安装目录（安装器会在其中创建 Folia-Lite 文件夹）", Location = new Point(30, 108), AutoSize = true });
            dirBox = new TextBox { Text = initialParentDir, Location = new Point(30, 132), Width = 380 };
            dirBox.TextChanged += (sender, args) => UpdateInstallPreview();
            Controls.Add(dirBox);
            browseButton = new Button { Text = "浏览…", Location = new Point(420, 130), Size = new Size(100, 28) };
            browseButton.Click += (sender, args) =>
            {
                using (var dialog = new FolderBrowserDialog())
                {
                    dialog.Description = "选择 Folia-Lite 的上级目录；安装器会在其中自动创建 Folia-Lite 文件夹。";
                    dialog.SelectedPath = dirBox.Text;
                    if (dialog.ShowDialog() == DialogResult.OK) dirBox.Text = dialog.SelectedPath;
                }
            };
            Controls.Add(browseButton);

            finalDirLabel = new Label
            {
                Text = "",
                Location = new Point(30, 166),
                Size = new Size(500, 24),
                AutoEllipsis = true,
                ForeColor = Color.FromArgb(30, 120, 70),
            };
            Controls.Add(finalDirLabel);

            webViewLabel = new Label
            {
                Text = Installer.HasWebView2() ? "✓ 已安装 WebView2 运行时" : "! 未检测到 WebView2 运行时（Folia-Lite 需要它）",
                Location = new Point(30, 200),
                Size = new Size(360, 24),
                ForeColor = Installer.HasWebView2() ? Color.FromArgb(30, 140, 70) : Color.FromArgb(190, 70, 40),
            };
            Controls.Add(webViewLabel);

            webViewButton = new Button
            {
                Text = "下载并安装 WebView2",
                Location = new Point(400, 196),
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
            status = new Label { Text = "", Location = new Point(30, 260), Size = new Size(490, 24), ForeColor = Color.FromArgb(110, 110, 120) };
            Controls.Add(status);

            launchBox = new CheckBox { Text = "安装完成后启动 Folia-Lite", Location = new Point(30, 294), AutoSize = true, Checked = true };
            Controls.Add(launchBox);

            installButton = new Button
            {
                Text = "开始安装",
                Location = new Point(330, 334),
                Size = new Size(190, 40),
                BackColor = Color.FromArgb(28, 28, 34),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
            };
            installButton.Click += (sender, args) => StartInstall();
            Controls.Add(installButton);
            UpdateInstallPreview();
        }

        private void UpdateInstallPreview()
        {
            try
            {
                var parent = dirBox.Text.Trim();
                if (parent.Length == 0)
                {
                    finalDirLabel.ForeColor = Color.FromArgb(190, 70, 40);
                    finalDirLabel.Text = "请选择安装目录。";
                    return;
                }
                var target = Installer.ResolveInstallDir(parent);
                finalDirLabel.ForeColor = Color.FromArgb(30, 120, 70);
                finalDirLabel.Text = "将安装到：" + target;
            }
            catch (Exception error)
            {
                finalDirLabel.ForeColor = Color.FromArgb(190, 70, 40);
                finalDirLabel.Text = "无法使用此目录：" + error.Message;
            }
        }

        private void StartInstall()
        {
            var parent = dirBox.Text.Trim();
            if (string.IsNullOrEmpty(parent))
            {
                MessageBox.Show("请选择安装目录。", Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string target;
            try { target = Installer.ResolveInstallDir(parent); }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // 旧版（<=0.0.4）允许直接装到所选目录；若所选目录本身像旧安装根，提醒用户旧卸载器仍危险。
            try
            {
                if (File.Exists(Path.Combine(parent, "Uninstall.exe")) && File.Exists(Path.Combine(parent, "Folia-Lite.exe")))
                {
                    MessageBox.Show("所选目录里还留着旧版的 Folia-Lite.exe / Uninstall.exe。\n旧版卸载器可能会递归删除这个目录，请不要再使用它。\n\n新版会安装到子目录：\n" + target + "\n\n安装完成后请手动删除旧版文件（或至少删除旧版 Uninstall.exe）。", Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch { }
            try
            {
                if (Directory.Exists(target) && Directory.GetFileSystemEntries(target).Length > 0)
                {
                    if (MessageBox.Show("目录已存在：\n" + target + "\n\n继续安装会覆盖程序文件，但不会删除目录里的其它文件。是否继续？", Program.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                }
            }
            catch { }
            installButton.Enabled = false;
            browseButton.Enabled = false;
            progress.Visible = true;
            var ok = false;
            var installedDir = target;
            var thread = new Thread(() =>
            {
                try
                {
                    string resolved;
                    ok = Installer.Install(parent, (percent, file) =>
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
                    }, out resolved);
                    if (ok && !string.IsNullOrEmpty(resolved)) installedDir = resolved;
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
                status.Text = "安装完成：" + installedDir;
                if (launchBox.Checked)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo { FileName = Path.Combine(installedDir, "Folia-Lite.exe"), WorkingDirectory = installedDir, UseShellExecute = true });
                    }
                    catch { }
                }
                MessageBox.Show("安装完成。\n\n安装位置：" + installedDir + "\n开始菜单和桌面快捷方式已创建。\n\n卸载时只删除安装清单登记的文件，不会删除你自己放入的文件。", Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();
            };
            timer.Start();
        }
    }
}
