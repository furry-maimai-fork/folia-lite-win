// shell/native/LanHost.cs
// Folia-Link v2 host ("被控端"): HTTP server on 45871..45880 + UDP discovery responder on 45870.
// Implements /api/ping, /api/pair, /api/state, /api/queue, /api/lyrics, /api/cmd, /api/ack.
// Requests from non-private addresses are rejected. Token auth uses x-folia-token.
// Transport commands are executed directly against MediaService; style commands are queued for the
// page (lanHostCommands / lanHostAck). setTheme writes the persisted host theme override.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace FoliaLite.Native
{
    internal sealed class LanHost : IDisposable
    {
        private readonly LanService owner;
        private readonly object gate = new object();
        private readonly RandomNumberGenerator rng = RandomNumberGenerator.Create();

        private TcpListener listener;
        private Thread acceptThread;
        private UdpClient udp;
        private Thread udpThread;
        private volatile bool running;
        private volatile int port;
        private volatile string startError = "";

        private sealed class HostToken
        {
            public string Id = "";
            public string Name = "";
            public string Platform = "";
            public long At;
            public long LastSeen;
        }

        private sealed class QueuedCommand
        {
            public int Seq;
            public string Cmd = "";
            public string ValueJson = "null";
            public long At;
        }

        private readonly Dictionary<string, HostToken> tokens = new Dictionary<string, HostToken>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> seen = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> persistedSeen = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly List<QueuedCommand> commands = new List<QueuedCommand>();

        private string code = "";
        private long codeExpiresAt;
        private bool pairWindow;
        private long pairWindowOpenedAt;
        private long pairBlockedUntil;
        private int wrongAttempts;

        private string stylesRaw = "";
        private string themeRaw = "";
        private string overrideRaw = "";
        private int styleRev;
        private int themeRev;
        private string lastStyleSig = "";
        private string lastThemeSig = "";
        private int stateRev;
        private string lastStateSig = "";
        private int commandSeq;
        private int ackedSeq;
        private int lastAckAt;

        private string lyricOverrideRaw = "";
        private string lyricOverrideKey = "";
        private int lyricOverrideLocalRev = -1;
        private int hostLyricRev;
        private string lastLyricSig = "";
        private int hostQueueRev;
        private string lastQueueSig = "";

        private string qrCacheLink = "";
        private string qrCacheData = "";
        private string lastLyricKey = "";
        private string lastLyricTitle = "";
        private string lastLyricArtist = "";
        private string lastLyricSource = "";

        public LanHost(LanService owner)
        {
            this.owner = owner;
        }

        public bool Running { get { return running; } }
        public int Port { get { return running ? port : 0; } }
        public string LastError { get { return startError; } }

        private Settings Settings { get { return owner.Settings; } }

        /* ================================================================ lifecycle */

        public bool Start()
        {
            lock (gate)
            {
                if (running) return true;
                startError = "";
            }
            LoadTokens();
            var options = owner.Options;
            TcpListener bound = null;
            var boundPort = 0;
            for (var candidate = options.PortStart; candidate <= options.PortEnd; candidate += 1)
            {
                var attempt = new TcpListener(IPAddress.Any, candidate);
                try
                {
                    attempt.Start();
                    bound = attempt;
                    boundPort = candidate;
                    break;
                }
                catch
                {
                    try { attempt.Stop(); } catch { }
                }
            }
            if (bound == null)
            {
                startError = "no-port";
                owner.Log("[lan] host: no free port in " + options.PortStart + ".." + options.PortEnd);
                return false;
            }
            lock (gate)
            {
                ResetSessionLocked();
                // persisted theme override is part of the host session: keep it across start only if still set
                overrideRaw = NormalizeThemeString(Settings.Str("lanHostThemeOverride"));
                lastThemeSig = "";
                var now = LanProtocol.NowMs();
                code = "";
                codeExpiresAt = 0;
                pairWindow = false;
                pairWindowOpenedAt = 0;
                pairBlockedUntil = 0;
                wrongAttempts = 0;
                RotateCodeLocked(now);
                listener = bound;
                port = boundPort;
                running = true;
            }
            acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "lan-host-http" };
            acceptThread.Start();
            StartUdp();
            owner.Log("[lan] host listening on 0.0.0.0:" + boundPort);
            return true;
        }

        public void Stop()
        {
            TcpListener closing;
            UdpClient closingUdp;
            Thread accept;
            Thread udpLoop;
            lock (gate)
            {
                if (!running && listener == null && udp == null) { ResetSessionLocked(); return; }
                running = false;
                closing = listener;
                listener = null;
                closingUdp = udp;
                udp = null;
                accept = acceptThread;
                acceptThread = null;
                udpLoop = udpThread;
                udpThread = null;
                // clearing the override + lyric override on stop/role change (README semantics)
                if (overrideRaw.Length > 0 || Settings.Str("lanHostThemeOverride").Length > 0)
                {
                    Settings.SetStr("lanHostThemeOverride", "");
                }
                overrideRaw = "";
                lyricOverrideRaw = "";
                lyricOverrideKey = "";
                port = 0;
                ResetSessionLocked();
            }
            try { closing?.Stop(); } catch { }
            try { closingUdp?.Close(); } catch { }
            try { if (accept != null && accept.IsAlive && accept != Thread.CurrentThread) accept.Join(800); } catch { }
            try { if (udpLoop != null && udpLoop.IsAlive && udpLoop != Thread.CurrentThread) udpLoop.Join(500); } catch { }
            owner.Log("[lan] host stopped");
        }

        public void Dispose()
        {
            Stop();
            try { rng.Dispose(); } catch { }
        }

        private void ResetSessionLocked()
        {
            stylesRaw = "";
            themeRaw = "";
            styleRev = 0;
            themeRev = 0;
            lastStyleSig = "";
            lastThemeSig = "";
            stateRev = 0;
            lastStateSig = "";
            commands.Clear();
            commandSeq = 0;
            ackedSeq = 0;
            lastAckAt = 0;
            lyricOverrideRaw = "";
            lyricOverrideKey = "";
            lyricOverrideLocalRev = -1;
            hostLyricRev = 0;
            lastLyricSig = "";
            hostQueueRev = 0;
            lastQueueSig = "";
            qrCacheLink = "";
            qrCacheData = "";
            seen.Clear();
            persistedSeen.Clear();
        }

        /* ================================================================ token persistence */

        private void LoadTokens()
        {
            lock (gate)
            {
                tokens.Clear();
                var raw = Settings.Str("lanHostTokensJson");
                var parsed = Json.Parse(raw);
                var map = parsed as Dictionary<string, object>;
                var now = LanProtocol.NowMs();
                if (map != null)
                {
                    foreach (var pair in map)
                    {
                        var record = pair.Value as Dictionary<string, object>;
                        if (record == null || string.IsNullOrEmpty(pair.Key)) continue;
                        var at = LanProtocol.Long(record, "at", now);
                        if (now - at > LanProtocol.TokenTtlMs) continue;
                        tokens[pair.Key] = new HostToken
                        {
                            Id = LanProtocol.Str(record, "id"),
                            Name = LanProtocol.Str(record, "name"),
                            Platform = LanProtocol.Str(record, "platform"),
                            At = at,
                            LastSeen = LanProtocol.Long(record, "lastSeen", at),
                        };
                    }
                }
                else
                {
                    var list = parsed as List<object>;
                    if (list != null)
                    {
                        foreach (var item in list)
                        {
                            var record = item as Dictionary<string, object>;
                            if (record == null) continue;
                            var token = LanProtocol.Str(record, "token");
                            if (token.Length == 0) continue;
                            var at = LanProtocol.Long(record, "at", now);
                            if (now - at > LanProtocol.TokenTtlMs) continue;
                            tokens[token] = new HostToken
                            {
                                Id = LanProtocol.Str(record, "id"),
                                Name = LanProtocol.Str(record, "name"),
                                Platform = LanProtocol.Str(record, "platform"),
                                At = at,
                                LastSeen = at,
                            };
                        }
                    }
                }
            }
        }

        private void SaveTokensLocked()
        {
            var first = true;
            var text = new StringBuilder("{");
            foreach (var pair in tokens)
            {
                if (!first) text.Append(',');
                first = false;
                var record = pair.Value;
                text.Append(Json.Quote(pair.Key)).Append(':');
                text.Append(new JsonObjectBuilder()
                    .Str("id", record.Id)
                    .Str("name", record.Name)
                    .Str("platform", record.Platform)
                    .Num("at", record.At)
                    .Num("lastSeen", record.LastSeen)
                    .ToString());
            }
            text.Append('}');
            try { Settings.SetStr("lanHostTokensJson", text.ToString()); } catch { }
        }

        /* ================================================================ pair window / code / tokens */

        private string NewCodeLocked()
        {
            return LanProtocol.RandomCode(rng, code);
        }

        private void RotateCodeLocked(long now)
        {
            code = NewCodeLocked();
            codeExpiresAt = now + LanProtocol.CodeTtlMs;
            wrongAttempts = 0;
        }

        private void EnsureCodeLocked(long now)
        {
            if (code.Length == 0 || now >= codeExpiresAt) RotateCodeLocked(now);
        }

        private bool WindowOpenLocked(long now)
        {
            if (!pairWindow) return false;
            if (now - pairWindowOpenedAt <= LanProtocol.PairWindowMs) return true;
            pairWindow = false;
            pairWindowOpenedAt = 0;
            return false;
        }

        public void Tick()
        {
            if (!running) return;
            MaybeExpireLyricOverride(owner.Media.Current);
        }

        public void SetPairWindow(bool open)
        {
            if (!running) return;
            lock (gate)
            {
                var now = LanProtocol.NowMs();
                if (open)
                {
                    if (!pairWindow || !WindowOpenLocked(now))
                    {
                        pairWindow = true;
                        pairWindowOpenedAt = now;
                        RotateCodeLocked(now);
                    }
                    else
                    {
                        pairWindowOpenedAt = now;
                        EnsureCodeLocked(now);
                    }
                }
                else
                {
                    pairWindow = false;
                    pairWindowOpenedAt = 0;
                }
            }
        }

        public void RotateCode()
        {
            lock (gate) RotateCodeLocked(LanProtocol.NowMs());
        }

        public void RevokeAll()
        {
            lock (gate)
            {
                tokens.Clear();
                seen.Clear();
                persistedSeen.Clear();
                SaveTokensLocked();
                RotateCodeLocked(LanProtocol.NowMs());
            }
        }

        public void RevokeClient(string clientId)
        {
            var id = clientId ?? "";
            if (id.Length == 0) return;
            lock (gate)
            {
                var remove = tokens.Where(pair => pair.Value.Id == id).Select(pair => pair.Key).ToList();
                foreach (var token in remove)
                {
                    tokens.Remove(token);
                    seen.Remove(token);
                    persistedSeen.Remove(token);
                }
                if (remove.Count > 0) SaveTokensLocked();
            }
        }

        public void ClearThemeOverride()
        {
            lock (gate)
            {
                overrideRaw = "";
                try { Settings.SetStr("lanHostThemeOverride", ""); } catch { }
                RefreshRevsLocked();
            }
        }

        private string IssueTokenLocked(string clientId, string clientName, string clientPlatform, long now)
        {
            // one active token per client.id: re-pairing replaces the old token
            if (clientId.Length > 0)
            {
                var existing = tokens.Where(pair => pair.Value.Id == clientId).Select(pair => pair.Key).ToList();
                foreach (var token in existing)
                {
                    tokens.Remove(token);
                    seen.Remove(token);
                    persistedSeen.Remove(token);
                }
            }
            while (tokens.Count >= LanProtocol.MaxTokens)
            {
                var oldest = tokens.OrderBy(pair => pair.Value.At).FirstOrDefault();
                if (oldest.Key == null) break;
                tokens.Remove(oldest.Key);
                seen.Remove(oldest.Key);
                persistedSeen.Remove(oldest.Key);
            }
            var fresh = LanProtocol.RandomToken(rng);
            tokens[fresh] = new HostToken
            {
                Id = clientId, Name = clientName, Platform = clientPlatform, At = now, LastSeen = now,
            };
            seen[fresh] = now;
            persistedSeen[fresh] = now;
            SaveTokensLocked();
            return fresh;
        }

        private bool Authenticate(string token, bool touch)
        {
            if (string.IsNullOrEmpty(token)) return false;
            lock (gate)
            {
                HostToken record;
                if (!tokens.TryGetValue(token, out record)) return false;
                var now = LanProtocol.NowMs();
                if (now - record.At > LanProtocol.TokenTtlMs)
                {
                    tokens.Remove(token);
                    seen.Remove(token);
                    persistedSeen.Remove(token);
                    SaveTokensLocked();
                    return false;
                }
                if (touch)
                {
                    seen[token] = now;
                    long previous;
                    if (!persistedSeen.TryGetValue(token, out previous) || now - previous > 10000)
                    {
                        record.LastSeen = now;
                        persistedSeen[token] = now;
                        SaveTokensLocked();
                    }
                }
                return true;
            }
        }

        private int OnlineCountLocked(long now)
        {
            var count = 0;
            foreach (var pair in tokens)
            {
                long at;
                if (seen.TryGetValue(pair.Key, out at) && now - at <= LanProtocol.ClientOnlineMs) count += 1;
            }
            return count;
        }

        private string ClientsJsonLocked(long now)
        {
            var rows = new List<KeyValuePair<long, string>>();
            foreach (var pair in tokens)
            {
                long at;
                if (!seen.TryGetValue(pair.Key, out at)) at = 0;
                at = Math.Max(at, pair.Value.LastSeen);
                var online = now - at <= LanProtocol.ClientOnlineMs;
                rows.Add(new KeyValuePair<long, string>(at, new JsonObjectBuilder()
                    .Str("id", pair.Value.Id)
                    .Str("name", pair.Value.Name)
                    .Str("platform", pair.Value.Platform)
                    .Bool("online", online)
                    .Num("lastSeen", at)
                    .Num("at", pair.Value.At)
                    .ToString()));
            }
            return new JsonArrayBuilder().Raw(string.Join(",", rows.OrderByDescending(row => row.Key).Take(LanProtocol.MaxClientsList).Select(row => row.Value))).ToString();
        }

        /* ================================================================ permissions / capabilities */

        private bool AllowPair { get { return Settings.Flag("lanAllowPair", true); } }

        private bool Permission(string key)
        {
            // old allowControl=false maps to all six write groups off
            var legacy = Settings.Flag("lanAllowControl", true);
            return Settings.Flag(key, legacy);
        }

        private string PermissionsJson()
        {
            return new JsonObjectBuilder()
                .Bool("allowTransport", Permission("lanAllowTransport"))
                .Bool("allowVolume", Permission("lanAllowVolume"))
                .Bool("allowQueue", Permission("lanAllowQueue"))
                .Bool("allowLyrics", Permission("lanAllowLyrics"))
                .Bool("allowTheme", Permission("lanAllowTheme"))
                .Bool("allowStyle", Permission("lanAllowStyle"))
                .Bool("allowPair", AllowPair)
                .ToString();
        }

        private static string CapabilitiesJson()
        {
            return new JsonObjectBuilder()
                .Bool("transport", true)
                .Bool("seek", true)
                .Bool("volume", false)
                .Bool("loop", false)
                .Bool("like", false)
                .Bool("queuePlayIndex", false)
                .Bool("queueShuffle", false)
                .Bool("styleWrite", true)
                .Bool("themeWrite", true)
                .Bool("lyricsWrite", true)
                .ToString();
        }

        private static bool CapabilityEnabled(string key)
        {
            switch (key)
            {
                case "transport": case "seek": case "styleWrite": case "themeWrite": case "lyricsWrite":
                    return true;
                default:
                    return false;
            }
        }

        /* ================================================================ theme / style / chrome state */

        private static string NormalizeThemeString(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var obj = Json.ParseObject(raw);
            if (obj == null || obj.Count == 0) return "";
            return FilterTheme(obj);
        }

        private static string FilterTheme(Dictionary<string, object> source)
        {
            if (source == null) return "";
            var builder = new JsonObjectBuilder();
            var any = false;
            foreach (var key in new[] { "name", "accentColor", "primaryColor", "secondaryColor", "backgroundColor", "isDaylight", "wordColors" })
            {
                object value;
                if (!source.TryGetValue(key, out value) || value == null) continue;
                if (key == "name" || key == "accentColor" || key == "primaryColor" || key == "secondaryColor" || key == "backgroundColor")
                {
                    var text = value as string;
                    if (text == null) continue;
                    builder.Str(key, text);
                    any = true;
                }
                else if (key == "isDaylight")
                {
                    if (!(value is bool)) continue;
                    builder.Bool(key, (bool)value);
                    any = true;
                }
                else if (key == "wordColors")
                {
                    var list = value as List<object>;
                    if (list == null) continue;
                    var rows = new List<string>();
                    foreach (var item in list)
                    {
                        var row = item as Dictionary<string, object>;
                        if (row == null) continue;
                        var word = LanProtocol.Str(row, "word");
                        var color = LanProtocol.Str(row, "color");
                        if (word.Length == 0 || color.Length == 0) continue;
                        rows.Add(new JsonObjectBuilder().Str("word", word).Str("color", color).ToString());
                    }
                    builder.Raw("wordColors", "[" + string.Join(",", rows) + "]");
                    any = true;
                }
            }
            return any ? builder.ToString() : "";
        }

        private string EffectiveThemeRawLocked()
        {
            return overrideRaw.Length > 0 ? overrideRaw : themeRaw;
        }

        private void RefreshRevsLocked()
        {
            var stylesSig = stylesRaw ?? "";
            if (stylesSig != lastStyleSig)
            {
                lastStyleSig = stylesSig;
                styleRev += 1;
            }
            var themeSig = EffectiveThemeRawLocked();
            if (themeSig != lastThemeSig)
            {
                lastThemeSig = themeSig;
                themeRev += 1;
            }
        }

        public string ThemeOverrideJson()
        {
            lock (gate) return overrideRaw.Length > 0 ? overrideRaw : "null";
        }

        public void Push(string payload)
        {
            if (!running) return;
            var json = Json.ParseObject(payload ?? "");
            if (json == null) return;
            lock (gate)
            {
                object stylesValue;
                if (json.TryGetValue("styles", out stylesValue))
                {
                    var styles = stylesValue as Dictionary<string, object>;
                    if (styles != null && styles.Count > 0)
                    {
                        stylesRaw = LanProtocol.CanonicalJson(styles);
                    }
                    else if (stylesValue == null || (stylesValue is Dictionary<string, object> && ((Dictionary<string, object>)stylesValue).Count == 0))
                    {
                        stylesRaw = "";
                    }
                }
                object themeValue;
                if (json.TryGetValue("theme", out themeValue))
                {
                    // During a host theme override the page pushes theme:null, meaning "do not change the
                    // override". Only a non-empty theme object replaces the last known local theme.
                    var theme = themeValue as Dictionary<string, object>;
                    if (theme != null && theme.Count > 0)
                    {
                        var filtered = FilterTheme(theme);
                        if (filtered.Length > 0) themeRaw = filtered;
                    }
                }
                RefreshRevsLocked();
            }
        }

        /* ================================================================ lyric override */

        private string CurrentTrackRawKey(MediaTrack track)
        {
            if (track == null) return "";
            var key = (track.Key ?? "").Trim();
            if (key.Length == 0) key = (track.Title ?? "") + "|" + (track.Artist ?? "");
            return key;
        }

        private bool LyricOverrideActiveLocked(string trackKey)
        {
            if (lyricOverrideRaw.Length == 0) return false;
            if (trackKey.Length == 0) return false;
            if (lyricOverrideKey.Length > 0 && lyricOverrideKey != trackKey) return false;
            return true;
        }

        private void MaybeExpireLyricOverride(MediaTrack track)
        {
            lock (gate)
            {
                if (lyricOverrideRaw.Length == 0) return;
                var trackKey = CurrentTrackRawKey(track);
                if (trackKey.Length == 0 || (lyricOverrideKey.Length > 0 && lyricOverrideKey != trackKey))
                {
                    ClearLyricOverrideLocked();
                    return;
                }
                if (lyricOverrideLocalRev >= 0 && owner.Lyrics.Revision != lyricOverrideLocalRev)
                {
                    // local lyric changed (manual pick / auto match / clear): local wins
                    ClearLyricOverrideLocked();
                }
            }
        }

        private void ClearLyricOverrideLocked()
        {
            lyricOverrideRaw = "";
            lyricOverrideKey = "";
            lyricOverrideLocalRev = -1;
        }

        private static string NormalizeWireLines(List<object> lines)
        {
            if (lines == null) return "[]";
            var rows = new List<string>();
            foreach (var item in lines)
            {
                var line = item as Dictionary<string, object>;
                if (line == null) continue;
                var builder = new JsonObjectBuilder()
                    .Num("s", LanProtocol.Num(line, "s"))
                    .Num("e", LanProtocol.Num(line, "e"))
                    .Str("t", LanProtocol.Str(line, "t"));
                var tr = LanProtocol.Str(line, "tr");
                if (tr.Length > 0) builder.Str("tr", tr);
                var ro = LanProtocol.Str(line, "ro");
                if (ro.Length > 0) builder.Str("ro", ro);
                var words = LanProtocol.AsArray(line.TryGetValue("w", out var w) ? w : null);
                if (words != null && words.Count > 0)
                {
                    var wordRows = new List<string>();
                    foreach (var wordItem in words.Take(LanProtocol.MaxLyricsWords))
                    {
                        var word = wordItem as Dictionary<string, object>;
                        if (word == null) continue;
                        wordRows.Add(new JsonObjectBuilder()
                            .Str("t", LanProtocol.Str(word, "t"))
                            .Num("s", LanProtocol.Num(word, "s"))
                            .Num("e", LanProtocol.Num(word, "e"))
                            .ToString());
                    }
                    builder.Raw("w", "[" + string.Join(",", wordRows) + "]");
                }
                rows.Add(builder.ToString());
                if (rows.Count >= LanProtocol.MaxLyricsLines) break;
            }
            return "[" + string.Join(",", rows) + "]";
        }

        /// <summary>Native lyric() lines are in milliseconds; the wire protocol uses seconds.</summary>
        private static string NativeLinesToWireSeconds(List<object> lines)
        {
            if (lines == null) return "[]";
            var rows = new List<string>();
            foreach (var item in lines)
            {
                var line = item as Dictionary<string, object>;
                if (line == null) continue;
                var builder = new JsonObjectBuilder()
                    .Num("s", LanProtocol.Num(line, "s") / 1000.0)
                    .Num("e", LanProtocol.Num(line, "e") / 1000.0)
                    .Str("t", LanProtocol.Str(line, "t"));
                var tr = LanProtocol.Str(line, "tr");
                if (tr.Length > 0) builder.Str("tr", tr);
                var ro = LanProtocol.Str(line, "ro");
                if (ro.Length > 0) builder.Str("ro", ro);
                var words = LanProtocol.AsArray(line.TryGetValue("w", out var w) ? w : null);
                if (words != null && words.Count > 0)
                {
                    var wordRows = new List<string>();
                    foreach (var wordItem in words.Take(LanProtocol.MaxLyricsWords))
                    {
                        var word = wordItem as Dictionary<string, object>;
                        if (word == null) continue;
                        wordRows.Add(new JsonObjectBuilder()
                            .Str("t", LanProtocol.Str(word, "t"))
                            .Num("s", LanProtocol.Num(word, "s") / 1000.0)
                            .Num("e", LanProtocol.Num(word, "e") / 1000.0)
                            .ToString());
                    }
                    if (wordRows.Count > 0) builder.Raw("w", "[" + string.Join(",", wordRows) + "]");
                }
                rows.Add(builder.ToString());
                if (rows.Count >= LanProtocol.MaxLyricsLines) break;
            }
            return "[" + string.Join(",", rows) + "]";
        }

        /* ================================================================ media snapshot */

        private sealed class MediaView
        {
            public MediaTrack Track;
            public string RawKey = "";
            public bool Playing;
            public long PositionMs;
            public long DurationMs;
            public List<string> QueueItems = new List<string>();
            public int QueueIndex = -1;
            public int QueueLength;
            public string QueueSig = "";
        }

        private MediaView ReadMedia()
        {
            var view = new MediaView();
            var track = owner.Media.Current;
            view.Track = track;
            view.RawKey = CurrentTrackRawKey(track);
            view.Playing = track != null && owner.Media.IsPlaying;
            view.PositionMs = track == null ? 0 : Math.Max(0, owner.Media.PositionMs());
            view.DurationMs = track == null ? 0 : Math.Max(0, track.Duration);
            if (track == null)
            {
                view.QueueSig = "empty";
                return view;
            }
            try
            {
                var queue = Json.ParseObject(owner.Media.QueueJson() ?? "");
                var entries = queue == null ? null : LanProtocol.AsArray(queue.TryGetValue("entries", out var e) ? e : null);
                var cursor = queue == null ? 0 : (int)LanProtocol.ToLong(queue.TryGetValue("cursor", out var c) ? c : null, 0);
                if (entries != null && entries.Count > 0)
                {
                    view.QueueIndex = cursor >= 0 && cursor < entries.Count ? cursor : 0;
                    foreach (var entryItem in entries)
                    {
                        var entry = entryItem as Dictionary<string, object>;
                        if (entry == null) continue;
                        var title = LanProtocol.Str(entry, "title");
                        var artist = LanProtocol.Str(entry, "artist");
                        var key = LanProtocol.Str(entry, "key");
                        var row = new JsonObjectBuilder()
                            .Num("index", view.QueueItems.Count)
                            .Str("title", title)
                            .Str("artist", artist);
                        if (key.Length > 0) row.Str("key", key);
                        view.QueueItems.Add(row.ToString());
                    }
                }
            }
            catch { }
            if (view.QueueItems.Count == 0)
            {
                // Windows has no system media queue: fall back to a one-item queue for the current track.
                view.QueueIndex = 0;
                var row = new JsonObjectBuilder().Num("index", 0).Str("title", track.Title ?? "").Str("artist", track.Artist ?? "");
                if ((track.Key ?? "").Length > 0) row.Str("key", track.Key);
                view.QueueItems.Add(row.ToString());
            }
            view.QueueLength = view.QueueItems.Count;
            view.QueueSig = view.QueueIndex + "|" + string.Join(",", view.QueueItems);
            return view;
        }

        private string TrackJson(MediaView view)
        {
            var track = view.Track;
            if (track == null) return "null";
            var builder = new JsonObjectBuilder()
                .Str("key", view.RawKey)
                .Str("title", track.Title ?? "")
                .Str("artist", track.Artist ?? "")
                .Str("album", track.Album ?? "");
            if (!string.IsNullOrEmpty(track.Cover))
            {
                // 本机封面是 folia.local 虚拟地址，控制端（手机）访问不到；转成 data URL 随状态同步。
                var cover = track.Cover.StartsWith("https://folia.local/", StringComparison.OrdinalIgnoreCase)
                    ? owner.Media.CoverDataUrl(track.Cover)
                    : track.Cover;
                if (!string.IsNullOrEmpty(cover)) builder.Str("cover", cover);
            }
            if (!string.IsNullOrEmpty(owner.Media.LastSource)) builder.Str("source", owner.Media.LastSource);
            return builder.ToString();
        }

        private string QueuePayload(MediaView view)
        {
            return new JsonObjectBuilder()
                .Num("rev", hostQueueRev)
                .Num("index", view.QueueIndex)
                .Str("kind", "native")
                .Raw("items", "[" + string.Join(",", view.QueueItems) + "]")
                .ToString();
        }

        /* ================================================================ effective lyrics */

        private sealed class LyricView
        {
            public string WireDoc = "";
            public string Key = "";
            public string Title = "";
            public string Artist = "";
            public string Source = "";
            public int Lines;
            public int Rev;
            public bool Override;
        }

        /// <summary>Builds the effective lyric wire document (seconds) + its host-side revision.</summary>
        private LyricView BuildLyricView(MediaView media)
        {
            string rawLines = "[]";
            string source = "";
            string title = media.Track == null ? "" : (media.Track.Title ?? "");
            string artist = media.Track == null ? "" : (media.Track.Artist ?? "");
            string key = media.RawKey;
            var linesCount = 0;
            var overrideActive = false;
            string overrideRawLocal = null;
            string overrideKeyLocal = null;
            lock (gate)
            {
                overrideActive = LyricOverrideActiveLocked(media.RawKey);
                if (overrideActive)
                {
                    overrideRawLocal = lyricOverrideRaw;
                    overrideKeyLocal = lyricOverrideKey;
                }
            }
            if (overrideActive)
            {
                var doc = Json.ParseObject(overrideRawLocal);
                var lines = doc == null ? null : LanProtocol.AsArray(doc.TryGetValue("lines", out var l) ? l : null);
                if (lines != null && lines.Count >= 2)
                {
                    rawLines = Json.Serialize(lines);
                    linesCount = lines.Count;
                    source = LanProtocol.Str(doc, "source");
                    if (source.Length == 0) source = "推送歌词";
                    var docTitle = LanProtocol.Str(doc, "title");
                    if (docTitle.Length > 0) title = docTitle;
                    var docArtist = LanProtocol.Str(doc, "artist");
                    if (docArtist.Length > 0) artist = docArtist;
                    if (overrideKeyLocal != null && overrideKeyLocal.Length > 0) key = overrideKeyLocal;
                }
                else
                {
                    overrideActive = false;
                }
            }
            else
            {
                try
                {
                    var native = Json.ParseObject(owner.Lyrics.DocJson() ?? "");
                    if (native != null)
                    {
                        var lines = LanProtocol.AsArray(native.TryGetValue("lines", out var l) ? l : null);
                        if (lines != null && lines.Count > 0)
                        {
                            rawLines = NativeLinesToWireSeconds(lines);
                            linesCount = lines.Count;
                            source = LanProtocol.Str(native, "source");
                            if (source == "等待播放") source = "";
                        }
                    }
                }
                catch { }
            }
            if (media.Track == null)
            {
                rawLines = "[]";
                linesCount = 0;
                key = "";
                title = "";
                artist = "";
                source = "";
            }
            var sig = key + "|" + title + "|" + artist + "|" + source + "|" + rawLines;
            lock (gate)
            {
                if (sig != lastLyricSig)
                {
                    lastLyricSig = sig;
                    hostLyricRev += 1;
                }
                lastLyricKey = key;
                lastLyricTitle = title;
                lastLyricArtist = artist;
                lastLyricSource = source;
                return new LyricView
                {
                    WireDoc = new JsonObjectBuilder()
                        .Num("rev", hostLyricRev)
                        .Str("key", key)
                        .Str("title", title)
                        .Str("artist", artist)
                        .Str("source", source)
                        .Bool("wordLevel", rawLines.IndexOf("\"w\":", StringComparison.Ordinal) >= 0)
                        .Raw("lines", rawLines)
                        .ToString(),
                    Key = key,
                    Title = title,
                    Artist = artist,
                    Source = source,
                    Lines = linesCount,
                    Rev = hostLyricRev,
                    Override = overrideActive,
                };
            }
        }

        /// <summary>/api/lyrics payload.</summary>
        public string LyricsPayload()
        {
            var media = ReadMedia();
            var view = BuildLyricView(media);
            return view.WireDoc;
        }

        /// <summary>Field-compatible with bridge lyric() for the host lyric override (LyricData shape).</summary>
        public bool LyricOverrideActive
        {
            get
            {
                var track = owner.Media.Current;
                lock (gate) return LyricOverrideActiveLocked(CurrentTrackRawKey(track));
            }
        }

        public int HostLyricRevision
        {
            get
            {
                var media = ReadMedia();
                return BuildLyricView(media).Rev;
            }
        }

        public string HostLyricJson()
        {
            var media = ReadMedia();
            var view = BuildLyricView(media);
            if (!view.Override) return "";
            var wordLevel = view.WireDoc.IndexOf("\"w\":", StringComparison.Ordinal) >= 0;
            return new JsonObjectBuilder()
                .Num("rev", view.Rev + 1000000) // keep clear of native revisions while override is active
                .Str("source", "推送歌词 · " + view.Source)
                .Bool("manual", false)
                .Bool("matching", false)
                .Num("offset", Settings.Int("lyricOffsetMs"))
                .Bool("wordLevel", wordLevel)
                .Str("trackKey", view.Key)
                .Raw("lines", WireLinesToLyricMs(view.WireDoc))
                .ToString();
        }

        public int HostLyricJsonRevision()
        {
            var media = ReadMedia();
            var view = BuildLyricView(media);
            return view.Override ? view.Rev + 1000000 : -1;
        }

        /// <summary>Wire lyric lines are in seconds; bridge lyric() (LyricData) uses milliseconds.</summary>
        private static string WireLinesToLyricMs(string wireDoc)
        {
            var doc = Json.ParseObject(wireDoc);
            if (doc == null) return "[]";
            var lines = LanProtocol.AsArray(doc.TryGetValue("lines", out var value) ? value : null);
            if (lines == null) return "[]";
            var rows = new List<string>();
            foreach (var item in lines)
            {
                var line = item as Dictionary<string, object>;
                if (line == null) continue;
                var builder = new JsonObjectBuilder()
                    .Num("s", (long)Math.Round(LanProtocol.Num(line, "s") * 1000.0))
                    .Num("e", (long)Math.Round(LanProtocol.Num(line, "e") * 1000.0))
                    .Str("t", LanProtocol.Str(line, "t"));
                var tr = LanProtocol.Str(line, "tr");
                if (tr.Length > 0) builder.Str("tr", tr);
                var ro = LanProtocol.Str(line, "ro");
                if (ro.Length > 0) builder.Str("ro", ro);
                var words = LanProtocol.AsArray(line.TryGetValue("w", out var w) ? w : null);
                if (words != null && words.Count > 0)
                {
                    var wordRows = new List<string>();
                    foreach (var wordItem in words)
                    {
                        var word = wordItem as Dictionary<string, object>;
                        if (word == null) continue;
                        wordRows.Add(new JsonObjectBuilder()
                            .Str("t", LanProtocol.Str(word, "t"))
                            .Num("s", (long)Math.Round(LanProtocol.Num(word, "s") * 1000.0))
                            .Num("e", (long)Math.Round(LanProtocol.Num(word, "e") * 1000.0))
                            .ToString());
                    }
                    if (wordRows.Count > 0) builder.Raw("w", "[" + string.Join(",", wordRows) + "]");
                }
                rows.Add(builder.ToString());
            }
            return "[" + string.Join(",", rows) + "]";
        }

        /* ================================================================ status / summary */

        public string StatusJson()
        {
            var now = LanProtocol.NowMs();
            var isRunning = running;
            var addresses = LanProtocol.LanAddresses();
            if (!isRunning)
            {
                return new JsonObjectBuilder()
                    .Bool("running", false)
                    .Num("port", 0)
                    .Str("id", owner.DeviceId)
                    .Str("name", owner.DeviceName)
                    .Str("code", "")
                    .Num("codeExpiresInMs", 0)
                    .Str("linkUrl", "")
                    .Str("qrDataUrl", "")
                    .Raw("addresses", new JsonArrayBuilder().Raw(string.Join(",", addresses.Select(Json.Quote))).ToString())
                    .Bool("pairWindowOpen", false)
                    .Num("pairBlockedUntil", 0)
                    .Raw("clients", "[]")
                    .Raw("permissions", PermissionsJson())
                    .Raw("themeOverride", ThemeOverrideJson())
                    .ToString();
            }
            string codeNow;
            long expiresIn;
            bool windowOpen;
            long blocked;
            string clients;
            lock (gate)
            {
                EnsureCodeLocked(now);
                codeNow = code;
                expiresIn = Math.Max(0, codeExpiresAt - now);
                windowOpen = WindowOpenLocked(now);
                if (pairBlockedUntil > 0 && now >= pairBlockedUntil) pairBlockedUntil = 0;
                blocked = pairBlockedUntil;
                clients = ClientsJsonLocked(now);
            }
            var ip = addresses.Count > 0 ? addresses[0] : "127.0.0.1";
            var link = LanProtocol.BuildLinkUrl(ip, port, codeNow, owner.DeviceName, owner.DeviceId);
            string qr;
            lock (gate)
            {
                if (link == qrCacheLink && qrCacheData.Length > 0) qr = qrCacheData;
                else { qr = LanQr.EncodeBmpDataUrl(link); qrCacheLink = link; qrCacheData = qr; }
            }
            return new JsonObjectBuilder()
                .Bool("running", true)
                .Num("port", port)
                .Str("id", owner.DeviceId)
                .Str("name", owner.DeviceName)
                .Str("code", codeNow)
                .Num("codeExpiresInMs", expiresIn)
                .Str("linkUrl", link)
                .Str("qrDataUrl", qr)
                .Raw("addresses", new JsonArrayBuilder().Raw(string.Join(",", addresses.Select(Json.Quote))).ToString())
                .Bool("pairWindowOpen", windowOpen)
                .Num("pairBlockedUntil", blocked)
                .Raw("clients", clients)
                .Raw("permissions", PermissionsJson())
                .Raw("themeOverride", ThemeOverrideJson())
                .ToString();
        }

        public string SummaryJson()
        {
            var now = LanProtocol.NowMs();
            var isRunning = running;
            bool windowOpen;
            var online = 0;
            lock (gate)
            {
                windowOpen = WindowOpenLocked(now);
                online = isRunning ? OnlineCountLocked(now) : 0;
            }
            return new JsonObjectBuilder()
                .Bool("running", isRunning)
                .Num("port", isRunning ? port : 0)
                .Str("id", owner.DeviceId)
                .Str("name", owner.DeviceName)
                .Bool("pairWindowOpen", windowOpen)
                .Num("clientsOnline", online)
                .Raw("permissions", PermissionsJson())
                .Raw("themeOverride", ThemeOverrideJson())
                .ToString();
        }

        /* ================================================================ commands (page proxy) */

        public string CommandsSince(int since)
        {
            if (!running) return "[]";
            lock (gate)
            {
                PruneCommandsLocked(LanProtocol.NowMs());
                var rows = new List<string>();
                foreach (var command in commands)
                {
                    if (command.Seq <= since) continue;
                    rows.Add(new JsonObjectBuilder()
                        .Num("seq", command.Seq)
                        .Str("cmd", command.Cmd)
                        .Raw("value", command.ValueJson)
                        .Num("at", command.At)
                        .ToString());
                }
                return "[" + string.Join(",", rows) + "]";
            }
        }

        public void Ack(int seq)
        {
            if (!running) return;
            lock (gate)
            {
                if (seq > ackedSeq) ackedSeq = seq;
                lastAckAt = (int)Math.Min(int.MaxValue, LanProtocol.NowMs());
                PruneCommandsLocked(LanProtocol.NowMs());
            }
        }

        private void PruneCommandsLocked(long now)
        {
            while (commands.Count > 0)
            {
                var first = commands[0];
                if (first.Seq <= ackedSeq || now - first.At > LanProtocol.CommandTtlMs) commands.RemoveAt(0);
                else break;
            }
            while (commands.Count > LanProtocol.MaxCommands) commands.RemoveAt(0);
        }

        private int EnqueueStyleCommandLocked(string cmd, string valueJson)
        {
            var now = LanProtocol.NowMs();
            PruneCommandsLocked(now);
            commandSeq += 1;
            commands.Add(new QueuedCommand { Seq = commandSeq, Cmd = cmd, ValueJson = valueJson ?? "null", At = now });
            return commandSeq;
        }

        private int DirectOk()
        {
            lock (gate)
            {
                commandSeq += 1;
                return commandSeq;
            }
        }

        /* ================================================================ command handling */

        private static string ErrorJson(string error, string extraKey = null, string extraValue = null)
        {
            var builder = new JsonObjectBuilder().Str("error", error);
            if (extraKey != null) builder.Str(extraKey, extraValue ?? "");
            return builder.ToString();
        }

        private sealed class CmdResult
        {
            public int Status;
            public string Body = "";
        }

        private CmdResult CmdError(int status, string error, string permission = null, string capability = null, string cmd = null, string message = null)
        {
            var builder = new JsonObjectBuilder().Str("error", error);
            if (!string.IsNullOrEmpty(permission)) builder.Str("permission", permission);
            if (!string.IsNullOrEmpty(capability)) builder.Str("capability", capability);
            if (!string.IsNullOrEmpty(cmd)) builder.Str("cmd", cmd);
            if (!string.IsNullOrEmpty(message)) builder.Str("message", message);
            return new CmdResult { Status = status, Body = builder.ToString() };
        }

        private CmdResult CmdOk(int seq)
        {
            return new CmdResult { Status = 200, Body = new JsonObjectBuilder().Bool("ok", true).Num("seq", seq).ToString() };
        }

        /// <summary>Handles POST /api/cmd. Returns status + body.</summary>
        public string HandleCommand(string body, out int status)
        {
            Dictionary<string, object> json;
            try { json = Json.ParseObject(body ?? ""); } catch { json = null; }
            if (json == null)
            {
                status = 400;
                return ErrorJson("bad-json");
            }
            var cmd = LanProtocol.Str(json, "cmd").Trim();
            if (cmd.Length == 0)
            {
                status = 400;
                return ErrorJson("bad-request");
            }
            object value;
            json.TryGetValue("value", out value);
            var valueJson = value == null ? "null" : Json.Serialize(value);
            var group = LanProtocol.CommandGroup(cmd);
            if (group == null)
            {
                status = 409;
                return CmdError(409, "unsupported", cmd: cmd, message: "unsupported command: " + cmd).Body;
            }
            var permissionKey = "lanAllow" + char.ToUpperInvariant(group[0]) + group.Substring(1);
            if (!Permission(permissionKey))
            {
                var denied = CmdError(403, "permission", permission: group, cmd: cmd, message: "permission denied: " + group);
                status = denied.Status;
                return denied.Body;
            }
            var capability = LanProtocol.CommandCapability(cmd);
            if (capability != null && !CapabilityEnabled(capability))
            {
                var unsupported = CmdError(409, "unsupported", capability: capability, cmd: cmd, message: "capability not supported: " + capability);
                status = unsupported.Status;
                return unsupported.Body;
            }
            CmdResult result;
            switch (cmd)
            {
                case "play": case "pause": case "toggle": case "next": case "prev":
                    try { owner.Media.Control(cmd, -1); } catch { }
                    result = CmdOk(DirectOk());
                    break;
                case "seek": case "seekLyric":
                    result = HandleSeek(cmd, value);
                    break;
                case "setLyrics":
                    result = HandleSetLyrics(value);
                    break;
                case "clearLyrics":
                    lock (gate) ClearLyricOverrideLocked();
                    result = CmdOk(DirectOk());
                    break;
                case "setTheme":
                    result = HandleSetTheme(value);
                    break;
                case "setStyle": case "setBackground": case "setIntensity": case "setTuning": case "resetStyle": case "applyStyle":
                    result = HandleStyle(cmd, value);
                    break;
                default:
                    result = CmdError(409, "unsupported", cmd: cmd);
                    break;
            }
            status = result.Status;
            return result.Body;
        }

        private CmdResult HandleSeek(string cmd, object value)
        {
            long targetMs;
            if (!ResolveSeekMs(cmd, value, out targetMs))
            {
                return CmdError(400, "bad-request", cmd: cmd, message: "缺少跳转位置");
            }
            if (targetMs < 0) targetMs = 0;
            try { owner.Media.Control("seek", targetMs); } catch { }
            return CmdOk(DirectOk());
        }

        private bool ResolveSeekMs(string cmd, object value, out long targetMs)
        {
            targetMs = -1;
            if (value == null) return false;
            var obj = value as Dictionary<string, object>;
            if (obj != null)
            {
                if (cmd == "seekLyric")
                {
                    var index = (int)LanProtocol.Num(obj, "index", -1);
                    if (index >= 0)
                    {
                        var media = ReadMedia();
                        var view = BuildLyricView(media);
                        var doc = Json.ParseObject(view.WireDoc);
                        var lines = doc == null ? null : LanProtocol.AsArray(doc.TryGetValue("lines", out var l) ? l : null);
                        if (lines != null && index < lines.Count)
                        {
                            var line = lines[index] as Dictionary<string, object>;
                            if (line != null) { targetMs = (long)Math.Round(LanProtocol.Num(line, "s") * 1000.0); return true; }
                        }
                    }
                }
                foreach (var key in new[] { "ms" })
                {
                    object raw;
                    if (obj.TryGetValue(key, out raw) && raw != null && !(raw is string s0 && s0.Trim().Length == 0)) { targetMs = (long)LanProtocol.ToDouble(raw, -1); if (targetMs >= 0) return true; }
                }
                foreach (var key in new[] { "seconds", "position", "sec" })
                {
                    object raw;
                    if (obj.TryGetValue(key, out raw) && raw != null && !(raw is string s1 && s1.Trim().Length == 0)) { targetMs = (long)Math.Round(LanProtocol.ToDouble(raw, -1) * 1000.0); if (targetMs >= 0) return true; }
                }
                return false;
            }
            var rawValue = value as string;
            double numeric;
            if (rawValue != null)
            {
                if (!double.TryParse(rawValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out numeric)) return false;
            }
            else numeric = LanProtocol.ToDouble(value, double.NaN);
            if (double.IsNaN(numeric)) return false;
            targetMs = numeric > 100000.0 ? (long)numeric : (long)Math.Round(numeric * 1000.0);
            return true;
        }

        private CmdResult HandleSetLyrics(object value)
        {
            var obj = value as Dictionary<string, object>;
            if (obj == null && value is string) obj = Json.ParseObject((string)value);
            if (obj == null) return CmdError(400, "bad-request", message: "歌词数据无效");
            var lines = LanProtocol.AsArray(obj.TryGetValue("lines", out var l) ? l : null);
            if (lines == null || lines.Count < 2) return CmdError(409, "unsupported", capability: "lyricsWrite", message: "歌词行数不足");
            var media = ReadMedia();
            if (media.Track == null) return CmdError(409, "unsupported", capability: "lyricsWrite", message: "当前没有正在播放的歌曲");
            var rawKey = LanProtocol.Str(obj, "key").Trim();
            if (rawKey.StartsWith("lan:", StringComparison.Ordinal)) rawKey = rawKey.Substring(4);
            if (rawKey.Length > 0 && rawKey != media.RawKey)
            {
                return CmdError(409, "unsupported", capability: "lyricsWrite", message: "歌词不属于当前播放的歌曲");
            }
            var linesJson = NormalizeWireLines(lines);
            var normalizedLines = Json.ParseArray(linesJson);
            if (normalizedLines == null || normalizedLines.Count < 2) return CmdError(409, "unsupported", capability: "lyricsWrite", message: "歌词行无效");
            var doc = new JsonObjectBuilder()
                .Str("key", media.RawKey)
                .Str("title", LanProtocol.Str(obj, "title").Length > 0 ? LanProtocol.Str(obj, "title") : (media.Track.Title ?? ""))
                .Str("artist", LanProtocol.Str(obj, "artist").Length > 0 ? LanProtocol.Str(obj, "artist") : (media.Track.Artist ?? ""))
                .Str("source", LanProtocol.Str(obj, "source").Length > 0 ? LanProtocol.Str(obj, "source") : "推送歌词")
                .Raw("lines", linesJson)
                .ToString();
            lock (gate)
            {
                lyricOverrideRaw = doc;
                lyricOverrideKey = media.RawKey;
                lyricOverrideLocalRev = owner.Lyrics.Revision;
            }
            return CmdOk(DirectOk());
        }

        private CmdResult HandleSetTheme(object value)
        {
            var obj = value as Dictionary<string, object>;
            if (obj == null && value is string) obj = Json.ParseObject((string)value);
            if (obj == null) return CmdError(400, "bad-request", message: "主题数据无效");
            object nested;
            if (obj.TryGetValue("theme", out nested))
            {
                var inner = nested as Dictionary<string, object>;
                if (inner != null && inner.Count > 0) obj = inner;
            }
            var flat = FilterTheme(obj);
            if (flat.Length == 0) return CmdError(400, "bad-request", message: "主题里没有可识别字段");
            lock (gate)
            {
                overrideRaw = flat;
                try { Settings.SetStr("lanHostThemeOverride", flat); } catch { }
                RefreshRevsLocked();
            }
            return CmdOk(DirectOk());
        }

        private CmdResult HandleStyle(string cmd, object value)
        {
            string normalized = null;
            switch (cmd)
            {
                case "setStyle": case "setBackground": case "setIntensity":
                    normalized = value as string;
                    if (normalized == null && value is IConvertible && !(value is bool)) normalized = Convert.ToString(value, CultureInfo.InvariantCulture);
                    normalized = (normalized ?? "").Trim();
                    if (normalized.Length == 0) return CmdError(400, "bad-request", cmd: cmd, message: cmd + " 需要字符串值");
                    normalized = Json.Quote(normalized);
                    break;
                case "setTuning":
                {
                    var obj = value as Dictionary<string, object>;
                    if (obj == null && value is string) obj = Json.ParseObject((string)value);
                    if (obj == null) return CmdError(400, "bad-request", cmd: cmd, message: "setTuning 需要 {mode,patch}");
                    var mode = LanProtocol.Str(obj, "mode").Trim();
                    var patch = obj.TryGetValue("patch", out var p) ? p as Dictionary<string, object> : null;
                    if (mode.Length == 0 || patch == null || patch.Count == 0) return CmdError(400, "bad-request", cmd: cmd, message: "setTuning 需要 {mode,patch}");
                    normalized = new JsonObjectBuilder().Str("mode", mode).Raw("patch", LanProtocol.CanonicalJson(patch)).ToString();
                    break;
                }
                case "resetStyle":
                    normalized = "null";
                    break;
                case "applyStyle":
                {
                    var obj = value as Dictionary<string, object>;
                    if (obj == null && value is string) obj = Json.ParseObject((string)value);
                    if (obj == null) return CmdError(400, "bad-request", cmd: cmd, message: "applyStyle 需要对象");
                    var patch = new JsonObjectBuilder();
                    var any = false;
                    foreach (var key in new[] { "mode", "background", "intensity" })
                    {
                        var text = LanProtocol.Str(obj, key).Trim();
                        if (text.Length == 0) continue;
                        patch.Str(key, text);
                        any = true;
                    }
                    object tuningValue;
                    if (obj.TryGetValue("tuning", out tuningValue) || obj.TryGetValue("tuningValues", out tuningValue))
                    {
                        var tuning = tuningValue as Dictionary<string, object>;
                        if (tuning != null && tuning.Count > 0)
                        {
                            patch.Raw("tuning", LanProtocol.CanonicalJson(tuning));
                            any = true;
                        }
                    }
                    if (!any) return CmdError(400, "bad-request", cmd: cmd, message: "applyStyle 里没有可应用字段");
                    normalized = patch.ToString();
                    break;
                }
            }
            int seq;
            lock (gate) seq = EnqueueStyleCommandLocked(cmd, normalized);
            return CmdOk(seq);
        }

        /* ================================================================ state builder */

        public string BuildState()
        {
            var now = LanProtocol.NowMs();
            var media = ReadMedia();
            MaybeExpireLyricOverride(media.Track); // expire lyric override if track changed / local lyric changed
            var lyric = BuildLyricView(media);

            // queue rev
            lock (gate)
            {
                if (media.QueueSig != lastQueueSig)
                {
                    lastQueueSig = media.QueueSig;
                    hostQueueRev += 1;
                }
                RefreshRevsLocked();
            }

            string theme;
            string styles;
            int themeRevOut;
            int styleRevOut;
            bool windowOpen;
            long blocked;
            int online;
            lock (gate)
            {
                theme = EffectiveThemeRawLocked();
                styles = stylesRaw.Length > 0 ? stylesRaw : "{\"mode\":\"\",\"modes\":[],\"background\":\"\",\"backgrounds\":[],\"intensity\":\"\",\"tuningValues\":{}}";
                themeRevOut = themeRev;
                styleRevOut = styleRev;
                windowOpen = WindowOpenLocked(now);
                if (pairBlockedUntil > 0 && now >= pairBlockedUntil) pairBlockedUntil = 0;
                blocked = pairBlockedUntil;
                online = OnlineCountLocked(now);
            }
            var perms = PermissionsJson();
            var caps = CapabilitiesJson();
            var trackJson = TrackJson(media);
            var state = "idle";
            if (media.Track != null) state = media.Playing ? "playing" : "paused";
            var queueMeta = new JsonObjectBuilder()
                .Num("rev", hostQueueRev)
                .Num("length", media.QueueLength)
                .Num("index", media.QueueIndex)
                .Str("kind", "native")
                .ToString();
            var lyricsMeta = new JsonObjectBuilder()
                .Num("rev", lyric.Rev)
                .Num("lines", lyric.Lines)
                .Str("key", lyric.Key)
                .Str("title", lyric.Title)
                .Str("artist", lyric.Artist)
                .Str("source", lyric.Source)
                .ToString();
            var host = new JsonObjectBuilder()
                .Str("id", owner.DeviceId)
                .Str("name", owner.DeviceName)
                .Str("platform", owner.Options.Platform)
                .Str("version", owner.Version)
                .ToString();

            var signature = new StringBuilder();
            signature.Append(state).Append('|').Append(trackJson).Append('|').Append(media.Playing ? '1' : '0')
                .Append('|').Append(media.DurationMs).Append('|').Append(themeRevOut).Append('|').Append(styleRevOut)
                .Append('|').Append(hostQueueRev).Append('|').Append(media.QueueIndex).Append('|').Append(lyric.Rev)
                .Append('|').Append(online).Append('|').Append(perms).Append('|').Append(caps).Append('|').Append(owner.DeviceName)
                .Append('|').Append(blocked).Append('|').Append(windowOpen ? '1' : '0');
            int rev;
            lock (gate)
            {
                if (signature.ToString() != lastStateSig)
                {
                    lastStateSig = signature.ToString();
                    stateRev += 1;
                }
                rev = stateRev;
            }

            return new JsonObjectBuilder()
                .Num("proto", 2)
                .Num("rev", rev)
                .Num("now", now)
                .Bool("stale", false)
                .Raw("host", host)
                .Raw("permissions", perms)
                .Raw("capabilities", caps)
                .Raw("track", trackJson)
                .Bool("playing", media.Playing)
                .Str("state", state)
                .Num("position", media.PositionMs / 1000.0)
                .Num("duration", media.DurationMs / 1000.0)
                .Num("volume", 0.0)
                .Bool("muted", false)
                .Str("loop", "off")
                .Bool("liked", false)
                .Bool("canLike", false)
                .Raw("lyric", "null")
                .Raw("theme", theme.Length > 0 ? theme : "null")
                .Num("themeRev", themeRevOut)
                .Raw("styles", styles)
                .Num("styleRev", styleRevOut)
                .Raw("queue", queueMeta)
                .Raw("lyrics", lyricsMeta)
                .Raw("clients", new JsonObjectBuilder().Num("online", online).ToString())
                .Bool("pairWindowOpen", windowOpen)
                .Num("pairBlockedUntil", blocked)
                .ToString();
        }

        /* ================================================================ HTTP server */

        private void AcceptLoop()
        {
            while (running)
            {
                TcpListener server;
                lock (gate) server = listener;
                if (server == null) break;
                TcpClient client = null;
                try { client = server.AcceptTcpClient(); }
                catch
                {
                    if (!running) break;
                    continue;
                }
                if (client == null) continue;
                try { ThreadPool.QueueUserWorkItem(_ => HandleClient(client)); }
                catch { try { client.Close(); } catch { } }
            }
        }

        private sealed class HttpRequest
        {
            public string Method = "";
            public string Path = "";
            public string Query = "";
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string Body = "";
            public string Remote = "";
        }

        private void HandleClient(TcpClient client)
        {
            try
            {
                client.ReceiveTimeout = 8000;
                client.SendTimeout = 8000;
                client.NoDelay = true;
                var remote = "";
                try
                {
                    var endpoint = client.Client.RemoteEndPoint as IPEndPoint;
                    if (endpoint != null) remote = LanProtocol.NormalizeLoopback(endpoint.Address);
                }
                catch { }
                NetworkStream stream = null;
                try { stream = client.GetStream(); } catch { }
                if (stream == null) return;
                if (!LanProtocol.IsPrivateAddress(remote))
                {
                    Respond(stream, 403, "{\"error\":\"not-lan\"}");
                    return;
                }
                var request = ReadRequest(stream);
                if (request == null)
                {
                    Respond(stream, 400, "{\"error\":\"bad-request\"}");
                    return;
                }
                request.Remote = remote;
                int status;
                var body = Route(request, out status);
                Respond(stream, status, body);
            }
            catch { }
            finally
            {
                try { client.Close(); } catch { }
            }
        }

        private static HttpRequest ReadRequest(Stream stream)
        {
            var headerBytes = new List<byte>(1024);
            var buffer = new byte[1];
            var matched = 0;
            var limit = 32768;
            while (headerBytes.Count < limit)
            {
                int read;
                try { read = stream.Read(buffer, 0, 1); } catch { return null; }
                if (read <= 0) return null;
                var b = buffer[0];
                headerBytes.Add(b);
                if ((matched == 0 && b == '\r') || (matched == 1 && b == '\n') || (matched == 2 && b == '\r') || (matched == 3 && b == '\n')) matched += 1;
                else matched = b == '\r' ? 1 : 0;
                if (matched == 4) break;
            }
            if (matched < 4) return null;
            var headerText = Encoding.UTF8.GetString(headerBytes.ToArray());
            var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return null;
            var requestLine = lines[0].Split(' ');
            if (requestLine.Length < 2) return null;
            var request = new HttpRequest { Method = requestLine[0].ToUpperInvariant() };
            var target = requestLine[1];
            var question = target.IndexOf('?');
            if (question >= 0) { request.Path = target.Substring(0, question); request.Query = target.Substring(question + 1); }
            else request.Path = target;
            try { request.Path = Uri.UnescapeDataString(request.Path); } catch { }
            for (var i = 1; i < lines.Length; i += 1)
            {
                var line = lines[i];
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var key = line.Substring(0, colon).Trim().ToLowerInvariant();
                var value = line.Substring(colon + 1).Trim();
                if (key.Length > 0) request.Headers[key] = value;
            }
            long contentLength = 0;
            string lengthText;
            if (request.Headers.TryGetValue("content-length", out lengthText)) long.TryParse(lengthText, out contentLength);
            if (contentLength < 0 || contentLength > LanProtocol.MaxBodyBytes) return null;
            if (contentLength > 0)
            {
                var body = new byte[contentLength];
                var offset = 0;
                while (offset < contentLength)
                {
                    int read;
                    try { read = stream.Read(body, offset, (int)contentLength - offset); } catch { return null; }
                    if (read <= 0) break;
                    offset += read;
                }
                request.Body = Encoding.UTF8.GetString(body, 0, offset);
            }
            return request;
        }

        private static void Respond(Stream stream, int status, string body)
        {
            var text = body ?? "";
            var bytes = Encoding.UTF8.GetBytes(text);
            var reason = status == 200 ? "OK" : status == 400 ? "Bad Request" : status == 401 ? "Unauthorized" : status == 403 ? "Forbidden" : status == 404 ? "Not Found" : status == 405 ? "Method Not Allowed" : status == 409 ? "Conflict" : status == 429 ? "Too Many Requests" : status == 500 ? "Internal Server Error" : "Error";
            var headers = "HTTP/1.1 " + status.ToString(CultureInfo.InvariantCulture) + " " + reason + "\r\n"
                + "Content-Type: application/json; charset=utf-8\r\n"
                + "Content-Length: " + bytes.Length.ToString(CultureInfo.InvariantCulture) + "\r\n"
                + "Cache-Control: no-store\r\n"
                + "Connection: close\r\n\r\n";
            try
            {
                var head = Encoding.ASCII.GetBytes(headers);
                stream.Write(head, 0, head.Length);
                if (bytes.Length > 0) stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }
            catch { }
        }

        private string TokenFromRequest(HttpRequest request)
        {
            string token;
            if (request.Headers.TryGetValue("x-folia-token", out token) && !string.IsNullOrEmpty(token)) return token.Trim();
            if (!string.IsNullOrEmpty(request.Query))
            {
                foreach (var pair in request.Query.Split('&'))
                {
                    if (pair.StartsWith("t=", StringComparison.Ordinal))
                    {
                        try { return Uri.UnescapeDataString(pair.Substring(2)); } catch { return pair.Substring(2); }
                    }
                }
            }
            return "";
        }

        private string Route(HttpRequest request, out int status)
        {
            var path = request.Path ?? "";
            var method = request.Method ?? "GET";
            if (path == "/api/ping" && method == "GET")
            {
                status = 200;
                return BuildPing(request);
            }
            if (path == "/api/pair" && method == "POST")
            {
                return Pair(request.Body, out status);
            }
            if (path == "/api/state" && method == "GET")
            {
                if (!Authenticate(TokenFromRequest(request), true)) { status = 401; return "{\"error\":\"token\"}"; }
                status = 200;
                return BuildState();
            }
            if (path == "/api/queue" && method == "GET")
            {
                if (!Authenticate(TokenFromRequest(request), true)) { status = 401; return "{\"error\":\"token\"}"; }
                status = 200;
                return QueuePayload(ReadMedia());
            }
            if (path == "/api/lyrics" && method == "GET")
            {
                if (!Authenticate(TokenFromRequest(request), true)) { status = 401; return "{\"error\":\"token\"}"; }
                status = 200;
                return LyricsPayload();
            }
            if (path == "/api/cmd" && method == "POST")
            {
                if (!Authenticate(TokenFromRequest(request), true)) { status = 401; return "{\"error\":\"token\"}"; }
                var body = HandleCommand(request.Body, out status);
                return body;
            }
            if (path == "/api/ack" && method == "POST")
            {
                if (!Authenticate(TokenFromRequest(request), true)) { status = 401; return "{\"error\":\"token\"}"; }
                var ackBody = Json.ParseObject(request.Body ?? "");
                var kind = ackBody == null ? "" : LanProtocol.Str(ackBody, "kind");
                if (kind != "lyrics" && kind != "queue") { status = 400; return "{\"ok\":false}"; }
                status = 200;
                return "{\"ok\":true}";
            }
            if (path == "/api/handoff")
            {
                status = 501;
                return "{\"error\":\"not-implemented\"}";
            }
            status = 404;
            return "{\"error\":\"not-found\"}";
        }

        private string BuildPing(HttpRequest request)
        {
            var now = LanProtocol.NowMs();
            var tokenValid = Authenticate(TokenFromRequest(request), false);
            bool windowOpen;
            long blocked;
            lock (gate)
            {
                windowOpen = WindowOpenLocked(now);
                if (pairBlockedUntil > 0 && now >= pairBlockedUntil) pairBlockedUntil = 0;
                blocked = pairBlockedUntil;
            }
            var transport = Permission("lanAllowTransport");
            var volume = Permission("lanAllowVolume");
            var queue = Permission("lanAllowQueue");
            var result = new JsonObjectBuilder()
                .Bool("ok", true)
                .Str("app", LanProtocol.AppId)
                .Str("product", LanProtocol.Product)
                .Num("proto", 2)
                .Str("id", owner.DeviceId)
                .Str("name", owner.DeviceName)
                .Str("platform", owner.Options.Platform)
                .Str("version", owner.Version)
                .Bool("needsPair", !tokenValid)
                .Bool("allowPair", AllowPair)
                .Bool("allowControl", transport && volume && queue)
                .Bool("pairWindowOpen", windowOpen)
                .Num("pairBlockedUntil", blocked)
                .Num("port", running ? port : 0)
                .Num("now", now)
                .ToString();
            return result;
        }

        private string Pair(string rawBody, out int status)
        {
            var now = LanProtocol.NowMs();
            Dictionary<string, object> body;
            try { body = Json.ParseObject(rawBody ?? "{}"); } catch { body = null; }
            if (body == null)
            {
                status = 400;
                return "{\"error\":\"bad-json\"}";
            }
            var client = body.TryGetValue("client", out var clientValue) ? clientValue as Dictionary<string, object> : null;
            var clientId = LanProtocol.CleanClientId(client == null ? "" : LanProtocol.Str(client, "id"));
            var clientName = LanProtocol.SanitizeName(client == null ? "" : LanProtocol.Str(client, "name"), "未知设备", 32);
            var clientPlatform = LanProtocol.SanitizeName(client == null ? "" : LanProtocol.Str(client, "platform"), "unknown", 24);
            if (clientId.Length == 0) clientId = "legacy-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            lock (gate)
            {
                if (!AllowPair) { status = 403; return "{\"error\":\"pairing-closed\"}"; }
                if (pairBlockedUntil > 0)
                {
                    if (now < pairBlockedUntil) { status = 429; return new JsonObjectBuilder().Str("error", "pair-blocked").Num("retryAfterMs", pairBlockedUntil - now).Num("until", pairBlockedUntil).ToString(); }
                    pairBlockedUntil = 0;
                }
                if (!WindowOpenLocked(now)) { status = 403; return "{\"error\":\"pair-window-closed\"}"; }
                if (code.Length == 0 || now >= codeExpiresAt)
                {
                    RotateCodeLocked(now);
                    status = 403;
                    return "{\"error\":\"code-expired\"}";
                }
                var given = LanProtocol.DigitsOnly(LanProtocol.Str(body, "code"));
                if (given.Length != 6 || given != code)
                {
                    wrongAttempts += 1;
                    if (wrongAttempts >= LanProtocol.PairMaxFailures)
                    {
                        wrongAttempts = 0;
                        RotateCodeLocked(now);
                        pairBlockedUntil = now + LanProtocol.PairBlockMs;
                        status = 429;
                        return new JsonObjectBuilder().Str("error", "pair-blocked").Num("retryAfterMs", LanProtocol.PairBlockMs).Num("until", pairBlockedUntil).ToString();
                    }
                    status = 403;
                    return new JsonObjectBuilder().Str("error", "code-mismatch").Num("failures", wrongAttempts).ToString();
                }
                wrongAttempts = 0;
                pairBlockedUntil = 0;
                var token = IssueTokenLocked(clientId, clientName, clientPlatform, now);
                RotateCodeLocked(now); // one code pairs one device
                status = 200;
                owner.Log("[lan] host paired client " + clientName + " (" + clientPlatform + ")");
                return new JsonObjectBuilder()
                    .Bool("ok", true)
                    .Str("token", token)
                    .Raw("host", new JsonObjectBuilder().Str("id", owner.DeviceId).Str("name", owner.DeviceName).ToString())
                    .Raw("permissions", PermissionsJson())
                    .Num("proto", 2)
                    .Num("now", now)
                    .ToString();
            }
        }

        /* ================================================================ UDP discovery responder */

        private void StartUdp()
        {
            try
            {
                var client = new UdpClient();
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                client.Client.Bind(new IPEndPoint(IPAddress.Any, owner.Options.DiscoveryPort));
                client.EnableBroadcast = true;
                udp = client;
                udpThread = new Thread(UdpLoop) { IsBackground = true, Name = "lan-host-udp" };
                udpThread.Start();
            }
            catch (Exception error)
            {
                try { udp?.Close(); } catch { }
                udp = null;
                owner.Log("[lan] host: UDP discovery unavailable (" + error.Message + "); HTTP still running");
            }
        }

        private void UdpLoop()
        {
            while (running)
            {
                UdpClient client;
                lock (gate) client = udp;
                if (client == null) break;
                IPEndPoint remote = null;
                byte[] data;
                try { data = client.Receive(ref remote); }
                catch { if (!running) break; continue; }
                if (remote == null || data == null || data.Length == 0 || data.Length > 4096) continue;
                var address = LanProtocol.NormalizeLoopback(remote.Address);
                if (!LanProtocol.IsPrivateAddress(address)) continue;
                var probe = Json.ParseObject(Encoding.UTF8.GetString(data));
                if (probe == null) continue;
                if (LanProtocol.Str(probe, "folia") != LanProtocol.Magic) continue;
                if (LanProtocol.Str(probe, "op") != "probe") continue;
                object versionValue;
                if (probe.TryGetValue("v", out versionValue) && versionValue != null && LanProtocol.ToDouble(versionValue, 2) < 2) continue;
                var now = LanProtocol.NowMs();
                bool windowOpen;
                var allowPair = AllowPair;
                lock (gate) windowOpen = WindowOpenLocked(now);
                var reply = new JsonObjectBuilder()
                    .Str("folia", LanProtocol.Magic)
                    .Num("v", 2)
                    .Str("op", "host")
                    .Num("proto", 2)
                    .Str("id", owner.DeviceId)
                    .Str("name", owner.DeviceName)
                    .Str("platform", owner.Options.Platform)
                    .Num("port", running ? port : 0)
                    .Bool("pairWindowOpen", windowOpen)
                    .Bool("allowPair", allowPair)
                    .ToString();
                try
                {
                    var bytes = Encoding.UTF8.GetBytes(reply);
                    client.Send(bytes, bytes.Length, remote);
                }
                catch { }
            }
        }
    }
}
