// shell/native/AiCloud.cs
// 2.3.5 AI 主题云缓存客户端，移植自 Folia-Lite 的 AiCloudCache.kt。
//
// 只走服务端公开接口（/api/ai-cache/*），地址默认 https://api.folia-ce.cn，
// 不需要 SYNC_TOKEN，也不带 Authorization。键与原版客户端一致：
//   md5("v1\ntheme\n\n<歌名>\n<歌手>")（歌名/歌手各自 Trim；歌名为空则没有可查的键）
//
// 两条纪律：
//  1. 缓存永不阻塞功能：网络错、超时、形状不对都按「云端没有」处理，前端照常生成。
//  2. 拉回来的东西一律当不可信输入：形状不对就当没命中。
//
// 与 Android 版的差异（Windows 没有 Context / SharedPreferences）：
//  - 预取缓存是 appData 下的 ai-cloud-prefetch.json（最多 40 条，旧的先淘汰）；
//  - 没有悬浮窗/锁屏 WebView，所以 prefetch 只负责写缓存，是否把命中推给页面由调用方决定；
//  - 网络完全不可达（一个 HTTP 响应都没收到）时 lookup 返回 {"status":"unavailable"}，
//    服务端有响应但没命中返回 {"status":"miss"}（原版实现两者都落到 miss；前端对二者处理相同）。
//
// HTTP：GET  /api/ai-cache/{kind}/{key}              kind = theme | stage
//       POST /api/ai-cache/resolve                  {"kind":"stage","songTitle":"..."}
//       GET  /api/ai-cache/songs?limit=1            ping
//       PUT  /api/ai-cache/theme/{key}              {"payload":{...},"songTitle":"..."}
// 请求头：Accept: application/json；User-Agent: Folia-Lite-Win[/<version>]；有 body 时 Content-Type: application/json; charset=utf-8。
//
// 线程：同步核心 LookupNow/PingNow/UploadNow 可在任意线程调用；Lookup/Ping/Upload/Prefetch* 都丢到线程池，
//       不阻塞调用线程，回调在线程池线程上触发（调用方的 postEval 必须自己切回 UI 线程）。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace FoliaLite.Native
{
    internal sealed class AiCloud
    {
        public const string DefaultBaseUrl = "https://api.folia-ce.cn";
        private const string CacheSchema = "v1";
        private const string ThemeKind = "theme";
        private const string StageKind = "stage";
        private const int ConnectTimeoutMs = 6000;
        private const int ReadTimeoutMs = 8000;
        // HttpWebRequest 只有一个覆盖整个请求的 Timeout；取 connect+read 近似原版两段超时。
        private const int RequestTimeoutMs = ConnectTimeoutMs + ReadTimeoutMs;
        private const int PingTimeoutMs = 7000;
        // 一个词要能当证据至少得这么长（压平后）；单字在几乎每首歌里都能撞上。
        private const int MinEvidenceLength = 2;
        // 同一批最多回几条，够界面挑就行。
        private const int MaxMatches = 5;
        // 预取缓存只保留最近的一小批，避免文件无限增长。
        private const int MaxCachedEntries = 40;
        private const string CacheFileName = "ai-cloud-prefetch.json";
        private const string MissJson = "{\"status\":\"miss\"}";
        private const string UnavailableJson = "{\"status\":\"unavailable\"}";
        private const string PingFailJson = "{\"ok\":false,\"status\":0,\"ms\":0}";

        private static readonly Regex KeyPattern = new Regex("^[a-f0-9]{32}$", RegexOptions.Compiled);

        /*
         * 不构成证据的词：代词、助词、连词、程度副词 —— 任何一首歌里都有，
         * 靠它们「匹配上」等于没匹配。全是压平后（去空白、转小写）的形式。
         */
        private static readonly HashSet<string> NonEvidence = new HashSet<string>(StringComparer.Ordinal)
        {
            "我", "你", "他", "她", "它", "我们", "你们", "他们", "自己",
            "的", "了", "着", "过", "吗", "呢", "吧", "啊", "呀", "哦",
            "把", "被", "和", "与", "跟", "就", "都", "也", "还", "又", "再",
            "在", "是", "有", "没", "不", "很", "太", "最", "更", "会", "能",
            "这", "那", "这个", "那个", "什么", "怎么", "为什么", "一个", "一些",
            "the", "a", "an", "and", "or", "of", "to", "in", "on", "is", "are",
            "my", "me", "you", "it", "that", "this",
        };

        private readonly Settings settings;
        private readonly string dataDir;
        private readonly string cacheFile;
        private readonly string baseUrl;
        private readonly string userAgent;
        private readonly object cacheLock = new object();
        private List<CacheEntry> cache;
        private bool cacheLoaded;

        /// <summary>
        /// settings: 现有 Settings（提供 aiCloudBaseUrl 覆盖等配置，可为 null）；
        /// dataDir: 程序数据目录（如 appData）；为空时退回 settings.aiCloudDataDir 或 %APPDATA%\Folia-Lite-Win；
        /// baseUrl: 云端地址覆盖，默认读 FOLIA_AI_CLOUD_BASE_URL 环境变量 / settings.aiCloudBaseUrl / DefaultBaseUrl；
        /// userAgent: 建议传 "Folia-Lite-Win/" + AppVersion。
        /// </summary>
        public AiCloud(Settings settings, string dataDir = null, string baseUrl = null, string userAgent = null)
        {
            this.settings = settings;
            var root = dataDir;
            if (string.IsNullOrWhiteSpace(root) && settings != null) root = settings.Str("aiCloudDataDir");
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Folia-Lite-Win");
            }
            this.dataDir = root;
            try { Directory.CreateDirectory(this.dataDir); } catch { }
            cacheFile = Path.Combine(this.dataDir, CacheFileName);
            var url = baseUrl;
            if (string.IsNullOrWhiteSpace(url)) url = Environment.GetEnvironmentVariable("FOLIA_AI_CLOUD_BASE_URL");
            if (string.IsNullOrWhiteSpace(url) && settings != null) url = settings.Str("aiCloudBaseUrl");
            if (string.IsNullOrWhiteSpace(url)) url = DefaultBaseUrl;
            this.baseUrl = url.Trim().TrimEnd('/');
            this.userAgent = string.IsNullOrWhiteSpace(userAgent) ? "Folia-Lite-Win" : userAgent.Trim();
        }

        public string CachePath => cacheFile;
        public string BaseUrl => baseUrl;
        public string UserAgent => userAgent;

        // ---- 键 / 证据判断（与 Android 版同算法，供测试） ----

        public static string Md5Hex(string value)
        {
            using (var md5 = MD5.Create())
            {
                var bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(value ?? ""));
                var builder = new StringBuilder(32);
                foreach (var item in bytes) builder.Append(item.ToString("x2", CultureInfo.InvariantCulture));
                return builder.ToString();
            }
        }

        /// <summary>主题在云端的那把键；歌名歌手都空时返回空串（那就没有可查的东西）。</summary>
        public static string ThemeKey(string songTitle, string songArtist)
        {
            var title = (songTitle ?? "").Trim();
            if (title.Length == 0) return "";
            var artist = (songArtist ?? "").Trim();
            return Md5Hex(CacheSchema + "\n" + ThemeKind + "\n\n" + title + "\n" + artist);
        }

        /// <summary>压平：去掉所有空白并转小写 —— LRC 里多一个空格不该判成「不是同一个词」。</summary>
        public static string Flatten(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var builder = new StringBuilder(value.Length);
            foreach (var ch in value)
            {
                if (!char.IsWhiteSpace(ch)) builder.Append(char.ToLowerInvariant(ch));
            }
            return builder.ToString();
        }

        /// <summary>
        /// 一条候选算不算「就是这首歌」：它标的高亮词，在手上这段歌词里全都找得到。
        /// 单字和虚词不算证据；一个能当证据的词都没有时不算匹配（没有凭据）。
        /// </summary>
        public static bool MatchesLyric(IList<string> words, string lyricText)
        {
            var haystack = Flatten(lyricText);
            if (haystack.Length == 0) return false;
            var evidence = new List<string>();
            if (words != null)
            {
                foreach (var word in words)
                {
                    var flat = Flatten(word);
                    if (flat.Length < MinEvidenceLength || NonEvidence.Contains(flat)) continue;
                    if (!evidence.Contains(flat)) evidence.Add(flat);
                }
            }
            if (evidence.Count == 0) return false;
            foreach (var word in evidence)
            {
                if (haystack.IndexOf(word, StringComparison.Ordinal) < 0) return false;
            }
            return true;
        }

        // ---- 预取缓存（appData/ai-cloud-prefetch.json） ----

        private sealed class CacheEntry
        {
            public string Key = "";
            public string Payload = "";
        }

        private List<CacheEntry> EnsureCacheLocked()
        {
            if (cacheLoaded) return cache;
            cache = new List<CacheEntry>();
            cacheLoaded = true;
            try
            {
                if (File.Exists(cacheFile))
                {
                    var parsed = Json.ParseObject(File.ReadAllText(cacheFile, Encoding.UTF8));
                    if (parsed != null)
                    {
                        foreach (var pair in parsed)
                        {
                            var payload = pair.Value as string;
                            if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(payload)) continue;
                            cache.Add(new CacheEntry { Key = pair.Key, Payload = payload });
                        }
                    }
                }
            }
            catch
            {
                cache = new List<CacheEntry>();
            }
            while (cache.Count > MaxCachedEntries) cache.RemoveAt(0);
            return cache;
        }

        private void SaveCacheLocked()
        {
            try
            {
                var map = new Dictionary<string, object>();
                foreach (var entry in cache) map[entry.Key] = entry.Payload;
                Directory.CreateDirectory(dataDir);
                var temp = cacheFile + ".tmp";
                File.WriteAllText(temp, Json.Serialize(map), new UTF8Encoding(false));
                File.Copy(temp, cacheFile, true);
                try { File.Delete(temp); } catch { }
            }
            catch { /* 缓存写失败不影响功能 */ }
        }

        private string CachedPayloadByKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            lock (cacheLock)
            {
                var list = EnsureCacheLocked();
                for (var index = 0; index < list.Count; index += 1)
                {
                    if (string.Equals(list[index].Key, key, StringComparison.Ordinal)) return list[index].Payload;
                }
                return null;
            }
        }

        /// <summary>已预取的精确键主题（没有则空串）。</summary>
        public string CachedPayload(string songTitle, string songArtist) => CachedPayloadByKey(ThemeKey(songTitle, songArtist)) ?? "";

        private void StorePrefetched(string key, string payload)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(payload)) return;
            lock (cacheLock)
            {
                var list = EnsureCacheLocked();
                var existing = -1;
                for (var index = 0; index < list.Count; index += 1)
                {
                    if (string.Equals(list[index].Key, key, StringComparison.Ordinal)) { existing = index; break; }
                }
                if (existing >= 0) list[existing].Payload = payload;
                else list.Add(new CacheEntry { Key = key, Payload = payload });
                while (list.Count > MaxCachedEntries) list.RemoveAt(0);
                SaveCacheLocked();
            }
        }

        public int CacheCount
        {
            get { lock (cacheLock) return EnsureCacheLocked().Count; }
        }

        public void ClearCache()
        {
            lock (cacheLock)
            {
                cache = new List<CacheEntry>();
                cacheLoaded = true;
                try { if (File.Exists(cacheFile)) File.Delete(cacheFile); } catch { }
            }
        }

        // ---- HTTP 基础 ----

        private sealed class HttpReply
        {
            public bool Responded;
            public int Status;
            public string Body = "";
        }

        private sealed class LookupEntry
        {
            public string Key = "";
            public string Payload = "";
            public string Kind = "";
        }

        private sealed class Candidate
        {
            public string Key = "";
            public List<string> Words = new List<string>();
        }

        private static string ReadBody(HttpWebResponse response)
        {
            using (var stream = response.GetResponseStream())
            {
                if (stream == null) return "";
                using (var reader = new StreamReader(stream, Encoding.UTF8)) return reader.ReadToEnd();
            }
        }

        private HttpReply Send(string path, string method, string body, int timeoutMs)
        {
            var reply = new HttpReply();
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(baseUrl + "/" + (path ?? "").TrimStart('/'));
                // 系统代理可能只放行小请求却卡住/超时 API（云缓存的延迟测试会显示“连不上”）；与更新器一样直连。
                request.Proxy = null;
                request.Method = method ?? "GET";
                request.Accept = "application/json";
                request.UserAgent = userAgent;
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = ReadTimeoutMs;
                request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                request.AllowAutoRedirect = true;
                if (body != null)
                {
                    var bytes = Encoding.UTF8.GetBytes(body);
                    request.ContentType = "application/json; charset=utf-8";
                    request.ContentLength = bytes.Length;
                    using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
                }
                try
                {
                    using (var response = (HttpWebResponse)request.GetResponse())
                    {
                        reply.Responded = true;
                        reply.Status = (int)response.StatusCode;
                        reply.Body = ReadBody(response);
                    }
                }
                catch (WebException error)
                {
                    var response = error.Response as HttpWebResponse;
                    if (response != null)
                    {
                        using (response)
                        {
                            reply.Responded = true;
                            reply.Status = (int)response.StatusCode;
                            try { reply.Body = ReadBody(response); } catch { }
                        }
                    }
                }
            }
            catch { }
            return reply;
        }

        private Dictionary<string, object> ReadObject(string path, string method, string body, int timeoutMs, ref bool anyResponse)
        {
            var reply = Send(path, method, body, timeoutMs);
            if (reply.Responded) anyResponse = true;
            if (!reply.Responded || reply.Status < 200 || reply.Status > 299) return null;
            return Json.ParseObject(reply.Body);
        }

        private static string PayloadJsonString(object payload)
        {
            if (payload == null) return null;
            if (payload is string text) return text;
            if (payload is Dictionary<string, object> || payload is List<object>) return Json.Serialize(payload);
            return Convert.ToString(payload, CultureInfo.InvariantCulture);
        }

        /// <summary>`theme` 就是整份主题；`stage` 的主题挂在 `payload.theme` 上。</summary>
        private static string ThemeOf(string kind, string payloadJson)
        {
            if (payloadJson == null) return null;
            if (kind != StageKind) return payloadJson;
            var root = Json.ParseObject(payloadJson);
            if (root == null) return null;
            var theme = root.TryGetValue("theme", out var value) ? value as Dictionary<string, object> : null;
            return theme == null ? null : Json.Serialize(theme);
        }

        /// <summary>按 (kind, key) 取一条，返回主题那份 JSON（stage 条目取 payload.theme）。</summary>
        private string FetchTheme(string kind, string key, ref bool anyResponse)
        {
            if (string.IsNullOrEmpty(key)) return null;
            var data = ReadObject("api/ai-cache/" + kind + "/" + Uri.EscapeDataString(key), "GET", null, RequestTimeoutMs, ref anyResponse);
            if (data == null || !Json.Flag(data, "hit")) return null;
            var entry = data.TryGetValue("entry", out var entryValue) ? entryValue as Dictionary<string, object> : null;
            if (entry == null) return null;
            if (!entry.TryGetValue("payload", out var payloadValue) || payloadValue == null) return null;
            return ThemeOf(kind, PayloadJsonString(payloadValue));
        }

        /// <summary>按歌名要一批候选：[key 与它标的高亮词]。</summary>
        private List<Candidate> ResolveCandidates(string kind, string songTitle, ref bool anyResponse)
        {
            var result = new List<Candidate>();
            var title = (songTitle ?? "").Trim();
            if (title.Length == 0) return result;
            var body = new JsonObjectBuilder().Str("kind", kind).Str("songTitle", title).ToString();
            var data = ReadObject("api/ai-cache/resolve", "POST", body, RequestTimeoutMs, ref anyResponse);
            if (data == null) return result;
            var candidates = Json.Arr(data, "candidates");
            if (candidates == null) return result;
            foreach (var item in candidates)
            {
                var candidate = item as Dictionary<string, object>;
                if (candidate == null) continue;
                var key = Json.Str(candidate, "key");
                if (!KeyPattern.IsMatch(key)) continue;
                var entry = new Candidate { Key = key };
                var listed = Json.Arr(candidate, "words");
                if (listed != null)
                {
                    foreach (var wordValue in listed)
                    {
                        if (wordValue == null) continue;
                        var word = Convert.ToString(wordValue, CultureInfo.InvariantCulture);
                        if (word == null) continue;
                        word = word.Trim();
                        if (word.Length > 0 && !entry.Words.Contains(word)) entry.Words.Add(word);
                    }
                }
                result.Add(entry);
            }
            return result;
        }

        // ---- 高亮词 / 命中校验 ----

        private static void ReadWords(Dictionary<string, object> container, List<string> words)
        {
            if (container == null) return;
            if (!container.TryGetValue("wordColors", out var value)) return;
            var array = value as List<object>;
            if (array == null) return;
            foreach (var item in array)
            {
                var entry = item as Dictionary<string, object>;
                if (entry == null) continue;
                var word = Json.Str(entry, "word").Trim();
                if (word.Length > 0 && !words.Contains(word)) words.Add(word);
            }
        }

        /// <summary>取一份 payload 里 AI 标的高亮词（两种形状都收：整份主题 / payload.theme）。</summary>
        internal static List<string> HighlightWordsOf(string payloadJson)
        {
            var words = new List<string>();
            var root = Json.ParseObject(payloadJson);
            if (root == null) return words;
            var theme = root.TryGetValue("theme", out var themeValue) ? themeValue as Dictionary<string, object> : null;
            if (theme == null) theme = root;
            ReadWords(theme, words);
            if (theme.TryGetValue("light", out var lightValue) && lightValue is Dictionary<string, object> light) ReadWords(light, words);
            if (theme.TryGetValue("dark", out var darkValue) && darkValue is Dictionary<string, object> dark) ReadWords(dark, words);
            return words;
        }

        /// <summary>有歌词时，「命中」那一档也要过高亮词这一关；没歌词就没得判，照旧放行。</summary>
        internal static bool PassesWordsCheck(string payloadJson, string lyricText)
        {
            if (string.IsNullOrWhiteSpace(lyricText)) return true;
            var words = HighlightWordsOf(payloadJson);
            if (words.Count == 0) return true;
            return MatchesLyric(words, lyricText);
        }

        // ---- 结果 JSON（与 bridge.ts 的 LiteCloudLookupResult / LiteCloudPing 对齐） ----

        private static string ExactHitJson(string key, string payload)
        {
            var entry = new JsonObjectBuilder().Str("key", key).Str("payload", payload).ToString();
            return new JsonObjectBuilder()
                .Str("status", "hit")
                .Str("matched", "exact")
                .Str("key", key)
                .Str("payload", payload)
                .Num("candidates", 1)
                .Raw("entries", new JsonArrayBuilder().Raw(entry).ToString())
                .ToString();
        }

        private static string WordsHitJson(string key, string payload, List<LookupEntry> entries)
        {
            var array = new JsonArrayBuilder();
            foreach (var entry in entries)
            {
                array.Raw(new JsonObjectBuilder()
                    .Str("key", entry.Key)
                    .Str("payload", entry.Payload)
                    .Str("kind", entry.Kind)
                    .ToString());
            }
            return new JsonObjectBuilder()
                .Str("status", "hit")
                .Str("matched", "words")
                .Str("key", key)
                .Str("payload", payload)
                .Num("candidates", entries.Count)
                .Raw("entries", array.ToString())
                .ToString();
        }

        // ---- 查询 ----

        /// <summary>
        /// 查一首歌的云缓存，结果是给 JS 的 JSON：
        ///  - {"status":"hit","matched":"exact"|"words","key":...,"payload":...,"candidates":N,"entries":[...]}
        ///  - {"status":"miss"} 云端有响应但没有命中
        ///  - {"status":"unavailable"} 没网 / 一个 HTTP 响应都没收到，前端照常生成
        /// 同步阻塞版本，调用方自己放到后台线程（或直接用 Lookup 回调版）。
        /// </summary>
        public string LookupNow(string songTitle, string songArtist, string lyricText)
        {
            var key = ThemeKey(songTitle, songArtist);
            if (key.Length == 0) return MissJson;

            // 原生后台已经预取过：WebView 醒来后直接命中，不再等网络。
            var cached = CachedPayloadByKey(key);
            if (cached != null) return ExactHitJson(key, cached);

            var anyResponse = false;

            // 一、精确键（只有 theme 是这么算的）。
            var exact = FetchTheme(ThemeKind, key, ref anyResponse);
            if (exact != null && PassesWordsCheck(exact, lyricText))
            {
                StorePrefetched(key, exact);
                return ExactHitJson(key, exact);
            }
            if (!anyResponse) return UnavailableJson;

            // 二、按歌名兜底。stage 是要查的：线上绝大多数条目都存在这个 kind 下。
            // 多条候选同时匹配时一次全带回去，由前端挑，原生不替它决定。
            var entries = new List<LookupEntry>();
            foreach (var kind in new[] { StageKind, ThemeKind })
            {
                if (entries.Count >= MaxMatches) break;
                var candidates = ResolveCandidates(kind, songTitle, ref anyResponse);
                if (!anyResponse) return UnavailableJson;
                foreach (var candidate in candidates)
                {
                    if (entries.Count >= MaxMatches) break;
                    if (!MatchesLyric(candidate.Words, lyricText)) continue;
                    var payload = FetchTheme(kind, candidate.Key, ref anyResponse);
                    if (payload == null) continue;
                    entries.Add(new LookupEntry { Key = candidate.Key, Payload = payload, Kind = kind });
                }
            }
            if (entries.Count == 0) return MissJson;
            return WordsHitJson(entries[0].Key, entries[0].Payload, entries);
        }

        /// <summary>
        /// 查一首歌的云缓存（非阻塞）。查完在当前线程池线程上调用 postResult(callbackId, 结果 JSON)。
        /// 任何异常都回 {"status":"unavailable"}，保证前端一定收到一次回调。
        /// </summary>
        public void Lookup(string songTitle, string songArtist, string lyricText, string callbackId, Action<string, string> postResult)
        {
            Task.Run(() =>
            {
                string result;
                try { result = LookupNow(songTitle, songArtist, lyricText); }
                catch { result = UnavailableJson; }
                InvokeResult(postResult, callbackId, result);
            });
        }

        // ---- ping ----

        /// <summary>
        /// 探一次云端：往返毫秒 + HTTP 状态。面板上那个「延迟检测」就是它。
        /// 只量真正发生网络往返的那一段（GetResponse 拿到响应头为止）。
        /// </summary>
        public string PingNow()
        {
            var watch = Stopwatch.StartNew();
            var status = 0;
            var responded = false;
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(baseUrl + "/api/ai-cache/songs?limit=1");
                request.Proxy = null;
                request.Method = "GET";
                request.Accept = "application/json";
                request.UserAgent = userAgent;
                request.Timeout = PingTimeoutMs;
                request.ReadWriteTimeout = ReadTimeoutMs;
                request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                try
                {
                    using (var response = (HttpWebResponse)request.GetResponse())
                    {
                        responded = true;
                        status = (int)response.StatusCode;
                    }
                }
                catch (WebException error)
                {
                    var response = error.Response as HttpWebResponse;
                    if (response != null)
                    {
                        using (response)
                        {
                            responded = true;
                            status = (int)response.StatusCode;
                        }
                    }
                }
            }
            catch { }
            watch.Stop();
            return new JsonObjectBuilder()
                .Bool("ok", responded && status >= 200 && status <= 299)
                .Num("status", status)
                .Num("ms", watch.ElapsedMilliseconds)
                .ToString();
        }

        /// <summary>探一次云端（非阻塞）；回调 postResult(callbackId, {"ok","status","ms"})。</summary>
        public void Ping(string callbackId, Action<string, string> postResult)
        {
            Task.Run(() =>
            {
                string result;
                try { result = PingNow(); }
                catch { result = PingFailJson; }
                InvokeResult(postResult, callbackId, result);
            });
        }

        private static void InvokeResult(Action<string, string> postResult, string callbackId, string result)
        {
            if (postResult == null) return;
            try { postResult(callbackId ?? "", result ?? ""); } catch { }
        }

        // ---- 上传 ----

        /// <summary>
        /// 把刚生成的主题推到云端。带 songTitle 是为了 /stage 能按歌名搜到；
        /// 不带 lyricHash：带了服务端就会拿平台上的歌词重算并比对，格式一有出入就 400 拒收，
        /// 而这里的目标只是「别人也能拿到这份答案」。不带即按未验证放行。
        /// 同步版本，返回是否成功；网络错误/形状不对都返回 false（不抛）。
        /// </summary>
        public bool UploadNow(string songTitle, string songArtist, string payloadJson)
        {
            var key = ThemeKey(songTitle, songArtist);
            if (key.Length == 0) return false;
            var payload = Json.ParseObject(payloadJson);
            if (payload == null || payload.Count == 0) return false;
            var body = new JsonObjectBuilder()
                .Raw("payload", Json.Serialize(payload))
                .Str("songTitle", (songTitle ?? "").Trim())
                .ToString();
            var anyResponse = false;
            var data = ReadObject("api/ai-cache/" + ThemeKind + "/" + key, "PUT", body, RequestTimeoutMs, ref anyResponse);
            return data != null && Json.Flag(data, "ok");
        }

        /// <summary>生成成功后把这份主题推到云端（非阻塞，失败静默）。</summary>
        public void Upload(string songTitle, string songArtist, string payloadJson)
        {
            Task.Run(() =>
            {
                try { UploadNow(songTitle, songArtist, payloadJson); } catch { }
            });
        }

        // ---- 预取（可选接线） ----

        /// <summary>
        /// 歌曲一换就按精确键预取，不依赖歌词/WebView。命中后写入预取缓存；
        /// 若提供 onHit，会在线程池线程上收到主题 payload（调用方负责确认还是当前歌曲再推给页面）。
        /// 已有缓存或歌名为空时直接返回，不联网。
        /// </summary>
        public void PrefetchExact(string songTitle, string songArtist, Action<string> onHit = null)
        {
            var key = ThemeKey(songTitle, songArtist);
            if (key.Length == 0 || CachedPayloadByKey(key) != null) return;
            Task.Run(() =>
            {
                try
                {
                    var anyResponse = false;
                    var payload = FetchTheme(ThemeKind, key, ref anyResponse);
                    if (payload == null) return;
                    StorePrefetched(key, payload);
                    if (onHit != null) { try { onHit(payload); } catch { } }
                }
                catch { }
            });
        }

        /// <summary>
        /// 歌词就绪时按 lookup 规则（精确或高亮词）预取；命中（任意 matched）就写入精确键缓存。
        /// 只缓存命中的主题，避免把「按歌词词命中」的候选当成确定结果；缓存后页面 lookup 直接 exact 命中。
        /// </summary>
        public void Prefetch(string songTitle, string songArtist, string lyricText, Action<string> onHit = null)
        {
            var key = ThemeKey(songTitle, songArtist);
            if (key.Length == 0 || CachedPayloadByKey(key) != null) return;
            Task.Run(() =>
            {
                try
                {
                    var result = LookupNow(songTitle, songArtist, lyricText);
                    var json = Json.ParseObject(result);
                    if (json == null || Json.Str(json, "status") != "hit") return;
                    var payload = Json.Str(json, "payload");
                    if (string.IsNullOrWhiteSpace(payload)) return;
                    StorePrefetched(key, payload);
                    if (onHit != null) { try { onHit(payload); } catch { } }
                }
                catch { }
            });
        }
    }
}
