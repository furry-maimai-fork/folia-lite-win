// shell/native/Media.cs
// 系统媒体：常驻 Windows PowerShell 轮询 SMTC（脚本沿用 smtc-bridge），再把快照翻成曲目/进度。
// 没有 Node，也没有 WinRT 投影依赖；PowerShell 是 Windows 自带组件。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace FoliaLite.Native
{
    internal sealed class MediaSnapshot
    {
        public long At;
        public bool HasSession;
        public string Source = "";
        public string Status = "";
        public string Title = "";
        public string Artist = "";
        public string Album = "";
        public long DurationMs;
        public long PositionMs;
        public long LastUpdatedMs;
        public double Rate = 1;
        public bool HasThumbnail;
        public bool HasTimeline;

        private static double NormalizeRate(double rate) => rate > 0.2 && rate < 5 ? rate : 1;

        public static MediaSnapshot FromJson(Dictionary<string, object> json)
        {
            if (json == null) return null;
            var snapshot = new MediaSnapshot
            {
                At = Json.Long(json, "at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                HasSession = Json.Flag(json, "hasSession"),
                Source = Json.Str(json, "source").Trim(),
                Status = Json.Str(json, "status", "Unknown"),
                Title = Json.Str(json, "title").Trim(),
                Artist = Json.Str(json, "artist").Trim(),
                Album = Json.Str(json, "album").Trim(),
                DurationMs = Math.Max(0, Json.Long(json, "durationMs")),
                PositionMs = Math.Max(0, Json.Long(json, "positionMs")),
                LastUpdatedMs = Json.Long(json, "lastUpdatedMs"),
                Rate = NormalizeRate(Json.Num(json, "rate", 1)),
                HasThumbnail = Json.Flag(json, "hasThumbnail"),
                HasTimeline = Json.Flag(json, "hasTimeline"),
            };
            if (snapshot.LastUpdatedMs < 946684800000L) snapshot.LastUpdatedMs = 0;
            return snapshot;
        }
    }

    internal sealed class SmtcWatcher : IDisposable
    {
        private readonly string scriptDir;
        private Process process;
        private volatile MediaSnapshot snapshot;
        private long lastSnapshotTicks;
        private int stopping;
        private Timer restartTimer;

        public SmtcWatcher(string scriptDir) { this.scriptDir = scriptDir; }

        public event Action<MediaSnapshot> Snapshot;
        public event Action<string> Log;

        public MediaSnapshot Current => snapshot;

        public void Start()
        {
            if (process != null) return;
            Interlocked.Exchange(ref stopping, 0);
            var script = Path.Combine(scriptDir, "ps", "smtc-watch.ps1");
            try
            {
                var info = new ProcessStartInfo
                {
                    FileName = ResolvePowerShell(),
                    Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + script + "\" -IntervalMs 450 -ExcludeAppId top.izuna.foliamajor",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                var child = new Process { StartInfo = info, EnableRaisingEvents = true };
                child.OutputDataReceived += (sender, args) => OnLine(args.Data);
                child.ErrorDataReceived += (sender, args) => { if (!string.IsNullOrWhiteSpace(args.Data)) Log?.Invoke("[smtc] " + args.Data.Trim()); };
                child.Exited += (sender, args) => { if (Volatile.Read(ref stopping) == 0) ScheduleRestart(); };
                child.Start();
                child.BeginOutputReadLine();
                child.BeginErrorReadLine();
                process = child;
            }
            catch (Exception error)
            {
                Log?.Invoke("[smtc] 启动失败 " + error.Message);
                ScheduleRestart();
            }
        }

        private static string ResolvePowerShell()
        {
            var systemRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? "C:\\Windows";
            var full = Path.Combine(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            return File.Exists(full) ? full : "powershell.exe";
        }

        private void ScheduleRestart()
        {
            if (Volatile.Read(ref stopping) != 0) return;
            restartTimer?.Dispose();
            restartTimer = new Timer(state =>
            {
                if (Volatile.Read(ref stopping) == 0)
                {
                    process = null;
                    Start();
                }
            }, null, 2000, Timeout.Infinite);
        }

        private void OnLine(string line)
        {
            var text = (line ?? string.Empty).Trim();
            if (!text.StartsWith("{")) return;
            var json = Json.ParseObject(text);
            if (json == null) return;
            var type = Json.Str(json, "type");
            if (type != "snapshot") return;
            var parsed = MediaSnapshot.FromJson(json);
            if (parsed == null) return;
            snapshot = parsed;
            lastSnapshotTicks = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            try { Snapshot?.Invoke(parsed); } catch { }
        }

        public void Restart()
        {
            Stop();
            Interlocked.Exchange(ref stopping, 0);
            Start();
        }

        public void Stop()
        {
            Interlocked.Exchange(ref stopping, 1);
            restartTimer?.Dispose();
            restartTimer = null;
            var child = process;
            process = null;
            try { child?.Kill(); } catch { }
        }

        public void Dispose() => Stop();

        /// <summary>一次性取封面；脚本写文件，返回是否成功。</summary>
        public bool ExtractCover(string sourceAppId, string outFile)
        {
            if (string.IsNullOrEmpty(sourceAppId)) return false;
            var script = Path.Combine(scriptDir, "ps", "smtc-thumb.ps1");
            return RunScript(script, "-SourceAppId \"" + sourceAppId + "\" -OutFile \"" + outFile + "\"", 12000, out _);
        }

        public bool Control(string action, long seekMs, string sourceAppId)
        {
            string script;
            string args;
            if (action == "seek")
            {
                script = Path.Combine(scriptDir, "ps", "smtc-seek.ps1");
                args = "-PositionMs " + Math.Max(0, seekMs);
            }
            else
            {
                script = Path.Combine(scriptDir, "ps", "smtc-control.ps1");
                var mapped = action == "prev" ? "previous" : action;
                args = "-Action " + mapped;
            }
            if (!string.IsNullOrEmpty(sourceAppId)) args += " -SourceAppId \"" + sourceAppId + "\"";
            return RunScript(script, args, 8000, out _);
        }

        private bool RunScript(string script, string arguments, int timeoutMs, out string stdout)
        {
            stdout = string.Empty;
            try
            {
                var info = new ProcessStartInfo
                {
                    FileName = ResolvePowerShell(),
                    Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + script + "\" " + arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                using (var child = Process.Start(info))
                {
                    var output = child.StandardOutput.ReadToEnd();
                    child.WaitForExit(timeoutMs);
                    stdout = output;
                    return output.Contains("\"ok\":true") || output.Contains("\"ok\": true");
                }
            }
            catch (Exception error)
            {
                Log?.Invoke("[smtc] " + error.Message);
                return false;
            }
        }
    }

    internal sealed class MediaTrack
    {
        public string Key = "";
        public string Title = "";
        public string Artist = "";
        public string Album = "";
        public long Duration;
        public string Cover = "";
    }

    internal sealed class MediaService : IDisposable
    {
        private readonly string coverDir;
        private readonly SmtcWatcher watcher;
        private MediaSnapshot snapshot;
        private MediaTrack track;
        private MediaTrack previous;
        private string coverKey = "";
        private volatile bool playing;
        private double speed = 1;

        public MediaService(string scriptRoot, string appRoot, Action<string> log)
        {
            coverDir = Path.Combine(appRoot, "covers");
            Directory.CreateDirectory(coverDir);
            watcher = new SmtcWatcher(scriptRoot);
            watcher.Log += log;
            watcher.Snapshot += OnSnapshot;
        }

        public MediaTrack Current => track;
        public MediaTrack Previous => previous;
        public bool IsPlaying => playing;
        public double Speed => speed;

        public void Start() => watcher.Start();
        public void Dispose() => watcher.Dispose();

        private void OnSnapshot(MediaSnapshot value)
        {
            snapshot = value;
            if (!value.HasSession)
            {
                track = null;
                previous = null;
                playing = false;
                coverKey = "";
                return;
            }
            playing = value.Status == "Playing";
            speed = value.Rate;
            var key = KeyOf(value);
            if (track == null || track.Key != key)
            {
                previous = track;
                track = new MediaTrack
                {
                    Key = key,
                    Title = string.IsNullOrEmpty(value.Title) ? "未知歌曲" : value.Title,
                    Artist = value.Artist,
                    Album = value.Album,
                    Duration = value.DurationMs,
                };
                coverKey = value.HasThumbnail ? key : "";
                if (value.HasThumbnail) FetchCover(value, key);
            }
            else if (!string.IsNullOrEmpty(value.Title))
            {
                track.Title = value.Title;
            }
        }

        private static string KeyOf(MediaSnapshot value)
        {
            var title = value.Title.ToLowerInvariant();
            var artist = value.Artist.ToLowerInvariant();
            var bucket = value.DurationMs > 0 ? (value.DurationMs / 2000).ToString() : "x";
            var raw = value.Source + "|" + title + "|" + artist + "|" + bucket;
            using (var sha = System.Security.Cryptography.SHA1.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
                var builder = new StringBuilder(16);
                for (var index = 0; index < 8; index += 1) builder.Append(hash[index].ToString("x2"));
                return builder.ToString();
            }
        }

        private void FetchCover(MediaSnapshot value, string key)
        {
            var output = Path.Combine(coverDir, key + ".img");
            System.Threading.Tasks.Task.Run(() =>
            {
                if (!watcher.ExtractCover(value.Source, output)) return;
                if (new FileInfo(output).Length == 0) return;
                var current = track;
                if (current != null && current.Key == key) current.Cover = "https://folia.local/__cover/" + key;
            });
        }

        public long PositionMs()
        {
            var value = snapshot;
            if (value == null || !value.HasSession) return 0;
            var position = (double)value.PositionMs;
            if (playing && value.HasTimeline && value.LastUpdatedMs > 0)
            {
                var baseTime = Math.Max(value.LastUpdatedMs, value.At);
                position += Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - baseTime) * value.Rate;
            }
            var duration = (double)value.DurationMs;
            if (duration > 0) position = Math.Min(position, duration);
            return (long)Math.Max(0, position);
        }

        public string QueueJson()
        {
            var current = track;
            if (current == null) return "{\"entries\":[],\"cursor\":0,\"error\":\"\"}";
            var entry = new JsonObjectBuilder()
                .Str("key", current.Key)
                .Str("title", current.Title)
                .Str("artist", current.Artist)
                .Str("album", current.Album)
                .Num("duration", current.Duration)
                .Str("packageName", snapshot?.Source ?? "")
                .Str("cover", current.Cover)
                .ToString();
            return new JsonObjectBuilder()
                .Raw("entries", new JsonArrayBuilder().Raw(entry).ToString())
                .Num("cursor", 0)
                .Str("error", "")
                .ToString();
        }

        public void Control(string action, long seekMs)
        {
            var source = snapshot?.Source ?? "";
            System.Threading.Tasks.Task.Run(() => watcher.Control(action, seekMs, source));
        }

        public string LastSource => snapshot?.Source ?? "";
    }
}