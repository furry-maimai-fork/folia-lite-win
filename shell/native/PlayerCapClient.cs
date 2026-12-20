// shell/native/PlayerCapClient.cs
// 通用外部播放器接入：Metabox-Nexus-PlayerCap（默认 127.0.0.1:8765）的 WebSocket 事件客户端。
// 它能从汽水音乐 / 网易云 / QQ 音乐 / 酷狗等播放器拿到逐字歌词与实时进度；服务未运行时静默退回 SMTC + 在线匹配。
// 协议来自 folia-major 的 src/types/playerCap.ts / playerCapSession.ts / playerCapMapping.ts（黑盒消费，不依赖其实现）。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace FoliaLite.Native
{
    internal sealed class PlayerCapClient : IDisposable
    {
        public const string DefaultHost = "127.0.0.1:8765";
        private const int LyricRevisionBase = 2000000;
        private const int MaxMessageBytes = 8 * 1024 * 1024;
        private const double InterludeGapSec = 3.0;
        private const double LastLineFallbackSec = 5.0;
        private const double LyricsPendingGraceMs = 2500.0;
        private const double NewSongAllLyricsRecencyMs = 1000.0;

        private readonly Settings settings;
        private readonly string coverDir;
        private readonly Action<string> log;
        private readonly object gate = new object();

        private Thread worker;
        private CancellationTokenSource cancel;
        private ClientWebSocket socket;
        private volatile bool started;
        private volatile bool disposed;

        private string host = "";
        private bool serviceAvailable;
        private string serviceVersion = "";
        private string lastError = "";
        private bool connected;
        private string activePlayer = "";

        private bool hasTrack;
        private bool playing;
        private string trackKey = "";
        private string trackTitle = "";
        private string trackArtist = "";
        private string trackAlbum = "";
        private string trackCover = "";
        private long trackDurationMs;
        private double anchorPositionMs;
        private long anchorTicks;

        private bool hasLyrics;
        private string lyricJson = "";
        private int lyricRevision;
        private int lyricCounter;
        private int lyricLineCount;
        private bool lyricWordLevel;

        // Hook-first 歌词状态：新曲的 song_info 先到（或刚切歌）时，给 all_lyrics 一个 2.5s 的宽限窗口；
        // 窗口内 LyricsPending=true，调用方应清空旧歌词并等待 hook，窗口过后退回原生在线匹配。
        private bool lyricsPending;
        private long lyricsPendingSinceTicks;
        private bool allLyricsReceived;      // 当前曲目（或刚在 song_info 之前到达的新曲）已收到 all_lyrics
        private string songFullTitle = "";    // song_info_update.title（各播放器拼法不同，但与 all_lyrics.title 相同）
        private string allLyricsTitle = "";   // 最近一次 all_lyrics.title
        private long allLyricsTicks;          // 最近一次 all_lyrics 的 Stopwatch 时刻

        private readonly PlayerCapAudio audio;

        private bool lastLoggedAvailable;
        private string lastLoggedTrack = "";

        public PlayerCapClient(Settings settings, string dataRoot, Action<string> log = null)
        {
            this.settings = settings;
            var root = dataRoot ?? (settings != null ? settings.Root : "");
            coverDir = string.IsNullOrEmpty(root) ? "" : Path.Combine(root, "covers");
            this.log = log;
            audio = new PlayerCapAudio(ForwardSpectrum, log);
        }

        /* ================================================================ public snapshot */

        public bool IsConnected { get { lock (gate) return connected; } }
        public bool HasActiveTrack { get { lock (gate) return connected && hasTrack && trackKey.Length > 0; } }
        public bool HasLyrics { get { lock (gate) return connected && hasTrack && hasLyrics && lyricLineCount > 0; } }

        /// <summary>
        /// Hook-first 宽限窗口：有活动曲目、还没拿到 hook 歌词、还没收到该曲的 all_lyrics，且距进入 pending
        /// 未满 2500ms。all_lyrics 到达（含 count=0）/超时/清屏/断开后都为 false。
        /// </summary>
        public bool LyricsPending { get { lock (gate) return LyricsPendingLocked(NowTicks()); } }

        /// <summary>音频频谱帧（window.__foliaSpectrum 的 JSON）。在音频 reader 线程触发，回调方须自行切回 UI 线程。</summary>
        public Action<string> SpectrumFrame { get; set; }
        public bool SpectrumConnected { get { var a = audio; return a != null && a.SpectrumConnected; } }

        public string ActivePlayer { get { lock (gate) return activePlayer; } }
        public int LyricRevision { get { lock (gate) return lyricRevision; } }
        public bool IsPlaying { get { lock (gate) return playing; } }
        public double DurationMs { get { lock (gate) return trackDurationMs; } }
        public string StatusText { get { return "PlayerCap"; } }

        public string LyricStatusText
        {
            get
            {
                lock (gate)
                {
                    if (!hasLyrics || lyricLineCount <= 0) return "";
                    var name = PlayerDisplayName(activePlayer);
                    return name.Length > 0 ? "hook · " + name : "hook";
                }
            }
        }

        public MediaTrack TrackSnapshot()
        {
            lock (gate)
            {
                if (!hasTrack || trackKey.Length == 0) return null;
                return new MediaTrack
                {
                    Key = trackKey,
                    Title = trackTitle,
                    Artist = trackArtist,
                    Album = trackAlbum,
                    Duration = trackDurationMs,
                    Cover = trackCover,
                };
            }
        }

        public string TrackJson()
        {
            lock (gate)
            {
                if (!hasTrack || trackKey.Length == 0) return "null";
                var b = new JsonObjectBuilder()
                    .Str("key", trackKey)
                    .Str("title", trackTitle)
                    .Str("artist", trackArtist)
                    .Str("album", trackAlbum)
                    .Num("duration", trackDurationMs);
                if (trackCover.Length > 0) b.Str("cover", trackCover);
                return b.ToString();
            }
        }

        public string QueueJson()
        {
            lock (gate)
            {
                if (!hasTrack || trackKey.Length == 0) return "{}";
                var e = new JsonObjectBuilder()
                    .Str("key", trackKey)
                    .Str("title", trackTitle)
                    .Str("artist", trackArtist)
                    .Str("album", trackAlbum)
                    .Num("duration", trackDurationMs)
                    .Str("cover", trackCover)
                    .ToString();
                return new JsonObjectBuilder()
                    .Raw("entries", "[" + e + "]")
                    .Num("cursor", 0)
                    .Str("error", "")
                    .ToString();
            }
        }

        public string LyricJson()
        {
            lock (gate)
            {
                if (hasLyrics && lyricJson.Length > 0) return lyricJson;
                return new JsonObjectBuilder()
                    .Num("rev", lyricRevision)
                    .Str("source", "hook")
                    .Bool("manual", false)
                    .Bool("matching", false)
                    .Num("offset", 0)
                    .Bool("wordLevel", false)
                    .Str("trackKey", trackKey)
                    .Raw("lines", "[]")
                    .ToString();
            }
        }

        public string StateJson()
        {
            lock (gate)
            {
                return new JsonObjectBuilder()
                    .Bool("available", serviceAvailable)
                    .Bool("connected", connected)
                    .Str("host", host)
                    .Str("version", serviceVersion)
                    .Str("player", activePlayer)
                    .Str("trackKey", trackKey)
                    .Bool("hasLyrics", hasLyrics && lyricLineCount > 0)
                    .Bool("lyricsPending", LyricsPendingLocked(NowTicks()))
                    .Num("lyricLines", lyricLineCount)
                    .Str("error", lastError)
                    .ToString();
            }
        }

        public double PositionMs()
        {
            lock (gate) return CurrentPositionLocked(NowTicks());
        }

        private static long NowTicks() { return Stopwatch.GetTimestamp(); }

        private double CurrentPositionLocked(long nowTicks)
        {
            var position = anchorPositionMs;
            if (playing)
            {
                var elapsed = (nowTicks - anchorTicks) * 1000.0 / Stopwatch.Frequency;
                if (elapsed > 0) position += elapsed;
            }
            if (trackDurationMs > 0 && position > trackDurationMs) position = trackDurationMs;
            if (position < 0) position = 0;
            return position;
        }

        private bool LyricsPendingLocked(long now)
        {
            if (!connected || !hasTrack || trackKey.Length == 0) return false;
            if (!lyricsPending || allLyricsReceived) return false;
            if (hasLyrics && lyricLineCount > 0) return false;
            var elapsed = (now - lyricsPendingSinceTicks) * 1000.0 / Stopwatch.Frequency;
            return elapsed >= 0 && elapsed < LyricsPendingGraceMs;
        }

        private static double ElapsedMs(long fromTicks, long nowTicks)
        {
            return (nowTicks - fromTicks) * 1000.0 / Stopwatch.Frequency;
        }

        private void ForwardSpectrum(string json)
        {
            var handler = SpectrumFrame;
            if (handler == null) return;
            try { handler(json); } catch { }
        }

        private void StartAudio(string target)
        {
            try { audio.Start(target); } catch (Exception error) { Log("[playercap] audio start failed: " + (error.Message ?? "")); }
        }

        private void StopAudio()
        {
            try { audio.Stop(); } catch { }
        }

        /* ================================================================ lifecycle */

        public void Start()
        {
            if (started || disposed) return;
            started = true;
            cancel = new CancellationTokenSource();
            worker = new Thread(Run) { IsBackground = true, Name = "folia-playercap" };
            worker.Start();
        }

        public void Dispose()
        {
            disposed = true;
            try { cancel?.Cancel(); } catch { }
            var ws = socket;
            if (ws != null) { try { ws.Abort(); } catch { } }
            var a = audio;
            if (a != null) { try { a.Dispose(); } catch { } }
            var t = worker;
            if (t != null && t.IsAlive && t != Thread.CurrentThread) { try { t.Join(800); } catch { } }
        }

        private string ResolveHost()
        {
            var env = Environment.GetEnvironmentVariable("FOLIA_PLAYERCAP_HOST");
            if (!string.IsNullOrWhiteSpace(env)) return NormalizeHost(env);
            var set = settings != null ? settings.Str("playerCapHost") : "";
            if (!string.IsNullOrWhiteSpace(set)) return NormalizeHost(set);
            return DefaultHost;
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

        private sealed class ServiceInfo
        {
            public string Version = "";
        }

        private void Run()
        {
            while (!disposed)
            {
                var target = ResolveHost();
                if (target.Length == 0)
                {
                    MarkUnavailable("disabled");
                    Sleep(3000);
                    continue;
                }
                ServiceInfo info = null;
                try { info = Probe(target); } catch { }
                if (info == null)
                {
                    MarkUnavailable("unreachable");
                    Sleep(1500);
                    continue;
                }
                lock (gate)
                {
                    host = target;
                    serviceAvailable = true;
                    serviceVersion = info.Version ?? "";
                    lastError = "";
                }
                if (!lastLoggedAvailable)
                {
                    lastLoggedAvailable = true;
                    Log("[playercap] service " + (serviceVersion.Length > 0 ? ("v" + serviceVersion + " ") : "") + "at " + target);
                }
                try { RunSocket(target); }
                catch (Exception error)
                {
                    if (!disposed) { lock (gate) lastError = error.Message ?? ""; }
                }
                finally { DisconnectCleanup(target); }
                if (!disposed) Sleep(1800);
            }
        }

        private ServiceInfo Probe(string target)
        {
            var request = (HttpWebRequest)WebRequest.Create("http://" + target + "/service-status");
            request.Method = "GET";
            request.Timeout = 1800;
            request.ReadWriteTimeout = 1800;
            request.KeepAlive = false;
            request.Proxy = null;
            request.UserAgent = "Folia-Lite-Win/" + FoliaLite.Program.AppVersion;
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                if ((int)response.StatusCode < 200 || (int)response.StatusCode >= 300) return null;
                using (var stream = response.GetResponseStream())
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    var root = Json.ParseObject(reader.ReadToEnd());
                    if (root == null) return null;
                    Dictionary<string, object> data = null;
                    if (root.TryGetValue("data", out var raw)) data = raw as Dictionary<string, object>;
                    if (data == null) data = root;
                    return new ServiceInfo { Version = Json.Str(data, "version") };
                }
            }
        }

        private void RunSocket(string target)
        {
            using (var ws = new ClientWebSocket())
            {
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                try { ws.Options.Proxy = null; } catch { }
                try { ws.Options.SetRequestHeader("User-Agent", "Folia-Lite-Win/" + FoliaLite.Program.AppVersion); } catch { }
                lock (gate) socket = ws;
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token))
                {
                    var uri = new Uri("ws://" + target + "/ws");
                    ws.ConnectAsync(uri, linked.Token).GetAwaiter().GetResult();
                    lock (gate) { connected = true; lastError = ""; }
                    Log("[playercap] websocket connected " + target);
                    StartAudio(target);
                    var buffer = new byte[65536];
                    using (var message = new MemoryStream())
                    {
                        while (!disposed && ws.State == WebSocketState.Open)
                        {
                            var result = ws.ReceiveAsync(new ArraySegment<byte>(buffer), linked.Token).GetAwaiter().GetResult();
                            if (result.MessageType == WebSocketMessageType.Close) break;
                            if (result.Count > 0) message.Write(buffer, 0, result.Count);
                            if (!result.EndOfMessage)
                            {
                                if (message.Length > MaxMessageBytes) message.SetLength(0);
                                continue;
                            }
                            if (result.MessageType == WebSocketMessageType.Text)
                            {
                                var text = Encoding.UTF8.GetString(message.ToArray());
                                message.SetLength(0);
                                if (text.Length > 0) HandleMessage(text);
                            }
                            else message.SetLength(0);
                        }
                    }
                }
            }
        }

        private void DisconnectCleanup(string target)
        {
            bool wasConnected;
            bool hadLyrics;
            lock (gate)
            {
                wasConnected = connected;
                hadLyrics = hasLyrics && lyricLineCount > 0;
                connected = false;
                socket = null;
                activePlayer = "";
                hasTrack = false;
                playing = false;
                trackKey = "";
                trackTitle = "";
                trackArtist = "";
                trackAlbum = "";
                trackCover = "";
                trackDurationMs = 0;
                anchorPositionMs = 0;
                anchorTicks = NowTicks();
                hasLyrics = false;
                lyricJson = "";
                lyricLineCount = 0;
                lyricWordLevel = false;
                lyricsPending = false;
                lyricsPendingSinceTicks = 0;
                allLyricsReceived = false;
                songFullTitle = "";
                allLyricsTitle = "";
                allLyricsTicks = 0;
                if (hadLyrics) lyricRevision = LyricRevisionBase + (++lyricCounter);
                lastLoggedTrack = "";
            }
            StopAudio();
            if (wasConnected) Log("[playercap] websocket disconnected " + target);
        }

        private void MarkUnavailable(string reason)
        {
            bool had;
            lock (gate)
            {
                had = serviceAvailable || connected || hasTrack || hasLyrics;
                serviceAvailable = false;
                serviceVersion = "";
                connected = false;
                activePlayer = "";
                hasTrack = false;
                playing = false;
                trackKey = "";
                trackTitle = "";
                trackArtist = "";
                trackAlbum = "";
                trackCover = "";
                trackDurationMs = 0;
                anchorPositionMs = 0;
                anchorTicks = NowTicks();
                hasLyrics = false;
                lyricJson = "";
                lyricLineCount = 0;
                lyricWordLevel = false;
                lyricsPending = false;
                lyricsPendingSinceTicks = 0;
                allLyricsReceived = false;
                songFullTitle = "";
                allLyricsTitle = "";
                allLyricsTicks = 0;
                lastError = reason == "disabled" ? "" : "";
                lastLoggedTrack = "";
            }
            StopAudio();
            if (had && lastLoggedAvailable) Log("[playercap] service unavailable");
            lastLoggedAvailable = false;
        }

        private static void Sleep(int ms)
        {
            try { Thread.Sleep(ms); } catch { }
        }

        private void Log(string message)
        {
            try { if (log != null) log(message ?? ""); } catch { }
        }

        /* ================================================================ event handling */

        private void HandleMessage(string text)
        {
            var root = Json.ParseObject(text);
            if (root == null) return;
            var ev = root;
            if (!(root.ContainsKey("type") && root["type"] is string))
            {
                if (root.TryGetValue("data", out var envelope) && envelope is Dictionary<string, object> inner && inner.ContainsKey("type"))
                {
                    ev = inner;
                }
                else if (root.TryGetValue("type", out var typeValue) && typeValue is string)
                {
                    ev = root;
                }
                else if (envelope is string raw && raw.TrimStart().StartsWith("{"))
                {
                    var parsed = Json.ParseObject(raw);
                    if (parsed != null) ev = parsed;
                }
            }
            var type = Json.Str(ev, "type");
            if (type.Length == 0) return;
            var player = Json.Str(ev, "player");
            Dictionary<string, object> data = null;
            if (ev.TryGetValue("data", out var dataRaw))
            {
                data = dataRaw as Dictionary<string, object>;
                if (data == null && dataRaw is string dataText) data = Json.ParseObject(dataText);
            }
            if (data == null) data = new Dictionary<string, object>();
            var now = NowTicks();

            switch (type)
            {
                case "player_clear":
                    lock (gate)
                    {
                        ClearContentLocked();
                        activePlayer = "";
                    }
                    break;

                case "player_switch":
                {
                    var to = Json.Str(data, "to").Trim();
                    lock (gate)
                    {
                        ClearContentLocked();
                        activePlayer = to.Length > 0 ? to : (player ?? "");
                        if (to.Length == 0) activePlayer = "";
                    }
                    break;
                }

                case "status_update":
                {
                    var status = Json.Str(data, "status").Trim().ToLowerInvariant();
                    lock (gate)
                    {
                        if (status == "waiting_process" || status == "offline" || status == "error")
                        {
                            ClearContentLocked();
                            activePlayer = "";
                        }
                        else
                        {
                            var position = CurrentPositionLocked(now);
                            anchorPositionMs = position;
                            anchorTicks = now;
                            playing = status == "playing";
                        }
                    }
                    break;
                }

                case "song_info_update":
                {
                    var name = Json.Str(data, "name").Trim();
                    var singer = Json.Str(data, "singer").Trim();
                    var title = Json.Str(data, "title").Trim();
                    if (name.Length == 0) name = title;
                    if (name.Length == 0) break;
                    var eventPlayer = player;
                    if (eventPlayer.Length == 0) { lock (gate) eventPlayer = activePlayer; }
                    var key = BuildTrackKey(eventPlayer, name, singer);
                    var cover = SaveCover(key, Json.Str(data, "cover_base64"), Json.Str(data, "cover"));
                    lock (gate)
                    {
                        var oldKey = trackKey;
                        var hadKey = oldKey.Length > 0;
                        if (hadKey && oldKey != key)
                        {
                            // SodaMusic sends all_lyrics BEFORE song_info_update on a live song change,
                            // so the lyrics we already hold may belong to the NEW track even though
                            // trackKey is still the previous song's. all_lyrics.title == song_info.title
                            // for the same song (openapi SongInfo.title); compare it (plus a short
                            // recency fallback for payloads without title) before deciding to pend.
                            // A new key NEVER resets trackDurationMs / anchorPositionMs and never drops
                            // an all_lyrics that already arrived for the new song.
                            if (allLyricsReceived && LyricsBelongToNewSongLocked(title, name, now))
                            {
                                if (hasLyrics && lyricLineCount > 0) RekeyLyricsLocked(key);
                                lyricsPending = false;
                            }
                            else
                            {
                                // song_info before all_lyrics: clear the old hook lyrics, bump the
                                // revision so the UI shows an empty doc for the new trackKey, and
                                // give all_lyrics a short grace window before native fallback.
                                BeginLyricsPendingLocked(now);
                            }
                        }
                        else if (!hadKey)
                        {
                            if (hasLyrics || allLyricsReceived)
                            {
                                // all_lyrics arrived before any track key was known; attach it now.
                                if (hasLyrics && lyricLineCount > 0) RekeyLyricsLocked(key);
                                lyricsPending = false;
                            }
                            else if (!lyricsPending)
                            {
                                BeginLyricsPendingLocked(now);
                            }
                        }
                        if (activePlayer.Length == 0 && eventPlayer.Length > 0) activePlayer = eventPlayer;
                        trackKey = key;
                        trackTitle = name;
                        trackArtist = singer;
                        songFullTitle = title;
                        if (cover.Length > 0) trackCover = cover;
                        hasTrack = true;
                    }
                    if (lastLoggedTrack != key)
                    {
                        lastLoggedTrack = key;
                        Log("[playercap] track " + name + " / " + singer);
                    }
                    break;
                }

                case "all_lyrics":
                {
                    var durationSec = Json.Num(data, "duration", 0);
                    var positionSec = Json.Num(data, "position", double.NaN);
                    if (double.IsNaN(positionSec) || double.IsInfinity(positionSec))
                    {
                        var progress = Json.Num(data, "progress", 0);
                        positionSec = progress * durationSec;
                    }
                    var allTitle = Json.Str(data, "title").Trim();
                    lock (gate)
                    {
                        if (durationSec > 0) trackDurationMs = (long)Math.Round(durationSec * 1000.0);
                        anchorPositionMs = Math.Max(0, positionSec * 1000.0);
                        anchorTicks = now;
                        if (trackKey.Length == 0 && activePlayer.Length > 0)
                        {
                            if (allTitle.Length > 0)
                            {
                                trackKey = BuildTrackKey(activePlayer, allTitle, "");
                                trackTitle = allTitle;
                                hasTrack = true;
                            }
                        }
                        // all_lyrics.title == song_info.title for the same song. A mismatch means this
                        // payload is for a NEW song whose song_info_update has not arrived yet.
                        var newSongBeforeInfo = trackKey.Length > 0 && allTitle.Length > 0 && !SongTitleMatchesLocked(allTitle);
                        allLyricsReceived = true;
                        allLyricsTitle = allTitle;
                        allLyricsTicks = now;
                        lyricsPending = false;
                        var eventPlayer = player.Length > 0 ? player : activePlayer;
                        var hadLyrics = hasLyrics && lyricLineCount > 0;
                        string json = "";
                        int count = 0;
                        bool wordLevel = false;
                        if (hadLyrics && !newSongBeforeInfo)
                        {
                            // Same track: keep the revision when the generated doc is byte-identical
                            // (retransmission); bump it only when the lyrics actually changed.
                            BuildLyricsJson(data, trackKey, eventPlayer, lyricRevision, out json, out count, out wordLevel);
                            if (count > 0)
                            {
                                if (json != lyricJson)
                                {
                                    lyricRevision = LyricRevisionBase + (++lyricCounter);
                                    BuildLyricsJson(data, trackKey, eventPlayer, lyricRevision, out json, out count, out wordLevel);
                                    hasLyrics = true;
                                    lyricJson = json;
                                    lyricLineCount = count;
                                    lyricWordLevel = wordLevel;
                                }
                            }
                            else
                            {
                                hasLyrics = false;
                                lyricJson = "";
                                lyricLineCount = 0;
                                lyricWordLevel = false;
                                lyricRevision = LyricRevisionBase + (++lyricCounter);
                            }
                        }
                        else
                        {
                            // New song content (all_lyrics arrived before its song_info) or the
                            // current track had no lyrics yet: fresh revision so the UI picks the
                            // new doc up immediately, even before song_info_update rekeys it.
                            var freshRev = LyricRevisionBase + (++lyricCounter);
                            BuildLyricsJson(data, trackKey, eventPlayer, freshRev, out json, out count, out wordLevel);
                            if (count > 0)
                            {
                                lyricRevision = freshRev;
                                hasLyrics = true;
                                lyricJson = json;
                                lyricLineCount = count;
                                lyricWordLevel = wordLevel;
                            }
                            else if (hadLyrics)
                            {
                                hasLyrics = false;
                                lyricJson = "";
                                lyricLineCount = 0;
                                lyricWordLevel = false;
                                lyricRevision = freshRev;
                            }
                        }
                    }
                    break;
                }

                case "lyric_update":
                {
                    var positionSec = Json.Num(data, "position", double.NaN);
                    if (!double.IsNaN(positionSec) && !double.IsInfinity(positionSec))
                    {
                        lock (gate) { anchorPositionMs = Math.Max(0, positionSec * 1000.0); anchorTicks = now; }
                    }
                    break;
                }

                case "playback_pause":
                {
                    var paused = Json.Num(data, "position", double.NaN);
                    lock (gate)
                    {
                        playing = false;
                        anchorPositionMs = IsFinite(paused) ? Math.Max(0, paused * 1000.0) : CurrentPositionLocked(now);
                        anchorTicks = now;
                    }
                    break;
                }

                case "playback_resume":
                {
                    var resumed = Json.Num(data, "position", double.NaN);
                    lock (gate)
                    {
                        anchorPositionMs = IsFinite(resumed) ? Math.Max(0, resumed * 1000.0) : CurrentPositionLocked(now);
                        anchorTicks = now;
                        playing = true;
                    }
                    break;
                }

                case "lyric_idle":
                    lock (gate)
                    {
                        if (hasLyrics)
                        {
                            hasLyrics = false;
                            lyricJson = "";
                            lyricLineCount = 0;
                            lyricWordLevel = false;
                            lyricRevision = LyricRevisionBase + (++lyricCounter);
                        }
                        allLyricsReceived = false;
                        allLyricsTitle = "";
                        allLyricsTicks = 0;
                        lyricsPending = false;
                    }
                    break;
            }
        }

        private void RekeyLyricsLocked(string newKey)
        {
            if (!hasLyrics || lyricLineCount <= 0 || lyricJson.Length == 0) return;
            var doc = Json.ParseObject(lyricJson);
            if (doc == null) return;
            lyricRevision = LyricRevisionBase + (++lyricCounter);
            doc["trackKey"] = newKey;
            doc["rev"] = lyricRevision;
            var serialized = Json.Serialize(doc);
            if (!string.IsNullOrEmpty(serialized) && serialized != "null") lyricJson = serialized;
        }

        // A new track started (song_info key change) without matching hook lyrics: drop the old
        // lyrics, bump the revision (so the UI clears them), and open the 2500ms grace window.
        // The clock (trackDurationMs / anchorPositionMs / anchorTicks) is deliberately untouched.
        private void BeginLyricsPendingLocked(long now)
        {
            hasLyrics = false;
            lyricJson = "";
            lyricLineCount = 0;
            lyricWordLevel = false;
            lyricRevision = LyricRevisionBase + (++lyricCounter);
            allLyricsReceived = false;
            allLyricsTitle = "";
            allLyricsTicks = 0;
            lyricsPending = true;
            lyricsPendingSinceTicks = now;
        }

        private static bool TitlesEquivalent(string a, string b)
        {
            var x = (a ?? "").Trim();
            var y = (b ?? "").Trim();
            return x.Length > 0 && y.Length > 0 && string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
        }

        // Whether an all_lyrics payload (by its title) belongs to the track currently described by
        // song_info. songFullTitle / all_lyrics.title are the same string for the same song per docs.
        private bool SongTitleMatchesLocked(string allTitle)
        {
            var a = (allTitle ?? "").Trim();
            if (a.Length == 0) return true;
            if (songFullTitle.Length > 0) return TitlesEquivalent(a, songFullTitle);
            if (trackTitle.Length > 0)
            {
                if (TitlesEquivalent(a, trackTitle)) return true;
                if (trackArtist.Length > 0)
                {
                    if (TitlesEquivalent(a, trackArtist + " - " + trackTitle)) return true;
                    if (TitlesEquivalent(a, trackTitle + " - " + trackArtist)) return true;
                }
            }
            return false;
        }

        // At a song_info key change: do the all_lyrics we hold belong to the new track?
        // Primary test is the documented title equality (all_lyrics.title == song_info.title for the
        // same song). When BOTH titles are known and differ, the all_lyrics belongs to the previous
        // song -> the new track must pend. Only when a title is missing on either side do we fall
        // back to recency (SodaMusic sends all_lyrics 1-6ms before song_info).
        private bool LyricsBelongToNewSongLocked(string newFullTitle, string newName, long now)
        {
            if (!allLyricsReceived) return false;
            var hold = (allLyricsTitle ?? "").Trim();
            var next = (newFullTitle ?? "").Trim();
            if (hold.Length > 0 && next.Length > 0)
            {
                if (TitlesEquivalent(hold, next)) return true;
                if (TitlesEquivalent(hold, newName)) return true;
                return false;
            }
            return allLyricsTicks != 0 && ElapsedMs(allLyricsTicks, now) <= NewSongAllLyricsRecencyMs;
        }

        private static bool IsFinite(double value) { return !double.IsNaN(value) && !double.IsInfinity(value); }

        private void ClearContentLocked()
        {
            var hadLyrics = hasLyrics && lyricLineCount > 0;
            hasTrack = false;
            playing = false;
            trackKey = "";
            trackTitle = "";
            trackArtist = "";
            trackAlbum = "";
            trackCover = "";
            trackDurationMs = 0;
            anchorPositionMs = 0;
            anchorTicks = NowTicks();
            hasLyrics = false;
            lyricJson = "";
            lyricLineCount = 0;
            lyricWordLevel = false;
            lyricsPending = false;
            lyricsPendingSinceTicks = 0;
            allLyricsReceived = false;
            songFullTitle = "";
            allLyricsTitle = "";
            allLyricsTicks = 0;
            if (hadLyrics) lyricRevision = LyricRevisionBase + (++lyricCounter);
            lastLoggedTrack = "";
        }

        private static string BuildTrackKey(string player, string name, string singer)
        {
            var p = string.IsNullOrEmpty(player) ? "playercap" : player.Trim().ToLowerInvariant();
            return "playercap:" + p + ":" + (name ?? "").Trim() + "|" + (singer ?? "").Trim();
        }

        private static string PlayerDisplayName(string player)
        {
            switch ((player ?? "").Trim().ToLowerInvariant())
            {
                case "wesing": return "全民K歌";
                case "cloudmusicv3": return "网易云音乐";
                case "qqmusic": return "QQ 音乐";
                case "kugou": return "酷狗音乐";
                case "sodamusic": return "汽水音乐";
                case "applemusic": return "Apple Music";
                case "spotify": return "Spotify";
                case "kuwo": return "酷我音乐";
                case "coolradio": return "COOL Radio";
                default: return "";
            }
        }

        /* ================================================================ cover */

        private string SaveCover(string key, string base64, string coverUrl)
        {
            byte[] bytes = null;
            try { if (!string.IsNullOrWhiteSpace(base64)) bytes = DecodeCover(base64); } catch { bytes = null; }
            if (bytes != null && bytes.Length > 0 && coverDir.Length > 0)
            {
                try
                {
                    Directory.CreateDirectory(coverDir);
                    var hash = Sha1Hex(key ?? "");
                    var file = Path.Combine(coverDir, hash + ".img");
                    // Avoid rewriting the same bytes on the second-stage cover event; the browser gets no-cache anyway.
                    var changed = true;
                    try
                    {
                        if (File.Exists(file))
                        {
                            var existing = File.ReadAllBytes(file);
                            if (existing.Length == bytes.Length) changed = false;
                        }
                    }
                    catch { }
                    if (changed) File.WriteAllBytes(file, bytes);
                    return "https://folia.local/__cover/" + hash;
                }
                catch { }
            }
            var url = (coverUrl ?? "").Trim();
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return url;
            return "";
        }

        /// <summary>把本机 folia.local 封面转成 data URL，供 LAN 状态发给控制端（Android 接受 data:image/）。</summary>
        internal string CoverDataUrl(string coverUrl)
        {
            if (string.IsNullOrEmpty(coverUrl)) return "";
            const string localPrefix = "https://folia.local/__cover/";
            if (!coverUrl.StartsWith(localPrefix, StringComparison.OrdinalIgnoreCase)) return coverUrl;
            var hash = coverUrl.Substring(localPrefix.Length);
            var query = hash.IndexOf('?');
            if (query >= 0) hash = hash.Substring(0, query);
            if (hash.Length != 40 || coverDir.Length == 0) return "";
            foreach (var ch in hash) if (!Uri.IsHexDigit(ch)) return "";
            try
            {
                var file = Path.Combine(coverDir, hash + ".img");
                var info = new FileInfo(file);
                if (!info.Exists || info.Length <= 0 || info.Length > 2 * 1024 * 1024) return "";
                var bytes = File.ReadAllBytes(file);
                string mime = "image/jpeg";
                if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) mime = "image/png";
                else if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P') mime = "image/webp";
                return "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
            }
            catch { return ""; }
        }

        private static byte[] DecodeCover(string value)
        {
            var text = value.Trim();
            var comma = text.IndexOf(',');
            if (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma > 0)
            {
                var header = text.Substring(0, comma);
                if (header.IndexOf(";base64", StringComparison.OrdinalIgnoreCase) < 0) return null;
                text = text.Substring(comma + 1);
            }
            return Convert.FromBase64String(text);
        }

        private static string Sha1Hex(string value)
        {
            using (var sha = SHA1.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? ""));
                var sb = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString().Substring(0, 16);
            }
        }

        /* ================================================================ lyric mapping (play_time basis, same as Folia default) */

        private sealed class PcWord
        {
            public string Text = "";
            public double Start;
            public double End;
        }

        private sealed class PcLine
        {
            public string Text = "";
            public string Translation = "";
            public string Roman = "";
            public double Start;
            public bool HasWords;
            public List<PcWord> Words = new List<PcWord>();
        }

        private static double FieldTime(Dictionary<string, object> obj)
        {
            if (obj == null) return 0;
            if (obj.ContainsKey("play_time"))
            {
                var value = Json.Num(obj, "play_time", double.NaN);
                if (IsFinite(value)) return value;
            }
            var timestamp = Json.Num(obj, "timestamp", double.NaN);
            return IsFinite(timestamp) ? timestamp : 0;
        }

        private static List<PcWord> ReadWords(Dictionary<string, object> detailed)
        {
            var result = new List<PcWord>();
            if (detailed == null) return result;
            var wordsRaw = Json.Arr(detailed, "words");
            if (wordsRaw == null) return result;
            foreach (var item in wordsRaw)
            {
                var word = item as Dictionary<string, object>;
                if (word == null) continue;
                var start = FieldTime(word);
                var duration = Json.Num(word, "duration", 0);
                if (duration < 0) duration = 0;
                result.Add(new PcWord { Text = Json.Str(word, "text"), Start = start, End = start + duration });
            }
            return result;
        }

        private static List<PcLine> BuildPcLines(Dictionary<string, object> data)
        {
            var source = Json.Arr(data, "lyrics");
            if (source == null || source.Count == 0) return new List<PcLine>();
            var detailedByIndex = new Dictionary<int, Dictionary<string, object>>();
            var detailsRaw = Json.Arr(data, "lyrics_detailed");
            if (detailsRaw != null)
            {
                foreach (var d in detailsRaw)
                {
                    var detail = d as Dictionary<string, object>;
                    if (detail == null) continue;
                    var idx = (int)Json.Long(detail, "lyric_index", -999);
                    if (idx >= 0) detailedByIndex[idx] = detail;
                }
            }
            var lines = new List<PcLine>();
            foreach (var item in source)
            {
                var row = item as Dictionary<string, object>;
                if (row == null) continue;
                var index = Json.Long(row, "index", 0);
                if (index < 0) continue;
                var text = Json.Str(row, "text");
                var line = new PcLine
                {
                    Text = text,
                    Translation = Json.Str(row, "sub_text").Trim(),
                    Roman = Json.Str(row, "roma_text").Trim(),
                    Start = FieldTime(row),
                };
                var detailed = row.TryGetValue("text_detailed", out var rawDetail) ? rawDetail as Dictionary<string, object> : null;
                if (detailed == null && detailedByIndex.TryGetValue((int)index, out var fallback)) detailed = fallback;
                var words = ReadWords(detailed);
                if (words.Count > 0)
                {
                    line.HasWords = true;
                    line.Words = words;
                }
                lines.Add(line);
            }
            return lines;
        }

        private void BuildLyricsJson(Dictionary<string, object> data, string key, string player, int rev, out string json, out int count, out bool wordLevel)
        {
            json = ""; count = 0; wordLevel = false;
            var lines = BuildPcLines(data);
            if (lines.Count == 0) return;
            // Monotonic start convergence: a line can never start before the previous line's content has ended.
            var starts = new double[lines.Count];
            var prevContentEnd = double.NegativeInfinity;
            for (var i = 0; i < lines.Count; i++)
            {
                var start = Math.Max(lines[i].Start, prevContentEnd);
                starts[i] = start;
                var contentEnd = start;
                if (lines[i].HasWords)
                {
                    foreach (var word in lines[i].Words) contentEnd = Math.Max(contentEnd, word.End);
                }
                prevContentEnd = contentEnd;
            }
            var array = new JsonArrayBuilder();
            wordLevel = false;
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                var start = starts[i];
                double? nextStart = i + 1 < lines.Count ? (double?)starts[i + 1] : null;
                double rawEnd;
                if (line.HasWords)
                {
                    rawEnd = start;
                    foreach (var word in line.Words) rawEnd = Math.Max(rawEnd, word.End);
                }
                else if (!nextStart.HasValue)
                {
                    rawEnd = start + LastLineFallbackSec;
                }
                else
                {
                    var gap = nextStart.Value - start;
                    var readingCap = line.Text.Length * 0.5 + 2.0;
                    rawEnd = gap > readingCap && gap > 5.0 ? start + readingCap : nextStart.Value;
                }
                double endTime;
                if (!nextStart.HasValue) endTime = rawEnd;
                else if (rawEnd >= nextStart.Value || nextStart.Value - rawEnd <= InterludeGapSec) endTime = nextStart.Value;
                else endTime = rawEnd;
                if (endTime < start) endTime = start;

                var lineBuilder = new JsonObjectBuilder()
                    .Num("s", (long)Math.Round(start * 1000.0))
                    .Num("e", Math.Max((long)Math.Round(start * 1000.0) + 1, (long)Math.Round(endTime * 1000.0)))
                    .Str("t", line.Text ?? "");
                if (!string.IsNullOrEmpty(line.Translation)) lineBuilder.Str("tr", line.Translation);
                if (!string.IsNullOrEmpty(line.Roman)) lineBuilder.Str("ro", line.Roman);
                if (line.HasWords && line.Words.Count > 0)
                {
                    wordLevel = true;
                    var wordsArray = new JsonArrayBuilder();
                    foreach (var word in line.Words)
                    {
                        var ws = (long)Math.Round(word.Start * 1000.0);
                        var we = Math.Max(ws + 1, (long)Math.Round(word.End * 1000.0));
                        wordsArray.Raw(new JsonObjectBuilder().Str("t", word.Text ?? "").Num("s", ws).Num("e", we).ToString());
                    }
                    lineBuilder.Raw("w", wordsArray.ToString());
                }
                array.Raw(lineBuilder.ToString());
            }
            var name = PlayerDisplayName(player);
            var source = name.Length > 0 ? "hook · " + name : "hook";
            json = new JsonObjectBuilder()
                .Num("rev", rev)
                .Str("source", source)
                .Bool("manual", false)
                .Bool("matching", false)
                .Num("offset", 0)
                .Bool("wordLevel", wordLevel)
                .Str("trackKey", key ?? "")
                .Raw("lines", array.ToString())
                .ToString();
            count = lines.Count;
        }
    }
}
