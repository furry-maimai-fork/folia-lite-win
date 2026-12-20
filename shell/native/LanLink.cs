// shell/native/LanLink.cs
// Folia-Link v2 control ("控制端"): UDP discovery + HTTP /24 fallback scan, peer selection,
// ping/pair/token persistence, 700ms state polling, queue/lyrics revision fetch + ack, command
// posting and cached remote state for NativeBridge.state()/lyric() overlay.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace FoliaLite.Native
{
    internal sealed class LanLink : IDisposable
    {
        private readonly LanService owner;
        private readonly object gate = new object();
        private readonly AutoResetEvent pollWake = new AutoResetEvent(false);

        private volatile bool running;
        private volatile bool scanning;
        private volatile string scanKind = "";
        private long scanStartedAt;
        private long scannedAt;
        private int scanRun;
        private Thread scanThread;
        private Thread pollThread;
        private volatile bool connecting;

        private sealed class Peer
        {
            public string Id = "";
            public string Name = "";
            public string Host = "";
            public int Port = 45871;
            public string Platform = "";
            public bool PairWindowOpen;
            public bool AllowPair = true;
            public string Source = "scan";
            public long SeenAt;
        }

        private sealed class Conn
        {
            public string Id = "";
            public string Name = "";
            public string Host = "";
            public int Port = 45871;
            public string Platform = "";
            public string Version = "";
            public string Token = "";
            public bool Connected;
            public bool AllowControl = true;
            public bool AllowPair = true;
            public bool PairWindowOpen;
            public long PairedAt;
            public long StateAt;
        }

        private sealed class SavedToken
        {
            public string Id = "";
            public string Host = "";
            public int Port = 45871;
            public string Name = "";
            public string Token = "";
            public long At;
        }

        private readonly List<Peer> peers = new List<Peer>();
        private readonly List<SavedToken> savedTokens = new List<SavedToken>();
        private string selectedId = "";
        private Conn conn;
        private string lastError = "";
        private long lastErrorAt;
        private bool needsPair;
        private bool pollHalted;
        private int pollFailures;

        // remote state cache
        private string remoteTrackJson = "null";
        private string remoteTrackRawKey = "";
        private string remoteTrackTitle = "";
        private string remoteTrackArtist = "";
        private bool remotePlaying;
        private double remoteDurationSec;
        // Remote position clock: gets re-anchored to the host's reported position whenever the host's
        // numbers actually advance (or after a seek / track change / pause). If the host keeps reporting a
        // static position while "playing" (some hosts and test mocks do), we keep extrapolating locally so
        // the progress bar doesn't snap back every couple of polls (frontend resets its anchor on >1.5s drift).
        private long remoteClockAt;
        private double remoteClockPosSec;
        private bool remoteClockPlaying;
        private double lastRawRemotePosSec = double.NaN;
        private long lastRawRemotePosAt;
        private string lastRawRemoteTrackKey = "";
        private double remoteVolume;
        private bool remoteMuted;
        private string remotePermissionsJson = "null";
        private string remoteCapabilitiesJson = "null";
        private string remoteStylesJson = "null";
        private string remoteThemeJson = "null";
        private int remoteStyleRev;
        private int remoteThemeRev;
        private string remoteThemeSignature = "null";
        private string remoteStylesSignature = "null";
        private string remoteHostId = "";
        private string remoteHostName = "";
        private long stateAt;

        private string remoteQueueWireText = "";
        private string remoteQueueSnapshot = "{}";
        private int queueRev = -1;
        private int queueRevState = -1;

        private string remoteLyricsWireText = "";
        private string remoteLyricsWireKey = "";
        private int lyricsRev = -1;
        private string remoteLyricDocJson = "";
        private string remoteLyricSig = "";
        private string remoteLyricStatus = "";
        private int lyricDataRev;

        private int dataRev;
        private string lastTrackKeyForRev = "";

        public LanLink(LanService owner)
        {
            this.owner = owner;
        }

        private Settings Settings { get { return owner.Settings; } }
        private LanOptions Options { get { return owner.Options; } }

        /* ================================================================ lifecycle */

        public void Start()
        {
            if (running) return;
            lock (gate)
            {
                running = true;
                pollHalted = false;
                if (pollThread == null || !pollThread.IsAlive)
                {
                    pollThread = new Thread(PollLoop) { IsBackground = true, Name = "lan-link-poll" };
                    pollThread.Start();
                }
            }
            pollWake.Set();
        }

        public void Stop()
        {
            running = false;
            scanRun += 1;
            scanning = false;
            scanKind = "";
            pollWake.Set();
            Thread poll;
            lock (gate)
            {
                poll = pollThread;
                pollThread = null;
                ResetConnectionLocked();
                peers.Clear();
                selectedId = "";
                lastError = "";
                lastErrorAt = 0;
                needsPair = false;
                pollHalted = false;
                pollFailures = 0;
                connecting = false;
            }
            try { if (poll != null && poll.IsAlive && poll != Thread.CurrentThread) poll.Join(1200); } catch { }
        }

        public void Dispose()
        {
            Stop();
            try { pollWake.Dispose(); } catch { }
        }

        private void ResetConnectionLocked()
        {
            conn = null;
            needsPair = false;
            pollFailures = 0;
            remoteTrackJson = "null";
            remoteTrackRawKey = "";
            remoteTrackTitle = "";
            remoteTrackArtist = "";
            remotePlaying = false;
            remoteDurationSec = 0;
            remoteClockAt = 0;
            remoteClockPosSec = 0;
            remoteClockPlaying = false;
            lastRawRemotePosSec = double.NaN;
            lastRawRemotePosAt = 0;
            lastRawRemoteTrackKey = "";
            remoteVolume = 0;
            remoteMuted = false;
            remotePermissionsJson = "null";
            remoteCapabilitiesJson = "null";
            remoteStylesJson = "null";
            remoteThemeJson = "null";
            remoteStyleRev = 0;
            remoteThemeRev = 0;
            remoteThemeSignature = "null";
            remoteStylesSignature = "null";
            remoteHostId = "";
            remoteHostName = "";
            remoteQueueWireText = "";
            remoteQueueSnapshot = "{}";
            queueRev = -1;
            remoteLyricsWireText = "";
            remoteLyricsWireKey = "";
            lyricsRev = -1;
            remoteLyricDocJson = "";
            remoteLyricSig = "";
            remoteLyricStatus = "";
            lastTrackKeyForRev = "";
            dataRev += 1;
        }

        /* ================================================================ token store */

        private void LoadTokensLocked()
        {
            savedTokens.Clear();
            var list = Json.ParseArray(Settings.Str("lanControlTokensJson"));
            if (list != null)
            {
                foreach (var item in list)
                {
                    var record = item as Dictionary<string, object>;
                    if (record == null) continue;
                    var token = LanProtocol.Str(record, "token");
                    if (token.Length == 0) continue;
                    savedTokens.Add(new SavedToken
                    {
                        Id = LanProtocol.Str(record, "id"),
                        Host = LanProtocol.Str(record, "host"),
                        Port = (int)LanProtocol.Long(record, "port", 45871),
                        Name = LanProtocol.Str(record, "name"),
                        Token = token,
                        At = LanProtocol.Long(record, "at"),
                    });
                }
            }
            var legacy = Settings.Str("lanToken");
            if (legacy.Length > 0)
            {
                var host = Settings.Str("lanHost");
                var port = Settings.Int("lanPort", 45871);
                if (host.Length > 0 && FindTokenLocked(Settings.Str("lanHostId"), host, port) == null)
                {
                    savedTokens.Add(new SavedToken
                    {
                        Id = Settings.Str("lanHostId"), Host = host, Port = port,
                        Name = Settings.Str("lanName"), Token = legacy, At = LanProtocol.NowMs(),
                    });
                }
            }
        }

        private static string TokensToJson(List<SavedToken> list)
        {
            var rows = new List<string>();
            foreach (var item in list)
            {
                rows.Add(new JsonObjectBuilder()
                    .Str("id", item.Id)
                    .Str("host", item.Host)
                    .Num("port", item.Port)
                    .Str("name", item.Name)
                    .Str("token", item.Token)
                    .Num("at", item.At)
                    .ToString());
            }
            return "[" + string.Join(",", rows) + "]";
        }

        private void SaveTokensLocked()
        {
            try { Settings.SetStr("lanControlTokensJson", TokensToJson(savedTokens)); } catch { }
        }

        private SavedToken FindTokenLocked(string id, string host, int port)
        {
            if (savedTokens.Count == 0) LoadTokensLocked();
            if (!string.IsNullOrEmpty(id))
            {
                var byId = savedTokens.FirstOrDefault(item => item.Id == id);
                if (byId != null) return byId;
            }
            var byHost = savedTokens.FirstOrDefault(item => item.Host == host && item.Port == port)
                ?? savedTokens.FirstOrDefault(item => item.Host == host);
            return byHost;
        }

        private void RemoveTokenLocked(string id, string host, int port)
        {
            var removed = savedTokens.RemoveAll(item =>
                (!string.IsNullOrEmpty(id) && item.Id == id)
                || (item.Host == host && item.Port == port)
                || (!string.IsNullOrEmpty(host) && item.Host == host));
            if (removed > 0)
            {
                SaveTokensLocked();
                if (Settings.Str("lanHost") == host) Settings.SetStr("lanToken", "");
            }
        }

        private void SaveTokenLocked(string id, string host, int port, string name, string token)
        {
            savedTokens.RemoveAll(item =>
                (!string.IsNullOrEmpty(id) && item.Id == id) || (item.Host == host && item.Port == port));
            savedTokens.Add(new SavedToken { Id = id, Host = host, Port = port, Name = name, Token = token, At = LanProtocol.NowMs() });
            SaveTokensLocked();
            Settings.SetStr("lanHost", host);
            Settings.SetInt("lanPort", port);
            Settings.SetStr("lanHostId", id);
            Settings.SetStr("lanName", name);
            Settings.SetStr("lanToken", token);
        }

        /* ================================================================ status getters */

        public bool Connected
        {
            get { lock (gate) return conn != null && conn.Connected && !string.IsNullOrEmpty(conn.Token); }
        }

        /// <summary>Control link is up (token valid, last poll ok). Used to route commands, even when the host is idle.</summary>
        public bool IsConnectedNow()
        {
            lock (gate) return conn != null && conn.Connected && !string.IsNullOrEmpty(conn.Token);
        }

        private bool OverlayActiveLocked()
        {
            return conn != null && conn.Connected && !string.IsNullOrEmpty(conn.Token) && remoteTrackJson != "null" && remoteTrackRawKey.Length > 0;
        }

        /// <summary>
        /// Remote overlay is active: control link is up AND the host has a current track. When the host is idle
        /// (or not playing anything) the local player/queue/lyrics stay in use, like Android LanLink does.
        /// </summary>
        public bool IsExternalActive()
        {
            lock (gate) return OverlayActiveLocked();
        }

        public bool Scanning { get { return scanning; } }
        public string ScanKind { get { return scanKind; } }
        public string Error { get { lock (gate) return lastError ?? ""; } }
        public long ErrorAt { get { lock (gate) return lastErrorAt; } }
        public string PeerIdSelected { get { lock (gate) return selectedId.Length > 0 ? selectedId : Settings.Str("lanHostId"); } }
        public string Host { get { lock (gate) return conn != null ? conn.Host : Settings.Str("lanHost"); } }
        public int Port { get { lock (gate) return conn != null ? conn.Port : Settings.Int("lanPort", 45871); } }
        public string HostName { get { lock (gate) return conn != null ? conn.Name : Settings.Str("lanName"); } }
        public string HostId { get { lock (gate) return conn != null ? conn.Id : Settings.Str("lanHostId"); } }
        public string PermissionsJsonOrNull { get { lock (gate) return remotePermissionsJson; } }
        public string CapabilitiesJsonOrNull { get { lock (gate) return remoteCapabilitiesJson; } }
        public string StylesJsonOrNull { get { lock (gate) return remoteStylesJson; } }
        public int StyleRev { get { lock (gate) return remoteStyleRev; } }
        public int ThemeRev { get { lock (gate) return remoteThemeRev; } }
        public double Volume { get { lock (gate) return remoteVolume; } }
        public bool Muted { get { lock (gate) return remoteMuted; } }
        public bool NeedsPair { get { lock (gate) return needsPair; } }

        public string StateLanThemeJson()
        {
            lock (gate)
            {
                if (conn == null || !conn.Connected || string.IsNullOrEmpty(conn.Token)) return "null";
                return remoteThemeJson ?? "null";
            }
        }

        public bool IsAcceptLyrics()
        {
            return Settings.Flag("lanAcceptLyrics", true);
        }

        public int DataRevision
        {
            get { lock (gate) return dataRev; }
        }

        public int LyricDataRevision
        {
            get { lock (gate) return lyricDataRev; }
        }

        public string PeersJson()
        {
            lock (gate)
            {
                var rows = peers
                    .Where(peer => peer != null && peer.Id.Length > 0)
                    .Select(peer => new
                    {
                        peer,
                        paired = FindTokenLocked(peer.Id, peer.Host, peer.Port) != null,
                    })
                    .OrderByDescending(item => item.paired)
                    .ThenBy(item => item.peer.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(item => item.peer.Host, StringComparer.Ordinal)
                    .ThenBy(item => item.peer.Port)
                    .Take(64)
                    .Select(item => new JsonObjectBuilder()
                        .Str("id", item.peer.Id)
                        .Str("name", item.peer.Name)
                        .Str("host", item.peer.Host)
                        .Num("port", item.peer.Port)
                        .Str("platform", item.peer.Platform)
                        .Bool("pairWindowOpen", item.peer.PairWindowOpen)
                        .Bool("allowPair", item.peer.AllowPair)
                        .Bool("paired", item.paired)
                        .Str("source", item.peer.Source)
                        .ToString())
                    .ToList();
                return "[" + string.Join(",", rows) + "]";
            }
        }

        /* ================================================================ scan */

        public void Scan()
        {
            if (!running) return;
            lock (gate)
            {
                if (scanning) return;
                scanning = true;
                scanKind = Options.AutoScan ? "udp" : "http";
                scanStartedAt = LanProtocol.NowMs();
                scannedAt = 0;
                scanRun += 1;
                lastError = "";
                lastErrorAt = 0;
            }
            var run = scanRun;
            if (!Options.AutoScan && LanProtocol.LanAddresses().Count == 0)
            {
                lock (gate) { scanning = false; scanKind = ""; lastError = "没有找到局域网地址，先连上 Wi-Fi"; lastErrorAt = LanProtocol.NowMs(); }
                return;
            }
            scanThread = new Thread(() => ScanWorker(run)) { IsBackground = true, Name = "lan-link-scan" };
            scanThread.Start();
        }

        private bool ScanCurrent(int run)
        {
            return running && scanRun == run;
        }

        private void ScanWorker(int run)
        {
            var found = new Dictionary<string, Peer>(StringComparer.Ordinal);
            Action<Peer> add = peer =>
            {
                if (peer == null || string.IsNullOrEmpty(peer.Id)) return;
                if (peer.Id == owner.DeviceId) return; // never list our own host
                lock (gate)
                {
                    if (!ScanCurrent(run)) return;
                    Peer existing;
                    if (found.TryGetValue(peer.Id, out existing))
                    {
                        if (existing.Name.Length == 0) existing.Name = peer.Name;
                        if (existing.Platform.Length == 0) existing.Platform = peer.Platform;
                        if (existing.Source != "udp" && peer.Source == "udp") existing.Source = "udp";
                        existing.PairWindowOpen = peer.PairWindowOpen || existing.PairWindowOpen;
                    }
                    else found[peer.Id] = peer;
                }
            };
            try
            {
                if (Options.AutoScan && ScanCurrent(run))
                {
                    UdpProbe(run, add);
                }
                bool any;
                lock (gate) any = found.Count > 0 && ScanCurrent(run);
                if (!any && ScanCurrent(run))
                {
                    lock (gate) scanKind = "http";
                    HttpScan(run, add);
                }
                lock (gate)
                {
                    if (!ScanCurrent(run)) return;
                    // keep the currently connected host in the list even if this scan missed it
                    if (conn != null && conn.Id.Length > 0 && !found.ContainsKey(conn.Id))
                    {
                        found[conn.Id] = new Peer
                        {
                            Id = conn.Id, Name = conn.Name.Length > 0 ? conn.Name : conn.Host, Host = conn.Host,
                            Port = conn.Port, Platform = conn.Platform, Source = "connected", AllowPair = conn.AllowPair,
                            PairWindowOpen = conn.PairWindowOpen,
                        };
                    }
                    var list = found.Values.ToList();
                    peers.Clear();
                    peers.AddRange(list);
                    scanning = false;
                    scanKind = "";
                    scannedAt = LanProtocol.NowMs();
                    if (selectedId.Length == 0 || list.All(peer => peer.Id != selectedId))
                    {
                        selectedId = list.FirstOrDefault(peer => FindTokenLocked(peer.Id, peer.Host, peer.Port) != null)?.Id
                            ?? list.FirstOrDefault(peer => peer.Id == Settings.Str("lanHostId"))?.Id
                            ?? list.FirstOrDefault()?.Id ?? "";
                    }
                    if (list.Count == 0)
                    {
                        lastError = "没找到设备：确认对方已开启多端同步且在同一 Wi-Fi";
                        lastErrorAt = LanProtocol.NowMs();
                    }
                }
            }
            catch (Exception error)
            {
                owner.Log("[lan] scan failed: " + error.Message);
                lock (gate)
                {
                    if (ScanCurrent(run))
                    {
                        scanning = false;
                        scanKind = "";
                        scannedAt = LanProtocol.NowMs();
                    }
                }
            }
        }

        private void UdpProbe(int run, Action<Peer> add)
        {
            UdpClient client = null;
            try
            {
                client = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
                client.EnableBroadcast = true;
                var probe = Encoding.UTF8.GetBytes("{\"folia\":\"sync\",\"v\":2,\"op\":\"probe\",\"clientId\":" + Json.Quote(owner.DeviceId) + "}");
                var targets = LanProtocol.BroadcastTargets();
                var startedAt = Environment.TickCount;
                var deadline = startedAt + Options.UdpWaitMs;
                var nextSend = startedAt;
                while (ScanCurrent(run))
                {
                    var now = Environment.TickCount;
                    if (now >= deadline) break;
                    if (now >= nextSend)
                    {
                        foreach (var target in targets)
                        {
                            try { client.Send(probe, probe.Length, target, Options.DiscoveryPort); } catch { }
                        }
                        nextSend = now + 350;
                    }
                    var wait = Math.Max(1, Math.Min(350, deadline - now));
                    try { client.Client.ReceiveTimeout = wait; } catch { }
                    IPEndPoint remote = null;
                    byte[] data = null;
                    try { data = client.Receive(ref remote); }
                    catch (SocketException) { continue; }
                    catch { break; }
                    if (remote == null || data == null || data.Length == 0) continue;
                    var address = LanProtocol.NormalizeLoopback(remote.Address);
                    if (!LanProtocol.IsPrivateAddress(address)) continue;
                    var message = Json.ParseObject(Encoding.UTF8.GetString(data));
                    if (message == null) continue;
                    if (LanProtocol.Str(message, "folia") != LanProtocol.Magic) continue;
                    if (LanProtocol.Str(message, "op") != "host") continue;
                    var id = LanProtocol.Str(message, "id").Trim();
                    var port = (int)LanProtocol.Long(message, "port", 0);
                    if (id.Length == 0 || port < 1 || port > 65535) continue;
                    add(new Peer
                    {
                        Id = LanProtocol.TrimTo(id, 64),
                        Name = LanProtocol.SanitizeName(LanProtocol.Str(message, "name"), "Folia（" + address + "）", 32),
                        Host = address,
                        Port = port,
                        Platform = LanProtocol.TrimTo(LanProtocol.Str(message, "platform"), 24),
                        PairWindowOpen = LanProtocol.Flag(message, "pairWindowOpen"),
                        AllowPair = LanProtocol.Flag(message, "allowPair", true),
                        Source = "udp",
                        SeenAt = LanProtocol.NowMs(),
                    });
                }
            }
            catch (Exception error)
            {
                owner.Log("[lan] UDP probe unavailable (" + error.Message + "), will fall back to HTTP scan");
            }
            finally { try { client?.Close(); } catch { } }
        }

        private void HttpScan(int run, Action<Peer> add)
        {
            var hosts = LanProtocol.ScanHosts();
            var ports = new List<int>();
            for (var port = Options.PortStart; port <= Options.PortEnd; port += 1) ports.Add(port);
            if (hosts.Count == 0) return;
            var deadline = Environment.TickCount + Math.Max(5000, Options.ScanMaxWaitMs);
            var cursor = -1;
            var workerCount = Math.Max(1, Math.Min(Options.ScanConcurrency, hosts.Count));
            var workers = new List<Thread>();
            for (var w = 0; w < workerCount; w += 1)
            {
                var thread = new Thread(() =>
                {
                    while (ScanCurrent(run) && Environment.TickCount < deadline)
                    {
                        var index = Interlocked.Increment(ref cursor);
                        if (index >= hosts.Count) break;
                        var host = hosts[index];
                        foreach (var port in ports)
                        {
                            if (!ScanCurrent(run) || Environment.TickCount >= deadline) break;
                            var ping = LanHttp.Request(host, port, "GET", "/api/ping", null, null, Options.ScanTimeoutMs);
                            if (ping.Ok)
                            {
                                var json = ping.JsonObj;
                                if (json != null && (LanProtocol.Str(json, "app") == LanProtocol.AppId || LanProtocol.Str(json, "product") == LanProtocol.Product))
                                {
                                    var id = LanProtocol.Str(json, "id").Trim();
                                    if (id.Length == 0) id = host + ":" + port;
                                    add(new Peer
                                    {
                                        Id = LanProtocol.TrimTo(id, 64),
                                        Name = LanProtocol.SanitizeName(LanProtocol.Str(json, "name"), "Folia（" + host + "）", 32),
                                        Host = host,
                                        Port = port,
                                        Platform = LanProtocol.TrimTo(LanProtocol.Str(json, "platform"), 24),
                                        PairWindowOpen = LanProtocol.Flag(json, "pairWindowOpen"),
                                        AllowPair = LanProtocol.Flag(json, "allowPair", true),
                                        Source = "http",
                                        SeenAt = LanProtocol.NowMs(),
                                    });
                                    break;
                                }
                            }
                            if (ping.Status == 0 && ping.Error == "timeout") break; // host offline: skip other ports
                        }
                    }
                }) { IsBackground = true, Name = "lan-link-scan-http" };
                workers.Add(thread);
                thread.Start();
            }
            foreach (var thread in workers)
            {
                try { thread.Join(30000); } catch { }
            }
        }

        /* ================================================================ peer selection / connect */

        public string SelectPeer(string id)
        {
            lock (gate)
            {
                var value = id ?? "";
                if (value.Length > 0)
                {
                    var match = peers.FirstOrDefault(peer => peer.Id == value)
                        ?? peers.FirstOrDefault(peer => peer.Host == value)
                        ?? peers.FirstOrDefault(peer => (peer.Host + ":" + peer.Port) == value);
                    if (match != null)
                    {
                        selectedId = match.Id.Length > 0 ? match.Id : (match.Host + ":" + match.Port);
                        if (!Connected) { lastError = ""; lastErrorAt = 0; }
                    }
                }
                else selectedId = "";
            }
            return selectedId;
        }

        public void Connect(string code)
        {
            if (!running) return;
            if (connecting) return;
            lock (gate) connecting = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string failure = null;
                try { failure = ConnectWorker(code ?? ""); }
                catch (Exception error) { failure = "连不上设备"; owner.Log("[lan] connect failed: " + error.Message); }
                finally
                {
                    lock (gate) connecting = false;
                    if (failure != null) SetError(failure);
                }
            });
        }

        private void SetError(string message)
        {
            lock (gate)
            {
                lastError = message ?? "";
                lastErrorAt = LanProtocol.NowMs();
            }
        }

        private Peer ResolveTargetPeerLocked()
        {
            if (selectedId.Length > 0)
            {
                var selected = peers.FirstOrDefault(peer => peer.Id == selectedId || peer.Host == selectedId);
                if (selected != null) return selected;
            }
            var savedHost = Settings.Str("lanHost");
            var savedPort = Settings.Int("lanPort", 45871);
            if (savedHost.Length > 0 && Settings.Str("lanToken").Length > 0)
            {
                var existing = peers.FirstOrDefault(peer => peer.Host == savedHost && peer.Port == savedPort)
                    ?? peers.FirstOrDefault(peer => peer.Host == savedHost);
                if (existing != null) return existing;
                return new Peer
                {
                    Id = Settings.Str("lanHostId"), Name = Settings.Str("lanName"), Host = savedHost, Port = savedPort,
                    Source = "saved",
                };
            }
            return peers.FirstOrDefault();
        }

        private void UpsertPeerLocked(Peer info)
        {
            if (info == null || info.Id.Length == 0) return;
            var existing = peers.FirstOrDefault(peer => peer.Id == info.Id)
                ?? peers.FirstOrDefault(peer => peer.Host == info.Host && peer.Port == info.Port);
            if (existing != null)
            {
                existing.Id = info.Id.Length > 0 ? info.Id : existing.Id;
                if (info.Name.Length > 0) existing.Name = info.Name;
                existing.Host = info.Host.Length > 0 ? info.Host : existing.Host;
                if (info.Port > 0) existing.Port = info.Port;
                if (info.Platform.Length > 0) existing.Platform = info.Platform;
                existing.Source = info.Source;
                existing.PairWindowOpen = info.PairWindowOpen;
                existing.AllowPair = info.AllowPair;
            }
            else peers.Add(info);
        }

        private string ConnectWorker(string codeText)
        {
            LanPairLink link = null;
            if (!string.IsNullOrEmpty(codeText) && (codeText.IndexOf('=') >= 0 || codeText.IndexOf('#') >= 0))
            {
                link = LanProtocol.ParsePairLink(codeText);
            }
            var digits = link != null ? link.Code : LanProtocol.DigitsOnly(codeText);
            Peer target = null;
            lock (gate)
            {
                pollHalted = false;
                lastError = "";
                lastErrorAt = 0;
                if (link != null)
                {
                    if (!LanProtocol.IsPrivateAddress(link.Host)) return "只支持局域网地址。";
                    if (link.DeviceId.Length > 0 && link.DeviceId == owner.DeviceId) return "这是本机自己的二维码，请扫另一台设备";
                    target = peers.FirstOrDefault(peer => (link.DeviceId.Length > 0 && peer.Id == link.DeviceId) || (peer.Host == link.Host && peer.Port == link.Port));
                    if (target == null)
                    {
                        target = new Peer
                        {
                            Id = link.DeviceId, Name = link.Name.Length > 0 ? link.Name : "Folia（" + link.Host + "）",
                            Host = link.Host, Port = link.Port, Source = "link",
                        };
                        peers.Add(target);
                    }
                    selectedId = target.Id.Length > 0 ? target.Id : (target.Host + ":" + target.Port);
                    Settings.SetStr("lanHost", link.Host);
                    Settings.SetInt("lanPort", link.Port);
                    if (link.Name.Length > 0) Settings.SetStr("lanName", link.Name);
                }
                else
                {
                    target = ResolveTargetPeerLocked();
                }
            }
            if (target == null) return "先扫描，找到设备再连";
            if (target.Host.Length == 0) return "先扫描，找到设备再连";
            if (!LanProtocol.IsPrivateAddress(target.Host)) return "只支持局域网地址。";
            if (target.Id.Length > 0 && target.Id == owner.DeviceId) return "这是本机自己的二维码，请扫另一台设备";

            var host = target.Host;
            var port = target.Port > 0 ? target.Port : 45871;
            var ping = LanHttp.Request(host, port, "GET", "/api/ping", null, null, 2500);
            if (!ping.Ok || ping.JsonObj == null) return "连不上设备（" + host + ":" + port + "）";
            var pj = ping.JsonObj;
            var app = LanProtocol.Str(pj, "app");
            var product = LanProtocol.Str(pj, "product");
            if (app != LanProtocol.AppId && product != LanProtocol.Product) return "连不上设备（" + host + ":" + port + "）";
            var info = new Peer
            {
                Id = LanProtocol.Str(pj, "id").Trim(),
                Name = LanProtocol.SanitizeName(LanProtocol.Str(pj, "name"), target.Name.Length > 0 ? target.Name : ("Folia（" + host + "）"), 32),
                Platform = LanProtocol.TrimTo(LanProtocol.Str(pj, "platform"), 24),
                Host = host,
                Port = port,
                PairWindowOpen = LanProtocol.Flag(pj, "pairWindowOpen"),
                AllowPair = LanProtocol.Flag(pj, "allowPair", true),
                Source = "connected",
                SeenAt = LanProtocol.NowMs(),
            };
            if (info.Id.Length == 0) info.Id = target.Id.Length > 0 ? target.Id : (host + ":" + port);
            if (info.Id == owner.DeviceId) return "这是本机自己的二维码，请扫另一台设备";
            lock (gate)
            {
                UpsertPeerLocked(info);
                selectedId = info.Id;
            }

            // 1) existing token: try /api/state; only 401 falls through to pairing
            SavedToken saved;
            lock (gate) saved = FindTokenLocked(info.Id, host, port);
            if (saved != null && saved.Token.Length > 0)
            {
                var probe = LanHttp.Request(host, port, "GET", "/api/state", null, saved.Token, 3000);
                if (probe.Ok && probe.JsonObj != null)
                {
                    Establish(info, saved.Token, pj);
                    return null;
                }
                if (probe.Status != 401) return "连不上设备（" + host + ":" + port + "）";
                lock (gate) RemoveTokenLocked(info.Id, host, port);
            }

            // 2) need a six digit pair code
            if (digits.Length != 6)
            {
                lock (gate) needsPair = true;
                return saved != null ? "配对失效，请重新扫码或输入被控端显示的 6 位配对码" : "配对码是 6 位数字（被控端设置页上有）";
            }
            if (!LanProtocol.Flag(pj, "allowPair", true)) return "被控端关掉了「允许新设备配对」";
            var client = new JsonObjectBuilder()
                .Str("id", owner.DeviceId)
                .Str("name", owner.DeviceName)
                .Str("platform", Options.Platform)
                .ToString();
            var body = new JsonObjectBuilder().Str("code", digits).Raw("client", client).ToString();
            var pair = LanHttp.Request(host, port, "POST", "/api/pair", body, null, 3500);
            var pb = pair.JsonObj ?? new Dictionary<string, object>();
            var token = LanProtocol.Str(pb, "token");
            if (!pair.Ok || token.Length == 0)
            {
                var errorCode = LanProtocol.Str(pb, "error");
                if (errorCode.Length == 0) errorCode = pair.Error;
                switch (errorCode)
                {
                    case "code-mismatch": return "配对码不对，看被控端上的那 6 位";
                    case "code-expired": return "配对码过期了，让被控端刷新一个";
                    case "pairing-closed": return "被控端关掉了「允许新设备配对」";
                    case "pair-window-closed": return "被控端还没打开配对页，先在对方设备上进入多端同步设置";
                    case "pair-blocked": return "配对已暂停，等一分钟再试";
                    case "not-lan": return "只支持局域网地址。";
                    default: return "配对失败（" + (pair.Status > 0 ? pair.Status.ToString(CultureInfo.InvariantCulture) : "0") + "）";
                }
            }
            var hostObj = pb.TryGetValue("host", out var hostValue) ? hostValue as Dictionary<string, object> : null;
            if (hostObj != null)
            {
                var hostId = LanProtocol.Str(hostObj, "id").Trim();
                if (hostId.Length > 0) info.Id = hostId;
                var hostName = LanProtocol.Str(hostObj, "name").Trim();
                if (hostName.Length > 0) info.Name = hostName;
            }
            lock (gate)
            {
                SaveTokenLocked(info.Id, host, port, info.Name, token);
                UpsertPeerLocked(info);
                selectedId = info.Id;
                needsPair = false;
            }
            owner.Log("[lan] paired with host " + info.Name + " (" + host + ":" + port + ")");
            Establish(info, token, pj);
            return null;
        }

        private void Establish(Peer info, string token, Dictionary<string, object> pingJson)
        {
            lock (gate)
            {
                ResetConnectionLocked();
                conn = new Conn
                {
                    Id = info.Id,
                    Name = info.Name,
                    Host = info.Host,
                    Port = info.Port,
                    Platform = info.Platform ?? "",
                    Version = LanProtocol.Str(pingJson, "version"),
                    Token = token,
                    Connected = true,
                    AllowControl = LanProtocol.Flag(pingJson, "allowControl", true),
                    AllowPair = LanProtocol.Flag(pingJson, "allowPair", true),
                    PairWindowOpen = LanProtocol.Flag(pingJson, "pairWindowOpen"),
                    PairedAt = LanProtocol.NowMs(),
                };
                pollFailures = 0;
                pollHalted = false;
                needPairResetLocked();
                Settings.SetStr("lanHost", info.Host);
                Settings.SetInt("lanPort", info.Port);
                if (info.Id.Length > 0) Settings.SetStr("lanHostId", info.Id);
                if (info.Name.Length > 0) Settings.SetStr("lanName", info.Name);
                Settings.SetStr("lanToken", token);
                UpsertPeerLocked(new Peer
                {
                    Id = info.Id, Name = info.Name, Host = info.Host, Port = info.Port, Platform = info.Platform ?? "",
                    PairWindowOpen = false, AllowPair = conn.AllowPair, Source = "connected", SeenAt = LanProtocol.NowMs(),
                });
                selectedId = info.Id.Length > 0 ? info.Id : selectedId;
            }
            pollWake.Set();
        }

        private void needPairResetLocked()
        {
            needsPair = false;
            lastError = "";
            lastErrorAt = 0;
        }

        public string Disconnect()
        {
            lock (gate)
            {
                if (conn != null)
                {
                    RemoveTokenLocked(conn.Id, conn.Host, conn.Port);
                }
                else
                {
                    var host = Settings.Str("lanHost");
                    if (host.Length > 0) RemoveTokenLocked("", host, Settings.Int("lanPort", 45871));
                }
                ResetConnectionLocked();
                needsPair = false;
                pollHalted = false;
                pollFailures = 0;
                lastError = "";
                lastErrorAt = 0;
            }
            pollWake.Set();
            return "";
        }

        public void RefreshNow()
        {
            lock (gate)
            {
                pollHalted = false;
                pollFailures = 0;
            }
            pollWake.Set();
        }

        public void OnAcceptChanged()
        {
            lock (gate)
            {
                if (!IsAcceptLyrics()) { lyricsRev = -1; }
                else { lyricsRev = -1; }
                pollHalted = false;
                RebuildRemoteLyricLocked();
            }
            pollWake.Set();
        }

        /* ================================================================ polling */

        private void PollLoop()
        {
            while (running)
            {
                Conn current;
                lock (gate) current = conn;
                if (current == null)
                {
                    SavedToken saved = null;
                    lock (gate)
                    {
                        var host = Settings.Str("lanHost");
                        var token = Settings.Str("lanToken");
                        if (host.Length > 0 && token.Length > 0)
                        {
                            saved = FindTokenLocked(Settings.Str("lanHostId"), host, Settings.Int("lanPort", 45871));
                            if (saved == null)
                            {
                                saved = new SavedToken
                                {
                                    Id = Settings.Str("lanHostId"), Host = host, Port = Settings.Int("lanPort", 45871),
                                    Name = Settings.Str("lanName"), Token = token,
                                };
                            }
                        }
                    }
                    if (saved != null)
                    {
                        current = new Conn
                        {
                            Id = saved.Id, Name = saved.Name, Host = saved.Host, Port = saved.Port, Token = saved.Token,
                            Connected = false, PairedAt = saved.At, AllowControl = true, AllowPair = true,
                        };
                        lock (gate) conn = current;
                        pollWake.Set();
                    }
                    else
                    {
                        pollWake.WaitOne(350);
                        continue;
                    }
                }
                if (pollHalted)
                {
                    pollWake.WaitOne(1000);
                    continue;
                }
                var hadToken = !string.IsNullOrEmpty(current.Token);
                var ok = PollOnce(current);
                var wait = ok ? Options.PollMs : 1500;
                if (!hadToken) wait = 1000;
                pollWake.WaitOne(wait);
            }
        }

        private bool PollOnce(Conn c)
        {
            var resp = LanHttp.Request(c.Host, c.Port, "GET", "/api/state", null, c.Token, 3000);
            if (resp.Status == 401)
            {
                HandleTokenInvalid(c);
                return false;
            }
            if (!resp.Ok || resp.JsonObj == null)
            {
                HandlePollFailure(c, resp.ErrorCode);
                return false;
            }
            var json = resp.JsonObj;
            bool wantQueue;
            bool wantLyrics;
            bool acceptLyrics = IsAcceptLyrics();
            lock (gate)
            {
                if (!ReferenceEquals(conn, c) || c.Token.Length == 0) return false;
                pollFailures = 0;
                if (lastError.Length > 0) { lastError = ""; lastErrorAt = 0; }
                if (!c.Connected)
                {
                    c.Connected = true;
                    needsPair = false;
                    queueRev = -1;
                    lyricsRev = -1;
                }
                ApplyStateLocked(json, c);
                c.StateAt = LanProtocol.NowMs();
                stateAt = c.StateAt;
                wantQueue = ShouldFetchQueueLocked(json);
                wantLyrics = acceptLyrics && OverlayActiveLocked() && ShouldFetchLyricsLocked(json);
            }
            if (wantQueue)
            {
                var q = LanHttp.Request(c.Host, c.Port, "GET", "/api/queue", null, c.Token, 4000);
                if (q.Status == 401) { HandleTokenInvalid(c); return false; }
                if (q.Ok && q.JsonObj != null)
                {
                    lock (gate)
                    {
                        if (!ReferenceEquals(conn, c)) return false;
                        ApplyQueueLocked(q.JsonObj);
                    }
                    AckRemote(c, "queue", LanProtocol.Long(q.JsonObj, "rev"));
                    dataRev += 1;
                }
            }
            if (wantLyrics)
            {
                var l = LanHttp.Request(c.Host, c.Port, "GET", "/api/lyrics", null, c.Token, 5000);
                if (l.Status == 401) { HandleTokenInvalid(c); return false; }
                if (l.Ok && l.JsonObj != null)
                {
                    lock (gate)
                    {
                        if (!ReferenceEquals(conn, c)) return false;
                        ApplyLyricsLocked(l.JsonObj);
                    }
                    AckRemote(c, "lyrics", LanProtocol.Long(l.JsonObj, "rev"));
                }
            }
            if (!acceptLyrics)
            {
                bool changed = false;
                lock (gate)
                {
                    if (remoteLyricsWireText.Length > 0 || lyricsRev != -1)
                    {
                        remoteLyricsWireText = "";
                        lyricsRev = -1;
                        changed = true;
                    }
                    if (changed)
                    {
                        RebuildRemoteLyricLocked();
                        dataRev += 1;
                    }
                }
            }
            return true;
        }

        private void AckRemote(Conn c, string kind, long rev)
        {
            if (c == null || string.IsNullOrEmpty(c.Token) || rev <= 0) return;
            try
            {
                var body = new JsonObjectBuilder().Str("kind", kind).Num("rev", rev).ToString();
                var c2 = c;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { LanHttp.Request(c2.Host, c2.Port, "POST", "/api/ack", body, c2.Token, 1500); } catch { }
                });
            }
            catch { }
        }

        private void HandleTokenInvalid(Conn c)
        {
            lock (gate)
            {
                if (!ReferenceEquals(conn, c)) return;
                RemoveTokenLocked(c.Id, c.Host, c.Port);
                ResetConnectionLocked();
                needsPair = true;
                pollHalted = true;
                lastError = "配对失效，请重新扫码";
                lastErrorAt = LanProtocol.NowMs();
            }
        }

        private void HandlePollFailure(Conn c, string reason)
        {
            lock (gate)
            {
                if (!ReferenceEquals(conn, c)) return;
                pollFailures += 1;
                if (pollFailures >= 2) c.Connected = false;
                if (pollFailures >= 20)
                {
                    pollHalted = true;
                    lastError = "连不上被控端（" + c.Host + ":" + c.Port + "）";
                    lastErrorAt = LanProtocol.NowMs();
                }
                else if (pollFailures >= 2)
                {
                    lastError = "连不上被控端（" + c.Host + ":" + c.Port + "）";
                    lastErrorAt = LanProtocol.NowMs();
                }
            }
        }

        /* ================================================================ state normalization */

        private static Dictionary<string, object> ParseObjectField(Dictionary<string, object> json, string key)
        {
            object value;
            if (json == null || !json.TryGetValue(key, out value)) return null;
            var obj = value as Dictionary<string, object>;
            if (obj != null) return obj;
            var text = value as string;
            if (text != null) return Json.ParseObject(text);
            return null;
        }

        private static string NormalizePermissions(Dictionary<string, object> json)
        {
            var existing = ParseObjectField(json, "permissions");
            var allowControl = LanProtocol.Flag(json, "allowControl", true);
            bool allowPair = LanProtocol.Flag(json, "allowPair", true);
            if (existing != null && (existing.ContainsKey("allowTransport") || existing.ContainsKey("allowLyrics") || existing.ContainsKey("allowStyle")))
            {
                var builder = new JsonObjectBuilder();
                foreach (var key in new[] { "allowTransport", "allowVolume", "allowQueue", "allowLyrics", "allowTheme", "allowStyle", "allowPair" })
                {
                    var fallback = key == "allowPair" ? allowPair : true;
                    builder.Bool(key, LanProtocol.Flag(existing, key, fallback));
                }
                return builder.ToString();
            }
            return new JsonObjectBuilder()
                .Bool("allowTransport", allowControl).Bool("allowVolume", allowControl).Bool("allowQueue", allowControl)
                .Bool("allowLyrics", allowControl).Bool("allowTheme", allowControl).Bool("allowStyle", allowControl)
                .Bool("allowPair", allowPair)
                .ToString();
        }

        private static string NormalizeCapabilities(Dictionary<string, object> json)
        {
            // conservative defaults for old hosts: theme/lyrics writes are v2-only
            var values = new Dictionary<string, bool>
            {
                ["transport"] = true, ["seek"] = true, ["volume"] = true, ["loop"] = true, ["like"] = true,
                ["queuePlayIndex"] = true, ["queueShuffle"] = true, ["styleWrite"] = true, ["themeWrite"] = false, ["lyricsWrite"] = false,
            };
            var existing = ParseObjectField(json, "capabilities");
            if (existing != null)
            {
                foreach (var key in LanProtocol.CapabilityKeys)
                {
                    object raw;
                    if (existing.TryGetValue(key, out raw) && raw is bool) values[key] = (bool)raw;
                }
            }
            return new JsonObjectBuilder()
                .Bool("transport", values["transport"]).Bool("seek", values["seek"]).Bool("volume", values["volume"])
                .Bool("loop", values["loop"]).Bool("like", values["like"]).Bool("queuePlayIndex", values["queuePlayIndex"])
                .Bool("queueShuffle", values["queueShuffle"]).Bool("styleWrite", values["styleWrite"])
                .Bool("themeWrite", values["themeWrite"]).Bool("lyricsWrite", values["lyricsWrite"])
                .ToString();
        }

        private void ApplyStateLocked(Dictionary<string, object> json, Conn c)
        {
            var host = ParseObjectField(json, "host");
            if (host != null)
            {
                var id = LanProtocol.Str(host, "id").Trim();
                var name = LanProtocol.Str(host, "name").Trim();
                if (id.Length > 0)
                {
                    remoteHostId = id;
                    c.Id = id;
                    if (selectedId.Length == 0) selectedId = id;
                }
                if (name.Length > 0) { remoteHostName = name; c.Name = name; }
                var platform = LanProtocol.Str(host, "platform").Trim();
                if (platform.Length > 0) c.Platform = platform;
                var version = LanProtocol.Str(host, "version").Trim();
                if (version.Length > 0) c.Version = version;
            }
            remotePermissionsJson = NormalizePermissions(json);
            remoteCapabilitiesJson = NormalizeCapabilities(json);
            remoteStyleRev = (int)LanProtocol.Long(json, "styleRev", 0);
            remoteThemeRev = (int)LanProtocol.Long(json, "themeRev", 0);

            var styles = ParseObjectField(json, "styles");
            var stylesSig = styles == null ? "null" : LanProtocol.CanonicalJson(styles);
            if (stylesSig != remoteStylesSignature)
            {
                remoteStylesSignature = stylesSig;
                remoteStylesJson = stylesSig;
            }
            var theme = ParseObjectField(json, "theme");
            var themeSig = theme == null ? "null" : LanProtocol.CanonicalJson(theme);
            if (themeSig != remoteThemeSignature)
            {
                remoteThemeSignature = themeSig;
                remoteThemeJson = themeSig;
                dataRev += 1;
            }

            var track = ParseObjectField(json, "track");
            remotePlaying = LanProtocol.Flag(json, "playing", false);
            var incomingPosition = LanProtocol.Num(json, "position", 0);
            remoteDurationSec = LanProtocol.Num(json, "duration", track == null ? 0 : LanProtocol.Num(track, "duration", 0));
            var positionNow = LanProtocol.NowMs();
            remoteVolume = LanProtocol.Num(json, "volume", 0);
            remoteMuted = LanProtocol.Flag(json, "muted", false);
            string newTrackKey = "";
            if (track != null)
            {
                var rawKey = LanProtocol.Str(track, "key").Trim();
                var title = LanProtocol.Str(track, "title");
                var artist = LanProtocol.Str(track, "artist");
                var album = LanProtocol.Str(track, "album");
                if (rawKey.Length == 0) rawKey = title + "|" + artist;
                newTrackKey = rawKey;
                remoteTrackRawKey = rawKey;
                remoteTrackTitle = title;
                remoteTrackArtist = artist;
                var builder = new JsonObjectBuilder()
                    .Str("key", "lan:" + rawKey)
                    .Str("title", title)
                    .Str("artist", artist)
                    .Str("album", album)
                    .Num("duration", (long)Math.Round(remoteDurationSec * 1000.0));
                var cover = LanProtocol.Str(track, "cover");
                if (cover.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || cover.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    if (!cover.StartsWith("https://folia.local/", StringComparison.OrdinalIgnoreCase)) builder.Str("cover", cover);
                }
                else if (cover.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                {
                    // Windows 被控端把本机封面转成 data URL（Android 控制端同样接受）。
                    builder.Str("cover", cover);
                }
                remoteTrackJson = builder.ToString();
            }
            else
            {
                remoteTrackRawKey = "";
                remoteTrackTitle = "";
                remoteTrackArtist = "";
                remoteTrackJson = "null";
            }
            if (newTrackKey != lastTrackKeyForRev)
            {
                lastTrackKeyForRev = newTrackKey;
                dataRev += 1;
            }

            // ---- remote position clock ----
            var sameTrackAsLast = newTrackKey == lastRawRemoteTrackKey;
            var havePreviousRaw = sameTrackAsLast && !double.IsNaN(lastRawRemotePosSec);
            var observedAdvance = havePreviousRaw ? incomingPosition - lastRawRemotePosSec : double.NaN;
            var rawElapsedSec = Math.Max(0, positionNow - lastRawRemotePosAt) / 1000.0;
            var hostAdvancing = havePreviousRaw && observedAdvance > rawElapsedSec * 0.25 && observedAdvance >= 0;
            var backwardJump = havePreviousRaw && observedAdvance < -0.3;
            if (remotePlaying)
            {
                var keepLocalClock = remoteClockPlaying && sameTrackAsLast && !hostAdvancing && !backwardJump;
                if (!keepLocalClock)
                {
                    remoteClockPosSec = incomingPosition;
                    remoteClockAt = positionNow;
                }
                remoteClockPlaying = true;
            }
            else
            {
                remoteClockPosSec = incomingPosition;
                remoteClockAt = positionNow;
                remoteClockPlaying = false;
            }
            lastRawRemotePosSec = incomingPosition;
            lastRawRemotePosAt = positionNow;
            lastRawRemoteTrackKey = newTrackKey;

            // queue metadata (queueRevState mirrors the host's queue rev so the refresh hook stays simple)
            var qMeta = ParseObjectField(json, "queue");
            if (qMeta != null)
            {
                var qRevValue = (int)LanProtocol.Long(qMeta, "rev", 0);
                if (qRevValue != queueRevState) { queueRevState = qRevValue; dataRev += 1; }
                queueLengthFromState = (int)LanProtocol.Long(qMeta, "length", 0);
                queueIndexFromState = (int)LanProtocol.Long(qMeta, "index", -1);
            }
            else
            {
                queueLengthFromState = 0;
                queueIndexFromState = -1;
            }
            if (queueLengthFromState <= 0)
            {
                if (remoteQueueSnapshot != "{}") { remoteQueueSnapshot = "{}"; dataRev += 1; }
                remoteQueueWireText = "";
            }
            RebuildRemoteLyricLocked();
        }

        private int queueLengthFromState;
        private int queueIndexFromState;

        private bool ShouldFetchQueueLocked(Dictionary<string, object> json)
        {
            var qMeta = ParseObjectField(json, "queue");
            if (qMeta == null) return false;
            var qRev = LanProtocol.Long(qMeta, "rev", 0);
            var qLen = LanProtocol.Long(qMeta, "length", 0);
            if (qLen <= 0) return false;
            if (qRev != queueRev || remoteQueueWireText.Length == 0) return true;
            return false;
        }

        private void ApplyQueueLocked(Dictionary<string, object> json)
        {
            var items = LanProtocol.AsArray(json.TryGetValue("items", out var value) ? value : null);
            if (items == null) return;
            var index = (int)LanProtocol.Long(json, "index", -1);
            var entries = new List<string>();
            var cursor = 0;
            for (var position = 0; position < items.Count; position += 1)
            {
                var item = items[position] as Dictionary<string, object>;
                if (item == null) continue;
                var absolute = (int)LanProtocol.Long(item, "index", position);
                if (absolute == index) cursor = entries.Count;
                var builder = new JsonObjectBuilder()
                    .Str("key", "lan:" + absolute.ToString(CultureInfo.InvariantCulture))
                    .Str("title", LanProtocol.Str(item, "title"))
                    .Str("artist", LanProtocol.Str(item, "artist"))
                    .Str("album", "")
                    .Num("duration", 0)
                    .Str("packageName", "lan");
                var cover = LanProtocol.Str(item, "cover");
                if (cover.Length > 0) builder.Str("cover", cover);
                entries.Add(builder.ToString());
            }
            var snapshot = new JsonObjectBuilder()
                .Raw("entries", "[" + string.Join(",", entries) + "]")
                .Num("cursor", cursor)
                .Str("error", "")
                .ToString();
            remoteQueueWireText = Json.Serialize(json);
            queueRev = (int)LanProtocol.Long(json, "rev", queueRevState);
            if (snapshot != remoteQueueSnapshot)
            {
                remoteQueueSnapshot = snapshot;
                dataRev += 1;
            }
            queueIndexFromState = index;
        }

        private bool ShouldFetchLyricsLocked(Dictionary<string, object> json)
        {
            var lMeta = ParseObjectField(json, "lyrics");
            if (lMeta == null) return lyricsRev != -1 || remoteLyricsWireText.Length == 0;
            var lRev = LanProtocol.Long(lMeta, "rev", 0);
            var lLines = LanProtocol.Long(lMeta, "lines", 0);
            var lKey = LanProtocol.Str(lMeta, "key");
            if (lRev != lyricsRev) return true;
            if (lLines > 1 && remoteLyricsWireText.Length == 0) return true;
            if (lKey.Length > 0 && remoteLyricsWireKey.Length > 0 && lKey != remoteLyricsWireKey) return true;
            if (lKey.Length > 0 && remoteLyricsWireText.Length == 0) return true;
            return false;
        }

        private void ApplyLyricsLocked(Dictionary<string, object> json)
        {
            remoteLyricsWireText = LanProtocol.CanonicalJson(json);
            var key = LanProtocol.Str(json, "key").Trim();
            if (key.Length == 0) key = LanProtocol.Str(json, "title") + "|" + LanProtocol.Str(json, "artist");
            remoteLyricsWireKey = key;
            lyricsRev = (int)LanProtocol.Long(json, "rev", 0);
            RebuildRemoteLyricLocked();
        }

        private void RebuildRemoteLyricLocked()
        {
            var active = OverlayActiveLocked();
            var accept = IsAcceptLyrics();
            if (!active || !accept)
            {
                if (remoteLyricDocJson.Length > 0)
                {
                    remoteLyricDocJson = "";
                    remoteLyricSig = "";
                    remoteLyricStatus = "";
                    lyricDataRev += 1;
                }
                return;
            }
            var currentKey = remoteTrackRawKey;
            var linesJson = "[]";
            var outputKey = currentKey;
            var source = "被控端";
            var matching = true;
            var wordLevel = false;
            var count = 0;
            if (remoteLyricsWireText.Length > 0)
            {
                var wire = Json.ParseObject(remoteLyricsWireText);
                if (wire != null)
                {
                    var wireKey = LanProtocol.Str(wire, "key").Trim();
                    if (wireKey.Length == 0) wireKey = LanProtocol.Str(wire, "title") + "|" + LanProtocol.Str(wire, "artist");
                    var lines = LanProtocol.AsArray(wire.TryGetValue("lines", out var l) ? l : null);
                    var matches = currentKey.Length == 0 || wireKey == currentKey;
                    if (lines != null && lines.Count >= 2 && matches)
                    {
                        linesJson = WireLinesToLyricMs(lines);
                        count = lines.Count;
                        outputKey = wireKey;
                        var wireSource = LanProtocol.Str(wire, "source");
                        source = wireSource.Length > 0 ? ("被控端 · " + wireSource) : "被控端";
                        matching = false;
                        wordLevel = linesJson.IndexOf("\"w\":", StringComparison.Ordinal) >= 0;
                    }
                }
            }
            var hostLabel = remoteHostName.Length > 0 ? remoteHostName : "被控端";
            var sig = currentKey + "|" + outputKey + "|" + source + "|" + matching + "|" + linesJson;
            if (sig != remoteLyricSig)
            {
                remoteLyricSig = sig;
                lyricDataRev += 1;
                remoteLyricStatus = matching ? "等待被控端歌词…" : ("被控端歌词 · " + hostLabel);
                var builder = new JsonObjectBuilder()
                    .Num("rev", lyricDataRev)
                    .Str("trackKey", "lan:" + (outputKey.Length > 0 ? outputKey : currentKey))
                    .Str("source", matching ? "等待被控端歌词…" : source)
                    .Bool("manual", false)
                    .Bool("matching", matching)
                    .Num("offset", Settings.Int("lyricOffsetMs"))
                    .Bool("wordLevel", wordLevel)
                    .Raw("lines", linesJson);
                remoteLyricDocJson = builder.ToString();
            }
            else if (remoteLyricDocJson.Length == 0)
            {
                remoteLyricSig = sig;
                lyricDataRev += 1;
                remoteLyricStatus = matching ? "等待被控端歌词…" : ("被控端歌词 · " + hostLabel);
                remoteLyricDocJson = new JsonObjectBuilder()
                    .Num("rev", lyricDataRev)
                    .Str("trackKey", "lan:" + (outputKey.Length > 0 ? outputKey : currentKey))
                    .Str("source", matching ? "等待被控端歌词…" : source)
                    .Bool("manual", false)
                    .Bool("matching", matching)
                    .Num("offset", Settings.Int("lyricOffsetMs"))
                    .Bool("wordLevel", wordLevel)
                    .Raw("lines", linesJson)
                    .ToString();
            }
        }

        private static string WireLinesToLyricMs(List<object> lines)
        {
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
                if (rows.Count >= LanProtocol.MaxLyricsLines) break;
            }
            return "[" + string.Join(",", rows) + "]";
        }

        /* ================================================================ external overlay accessors */

        public string ExternalTrackJson()
        {
            lock (gate) return conn != null && conn.Connected && !string.IsNullOrEmpty(conn.Token) ? remoteTrackJson : "null";
        }

        public string ExternalQueueJson()
        {
            lock (gate) return conn != null && conn.Connected && !string.IsNullOrEmpty(conn.Token) ? remoteQueueSnapshot : "{}";
        }

        public string ExternalLyricJson()
        {
            lock (gate)
            {
                if (!OverlayActiveLocked() || !IsAcceptLyrics()) return "";
                if (remoteLyricDocJson.Length == 0) RebuildRemoteLyricLocked();
                return remoteLyricDocJson;
            }
        }

        /// <summary>Revision to expose as state.lyricRev when remote lyrics are in use; -1 = use native.</summary>
        public int ExternalLyricRevision()
        {
            lock (gate)
            {
                if (!OverlayActiveLocked() || !IsAcceptLyrics()) return -1;
                if (remoteLyricDocJson.Length == 0) RebuildRemoteLyricLocked();
                return lyricDataRev;
            }
        }

        public string ExternalLyricStatus()
        {
            lock (gate)
            {
                if (!OverlayActiveLocked() || !IsAcceptLyrics()) return "";
                return remoteLyricStatus;
            }
        }

        public double ExternalPositionMs()
        {
            lock (gate)
            {
                if (!OverlayActiveLocked()) return 0;
                var position = remoteClockPosSec;
                if (remoteClockPlaying)
                {
                    var elapsed = Math.Max(0, LanProtocol.NowMs() - remoteClockAt);
                    position += elapsed / 1000.0;
                }
                if (remoteDurationSec > 0) position = Math.Min(position, remoteDurationSec);
                return Math.Max(0, Math.Round(position * 1000.0));
            }
        }

        public bool ExternalPlaying { get { lock (gate) return OverlayActiveLocked() && remotePlaying; } }
        public double ExternalDurationMs { get { lock (gate) return remoteDurationSec * 1000.0; } }
        public double ExternalVolume { get { lock (gate) return remoteVolume; } }
        public bool ExternalMuted { get { lock (gate) return remoteMuted; } }
        public string RemoteHostId { get { lock (gate) return remoteHostId; } }
        public string RemoteHostName { get { lock (gate) return remoteHostName; } }

        public string ExternalSnapshotJson()
        {
            lock (gate)
            {
                var connectedNow = conn != null && conn.Connected && !string.IsNullOrEmpty(conn.Token);
                var active = OverlayActiveLocked();
                var theme = connectedNow ? remoteThemeJson : "null";
                return new JsonObjectBuilder()
                    .Bool("active", active)
                    .Bool("connected", connectedNow)
                    .Raw("track", active ? remoteTrackJson : "null")
                    .Raw("queue", active ? remoteQueueSnapshot : "{}")
                    .Num("revision", dataRev)
                    .Num("queueRev", queueRevState)
                    .Num("lyricRev", active && IsAcceptLyrics() ? lyricDataRev : -1)
                    .Bool("acceptLyrics", IsAcceptLyrics())
                    .Bool("playing", active && remotePlaying)
                    .Num("positionMs", active ? ExternalPositionMs() : 0)
                    .Num("durationMs", active ? remoteDurationSec * 1000.0 : 0)
                    .Num("volume", remoteVolume)
                    .Bool("muted", remoteMuted)
                    .Raw("theme", theme)
                    .Raw("lyric", active && IsAcceptLyrics() && remoteLyricDocJson.Length > 0 ? remoteLyricDocJson : "null")
                    .Raw("host", conn == null ? "null" : new JsonObjectBuilder().Str("id", conn.Id).Str("name", conn.Name).Str("host", conn.Host).Num("port", conn.Port).ToString())
                    .Num("now", LanProtocol.NowMs())
                    .ToString();
            }
        }

        /* ================================================================ commands */

        private bool HasPermission(string key, out string deniedMessage)
        {
            deniedMessage = null;
            int allow;
            if (!RemotePermission(key, out allow)) return true;
            if (allow != 0) return true;
            deniedMessage = PermissionMessage(key);
            return false;
        }

        private static string PermissionMessage(string permission)
        {
            switch (permission)
            {
                case "allowTransport": return "对方未开放播放控制权限";
                case "allowVolume": return "对方未开放音量控制权限";
                case "allowQueue": return "对方未开放队列控制权限";
                case "allowLyrics": return "对方未开放歌词回写权限";
                case "allowTheme": return "对方未开放主题修改权限";
                case "allowStyle": return "对方未开放样式修改权限";
                default: return "对方未开放该操作权限";
            }
        }

        private bool RemotePermission(string key, out int allowed)
        {
            allowed = 1;
            lock (gate)
            {
                if (remotePermissionsJson == "null" || remotePermissionsJson.Length == 0) return false;
                var obj = Json.ParseObject(remotePermissionsJson);
                if (obj == null) return false;
                object raw;
                if (obj.TryGetValue(key, out raw) && raw is bool) { allowed = (bool)raw ? 1 : 0; return true; }
                return false;
            }
        }

        private bool RemoteCapability(string key, out bool supported)
        {
            supported = true;
            lock (gate)
            {
                if (remoteCapabilitiesJson == "null" || remoteCapabilitiesJson.Length == 0) return false;
                var obj = Json.ParseObject(remoteCapabilitiesJson);
                if (obj == null) return false;
                object raw;
                if (obj.TryGetValue(key, out raw) && raw is bool) { supported = (bool)raw; return true; }
                return false;
            }
        }

        private void RejectPermission(string permission)
        {
            lock (gate) { lastError = PermissionMessage(permission); lastErrorAt = LanProtocol.NowMs(); }
        }

        private void RejectUnsupported(string message)
        {
            lock (gate) { lastError = message; lastErrorAt = LanProtocol.NowMs(); }
        }

        /// <summary>POST /api/cmd asynchronously (fire and forget like Android).</summary>
        private void Command(string cmd, string valueJson)
        {
            Conn c;
            lock (gate) c = conn;
            if (c == null || !c.Connected || string.IsNullOrEmpty(c.Token)) { RejectUnsupported("还没连上被控端"); return; }
            var body = valueJson == null || valueJson == "null"
                ? new JsonObjectBuilder().Str("cmd", cmd).Raw("value", "null").ToString()
                : new JsonObjectBuilder().Str("cmd", cmd).Raw("value", valueJson).ToString();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var resp = LanHttp.Request(c.Host, c.Port, "POST", "/api/cmd", body, c.Token, 3500);
                if (resp.Status == 401) { HandleTokenInvalid(c); return; }
                if (resp.Ok)
                {
                    lock (gate) { lastError = ""; lastErrorAt = 0; }
                    pollWake.Set();
                    return;
                }
                string message;
                if (resp.Status == 403)
                {
                    var bodyObj = resp.JsonObj;
                    var permission = bodyObj == null ? "" : LanProtocol.Str(bodyObj, "permission");
                    if (permission.Length > 0) permission = "allow" + char.ToUpperInvariant(permission[0]) + permission.Substring(1);
                    message = permission.Length > 0 ? PermissionMessage(permission) : "对方拒绝操作（无权限）";
                }
                else if (resp.Status == 409) message = "对方不支持该操作";
                else if (resp.Status == 400) message = "命令参数有误";
                else if (resp.Status == 0) message = "连不上被控端（" + c.Host + ":" + c.Port + "）";
                else message = "对方拒绝操作（" + resp.Status.ToString(CultureInfo.InvariantCulture) + "）";
                RejectUnsupported(message);
            });
        }

        /// <summary>Routes a playback/seek action to the remote host. Returns true when control mode consumed it.</summary>
        public bool Control(string action, long seekMs)
        {
            string cmd;
            switch (action)
            {
                case "prev": case "next": case "toggle": case "play": case "pause": cmd = action; break;
                case "seek":
                    if (seekMs < 0) return IsConnectedNow();
                    cmd = "seek";
                    break;
                default:
                    return false;
            }
            if (!IsConnectedNow()) return false;
            string denied;
            if (!HasPermission("allowTransport", out denied)) { RejectPermission("allowTransport"); return true; }
            if (cmd == "seek")
            {
                bool seekSupported;
                if (RemoteCapability("seek", out seekSupported) && !seekSupported) { RejectUnsupported("对方不支持进度跳转"); return true; }
                Command("seek", Json.Number(seekMs / 1000.0));
                return true;
            }
            Command(cmd, null);
            return true;
        }

        public bool SelectQueueItem(string key)
        {
            if (!IsConnectedNow()) return false;
            string denied;
            if (!HasPermission("allowQueue", out denied)) { RejectPermission("allowQueue"); return true; }
            bool supported;
            if (RemoteCapability("queuePlayIndex", out supported) && !supported) { RejectUnsupported("对方不支持从队列点歌"); return true; }
            var raw = (key ?? "").Trim();
            if (raw.StartsWith("lan:")) raw = raw.Substring(4);
            int index;
            if (!int.TryParse(raw, out index)) return true;
            Command("playIndex", index.ToString(CultureInfo.InvariantCulture));
            return true;
        }

        /// <summary>Returns true only when a shuffle command was actually enqueued (local permission/capability checks pass).</summary>
        public bool Shuffle()
        {
            if (!IsConnectedNow()) return false;
            string denied;
            if (!HasPermission("allowQueue", out denied)) { RejectPermission("allowQueue"); return false; }
            bool supported;
            if (RemoteCapability("queueShuffle", out supported) && !supported) { RejectUnsupported("对方不支持打乱队列"); return false; }
            Command("shuffle", null);
            return true;
        }

        public void SetVolume(double value)
        {
            if (!IsConnectedNow()) return;
            if (!HasPermission("allowVolume", out _)) { RejectPermission("allowVolume"); return; }
            bool supported;
            if (RemoteCapability("volume", out supported) && !supported) { RejectUnsupported("对方不支持音量调整"); return; }
            Command("volume", Json.Number(Math.Min(1.0, Math.Max(0.0, value))));
        }

        public void SetMuted(bool muted)
        {
            if (!IsConnectedNow()) return;
            if (!HasPermission("allowVolume", out _)) { RejectPermission("allowVolume"); return; }
            bool supported;
            if (RemoteCapability("volume", out supported) && !supported) { RejectUnsupported("对方不支持音量调整"); return; }
            Command("mute", muted ? "true" : "false");
        }

        private bool StyleWritable()
        {
            if (!IsConnectedNow()) return false;
            if (!HasPermission("allowStyle", out _)) { RejectPermission("allowStyle"); return false; }
            bool supported;
            if (RemoteCapability("styleWrite", out supported) && !supported) { RejectUnsupported("对方不支持样式回写"); return false; }
            return true;
        }

        public void SetStyle(string id)
        {
            if (string.IsNullOrEmpty(id) || !StyleWritable()) return;
            Command("setStyle", Json.Quote(id));
        }

        public void SetBackground(string id)
        {
            if (string.IsNullOrEmpty(id) || !StyleWritable()) return;
            Command("setBackground", Json.Quote(id));
        }

        public void SetIntensity(string value)
        {
            if (string.IsNullOrEmpty(value) || !StyleWritable()) return;
            Command("setIntensity", Json.Quote(value));
        }

        public void SetTuning(string mode, string patchJson)
        {
            if (string.IsNullOrEmpty(mode) || !StyleWritable()) return;
            var patch = Json.ParseObject(patchJson ?? "");
            if (patch == null || patch.Count == 0) return;
            var value = new JsonObjectBuilder().Str("mode", mode).Raw("patch", LanProtocol.CanonicalJson(patch)).ToString();
            Command("setTuning", value);
        }

        public void ResetStyle()
        {
            if (!StyleWritable()) return;
            Command("resetStyle", null);
        }

        public void ApplyStyle(string json)
        {
            if (!StyleWritable()) return;
            var obj = Json.ParseObject(json ?? "");
            if (obj == null) { RejectUnsupported("样式数据无效"); return; }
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
                if (tuning != null && tuning.Count > 0) { patch.Raw("tuning", LanProtocol.CanonicalJson(tuning)); any = true; }
            }
            if (!any) { RejectUnsupported("样式数据里没有可应用字段"); return; }
            Command("applyStyle", patch.ToString());
        }

        public void PushTheme(string json)
        {
            if (!IsConnectedNow()) { RejectUnsupported("还没连上被控端"); return; }
            if (!HasPermission("allowTheme", out _)) { RejectPermission("allowTheme"); return; }
            bool supported;
            if (RemoteCapability("themeWrite", out supported) && !supported) { RejectUnsupported("对方不支持主题回写"); return; }
            var obj = Json.ParseObject(json ?? "");
            if (obj == null) { RejectUnsupported("主题数据无效"); return; }
            object nested;
            if (obj.TryGetValue("theme", out nested))
            {
                var inner = nested as Dictionary<string, object>;
                if (inner != null && inner.Count > 0) obj = inner;
            }
            var flat = new JsonObjectBuilder();
            var any = false;
            foreach (var key in new[] { "name", "accentColor", "primaryColor", "secondaryColor", "backgroundColor" })
            {
                var text = LanProtocol.Str(obj, key);
                if (text.Length == 0) continue;
                flat.Str(key, text);
                any = true;
            }
            object daylight;
            if (obj.TryGetValue("isDaylight", out daylight) && daylight is bool) { flat.Bool("isDaylight", (bool)daylight); any = true; }
            var words = LanProtocol.AsArray(obj.TryGetValue("wordColors", out var w) ? w : null);
            if (words != null)
            {
                var rows = new List<string>();
                foreach (var item in words)
                {
                    var row = item as Dictionary<string, object>;
                    if (row == null) continue;
                    var word = LanProtocol.Str(row, "word");
                    var color = LanProtocol.Str(row, "color");
                    if (word.Length == 0 || color.Length == 0) continue;
                    rows.Add(new JsonObjectBuilder().Str("word", word).Str("color", color).ToString());
                }
                flat.Raw("wordColors", "[" + string.Join(",", rows) + "]");
                any = true;
            }
            if (!any) { RejectUnsupported("主题里没有可识别字段"); return; }
            Command("setTheme", flat.ToString());
        }

        public string PushLyrics()
        {
            Func<string, string> fail = (message) =>
            {
                lock (gate) { lastError = message; lastErrorAt = LanProtocol.NowMs(); }
                return new JsonObjectBuilder().Bool("ok", false).Str("error", message).ToString();
            };
            Conn c;
            lock (gate) c = conn;
            if (c == null || !c.Connected || string.IsNullOrEmpty(c.Token)) return fail("还没连上被控端");
            if (!HasPermission("allowLyrics", out _)) return fail("对方未开放歌词回写权限");
            bool supported;
            if (RemoteCapability("lyricsWrite", out supported) && !supported) return fail("对方不支持歌词回写");
            if (IsAcceptLyrics())
            {
                // remote lyrics are the source of truth while accepting; nothing local to write back
                lock (gate)
                {
                    if (remoteLyricStatus.IndexOf("被控端歌词", StringComparison.Ordinal) >= 0) return fail("当前歌词来自被控端，无需回写");
                }
            }
            Dictionary<string, object> native;
            try { native = Json.ParseObject(owner.Lyrics.DocJson() ?? ""); } catch { native = null; }
            var lines = native == null ? null : LanProtocol.AsArray(native.TryGetValue("lines", out var l) ? l : null);
            if (native == null || lines == null || lines.Count < 2) return fail("本机当前没有可推送的歌词");
            string rawKey, title, artist;
            lock (gate) { rawKey = remoteTrackRawKey; title = remoteTrackTitle; artist = remoteTrackArtist; }
            if (rawKey.Length == 0)
            {
                rawKey = title + "|" + artist;
            }
            var wireLines = new List<string>();
            foreach (var item in lines)
            {
                var line = item as Dictionary<string, object>;
                if (line == null) continue;
                var b = new JsonObjectBuilder()
                    .Num("s", LanProtocol.Num(line, "s") / 1000.0)
                    .Num("e", LanProtocol.Num(line, "e") / 1000.0)
                    .Str("t", LanProtocol.Str(line, "t"));
                var tr = LanProtocol.Str(line, "tr");
                if (tr.Length > 0) b.Str("tr", tr);
                var ro = LanProtocol.Str(line, "ro");
                if (ro.Length > 0) b.Str("ro", ro);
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
                            .Num("s", LanProtocol.Num(word, "s") / 1000.0)
                            .Num("e", LanProtocol.Num(word, "e") / 1000.0)
                            .ToString());
                    }
                    if (wordRows.Count > 0) b.Raw("w", "[" + string.Join(",", wordRows) + "]");
                }
                wireLines.Add(b.ToString());
                if (wireLines.Count >= LanProtocol.MaxLyricsLines) break;
            }
            var doc = new JsonObjectBuilder()
                .Str("key", rawKey)
                .Str("title", title)
                .Str("artist", artist)
                .Str("source", "推送歌词")
                .Bool("wordLevel", false)
                .Raw("lines", "[" + string.Join(",", wireLines) + "]")
                .ToString();
            var body = new JsonObjectBuilder().Str("cmd", "setLyrics").Raw("value", doc).ToString();
            var resp = LanHttp.Request(c.Host, c.Port, "POST", "/api/cmd", body, c.Token, 3500);
            if (resp.Status == 401) { HandleTokenInvalid(c); return fail("配对失效，请重新扫码"); }
            if (resp.Ok)
            {
                lock (gate) { lastError = ""; lastErrorAt = 0; }
                return "{\"ok\":true}";
            }
            if (resp.Status == 403) return fail("对方未开放歌词回写权限");
            if (resp.Status == 409) return fail("对方不支持歌词回写");
            if (resp.Status == 0) return fail("连不上被控端（" + c.Host + ":" + c.Port + "）");
            return fail("对方拒绝操作（" + resp.Status.ToString(CultureInfo.InvariantCulture) + "）");
        }
    }
}
