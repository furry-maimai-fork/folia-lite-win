// shell/native/Media.cs
// Hook-only playback adapter. There is no SMTC / Windows system-media reader anymore:
// PlayerCap (the hook) is the only source of track, progress, lyrics and (for SodaMusic) controls.
// LAN still talks to this small facade so its state follows the same PlayerCap hook.

using System;

namespace FoliaLite.Native
{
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
        private readonly PlayerCapClient hook;
        private readonly SodaTransport soda;
        private readonly NetEaseTransport netease;
        private readonly PlayerCdpTransport cdp;
        private readonly Action<string> log;
        private MediaTrack lastTrack;
        private MediaTrack previous;

        public MediaService(PlayerCapClient hook, SodaTransport soda, NetEaseTransport netease, PlayerCdpTransport cdp, Action<string> log = null)
        {
            this.hook = hook;
            this.soda = soda;
            this.netease = netease;
            this.cdp = cdp;
            this.log = log;
        }

        public void Start() { }
        public void Dispose() { }

        /// <summary>Maintain the previous track; call from the 500ms bridge tick.</summary>
        public void Tick()
        {
            var current = Current;
            if (current == null) { lastTrack = null; previous = null; return; }
            if (lastTrack == null || !string.Equals(lastTrack.Key, current.Key, StringComparison.Ordinal))
            {
                if (lastTrack != null) previous = lastTrack;
                lastTrack = current;
            }
        }

        /// <summary>Current PlayerCap hook track. Null while no supported player/track is active.</summary>
        public MediaTrack Current
        {
            get
            {
                try { return hook != null && hook.HasActiveTrack ? hook.TrackSnapshot() : null; }
                catch { return null; }
            }
        }

        public MediaTrack Previous => previous;
        public bool IsPlaying => Current != null && hook != null && hook.IsPlaying;

        /// <summary>LAN host 用：把本机封面 URL 转成控制端可加载的 data URL；非本机封面原样返回。</summary>
        public string CoverDataUrl(string coverUrl)
        {
            try { return hook != null ? hook.CoverDataUrl(coverUrl) : ""; }
            catch { return ""; }
        }
        public double Speed => 1.0;

        public long PositionMs()
        {
            try { return Current == null ? 0 : (long)Math.Max(0, hook.PositionMs()); }
            catch { return 0; }
        }

        public string QueueJson()
        {
            try
            {
                if (Current != null && hook != null)
                {
                    var q = hook.QueueJson();
                    if (!string.IsNullOrEmpty(q) && q != "{}") return q;
                }
            }
            catch { }
            return "{\"entries\":[],\"cursor\":0,\"error\":\"\"}";
        }

        /// <summary>All controls go through the hook: SodaMusic inspector or NetEase CDP player bar.</summary>
        public void Control(string action, long seekMs)
        {
            try
            {
                if (hook == null || !hook.HasActiveTrack) return;
                var player = (hook.ActivePlayer ?? "").Trim().ToLowerInvariant();
                string detail;
                if (player == "sodamusic") { if (soda != null) soda.TryControl(action, seekMs, hook.IsPlaying, out detail); }
                else if (player == "cloudmusicv3") { if (netease != null) netease.TryControl(action, seekMs, hook.IsPlaying, out detail); }
                else if (cdp != null && (player == "spotify" || player == "kugou" || player == "kuwo" || player == "coolradio"))
                {
                    cdp.TryControl(player, action, seekMs, hook.DurationMs, hook.IsPlaying, out detail);
                }
            }
            catch (Exception error) { try { log?.Invoke("[media] hook control failed: " + error.Message); } catch { } }
        }

        /// <summary>Active hook player, mapped to the legacy package label consumed by LAN/state.</summary>
        public string LastSource
        {
            get
            {
                if (Current == null || hook == null) return "";
                var player = (hook.ActivePlayer ?? "").Trim();
                switch (player.ToLowerInvariant())
                {
                    case "sodamusic": return "SodaMusic.exe";
                    case "cloudmusicv3": return "cloudmusic.exe";
                    case "qqmusic": return "QQMusic.exe";
                    case "kugou": return "kugou.exe";
                    case "kuwo": return "KwMusic.exe";
                    case "applemusic": return "AppleMusic.exe";
                    case "spotify": return "Spotify.exe";
                    case "wesing": return "WeSing.exe";
                    case "coolradio": return "coolradio.exe";
                    default: return player;
                }
            }
        }
    }
}
