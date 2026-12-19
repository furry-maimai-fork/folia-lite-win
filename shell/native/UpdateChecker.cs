// shell/native/UpdateChecker.cs
// Windows 更新检查，移植自 Folia-Lite 的 UpdateChecker.kt 并做了平台适配。
//
// 为什么不是直接照搬 Android 的 GitHub Releases 检查：
//  - Android 版默认查 BuildConfig.UPDATE_REPO 的 latest release 并优先挑 .apk 资源；
//    Windows 用户拿到 APK 毫无意义，弹「有新版本」再让人下载 APK 是错误引导。
//  - 默认读本仓库 GitHub Releases API 的列表（含预发布公测版，不依赖 latest 排除预发布）；
//    下载地址指向本仓库 Releases 的 Windows 安装包。
//
// 可用环境变量或 settings.json 覆盖清单：
//   FOLIA_UPDATE_MANIFEST_URL=https://example.com/folia-lite-win-update.json
//   settings.json: { "updateManifestUrl": "https://..." }
// 清单最小形状（notes/body/changelog 任一、version/tag_name 任一都认）：
//   { "version": "0.3.0", "url": "https://.../Folia-Lite-Win-0.3.0.zip", "notes": "..." }
// 也容忍 GitHub release JSON：优先选 assets 里名字含 win 的 .zip/.exe/.msi/.7z，
// 只有 .apk 资源时视为没有 Windows 更新，不提示。任何情况下都拒绝 .apk 链接。
//
// 只做检查，不自动下载安装；下载按钮由前端打开页面/链接。
// 注意：2.3.5 前端更新弹窗的下载按钮调的是 bridge.openDownloadPage()，不是 state.updateUrl；
// Windows 壳需要自己实现 openDownloadPage（或让 About 的下载页指向 Windows 发布页），
// 否则会回落到 dl.folia-ce.cn 的 Android 下载页。
//
// 状态字段（给 NativeBridge.state() / StateJson 用）：
//   Checking, Available, LatestVersion, Url, Notes, Error（另有 CurrentVersion / ManifestUrl / Configured）。
// 5 分钟内不重复检查；force=true 绕过节流；检查进行中再次 Check 返回 false。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace FoliaLite.Native
{
    internal sealed class UpdateChecker
    {
        public const string ManifestEnv = "FOLIA_UPDATE_MANIFEST_URL";
        public const string ManifestSetting = "updateManifestUrl";
        public const string ProjectUrl = "https://github.com/furry-maimai-fork/folia-lite-win";
        public const string ReleasesUrl = ProjectUrl + "/releases";
        // GitHub /releases 列表：包含预发布（公测版），比 /releases/latest 和 raw.githubusercontent 更可靠。
        public const string DefaultManifestUrl = "https://api.github.com/repos/furry-maimai-fork/folia-lite-win/releases?per_page=10";
        // 备用静态清单：GitHub API 被限流/不可达时再从 jsDelivr 读 main/update.json。
        public const string StaticManifestUrl = "https://fastly.jsdelivr.net/gh/furry-maimai-fork/folia-lite-win@main/update.json";
        private static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(5);
        private const int TimeoutMs = 12000;
        private static readonly Regex VersionDigits = new Regex("\\d+", RegexOptions.Compiled);

        private readonly Settings settings;
        private readonly string currentVersion;
        private readonly object gate = new object();
        private volatile bool checking;
        private volatile string latestVersion = "";
        private volatile string updateUrl = "";
        private volatile string updateNotes = "";
        private volatile string error = "";
        private long checkedAtTicks;

        public UpdateChecker(Settings settings, string currentVersion)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            this.settings = settings;
            this.currentVersion = (currentVersion ?? "").Trim();
        }

        public string CurrentVersion => currentVersion;
        public bool Checking => checking;
        public string LatestVersion => latestVersion;
        public string Url => updateUrl;
        public string Notes => updateNotes;
        public string Error => error;

        /// <summary>当前配置的 Windows 更新清单地址（环境变量 > settings.updateManifestUrl > 仓库默认 manifest）。</summary>
        public string ManifestUrl
        {
            get
            {
                var value = Environment.GetEnvironmentVariable(ManifestEnv);
                if (string.IsNullOrWhiteSpace(value)) value = settings.Str(ManifestSetting);
                if (string.IsNullOrWhiteSpace(value)) value = DefaultManifestUrl;
                return (value ?? "").Trim();
            }
        }

        /// <summary>是否有可用的 Windows 更新清单（默认已启用）。</summary>
        public bool Configured => ManifestUrl.Length > 0;

        /// <summary>
        /// 是否有可提示的更新：LatestVersion 比 CurrentVersion 新，且不是用户已忽略的那个版本。
        /// 每次读取都对比 settings.ignoredUpdateVersion，所以 ignoreUpdate() 立刻生效。
        /// </summary>
        public bool Available
        {
            get
            {
                var latest = latestVersion;
                if (latest.Length == 0) return false;
                if (CompareVersions(latest, currentVersion) <= 0) return false;
                var ignored = (settings.Str("ignoredUpdateVersion") ?? "").Trim();
                return !string.Equals(latest, ignored, StringComparison.Ordinal);
            }
        }

        /// <summary>只忽略这一个版本；下一个版本还会提示（与原版一致）。</summary>
        public void Ignore(string version)
        {
            var value = (version ?? "").Trim();
            if (value.Length > 0) settings.SetStr("ignoredUpdateVersion", value);
        }

        /// <summary>
        /// 发起一次更新检查。返回 true 表示真的启动了后台请求。
        /// 清单位址为空时直接返回 false（不发任何网络请求、不设置 Error）。
        /// 不强制时 5 分钟内不重复；检查进行中再次调用返回 false。永不抛异常。
        /// </summary>
        public bool Check(bool force)
        {
            var manifest = ManifestUrl;
            if (manifest.Length == 0) return false;
            lock (gate)
            {
                if (checking) return false;
                var now = DateTime.UtcNow.Ticks;
                if (!force && checkedAtTicks != 0 && now - checkedAtTicks < MinInterval.Ticks) return false;
                checking = true;
                error = "";
            }
            try
            {
                var worker = new Thread(() => RunCheck(manifest)) { IsBackground = true, Name = "Folia-UpdateCheck" };
                worker.Start();
                return true;
            }
            catch
            {
                lock (gate) checking = false;
                error = "检查失败";
                return false;
            }
        }

        private void RunCheck(string manifest)
        {
            try
            {
                var info = FetchRelease(manifest);
                if (info == null && string.Equals(manifest, DefaultManifestUrl, StringComparison.Ordinal))
                {
                    // GitHub API 偶尔会断开/限流；默认地址失败时用 jsDelivr 上的静态清单兜底。
                    info = FetchRelease(StaticManifestUrl);
                }
                if (info == null)
                {
                    error = "检查失败";
                    return;
                }
                // 先写地址和更新日志，最后写版本号：页面看到 Available 时弹窗内容已经齐了。
                updateUrl = info.Url;
                updateNotes = info.Notes;
                latestVersion = info.Version;
                lock (gate) checkedAtTicks = DateTime.UtcNow.Ticks;
            }
            catch
            {
                error = "检查失败";
            }
            finally
            {
                checking = false;
            }
        }

        private sealed class ReleaseInfo
        {
            public string Version = "";
            public string Url = "";
            public string Notes = "";
        }

        private ReleaseInfo FetchRelease(string manifestUrl)
        {
            var text = HttpGet(manifestUrl);
            if (text == null) return null;
            var json = Json.ParseObject(text);
            if (json != null) return ParseRelease(json);
            // GitHub /releases 返回数组：从新到旧挑第一个非 draft、带 Windows 资源的 release。
            var list = Json.ParseArray(text);
            if (list != null)
            {
                foreach (var raw in list)
                {
                    var item = raw as Dictionary<string, object>;
                    if (item == null || Json.Flag(item, "draft", false)) continue;
                    var info = ParseRelease(item);
                    if (info != null) return info;
                }
            }
            return null;
        }

        private ReleaseInfo ParseRelease(Dictionary<string, object> json)
        {
            var version = NormalizeVersion(Json.Str(json, "version"));
            if (version.Length == 0) version = NormalizeVersion(Json.Str(json, "tag_name"));
            if (version.Length == 0) return null;

            var explicitUrl = Json.Str(json, "url").Trim();
            var htmlUrl = Json.Str(json, "html_url").Trim();
            var downloadUrl = Json.Str(json, "downloadUrl").Trim();
            var assets = Json.Arr(json, "assets");
            string url;
            if (assets != null && assets.Count > 0)
            {
                // GitHub release JSON：优先从 assets 选 Windows 安装包；只有 APK 时宁可不提示。
                // （GitHub API 的顶层 url 字段是 API 地址，不是下载链接，不能用。）
                url = PickWindowsAsset(assets);
                if (url.Length == 0) return null;
            }
            else if (explicitUrl.Length > 0 && explicitUrl.IndexOf("api.github.com/", StringComparison.OrdinalIgnoreCase) < 0)
            {
                url = explicitUrl;
            }
            else if (downloadUrl.Length > 0)
            {
                url = downloadUrl;
            }
            else
            {
                url = htmlUrl;
            }
            if (!IsSafeWindowsUrl(url)) return null;

            var notes = "";
            foreach (var key in new[] { "notes", "body", "changelog" })
            {
                var value = Json.Str(json, key).Trim();
                if (value.Length > 0) { notes = value; break; }
            }
            return new ReleaseInfo { Version = version, Url = url, Notes = notes };
        }

        private static string PickWindowsAsset(List<object> assets)
        {
            var fallback = "";
            foreach (var raw in assets)
            {
                var asset = raw as Dictionary<string, object>;
                if (asset == null) continue;
                var name = Json.Str(asset, "name").Trim();
                if (name.Length == 0) continue;
                var lower = name.ToLowerInvariant();
                if (lower.EndsWith(".apk", StringComparison.Ordinal)) continue;
                if (!lower.EndsWith(".zip", StringComparison.Ordinal) &&
                    !lower.EndsWith(".exe", StringComparison.Ordinal) &&
                    !lower.EndsWith(".msi", StringComparison.Ordinal) &&
                    !lower.EndsWith(".7z", StringComparison.Ordinal)) continue;
                var url = Json.Str(asset, "browser_download_url").Trim();
                if (url.Length == 0) continue;
                if (lower.Contains("win")) return url;
                if (fallback.Length == 0) fallback = url;
            }
            return fallback;
        }

        private static bool IsSafeWindowsUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
            // 拒绝 Android 安装包：Windows 版永远不该引导下载 APK。
            if (uri.AbsolutePath.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        private static string NormalizeVersion(string value)
        {
            var text = (value ?? "").Trim();
            if (text.Length > 0 && (text[0] == 'v' || text[0] == 'V')) text = text.Substring(1).Trim();
            return text;
        }

        private string HttpGet(string url)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "GET";
                request.Accept = "application/json";
                request.UserAgent = "Folia-Lite-Win" + (currentVersion.Length > 0 ? "/" + currentVersion : "");
                request.Timeout = TimeoutMs;
                request.ReadWriteTimeout = TimeoutMs;
                request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                request.AllowAutoRedirect = true;
                // 不走系统代理、不复用连接：GitHub API 在 winhttp 默认连接池下容易握手中断。
                request.Proxy = null;
                request.KeepAlive = false;
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if ((int)response.StatusCode < 200 || (int)response.StatusCode > 299) return null;
                    using (var stream = response.GetResponseStream())
                    {
                        if (stream == null) return null;
                        using (var reader = new StreamReader(stream, Encoding.UTF8)) return reader.ReadToEnd();
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>按数字段比较版本：compareVersions("1.10.0","1.9.9") &gt; 0；忽略前缀 v。</summary>
        public static int CompareVersions(string a, string b)
        {
            var left = VersionParts(a);
            var right = VersionParts(b);
            var count = Math.Max(left.Count, right.Count);
            for (var index = 0; index < count; index += 1)
            {
                var x = index < left.Count ? left[index] : 0;
                var y = index < right.Count ? right[index] : 0;
                if (x != y) return x < y ? -1 : 1;
            }
            return 0;
        }

        private static List<int> VersionParts(string value)
        {
            var parts = new List<int>();
            var text = NormalizeVersion(value);
            foreach (Match match in VersionDigits.Matches(text))
            {
                int number;
                if (!int.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out number)) number = 0;
                parts.Add(number);
            }
            return parts;
        }
    }
}
