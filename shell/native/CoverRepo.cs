// shell/native/CoverRepo.cs
// 封面兜底：初叶 Meting API 查真封面（kugou → tencent），查不到立刻给本地渐变 PNG 占位图。
// 移植自 Lite 2.3.5 的 lan/CoverRepo.kt。全部内存缓存，不落盘。

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace FoliaLite.Native
{
    internal static class CoverRepo
    {
        private const string Api = "https://musicapi.bixygames.com/api";
        /** 都走同一个 Meting API，只是搜索的平台不同；按命中质量排序。 */
        private static readonly string[] SearchServers = { "kugou", "tencent" };
        /** 没查到的歌多久后允许再查：一次 DNS/网络抖动不该永久判死刑。 */
        private const long MissTtlMs = 10L * 60 * 1000;
        private const int PlaceholderSize = 180;
        private const string TinyPng = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";

        private static readonly object Gate = new object();
        private static readonly object DrawGate = new object();
        private static readonly object LookupGate = new object();
        private static readonly Dictionary<string, string> Cache = new Dictionary<string, string>();
        private static readonly Dictionary<string, string> Placeholders = new Dictionary<string, string>();
        private static readonly Dictionary<string, long> Misses = new Dictionary<string, long>();
        private static readonly Regex TagPattern = new Regex("<[^>]*>", RegexOptions.Compiled);
        private static readonly Regex SpacePattern = new Regex("\\s+", RegexOptions.Compiled);

        private static string KeyOf(string title, string artist) =>
            (title ?? "").Trim().ToLowerInvariant() + "|" + (artist ?? "").Trim().ToLowerInvariant();

        private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        /** 只读缓存：已经搜到过真封面就回 URL，没有就 null（不会联网）。 */
        public static string CachedCover(string title, string artist)
        {
            if (string.IsNullOrWhiteSpace(title)) return null;
            lock (Gate)
            {
                string url;
                return Cache.TryGetValue(KeyOf(title, artist), out url) ? url : null;
            }
        }

        /** 队列里每一行的兜底封面：同一首歌永远同一张，纯本地生成，不打网络。 */
        public static string FallbackCover(string title)
        {
            var display = string.IsNullOrWhiteSpace(title) ? "♪" : title.Trim();
            var key = display.ToLowerInvariant();
            lock (Gate)
            {
                string existing;
                if (Placeholders.TryGetValue(key, out existing)) return existing;
            }
            string png;
            lock (DrawGate) { png = BuildPlaceholder(display); }
            if (string.IsNullOrEmpty(png)) png = TinyPng;
            lock (Gate)
            {
                string existing;
                if (Placeholders.TryGetValue(key, out existing)) return existing;
                Placeholders[key] = png;
                return png;
            }
        }

        /**
         * 当前曲的封面：有真图给真图，没有就立刻给占位图，并在后台查一次。
         * onReady 只在查到真图时调用（参数是图片 URL）。
         */
        public static string CoverFor(string title, string artist, Action<string> onReady)
        {
            if (string.IsNullOrWhiteSpace(title)) return null;
            var key = KeyOf(title, artist);
            var cached = CachedCover(title, artist);
            if (cached != null) return cached;
            var fallback = FallbackCover(title);
            if (!BeginLookup(key)) return fallback;
            var titleCopy = title;
            var artistCopy = artist ?? "";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string url = null;
                try { url = Search(titleCopy, artistCopy); } catch { /* ignore */ }
                FinishLookup(key, url);
                if (url != null)
                {
                    try { if (onReady != null) onReady(url); } catch { /* ignore */ }
                }
            });
            return fallback;
        }

        /** 同步查一次真实封面（命中缓存直接回；没查过就联网，失败记 miss）。 */
        public static string Lookup(string title, string artist)
        {
            if (string.IsNullOrWhiteSpace(title)) return null;
            var key = KeyOf(title, artist);
            var cached = CachedCover(title, artist);
            if (cached != null) return cached;
            if (!BeginLookup(key)) return null;
            string url = null;
            try { url = Search(title, artist); } catch { url = null; }
            FinishLookup(key, url);
            return url;
        }

        /** 清空内存缓存（测试/手动重试用；正常流程不调用）。 */
        public static void Clear()
        {
            lock (Gate)
            {
                Cache.Clear();
                Placeholders.Clear();
                Misses.Clear();
            }
        }

        private static bool BeginLookup(string key)
        {
            var now = NowMs();
            lock (Gate)
            {
                long previous;
                if (Misses.TryGetValue(key, out previous))
                {
                    if (now - previous < MissTtlMs) return false;
                    Misses[key] = now;
                    return true;
                }
                Misses[key] = now;
                return true;
            }
        }

        private static void FinishLookup(string key, string url)
        {
            if (url == null) return;
            lock (Gate)
            {
                Cache[key] = url;
                Misses.Remove(key);
            }
        }

        /** 依次问 kugou / tencent；某个平台出错或没有结果就跳过。 */
        private static string Search(string title, string artist)
        {
            foreach (var server in SearchServers)
            {
                string cover = null;
                try { cover = SearchServer(server, title, artist); } catch { cover = null; }
                if (!string.IsNullOrWhiteSpace(cover)) return cover;
            }
            return null;
        }

        private static string SearchServer(string server, string title, string artist)
        {
            var query = Uri.EscapeDataString(((title ?? "").Trim() + " " + (artist ?? "").Trim()).Trim());
            var url = Api + "?server=" + server + "&type=search&id=" + query;
            var text = LyricsHttp.Get(url, null, 8000);
            if (text == null) return null;
            var list = Json.ParseArray(text);
            if (list == null) return null;
            var wantedTitle = PlainName(title);
            if (wantedTitle.Length == 0) return null;
            var wantedArtist = PlainName(artist);
            string exactTitle = null;
            string loose = null;
            foreach (var item in list)
            {
                var song = item as Dictionary<string, object>;
                if (song == null) continue;
                var pic = Https(Json.Str(song, "pic"));
                if (!pic.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
                var name = PlainName(Json.Str(song, "title"));
                if (name.Length == 0) continue;
                var sameTitle = name == wantedTitle;
                if (!sameTitle && !name.Contains(wantedTitle)) continue;
                var sameArtist = wantedArtist.Length > 0 && PlainName(Json.Str(song, "author")).Contains(wantedArtist);
                if (sameTitle && sameArtist) return pic;
                if (sameTitle && exactTitle == null) exactTitle = pic;
                if (loose == null) loose = pic;
            }
            return exactTitle ?? loose;
        }

        /** 接口给的图片地址有 http 也有 https：统一升到 https，免得 WebView 拦截混合内容。 */
        private static string Https(string url)
        {
            var trimmed = (url ?? "").Trim();
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                return "https://" + trimmed.Substring("http://".Length);
            return trimmed;
        }

        /** 搜索结果里的标题可能带 <em> 高亮：比对前先剥掉标签、压掉多余空白。 */
        private static string PlainName(string value)
        {
            return SpacePattern.Replace(TagPattern.Replace(value ?? "", ""), " ").Trim().ToLowerInvariant();
        }

        // ------------------------------------------------------------ 占位图

        private static string BuildPlaceholder(string title)
        {
            try
            {
                var size = PlaceholderSize;
                var seed = Math.Abs(JavaHash((title ?? "").Trim()));
                var hue = (double)(seed % 360);
                var start = Hsv(hue, 0.52, 0.46);
                var end = Hsv((hue + 42.0) % 360.0, 0.58, 0.22);
                var glyph = FirstGlyph(title);
                using (var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb))
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    using (var brush = new LinearGradientBrush(new Rectangle(0, 0, size, size), start, end, 45f))
                    {
                        graphics.FillRectangle(brush, 0, 0, size, size);
                    }
                    using (var font = CreateFont(size * 0.52f))
                    using (var brush = new SolidBrush(Color.FromArgb(225, 255, 255, 255)))
                    using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    {
                        graphics.DrawString(glyph, font, brush, new RectangleF(0, size * 0.04f, size, size * 0.94f), format);
                    }
                    using (var stream = new MemoryStream())
                    {
                        bitmap.Save(stream, ImageFormat.Png);
                        return "data:image/png;base64," + Convert.ToBase64String(stream.ToArray());
                    }
                }
            }
            catch
            {
                return TinyPng;
            }
        }

        private static Font CreateFont(float pixels)
        {
            try { return new Font("Microsoft YaHei UI", pixels, FontStyle.Bold, GraphicsUnit.Pixel); }
            catch { /* ignore */ }
            try { return new Font(FontFamily.GenericSansSerif, pixels, FontStyle.Bold, GraphicsUnit.Pixel); }
            catch { return new Font(FontFamily.GenericSansSerif, 40f, FontStyle.Bold, GraphicsUnit.Pixel); }
        }

        private static string FirstGlyph(string title)
        {
            var trimmed = (title ?? "").Trim();
            if (trimmed.Length == 0) return "♪";
            try
            {
                var glyph = StringInfo.GetNextTextElement(trimmed);
                return string.IsNullOrEmpty(glyph) ? "♪" : glyph;
            }
            catch
            {
                return trimmed.Substring(0, 1);
            }
        }

        /** Java String.hashCode：和 Android 端占位图取色保持一致（不能用 string.GetHashCode，它是随机化的）。 */
        private static long JavaHash(string value)
        {
            unchecked
            {
                var hash = 0;
                if (value != null)
                {
                    for (var index = 0; index < value.Length; index += 1) hash = 31 * hash + value[index];
                }
                return hash;
            }
        }

        private static Color Hsv(double hue, double saturation, double value)
        {
            hue = ((hue % 360.0) + 360.0) % 360.0;
            var chroma = value * saturation;
            var x = chroma * (1.0 - Math.Abs((hue / 60.0) % 2.0 - 1.0));
            var m = value - chroma;
            double r = 0, g = 0, b = 0;
            if (hue < 60) { r = chroma; g = x; }
            else if (hue < 120) { r = x; g = chroma; }
            else if (hue < 180) { g = chroma; b = x; }
            else if (hue < 240) { g = x; b = chroma; }
            else if (hue < 300) { r = x; b = chroma; }
            else { r = chroma; b = x; }
            return Color.FromArgb(255,
                (int)Math.Round((r + m) * 255.0),
                (int)Math.Round((g + m) * 255.0),
                (int)Math.Round((b + m) * 255.0));
        }
    }
}
