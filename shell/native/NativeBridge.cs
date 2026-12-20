// shell/native/NativeBridge.cs
// window.FoliaNative 的原生实现：方法名、参数、返回值都和安卓的 addJavascriptInterface 一致。
// WebView2 通过 AddHostObjectToScript 暴露成同步对象（COM），页面里的 shim 只是转发。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace FoliaLite.Native
{
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDual)]
    public class NativeBridge
    {
        private readonly Settings settings;
        private readonly MediaService media;
        private readonly LyricsManager lyrics;
        private readonly LocalFiles files;
        private readonly Mods mods;
        private readonly Ai ai;
        private readonly FileManager fileManager;
        private readonly AiCloud aiCloud;
        private readonly UpdateChecker updateChecker;
        private readonly LanService lan;
        private readonly PlayerCapClient playerCap;
        private readonly SodaTransport sodaTransport;
        private readonly NetEaseTransport neteaseTransport;
        private readonly PlayerCdpTransport cdpTransport;
        private readonly Action<string> postEval;
        private readonly Action exit;
        private readonly Func<Form> ui;
        private readonly Dictionary<int, string> searches = new Dictionary<int, string>();
        private readonly Dictionary<int, string> previews = new Dictionary<int, string>();
        private int tokenSeq = 1;
        private int wakeGeneration;
        private bool spectrumAutoChecked;
        private readonly object spectrumGate = new object();

        // Desktop shell callbacks, wired by Program (multi-window/tray/wallpaper chrome).
        internal Action<bool, bool, double> OverlayRequested;
        internal Action<double> OverlayOpacityRequested;
        internal Action OverlayReloadRequested;
        internal Action<bool> RemoteWindowRequested;
        internal Action RemoteWindowRefreshRequested;
        internal Action<bool> RemoteWindowLockRequested;
        internal Action<bool> RemoteWindowDragBlockedRequested;
        internal Action RemoteWindowCloseRequested;
        internal Action<bool> WallpaperModeRequested;
        internal Func<bool> OverlayRunningProvider;
        internal Func<bool> WallpaperModeProvider;
        internal Func<string> PlayerCapRunnerStatusProvider;
        internal Action MinimizeWindowRequested;
        internal Action ToggleMaximizeRequested;
        internal Action ToggleFullscreenRequested;
        internal Action CloseWindowRequested;
        internal Action OpenRemoteControlRequested;
        internal Action BeginWindowDragRequested;
        internal Action<bool> MainWindowClickThroughRequested;
        internal Func<string> WindowChromeStateProvider;
        internal Action<bool> TransparentBackgroundRequested;

        internal NativeBridge(Settings settings, MediaService media, LyricsManager lyrics, LocalFiles files, Mods mods, Ai ai,
            Action<string> postEval, Action exit, Func<Form> ui,
            FileManager fileManager = null, AiCloud aiCloud = null, UpdateChecker updateChecker = null, LanService lan = null,
            PlayerCapClient playerCap = null, SodaTransport sodaTransport = null, NetEaseTransport neteaseTransport = null, PlayerCdpTransport cdpTransport = null)
        {
            this.settings = settings;
            this.media = media;
            this.lyrics = lyrics;
            this.files = files;
            this.mods = mods;
            this.ai = ai;
            var dataRoot = mods != null ? mods.DataRoot : settings.Root;
            this.fileManager = fileManager ?? new FileManager(dataRoot, mods);
            this.aiCloud = aiCloud ?? new AiCloud(settings, dataRoot, userAgent: "Folia-Lite-Win/" + FoliaLite.Program.AppVersion);
            this.updateChecker = updateChecker ?? new UpdateChecker(settings, FoliaLite.Program.AppVersion);
            this.lan = lan;
            this.playerCap = playerCap;
            this.sodaTransport = sodaTransport;
            this.neteaseTransport = neteaseTransport;
            this.cdpTransport = cdpTransport;
            this.postEval = postEval;
            this.exit = exit;
            this.ui = ui;
        }

        public void Tick()
        {
            try { media?.Tick(); } catch { }
            try { lan?.Tick(); } catch { }
            // Hook-only: PlayerCap is the only source of track/progress/lyrics.
            // Online lyric matching is intentionally not started here (no fallback API).
        }

        private bool PlayerCapActive { get { return playerCap != null && playerCap.HasActiveTrack; } }
        private bool PlayerCapLyricsActive { get { return playerCap != null && playerCap.HasActiveTrack && (playerCap.HasLyrics || playerCap.LyricsPending); } }
        private bool PlayerCapLyricsPending { get { return playerCap != null && playerCap.HasActiveTrack && playerCap.LyricsPending && !playerCap.HasLyrics; } }
        private string SourceTrackJson() { return PlayerCapActive ? playerCap.TrackJson() : TrackJson(media.Current); }
        private string SourceQueueJson() { return PlayerCapActive ? playerCap.QueueJson() : media.QueueJson(); }
        // Hook-only: there is no online lyric matcher/fallback. Lyrics come from PlayerCap only.
        private string SourceLyricJson(bool raw)
        {
            if (playerCap == null) return EmptyLyricJson();
            return playerCap.LyricJson();
        }
        private int SourceLyricRevision() { return playerCap != null ? playerCap.LyricRevision : 0; }
        private string SourceLyricStatus()
        {
            if (PlayerCapLyricsPending) return "hook · 歌词加载中…";
            if (PlayerCapLyricsActive) return playerCap.LyricStatusText;
            return PlayerCapActive ? "未找到歌词" : "";
        }
        private bool SourceManual() { return false; }

        private static string EmptyLyricJson()
        {
            return new JsonObjectBuilder()
                .Num("rev", 0).Str("source", "hook").Bool("manual", false).Bool("matching", false)
                .Num("offset", 0).Bool("wordLevel", false).Raw("lines", "[]").ToString();
        }
        private bool SourcePlaying() { return PlayerCapActive ? playerCap.IsPlaying : media.IsPlaying; }
        private double SourcePositionMs() { return PlayerCapActive ? playerCap.PositionMs() : media.PositionMs(); }
        private double SourceSpeed() { return PlayerCapActive ? 1.0 : media.Speed; }

        private static string TrackJson(MediaTrack track)
        {
            if (track == null) return "null";
            var builder = new JsonObjectBuilder()
                .Str("key", track.Key)
                .Str("title", track.Title)
                .Str("artist", track.Artist)
                .Str("album", track.Album)
                .Num("duration", track.Duration);
            if (!string.IsNullOrEmpty(track.Cover)) builder.Str("cover", track.Cover);
            return builder.ToString();
        }

        public string state() => BuildState(true);
        public string stateFull() => BuildState(true);

        // PlayerCap /audio-ws 的频谱帧（约 25fps）。由 Program 在 UI 线程调用 postEval，
        // 最终执行页面里的 window.__foliaSpectrum(payload)，写入 motionSignals。
        public void PushSpectrum(string payload)
        {
            if (string.IsNullOrEmpty(payload)) return;
            try
            {
                lock (spectrumGate)
                {
                    if (!spectrumAutoChecked)
                    {
                        spectrumAutoChecked = true;
                        // 第一次收到 PlayerCap 频谱帧：如果用户从未配置过频谱来源，默认切到
                        // 「系统音频」来源（实际数据由 hook 的 /audio-ws 提供），让频谱面板与
                        // 可视化直接可用。用户手动选过其它来源/关掉时保持其选择。
                        var existing = settings.Map("spectrum");
                        bool configured = existing.ContainsKey("enabled") || existing.ContainsKey("updatedAt");
                        if (!configured)
                        {
                            var map = new Dictionary<string, object>(existing);
                            map["enabled"] = true;
                            map["source"] = "system";
                            map["fileName"] = "";
                            map["audioName"] = "PlayerCap 实时频谱";
                            map["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            map["gain"] = 2.2;
                            settings.SetMap("spectrum", map);
                            var json = Json.Serialize(map);
                            postEval("window.__foliaSpectrumSettings&&window.__foliaSpectrumSettings(" + json + ")");
                        }
                    }
                }
                var current = new Dictionary<string, object>(settings.Map("spectrum"));
                var enabled = current.ContainsKey("enabled") && current["enabled"] is bool flag && flag;
                var source = current.ContainsKey("source") ? Convert.ToString(current["source"]) : "";
                // 只有频谱开关打开且来源为「系统音频」时才把 hook 帧写入 motionSignals；
                // 这样用户切到文件/麦克风/内置模拟时不会被 hook 帧覆盖。
                if (!enabled || source != "system") return;
            }
            catch { }
            postEval("window.__foliaSpectrum&&window.__foliaSpectrum(" + payload + ")");
        }

        private string BuildState(bool includeQueue)
        {
            var track = media.Current;
            var known = track == null ? "[]" : new JsonArrayBuilder()
                .Raw(new JsonObjectBuilder().Str("package", media.LastSource).Str("label", media.LastSource).ToString())
                .ToString();
            var queue = lan != null ? lan.QueueJsonForState(SourceQueueJson()) : SourceQueueJson();
            var hasQueue = Json.ParseObject(queue) != null;
            var remoteScale = settings.Double("remoteWindowScale", 1);
            var localTrackJson = SourceTrackJson();
            var trackJson = lan != null ? lan.TrackJsonForState(localTrackJson) : localTrackJson;
            var lyricRev = lan != null ? lan.StateLyricRev(SourceLyricRevision()) : SourceLyricRevision();
            var lyricStatus = lan != null ? lan.StateLyricStatus(SourceLyricStatus()) : SourceLyricStatus();
            var lyricManual = lan != null ? lan.StateManual(SourceManual()) : SourceManual();
            var sourcePlaying = SourcePlaying();
            var sourcePosition = SourcePositionMs();
            var sourceSpeed = SourceSpeed();
            return new JsonObjectBuilder()
                .Raw("track", trackJson)
                .Raw("previous", TrackJson(media.Previous))
                .Raw("queue", includeQueue && hasQueue ? queue : "{}")
                .Raw("folia", FoliaStatusJson())
                .Raw("lan", LanStateJson())
                .Raw("lanTheme", lan != null ? lan.StateLanThemeJson() : "null")
                .Num("foliaRev", lan != null ? lan.StateFoliaRev(0) : 0)
                .Bool("playing", lan != null ? lan.StatePlaying(sourcePlaying) : sourcePlaying)
                .Bool("buffering", false)
                .Num("position", lan != null ? lan.StatePositionMs(sourcePosition) : sourcePosition)
                .Num("speed", lan != null ? lan.StateSpeed(sourceSpeed) : sourceSpeed)
                .Bool("notificationAccess", true)
                .Raw("playerCap", playerCap != null ? playerCap.StateJson() : "null")
                .Str("packageName", "Folia-Lite-Win")
                .Num("offset", settings.Int("lyricOffsetMs"))
                .Bool("smartBeatEnabled", settings.Flag("smartBeatEnabled"))
                .Num("beatStrength", settings.Double("beatStrength", 1))
                .Num("downbeatStrength", settings.Double("downbeatStrength", 1))
                .Bool("beatReady", false)
                .Bool("beatLoading", false)
                .Str("beatReason", "")
                .Bool("keepScreenOn", settings.Flag("keepScreenOn"))
                .Bool("startInPlayer", settings.Flag("startInPlayer"))
                .Bool("autoWakeOnStart", settings.Flag("autoWakeOnStart"))
                .Bool("systemBarsAlwaysVisible", settings.Flag("alwaysShowSystemBars", true))
                .Bool("lockScreenVisualizer", settings.Flag("lockScreenVisualizer"))
                .Bool("gestureDoubleTapPause", settings.Flag("gestureDoubleTapPause", true))
                .Bool("gestureSwipeSwitch", settings.Flag("gestureSwipeSwitch", true))
                .Num("uiScale", ResolveUiScale())
                .Bool("forceLandscape", settings.Flag("forceLandscape"))
                .Bool("forceLandscapeMain", settings.Flag("forceLandscapeMain"))
                .Bool("forceLandscapeOverlay", settings.Flag("forceLandscapeOverlay"))
                .Bool("forceLandscapeLock", settings.Flag("forceLandscapeLock"))
                .Bool("forceLandscapeRemote", settings.Flag("forceLandscapeRemote"))
                .Bool("aiLyricMatchEnabled", settings.Flag("aiLyricMatchEnabled", true))
                .Str("aiLyricPackages", settings.Str("aiLyricPackages", "[]"))
                .Bool("remoteWindowEnabled", settings.Flag("remoteWindowEnabled"))
                .Num("remoteWindowOpacity", settings.Double("remoteWindowOpacity", 0.95))
                .Str("remoteWindowColor", settings.Str("remoteWindowColor", "#111114"))
                .Num("remoteWindowScale", remoteScale)
                .Num("remoteWindowScalePortrait", settings.Double("remoteWindowScalePortrait", remoteScale))
                .Num("remoteWindowScaleLandscape", settings.Double("remoteWindowScaleLandscape", remoteScale))
                .Str("remoteWindowBackground", settings.Str("remoteWindowBackground", "default"))
                .Bool("remoteExpandCover", settings.Flag("remoteExpandCover", true))
                .Bool("remoteTextShade", settings.Flag("remoteTextShade"))
                .Num("remoteLyricPairs", settings.Int("remoteLyricPairs", 2))
                .Bool("remoteWindowLocked", settings.Flag("remoteWindowLocked"))
                .Str("remoteLyricRows", settings.Str("remoteLyricRows", "[\"original\",\"auto\",\"original\",\"none\"]"))
                .Str("remoteNextLineMode", settings.Str("remoteNextLineMode", "next"))
                .Raw("knownMusicApps", known)
                .Str("lastMusicPackage", media.LastSource)
                .Bool("fixedWakeEnabled", settings.Flag("fixedWakeEnabled"))
                .Str("fixedWakePackage", settings.Str("fixedWakePackage"))
                .Bool("overlayEnabled", settings.Flag("overlayEnabled"))
                .Bool("transparentPlayerBackground", settings.Flag("transparentPlayerBackground"))
                .Bool("overlayAllApps", settings.Flag("overlayAllApps"))
                .Num("overlayOpacity", settings.Double("overlayOpacity", 0.8))
                .Bool("statusBarLyricsEnabled", settings.Flag("statusBarLyricsEnabled"))
                .Num("statusBarLyricsBackgroundOpacity", settings.Double("statusBarLyricsBackgroundOpacity", 0.62))
                .Num("statusBarLyricsWidth", settings.Double("statusBarLyricsWidth", 0.8))
                .Num("statusBarLyricsOffsetX", settings.Double("statusBarLyricsOffsetX", 0.5))
                .Bool("statusBarLyricsFill", settings.Flag("statusBarLyricsFill"))
                .Num("statusBarLyricsAvoidWidth", settings.Double("statusBarLyricsAvoidWidth", 0.12))
                .Num("statusBarLyricsAvoidOffsetX", settings.Double("statusBarLyricsAvoidOffsetX", 0.5))
                .Num("statusBarLyricsFontSize", settings.Double("statusBarLyricsFontSize", 14))
                .Str("statusBarLyricsMode", settings.Str("statusBarLyricsMode", "statusbar"))
                .Bool("statusBarLyricsLocked", settings.Flag("statusBarLyricsLocked"))
                .Bool("overlayRunning", OverlayRunningProvider != null && OverlayRunningProvider())
                .Bool("overlayPermission", true)
                .Bool("overlayUsageAccess", true)
                .Bool("batteryOptimizationIgnored", true)
                .Bool("lyricApiEnabled", settings.Flag("lyricApiEnabled"))
                .Str("lyricApiMode", settings.Str("lyricApiMode", "send_lyricon"))
                .Bool("updateChecking", updateChecker != null && updateChecker.Checking)
                .Bool("updateAvailable", updateChecker != null && updateChecker.Available)
                .Str("latestVersion", updateChecker != null ? updateChecker.LatestVersion : "")
                .Str("updateUrl", updateChecker != null ? updateChecker.Url : "")
                .Str("updateNotes", updateChecker != null ? updateChecker.Notes : "")
                .Str("updateError", updateChecker != null ? updateChecker.Error : "")
                .Str("ignoredUpdateVersion", settings.Str("ignoredUpdateVersion"))
                .Bool("geckoBuild", false)
                .Num("cacheSize", lyrics.CacheStats().Size)
                .Num("cacheCount", lyrics.CacheStats().Count)
                .Str("version", FoliaLite.Program.AppVersion)
                .Num("lyricRev", lyricRev)
                .Str("lyricStatus", lyricStatus)
                .Bool("manual", lyricManual)
                .ToString();
        }

        private static string FoliaStatusJson()
        {
            return new JsonObjectBuilder()
                .Bool("installed", false)
                .Bool("switchOn", false)
                .Bool("foliaSwitchOn", false)
                .Bool("signatureOk", false)
                .Bool("exclusive", false)
                .Str("version", "")
                .Str("label", "")
                .Str("error", "")
                .ToString();
        }

        // The LAN service fills this when available; until then return a safe disabled state
        // so the 2.3.x settings page renders its link section without claiming a connection.
        private string LanStateJson()
        {
            if (lan != null) return lan.StatusJson();
            var rawTarget = settings.Str("lanTarget", "device").Trim().ToLowerInvariant();
            var target = rawTarget == "host" || rawTarget == "control" ? rawTarget : "device";
            if (rawTarget == "lan") target = "control";
            return new JsonObjectBuilder()
                .Bool("enabled", settings.Flag("lanEnabled", true))
                .Str("target", target)
                .Str("role", target)
                .Bool("connected", false)
                .Bool("scanning", false)
                .Str("host", "")
                .Num("port", 0)
                .Str("name", settings.Str("lanDeviceName", ""))
                .Str("error", "")
                .Raw("peers", "[]")
                .Raw("permissions", "null")
                .Raw("capabilities", "null")
                .Raw("accept", new JsonObjectBuilder()
                    .Bool("lyrics", settings.Flag("lanAcceptLyrics", true))
                    .Bool("theme", settings.Flag("lanAcceptTheme", true))
                    .Bool("style", settings.Flag("lanAcceptStyle"))
                    .ToString())
                .Raw("styles", "null")
                .Raw("hostService", new JsonObjectBuilder()
                    .Bool("running", false)
                    .Num("port", 0)
                    .Str("id", "")
                    .Str("name", settings.Str("lanDeviceName", ""))
                    .Bool("pairWindowOpen", false)
                    .Num("clientsOnline", 0)
                    .Raw("permissions", LanPermissionsJson())
                    .Raw("themeOverride", "null")
                    .ToString())
                .Num("volume", 0)
                .Bool("muted", false)
                .Num("styleRev", 0)
                .Num("themeRev", 0)
                .ToString();
        }

        private static string LanPermissionsJson()
        {
            return new JsonObjectBuilder()
                .Bool("allowTransport", true)
                .Bool("allowVolume", true)
                .Bool("allowQueue", true)
                .Bool("allowLyrics", true)
                .Bool("allowTheme", true)
                .Bool("allowStyle", true)
                .Bool("allowPair", true)
                .ToString();
        }

        public string lyric()
        {
            var native = SourceLyricJson(false);
            return lan != null ? lan.LyricJson(native) : native;
        }
        public string lyricRaw()
        {
            var native = SourceLyricJson(true);
            return lan != null ? lan.LyricJson(native) : native;
        }
        public string getQueue()
        {
            var local = SourceQueueJson();
            return lan != null ? lan.QueueJsonForState(local) : local;
        }
        public bool hasRoot() => false;

        public void setLyricFilter(string json) => lyrics.SetFilter(json ?? "");
        public void retryLyric() => lyrics.Retry();

        public void setLanguage(string language)
        {
            settings.SetStr("uiLanguage", language ?? "");
        }

        public void control(string action, double position)
        {
            var verb = action ?? "toggle";
            if (lan != null && lan.Control(verb, (long)position)) return;
            // Hook-only 控制：SMTC 已整体删除，绝不回退系统媒体。可控制的 hook 通道：
            //   汽水音乐 = PlayerCap 已开的 Node inspector（9229，player/queue 服务）
            //   网易云   = PlayerCap 已开的渲染进程 CDP（9222，点它自己的播放条 + 进度 range）
            // 其它平台 PlayerCap 只有读取接口，按钮为无操作。
            var activePlayer = playerCap != null && playerCap.HasActiveTrack
                ? (playerCap.ActivePlayer ?? "").Trim().ToLowerInvariant() : "";
            var controllable = verb == "seek" || verb == "toggle" || verb == "play" || verb == "pause"
                || verb == "next" || verb == "prev" || verb == "previous";
            if (controllable && playerCap != null && playerCap.HasActiveTrack)
            {
                var currentlyPlaying = playerCap.IsPlaying;
                string detail;
                if (activePlayer == "sodamusic" && sodaTransport != null
                    && sodaTransport.TryControl(verb, position, currentlyPlaying, out detail)) return;
                if (activePlayer == "cloudmusicv3" && neteaseTransport != null
                    && neteaseTransport.TryControl(verb, position, currentlyPlaying, out detail)) return;
                if (cdpTransport != null
                    && (activePlayer == "spotify" || activePlayer == "kugou" || activePlayer == "kuwo" || activePlayer == "coolradio")
                    && cdpTransport.TryControl(activePlayer, verb, position, playerCap.DurationMs, currentlyPlaying, out detail)) return;
            }
            // No SMTC fallback: unsupported players are intentionally no-op.
        }

        public void selectQueueItem(string key)
        {
            if (lan != null && lan.SelectQueueItem(key)) return;
        }

        public void shuffleFoliaQueue()
        {
            if (lan != null)
            {
                if (lan.Shuffle())
                {
                    DispatchQueueResult(true, "");
                    return;
                }
                var lanError = lan.LastError;
                if (!string.IsNullOrEmpty(lanError))
                {
                    DispatchQueueResult(false, lanError);
                    return;
                }
            }
            DispatchQueueResult(false, "需要先开启多端同步并连接被控端");
        }

        private void DispatchQueueResult(bool ok, string message)
        {
            var detail = new JsonObjectBuilder().Bool("ok", ok);
            if (!ok && !string.IsNullOrEmpty(message)) detail.Str("message", message);
            postEval("window.dispatchEvent(new CustomEvent('liteQueueResult',{detail:" + detail + "}))");
        }

        public void setPref(string key, string value)
        {
            switch (key)
            {
                case "offset":
                    if (int.TryParse(value, out var offset)) settings.SetInt("lyricOffsetMs", offset);
                    break;
                case "smart_beat":
                    settings.SetFlag("smartBeatEnabled", value == "true");
                    break;
                case "beat_strength":
                    if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var strength))
                        settings.SetDouble("beatStrength", Math.Min(2, Math.Max(0, strength)));
                    break;
                case "downbeat_strength":
                    if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var downbeat))
                        settings.SetDouble("downbeatStrength", Math.Min(2, Math.Max(0, downbeat)));
                    break;
            }
            ApplyLanPref(key, value);
        }

        public void setKeepScreenOn(bool enabled) => settings.SetFlag("keepScreenOn", enabled);
        public void setStartInPlayer(bool enabled) => settings.SetFlag("startInPlayer", enabled);
        public void setAutoWakeOnStart(bool enabled) => settings.SetFlag("autoWakeOnStart", enabled);
        public void setSystemBarsVisible(bool visible) => settings.SetFlag("alwaysShowSystemBars", visible);
        public void setLockScreenVisualizer(bool enabled) => settings.SetFlag("lockScreenVisualizer", enabled);
        public void setPlaybackGestures(bool doubleTapPause, bool swipeSwitch)
        {
            settings.SetFlag("gestureDoubleTapPause", doubleTapPause);
            settings.SetFlag("gestureSwipeSwitch", swipeSwitch);
        }
        public void setLockScreenSwipeExitEnabled(bool enabled) { }
        public void setUiScale(double scale)
        {
            // 桌面窗口默认固定 100%：Lite 的「自动」按整块屏幕尺寸估算（1920 宽会算成 150%），
            // 对 460px 宽的桌面窗口并不合适。用户仍可手动调大/调小并持久化。
            var value = scale > 0 ? Math.Min(2.5, Math.Max(0.6, scale)) : 1.0;
            settings.SetDouble("uiScale", value);
        }

        private double ResolveUiScale()
        {
            var value = settings.Double("uiScale", 1.0);
            if (value <= 0) return 1.0;
            return Math.Min(2.5, Math.Max(0.6, value));
        }
        public void setForceLandscape(bool enabled, bool main, bool overlay, bool lockScreen, bool remote)
        {
            settings.SetFlag("forceLandscape", enabled);
            settings.SetFlag("forceLandscapeMain", main);
            settings.SetFlag("forceLandscapeOverlay", overlay);
            settings.SetFlag("forceLandscapeLock", lockScreen);
            settings.SetFlag("forceLandscapeRemote", remote);
        }
        public void setAiLyricMatch(bool enabled, string packagesJson) => settings.SetFlag("aiLyricMatchEnabled", enabled);
        public void setRemoteWindow(bool enabled)
        {
            settings.SetFlag("remoteWindowEnabled", enabled);
            try { if (RemoteWindowRequested != null) RemoteWindowRequested(enabled); } catch { }
        }
        public void setRemoteWindowStyle(double opacity, string color)
        {
            if (!double.IsNaN(opacity) && !double.IsInfinity(opacity)) settings.SetDouble("remoteWindowOpacity", Math.Min(1, Math.Max(0.2, opacity)));
            if (!string.IsNullOrEmpty(color) && System.Text.RegularExpressions.Regex.IsMatch(color, "^#[0-9a-fA-F]{6}$")) settings.SetStr("remoteWindowColor", color);
            try { if (RemoteWindowRefreshRequested != null) RemoteWindowRefreshRequested(); } catch { }
        }
        public void setRemoteWindowOptions(string json)
        {
            var value = Json.ParseObject(json);
            if (value == null) return;
            if (value.ContainsKey("opacity")) settings.SetDouble("remoteWindowOpacity", Math.Min(1, Math.Max(0.2, Json.Num(value, "opacity", settings.Double("remoteWindowOpacity", 0.95)))));
            var color = Json.Str(value, "color", "");
            if (color.Length > 0 && System.Text.RegularExpressions.Regex.IsMatch(color, "^#[0-9a-fA-F]{6}$")) settings.SetStr("remoteWindowColor", color);
            if (value.ContainsKey("scale"))
            {
                var scale = Json.Num(value, "scale", settings.Double("remoteWindowScale", 1));
                settings.SetDouble("remoteWindowScale", scale);
                if (!value.ContainsKey("scalePortrait")) settings.SetDouble("remoteWindowScalePortrait", scale);
                if (!value.ContainsKey("scaleLandscape")) settings.SetDouble("remoteWindowScaleLandscape", scale);
            }
            if (value.ContainsKey("scalePortrait")) settings.SetDouble("remoteWindowScalePortrait", Json.Num(value, "scalePortrait", settings.Double("remoteWindowScalePortrait", 1)));
            if (value.ContainsKey("scaleLandscape")) settings.SetDouble("remoteWindowScaleLandscape", Json.Num(value, "scaleLandscape", settings.Double("remoteWindowScaleLandscape", 1)));
            var background = Json.Str(value, "background", "");
            if (background == "default" || background == "cover" || background == "transparent") settings.SetStr("remoteWindowBackground", background);
            if (value.ContainsKey("expandCover")) settings.SetFlag("remoteExpandCover", Json.Flag(value, "expandCover"));
            if (value.ContainsKey("textShade")) settings.SetFlag("remoteTextShade", Json.Flag(value, "textShade"));
            if (value.ContainsKey("pairs")) settings.SetInt("remoteLyricPairs", (int)Json.Num(value, "pairs", 2));
            if (value.ContainsKey("rows") && value["rows"] is List<object>) settings.SetStr("remoteLyricRows", Json.Serialize(value["rows"]));
            var nextLine = Json.Str(value, "nextLine", "");
            if (nextLine == "next" || nextLine == "translation" || nextLine == "romanization" || nextLine == "none") settings.SetStr("remoteNextLineMode", nextLine);
            try { if (RemoteWindowRefreshRequested != null) RemoteWindowRefreshRequested(); } catch { }
        }
        public void setRemoteWindowLocked(bool locked)
        {
            settings.SetFlag("remoteWindowLocked", locked);
            try { if (RemoteWindowLockRequested != null) RemoteWindowLockRequested(locked); } catch { }
        }
        public void setRemoteDragBlocked(bool blocked)
        {
            try { if (RemoteWindowDragBlockedRequested != null) RemoteWindowDragBlockedRequested(blocked); } catch { }
        }
        public void setRemoteWindowContentWidth(double width, double height) { }
        public void exitLockScreen() { }
        public void closeRemoteWindow()
        {
            settings.SetFlag("remoteWindowEnabled", false);
            try { if (RemoteWindowCloseRequested != null) RemoteWindowCloseRequested(); } catch { }
        }
        // Upstream-style main-window chrome (Program owns the borderless Form).
        public void minimizeWindow() { try { if (MinimizeWindowRequested != null) MinimizeWindowRequested(); } catch { } }
        public void toggleMaximizeWindow() { try { if (ToggleMaximizeRequested != null) ToggleMaximizeRequested(); } catch { } }
        public void toggleFullscreenWindow() { try { if (ToggleFullscreenRequested != null) ToggleFullscreenRequested(); } catch { } }
        public void closeWindow() { try { if (CloseWindowRequested != null) CloseWindowRequested(); } catch { } }
        public void openRemoteControl() { try { if (OpenRemoteControlRequested != null) OpenRemoteControlRequested(); } catch { } }
        public void beginWindowDrag() { try { if (BeginWindowDragRequested != null) BeginWindowDragRequested(); } catch { } }
        public void setMainWindowClickThrough(bool enabled) { try { if (MainWindowClickThroughRequested != null) MainWindowClickThroughRequested(enabled); } catch { } }
        public void setTransparentBackground(bool enabled) { try { if (TransparentBackgroundRequested != null) TransparentBackgroundRequested(enabled); } catch { } }
        public string windowChromeState() { try { return WindowChromeStateProvider != null ? (WindowChromeStateProvider() ?? "{}") : "{}"; } catch { return "{}"; } }
        public void setLockScreenChromeVisible(bool visible) { }
        public void setFixedWake(bool enabled, string packageName) { }
        public void setFrameRate(string frameRate) { }
        public void notifySettingsChanged() => postEval("window.__foliaSettingsChanged&&window.__foliaSettingsChanged()");
        public void notifyOverlayReady() { }
        public bool setOverlay(bool enabled, bool allApps, double opacity)
        {
            // Windows 版不再自建全屏悬浮窗；上游同款改为「播放页透明背景」开关。
            return false;
        }
        public void setOverlayOpacity(double opacity)
        {
            if (!double.IsNaN(opacity) && !double.IsInfinity(opacity)) settings.SetDouble("overlayOpacity", Math.Min(1, Math.Max(0.1, opacity)));
            try { if (OverlayOpacityRequested != null) OverlayOpacityRequested(opacity); } catch { }
        }
        public void reloadOverlay()
        {
            try { if (OverlayReloadRequested != null) OverlayReloadRequested(); } catch { }
        }
        // Tray / 测试用的桌面壳入口（前端桥也暴露，不会干扰原有调用）。
        public void setWallpaperMode(bool enabled)
        {
            try { if (WallpaperModeRequested != null) WallpaperModeRequested(enabled); } catch { }
        }
        public string desktopUiState()
        {
            return new JsonObjectBuilder()
                .Bool("wallpaper", WallpaperModeProvider != null && WallpaperModeProvider())
                .Bool("overlayRunning", OverlayRunningProvider != null && OverlayRunningProvider())
                .Bool("remoteEnabled", settings.Flag("remoteWindowEnabled"))
                .Bool("remoteLocked", settings.Flag("remoteWindowLocked"))
                .Bool("overlayEnabled", settings.Flag("overlayEnabled"))
                .Bool("transparentPlayerBackground", settings.Flag("transparentPlayerBackground"))
                .Str("playerCapRunner", PlayerCapRunnerStatusProvider != null ? (PlayerCapRunnerStatusProvider() ?? "") : "")
                .ToString();
        }
        public void setHudMode(bool enabled) { }
        public bool setStatusBarLyricsEnabled(bool enabled)
        {
            if (enabled) return false;
            settings.SetFlag("statusBarLyricsEnabled", false);
            return true;
        }
        public void setStatusBarLyricsOptions(string json)
        {
            var value = Json.ParseObject(json);
            if (value == null) return;
            if (value.ContainsKey("backgroundOpacity")) settings.SetDouble("statusBarLyricsBackgroundOpacity", Json.Num(value, "backgroundOpacity", 0.62));
            if (value.ContainsKey("width")) settings.SetDouble("statusBarLyricsWidth", Json.Num(value, "width", 0.8));
            if (value.ContainsKey("offsetX")) settings.SetDouble("statusBarLyricsOffsetX", Json.Num(value, "offsetX", 0.5));
            if (value.ContainsKey("fill")) settings.SetFlag("statusBarLyricsFill", Json.Flag(value, "fill"));
            if (value.ContainsKey("avoidWidth")) settings.SetDouble("statusBarLyricsAvoidWidth", Json.Num(value, "avoidWidth", 0.12));
            if (value.ContainsKey("avoidOffsetX")) settings.SetDouble("statusBarLyricsAvoidOffsetX", Json.Num(value, "avoidOffsetX", 0.5));
            if (value.ContainsKey("fontSize")) settings.SetDouble("statusBarLyricsFontSize", Json.Num(value, "fontSize", 14));
            if (value.ContainsKey("mode")) settings.SetStr("statusBarLyricsMode", Json.Str(value, "mode", "statusbar"));
            if (value.ContainsKey("locked")) settings.SetFlag("statusBarLyricsLocked", Json.Flag(value, "locked"));
        }
        public bool setLyricApiEnabled(bool enabled) => false;
        public bool setLyricApiMode(string mode) => false;
        public void requestIgnoreBatteryOptimization() { }
        public void openPermission(string kind) { }
        public void requestMicrophonePermission() { }
        public void startSystemAudio()
        {
            postEval("window.__foliaSystemAudioState&&window.__foliaSystemAudioState('running','PlayerCap 实时频谱')");
        }
        public void stopSystemAudio()
        {
            postEval("window.__foliaSystemAudioState&&window.__foliaSystemAudioState('stopped','')");
        }
        public void startMicrophoneSpectrum() { }
        public void stopMicrophoneSpectrum() { }
        public void setSpectrum(string payload) { }

        public string getSpectrumSettings()
        {
            var map = settings.Map("spectrum") as Dictionary<string, object> ?? new Dictionary<string, object>(settings.Map("spectrum"));
            return new JsonObjectBuilder()
                .Bool("enabled", map.TryGetValue("enabled", out var enabled) && enabled is bool flag && flag)
                .Str("source", map.TryGetValue("source", out var source) ? Convert.ToString(source) : "random")
                .Str("fileName", map.TryGetValue("fileName", out var fileName) ? Convert.ToString(fileName) : "")
                .Str("audioName", map.TryGetValue("audioName", out var audioName) ? Convert.ToString(audioName) : "")
                .Num("updatedAt", map.TryGetValue("updatedAt", out var updated) ? Convert.ToInt64(updated) : 0)
                .Num("gain", map.TryGetValue("gain", out var gain) ? Convert.ToDouble(gain) : 2.2)
                .ToString();
        }

        public string setSpectrumSettings(string json)
        {
            var incoming = Json.ParseObject(json);
            var merged = new Dictionary<string, object>(settings.Map("spectrum"));
            if (incoming != null)
            {
                foreach (var pair in incoming) merged[pair.Key] = pair.Value;
            }
            merged["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            settings.SetMap("spectrum", merged);
            return getSpectrumSettings();
        }

        public void pickSpectrumAudio()
        {
            OnUi(() =>
            {
                var file = LocalFiles.PickFile("选择频谱音频", "音频文件|*.mp3;*.m4a;*.wav;*.flac;*.ogg|所有文件|*.*");
                if (file == null) return;
                try
                {
                    files.SaveSpectrumAudio(file, out var audioName);
                    var merged = new Dictionary<string, object>(settings.Map("spectrum"))
                    {
                        ["fileName"] = Path.GetFileName(file),
                        ["audioName"] = audioName,
                        ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    };
                    settings.SetMap("spectrum", merged);
                }
                catch { }
            });
        }

        public string chooseRandomVisualizerMode(string songKey, string modesJson, string current)
        {
            try
            {
                var list = Json.ParseArray(modesJson) ?? new List<object>();
                var pool = list.OfType<string>().Where(mode => mode != current).ToList();
                if (pool.Count == 0) return current ?? "";
                return pool[new Random().Next(pool.Count)];
            }
            catch
            {
                return current ?? "";
            }
        }

        // ---- 主题 / AI ----

        public string themeCache() => settings.Str("themeCache");
        public void setThemeCache(string json) => settings.SetStr("themeCache", json ?? "");
        public void pushTheme(string json) => settings.SetStr("themeCache", json ?? "");
        public string cachedAiTheme(string songKey)
        {
            var map = settings.Map("aiThemes");
            return map.TryGetValue(songKey ?? "", out var value) ? Convert.ToString(value) : "";
        }

        public void saveAiTheme(string songKey, string json)
        {
            var map = new Dictionary<string, object>(settings.Map("aiThemes")) { [songKey ?? ""] = json ?? "" };
            settings.SetMap("aiThemes", map);
        }

        public string aiSettings() => ai.SettingsJson();
        public void setAiSettings(string baseUrl, string apiKey, string model) => ai.Save(baseUrl, apiKey, model);

        public void aiGenerate(string prompt, string callbackId)
        {
            Task.Run(() =>
            {
                var result = ai.Generate(prompt);
                postEval("window.__foliaAiResult&&window.__foliaAiResult(" + Json.Quote(callbackId) + "," + Json.Quote(result) + ")");
            });
        }

        public void aiCloudLookup(string songTitle, string songArtist, string lyricText, string callbackId)
        {
            if (aiCloud == null) return;
            aiCloud.Lookup(songTitle, songArtist, lyricText, callbackId, (id, result) =>
                postEval("window.__liteAiCloud&&window.__liteAiCloud(" + Json.Quote(id) + "," + Json.Quote(result) + ")"));
        }

        public void aiCloudPing(string callbackId)
        {
            if (aiCloud == null) return;
            aiCloud.Ping(callbackId, (id, result) =>
                postEval("window.__liteAiCloudPing&&window.__liteAiCloudPing(" + Json.Quote(id) + "," + Json.Quote(result) + ")"));
        }

        public void aiCloudUpload(string songTitle, string songArtist, string payloadJson)
        {
            if (aiCloud != null) aiCloud.Upload(songTitle, songArtist, payloadJson);
        }

        // ---- 本地文件 ----

        public void pickFont(string callbackId)
        {
            OnUi(() =>
            {
                var file = LocalFiles.PickFile("选择歌词字体", "字体文件|*.ttf;*.otf;*.woff;*.woff2|所有文件|*.*");
                string result;
                if (file == null) result = "{\"ok\":false,\"error\":\"未选择字体\"}";
                else
                {
                    try
                    {
                        files.SaveFont(file, out var saved);
                        result = saved;
                    }
                    catch (Exception error)
                    {
                        result = new JsonObjectBuilder().Bool("ok", false).Str("error", error.Message).ToString();
                    }
                }
                postEval("window.__foliaFontPicked&&window.__foliaFontPicked(" + Json.Quote(callbackId) + "," + Json.Quote(result) + ")");
            });
        }

        public string fontAsset() => files.FontAsset();
        public void clearFontAsset() => files.ClearFont();

        public void pickVideo(string callbackId)
        {
            OnUi(() =>
            {
                var file = LocalFiles.PickFile("选择背景视频", "视频文件|*.mp4;*.webm;*.mkv;*.mov|所有文件|*.*");
                string result;
                if (file == null) result = "{\"ok\":false,\"error\":\"未选择视频\"}";
                else
                {
                    try
                    {
                        files.SaveVideo(file, out var saved);
                        result = saved;
                    }
                    catch (Exception error)
                    {
                        result = new JsonObjectBuilder().Bool("ok", false).Str("error", error.Message).ToString();
                    }
                }
                postEval("window.__foliaVideoPicked&&window.__foliaVideoPicked(" + Json.Quote(callbackId) + "," + Json.Quote(result) + ")");
            });
        }

        public string videoAsset() => files.VideoAsset();
        public void clearVideoAsset() => files.ClearVideo();

        public void pickCappellaImages(string kind, string callbackId)
        {
            OnUi(() =>
            {
                var file = LocalFiles.PickFile("选择图片", "图片|*.png;*.jpg;*.jpeg;*.webp;*.gif|所有文件|*.*", true);
                string result;
                if (file == null) result = "[]";
                else
                {
                    try { result = files.SaveCappella(kind, MultiFiles(file)); }
                    catch { result = "[]"; }
                }
                postEval("window.__foliaCappellaPicked&&window.__foliaCappellaPicked(" + Json.Quote(callbackId) + "," + Json.Quote(result) + ")");
            });
        }

        private static IEnumerable<string> MultiFiles(string file) => new[] { file };

        public string cappellaAssets(string kind) => files.Cappella(kind);
        public void clearCappellaAssets(string kind) => files.ClearCappella(kind);

        // ---- 歌词匹配 ----

        public int startSearch(string query)
        {
            return lyrics.StartSearch(query ?? "");
        }

        public string pollSearch(int token)
        {
            return lyrics.PollSearch(token);
        }

        public int startPreview(string candidateId)
        {
            var token = Interlocked.Increment(ref tokenSeq);
            Task.Run(() =>
            {
                try
                {
                    var json = lyrics.Preview(candidateId);
                    if (!string.IsNullOrEmpty(json)) lock (previews) previews[token] = json;
                }
                catch { }
            });
            return token;
        }

        public string pollPreview(int token)
        {
            lock (previews) return previews.TryGetValue(token, out var value) ? value : "";
        }

        public void applyLyric(string id)
        {
            var track = media.Current;
            var copy = track == null ? null : new MediaTrack { Key = track.Key, Title = track.Title, Artist = track.Artist, Album = track.Album, Duration = track.Duration };
            Task.Run(() => lyrics.Apply(id, copy));
        }

        public void clearMatch()
        {
            var track = media.Current;
            var copy = track == null ? null : new MediaTrack { Key = track.Key, Title = track.Title, Artist = track.Artist, Album = track.Album, Duration = track.Duration };
            lyrics.ClearManual(copy);
        }

        public void clearLyricCache() => lyrics.ClearCache();

        // ---- 模组 ----

        public string listMods() => mods.List();
        public void setModEnabled(string id, bool enabled) => mods.SetEnabled(id, enabled);
        public void removeMod(string id) => mods.Remove(id);
        public string modsPath() => mods.PathRoot;
        public void openModsFolder() => mods.OpenFolder();
        public string modMarketCatalog()
        {
            // 与 Android 2.3.6 对齐：同步入口只读缓存并在后台刷新，绝不在 UI 线程等网络。
            mods.Prefetch();
            return mods.CachedCatalog();
        }
        public void modMarketCatalogAsync(string callbackId) => mods.CatalogAsync(callbackId ?? "");
        public string modMarketReadme(string url) => mods.Readme(url);
        public string installMarketMod(string url, string sha256) => mods.Install(url, sha256);
        public string modMarketInstallStatus(string callbackId) => mods.InstallStatus(callbackId);
        public void installMarketModAsync(string url, string sha256, string callbackId) => mods.InstallAsync(url, sha256, callbackId);
        public string consumeCallback(string callbackId) => mods.ConsumeCallback(callbackId);

        public string fsList(string path) => fileManager.List(path);
        public string fsCopy(string src, string dst, bool move) => fileManager.Copy(src, dst, move);
        public string fsExtractMod(string zipPath) => fileManager.ExtractMod(zipPath);
        public string fsInspectModZip(string zipPath) => fileManager.InspectZip(zipPath);
        public string fsZipMod(string src, string dst) => fileManager.ZipMod(src, dst);
        public string fsDelete(string path) => fileManager.Delete(path);
        public bool fsHasAllFilesAccess() => fileManager.HasAllFilesAccess();
        public void fsRequestAllFilesAccess() => fileManager.RequestAllFilesAccess();

        public void pickModZip(string callbackId)
        {
            OnUi(() =>
            {
                var file = LocalFiles.PickFile("导入模组压缩包", "模组包|*.zip|所有文件|*.*");
                var result = file == null ? "{\"ok\":false,\"error\":\"未选择文件\"}" : mods.ImportZip(file);
                postEval("window.__foliaModPicked&&window.__foliaModPicked(" + Json.Quote(callbackId) + "," + Json.Quote(result) + ")");
            });
        }

        // ---- 其它 ----

        public string listApps() => "[]";
        public string getAppFilter(string kind) => "{\"enabled\":false,\"packages\":\"\",\"mode\":\"allow\"}";
        public void setAppFilter(string kind, bool enabled, string packages, string mode) { }
        public bool hasUsageAccess() => true;
        public void openUsageAccessSettings() { }
        public bool isGeckoBuild() => false;
        public string getFoliaStatus() => FoliaStatusJson();
        public string getFoliaFeatures(string trackId) => null;
        public string getFoliaBeats(string title, string artist, string album, double durationMs) => null;
        public void openFolia() { }
        public void toast(string text) { }

        // ---- 多端同步（LAN v2） ----

        public string lanStatus() => lan != null ? lan.StatusJson() : LanStateJson();
        public string lanScan() => lan != null ? lan.LanScan() : LanStateJson();
        public string lanSelectPeer(string id) => lan != null ? lan.SelectPeer(id) : LanStateJson();
        public void lanConnect(string code) { if (lan != null) lan.Connect(code ?? ""); }
        public string lanDisconnect() => lan != null ? lan.Disconnect() : LanStateJson();
        public void scanQrImage() { }
        public void lanSetStyle(string id) { if (lan != null) lan.SetStyle(id ?? ""); }
        public void lanSetBackground(string id) { if (lan != null) lan.SetBackground(id ?? ""); }
        public void lanSetIntensity(string value) { if (lan != null) lan.SetIntensity(value ?? ""); }
        public void lanSetTuning(string mode, string patchJson) { if (lan != null) lan.SetTuning(mode ?? "", patchJson ?? ""); }
        public void lanResetStyle() { if (lan != null) lan.ResetStyle(); }
        public void lanSetVolume(double value) { if (lan != null) lan.SetVolume(value); }
        public void lanSetMuted(bool muted) { if (lan != null) lan.SetMuted(muted); }
        public void lanApplyStyle(string json) { if (lan != null) lan.ApplyStyle(json ?? ""); }
        public void lanPushTheme(string json) { if (lan != null) lan.PushTheme(json ?? ""); }
        public string lanPushLyrics() => lan != null ? lan.PushLyrics() : "";

        public string lanHostStatus() => lan != null ? lan.HostStatusJson() : "{}";
        public void lanHostPairWindow(bool open) { if (lan != null) lan.HostPairWindow(open); }
        public void lanHostRotate() { if (lan != null) lan.HostRotate(); }
        public void lanHostRevokeAll() { if (lan != null) lan.HostRevokeAll(); }
        public void lanHostRevokeClient(string id) { if (lan != null) lan.HostRevokeClient(id ?? ""); }
        public void lanHostClearThemeOverride() { if (lan != null) lan.HostClearThemeOverride(); }
        public void lanHostPush(string json) { if (lan != null) lan.HostPush(json ?? ""); }
        public string lanHostCommands(int since) => lan != null ? lan.HostCommands(since) : "[]";
        public void lanHostAck(int seq) { if (lan != null) lan.HostAck(seq); }

        public void copyText(string text)
        {
            var value = text ?? "";
            OnUi(() => { try { Clipboard.SetText(value); } catch { } });
        }

        public void openUrl(string url)
        {
            var safe = url ?? "";
            if (!safe.StartsWith("http://") && !safe.StartsWith("https://")) return;
            try { Process.Start(new ProcessStartInfo { FileName = safe, UseShellExecute = true }); } catch { }
        }

        public void openFullMode() => openUrl("https://www.bilibili.com/toy/foila");
        public void exitApp() => exit();
        public bool checkUpdate(bool force) => updateChecker != null && updateChecker.Check(force);
        public void ignoreUpdate(string version)
        {
            settings.SetStr("ignoredUpdateVersion", version ?? "");
            if (updateChecker != null) updateChecker.Ignore(version);
        }
        public void openDownloadPage()
        {
            var url = updateChecker != null ? (updateChecker.Url ?? "") : "";
            if (url.Length == 0) url = UpdateChecker.ReleasesUrl;
            openUrl(url);
        }

        public void bringToFront()
        {
            OnUi(() =>
            {
                var form = ui();
                if (form == null || form.IsDisposed) return;
                if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
                form.Show();
                form.Activate();
                form.BringToFront();
            });
        }

        public bool resumeSystemPlayback()
        {
            // 唤起（自动拉起系统播放器）功能已按用户要求删除；保留方法名只为兼容旧页面调用。
            // 无歌时只显示「请使用任意音乐播放器播放音乐」的提示，不再自动点播放。
            return false;
        }

        // 设置先落到本地偏好；LAN 服务就绪后再由它按 key 启停/刷新服务。
        private void ApplyLanPref(string key, string value)
        {
            if (lan != null && lan.HandlePref(key, value)) return;
            var flag = value == "true";
            switch (key)
            {
                case "folia_link":
                case "lan_enabled":
                    settings.SetFlag("lanEnabled", flag);
                    break;
                case "lan_target":
                    var target = (value ?? "").Trim().ToLowerInvariant();
                    if (target == "lan") target = "control";
                    if (target != "host" && target != "control" && target != "device") target = "device";
                    settings.SetStr("lanTarget", target);
                    break;
                case "lan_accept_lyrics": settings.SetFlag("lanAcceptLyrics", flag); break;
                case "lan_accept_theme": settings.SetFlag("lanAcceptTheme", flag); break;
                case "lan_accept_style": settings.SetFlag("lanAcceptStyle", flag); break;
                case "lan_allow_transport": settings.SetFlag("lanAllowTransport", flag); break;
                case "lan_allow_volume": settings.SetFlag("lanAllowVolume", flag); break;
                case "lan_allow_queue": settings.SetFlag("lanAllowQueue", flag); break;
                case "lan_allow_lyrics": settings.SetFlag("lanAllowLyrics", flag); break;
                case "lan_allow_theme": settings.SetFlag("lanAllowTheme", flag); break;
                case "lan_allow_style": settings.SetFlag("lanAllowStyle", flag); break;
                case "lan_allow_pair": settings.SetFlag("lanAllowPair", flag); break;
                case "lan_device_name":
                    var name = new string((value ?? "").Where(ch => ch >= 32 && ch != 127).ToArray()).Trim();
                    if (name.Length > 32) name = name.Substring(0, 32);
                    settings.SetStr("lanDeviceName", name);
                    break;
            }
        }

        private void OnUi(Action action)
        {
            var form = ui();
            if (form == null || form.IsDisposed)
            {
                try { action(); } catch { }
                return;
            }
            try { form.BeginInvoke(action); } catch { }
        }
    }
}
