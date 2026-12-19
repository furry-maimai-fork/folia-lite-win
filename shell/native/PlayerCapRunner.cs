// shell/native/PlayerCapRunner.cs
// 内置 PlayerCap 的启动/生命周期管理：
//   - 随安装包附带 third_party/PlayerCap -> dist/playerCap
//   - 首次启动询问一次（玩家可以拒绝），之后自动在后台启动；也可用 settings.playerCapConsent 控制
//   - 只在本机默认地址没有服务时启动；已有外部 PlayerCap 时直接复用，不重复拉起
//   - 应用退出时结束由本应用启动的 PlayerCap 进程树；用户自己启动的进程不动
// PlayerCap 是第三方 MIT 组件，有独立更新与匿名统计；详见 playerCap/README.md 与 THIRD_PARTY_NOTICES.md。

using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Windows.Forms;

namespace FoliaLite.Native
{
    internal sealed class PlayerCapRunner : IDisposable
    {
        private readonly string appRoot;
        private readonly Settings settings;
        private readonly Action<string> log;
        private readonly Func<IWin32Window> owner;
        private readonly object gate = new object();

        private Process process;
        private bool startedByUs;
        private bool disposed;
        private bool startAttempted;
        private string lastResult = "not-started";

        public PlayerCapRunner(string appRoot, Settings settings, Action<string> log = null, Func<IWin32Window> owner = null)
        {
            this.appRoot = appRoot;
            this.settings = settings;
            this.log = log;
            this.owner = owner;
        }

        public string BundledExePath
        {
            get { return Path.Combine(appRoot, "playerCap", "Metabox-Nexus-PlayerCap.exe"); }
        }

        public bool StartedByUs { get { lock (gate) return startedByUs; } }
        public string LastResult { get { lock (gate) return lastResult; } }

        private void Note(string value) { lock (gate) { lastResult = value ?? ""; } }

        /// <summary>在 PlayerCapClient.Start() 之前调用。同步执行，可能显示一次性的同意框。</summary>
        public void EnsureStarted()
        {
            lock (gate)
            {
                if (startAttempted || disposed) return;
                startAttempted = true;
            }

            try
            {
                var exe = BundledExePath;
                if (!File.Exists(exe))
                {
                    Log("[playercap] bundled executable not found: " + exe);
                    Note("no-exe");
                    return;
                }
                exe = PrepareRuntimeExecutable(exe);

                var auto = Environment.GetEnvironmentVariable("FOLIA_PLAYERCAP_AUTOSTART");
                if (!string.IsNullOrEmpty(auto) && (auto == "0" || auto.Equals("false", StringComparison.OrdinalIgnoreCase) || auto.Equals("off", StringComparison.OrdinalIgnoreCase)))
                {
                    Log("[playercap] bundled autostart disabled by FOLIA_PLAYERCAP_AUTOSTART");
                    Note("autostart-disabled-by-env");
                    return;
                }

                var target = ResolveHost();
                if (target.Length == 0) { Note("host-disabled"); return; }
                string h; int port;
                if (!SplitHost(target, out h, out port))
                {
                    Log("[playercap] unsupported host (not starting bundled): " + target);
                    Note("bad-host:" + target);
                    return;
                }
                if (!IsLoopback(h))
                {
                    Log("[playercap] external host configured; bundled autostart skipped: " + target);
                    Note("external-host:" + target);
                    return;
                }

                // 已有服务（用户自己启动的 PlayerCap，或上个实例残留）在监听：直接复用。
                if (IsTcpReachable(h, port, 350))
                {
                    Log("[playercap] service already listening at " + target + "; using it without starting another");
                    Note("existing-service:" + target);
                    return;
                }
                // 上次退出时保留的 PlayerCap 可能还在隐私倒计时/更新检查，尚未开端口。
                // 看到它的进程就直接等客户端轮询重连，不再拉起第二个实例。
                if (PlayerCapProcessExists())
                {
                    Log("[playercap] existing PlayerCap process is starting; waiting for its service instead of duplicating");
                    Note("existing-process:" + target);
                    return;
                }

                if (!EnsureConsent()) { Note("consent-no"); return; }

                StartProcess(exe, target);
                Note("started:" + target);
            }
            catch (Exception error)
            {
                Log("[playercap] bundled start failed: " + error.Message);
                Note("error:" + error.ToString());
            }
        }

        private bool EnsureConsent()
        {
            var raw = (settings != null ? settings.Str("playerCapConsent", "") : "").Trim();
            if (raw.Equals("false", StringComparison.OrdinalIgnoreCase) || raw == "0" || raw.Equals("no", StringComparison.OrdinalIgnoreCase))
            {
                Log("[playercap] bundled autostart disabled by playerCapConsent=false");
                return false;
            }
            if (raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw == "1" || raw.Equals("yes", StringComparison.OrdinalIgnoreCase)) return true;

            var text =
                "Folia-Lite 可以内置启动 PlayerCap（开源第三方组件 v4.0.11），从汽水音乐、网易云、QQ 音乐等播放器读取逐字歌词、进度与频谱。\n\n" +
                "PlayerCap 会作为独立后台服务运行；为了接入播放器，它可能会重启正在运行的汽水音乐等播放器，并在首次启动时显示约 10 秒的隐私提示（写入日志）。按其默认设置，它会检查更新并上报匿名使用统计与崩溃诊断（详见 playerCap/README.md）。部分播放器需要以管理员身份运行 Folia-Lite 才能读取。\n\n" +
                "是否启用内置 PlayerCap？\n选「否」仍可使用 Windows 媒体会话 + 在线歌词匹配；之后可删除 settings.json 中的 playerCapConsent，或将其改为 true 来重新开启。";
            var result = MessageBox.Show(OwnerWindow(), text, "Folia-Lite · 内置 PlayerCap",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
            var yes = result == DialogResult.Yes;
            try { settings.SetFlag("playerCapConsent", yes); } catch { }
            Log("[playercap] consent prompt result: " + (yes ? "yes" : "no"));
            return yes;
        }

        private IWin32Window OwnerWindow()
        {
            try { return owner != null ? owner() : null; }
            catch { return null; }
        }

        // DSH/受限工作区目录上的 ACL 会让 PlayerCap 看不到汽水进程。默认把 bundled 的 PlayerCap
        // 复制到 %TEMP%\Folia-Lite-Win\PlayerCap 再启动（正常安装路径也照样可用）。
        // FOLIA_PLAYERCAP_EXE 可指定一个已在可运行位置的 exe（调试/自定义部署）。
        private string PrepareRuntimeExecutable(string bundled)
        {
            try
            {
                var overrideExe = Environment.GetEnvironmentVariable("FOLIA_PLAYERCAP_EXE");
                if (!string.IsNullOrWhiteSpace(overrideExe) && File.Exists(overrideExe))
                {
                    Log("[playercap] using FOLIA_PLAYERCAP_EXE: " + overrideExe);
                    return overrideExe;
                }
                var sourceDir = Path.GetDirectoryName(bundled);
                var stageDir = Path.Combine(Path.GetTempPath(), "Folia-Lite-Win", "PlayerCap");
                Directory.CreateDirectory(stageDir);
                var stageExe = Path.Combine(stageDir, Path.GetFileName(bundled));
                var needCopy = !File.Exists(stageExe) || IsNewerVersion(bundled, stageExe);
                if (needCopy)
                {
                    foreach (var sourceFile in Directory.GetFiles(sourceDir))
                    {
                        var name = Path.GetFileName(sourceFile);
                        var dest = Path.Combine(stageDir, name);
                        if (string.Equals(name, "config.yml", StringComparison.OrdinalIgnoreCase) && File.Exists(dest)) continue;
                        File.Copy(sourceFile, dest, true);
                    }
                }
                if (File.Exists(stageExe))
                {
                    Log("[playercap] staged runtime: " + stageExe);
                    Note("staged:" + stageExe);
                    return stageExe;
                }
            }
            catch (Exception error)
            {
                Log("[playercap] runtime stage failed (falling back to bundled exe): " + error.Message);
            }
            return bundled;
        }

        private static bool IsNewerVersion(string candidate, string installed)
        {
            try
            {
                var a = FileVersionInfo.GetVersionInfo(candidate).FileVersion;
                var b = FileVersionInfo.GetVersionInfo(installed).FileVersion;
                Version va, vb;
                if (Version.TryParse(a, out va) && Version.TryParse(b, out vb)) return va > vb;
            }
            catch { }
            return false;
        }

        private static bool PlayerCapProcessExists()
        {
            try
            {
                var processes = Process.GetProcessesByName("Metabox-Nexus-PlayerCap");
                var found = processes.Length > 0;
                foreach (var item in processes) { try { item.Dispose(); } catch { } }
                return found;
            }
            catch { return false; }
        }

        private bool KeepRunningOnExit()
        {
            try { return settings == null || settings.Flag("playerCapKeepRunning", true); }
            catch { return true; }
        }

        private void StartProcess(string exe, string target)
        {
            var dir = Path.GetDirectoryName(exe);
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "-addr " + target,
                WorkingDirectory = dir,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (s, e) => { if (e.Data != null) Log("[playercap] " + e.Data); };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) Log("[playercap:err] " + e.Data); };
            p.Exited += (s, e) => { try { Log("[playercap] process exited (code " + p.ExitCode + ")"); } catch { } };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            lock (gate) { process = p; startedByUs = true; }
            Log("[playercap] started bundled service at " + target + " (pid " + p.Id + ")");
        }

        public void Dispose()
        {
            Process p = null;
            bool kill;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                p = process;
                kill = startedByUs && p != null && !KeepRunningOnExit();
                process = null;
                startedByUs = false;
            }
            if (!kill)
            {
                if (p != null) Log("[playercap] leaving the managed service running for an instant next launch");
                return;
            }
            try
            {
                if (!p.HasExited)
                {
                    // 结束整棵进程树：PlayerCap 自动更新时可能出现父子两进程。
                    var psi = new ProcessStartInfo("taskkill", "/PID " + p.Id + " /T /F")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    using (var tk = Process.Start(psi))
                    {
                        if (tk != null) { try { tk.WaitForExit(1500); } catch { } }
                    }
                }
            }
            catch { }
            try { if (!p.HasExited) p.Kill(); } catch { }
            try { p.Dispose(); } catch { }
        }

        private string ResolveHost()
        {
            var env = Environment.GetEnvironmentVariable("FOLIA_PLAYERCAP_HOST");
            if (!string.IsNullOrWhiteSpace(env)) return NormalizeHost(env);
            var set = settings != null ? settings.Str("playerCapHost", "") : "";
            if (!string.IsNullOrWhiteSpace(set)) return NormalizeHost(set);
            return PlayerCapClient.DefaultHost;
        }

        private static string NormalizeHost(string raw)
        {
            var value = (raw ?? "").Trim();
            if (value.Length == 0 || value == "off" || value == "none") return "";
            if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) value = value.Substring(7);
            else if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) value = value.Substring(8);
            else if (value.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)) value = value.Substring(5);
            else if (value.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)) value = value.Substring(6);
            var slash = value.IndexOf('/');
            if (slash >= 0) value = value.Substring(0, slash);
            value = value.Trim();
            if (value.Length == 0) return "";
            if (value.IndexOf(':') < 0) value += ":8765";
            return value;
        }

        private static bool SplitHost(string target, out string host, out int port)
        {
            host = ""; port = 8765;
            if (string.IsNullOrEmpty(target)) return false;
            var text = target.Trim();
            if (text.StartsWith("[", StringComparison.Ordinal))
            {
                var end = text.IndexOf(']');
                if (end <= 0) return false;
                host = text.Substring(1, end - 1);
                if (end + 1 < text.Length && text[end + 1] == ':')
                {
                    if (!int.TryParse(text.Substring(end + 2), out port)) return false;
                }
            }
            else
            {
                var colon = text.LastIndexOf(':');
                if (colon >= 0)
                {
                    host = text.Substring(0, colon);
                    if (!int.TryParse(text.Substring(colon + 1), out port)) return false;
                }
                else host = text;
            }
            return host.Length > 0 && port > 0 && port < 65536;
        }

        private static bool IsLoopback(string host)
        {
            var h = (host ?? "").Trim().ToLowerInvariant();
            return h == "127.0.0.1" || h == "localhost" || h == "::1";
        }

        private static bool IsTcpReachable(string host, int port, int timeoutMs)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    var ar = client.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return false;
                    client.EndConnect(ar);
                    return true;
                }
            }
            catch { return false; }
        }

        private void Log(string message)
        {
            try { if (log != null) log(message ?? ""); } catch { }
        }
    }
}
