// shell/native/LyricsSources.cs
// 在线歌词源：网易云 / QQ 音乐 / 酷狗 / 汽水音乐 / LRCLIB + AMLL 逐字兜底。
// 移植自 Lite 2.3.5 的 OnlineSources.kt / QishuiSource.kt。
// 桌面端没有 CORS，全部在这里同步发 HTTP，调用方放在后台线程。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FoliaLite.Native
{
    internal sealed class LyricCandidate
    {
        public string Id = "";
        public string Source = "";
        public string Title = "";
        public string Artist = "";
        public string Album = "";
        public long DurationMs;
        public bool WordLevel;
        public string Extra = "";
        /** 搜索接口自带的专辑封面；没有就空着，由 CoverRepo 按歌名/歌手兜底。 */
        public string Cover = "";
    }

    internal sealed class MatchScoreResult
    {
        public int Score;
        public bool Reliable;
    }

    internal static class LyricsHttp
    {
        private const string UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36";

        private static void ApplyHeaders(HttpWebRequest request, Dictionary<string, string> headers)
        {
            if (headers == null) return;
            foreach (var pair in headers)
            {
                if (string.Equals(pair.Key, "Host", StringComparison.OrdinalIgnoreCase)) request.Host = pair.Value;
                else if (string.Equals(pair.Key, "Referer", StringComparison.OrdinalIgnoreCase)) request.Referer = pair.Value;
                else if (string.Equals(pair.Key, "User-Agent", StringComparison.OrdinalIgnoreCase)) request.UserAgent = pair.Value;
                else request.Headers[pair.Key] = pair.Value;
            }
        }

        private static string Send(string url, string body, Dictionary<string, string> headers, int timeoutMs, string method)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = method;
                request.UserAgent = UserAgent;
                request.Accept = "*/*";
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = timeoutMs;
                request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                request.AllowAutoRedirect = true;
                try { request.ServicePoint.Expect100Continue = false; } catch { }
                ApplyHeaders(request, headers);
                if (body != null)
                {
                    request.ContentType = "application/json; charset=utf-8";
                    var bytes = Encoding.UTF8.GetBytes(body);
                    request.ContentLength = bytes.Length;
                    using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
                }
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if ((int)response.StatusCode < 200 || (int)response.StatusCode > 299) return null;
                    using (var stream = response.GetResponseStream())
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        return reader.ReadToEnd();
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        public static string Get(string url, Dictionary<string, string> headers = null, int timeoutMs = 12000)
        {
            return Send(url, null, headers, timeoutMs, "GET");
        }

        public static string PostJson(string url, string body, Dictionary<string, string> headers = null, int timeoutMs = 12000)
        {
            return Send(url, body ?? "{}", headers, timeoutMs, "POST");
        }
    }

    internal static class LyricsSources
    {
        private const int AutoMatchSearchLimit = 10;

        private static string Enc(string value) => Uri.EscapeDataString(value ?? "");

        private static Dictionary<string, string> Headers(params string[] pairs)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index + 1 < pairs.Length; index += 2) map[pairs[index]] = pairs[index + 1];
            return map;
        }

        // ---- 搜索词构造（对应 2.3.5 buildLyricSearchQuery） ----

        private const int MaxAlbumQueryLength = 48;

        public static string BuildSearchQuery(string title, string artist, string album)
        {
            var parts = new List<string>();
            var songTitle = NormalizeSongTitleForSearch(title, artist);
            var trimmedArtist = (artist ?? "").Trim();
            var trimmedAlbum = NormalizeAlbumForSearch(album);
            if (!string.IsNullOrWhiteSpace(songTitle)) parts.Add(songTitle);
            if (!string.IsNullOrWhiteSpace(trimmedArtist)) parts.Add(trimmedArtist);
            if (!string.IsNullOrWhiteSpace(trimmedAlbum)) parts.Add(trimmedAlbum);
            return string.Join(" - ", parts);
        }

        private static string NormalizeArtistIdentity(string value) => Normalize(value).Replace(" ", "");

        private static string NormalizeSongTitleForSearch(string title, string artist)
        {
            var trimmedTitle = (title ?? "").Trim();
            var trimmedArtist = (artist ?? "").Trim();
            if (trimmedTitle.Length == 0 || trimmedArtist.Length == 0) return trimmedTitle;
            var match = Regex.Match(trimmedTitle, @"^(.+?)\s+-\s+(.+)$");
            if (!match.Success) return trimmedTitle;
            if (NormalizeArtistIdentity(match.Groups[1].Value) == NormalizeArtistIdentity(trimmedArtist))
                return match.Groups[2].Value.Trim();
            return trimmedTitle;
        }

        private static string NormalizeAlbumForSearch(string album)
        {
            var trimmed = (album ?? "").Trim();
            if (trimmed.Length == 0) return null;
            if (trimmed.Length <= MaxAlbumQueryLength) return trimmed;
            var compact = Regex.Replace(trimmed, @"\s*※.*$", "");
            compact = Regex.Replace(compact, @"\s*(歌|歌唱|アーティスト|Artist)\s*[:：]?\s*.+$", "", RegexOptions.IgnoreCase);
            compact = compact.Trim();
            return compact.Length <= MaxAlbumQueryLength ? compact : compact.Substring(0, MaxAlbumQueryLength).Trim();
        }

        // ---- 打分（逐行移植 2.3.5 matchScore.ts / LyricRepo.kt） ----

        private static readonly Regex VersionMarker = new Regex(
            "(instrumental|inst|off\\s*vocal|karaoke|remix|mix|version|ver\\.?|cover|live|edit|arrange|伴奏|カラオケ|インスト|リミックス|remaster|remastered)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static string TitleForMatch(string value)
        {
            var text = value ?? "";
            text = Regex.Replace(text, @"[（(\[【]\s*(feat|featuring|ft)\.?\s+[^）)\]】]+[）)\]】]", "", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\b(feat|featuring|ft)\.?\s+.+$", "", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"[（(\[【]([^）)\]】]+)[）)\]】]", match =>
                VersionMarker.IsMatch(match.Groups[1].Value) ? match.Value : "");
            return text;
        }

        // 2.3.5 normalizeLyricMatchText：小写、去掉标点符号、空白压成单个空格再 trim。
        // 说明：Android 端还有 ICU Transliterator（假名罗马字 / 繁转简）；.NET Framework 没有内置 ICU，
        // 这里只做与上游一致的字符归一化，不做音译。
        private static string Normalize(string value)
        {
            var text = (value ?? "").ToLowerInvariant();
            var builder = new StringBuilder(text.Length);
            foreach (var ch in text)
            {
                if (char.IsWhiteSpace(ch))
                {
                    builder.Append(' ');
                    continue;
                }
                var category = char.GetUnicodeCategory(ch);
                if (category == UnicodeCategory.ConnectorPunctuation ||
                    category == UnicodeCategory.DashPunctuation ||
                    category == UnicodeCategory.OpenPunctuation ||
                    category == UnicodeCategory.ClosePunctuation ||
                    category == UnicodeCategory.InitialQuotePunctuation ||
                    category == UnicodeCategory.FinalQuotePunctuation ||
                    category == UnicodeCategory.OtherPunctuation ||
                    category == UnicodeCategory.MathSymbol ||
                    category == UnicodeCategory.CurrencySymbol ||
                    category == UnicodeCategory.ModifierSymbol ||
                    category == UnicodeCategory.OtherSymbol)
                {
                    continue;
                }
                builder.Append(ch);
            }
            return Regex.Replace(builder.ToString(), @"\s+", " ").Trim();
        }

        private static double TitleSimilarity(string a, string b)
        {
            var n1 = Normalize(TitleForMatch(a));
            var n2 = Normalize(TitleForMatch(b));
            if (n1.Length == 0 || n2.Length == 0) return 0;
            if (n1 == n2) return 1;
            if (n1.Contains(n2) || n2.Contains(n1))
            {
                return (double)Math.Min(n1.Length, n2.Length) / Math.Max(n1.Length, n2.Length);
            }
            var set1 = new HashSet<char>(n1);
            var set2 = new HashSet<char>(n2);
            var common = set1.Count(set2.Contains);
            var union = new HashSet<char>(set1);
            union.UnionWith(set2);
            return union.Count == 0 ? 0 : (double)common / union.Count;
        }

        private static List<string> SplitArtists(string value)
        {
            return Regex.Split(value ?? "", @"[,&、/]|feat\.?|ft\.?|featuring|与", RegexOptions.IgnoreCase)
                .Select(Normalize)
                .Where(item => item.Length > 0)
                .ToList();
        }

        private static double ArtistSimilarity(string target, string search)
        {
            var targetArtists = SplitArtists(target);
            var searchArtists = SplitArtists(search);
            if (targetArtists.Count == 0 || searchArtists.Count == 0) return TitleSimilarity(target, search);
            var matchCount = 0;
            foreach (var a1 in targetArtists)
            {
                if (searchArtists.Any(a2 => a1 == a2 || (a1.Length >= 3 && a2.Contains(a1)) || (a2.Length >= 3 && a1.Contains(a2)))) matchCount += 1;
            }
            var tokenSim = (double)matchCount / Math.Max(targetArtists.Count, searchArtists.Count);
            var mainA = targetArtists[0];
            var mainB = searchArtists[0];
            var mainMatched = mainA == mainB || (mainA.Length >= 3 && mainB.Contains(mainA)) || (mainB.Length >= 3 && mainA.Contains(mainB));
            var mainBonus = mainMatched ? Math.Max(tokenSim, 0.7) : tokenSim;
            return Math.Max(mainBonus, TitleSimilarity(target, search));
        }

        private static long NormalizeDuration(long value)
        {
            if (value <= 0) return 0;
            return value > 12L * 60 * 60 * 1000 ? value / 1000 : value;
        }

        private static double DurationMultiplier(long targetMs, long searchMs)
        {
            if (targetMs <= 0 || searchMs <= 0) return 0.9;
            var diff = Math.Abs(targetMs - searchMs);
            if (diff <= 1000) return 1;
            if (diff <= 3000) return 0.95;
            if (diff <= 5000) return 0.75;
            if (diff <= 10000) return 0.35;
            return 0.1;
        }

        public static MatchScoreResult Score(LyricCandidate candidate, MediaTrack track)
        {
            var targetDuration = NormalizeDuration(track != null ? track.Duration : 0);
            var searchDuration = NormalizeDuration(candidate != null ? candidate.DurationMs : 0);
            var titleSim = TitleSimilarity(track != null ? track.Title : "", candidate != null ? candidate.Title : "");
            var titleScore = titleSim * 45.0;
            var trackArtist = track != null ? track.Artist : "";
            var artistSim = string.IsNullOrWhiteSpace(trackArtist) ? 1.0 : ArtistSimilarity(trackArtist, candidate != null ? candidate.Artist : "");
            var artistScore = artistSim * 25.0;
            var trackAlbum = track != null ? track.Album : "";
            var candidateAlbum = candidate != null ? candidate.Album : "";
            var hasTargetAlbum = !string.IsNullOrWhiteSpace(trackAlbum);
            var hasSearchAlbum = !string.IsNullOrWhiteSpace(candidateAlbum);
            double? albumSim = hasTargetAlbum && hasSearchAlbum ? TitleSimilarity(trackAlbum, candidateAlbum) : (double?)null;
            var albumScore = albumSim.HasValue ? albumSim.Value * 30.0 : (!hasTargetAlbum ? 30.0 : 0.0);
            var titleMatched = titleSim >= 0.65;
            var artistMatched = string.IsNullOrWhiteSpace(trackArtist) || artistSim >= 0.5;
            bool? albumMatched = !hasTargetAlbum ? (bool?)null : (!hasSearchAlbum ? (bool?)null : (albumSim ?? 0.0) >= 0.65);
            var identity = titleScore + artistScore + albumScore;
            var reliableIdentity = artistMatched || albumMatched == true;
            var capped = !titleMatched || !reliableIdentity ? Math.Min(identity, 74.0) : identity;
            var score = (int)Math.Round(capped * DurationMultiplier(targetDuration, searchDuration), MidpointRounding.AwayFromZero);
            score = Math.Max(0, Math.Min(100, score));
            return new MatchScoreResult { Score = score, Reliable = titleMatched && (artistMatched || albumMatched == true) };
        }

        private static int SearchScore(LyricCandidate candidate, string query, long durationMs)
        {
            var needle = (query ?? "").ToLowerInvariant().Replace(" ", "");
            var hay = (candidate.Title + candidate.Artist).ToLowerInvariant().Replace(" ", "");
            var score = 0;
            if (needle.Length > 0 && hay.Contains(needle)) score -= 50;
            if (!string.IsNullOrEmpty(candidate.Title) && needle.Contains(candidate.Title.ToLowerInvariant().Replace(" ", ""))) score -= 30;
            if (durationMs > 0 && candidate.DurationMs > 0) score += (int)(Math.Abs(durationMs - candidate.DurationMs) / 1000);
            return score;
        }

        private static List<LyricCandidate> Sort(List<LyricCandidate> list, string query, long durationMs) =>
            list.OrderBy(item => SearchScore(item, query, durationMs)).ToList();

        // ---- 网易云 ----

        public static List<LyricCandidate> SearchNetease(string query, long durationMs)
        {
            var text = LyricsHttp.Get("https://music.163.com/api/search/get/web?s=" + Enc(query) + "&type=1&limit=15&offset=0",
                Headers("Referer", "https://music.163.com/"));
            var json = Json.ParseObject(text);
            var result = json == null ? null : json.TryGetValue("result", out var r) ? r as Dictionary<string, object> : null;
            var songs = Json.Arr(result, "songs");
            if (songs == null) return new List<LyricCandidate>();
            var outList = new List<LyricCandidate>();
            foreach (var item in songs)
            {
                var song = item as Dictionary<string, object>;
                if (song == null) continue;
                var id = Json.Long(song, "id");
                if (id <= 0) continue;
                var artist = "";
                var artists = Json.Arr(song, "artists");
                if (artists != null)
                {
                    artist = string.Join("/", artists.OfType<Dictionary<string, object>>().Select(a => Json.Str(a, "name")).Where(n => n.Length > 0));
                }
                var albumMap = song.TryGetValue("album", out var a) ? a as Dictionary<string, object> : null;
                var album = Json.Str(albumMap, "name");
                // 搜索响应自带专辑图：直接带进候选，匹配窗口不用再花一次网络去猜。
                var alMap = song.TryGetValue("al", out var al) ? al as Dictionary<string, object> : null;
                var pic = Json.Str(alMap, "picUrl");
                if (pic.Length == 0) pic = Json.Str(albumMap, "picUrl");
                pic = pic.Replace("http:", "https:");
                outList.Add(new LyricCandidate
                {
                    Id = "netease:" + id,
                    Source = "网易云音乐",
                    Title = Json.Str(song, "name"),
                    Artist = artist,
                    Album = album,
                    DurationMs = Json.Long(song, "duration"),
                    Extra = id.ToString(),
                    Cover = pic,
                });
            }
            return Sort(outList, query, durationMs);
        }

        public static LyricDoc FetchNetease(LyricCandidate candidate)
        {
            var songId = string.IsNullOrEmpty(candidate.Extra) ? IdTail(candidate.Id) : candidate.Extra;
            if (string.IsNullOrEmpty(songId)) return null;
            var text = LyricsHttp.Get("https://music.163.com/api/song/lyric?id=" + songId + "&lv=-1&kv=-1&tv=-1&rv=-1",
                Headers("Referer", "https://music.163.com/"));
            var json = Json.ParseObject(text);
            if (json == null) return null;
            string Part(string key, string field)
            {
                return json.TryGetValue(key, out var value) && value is Dictionary<string, object> map ? Json.Str(map, field) : "";
            }
            var lrc = Part("lrc", "lyric");
            var klyric = Part("klyric", "lyric");
            var trans = Part("tlyric", "lyric");
            var roman = Part("romalrc", "lyric");
            var lines = new List<LyricLine>();
            if (klyric.Contains("<"))
            {
                var krcLines = LyricsParser.ParseKrcText(klyric);
                if (krcLines != null && krcLines.Any(line => line.Words.Count > 1)) lines = MergeSides(krcLines, trans, roman);
            }
            if (lines.Count == 0 && !string.IsNullOrWhiteSpace(klyric)) lines = LyricsParser.ParseLrc(klyric);
            if (!lines.Any(line => line.Words.Count > 1) && !string.IsNullOrWhiteSpace(lrc))
            {
                lines = LyricsParser.ParseLrc(lrc, trans, roman);
            }
            else if (lines.Count > 0)
            {
                lines = MergeSides(lines, trans, roman);
            }
            if (lines.Count == 0) return null;
            return new LyricDoc { Source = "网易云音乐", Title = candidate.Title, Artist = candidate.Artist, Lines = lines };
        }

        private static List<LyricLine> MergeSides(List<LyricLine> lines, string trans, string roman)
        {
            if (string.IsNullOrEmpty(trans) && string.IsNullOrEmpty(roman)) return lines;
            var t = LyricsParser.ParseLrc(trans ?? "");
            var r = LyricsParser.ParseLrc(roman ?? "");
            foreach (var line in lines)
            {
                line.Translation = t.FirstOrDefault(item => Math.Abs(item.Start - line.Start) < 350)?.Text;
                line.Romanization = r.FirstOrDefault(item => Math.Abs(item.Start - line.Start) < 350)?.Text;
            }
            return lines;
        }

        // ---- QQ ----

        private const string QqCoverTemplate = "https://y.gtimg.cn/music/photo_new/T002R300x300M000{0}.jpg";

        public static List<LyricCandidate> SearchQq(string query, long durationMs)
        {
            // QQ 的 web 搜索接口现在对匿名请求经常回空；smartbox 仍会给歌曲 id/mid/歌名/歌手，
            // 歌词只需 mid，先用它；拿不到再退回原来的完整搜索。
            var smart = SearchQqSmartbox(query);
            if (smart.Count > 0) return Sort(smart, query, durationMs);
            var text = LyricsHttp.Get("https://c.y.qq.com/soso/fcgi-bin/client_search_cp?format=json&n=15&p=1&w=" + Enc(query) +
                "&new_json=1&cr=1&catZhida=0&t=0&flag_qc=0&aggr=1&lossless=0&inCharset=utf8&outCharset=utf-8&platform=yqq.json",
                Headers("Referer", "https://y.qq.com/"));
            var json = Json.ParseObject(text);
            var data = json != null && json.TryGetValue("data", out var d) ? d as Dictionary<string, object> : null;
            var song = data != null && data.TryGetValue("song", out var s) ? s as Dictionary<string, object> : null;
            var list = Json.Arr(song, "list");
            if (list == null) return new List<LyricCandidate>();
            var outList = new List<LyricCandidate>();
            foreach (var item in list)
            {
                var row = item as Dictionary<string, object>;
                if (row == null) continue;
                var mid = Json.Str(row, "mid");
                if (mid.Length == 0) mid = Json.Str(row, "songmid");
                if (mid.Length == 0) continue;
                var artists = Json.Arr(row, "singer");
                var artist = artists == null ? "" : string.Join("/", artists.OfType<Dictionary<string, object>>().Select(a => Json.Str(a, "name")).Where(n => n.Length > 0));
                var albumMap = row.TryGetValue("album", out var a) ? a as Dictionary<string, object> : null;
                var album = Json.Str(albumMap, "name");
                var albumMid = Json.Str(albumMap, "mid");
                var title = Json.Str(row, "name");
                if (title.Length == 0) title = Json.Str(row, "title");
                outList.Add(new LyricCandidate
                {
                    Id = "qq:" + mid,
                    Source = "QQ 音乐",
                    Title = title,
                    Artist = artist,
                    Album = album,
                    DurationMs = Json.Long(row, "interval") * 1000,
                    Extra = mid + "|" + Json.Str(row, "id"),
                    Cover = albumMid.Length == 0 ? "" : string.Format(CultureInfo.InvariantCulture, QqCoverTemplate, albumMid),
                });
            }
            return Sort(outList, query, durationMs);
        }

        private static List<LyricCandidate> SearchQqSmartbox(string query)
        {
            var text = LyricsHttp.Get("https://c.y.qq.com/splcloud/fcgi-bin/smartbox_new.fcg?key=" + Enc(query) + "&format=json&inCharset=utf8&outCharset=utf-8",
                Headers("Referer", "https://y.qq.com/"));
            var json = Json.ParseObject(text);
            var data = json != null && json.TryGetValue("data", out var d) ? d as Dictionary<string, object> : null;
            var song = data != null && data.TryGetValue("song", out var s) ? s as Dictionary<string, object> : null;
            var list = Json.Arr(song, "itemlist");
            if (list == null) return new List<LyricCandidate>();
            var outList = new List<LyricCandidate>();
            foreach (var item in list)
            {
                var row = item as Dictionary<string, object>;
                if (row == null) continue;
                var mid = Json.Str(row, "mid");
                if (mid.Length == 0) continue;
                outList.Add(new LyricCandidate
                {
                    Id = "qq:" + mid,
                    Source = "QQ 音乐",
                    Title = Json.Str(row, "name"),
                    Artist = Json.Str(row, "singer"),
                    Album = "",
                    DurationMs = 0,
                    Extra = mid + "|" + Json.Str(row, "id"),
                });
            }
            return outList;
        }

        public static LyricDoc FetchQq(LyricCandidate candidate)
        {
            var mid = (candidate.Extra ?? "").Split('|')[0];
            if (mid.Length == 0) mid = IdTail(candidate.Id);
            if (mid.Length == 0) return null;
            var text = LyricsHttp.Get("https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid=" + mid + "&format=json&nobase64=1&g_tk=5381",
                Headers("Referer", "https://y.qq.com/portal/player.html", "Host", "c.y.qq.com"));
            if (text == null) return null;
            var cleaned = text.Trim();
            if (cleaned.StartsWith("callback(")) cleaned = cleaned.Substring("callback(".Length);
            if (cleaned.EndsWith(")")) cleaned = cleaned.Substring(0, cleaned.Length - 1);
            var json = Json.ParseObject(cleaned);
            if (json == null) return null;
            var lyric = Json.Str(json, "lyric");
            var trans = Json.Str(json, "trans");
            if (string.IsNullOrWhiteSpace(lyric)) return null;
            var lines = LyricsParser.ParseLrc(lyric, trans);
            if (lines.Count == 0) return null;
            if (!string.IsNullOrWhiteSpace(trans))
            {
                var t = LyricsParser.ParseLrc(trans);
                foreach (var line in lines)
                {
                    line.Translation = t.FirstOrDefault(item => Math.Abs(item.Start - line.Start) < 350)?.Text;
                }
            }
            return new LyricDoc { Source = "QQ 音乐", Title = candidate.Title, Artist = candidate.Artist, Lines = lines };
        }

        // ---- 酷狗 ----

        public static List<LyricCandidate> SearchKugou(string query, long durationMs)
        {
            // 上游 buildKugouLyricSearchQuery：酷狗只吃「标题」，把「 - 歌手 - 专辑」那段去掉。
            var keyword = Regex.Split(query ?? "", @"\s+-\s+")[0].Trim();
            if (keyword.Length == 0) keyword = query ?? "";
            var text = LyricsHttp.Get("http://mobilecdn.kugou.com/api/v3/search/song?format=json&keyword=" + Enc(keyword) + "&page=1&pagesize=15&showtype=1");
            var json = Json.ParseObject(text);
            var data = json != null && json.TryGetValue("data", out var d) ? d as Dictionary<string, object> : null;
            var info = Json.Arr(data, "info");
            if (info == null) return new List<LyricCandidate>();
            var outList = new List<LyricCandidate>();
            foreach (var item in info)
            {
                var row = item as Dictionary<string, object>;
                if (row == null) continue;
                var hash = Json.Str(row, "hash");
                if (hash.Length == 0) continue;
                var transParam = row.TryGetValue("trans_param", out var tp) ? tp as Dictionary<string, object> : null;
                var cover = Json.Str(transParam, "union_cover");
                if (cover.Length == 0) cover = Json.Str(row, "album_cover");
                if (cover.Length == 0) cover = Json.Str(row, "imgurl");
                cover = cover.Replace("{size}", "240").Replace("http:", "https:");
                outList.Add(new LyricCandidate
                {
                    Id = "kugou:" + hash,
                    Source = "酷狗音乐",
                    Title = Json.Str(row, "songname"),
                    Artist = Json.Str(row, "singername"),
                    Album = Json.Str(row, "album_name"),
                    DurationMs = Json.Long(row, "duration") * 1000,
                    Extra = hash,
                    Cover = cover,
                });
            }
            return Sort(outList, query, durationMs);
        }

        public static LyricDoc FetchKugou(LyricCandidate candidate)
        {
            var hash = string.IsNullOrEmpty(candidate.Extra) ? IdTail(candidate.Id) : candidate.Extra;
            if (string.IsNullOrEmpty(hash)) return null;
            var keyword = Enc((candidate.Title + " " + candidate.Artist).Trim());
            var durationSec = candidate.DurationMs > 0 ? candidate.DurationMs / 1000 : 0;
            var searchText = LyricsHttp.Get("http://krcs.kugou.com/search?ver=1&man=yes&client=mobi&keyword=" + keyword + "&duration=" + durationSec + "&hash=" + hash);
            var searchJson = Json.ParseObject(searchText);
            var candidates = Json.Arr(searchJson, "candidates");
            if (candidates == null || candidates.Count == 0) return null;
            var first = candidates[0] as Dictionary<string, object>;
            if (first == null) return null;
            var id = Json.Str(first, "id");
            var accessKey = Json.Str(first, "accesskey");
            if (id.Length == 0 || accessKey.Length == 0) return null;

            var download = LyricsHttp.Get("http://lyrics.kugou.com/download?ver=1&client=pc&id=" + id + "&accesskey=" + accessKey + "&fmt=krc&charset=utf8");
            var downloadJson = Json.ParseObject(download);
            var content = Json.Str(downloadJson, "content");
            if (content.Length > 0)
            {
                var krc = LyricsParser.DecodeKrc(content);
                if (krc != null && krc.Count > 0)
                {
                    return new LyricDoc { Source = "酷狗音乐", Title = candidate.Title, Artist = candidate.Artist, Lines = krc };
                }
            }
            // 有些歌只有 lrc
            var lrcText = LyricsHttp.Get("http://lyrics.kugou.com/download?ver=1&client=pc&id=" + id + "&accesskey=" + accessKey + "&fmt=lrc&charset=utf8");
            var lrcJson = Json.ParseObject(lrcText);
            var lrcContent = Json.Str(lrcJson, "content");
            if (lrcContent.Length == 0) return null;
            try
            {
                var lines = LyricsParser.ParseLrc(Encoding.UTF8.GetString(Convert.FromBase64String(lrcContent)));
                if (lines.Count > 0) return new LyricDoc { Source = "酷狗音乐", Title = candidate.Title, Artist = candidate.Artist, Lines = lines };
            }
            catch { /* ignore */ }
            return null;
        }

        // ---- 汽水音乐（QishuiSource.kt 的桌面移植） ----

        public static List<LyricCandidate> SearchQishui(string query, long durationMs)
        {
            if (string.IsNullOrWhiteSpace(query)) return new List<LyricCandidate>();
            var searchId = Guid.NewGuid().ToString();
            var body = new JsonObjectBuilder()
                .Str("q", query)
                .Str("cursor", "0")
                .Str("search_id", searchId)
                .Str("from_search_id", searchId)
                .Str("search_method", "input")
                .Str("search_type", "track")
                .Str("search_scene", "normal")
                .Str("scene_name", "search")
                .Str("ab_param", "")
                .Raw("last_viewed_media", "{}")
                .Raw("common_params", "{}")
                .ToString();
            var json = QishuiApi.Post("/search/", body);
            var data = json != null && json.TryGetValue("data", out var d) ? d as Dictionary<string, object> : null;
            var groups = Json.Arr(data, "result_groups");
            if (groups == null) return new List<LyricCandidate>();
            Dictionary<string, object> group = null;
            foreach (var item in groups)
            {
                var g = item as Dictionary<string, object>;
                if (g != null && Json.Str(g, "id") == "tracks") { group = g; break; }
            }
            if (group == null && groups.Count > 0) group = groups[0] as Dictionary<string, object>;
            var items = Json.Arr(group, "data");
            if (items == null) return new List<LyricCandidate>();
            var outList = new List<LyricCandidate>();
            foreach (var item in items)
            {
                var row = item as Dictionary<string, object>;
                if (row == null) continue;
                var entity = row.TryGetValue("entity", out var ev) ? ev as Dictionary<string, object> : null;
                if (entity == null) continue;
                var track = entity.TryGetValue("track", out var tv) ? tv as Dictionary<string, object> : null;
                if (track == null) track = entity.TryGetValue("track_entity", out var tev) ? tev as Dictionary<string, object> : null;
                if (track == null) track = entity;
                var baseInfo = track.TryGetValue("base_info", out var bv) ? bv as Dictionary<string, object> : null;
                if (baseInfo == null) continue;
                var trackId = Json.Str(baseInfo, "id");
                if (!Regex.IsMatch(trackId, @"^\d{1,30}$")) continue;
                var related = track.TryGetValue("related_info", out var rv) ? rv as Dictionary<string, object> : null;
                var artistNames = new List<string>();
                var links = Json.Arr(related, "artist_links");
                if (links != null)
                {
                    foreach (var link in links)
                    {
                        var linkMap = link as Dictionary<string, object>;
                        var name = Json.Str(linkMap, "name");
                        if (name.Length > 0) artistNames.Add(name);
                    }
                }
                var albumLink = related != null && related.TryGetValue("album_link", out var alv) ? alv as Dictionary<string, object> : null;
                outList.Add(new LyricCandidate
                {
                    Id = "qishui:" + trackId,
                    Source = "汽水音乐",
                    Title = Json.Str(baseInfo, "name"),
                    Artist = string.Join("/", artistNames),
                    Album = Json.Str(albumLink, "name"),
                    DurationMs = Json.Long(baseInfo, "duration_ms"),
                    WordLevel = true,
                    Extra = trackId,
                });
            }
            return Sort(outList, query, durationMs);
        }

        public static LyricDoc FetchQishui(LyricCandidate candidate)
        {
            var trackId = string.IsNullOrEmpty(candidate.Extra) ? IdTail(candidate.Id) : candidate.Extra;
            if (string.IsNullOrEmpty(trackId)) return null;
            var mediaItem = new JsonObjectBuilder().Str("id", trackId).Str("type", "track").ToString();
            var body = new JsonObjectBuilder()
                .Raw("media_list", new JsonArrayBuilder().Raw(mediaItem).ToString())
                .Raw("card_context", "{}")
                .ToString();
            var json = QishuiApi.Post("/media/mget/", body);
            var data = json != null && json.TryGetValue("data", out var d) ? d as Dictionary<string, object> : null;
            var mediaList = Json.Arr(data, "media_list");
            if (mediaList == null) return null;
            Dictionary<string, object> track = null;
            foreach (var item in mediaList)
            {
                var itemMap = item as Dictionary<string, object>;
                if (itemMap == null) continue;
                var entity = itemMap.TryGetValue("track_entity", out var tev) ? tev as Dictionary<string, object> : null;
                if (entity == null) entity = itemMap.TryGetValue("track", out var tv) ? tv as Dictionary<string, object> : null;
                if (entity == null) continue;
                var baseInfo = entity.TryGetValue("base_info", out var bv) ? bv as Dictionary<string, object> : null;
                if (baseInfo != null && Json.Str(baseInfo, "id") == trackId) { track = entity; break; }
                if (track == null) track = entity;
            }
            var display = track != null && track.TryGetValue("display_info", out var dv) ? dv as Dictionary<string, object> : null;
            var lyricInfo = display != null && display.TryGetValue("lyric_info", out var lv) ? lv as Dictionary<string, object> : null;
            var lyric = lyricInfo != null && lyricInfo.TryGetValue("lyric_entity", out var le) ? le as Dictionary<string, object> : null;
            if (lyric == null) return null;
            var content = Json.Str(lyric, "content").Replace("\0", "");
            if (string.IsNullOrWhiteSpace(content)) return null;
            var isKrc = Json.Str(lyric, "type") == "krc" || content.IndexOf('<') >= 0;
            var lines = isKrc ? LyricsParser.ParseKrc(content) : LyricsParser.ParseLrc(content);
            if ((lines == null || lines.Count == 0) && isKrc) lines = LyricsParser.ParseLrc(content);
            if (lines == null || lines.Count == 0) return null;
            var translations = lyricInfo.TryGetValue("lang_translations", out var tlv) ? tlv as Dictionary<string, object> : null;
            if (translations != null && translations.Count > 0)
            {
                Dictionary<string, object> translated = null;
                if (translations.TryGetValue("zh-CN", out var zh1)) translated = zh1 as Dictionary<string, object>;
                if (translated == null && translations.TryGetValue("ZH-HANS-CN", out var zh2)) translated = zh2 as Dictionary<string, object>;
                if (translated == null)
                {
                    foreach (var pair in translations)
                    {
                        translated = pair.Value as Dictionary<string, object>;
                        if (translated != null) break;
                    }
                }
                var translationContent = Json.Str(translated, "content");
                if (!string.IsNullOrWhiteSpace(translationContent))
                {
                    var translationType = Json.Str(translated, "type");
                    var translationLines = translationType == "krc" || translationContent.IndexOf('<') >= 0
                        ? LyricsParser.ParseKrc(translationContent)
                        : LyricsParser.ParseLrc(translationContent);
                    if (translationLines != null && translationLines.Count > 0)
                    {
                        foreach (var line in lines)
                        {
                            var match = translationLines.FirstOrDefault(item => Math.Abs(item.Start - line.Start) < 1000);
                            line.Translation = match != null && !string.IsNullOrWhiteSpace(match.Text) ? match.Text : null;
                        }
                    }
                }
            }
            return new LyricDoc { Source = "汽水音乐", Title = candidate.Title, Artist = candidate.Artist, Lines = lines };
        }

        // ---- LRCLIB ----

        public static List<LyricCandidate> SearchLrclib(string query, long durationMs)
        {
            if (string.IsNullOrWhiteSpace(query)) return new List<LyricCandidate>();
            var text = LyricsHttp.Get("https://lrclib.net/api/search?q=" + Enc(query), Headers("User-Agent", "Folia-Lite"));
            var array = Json.ParseArray(text);
            if (array == null) return new List<LyricCandidate>();
            var outList = new List<LyricCandidate>();
            foreach (var item in array)
            {
                var row = item as Dictionary<string, object>;
                if (row == null) continue;
                var id = Json.Long(row, "id");
                if (id <= 0) continue;
                var duration = (long)(Json.Num(row, "duration") * 1000);
                if (durationMs > 0 && duration > 0 && Math.Abs(duration - durationMs) > 45000) continue;
                outList.Add(new LyricCandidate
                {
                    Id = "lrclib:" + id,
                    Source = "LRCLIB",
                    Title = Json.Str(row, "trackName"),
                    Artist = Json.Str(row, "artistName"),
                    Album = Json.Str(row, "albumName"),
                    DurationMs = duration,
                    Extra = id.ToString(),
                });
            }
            return Sort(outList, query, durationMs);
        }

        public static LyricDoc FetchLrclib(LyricCandidate candidate)
        {
            var id = string.IsNullOrEmpty(candidate.Extra) ? IdTail(candidate.Id) : candidate.Extra;
            if (string.IsNullOrEmpty(id)) return null;
            var text = LyricsHttp.Get("https://lrclib.net/api/get/" + id, Headers("User-Agent", "Folia-Lite"));
            var json = Json.ParseObject(text);
            var lrc = Json.Str(json, "syncedLyrics");
            if (string.IsNullOrWhiteSpace(lrc)) return null;
            var lines = LyricsParser.ParseLrc(lrc);
            if (lines.Count < 2) return null;
            return new LyricDoc { Source = "LRCLIB", Title = candidate.Title, Artist = candidate.Artist, Lines = lines };
        }

        // ---- AMLL ----

        public static LyricDoc FetchAmll(LyricCandidate candidate)
        {
            var parts = (candidate.Extra ?? "").Split('|');
            var idPart = parts.Length > 0 ? parts[0] : "";
            var numericPart = parts.Length > 1 ? parts[1] : "";
            string query;
            if (candidate.Id.StartsWith("netease:", StringComparison.Ordinal)) query = "ncmMusicId=" + Enc(IdTail(candidate.Id));
            else if (candidate.Id.StartsWith("qq:", StringComparison.Ordinal)) query = "qqMusicId=" + Enc(numericPart.Length > 0 ? numericPart : idPart);
            else return null;
            var text = LyricsHttp.Get("https://api.amll.dev/v1/lyrics/get?" + query, null, 8000);
            var json = Json.ParseObject(text);
            if (json == null || Json.Long(json, "status") != 200) return null;
            var data = json.TryGetValue("data", out var d) ? d as Dictionary<string, object> : null;
            var lyrics = Json.Str(data, "lyrics");
            if (!lyrics.Contains("<tt")) return null;
            var lines = LyricsParser.ParseTtml(lyrics);
            if (lines.Count == 0) return null;
            return new LyricDoc { Source = "AMLL DB", Title = candidate.Title, Artist = candidate.Artist, Lines = lines };
        }

        private static string IdTail(string id)
        {
            var raw = id ?? "";
            var colon = raw.IndexOf(':');
            return colon < 0 ? "" : raw.Substring(colon + 1);
        }

        // ---- 聚合 ----

        private static readonly Func<string, long, List<LyricCandidate>>[] SearchSources =
        {
            SearchNetease,
            SearchQq,
            SearchKugou,
            SearchQishui,
            SearchLrclib,
        };

        /// <summary>并发跑五个源；每个源独立超时，失败/超时按空列表处理。</summary>
        public static List<LyricCandidate> SearchAll(string query, long durationMs, int timeoutMs = 15000)
        {
            var tasks = new Task<List<LyricCandidate>>[SearchSources.Length];
            for (var index = 0; index < SearchSources.Length; index += 1)
            {
                var source = SearchSources[index];
                tasks[index] = Task.Run(() =>
                {
                    try { return source(query, durationMs) ?? new List<LyricCandidate>(); }
                    catch { return new List<LyricCandidate>(); }
                });
            }
            try { Task.WaitAll(tasks, timeoutMs); } catch { /* 单个源异常不影响其它 */ }
            var merged = new List<LyricCandidate>();
            foreach (var task in tasks)
            {
                try
                {
                    if (task.IsCompleted && !task.IsFaulted && !task.IsCanceled)
                    {
                        var list = task.Result;
                        if (list != null) merged.AddRange(list);
                    }
                }
                catch { /* ignore */ }
            }
            return merged;
        }

        /// <summary>自动匹配用：每个来源按匹配分取前 10 首，再合并（对应 LyricRepo.searchAll）。</summary>
        public static List<LyricCandidate> SearchAllForTrack(string query, MediaTrack track, int timeoutMs = 20000)
        {
            var all = SearchAll(query, track != null ? track.Duration : 0, timeoutMs);
            var output = new List<LyricCandidate>();
            foreach (var group in all.GroupBy(item => item.Source ?? ""))
            {
                var ranked = group
                    .Select(item => new { Candidate = item, Score = Score(item, track).Score })
                    .OrderByDescending(item => item.Score)
                    .Take(AutoMatchSearchLimit)
                    .Select(item => item.Candidate);
                output.AddRange(ranked);
            }
            return output;
        }

        public static LyricDoc Fetch(LyricCandidate candidate)
        {
            if (candidate == null) return null;
            LyricDoc primary = null;
            try
            {
                if (candidate.Id.StartsWith("netease:", StringComparison.Ordinal)) primary = FetchNetease(candidate);
                else if (candidate.Id.StartsWith("qq:", StringComparison.Ordinal)) primary = FetchQq(candidate);
                else if (candidate.Id.StartsWith("kugou:", StringComparison.Ordinal)) primary = FetchKugou(candidate);
                else if (candidate.Id.StartsWith("qishui:", StringComparison.Ordinal)) primary = FetchQishui(candidate);
                else if (candidate.Id.StartsWith("lrclib:", StringComparison.Ordinal)) primary = FetchLrclib(candidate);
            }
            catch { primary = null; }
            if (primary != null && primary.WordLevel) return primary;
            LyricDoc amll = null;
            try { amll = FetchAmll(candidate); } catch { /* ignore */ }
            if (amll != null && amll.WordLevel) return amll;
            return primary ?? amll;
        }
    }

    /// <summary>汽水车机协议的最小匿名客户端：设备号、client token、公共读请求（QishuiSource.kt 的 QishuiApi）。</summary>
    internal static class QishuiApi
    {
        private const string Prefix = "/api/luna/v1/platform";
        private const string Ua = "LunaOpenSDK/1.0.10";
        private static readonly object Gate = new object();
        private static readonly object TokenGate = new object();
        private static string token;
        private static string deviceId;

        private static readonly string[][] Common =
        {
            new[] { "aid", "765213" },
            new[] { "app_id", "765213" },
            new[] { "app_name", "byte_autoservice_lite" },
            new[] { "version_code", "100010" },
            new[] { "version_name", "1.0.10" },
            new[] { "channel", "bydSong" },
            new[] { "sdk_aid", "753999" },
            new[] { "caller_name", "luna_open_sdk" },
            new[] { "sdk_version_code", "100000100" },
            new[] { "sdk_version_name", "0.0.1" },
            new[] { "sdk_channel", "Test" },
            new[] { "vehicle_type", "BYD" },
            new[] { "device_brand", "BYD" },
            new[] { "device_type", "BYD" },
            new[] { "device_platform", "android" },
            new[] { "resolution", "1920x1080" },
            new[] { "os_version", "13" },
            new[] { "ac", "wifi" },
        };

        private static Dictionary<string, string> Headers(params string[] pairs)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index + 1 < pairs.Length; index += 2) map[pairs[index]] = pairs[index + 1];
            return map;
        }

        private static byte[] RandomBytes(int count)
        {
            var bytes = new byte[count];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(bytes);
            return bytes;
        }

        private static string DeviceId()
        {
            lock (Gate)
            {
                if (!string.IsNullOrEmpty(deviceId)) return deviceId;
                var random = RandomBytes(19);
                var builder = new StringBuilder(19);
                builder.Append((char)('1' + random[0] % 9));
                for (var index = 1; index < 19; index += 1) builder.Append((char)('0' + random[index] % 10));
                deviceId = builder.ToString();
                return deviceId;
            }
        }

        private static string QueryParams()
        {
            var device = DeviceId();
            var values = new List<KeyValuePair<string, string>>();
            foreach (var pair in Common) values.Add(new KeyValuePair<string, string>(pair[0], pair[1]));
            values.Add(new KeyValuePair<string, string>("device_id", device));
            values.Add(new KeyValuePair<string, string>("did", device));
            values.Add(new KeyValuePair<string, string>("iid", device));
            values.Add(new KeyValuePair<string, string>("vehicle_id", "qishui-" + device));
            values.Add(new KeyValuePair<string, string>("_timestamp", (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000).ToString(CultureInfo.InvariantCulture)));
            var nonceBytes = RandomBytes(2);
            var nonce = ((nonceBytes[0] << 8) | nonceBytes[1]) & 0xFFFF;
            values.Add(new KeyValuePair<string, string>("_nonce", nonce.ToString(CultureInfo.InvariantCulture)));
            return string.Join("&", values.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
        }

        private static string GetToken() { lock (Gate) return token; }
        private static void SetToken(string value) { lock (Gate) token = value; }
        private static void ClearToken() { lock (Gate) token = null; }

        private static string EnsureToken()
        {
            var existing = GetToken();
            if (!string.IsNullOrEmpty(existing)) return existing;
            lock (TokenGate)
            {
                existing = GetToken();
                if (!string.IsNullOrEmpty(existing)) return existing;
                var url = "https://open.qishui.com" + Prefix + "/client/token/get/?" + QueryParams();
                var text = LyricsHttp.Get(url, Headers("User-Agent", Ua));
                var json = Json.ParseObject(text);
                if (json == null) return null;
                var value = Json.Str(json, "client_token");
                if (value.Length == 0)
                {
                    var data = json.TryGetValue("data", out var dv) ? dv as Dictionary<string, object> : null;
                    value = Json.Str(data, "client_token");
                }
                if (value.Length == 0) return null;
                SetToken(value);
                return value;
            }
        }

        public static Dictionary<string, object> Post(string path, string body)
        {
            for (var attempt = 0; attempt < 2; attempt += 1)
            {
                var cached = GetToken();
                var accessToken = !string.IsNullOrEmpty(cached) ? cached : EnsureToken();
                if (string.IsNullOrEmpty(accessToken)) return null;
                var url = "https://open.douyin.com" + Prefix + path + "?" + QueryParams();
                var text = LyricsHttp.PostJson(url, body, Headers("User-Agent", Ua, "access-token", accessToken));
                if (text == null)
                {
                    if (attempt == 0 && !string.IsNullOrEmpty(cached)) { ClearToken(); continue; }
                    return null;
                }
                var json = Json.ParseObject(text);
                if (json == null) return null;
                if (Json.Long(json, "err_no", 0) != 0)
                {
                    if (attempt == 0 && !string.IsNullOrEmpty(cached)) { ClearToken(); continue; }
                    return null;
                }
                return json;
            }
            return null;
        }
    }
}
