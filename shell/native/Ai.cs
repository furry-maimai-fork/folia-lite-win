// shell/native/Ai.cs
// AI 歌词主题：OpenAI 兼容的 /chat/completions，对齐 Folia-Lite 2.3.5 的 AiClient.kt。
// 设置存在 Settings 的 ai 字段里（baseUrl / apiKey / model）。
//
// 2.3.5 相比旧版 Windows 实现补齐了这些行为（均保持原有 SettingsJson / Save / Generate 签名）：
//  - 默认 baseUrl=https://api.openai.com/v1，model=gpt-4o-mini；留空 apiKey 不清掉已存 Key；
//  - 请求带 max_tokens=8192（主题 JSON 很长，兼容服务默认输出预算可能不够）；
//  - 只发一条 user 消息（2.3.5 前端的 prompt 自带完整主题格式要求，与 Android 一致）；
//  - baseUrl 已经以 /chat/completions 结尾时不再重复拼接；
//  - 兼容 content 字符串/数组、reasoning_content、choice.text、Responses API（output[].content[].output_text）；
//  - 去掉 ``` 代码围栏；错误里带 HTTP 状态码 + 响应正文前 300 字；
//  - 连接/读取超时 10 分钟（与 Android readTimeout=600s 对齐；2.3.5 前端按剩余播放时长算超时）。
//  - 返回值始终是 {"ok":bool,"content":"...","error":"...","cached":bool}（cached 恒为 false，
//    Windows 只有单个 WebView，不需要 Android 多 WebView 的请求去重）。

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;

namespace FoliaLite.Native
{
    internal sealed class Ai
    {
        private const string DefaultBaseUrl = "https://api.openai.com/v1";
        private const string DefaultModel = "gpt-4o-mini";
        // Android: connectTimeout=30s, readTimeout=600s。HttpWebRequest 没有独立 connect 超时，
        // 这里统一放宽到 10 分钟；前端自己的计时器负责让用户不必干等。
        private const int TimeoutMs = 600000;

        private readonly Settings settings;

        public Ai(Settings settings) { this.settings = settings; }

        public string SettingsJson()
        {
            var map = MapOf(settings.Map("ai"));
            var key = Json.Str(map, "apiKey");
            return new JsonObjectBuilder()
                .Str("baseUrl", ConfiguredBaseUrl(map))
                .Str("model", ConfiguredModel(map))
                .Bool("hasKey", key.Trim().Length > 0)
                .Str("apiKey", key)
                .ToString();
        }

        private static Dictionary<string, object> MapOf(IDictionary<string, object> map) =>
            map as Dictionary<string, object> ?? new Dictionary<string, object>(map);

        private static string ConfiguredBaseUrl(Dictionary<string, object> map)
        {
            var value = Json.Str(map, "baseUrl").Trim();
            return value.Length > 0 ? value : DefaultBaseUrl;
        }

        private static string ConfiguredModel(Dictionary<string, object> map)
        {
            var value = Json.Str(map, "model").Trim();
            return value.Length > 0 ? value : DefaultModel;
        }

        /// <summary>
        /// 保存 AI 设置（与 AiClient.saveSettings 一致）：baseUrl/model 留空用默认值；
        /// apiKey 留空表示沿用已存的 Key（2.3.5 设置弹窗文案：「留空就接着用已存的 Key」）。
        /// </summary>
        public void Save(string baseUrl, string apiKey, string model)
        {
            var map = new Dictionary<string, object>(settings.Map("ai"));
            var url = (baseUrl ?? "").Trim();
            map["baseUrl"] = url.Length > 0 ? url : DefaultBaseUrl;
            var key = (apiKey ?? "").Trim();
            if (key.Length > 0) map["apiKey"] = key;
            var modelName = (model ?? "").Trim();
            map["model"] = modelName.Length > 0 ? modelName : DefaultModel;
            settings.SetMap("ai", map);
        }

        /// <summary>同步请求 AI；返回 {"ok":...,"content":...,"error":...} JSON，永不抛异常。</summary>
        public string Generate(string prompt)
        {
            var map = MapOf(settings.Map("ai"));
            var baseUrl = ConfiguredBaseUrl(map);
            var key = Json.Str(map, "apiKey").Trim();
            var model = ConfiguredModel(map);
            if (key.Length == 0) return Fail("请先在 AI 设置里填写 API Key");
            try
            {
                var body = new JsonObjectBuilder()
                    .Str("model", model)
                    .Num("temperature", 0.7)
                    .Num("max_tokens", 8192)
                    .Raw("messages", new JsonArrayBuilder()
                        .Raw(new JsonObjectBuilder().Str("role", "user").Str("content", prompt ?? "").ToString())
                        .ToString())
                    .ToString();
                var request = (HttpWebRequest)WebRequest.Create(Endpoint(baseUrl));
                request.Method = "POST";
                request.ContentType = "application/json";
                request.Accept = "application/json";
                request.UserAgent = "Folia-Lite-Win";
                request.Headers["Authorization"] = "Bearer " + key;
                request.Timeout = TimeoutMs;
                request.ReadWriteTimeout = TimeoutMs;
                request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                try { request.ServicePoint.Expect100Continue = false; } catch { }
                var bytes = Encoding.UTF8.GetBytes(body);
                request.ContentLength = bytes.Length;
                using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    return ParseResult(reader.ReadToEnd());
                }
            }
            catch (WebException error)
            {
                var response = error.Response as HttpWebResponse;
                if (response != null)
                {
                    try
                    {
                        using (response)
                        using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                        {
                            var text = reader.ReadToEnd();
                            return Fail("HTTP " + (int)response.StatusCode + ": " + Truncate(text, 300));
                        }
                    }
                    catch { }
                }
                return Fail(error.Message);
            }
            catch (Exception error)
            {
                return Fail(error.Message);
            }
        }

        private static string Endpoint(string baseUrl)
        {
            var value = (baseUrl ?? "").Trim().TrimEnd('/');
            if (value.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return value;
            return value + "/chat/completions";
        }

        private static string ParseResult(string text)
        {
            var json = Json.ParseObject(text);
            if (json == null) return Fail("AI 返回格式错误");
            var choices = Json.Arr(json, "choices");
            var first = choices != null && choices.Count > 0 ? choices[0] as Dictionary<string, object> : null;
            var message = first != null && first.TryGetValue("message", out var messageValue) ? messageValue as Dictionary<string, object> : null;
            var content = "";
            if (message != null && message.TryGetValue("content", out var contentValue)) content = ExtractText(contentValue);
            if (string.IsNullOrWhiteSpace(content) && message != null && message.TryGetValue("reasoning_content", out var reasoningValue))
            {
                content = ExtractText(reasoningValue);
            }
            if (string.IsNullOrWhiteSpace(content) && first != null) content = Json.Str(first, "text");
            if (string.IsNullOrWhiteSpace(content)) content = ExtractResponsesText(json);
            if (string.IsNullOrWhiteSpace(content))
            {
                var finish = first != null ? Json.Str(first, "finish_reason") : "";
                return Fail("AI 返回为空（" + finish + "）");
            }
            return new JsonObjectBuilder()
                .Bool("ok", true)
                .Str("content", StripFence(content))
                .Str("error", "")
                .Bool("cached", false)
                .ToString();
        }

        /// <summary>message.content 可能是字符串，也可能是 [{type:"text",text:"..."}] 数组。</summary>
        private static string ExtractText(object value)
        {
            if (value is string text) return text;
            var parts = value as List<object>;
            if (parts == null) return "";
            var builder = new StringBuilder();
            foreach (var item in parts)
            {
                var part = item as Dictionary<string, object>;
                if (part == null) continue;
                var textPart = Json.Str(part, "text");
                if (string.IsNullOrWhiteSpace(textPart)) continue;
                if (builder.Length > 0) builder.Append('\n');
                builder.Append(textPart);
            }
            return builder.ToString().Trim();
        }

        /// <summary>Responses API 兜底：output[].content[].{type:"output_text", text}。</summary>
        private static string ExtractResponsesText(Dictionary<string, object> json)
        {
            var output = Json.Arr(json, "output");
            if (output == null) return "";
            var parts = new List<string>();
            foreach (var item in output)
            {
                var entry = item as Dictionary<string, object>;
                if (entry == null) continue;
                var blocks = Json.Arr(entry, "content");
                if (blocks == null) continue;
                foreach (var raw in blocks)
                {
                    var block = raw as Dictionary<string, object>;
                    if (block == null) continue;
                    if (Json.Str(block, "type") != "output_text") continue;
                    var text = Json.Str(block, "text");
                    if (text.Length > 0) parts.Add(text);
                }
            }
            return string.Join("\n", parts);
        }

        private static string StripFence(string value)
        {
            var trimmed = (value ?? "").Trim();
            if (!trimmed.StartsWith("```", StringComparison.Ordinal)) return trimmed;
            if (trimmed.StartsWith("```json", StringComparison.Ordinal)) trimmed = trimmed.Substring("```json".Length);
            else if (trimmed.StartsWith("```JSON", StringComparison.Ordinal)) trimmed = trimmed.Substring("```JSON".Length);
            else trimmed = trimmed.Substring(3);
            if (trimmed.EndsWith("```", StringComparison.Ordinal)) trimmed = trimmed.Substring(0, trimmed.Length - 3);
            return trimmed.Trim();
        }

        private static string Truncate(string value, int max)
        {
            var text = value ?? "";
            return text.Length <= max ? text : text.Substring(0, max);
        }

        private static string Fail(string message)
        {
            return new JsonObjectBuilder()
                .Bool("ok", false)
                .Str("content", "")
                .Str("error", string.IsNullOrEmpty(message) ? "AI 请求失败" : message)
                .Bool("cached", false)
                .ToString();
        }
    }
}
