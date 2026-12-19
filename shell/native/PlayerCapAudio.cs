// shell/native/PlayerCapAudio.cs
// 通用外部播放器接入：Metabox-Nexus-PlayerCap 的 /audio-ws 二进制音频频谱帧客户端。
// 帧格式（v4.0.11 doc/openapi.yaml /audio-ws，version = 1，全部小端序）：
//   0 magic u32 = 0x56544157, 4 payloadLen u32, 8 version u32 = 1, 12 headerLen u32 (>=48, %4==0),
//   16 flags u32, 20 epoch u32, 24 ts f64, 32 rms f32, 36 peakL f32, 40 peakR f32, 44 playerLen u32,
//   headerLen .. headerLen+4*N: f32 bins (N = (frameLen - headerLen - playerLen) / 4；第 i 个 = i*46.875Hz 线性幅度),
//   headerLen+4*N .. : UTF-8 player.
// 本类把每一帧转成 Lite 前端 window.__foliaSpectrum(payload) 接受的 JSON：
//   power / bass / lowMid / mid / vocal / treble / spectrum[64]，全部是 0..255 原始值（不设 scaled，
//   由前端自行乘用户增益）。N=0 的空闲帧只发一次全零 payload，让视觉器回落而不是定格。
// 独立线程 + 独立 ClientWebSocket；主 /ws 断开时由 PlayerCapClient 调 Stop()；音频失败绝不影响主连接。

using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;

namespace FoliaLite.Native
{
    internal sealed class PlayerCapAudio : IDisposable
    {
        public const uint FrameMagic = 0x56544157u;
        public const int FrameVersion = 1;
        public const int MinHeaderLength = 48;
        public const int DisplayBinCount = 64;
        public const double FftBinHz = 46.875;
        public const double DisplayMinHz = 20.0;
        public const double DisplayMaxHz = 16000.0;

        // 线性幅度 -> dB -> 0..255 的映射范围（20*log10(amp)）。按实测常规音乐电平标定：
        // 各 band 中位约 -35dB（bass/lowMid/mid）、-50dB（vocal）、-58dB（treble）。
        private const double BandFloorDb = -72.0;
        private const double BandCeilDb = -15.0;
        private const double SpectrumFloorDb = -66.0;
        private const double SpectrumCeilDb = -18.0;
        private const double PowerFloorDb = -60.0;
        private const double PowerCeilDb = 0.0;

        private const int ReconnectDelayMs = 1800;
        private const int ReceiveBufferBytes = 65536;
        private const int MaxFrameBytes = 2 * 1024 * 1024;

        private readonly Action<string> onSpectrum;
        private readonly Action<string> log;
        private readonly object gate = new object();       // socket / connected
        private readonly object lifecycle = new object();  // Start / Stop serialization

        private Thread worker;
        private CancellationTokenSource cancel;
        private ClientWebSocket socket;
        private string host = "";
        private volatile bool running;
        private volatile bool disposed;
        private volatile bool connected;
        private bool idleEmitted;

        public PlayerCapAudio(Action<string> onSpectrum, Action<string> log = null)
        {
            this.onSpectrum = onSpectrum;
            this.log = log;
        }

        /// <summary>音频 WebSocket 当前是否已连接（只读；断线重连期间为 false）。</summary>
        public bool SpectrumConnected { get { return connected; } }

        /* ================================================================ lifecycle */

        /// <summary>开始连接 ws://target/audio-ws。重复调用（同一 host）不会重复启动；host 变化会先停旧的。</summary>
        public void Start(string target)
        {
            var value = (target ?? "").Trim();
            if (value.Length == 0) return;
            lock (lifecycle)
            {
                if (disposed) return;
                if (running && string.Equals(host, value, StringComparison.OrdinalIgnoreCase)) return;
                StopLocked();
                host = value;
                running = true;
                idleEmitted = false;
                var cts = new CancellationTokenSource();
                cancel = cts;
                worker = new Thread(() => Run(value, cts)) { IsBackground = true, Name = "folia-playercap-audio" };
                worker.Start();
            }
            Log("[playercap] audio connecting ws://" + value + "/audio-ws");
        }

        /// <summary>停止音频连接并等待读线程退出（主 /ws 断开、Dispose 时调用）。可重复调用。</summary>
        public void Stop()
        {
            lock (lifecycle) { StopLocked(); }
        }

        private void StopLocked()
        {
            var t = worker;
            var cts = cancel;
            ClientWebSocket ws;
            lock (gate) { ws = socket; socket = null; }
            running = false;
            host = "";
            connected = false;
            idleEmitted = false;
            if (cts != null) { try { cts.Cancel(); } catch { } }
            if (ws != null) { try { ws.Abort(); } catch { } }
            if (t != null && t.IsAlive && t != Thread.CurrentThread) { try { t.Join(1000); } catch { } }
            var exited = t == null || !t.IsAlive;
            worker = null;
            cancel = null;
            if (cts != null) { try { cts.Dispose(); } catch { } }
            if (!exited && t != null) Log("[playercap] audio reader still winding down");
        }

        public void Dispose()
        {
            lock (lifecycle)
            {
                if (disposed && worker == null) return;
                disposed = true;
                StopLocked();
            }
        }

        /* ================================================================ reader loop */

        private void Run(string target, CancellationTokenSource cts)
        {
            var token = cts.Token;
            var buffer = new byte[ReceiveBufferBytes];
            var failures = 0;
            while (!disposed && !token.IsCancellationRequested)
            {
                ClientWebSocket ws = null;
                var started = false;
                try
                {
                    ws = new ClientWebSocket();
                    ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                    try { ws.Options.Proxy = null; } catch { }
                    try { ws.Options.SetRequestHeader("User-Agent", "Folia-Lite-Win/" + FoliaLite.Program.AppVersion); } catch { }
                    lock (gate)
                    {
                        if (disposed || token.IsCancellationRequested) return;
                        socket = ws;
                    }
                    ws.ConnectAsync(new Uri("ws://" + target + "/audio-ws"), token).GetAwaiter().GetResult();
                    started = true;
                    failures = 0;
                    connected = true;
                    idleEmitted = false;
                    Log("[playercap] audio websocket connected " + target + "/audio-ws");
                    using (var message = new MemoryStream())
                    {
                        while (!disposed && !token.IsCancellationRequested && ws.State == WebSocketState.Open)
                        {
                            var result = ws.ReceiveAsync(new ArraySegment<byte>(buffer), token).GetAwaiter().GetResult();
                            if (result.MessageType == WebSocketMessageType.Close) break;
                            if (result.Count > 0) message.Write(buffer, 0, result.Count);
                            if (!result.EndOfMessage)
                            {
                                if (message.Length > MaxFrameBytes) message.SetLength(0);
                                continue;
                            }
                            if (result.MessageType == WebSocketMessageType.Binary && message.Length > 0)
                            {
                                var frame = message.ToArray();
                                message.SetLength(0);
                                HandleFrame(frame);
                            }
                            else message.SetLength(0);
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (Exception error)
                {
                    if (!token.IsCancellationRequested && !disposed)
                    {
                        failures++;
                        if (failures == 1 || failures % 10 == 0)
                            Log("[playercap] audio error: " + (error.Message ?? error.GetType().Name));
                    }
                }
                finally
                {
                    connected = false;
                    lock (gate) { if (ReferenceEquals(socket, ws)) socket = null; }
                    if (ws != null) { try { ws.Dispose(); } catch { } }
                }
                if (disposed || token.IsCancellationRequested) break;
                if (!started && failures > 1) { /* 连不上时也按固定间隔重试 */ }
                try { if (token.WaitHandle.WaitOne(ReconnectDelayMs)) break; } catch { break; }
            }
            connected = false;
        }

        /* ================================================================ frame parsing */

        private void HandleFrame(byte[] frame)
        {
            if (frame == null || frame.Length < MinHeaderLength) return;
            if (BitConverter.ToUInt32(frame, 0) != FrameMagic) return;
            if (BitConverter.ToUInt32(frame, 8) != (uint)FrameVersion) return;
            var headerLen = BitConverter.ToUInt32(frame, 12);
            if (headerLen < (uint)MinHeaderLength || (headerLen & 3u) != 0u || headerLen > (uint)frame.Length) return;
            var playerLen = BitConverter.ToUInt32(frame, 44);
            if ((ulong)headerLen + (ulong)playerLen > (ulong)frame.Length) return;
            var binBytes = (long)frame.Length - (long)headerLen - (long)playerLen;
            if (binBytes < 0 || (binBytes & 3L) != 0L) return;
            var nLong = binBytes / 4L;
            if (nLong > 4096L) return; // 512 expected; reject absurd frames
            var n = (int)nLong;
            double rms = BitConverter.ToSingle(frame, 32);
            if (double.IsNaN(rms) || double.IsInfinity(rms) || rms < 0.0) rms = 0.0;

            if (n == 0)
            {
                // 空闲帧：当前没有音频捕获（根端点无活跃播放器时 player 为空串）。只发一次全零，
                // 之后重复的 100ms 空闲帧不再打扰前端；有音频帧到来后再次进入空闲会重新发。
                if (!idleEmitted)
                {
                    idleEmitted = true;
                    Emit(ZeroJson());
                }
                return;
            }
            idleEmitted = false;
            var bins = new float[n];
            var offset = (int)headerLen;
            for (var i = 0; i < n; i++) bins[i] = BitConverter.ToSingle(frame, offset + i * 4);
            Emit(BuildSpectrumJson(bins, n, rms));
        }

        private void Emit(string json)
        {
            var handler = onSpectrum;
            if (handler == null || json == null) return;
            try { handler(json); } catch { }
        }

        /* ================================================================ payload mapping */

        /// <summary>把一帧的线性幅度 bins + rms 转成 window.__foliaSpectrum 的 JSON（0..255 原始值）。</summary>
        public static string BuildSpectrumJson(float[] bins, int binCount, double rms)
        {
            if (bins == null || binCount <= 0) return ZeroJson();
            if (binCount > bins.Length) binCount = bins.Length;

            var spectrum = new int[DisplayBinCount];
            var ratio = DisplayMaxHz / DisplayMinHz;
            for (var k = 0; k < DisplayBinCount; k++)
            {
                // 64 个对数等距显示 band，覆盖 20Hz..16kHz；band 内取幅度峰值。
                var f0 = DisplayMinHz * Math.Pow(ratio, (double)k / DisplayBinCount);
                var f1 = DisplayMinHz * Math.Pow(ratio, (double)(k + 1) / DisplayBinCount);
                var i0 = (int)Math.Ceiling(f0 / FftBinHz);
                var i1 = (int)Math.Floor(f1 / FftBinHz);
                if (i0 < 1) i0 = 1;
                if (i1 > binCount - 1) i1 = binCount - 1;
                double peak = 0.0;
                if (i1 >= i0)
                {
                    for (var i = i0; i <= i1; i++)
                    {
                        double v = bins[i];
                        if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                        if (v < 0) v = -v;
                        if (v > peak) peak = v;
                    }
                }
                else
                {
                    // 低频端一个显示 band 比一个 FFT bin 还窄：取 band 中心最近的 bin。
                    var idx = (int)Math.Round(((f0 + f1) * 0.5) / FftBinHz);
                    if (idx < 1) idx = 1;
                    if (idx > binCount - 1) idx = binCount - 1;
                    double v = bins[idx];
                    if (!double.IsNaN(v) && !double.IsInfinity(v)) peak = Math.Abs(v);
                }
                spectrum[k] = DbToByte(peak, SpectrumFloorDb, SpectrumCeilDb);
            }

            var bass = DbToByte(BandRms(bins, binCount, 20.0, 250.0), BandFloorDb, BandCeilDb);
            var lowMid = DbToByte(BandRms(bins, binCount, 250.0, 500.0), BandFloorDb, BandCeilDb);
            var mid = DbToByte(BandRms(bins, binCount, 500.0, 2000.0), BandFloorDb, BandCeilDb);
            var vocal = DbToByte(BandRms(bins, binCount, 2000.0, 4000.0), BandFloorDb, BandCeilDb);
            var treble = DbToByte(BandRms(bins, binCount, 4000.0, 16000.0), BandFloorDb, BandCeilDb);
            var power = DbToByte(rms, PowerFloorDb, PowerCeilDb);

            var sb = new StringBuilder(640);
            sb.Append("{\"power\":").Append(power);
            sb.Append(",\"bass\":").Append(bass);
            sb.Append(",\"lowMid\":").Append(lowMid);
            sb.Append(",\"mid\":").Append(mid);
            sb.Append(",\"vocal\":").Append(vocal);
            sb.Append(",\"treble\":").Append(treble);
            sb.Append(",\"spectrum\":[");
            for (var i = 0; i < DisplayBinCount; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(spectrum[i]);
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static string ZeroJson()
        {
            var sb = new StringBuilder(300);
            sb.Append("{\"power\":0,\"bass\":0,\"lowMid\":0,\"mid\":0,\"vocal\":0,\"treble\":0,\"spectrum\":[");
            for (var i = 0; i < DisplayBinCount; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('0');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // band 能量 = band 内 FFT bin 线性幅度的 RMS（sqrt(mean(bin^2))）。返回 0.. 的线性幅度。
        private static double BandRms(float[] bins, int binCount, double minHz, double maxHz)
        {
            var i0 = (int)Math.Ceiling(minHz / FftBinHz);
            var i1 = (int)Math.Floor(maxHz / FftBinHz);
            if (i0 < 1) i0 = 1;
            if (i1 > binCount - 1) i1 = binCount - 1;
            if (i1 < i0) return 0.0;
            double sum = 0.0;
            var n = 0;
            for (var i = i0; i <= i1; i++)
            {
                double v = bins[i];
                if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                sum += v * v;
                n++;
            }
            return n > 0 ? Math.Sqrt(sum / n) : 0.0;
        }

        // 线性幅度 -> dB -> 0..255（floorDb -> 0，ceilDb -> 255，线性内插，越界钳制）。
        private static int DbToByte(double amplitude, double floorDb, double ceilDb)
        {
            if (!(amplitude > 0.0) || double.IsNaN(amplitude) || double.IsInfinity(amplitude)) return 0;
            var db = 20.0 * Math.Log10(amplitude);
            var t = (db - floorDb) / (ceilDb - floorDb);
            if (t <= 0.0) return 0;
            if (t >= 1.0) return 255;
            return (int)Math.Round(t * 255.0);
        }

        private void Log(string message)
        {
            try { if (log != null) log(message ?? ""); } catch { }
        }
    }
}
