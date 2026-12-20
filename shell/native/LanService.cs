// shell/native/LanService.cs
// Facade for LAN multi-device sync: owns LanHost + LanLink, maps settings/prefs, builds state.lan,
// and exposes the overlay accessors NativeBridge.state()/lyric()/getQueue()/control() need.
//
// Wiring summary (see LanHost.cs / LanLink.cs):
//   * new LanService(settings, media, lyrics, log, Program.AppVersion) once, call Start(), call Tick() from bridge.Tick().
//   * NativeBridge.setPref -> lan.HandlePref(key, value) (handles folia_link / lan_target / lan_accept_* / lan_allow_* / lan_device_name).
//   * state(): use lan.StatusJson(), lan.StateLanThemeJson(), lan.TrackJsonForState(...), lan.QueueJsonForState(...),
//     lan.StatePlaying(...), lan.StatePositionMs(...), lan.StateFoliaRev(...), lan.StateLyricRev(...), lan.StateLyricStatus(...),
//     lan.LyricJson(...).
//   * control()/selectQueueItem()/shuffleFoliaQueue(): call lan.Control / lan.SelectQueueItem / lan.Shuffle first; if true, stop.
//   * getQueue(): lan.QueueJsonForGetQueue(media.QueueJson()); lyric(): lan.LyricJson(lyrics.DocJson()).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FoliaLite.Native
{
    internal sealed class LanService : IDisposable
    {
        private readonly object gate = new object();
        private readonly Action<string> logSink;
        internal readonly Settings Settings;
        internal readonly MediaService Media;
        internal readonly LyricsManager Lyrics;
        internal readonly LanOptions Options;
        internal readonly string Version;
        private readonly LanHost host;
        private readonly LanLink link;
        private string deviceId = "";
        private bool started;
        private bool disposed;
        private string appliedRole = "";
        private bool appliedEnabled;
        private readonly object nativeRevGate = new object();
        private string lastNativeQueueSig;
        private int nativeQueueRev;

        public LanService(Settings settings, MediaService media, LyricsManager lyrics, Action<string> log = null, string version = null, LanOptions options = null)
        {
            Settings = settings ?? throw new ArgumentNullException("settings");
            Media = media ?? throw new ArgumentNullException("media");
            Lyrics = lyrics ?? throw new ArgumentNullException("lyrics");
            logSink = log;
            Version = string.IsNullOrEmpty(version) ? "0.0.6" : version;
            Options = options ?? new LanOptions();
            host = new LanHost(this);
            link = new LanLink(this);
            EnsureDeviceId();
        }

        internal void Log(string message)
        {
            try { if (logSink != null) logSink(message ?? ""); } catch { }
        }

        private void EnsureDeviceId()
        {
            lock (gate)
            {
                deviceId = Settings.Str("lanDeviceId").Trim();
                if (deviceId.Length == 0)
                {
                    deviceId = Guid.NewGuid().ToString();
                    try { Settings.SetStr("lanDeviceId", deviceId); } catch { }
                }
                if (deviceId.Length > 64) deviceId = deviceId.Substring(0, 64);
            }
        }

        public string DeviceId { get { lock (gate) return deviceId; } }

        public string DeviceName
        {
            get
            {
                var fallback = LanProtocol.SanitizeName(Environment.MachineName, "Windows", 32);
                return LanProtocol.SanitizeName(Settings.Str("lanDeviceName"), fallback, 32);
            }
        }

        public static string NormalizeRole(string raw)
        {
            var value = (raw ?? "").Trim().ToLowerInvariant();
            if (value == "host") return "host";
            if (value == "control" || value == "lan") return "control";
            return "device";
        }

        private string Role { get { return NormalizeRole(Settings.Str("lanTarget", "device")); } }
        private bool Enabled { get { return Settings.Flag("lanEnabled", true); } }

        private static bool ParseFlag(string value)
        {
            if (value == null) return false;
            var text = value.Trim().ToLowerInvariant();
            return text == "true" || text == "1" || text == "yes" || text == "on";
        }

        /* ================================================================ lifecycle */

        public void Start()
        {
            if (disposed) return;
            started = true;
            Refresh();
        }

        /// <summary>Re-evaluate the role/enabled flags and start/stop host or control accordingly.</summary>
        public void Refresh()
        {
            if (disposed) return;
            var role = Role;
            var enabled = Enabled;
            appliedRole = role;
            appliedEnabled = enabled;
            try
            {
                if (enabled && role == "host")
                {
                    link.Stop();
                    host.Start();
                }
                else if (enabled && role == "control")
                {
                    host.Stop();
                    link.Start();
                }
                else
                {
                    link.Stop();
                    host.Stop();
                }
            }
            catch (Exception error)
            {
                Log("[lan] refresh failed: " + error.Message);
            }
        }

        /// <summary>Called from NativeBridge.Tick() (~500ms). Converges role/enabled if settings changed elsewhere.</summary>
        public void Tick()
        {
            if (disposed || !started) return;
            var role = Role;
            var enabled = Enabled;
            if (role != appliedRole || enabled != appliedEnabled) Refresh();
            if (enabled && role == "host") host.Tick();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            started = false;
            try { link.Dispose(); } catch { }
            try { host.Dispose(); } catch { }
        }

        /* ================================================================ prefs */

        /// <summary>
        /// Handles prefs sent by the page's setPref(): folia_link, lan_enabled, lan_target,
        /// lan_device_name, lan_accept_lyrics/theme/style, lan_allow_*, lan_port.
        /// Returns true when the key belongs to LAN.
        /// </summary>
        public bool HandlePref(string key, string value)
        {
            if (string.IsNullOrEmpty(key)) return false;
            var name = key.Trim();
            switch (name)
            {
                case "folia_link":
                case "lan_enabled":
                    Settings.SetFlag("lanEnabled", ParseFlag(value));
                    break;
                case "lan_target":
                    Settings.SetStr("lanTarget", NormalizeRole(value));
                    break;
                case "lan_device_name":
                    Settings.SetStr("lanDeviceName", LanProtocol.SanitizeName(value, LanProtocol.SanitizeName(Environment.MachineName, "Windows", 32), 32));
                    break;
                case "lan_accept_lyrics":
                    Settings.SetFlag("lanAcceptLyrics", ParseFlag(value));
                    link.OnAcceptChanged();
                    break;
                case "lan_accept_theme":
                    Settings.SetFlag("lanAcceptTheme", ParseFlag(value));
                    break;
                case "lan_accept_style":
                    Settings.SetFlag("lanAcceptStyle", ParseFlag(value));
                    break;
                case "lan_allow_transport":
                    Settings.SetFlag("lanAllowTransport", ParseFlag(value));
                    break;
                case "lan_allow_volume":
                    Settings.SetFlag("lanAllowVolume", ParseFlag(value));
                    break;
                case "lan_allow_queue":
                    Settings.SetFlag("lanAllowQueue", ParseFlag(value));
                    break;
                case "lan_allow_lyrics":
                    Settings.SetFlag("lanAllowLyrics", ParseFlag(value));
                    break;
                case "lan_allow_theme":
                    Settings.SetFlag("lanAllowTheme", ParseFlag(value));
                    break;
                case "lan_allow_style":
                    Settings.SetFlag("lanAllowStyle", ParseFlag(value));
                    break;
                case "lan_allow_pair":
                    Settings.SetFlag("lanAllowPair", ParseFlag(value));
                    break;
                case "lan_port":
                    int port;
                    if (int.TryParse(value, out port)) Settings.SetInt("lanPort", Math.Min(65535, Math.Max(1024, port)));
                    break;
                default:
                    return false;
            }
            Refresh();
            return true;
        }

        private string AcceptJson()
        {
            return new JsonObjectBuilder()
                .Bool("lyrics", Settings.Flag("lanAcceptLyrics", true))
                .Bool("theme", Settings.Flag("lanAcceptTheme", true))
                .Bool("style", Settings.Flag("lanAcceptStyle", false))
                .ToString();
        }

        /* ================================================================ state.lan */

        public string StatusJson()
        {
            var role = Role;
            var enabled = Enabled;
            return new JsonObjectBuilder()
                .Bool("enabled", enabled)
                .Str("target", role)
                .Str("role", role)
                .Bool("connected", link.Connected)
                .Bool("scanning", link.Scanning)
                .Str("host", link.Host)
                .Num("port", link.Port)
                .Str("name", link.HostName)
                .Str("hostId", link.HostId)
                .Str("error", link.Error)
                .Raw("peers", link.PeersJson())
                .Str("selectedPeerId", link.PeerIdSelected)
                .Raw("permissions", link.PermissionsJsonOrNull)
                .Raw("capabilities", link.CapabilitiesJsonOrNull)
                .Raw("accept", AcceptJson())
                .Raw("styles", link.StylesJsonOrNull)
                .Num("styleRev", link.StyleRev)
                .Num("themeRev", link.ThemeRev)
                .Num("volume", link.Volume)
                .Bool("muted", link.Muted)
                .Raw("hostService", host.SummaryJson())
                .ToString();
        }

        /// <summary>state.lanTheme: remote flat theme while controlling; "null" otherwise.</summary>
        public string StateLanThemeJson()
        {
            return link.StateLanThemeJson();
        }

        /* ================================================================ bridge control methods */

        public string LanScan()
        {
            if (Enabled && Role == "control") link.Scan();
            return StatusJson();
        }

        public string SelectPeer(string id)
        {
            link.SelectPeer(id ?? "");
            return StatusJson();
        }

        public void Connect(string code)
        {
            if (Enabled && Role == "control") link.Connect(code ?? "");
        }

        public string Disconnect()
        {
            link.Disconnect();
            return StatusJson();
        }

        public void RefreshNow() { link.RefreshNow(); }

        public void SetStyle(string id) { link.SetStyle(id); }
        public void SetBackground(string id) { link.SetBackground(id); }
        public void SetIntensity(string value) { link.SetIntensity(value); }
        public void SetTuning(string mode, string patchJson) { link.SetTuning(mode, patchJson); }
        public void ResetStyle() { link.ResetStyle(); }
        public void SetVolume(double value) { link.SetVolume(value); }
        public void SetMuted(bool muted) { link.SetMuted(muted); }
        public void ApplyStyle(string json) { link.ApplyStyle(json); }
        public void PushTheme(string json) { link.PushTheme(json); }
        public string PushLyrics() { return link.PushLyrics(); }

        /* ================================================================ host bridge methods */

        public string HostStatusJson() { return host.StatusJson(); }
        public void HostPairWindow(bool open) { host.SetPairWindow(open); }
        public void HostRotate() { host.RotateCode(); }
        public void HostRevokeAll() { host.RevokeAll(); }
        public void HostRevokeClient(string id) { host.RevokeClient(id ?? ""); }
        public void HostClearThemeOverride() { host.ClearThemeOverride(); }
        public void HostPush(string json) { host.Push(json ?? ""); }
        public string HostCommands(int since) { return host.CommandsSince(since); }
        public void HostAck(int seq) { host.Ack(seq); }

        public bool IsHostRunning { get { return host.Running; } }
        public int HostPort { get { return host.Port; } }
        public string HostLastError { get { return host.LastError; } }

        // optional host-side lyric override bridge helpers
        public bool HostLyricOverrideActive { get { return host.LyricOverrideActive; } }
        public string HostLyricJson() { return host.HostLyricJson(); }
        public int HostLyricJsonRevision() { return host.HostLyricJsonRevision(); }

        /* ================================================================ control overlay accessors */

        public bool IsExternalActive() { return link.IsExternalActive(); }
        public bool IsAcceptLyrics() { return Settings.Flag("lanAcceptLyrics", true); }
        public int ExternalQueueRevision { get { return link.DataRevision; } }

        public string ExternalTrackJson() { return link.ExternalTrackJson(); }
        public string ExternalQueueJson() { return link.ExternalQueueJson(); }
        public string ExternalLyricJson() { return link.ExternalLyricJson(); }
        public string ExternalSnapshotJson() { return link.ExternalSnapshotJson(); }
        public double ExternalPositionMs() { return link.ExternalPositionMs(); }
        public bool ExternalPlaying { get { return link.ExternalPlaying; } }

        /// <summary>
        /// Revision for state.foliaRev. While the remote overlay is active: the remote data revision. While the control
        /// link is up but the host is idle (local queue/lyrics fallback): a content-derived revision in its own numeric
        /// range so local queue changes still trigger stateFull(); otherwise the caller's native revision.
        /// </summary>
        public int StateFoliaRev(int nativeRev)
        {
            if (link.IsExternalActive()) return link.DataRevision;
            if (!link.IsConnectedNow()) return nativeRev;
            string signature;
            try
            {
                var current = Media.Current;
                signature = (current == null ? "" : current.Key) + "|" + (Media.QueueJson() ?? "");
            }
            catch { signature = ""; }
            lock (nativeRevGate)
            {
                if (signature != lastNativeQueueSig)
                {
                    lastNativeQueueSig = signature;
                    nativeQueueRev += 1;
                }
                return 1000000 + nativeQueueRev;
            }
        }

        /// <summary>Speed for state.speed: remote playback is treated as 1x while the remote overlay is active.</summary>
        public double StateSpeed(double nativeSpeed)
        {
            return link.IsExternalActive() ? 1.0 : nativeSpeed;
        }

        /// <summary>Last LAN error string (same value as state.lan.error), for queue-result callbacks.</summary>
        public string LastError { get { return link.Error; } }

        /// <summary>Revision for state.lyricRev: remote lyric data rev (accepting), host override, or native.</summary>
        public int StateLyricRev(int nativeRev)
        {
            if (link.IsExternalActive() && link.IsAcceptLyrics())
            {
                var rev = link.ExternalLyricRevision();
                if (rev >= 0) return rev;
            }
            if (host.LyricOverrideActive && host.Running)
            {
                var overrideRev = host.HostLyricJsonRevision();
                if (overrideRev >= 0) return overrideRev;
            }
            return nativeRev;
        }

        public string StateLyricStatus(string nativeStatus)
        {
            if (link.IsExternalActive() && link.IsAcceptLyrics())
            {
                var status = link.ExternalLyricStatus();
                if (status.Length > 0) return status;
            }
            if (host.LyricOverrideActive && host.Running) return "推送歌词";
            return nativeStatus;
        }

        public bool StateManual(bool nativeManual)
        {
            if (link.IsExternalActive() && link.IsAcceptLyrics()) return false;
            if (host.LyricOverrideActive && host.Running) return false;
            return nativeManual;
        }

        public bool StatePlaying(bool nativePlaying)
        {
            return link.IsExternalActive() ? link.ExternalPlaying : nativePlaying;
        }

        public double StatePositionMs(double nativePositionMs)
        {
            return link.IsExternalActive() ? link.ExternalPositionMs() : nativePositionMs;
        }

        public double StateDurationMs(double nativeDurationMs)
        {
            return link.IsExternalActive() ? link.ExternalDurationMs : nativeDurationMs;
        }

        /// <summary>Track JSON for state(): remote "lan:" track while controlling, else native.</summary>
        public string TrackJsonForState(string nativeTrackJson)
        {
            if (!link.IsExternalActive()) return nativeTrackJson;
            return link.ExternalTrackJson();
        }

        /// <summary>Queue JSON for stateFull()/getQueue(): remote queue snapshot while controlling.</summary>
        public string QueueJsonForState(string nativeQueueJson)
        {
            if (!link.IsExternalActive()) return nativeQueueJson;
            var queue = link.ExternalQueueJson();
            return queue == "{}" ? nativeQueueJson : queue;
        }

        /// <summary>LyricData JSON for bridge lyric(): remote lyrics (accepting) / host override, else native.</summary>
        public string LyricJson(string nativeDocJson)
        {
            if (link.IsExternalActive() && link.IsAcceptLyrics())
            {
                var doc = link.ExternalLyricJson();
                if (doc.Length > 0) return doc;
            }
            if (host.LyricOverrideActive && host.Running)
            {
                var doc = host.HostLyricJson();
                if (doc.Length > 0) return doc;
            }
            return nativeDocJson;
        }

        /* ================================================================ routing helpers */

        public bool Control(string action, long seekMs)
        {
            return link.Control(action, seekMs);
        }

        public bool SelectQueueItem(string key)
        {
            return link.SelectQueueItem(key);
        }

        public bool Shuffle()
        {
            return link.Shuffle();
        }
    }
}
