// shell/native/PlayerCdpTransport.cs
// Best-effort hook-side controls for the other PlayerCap CDP players:
//   Spotify (9223), KuGou (12233), KuWo (9224), COOL Radio (9225).
// PlayerCap already opens these local debugging ports for its read hook. We reuse
// the same page targets to click the player's own transport buttons and, where the
// page has one, move its progress range. No SMTC / media keys are used.
// Spotify uses the exact test ids PlayerCap was built against; the others try the
// player's own bottom-bar buttons by label (Chinese/English), so they are marked
// experimental until verified against the real client.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;

namespace FoliaLite.Native
{
    internal sealed class PlayerCdpTransport
    {
        private readonly Action<string> log;
        private readonly object gate = new object();
        private int seq;

        public PlayerCdpTransport(Action<string> log = null) { this.log = log; }

        public bool TryControl(string player, string action, double positionMs, double durationMs, bool currentlyPlaying, out string detail)
        {
            detail = "";
            var who = (player ?? "").Trim().ToLowerInvariant();
            var verb = (action ?? "").Trim().ToLowerInvariant();
            string port; bool spotify = false;
            switch (who)
            {
                case "spotify": port = "9223"; spotify = true; break;
                case "kugou": port = "12233"; break;
                case "kuwo": port = "9224"; break;
                case "coolradio": port = "9225"; break;
                default: return false;
            }
            if (!(verb == "seek" || verb == "toggle" || verb == "play" || verb == "pause" || verb == "next" || verb == "prev" || verb == "previous")) return false;
            // play/pause are idempotent: trust the hook state and skip when already there.
            if (verb == "play" && currentlyPlaying) { detail = "already-playing"; return true; }
            if (verb == "pause" && !currentlyPlaying) { detail = "already-paused"; return true; }
            var expr = spotify ? SpotifyExpression(verb, positionMs, durationMs) : GenericExpression(who, verb, positionMs, durationMs);
            lock (gate)
            {
                try
                {
                    var target = FindTarget(port, who);
                    if (target.Length == 0) { detail = "no-cdp-target"; return false; }
                    var value = Evaluate(target, expr, 5000);
                    var result = value != null ? Json.ParseObject(value) : null;
                    if (result == null) { detail = value ?? "empty"; return false; }
                    var ok = Json.Flag(result, "ok", false);
                    if (ok)
                    {
                        var v = Json.Str(result, "value", "");
                        detail = v.Length > 0 ? v : "ok";
                    }
                    else detail = Json.Str(result, "err", "failed");
                    Log("[cdp] " + who + " control " + verb + " -> " + (ok ? "ok" : detail));
                    return ok;
                }
                catch (Exception error)
                {
                    detail = error.Message;
                    Log("[cdp] " + who + " control " + verb + " failed: " + error.Message);
                    return false;
                }
            }
        }

        private static string SpotifyExpression(string verb, double positionMs, double durationMs)
        {
            if (verb == "seek")
            {
                var target = Math.Max(0, positionMs).ToString("0.###", CultureInfo.InvariantCulture);
                return "(()=>{try{var inp=document.querySelector('[data-testid=\"playback-progressbar\"] input[type=range]');" +
                    "if(!inp)return JSON.stringify({ok:false,err:'no-progress-input'});" +
                    "var max=Number(inp.max);if(!(max>0))return JSON.stringify({ok:false,err:'no-duration'});" +
                    "var set=Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set;" +
                    "set.call(inp,String(Math.min(max,Math.max(0," + target + "))));" +
                    "inp.dispatchEvent(new Event('input',{bubbles:true}));inp.dispatchEvent(new Event('change',{bubbles:true}));" +
                    "return JSON.stringify({ok:true,value:inp.value,max:max});" +
                    "}catch(e){return JSON.stringify({ok:false,err:String(e&&e.message||e)});}})()";
            }
            string testId;
            switch (verb)
            {
                case "next": testId = "control-button-skip-forward"; break;
                case "prev": case "previous": testId = "control-button-skip-back"; break;
                default: testId = "control-button-playpause"; break;
            }
            return "(()=>{try{var b=document.querySelector('[data-testid=\"" + testId + "\"]');" +
                "if(!b)return JSON.stringify({ok:false,err:'no-control'});b.click();" +
                "return JSON.stringify({ok:true});" +
                "}catch(e){return JSON.stringify({ok:false,err:String(e&&e.message||e)});}})()";
        }

        private static string GenericExpression(string player, string verb, double positionMs, double durationMs)
        {
            if (verb == "seek")
            {
                var target = Math.Max(0, positionMs).ToString("0.###", CultureInfo.InvariantCulture);
                var dur = Math.Max(0, durationMs).ToString("0.###", CultureInfo.InvariantCulture);
                return "(()=>{try{var H=window.innerHeight;var ins=Array.prototype.slice.call(document.querySelectorAll('input[type=range]'));" +
                    "var best=null,bw=0;for(var i=0;i<ins.length;i++){var e=ins[i],r=e.getBoundingClientRect();if(r.width<=0||r.height<=0)continue;" +
                    "var max=parseFloat(e.max);if(!(max>0))continue;" +
                    "var low=r.top>=H-260;var inPlayer=false;try{inPlayer=!!e.closest('[class*=\"player\"],[class*=\"Player\"],[id*=\"player\"],[class*=\"playbar\"],[class*=\"progress\"],[class*=\"Progress\"]');}catch(x){}" +
                    "if(!low&&!inPlayer)continue;if(r.width>bw){bw=r.width;best=e;}}" +
                    "if(!best)return JSON.stringify({ok:false,err:'no-progress-range'});" +
                    "var max=parseFloat(best.max);var targetMs=" + target + ";var durMs=" + dur + ";" +
                    "var v;if(max>10000)v=targetMs;else if(max<=1000&&durMs>0)v=max*targetMs/durMs;else v=targetMs/1000;" +
                    "v=Math.min(max,Math.max(0,v));var set=Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set;" +
                    "set.call(best,String(v));best.dispatchEvent(new Event('input',{bubbles:true}));best.dispatchEvent(new Event('change',{bubbles:true}));" +
                    "return JSON.stringify({ok:true,value:best.value,max:max});" +
                    "}catch(e){return JSON.stringify({ok:false,err:String(e&&e.message||e)});}})()";
            }
            var label = verb == "next"
                ? "下一首|下一曲|下一首歌|next track|skip to next|^next(\\b|[（(])"
                : (verb == "prev" || verb == "previous")
                    ? "上一首|上一曲|上一首歌|previous track|skip to previous|^prev(ious)?(\\b|[（(])|^pre(\\b|[（(])"
                    : "^(播放|暂停|播放/暂停|play|pause|play/pause)(\\s|[（(]|$)";
            var coolPrefix = player == "coolradio" && verb != "next" && verb != "prev"
                ? "var cb=document.getElementById('play-pause-btn');if(cb){cb.click();return JSON.stringify({ok:true});}"
                : "";
            return "(()=>{try{" + coolPrefix +
                "var H=window.innerHeight;var els=Array.prototype.slice.call(document.querySelectorAll('button,[role=\"button\"],a,[aria-label],[title]'));" +
                "var re=new RegExp(" + Json.Quote(label) + ",'i');" +
                "function lab(e){try{return (((e.getAttribute('aria-label')||'')+' '+(e.getAttribute('title')||'')+' '+(e.innerText||'')).replace(/\\s+/g,' ')).trim();}catch(x){return '';}}" +
                "function bof(e){try{return e.closest('button,[role=\"button\"],a')||e;}catch(x){return e;}}" +
                "for(var i=0;i<els.length;i++){var e=els[i],r=e.getBoundingClientRect();if(r.width<=0||r.height<=0)continue;" +
                "var low=r.top>=H-220;var inPlayer=false;try{inPlayer=!!e.closest('[class*=\"player\"],[class*=\"Player\"],[id*=\"player\"],[class*=\"playbar\"],[class*=\"Playbar\"],[class*=\"control\"],[class*=\"Control\"]');}catch(x){}" +
                "if(!low&&!inPlayer)continue;if(!re.test(lab(e)))continue;try{bof(e).click();return JSON.stringify({ok:true});}catch(x){}}" +
                "return JSON.stringify({ok:false,err:'no-control'});" +
                "}catch(e){return JSON.stringify({ok:false,err:String(e&&e.message||e)});}})()";
        }

        private string FindTarget(string port, string player)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/json/list");
                request.Method = "GET";
                request.Timeout = 1500;
                request.ReadWriteTimeout = 1500;
                request.KeepAlive = false;
                request.Proxy = null;
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    var list = Json.ParseArray(reader.ReadToEnd());
                    if (list == null) return "";
                    string first = ""; string preferred = "";
                    foreach (var item in list)
                    {
                        var obj = item as Dictionary<string, object>;
                        if (obj == null) continue;
                        if (!string.Equals(Json.Str(obj, "type", ""), "page", StringComparison.OrdinalIgnoreCase)) continue;
                        var ws = Json.Str(obj, "webSocketDebuggerUrl", "");
                        if (ws.Length == 0) continue;
                        if (first.Length == 0) first = ws;
                        var url = Json.Str(obj, "url", "");
                        var title = Json.Str(obj, "title", "");
                        if (player == "spotify" && url.IndexOf("xpui.app.spotify.com", StringComparison.OrdinalIgnoreCase) >= 0) return ws;
                        if (player == "kugou" && (url.IndexOf("desktop-popup", StringComparison.OrdinalIgnoreCase) >= 0 || title.IndexOf("desktop", StringComparison.OrdinalIgnoreCase) >= 0)) preferred = ws;
                        if (player == "kuwo" && url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && url.IndexOf("netsong", StringComparison.OrdinalIgnoreCase) >= 0 && url.EndsWith("index.html", StringComparison.OrdinalIgnoreCase)) preferred = ws;
                        if (player == "coolradio" && url.IndexOf("cooltv.top", StringComparison.OrdinalIgnoreCase) >= 0 && (url.EndsWith("cooltv.top/", StringComparison.OrdinalIgnoreCase) || url.EndsWith("cooltv.top", StringComparison.OrdinalIgnoreCase))) preferred = ws;
                    }
                    if (preferred.Length > 0) return preferred;
                    // KuWo only accepts its netsong page; avoid clicking a random local file page.
                    if (player == "kuwo")
                    {
                        foreach (var item in list)
                        {
                            var obj = item as Dictionary<string, object>; if (obj == null) continue;
                            var url = Json.Str(obj, "url", "");
                            if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && url.IndexOf("netsong", StringComparison.OrdinalIgnoreCase) >= 0) return Json.Str(obj, "webSocketDebuggerUrl", "");
                        }
                        return "";
                    }
                    return first;
                }
            }
            catch { return ""; }
        }

        private string Evaluate(string wsUrl, string expression, int timeoutMs)
        {
            using (var ws = new ClientWebSocket())
            {
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
                try { ws.Options.Proxy = null; } catch { }
                using (var cts = new CancellationTokenSource(timeoutMs))
                {
                    ws.ConnectAsync(new Uri(wsUrl), cts.Token).GetAwaiter().GetResult();
                    var id = Interlocked.Increment(ref seq);
                    var request = "{\"id\":" + id + ",\"method\":\"Runtime.evaluate\",\"params\":{\"expression\":" + Json.Quote(expression) + ",\"returnByValue\":true,\"awaitPromise\":true,\"userGesture\":true,\"timeout\":4000}}";
                    var data = Encoding.UTF8.GetBytes(request);
                    ws.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Text, true, cts.Token).GetAwaiter().GetResult();
                    var buffer = new byte[64 * 1024];
                    using (var ms = new MemoryStream())
                    {
                        while (ws.State == WebSocketState.Open)
                        {
                            var result = ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token).GetAwaiter().GetResult();
                            if (result.MessageType == WebSocketMessageType.Close) break;
                            if (result.Count > 0) ms.Write(buffer, 0, result.Count);
                            if (!result.EndOfMessage) { if (ms.Length > 4 * 1024 * 1024) break; continue; }
                            var text = Encoding.UTF8.GetString(ms.ToArray());
                            ms.SetLength(0);
                            var root = Json.ParseObject(text);
                            if (root == null) continue;
                            if (Json.Long(root, "id", 0) != id) continue;
                            if (root.ContainsKey("error"))
                            {
                                var err = root["error"] as Dictionary<string, object>;
                                throw new Exception("CDP error: " + (err != null ? Json.Str(err, "message", "") : "unknown"));
                            }
                            var r1 = root.ContainsKey("result") ? root["result"] as Dictionary<string, object> : null;
                            var r2 = r1 != null && r1.ContainsKey("result") ? r1["result"] as Dictionary<string, object> : null;
                            if (r2 == null) { var ex = r1 != null ? r1["exceptionDetails"] : null; throw new Exception("evaluate failed: " + (ex != null ? Json.Serialize(ex) : "no result")); }
                            return Json.Str(r2, "value", "");
                        }
                    }
                }
            }
            return "";
        }

        private void Log(string message)
        {
            try { if (log != null) log(message ?? ""); } catch { }
        }
    }
}
