// shell/native/SodaTransport.cs
// 汽水音乐（SodaMusic）内部控制的受控通道。
//
// 背景：PlayerCap 4.0.11 只读，没有播放控制/跳转接口；而汽水音乐自己的 SMTC
// TryChangePlaybackPositionAsync 存在 bug：暂停时（或部分播放状态）跳转会回到 0 秒并恢复播放。
// PlayerCap 为了读汽水歌词，已经给汽水主进程开了 Node inspector（127.0.0.1:9229）；
// 本类复用同一个 inspector：在主进程 executeJavaScript 到 rendererMain，经它自己的
// window.transportPort 向 player 服务发 method.invoke。
//   - seek：player.seekSeconds(seconds, false)
//   - play：player.resume({audio_over_status:'hotkey_play'})
//   - pause：player.suspend({audio_over_status:'hotkey_pause'})
//   - next：queue.playNext(9, {audio_over_status:'hotkey_next'})
//   - prev：queue.playPrevious(10, {audio_over_status:'hotkey_previous'})
// 只支持汽水音乐；调用失败时由上层回退到 SMTC。其它播放器仍使用 SMTC。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;

namespace FoliaLite.Native
{
    internal sealed class SodaTransport
    {
        private const string InspectorBase = "http://127.0.0.1:9229";
        private readonly Action<string> log;
        private readonly object gate = new object();
        private int seq;

        public SodaTransport(Action<string> log = null) { this.log = log; }

        public bool TryControl(string action, double positionMs, bool currentlyPlaying, out string detail)
        {
            detail = "";
            string method; string args; string serviceId = "player";
            switch ((action ?? "").Trim().ToLowerInvariant())
            {
                case "seek":
                    method = "seekSeconds";
                    var seconds = Math.Max(0, positionMs) / 1000.0;
                    args = "[" + seconds.ToString("0.###", CultureInfo.InvariantCulture) + ",false]";
                    break;
                case "play":
                    method = "resume";
                    args = "[{\"audio_over_status\":\"hotkey_play\"}]";
                    break;
                case "pause":
                    method = "suspend";
                    args = "[{\"audio_over_status\":\"hotkey_pause\"}]";
                    break;
                case "toggle":
                    if (currentlyPlaying) { method = "suspend"; args = "[{\"audio_over_status\":\"hotkey_pause\"}]"; }
                    else { method = "resume"; args = "[{\"audio_over_status\":\"hotkey_play\"}]"; }
                    break;
                case "next":
                    serviceId = "queue"; method = "playNext";
                    args = "[9,{\"audio_over_status\":\"hotkey_next\"}]";
                    break;
                case "prev":
                case "previous":
                    serviceId = "queue"; method = "playPrevious";
                    args = "[10,{\"audio_over_status\":\"hotkey_previous\"}]";
                    break;
                default:
                    return false;
            }
            lock (gate)
            {
                try
                {
                    var target = FindTarget();
                    if (target.Length == 0) { detail = "no-inspector-target"; return false; }
                    var payload = BuildPayload(serviceId, method, args);
                    var expr = BuildMainExpression(payload);
                    var value = Evaluate(target, expr, 9000);
                    var outer = value != null ? Json.ParseObject(value) : null;
                    var result = outer != null && outer.ContainsKey("result") ? outer["result"] as Dictionary<string, object> : null;
                    if (result == null) { detail = value ?? "empty"; return false; }
                    var ok = Json.Flag(result, "ok", false);
                    detail = ok ? (Json.Str(result, "ret", "") is string s && s.Length > 0 ? s : "ok") : Json.Str(result, "err", "failed");
                    Log("[soda] control " + action + " -> " + (ok ? "ok" : detail));
                    return ok;
                }
                catch (Exception error)
                {
                    detail = error.Message;
                    Log("[soda] control " + action + " failed: " + error.Message);
                    return false;
                }
            }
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
                        var url = Json.Str(obj, "webSocketDebuggerUrl", "");
                        if (url.Length == 0) continue;
                        if (first.Length == 0) first = url;
                        if (string.Equals(Json.Str(obj, "type", ""), "node", StringComparison.OrdinalIgnoreCase)) return url;
                    }
                    return first;
                }
            }
            catch { return ""; }
        }

        private static string BuildPayload(string serviceId, string method, string argsJson)
        {
            // 在 rendererMain 里运行：照 PlayerCap 的做法抓 transportPort 的 MessagePort，
            // 然后经 sendTransport 向 player 服务发 method.invoke，等 method.return。
            return "(function(){return new Promise(function(resolve){" +
                "try{var proto=MessagePort.prototype;var orig=proto.postMessage;var port=null;" +
                "proto.postMessage=function(){port=this;return orig.apply(this,arguments);};" +
                "try{window.transportPort.sendTransport({__sodaCap:1});}catch(e){}" +
                "proto.postMessage=orig;" +
                "if(!port){resolve({ok:false,err:'no-port'});return;}" +
                "var reqId='foliactl-'+Math.random().toString(36).slice(2)+Date.now();" +
                "var done=false;" +
                "var onMsg=function(e){var d=e.data;if(!d||d.type!=='method.return'||d.requestId!==reqId)return;" +
                "done=true;port.removeEventListener('message',onMsg);" +
                "var r=d.return||{};resolve({ok:r.type==='success',ret:r.type||'',err:r.error||''});};" +
                "port.addEventListener('message',onMsg);" +
                "try{window.transportPort.sendTransport({type:'method.invoke',fromWorkerId:'rendererMain',toServiceId:" + Json.Quote(serviceId) + ",methodName:" + Json.Quote(method) + ",requestId:reqId,arguments:" + argsJson + ",callbacks:{}});}" +
                "catch(e){port.removeEventListener('message',onMsg);resolve({ok:false,err:'send:'+String(e&&e.message||e)});}" +
                "setTimeout(function(){if(!done){port.removeEventListener('message',onMsg);resolve({ok:false,err:'timeout'});}},4000);" +
                "}catch(e){resolve({ok:false,err:'ex:'+String(e&&e.message||e)});}" +
                "});})()";
        }

        private static string BuildMainExpression(string payload)
        {
            var q = Json.Quote(payload);
            return "(async()=>{" +
                "const {webContents}=require('electron');" +
                "const all=webContents.getAllWebContents();let t=null;" +
                "for(const wc of all){try{const u=wc.getURL()||'';if(u.indexOf('main.html')>=0){t=wc;break;}}catch(e){}}" +
                "if(!t)return JSON.stringify({ok:false,err:'no-main-window'});" +
                "try{const r=await t.executeJavaScript(" + q + ",true);return JSON.stringify({ok:true,result:r});}" +
                "catch(e){return JSON.stringify({ok:false,err:'exec:'+String(e&&e.message||e)});}" +
                "})()";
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
                    var request = "{\"id\":" + id + ",\"method\":\"Runtime.evaluate\",\"params\":{\"expression\":" + Json.Quote(expression) + ",\"includeCommandLineAPI\":true,\"returnByValue\":true,\"awaitPromise\":true,\"timeout\":8000}}";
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
                            var rid = Json.Long(root, "id", 0);
                            if (rid != id) continue;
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
