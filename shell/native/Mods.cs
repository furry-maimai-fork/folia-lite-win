// shell/native/Mods.cs
// 模组：安装目录、启停、zip 导入、市场（镜像探测 / 缓存 / 下载校验 / 异步安装进度）。
// 对应 Android 2.3.5 的 ModStore.kt + ModMarketClient.kt + NativeBridge 的 installResults。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace FoliaLite.Native
{
    internal sealed class Mods
    {
        public const string MarketOrigin = "https://folium-compound.cielaniska.top";
        private const string MirrorOrigin = "https://folium-compound.vercel.app";

        private const int ProbeTimeoutMs = 6500;
        private const int ProbeBudgetMs = 8000;
        private const int MirrorGraceMs = 2000;
        private const int DownloadConnectTimeoutMs = 10000;
        private const int DownloadReadTimeoutMs = 30000;
        private const long MaxDownloadBytes = 64L * 1024 * 1024;
        private const long MaxExtractBytes = 256L * 1024 * 1024;
        private const int MaxExtractEntries = 20000;
        private const int MaxManifestBytes = 1024 * 1024;
        private const int ProgressIntervalMs = 120;
        private const int MaxModIdLength = 128;
        private const string UserAgent = "Folia-Lite-Win/1.2.2";

        private static readonly string[] OriginCandidates = { MarketOrigin, MirrorOrigin };

        private readonly string dataRoot;
        private readonly string root;
        private readonly string marketDir;
        private readonly string cacheDir;
        private readonly Settings settings;
        private readonly object settingsGate = new object();
        private readonly object originGate = new object();
        private readonly object progressGate = new object();
        private readonly object callbackGate = new object();
        private readonly List<string> discoveredOrigins = new List<string>();
        private readonly Dictionary<string, string> progress = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> callbacks = new Dictionary<string, string>(StringComparer.Ordinal);
        private string preferredOrigin = MarketOrigin;
        private long probeAt;

        public Mods(string root, Settings settings)
        {
            dataRoot = Path.GetFullPath(root ?? ".");
            this.root = Path.Combine(dataRoot, "mods");
            marketDir = Path.Combine(dataRoot, "mod-market");
            cacheDir = Path.Combine(dataRoot, "cache");
            this.settings = settings;
            Directory.CreateDirectory(this.root);
        }

        public string PathRoot => root;

        /// <summary>应用数据根目录（mods 的上一级）；市场缓存也放在它下面。</summary>
        public string DataRoot => dataRoot;

        private static string Failure(string code, string message)
        {
            return new JsonObjectBuilder().Bool("ok", false).Str("code", code ?? "").Str("error", message ?? "").ToString();
        }

        private static string RetryFailure(string message)
        {
            return new JsonObjectBuilder().Bool("ok", false).Str("error", message ?? "").Bool("retry", true).ToString();
        }

        // ---- 已装模组：列表 / 启停 / 删除 ----

        public bool IsEnabled(string id)
        {
            var key = id ?? "";
            lock (settingsGate)
            {
                var map = settings.Map("modEnabled");
                if (!map.TryGetValue(key, out var value) || value == null) return true;
                return value is bool flag ? flag : true;
            }
        }

        public void SetEnabled(string id, bool enabled)
        {
            var key = id ?? "";
            lock (settingsGate)
            {
                var map = new Dictionary<string, object>(settings.Map("modEnabled")) { [key] = enabled };
                settings.SetMap("modEnabled", map);
            }
        }

        public string List()
        {
            var array = new JsonArrayBuilder();
            string[] directories;
            try
            {
                if (!Directory.Exists(root)) return "[]";
                directories = Directory.GetDirectories(root);
            }
            catch { return "[]"; }
            foreach (var dir in directories)
            {
                var manifest = Path.Combine(dir, "mod.json");
                if (!File.Exists(manifest)) continue;
                try
                {
                    var json = Json.ParseObject(File.ReadAllText(manifest).TrimStart('\uFEFF'));
                    if (json == null) continue;
                    var id = Json.Str(json, "id", Path.GetFileName(dir));
                    var main = Json.Str(json, "main");
                    array.Raw(new JsonObjectBuilder()
                        .Str("dir", Path.GetFileName(dir))
                        .Str("id", id)
                        .Str("name", Json.Str(json, "name", Path.GetFileName(dir)))
                        .Str("version", Json.Str(json, "version"))
                        .Str("author", Json.Str(json, "author"))
                        .Str("description", Json.Str(json, "description"))
                        .Str("client", Json.Str(json, "client"))
                        .Str("main", main)
                        .Bool("hasMain", main.Length > 0)
                        .Bool("enabled", IsEnabled(id))
                        .ToString());
                }
                catch { /* 坏清单跳过 */ }
            }
            return array.ToString();
        }

        public bool Remove(string id)
        {
            string[] directories;
            try { directories = Directory.GetDirectories(root); } catch { return false; }
            foreach (var dir in directories)
            {
                var manifest = Path.Combine(dir, "mod.json");
                if (!File.Exists(manifest)) continue;
                try
                {
                    var json = Json.ParseObject(File.ReadAllText(manifest).TrimStart('\uFEFF'));
                    var current = Json.Str(json, "id", Path.GetFileName(dir));
                    if (current != id) continue;
                    Directory.Delete(dir, true);
                    return true;
                }
                catch { }
            }
            return false;
        }

        // ---- zip 导入（ModStore.importZip） ----

        /// <summary>
        /// 解压到临时目录，挑最浅的 mod.json，按 id 覆盖安装到 mods/ 下。
        /// 跳过 zip-slip / 绝对路径 / 盘符 / 非法文件名条目；id 必须是安全的单层目录名。
        /// 失败回 code（import_failed / zip_unreadable / manifest_missing / mod_json_no_id / extract_failed）。
        /// </summary>
        public string ImportZip(string zipFile)
        {
            var staging = Path.Combine(Path.GetTempPath(), "folia-mod-" + Guid.NewGuid().ToString("N"));
            try
            {
                if (string.IsNullOrWhiteSpace(zipFile) || !File.Exists(zipFile)) return Failure("zip_unreadable", "无法读取 zip");
                Directory.CreateDirectory(staging);
                var stagingRoot = TrimTrailingSeparators(Path.GetFullPath(staging));
                try
                {
                    using (var archive = ZipFile.OpenRead(zipFile))
                    {
                        var entryCount = 0;
                        long total = 0;
                        foreach (var entry in archive.Entries)
                        {
                            entryCount += 1;
                            if (entryCount > MaxExtractEntries) return Failure("extract_failed", "模组包文件过多");
                            var name = (entry.FullName ?? "").Replace('\\', '/');
                            if (!IsSafeZipEntryName(name)) continue;
                            var isDirectory = name.EndsWith("/", StringComparison.Ordinal);
                            var relative = isDirectory ? name.Substring(0, name.Length - 1) : name;
                            if (relative.Length == 0) continue;
                            var destination = Path.GetFullPath(Path.Combine(stagingRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
                            if (!IsSameOrInside(destination, stagingRoot)) continue;
                            if (isDirectory)
                            {
                                Directory.CreateDirectory(destination);
                                continue;
                            }
                            if (total + Math.Max(0, entry.Length) > MaxExtractBytes) return Failure("extract_failed", "模组包过大");
                            var parent = Path.GetDirectoryName(destination);
                            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                            using (var input = entry.Open())
                            using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
                            {
                                var buffer = new byte[16 * 1024];
                                int read;
                                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                                {
                                    total += read;
                                    if (total > MaxExtractBytes) return Failure("extract_failed", "模组包过大");
                                    output.Write(buffer, 0, read);
                                }
                            }
                        }
                    }
                }
                catch (InvalidDataException error)
                {
                    return Failure("zip_unreadable", string.IsNullOrEmpty(error.Message) ? "无法读取 zip" : "无法读取 zip：" + error.Message);
                }
                catch (NotSupportedException error)
                {
                    return Failure("zip_unreadable", string.IsNullOrEmpty(error.Message) ? "无法读取 zip" : "无法读取 zip：" + error.Message);
                }

                var manifest = FindManifest(stagingRoot);
                if (manifest == null) return Failure("manifest_missing", "mod.json 不存在");
                string text;
                try
                {
                    if (new FileInfo(manifest).Length > MaxManifestBytes) return Failure("manifest_missing", "mod.json 过大");
                    text = File.ReadAllText(manifest).TrimStart('\uFEFF');
                }
                catch { return Failure("manifest_missing", "无法读取 mod.json"); }
                var json = Json.ParseObject(text);
                if (json == null) return Failure("manifest_missing", "mod.json 无法解析");
                var source = Path.GetDirectoryName(manifest);
                var fallbackId = source == null ? "" : Path.GetFileName(source);
                var id = Json.Str(json, "id", fallbackId);
                if (string.IsNullOrWhiteSpace(id)) return Failure("mod_json_no_id", "mod.json 缺少 id");
                if (!IsSafeModId(id)) return Failure("mod_json_no_id", "mod.json 的 id 无效");
                Directory.CreateDirectory(root);
                var target = Path.Combine(root, id);
                if (!IsDirectChild(target, root)) return Failure("mod_json_no_id", "mod.json 的 id 无效");
                try
                {
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                    else if (File.Exists(target)) File.Delete(target);
                    CopyDirectory(source, target);
                }
                catch (Exception error)
                {
                    return Failure("extract_failed", string.IsNullOrEmpty(error.Message) ? "解压失败" : error.Message);
                }
                return new JsonObjectBuilder().Bool("ok", true).Str("id", id).ToString();
            }
            catch (Exception error)
            {
                return Failure("extract_failed", string.IsNullOrEmpty(error.Message) ? "解压失败" : error.Message);
            }
            finally
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
            }
        }

        private static string FindManifest(string stagingRoot)
        {
            string best = null;
            var bestDepth = int.MaxValue;
            foreach (var file in Directory.GetFiles(stagingRoot, "mod.json", SearchOption.AllDirectories))
            {
                var relative = file.Substring(stagingRoot.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var depth = 0;
                foreach (var ch in relative) if (ch == Path.DirectorySeparatorChar || ch == Path.AltDirectorySeparatorChar) depth += 1;
                if (depth < bestDepth || (depth == bestDepth && (best == null || string.CompareOrdinal(file, best) < 0)))
                {
                    best = file;
                    bestDepth = depth;
                }
            }
            return best;
        }

        private static void CopyDirectory(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var file in Directory.GetFiles(from))
            {
                // 不跟随链接/联接点，避免把模组目录外的文件带进来或绕圈。
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
            }
            foreach (var dir in Directory.GetDirectories(from))
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
            }
        }

        // ---- 路径 / 名称安全 ----

        internal static bool IsSafeModId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;
            if (id.Length > MaxModIdLength) return false;
            if (id == "." || id == "..") return false;
            if (id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            if (id.StartsWith(" ", StringComparison.Ordinal)) return false;
            if (id.EndsWith(" ", StringComparison.Ordinal) || id.EndsWith(".", StringComparison.Ordinal)) return false;
            return !IsReservedWindowsName(id);
        }

        private static bool IsReservedWindowsName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            var stem = name;
            var dot = stem.IndexOf('.');
            if (dot >= 0) stem = stem.Substring(0, dot);
            stem = stem.TrimEnd(' ').ToUpperInvariant();
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL") return true;
            if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && stem[3] >= '1' && stem[3] <= '9') return true;
            return false;
        }

        private static bool IsSafeZipEntryName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.IndexOf('\0') >= 0) return false;
            if (name.StartsWith("/", StringComparison.Ordinal)) return false;
            if (name.IndexOf(':') >= 0) return false;
            var trimmed = name.EndsWith("/", StringComparison.Ordinal) ? name.Substring(0, name.Length - 1) : name;
            if (trimmed.Length == 0) return false;
            var invalid = Path.GetInvalidFileNameChars();
            foreach (var segment in trimmed.Split('/'))
            {
                if (segment.Length == 0) return false;
                if (segment == "." || segment == "..") return false;
                if (segment.IndexOfAny(invalid) >= 0) return false;
                if (segment.EndsWith(" ", StringComparison.Ordinal) || segment.EndsWith(".", StringComparison.Ordinal)) return false;
                if (IsReservedWindowsName(segment)) return false;
            }
            return true;
        }

        internal static string TrimTrailingSeparators(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            var pathRoot = Path.GetPathRoot(path) ?? "";
            if (path.Length <= pathRoot.Length) return path;
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        internal static bool IsSameOrInside(string candidate, string directory)
        {
            string c, d;
            try
            {
                if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(directory)) return false;
                c = TrimTrailingSeparators(Path.GetFullPath(candidate));
                d = TrimTrailingSeparators(Path.GetFullPath(directory));
            }
            catch { return false; }
            if (string.Equals(c, d, StringComparison.OrdinalIgnoreCase)) return true;
            var prefix = d.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? d : d + Path.DirectorySeparatorChar;
            return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsDirectChild(string path, string parent)
        {
            try
            {
                var p = TrimTrailingSeparators(Path.GetFullPath(path));
                var dir = Path.GetDirectoryName(p);
                return dir != null && string.Equals(TrimTrailingSeparators(Path.GetFullPath(dir)), TrimTrailingSeparators(Path.GetFullPath(parent)), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        // ---- 市场：镜像探测 / 缓存（ModMarketClient） ----

        private static string CatalogCachePath(string dataRoot) => Path.Combine(dataRoot, "mod-market", "catalog.json");

        private static string LegacyCatalogCachePath(string dataRoot) => Path.Combine(dataRoot, "mod-market-catalog.json");

        private static string ReadTextOrEmpty(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : ""; } catch { return ""; }
        }

        private static void TryWriteText(string path, string text)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, text ?? "", new UTF8Encoding(false));
            }
            catch { /* 缓存写不进去不影响本次结果 */ }
        }

        private static bool ValidCatalog(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return false;
            var json = Json.ParseObject(body);
            var mods = Json.Arr(json, "mods");
            return mods != null && mods.Count > 0;
        }

        private void Discover(string origin)
        {
            lock (originGate)
            {
                foreach (var known in discoveredOrigins)
                {
                    if (string.Equals(known, origin, StringComparison.OrdinalIgnoreCase)) return;
                }
                discoveredOrigins.Add(origin);
            }
        }

        private void SetPreferredOrigin(string origin)
        {
            if (string.IsNullOrEmpty(origin)) return;
            lock (originGate) preferredOrigin = origin;
        }

        private string GetPreferredOrigin()
        {
            lock (originGate) return preferredOrigin;
        }

        private List<string> AllOrigins()
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            lock (originGate)
            {
                if (seen.Add(preferredOrigin)) list.Add(preferredOrigin);
                foreach (var origin in OriginCandidates) if (seen.Add(origin)) list.Add(origin);
                foreach (var origin in discoveredOrigins) if (seen.Add(origin)) list.Add(origin);
            }
            return list;
        }

        private static bool IsHttpsOrigin(string origin)
        {
            Uri uri;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out uri)) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
            if (string.IsNullOrEmpty(uri.Host)) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return false;
            return true;
        }

        /// <summary>目录里的 mirrors:[...] 只收 https 且长度合理的源，下一次探测一起试（不持久化）。</summary>
        private void OriginsFromCatalog(string body)
        {
            var json = Json.ParseObject(body);
            var mirrors = Json.Arr(json, "mirrors");
            if (mirrors == null) return;
            foreach (var item in mirrors)
            {
                var raw = (item as string ?? "").Trim().TrimEnd('/');
                if (!raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
                if (raw.Length >= 160) continue;
                if (!IsHttpsOrigin(raw)) continue;
                Discover(raw);
            }
        }

        private sealed class ProbeResult
        {
            public string Body;
            public string Origin;
            public long ElapsedMs;
        }

        private ProbeResult ProbeCatalog(string origin)
        {
            var watch = Stopwatch.StartNew();
            // 注意：LyricsHttp 不支持用 headers 传 Accept（.NET 把它列为受限标头），默认 */* 即可。
            var body = LyricsHttp.Get(origin + "/catalog.json", null, ProbeTimeoutMs);
            watch.Stop();
            return new ProbeResult { Body = body, Origin = origin, ElapsedMs = watch.ElapsedMilliseconds };
        }

        /// <summary>并发探所有站点，第一个拿到有效目录的胜出；全失败回 null（调用方回退缓存）。</summary>
        private ProbeResult FetchBestCatalog()
        {
            var origins = AllOrigins();
            if (origins.Count == 0) return null;
            var pending = new List<Task<ProbeResult>>(origins.Count);
            foreach (var origin in origins)
            {
                var target = origin;
                pending.Add(Task.Run(() => ProbeCatalog(target)));
            }
            var watch = Stopwatch.StartNew();
            ProbeResult fallback = null;
            long fallbackWaitUntil = 0;
            while (pending.Count > 0)
            {
                var remaining = ProbeBudgetMs - watch.ElapsedMilliseconds;
                if (fallback != null)
                {
                    var graceLeft = fallbackWaitUntil - watch.ElapsedMilliseconds;
                    if (graceLeft < remaining) remaining = graceLeft;
                }
                if (remaining <= 0) break;
                var timer = Task.Delay((int)Math.Min(int.MaxValue, remaining + 1));
                var waiters = new List<Task>(pending.Count + 1);
                foreach (var task in pending) waiters.Add(task);
                waiters.Add(timer);
                var finished = Task.WhenAny(waiters).GetAwaiter().GetResult();
                if (finished == timer) break;
                var probe = finished as Task<ProbeResult>;
                if (probe == null) break;
                pending.Remove(probe);
                ProbeResult answer = null;
                try { answer = probe.Result; } catch { answer = null; }
                if (answer == null || !ValidCatalog(answer.Body)) continue;
                if (string.Equals(answer.Origin, MarketOrigin, StringComparison.OrdinalIgnoreCase)) return AcceptCatalog(answer);
                // 镜像（Vercel）的目录可能很旧（当前只有 13 个模组，官方 124 个）；镜像先回时给官方一小段宽限，
                // 宽限内官方有效就优先官方，否则仍用先回的镜像。全失败仍回 null 走缓存。
                if (fallback == null)
                {
                    fallback = answer;
                    fallbackWaitUntil = watch.ElapsedMilliseconds + MirrorGraceMs;
                }
            }
            return fallback == null ? null : AcceptCatalog(fallback);
        }

        private ProbeResult AcceptCatalog(ProbeResult answer)
        {
            SetPreferredOrigin(answer.Origin);
            probeAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            OriginsFromCatalog(answer.Body);
            return answer;
        }

        /// <summary>拉目录：并发探测官方 + 备用镜像 + 目录公布的 mirrors；失败回退磁盘缓存。</summary>
        public string Catalog()
        {
            var cache = CatalogCachePath(dataRoot);
            var cached = ReadTextOrEmpty(cache);
            if (cached.Length == 0) cached = ReadTextOrEmpty(LegacyCatalogCachePath(dataRoot));
            ProbeResult best = null;
            try { best = FetchBestCatalog(); } catch { best = null; }
            var body = best != null ? (best.Body ?? "") : cached;
            if (best != null && body.Length > 0 && body != cached) TryWriteText(cache, body);
            var builder = new JsonObjectBuilder().Bool("ok", body.Length > 0).Str("body", body ?? "");
            if (best != null)
            {
                builder.Str("origin", best.Origin)
                    .Bool("mirror", !string.Equals(best.Origin, MarketOrigin, StringComparison.OrdinalIgnoreCase))
                    .Num("probeMs", best.ElapsedMs);
            }
            else if (body.Length == 0)
            {
                builder.Str("error", "市场读取失败");
            }
            return builder.ToString();
        }

        /// <summary>后台拉取市场目录；结果与错误走 consumeCallback(callbackId)，对应前端 fetchModMarketCatalogAsync。</summary>
        public void CatalogAsync(string callbackId)
        {
            Task.Run(() =>
            {
                string result;
                try { result = Catalog(); }
                catch (Exception error)
                {
                    result = new JsonObjectBuilder().Bool("ok", false).Str("body", "")
                        .Str("error", string.IsNullOrEmpty(error.Message) ? "市场读取失败" : error.Message).ToString();
                }
                StoreCallback(callbackId, result);
            });
        }

        /// <summary>不访问网络，只读缓存（给同步 prompt 桥用）。</summary>
        public string CachedCatalog()
        {
            var body = ReadTextOrEmpty(CatalogCachePath(dataRoot));
            if (body.Length == 0) body = ReadTextOrEmpty(LegacyCatalogCachePath(dataRoot));
            var builder = new JsonObjectBuilder().Bool("ok", body.Length > 0).Str("body", body);
            if (body.Length == 0) builder.Str("error", "市场正在加载，请稍后重试");
            return builder.ToString();
        }

        public void Prefetch()
        {
            Task.Run(() => { try { Catalog(); } catch { } });
        }

        // ---- URL 白名单 ----

        private static bool IsCleanUrlPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path[0] != '/') return false;
            if (!IsPlainPath(path)) return false;
            // .NET 的 Uri 会把字面 ../ 规范化掉，但不会解码 %2e%2e / %5c；解码后再查一次，挡住编码穿越。
            try
            {
                var decoded = Uri.UnescapeDataString(path);
                if (decoded != path && !IsPlainPath(decoded)) return false;
            }
            catch { return false; }
            return true;
        }

        private static bool IsPlainPath(string path)
        {
            if (path.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
            if (path.IndexOf('\\') >= 0) return false;
            foreach (var ch in path) if (ch < 0x20 || ch == 0x7f) return false;
            return true;
        }

        /// <summary>相对路径（/downloads/...）或已知市场域名下的 https 绝对地址 → 站点内路径；否则 null。</summary>
        private string ResolvePath(string url)
        {
            var text = (url ?? "").Trim();
            if (text.StartsWith("/", StringComparison.Ordinal)) return IsCleanUrlPath(text) ? text : null;
            Uri uri;
            if (!Uri.TryCreate(text, UriKind.Absolute, out uri)) return null;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return null;
            if (string.IsNullOrEmpty(uri.Host)) return null;
            var knownHost = false;
            foreach (var origin in AllOrigins())
            {
                Uri known;
                if (Uri.TryCreate(origin, UriKind.Absolute, out known) && string.Equals(known.Host, uri.Host, StringComparison.OrdinalIgnoreCase))
                {
                    knownHost = true;
                    break;
                }
            }
            if (!knownHost) return null;
            var path = uri.AbsolutePath;
            return IsCleanUrlPath(path) ? path : null;
        }

        private string ResolveReadmePath(string url)
        {
            var text = (url ?? "").Trim();
            if (text.StartsWith("/readmes/", StringComparison.Ordinal)) return IsCleanUrlPath(text) ? text : null;
            if (!text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
            var path = ResolvePath(text);
            if (path == null || !path.StartsWith("/readmes/", StringComparison.Ordinal)) return null;
            return path;
        }

        private string OriginForAbsolute(string url)
        {
            Uri uri;
            if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out uri)) return null;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return null;
            if (string.IsNullOrEmpty(uri.Host)) return null;
            foreach (var origin in AllOrigins())
            {
                Uri known;
                if (Uri.TryCreate(origin, UriKind.Absolute, out known) && string.Equals(known.Host, uri.Host, StringComparison.OrdinalIgnoreCase))
                    return origin.TrimEnd('/');
            }
            return null;
        }

        // ---- readme ----

        public string Readme(string url)
        {
            var path = ResolveReadmePath(url);
            if (path == null)
                return new JsonObjectBuilder().Bool("ok", false).Str("body", "").Str("error", "invalid-readme").ToString();
            var cacheFile = Path.Combine(marketDir, "readme-" + JavaStringHash(GetPreferredOrigin() + path) + ".md");
            var cached = ReadTextOrEmpty(cacheFile);
            string fetchedBody = null;
            foreach (var origin in AllOrigins())
            {
                var fetched = LyricsHttp.Get(origin + path, null, ProbeTimeoutMs);
                if (!string.IsNullOrWhiteSpace(fetched))
                {
                    fetchedBody = fetched;
                    SetPreferredOrigin(origin);
                    break;
                }
            }
            var result = fetchedBody ?? cached;
            if (result.Length > 0 && result != cached) TryWriteText(cacheFile, result);
            return new JsonObjectBuilder().Bool("ok", result.Length > 0).Str("body", result).ToString();
        }

        private static int JavaStringHash(string value)
        {
            unchecked
            {
                var hash = 0;
                foreach (var ch in value ?? "") hash = 31 * hash + ch;
                return hash;
            }
        }

        // ---- 下载 / 校验 / 安装 ----

        private sealed class DownloadOutcome
        {
            public string Result;
            public bool Ok;
            public bool Retry;
            public bool DigestMismatch;
            public string Error;
            public long Received;
            public long Total;
        }

        private static HttpWebRequest CreateDownloadRequest(string url)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "GET";
            request.Timeout = DownloadConnectTimeoutMs;
            request.ReadWriteTimeout = DownloadReadTimeoutMs;
            request.AllowAutoRedirect = true;
            // 模组站与更新站一样走直连：部分用户的系统代理（IE/HttpWebRequest 默认读取）会卡住大文件流，
            // 导致官方源下载到一半失败并错误地回退到旧镜像（HTTP 404）。
            request.Proxy = null;
            request.UserAgent = UserAgent;
            request.Accept = "*/*";
            request.Headers["Accept-Encoding"] = "identity";
            request.AutomaticDecompression = DecompressionMethods.None;
            return request;
        }

        private static string Sha256Hex(string file)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(file))
            {
                var hash = sha.ComputeHash(stream);
                var builder = new StringBuilder(hash.Length * 2);
                foreach (var b in hash) builder.Append(b.ToString("x2"));
                return builder.ToString();
            }
        }

        private static bool IsSha256Hex(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length != 64) return false;
            foreach (var ch in value)
            {
                if ((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')) continue;
                return false;
            }
            return true;
        }

        private static void TryDeleteFile(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
        }

        private static string BuildProgress(string phase, long received, long total, string origin, string error)
        {
            var builder = new JsonObjectBuilder().Str("phase", phase ?? "");
            if (phase == "download" || phase == "verify" || phase == "install" || phase == "done")
            {
                builder.Num("received", received);
                if (total > 0) builder.Num("total", total);
            }
            if (!string.IsNullOrEmpty(origin)) builder.Str("origin", origin);
            if (error != null) builder.Str("error", error);
            return builder.ToString();
        }

        private static void Report(Action<string> onProgress, string phase, long received = 0, long total = 0, string origin = "", string error = null)
        {
            if (onProgress == null) return;
            try { onProgress(BuildProgress(phase, received, total, origin, error)); } catch { }
        }

        /// <summary>从一个站点下载到临时文件、边下边报进度、校验 SHA-256，再 ImportZip。失败带 retry 标记决定是否换镜像。</summary>
        private DownloadOutcome DownloadFrom(string origin, string path, string targetSha, Action<string> onProgress)
        {
            var outcome = new DownloadOutcome { Result = RetryFailure("下载失败"), Retry = true, Error = "下载失败" };
            var temp = Path.Combine(cacheDir, "market-" + DateTime.UtcNow.Ticks + "-" + Guid.NewGuid().ToString("N") + ".zip");
            HttpWebResponse response = null;
            try
            {
                Directory.CreateDirectory(cacheDir);
                var request = CreateDownloadRequest(origin + path);
                response = (HttpWebResponse)request.GetResponse();
                var status = (int)response.StatusCode;
                if (status < 200 || status > 299) throw new InvalidOperationException("下载失败：HTTP " + status);
                if (response.ContentLength > MaxDownloadBytes) throw new InvalidOperationException("模组包过大");
                var total = response.ContentLength > 0 ? response.ContentLength : 0L;
                long received = 0;
                Report(onProgress, "download", 0, total, origin);
                var watch = Stopwatch.StartNew();
                long lastReport = 0;
                using (var input = response.GetResponseStream())
                using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 16 * 1024))
                {
                    if (input == null) throw new IOException("下载失败");
                    var buffer = new byte[16 * 1024];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        received += read;
                        if (received > MaxDownloadBytes) throw new InvalidOperationException("模组包过大");
                        output.Write(buffer, 0, read);
                        if (watch.ElapsedMilliseconds - lastReport >= ProgressIntervalMs)
                        {
                            lastReport = watch.ElapsedMilliseconds;
                            Report(onProgress, "download", received, total, origin);
                        }
                    }
                }
                try { response.Close(); } catch { }
                response = null;
                if (total <= 0) total = received;
                outcome.Received = received;
                outcome.Total = total;
                Report(onProgress, "download", received, total, origin);
                Report(onProgress, "verify", received, total, origin);
                var actual = Sha256Hex(temp);
                if (!string.Equals(actual, targetSha, StringComparison.Ordinal))
                {
                    outcome.Error = "SHA-256 校验失败";
                    outcome.Result = RetryFailure(outcome.Error);
                    outcome.Retry = true;
                    outcome.DigestMismatch = true;
                    return outcome;
                }
                Report(onProgress, "install", received, total, origin);
                var result = ImportZip(temp);
                var parsed = Json.ParseObject(result);
                outcome.Result = result;
                outcome.Ok = parsed != null && Json.Flag(parsed, "ok");
                outcome.Retry = false;
                outcome.Error = outcome.Ok ? "" : Json.Str(parsed, "error", "安装失败");
                return outcome;
            }
            catch (WebException error)
            {
                var message = "";
                var http = error.Response as HttpWebResponse;
                if (http != null)
                {
                    try { message = "下载失败：HTTP " + (int)http.StatusCode; } catch { }
                    try { http.Close(); } catch { }
                }
                if (message.Length == 0) message = string.IsNullOrEmpty(error.Message) ? "下载失败" : error.Message;
                outcome.Error = message;
                outcome.Result = RetryFailure(message);
                outcome.Retry = true;
                return outcome;
            }
            catch (Exception error)
            {
                var message = string.IsNullOrEmpty(error.Message) ? "下载失败" : error.Message;
                outcome.Error = message;
                outcome.Result = RetryFailure(message);
                outcome.Retry = true;
                return outcome;
            }
            finally
            {
                try { if (response != null) response.Close(); } catch { }
                TryDeleteFile(temp);
            }
        }

        private static string InstallFailure(Action<string> onProgress, string message)
        {
            Report(onProgress, "error", 0, 0, "", message);
            return new JsonObjectBuilder().Bool("ok", false).Str("error", message).ToString();
        }

        private string InstallAt(string url, string sha256, Action<string> onProgress)
        {
            var path = ResolvePath(url);
            if (path == null || !path.StartsWith("/downloads/", StringComparison.Ordinal))
                return InstallFailure(onProgress, "下载地址不在市场域名内");
            var target = (sha256 ?? "").Trim().ToLowerInvariant();
            if (!IsSha256Hex(target)) return InstallFailure(onProgress, "市场校验值无效");
            var absoluteOrigin = OriginForAbsolute(url);
            var origins = new List<string>();
            if (absoluteOrigin != null) origins.Add(absoluteOrigin);
            foreach (var origin in AllOrigins())
            {
                if (!origins.Contains(origin, StringComparer.OrdinalIgnoreCase)) origins.Add(origin);
            }
            var lastError = "下载失败";
            var lastErrorOrigin = "";
            var lastOrigin = "";
            var digestMismatch = false;
            foreach (var origin in origins)
            {
                lastOrigin = origin;
                var outcome = DownloadFrom(origin, path, target, onProgress);
                if (outcome.Ok)
                {
                    SetPreferredOrigin(origin);
                    Report(onProgress, "done", outcome.Received, outcome.Total, origin);
                    return outcome.Result;
                }
                if (outcome.DigestMismatch) digestMismatch = true;
                if (!string.IsNullOrEmpty(outcome.Error))
                {
                    // 官方源的真实错误（超时/断开等）不要被之后旧镜像的 HTTP 404 盖掉。
                    var notFound = outcome.Error.IndexOf("HTTP 404", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!notFound || lastErrorOrigin.Length == 0)
                    {
                        lastError = outcome.Error;
                        lastErrorOrigin = origin;
                    }
                }
                if (!outcome.Retry)
                {
                    Report(onProgress, "error", outcome.Received, outcome.Total, origin, lastError);
                    return outcome.Result;
                }
            }
            // 换镜像时后续站点的 404 / 网络错误不应盖掉已经拿到明确 SHA-256 校验失败的事实。
            if (digestMismatch) lastError = "SHA-256 校验失败";
            Report(onProgress, "error", 0, 0, lastErrorOrigin.Length > 0 ? lastErrorOrigin : lastOrigin, lastError);
            return new JsonObjectBuilder().Bool("ok", false).Str("error", lastError).ToString();
        }

        /// <summary>同步安装（旧桥 / installMarketMod(url, sha256) 用）。</summary>
        public string Install(string url, string sha256)
        {
            try { return InstallAt(url, sha256, null); }
            catch (Exception error)
            {
                return new JsonObjectBuilder().Bool("ok", false).Str("error", string.IsNullOrEmpty(error.Message) ? "安装失败" : error.Message).ToString();
            }
        }

        /// <summary>同步安装并回报进度 JSON（{phase,received,total,origin,error}）。</summary>
        public string Install(string url, string sha256, Action<string> onProgress)
        {
            try { return InstallAt(url, sha256, onProgress); }
            catch (Exception error)
            {
                var message = string.IsNullOrEmpty(error.Message) ? "安装失败" : error.Message;
                Report(onProgress, "error", 0, 0, "", message);
                return new JsonObjectBuilder().Bool("ok", false).Str("error", message).ToString();
            }
        }

        /// <summary>同步安装，把进度与最终结果都放进 callbackId 对应的消费队列（给接受 3 参 installMarketMod(url,sha256,callbackId) 的桥用）。</summary>
        public string InstallWithCallback(string url, string sha256, string callbackId)
        {
            string result;
            try
            {
                result = InstallAt(url, sha256, json => UpdateProgress(callbackId, json));
            }
            catch (Exception error)
            {
                var message = string.IsNullOrEmpty(error.Message) ? "安装失败" : error.Message;
                UpdateProgress(callbackId, BuildProgress("error", 0, 0, "", message));
                result = new JsonObjectBuilder().Bool("ok", false).Str("error", message).ToString();
            }
            StoreCallback(callbackId, result);
            return result;
        }

        /// <summary>后台安装；结果放 consumeCallback(callbackId)，进度放 InstallStatus(callbackId)。</summary>
        public void InstallAsync(string url, string sha256, string callbackId)
        {
            Task.Run(() =>
            {
                string result;
                try
                {
                    result = InstallAt(url, sha256, json => UpdateProgress(callbackId, json));
                }
                catch (Exception error)
                {
                    var message = string.IsNullOrEmpty(error.Message) ? "安装失败" : error.Message;
                    UpdateProgress(callbackId, BuildProgress("error", 0, 0, "", message));
                    result = new JsonObjectBuilder().Bool("ok", false).Str("error", message).ToString();
                }
                StoreCallback(callbackId, result);
            });
        }

        private void UpdateProgress(string callbackId, string json)
        {
            if (string.IsNullOrEmpty(callbackId) || json == null) return;
            lock (progressGate) progress[callbackId] = json;
        }

        /// <summary>对应桥的 modMarketInstallStatus(id)：最近一条进度 JSON，没有回空串。</summary>
        public string InstallStatus(string callbackId)
        {
            if (string.IsNullOrEmpty(callbackId)) return "";
            lock (progressGate) return progress.TryGetValue(callbackId, out var value) ? value : "";
        }

        /// <summary>对应桥的 consumeCallback(id)：取走并移除安装结果，空串表示还没好。</summary>
        public string ConsumeCallback(string callbackId)
        {
            if (string.IsNullOrEmpty(callbackId)) return "";
            string value;
            lock (callbackGate)
            {
                if (!callbacks.TryGetValue(callbackId, out value)) return "";
                callbacks.Remove(callbackId);
            }
            // 与 ModMarketClient.progressOf 一样保留最后一条进度（特别是 done/error），方便消费结果后再读一次。
            return value ?? "";
        }

        /// <summary>给其它回调（例如 pickModZip）复用的结果队列；正常走 postEval 的流程不需要。</summary>
        public void StoreCallback(string callbackId, string json)
        {
            if (string.IsNullOrEmpty(callbackId)) return;
            lock (callbackGate) callbacks[callbackId] = json ?? "";
        }

        // ---- 目录 ----

        public void OpenFolder()
        {
            try { Process.Start(new ProcessStartInfo { FileName = root, UseShellExecute = true }); } catch { }
        }
    }
}
