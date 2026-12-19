// shell/native/NetEaseTransport.cs
// Hook-side controls for NetEase Cloud Music (cloudmusicv3).
// PlayerCap opens NetEase's renderer CDP port (9222) for its hook; we reuse that same
// hook channel to click NetEase's own player bar and move its hidden progress range.
// No SMTC / Windows system media is involved. Other hook players without a CDP
// control surface stay read-only.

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
    internal sealed class NetEaseTransport
    {
        private const string InspectorBase = "http://127.0.0.1:9222";
        private readonly Action<string> log;
        private readonly object gate = new object();
        private int seq;

        public NetEaseTransport(Action<string> log = null) { this.log = log; }

        public bool TryControl(string action, double positionMs, bool currentlyPlaying, out string detail)
        {
            detail = "";
            var verb = (action ?? "").Trim().ToLowerInvariant();
            string expr;
            switch (verb)
            {
                case "seek":
                    var seconds = Math.Max(0, positionMs) / 1000.0;
                    expr = SeekExpression(seconds);
                    break;
                case "toggle":
                    expr = ClickExpression(".cmd-icon-play,.cmd-icon-pause");
                    break;
                case "play":
                    expr = ClickExpression(".cmd-icon-play");
                    break;
                case "pause":
                    expr = ClickExpression(".cmd-icon-pause");
                    break;
                case "next":
                    expr = ClickExpression(".cmd-icon-next");
                    break;
                case "prev":
                case "previous":
                    expr = ClickExpression(".cmd-icon-pre");
                    break;
                default:
                    return false;
            }
            lock (gate)
            {
                try
                {
                    var target = FindTarget();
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
                    Log("[netease] control " + verb + " -> " + (ok ? "ok" : detail));
                    return ok;
                }
                catch (Exception error)
                {
                    detail = error.Message;
                    Log("[netease] control " + verb + " failed: " + error.Message);
                    return false;
                }
            }
        }

        private static string ClickExpression(string selector)
        {
            return "(()=>{try{var w=document.querySelector('.default-bar-wrapper');if(!w)return JSON.stringify({ok:false,err:'no-player-bar'});" +
                "var ic=w.querySelector(" + Json.Quote(selector) + ");if(!ic)return JSON.stringify({ok:false,err:'no-control'});" +
                "var b=ic.closest('button');if(!b)return JSON.stringify({ok:false,err:'no-button'});" +
                "b.click();return JSON.stringify({ok:true});" +
                "}catch(e){return JSON.stringify({ok:false,err:String(e&&e.message||e)});}})()";
        }

        private static string SeekExpression(double seconds)
        {
            var sec = seconds.ToString("0.###", CultureInfo.InvariantCulture);
            return "(()=>{try{var s=document.querySelector('.slider-default input[type=range]');" +
                "if(!s)return JSON.stringify({ok:false,err:'no-progress-input'});" +
                "var max=parseFloat(s.max);if(!(max>0))return JSON.stringify({ok:false,err:'no-duration'});" +
                "var sec=Math.min(max,Math.max(0," + sec + "));" +
                "var set=Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set;" +
                "set.call(s,String(sec));s.dispatchEvent(new Event('input',{bubbles:true}));" +
                "s.dispatchEvent(new Event('change',{bubbles:true}));" +
                "return JSON.stringify({ok:true,value:s.value,max:max});" +
                "}catch(e){return JSON.stringify({ok:false,err:String(e&&e.message||e)});}})()";
        }

        private string FindTarget()
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(InspectorBase + "/json/list");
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
                    string first = "";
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
                        if (url.IndexOf("orpheus://", StringComparison.OrdinalIgnoreCase) >= 0
                            || url.IndexOf("app.html", StringComparison.OrdinalIgnoreCase) >= 0
                            || title.IndexOf("网易云", StringComparison.Ordinal) >= 0) return ws;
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
