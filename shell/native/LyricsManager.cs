// shell/native/LyricsManager.cs
// 歌词状态机：换歌自动匹配、磁盘缓存、手动搜索/预览/应用、原生过滤。
// 移植自 Lite 2.3.5 的 LyricRepo.kt / LyricFilter.kt / LyricSearchJobs.kt。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace FoliaLite.Native
{
    // ---- LyricFilter.kt 的桌面移植 ----

    internal sealed class LyricFilterRule
    {
        public string Shape = "contains";
        public List<string> Words = new List<string>();
        public bool On = true;
    }

    internal sealed class LyricFilterSettings
    {
        public List<LyricFilterRule> Rules = new List<LyricFilterRule>();
        public string StaffPolicy = "smart";
        public double StaffMinDwellSeconds = 1.5;
        public string StaffAbsorbMode = "off";
        public string StaffPattern = "";

        public bool IsEmpty
        {
            get { return !Rules.Any(rule => rule.On && rule.Words.Count > 0) && StaffPolicy == "keep"; }
        }

        public bool SameAs(LyricFilterSettings other)
        {
            if (other == null) return false;
            if (!string.Equals(StaffPolicy, other.StaffPolicy, StringComparison.Ordinal)) return false;
            if (StaffMinDwellSeconds != other.StaffMinDwellSeconds) return false;
            if (!string.Equals(StaffAbsorbMode, other.StaffAbsorbMode, StringComparison.Ordinal)) return false;
            if (!string.Equals(StaffPattern, other.StaffPattern, StringComparison.Ordinal)) return false;
            if (Rules.Count != other.Rules.Count) return false;
            for (var index = 0; index < Rules.Count; index += 1)
            {
                var a = Rules[index];
                var b = other.Rules[index];
                if (a.On != b.On) return false;
                if (!string.Equals(a.Shape, b.Shape, StringComparison.Ordinal)) return false;
                if (a.Words.Count != b.Words.Count) return false;
                for (var wordIndex = 0; wordIndex < a.Words.Count; wordIndex += 1)
                {
                    if (!string.Equals(a.Words[wordIndex], b.Words[wordIndex], StringComparison.Ordinal)) return false;
                }
            }
            return true;
        }
    }

    internal static class LyricFilter
    {
        /** 内置的制作人员关键词（和上游 staffCredits 的常见词表对齐）。 */
        private static readonly string[] StaffKeys =
        {
            "作词", "作曲", "编曲", "制作人", "监制", "混音", "母带", "录音", "和声", "配唱",
            "吉他", "贝斯", "鼓", "键盘", "弦乐", "合声", "统筹", "企划", "出品", "发行",
            "词", "曲", "Lyrics", "Composer", "Arranger", "Producer", "Mix", "Master", "Recorded",
        };

        public static LyricFilterSettings Parse(string json)
        {
            var defaults = new LyricFilterSettings();
            if (string.IsNullOrWhiteSpace(json)) return defaults;
            try
            {
                var root = Json.ParseObject(json);
                if (root == null) return defaults;
                var rules = new List<LyricFilterRule>();
                var array = Json.Arr(root, "rules");
                if (array != null)
                {
                    foreach (var item in array)
                    {
                        var row = item as Dictionary<string, object>;
                        if (row == null) continue;
                        var rawWords = (Json.Str(row, "words") ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
                        var words = rawWords.Split('\n').Select(word => word.Trim()).Where(word => word.Length > 0).ToList();
                        if (words.Count == 0) continue;
                        var shape = Json.Str(row, "shape", "contains");
                        if (shape.Length == 0) shape = "contains";
                        rules.Add(new LyricFilterRule { Shape = shape, Words = words, On = Json.Flag(row, "on", true) });
                    }
                }
                var policy = Json.Str(root, "staffPolicy", "smart");
                if (policy.Length == 0) policy = "smart";
                var dwell = Json.Num(root, "staffMinDwellSeconds", 1.5);
                if (double.IsNaN(dwell) || double.IsInfinity(dwell)) dwell = 1.5;
                dwell = Math.Max(0.6, Math.Min(4.0, dwell));
                var absorb = Json.Str(root, "staffAbsorbMode", "off");
                if (absorb.Length == 0) absorb = "off";
                var pattern = Json.Str(root, "staffPattern", "");
                return new LyricFilterSettings
                {
                    Rules = rules,
                    StaffPolicy = policy,
                    StaffMinDwellSeconds = dwell,
                    StaffAbsorbMode = absorb,
                    StaffPattern = pattern,
                };
            }
            catch
            {
                return defaults;
            }
        }

        /** 过滤整份文档；没有规则时原样返回（保证 identity 不变，缓存与比较都不受影响）。 */
        public static LyricDoc Apply(LyricDoc doc, LyricFilterSettings settings)
        {
            if (doc == null || settings == null || settings.IsEmpty) return doc;
            var lines = DropRuleLines(doc.Lines ?? new List<LyricLine>(), settings.Rules);
            lines = ApplyStaffPolicy(lines, settings);
            if (lines.Count == doc.Lines.Count) return doc;
            return new LyricDoc { Source = doc.Source, Title = doc.Title, Artist = doc.Artist, Lines = lines };
        }

        private static List<LyricLine> DropRuleLines(List<LyricLine> lines, List<LyricFilterRule> rules)
        {
            var active = rules.Where(rule => rule.On && rule.Words.Count > 0).ToList();
            if (active.Count == 0) return lines;
            return lines.Where(line => !active.Any(rule => Matches(rule, line.Text))).ToList();
        }

        private static bool Matches(LyricFilterRule rule, string text)
        {
            var raw = (text ?? "").Trim();
            if (raw.Length == 0) return false;
            foreach (var word in rule.Words)
            {
                if (word == null) continue;
                switch (rule.Shape)
                {
                    case "starts": if (raw.StartsWith(word, StringComparison.Ordinal)) return true; break;
                    case "ends": if (raw.EndsWith(word, StringComparison.Ordinal)) return true; break;
                    case "whole": if (string.Equals(raw, word, StringComparison.Ordinal)) return true; break;
                    default: if (raw.IndexOf(word, StringComparison.Ordinal) >= 0) return true; break;
                }
            }
            return false;
        }

        /** 开头那一段制作人员信息：keep 保留、hide 删掉、smart 看前奏够不够放。 */
        private static List<LyricLine> ApplyStaffPolicy(List<LyricLine> lines, LyricFilterSettings settings)
        {
            if (settings.StaffPolicy == "keep") return lines;
            if (lines.Count == 0) return lines;
            Regex pattern = null;
            if (!string.IsNullOrWhiteSpace(settings.StaffPattern))
            {
                try { pattern = new Regex(settings.StaffPattern); } catch { pattern = null; }
            }
            Func<string, bool> isStaff = text =>
            {
                var raw = (text ?? "").Trim();
                if (raw.Length == 0) return false;
                if (pattern != null && pattern.IsMatch(raw)) return true;
                foreach (var key in StaffKeys)
                {
                    if (raw.StartsWith(key, StringComparison.Ordinal) || raw.Contains(key + "：") || raw.Contains(key + ":")) return true;
                }
                return false;
            };
            var end = 0;
            while (end < lines.Count && isStaff(lines[end].Text)) end += 1;
            if (end == 0) return lines;
            // 吸收相邻行：把紧跟其后、还没进入正片的那几行一起算进块里。
            if (settings.StaffAbsorbMode != "off")
            {
                var limit = settings.StaffAbsorbMode == "both" ? 2 : 1;
                var extra = 0;
                while (end + extra < lines.Count - 1 && extra < limit) extra += 1;
                end += extra;
            }
            // 整首都是署名信息（纯音乐 / 只有制作人员表的歌词）：后面没有正文可量「前奏」。
            if (end >= lines.Count)
            {
                return settings.StaffPolicy == "hide" ? new List<LyricLine>() : lines;
            }
            var windowSeconds = (lines[end].Start - lines[0].Start) / 1000.0;
            var needed = settings.StaffMinDwellSeconds * end;
            var keep = settings.StaffPolicy != "hide" && windowSeconds >= needed;
            return keep ? lines : lines.Skip(end).ToList();
        }
    }

    internal sealed class LyricsManager
    {
        private const int AutoMatchMinScore = 75;
        private const int WatchdogMs = 20000;
        private static readonly string[] SourceOrder = { "网易云音乐", "QQ 音乐", "酷狗音乐", "汽水音乐", "LRCLIB" };
        private const long MaxCacheBytes = 40L * 1024 * 1024;

        private readonly string cacheDir;
        private readonly Func<int> offsetProvider;
        private readonly object gate = new object();
        private readonly object candidateGate = new object();
        private readonly Dictionary<string, LyricCandidate> candidateCache = new Dictionary<string, LyricCandidate>();
        private readonly LyricSearchJobs jobs;

        private int revision;
        private string status = "等待播放";
        private bool manual;
        private bool matching;
        /** 过滤之前的文档；doc 永远是它套上规则之后的那份。 */
        private LyricDoc rawDoc;
        private LyricDoc doc;
        private LyricFilterSettings filterSettings = new LyricFilterSettings();
        private string matchedKey = "";
        private MediaTrack currentTrack;
        private int queueToken;
        private Timer watchdogTimer;

        public LyricsManager(string cacheDir, Func<int> offsetProvider)
        {
            this.cacheDir = cacheDir;
            this.offsetProvider = offsetProvider ?? (() => 0);
            try { Directory.CreateDirectory(cacheDir); } catch { }
            jobs = new LyricSearchJobs(RunManualSearch);
        }

        public int Revision { get { lock (gate) return revision; } }
        public string Status { get { lock (gate) return status; } }
        public bool Manual { get { lock (gate) return manual; } }

        private void Bump() { revision += 1; }

        private static MediaTrack Snapshot(MediaTrack track)
        {
            if (track == null) return null;
            return new MediaTrack
            {
                Key = track.Key ?? "",
                Title = track.Title ?? "",
                Artist = track.Artist ?? "",
                Album = track.Album ?? "",
                Duration = track.Duration,
            };
        }

        private MediaTrack CurrentTrackSnapshot()
        {
            lock (gate) { return Snapshot(currentTrack); }
        }

        private string CacheFile(MediaTrack track)
        {
            using (var sha = SHA1.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes((track != null ? track.Key : "") ?? ""));
                var builder = new StringBuilder(40);
                foreach (var b in hash) builder.Append(b.ToString("x2"));
                return Path.Combine(cacheDir, builder + ".json");
            }
        }

        private void RegisterCandidate(LyricCandidate candidate)
        {
            if (candidate == null || string.IsNullOrEmpty(candidate.Id)) return;
            lock (candidateGate) candidateCache[candidate.Id] = candidate;
        }

        private LyricCandidate FindCandidate(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            lock (candidateGate)
            {
                LyricCandidate found;
                if (candidateCache.TryGetValue(id, out found)) return found;
            }
            return null;
        }

        // ---- 自动匹配 ----

        public void SetTrack(MediaTrack track)
        {
            if (track == null)
            {
                lock (gate)
                {
                    if (currentTrack != null || doc != null || rawDoc != null || status != "等待播放" || manual || matching)
                    {
                        doc = null;
                        rawDoc = null;
                        manual = false;
                        matching = false;
                        status = "等待播放";
                        matchedKey = "";
                        currentTrack = null;
                        queueToken += 1;
                        Bump();
                    }
                }
                return;
            }
            MediaTrack snapshot;
            int token;
            lock (gate)
            {
                var key = track.Key ?? "";
                if (key.Length > 0 && key == matchedKey) return;
                snapshot = Snapshot(track);
                currentTrack = snapshot;
                matchedKey = key;
                manual = false;
                doc = null;
                rawDoc = null;
                matching = true;
                status = "匹配中…";
                Bump();
                token = ++queueToken;
            }
            ArmWatchdog(token);
            ThreadPool.QueueUserWorkItem(_ => RunMatch(snapshot, token));
        }

        private void ArmWatchdog(int token)
        {
            lock (gate)
            {
                if (token != queueToken) return;
                if (watchdogTimer != null)
                {
                    try { watchdogTimer.Dispose(); } catch { }
                    watchdogTimer = null;
                }
                try
                {
                    watchdogTimer = new Timer(_ => OnWatchdog(token), null, WatchdogMs, Timeout.Infinite);
                }
                catch { /* ignore */ }
            }
        }

        private void OnWatchdog(int token)
        {
            lock (gate)
            {
                if (token != queueToken || !matching || doc != null) return;
                matching = false;
                status = "未找到歌词，点重试或手动匹配";
                Bump();
            }
        }

        private void RunMatch(MediaTrack track, int token)
        {
            try
            {
                var cached = ReadCache(track);
                if (cached != null)
                {
                    ApplyDoc(cached, false, track.Key, token);
                    return;
                }
                var query = LyricsSources.BuildSearchQuery(track.Title, track.Artist, track.Album);
                var results = LyricsSources.SearchAllForTrack(query, track, 20000);
                if (!IsCurrent(token)) return;
                foreach (var candidate in results) RegisterCandidate(candidate);
                var picked = PickAndFetch(track, results, token);
                if (!IsCurrent(token)) return;
                if (picked == null)
                {
                    MarkNotFound(token);
                    return;
                }
                if (ApplyDoc(picked.Value.Doc, false, track.Key, token))
                {
                    WriteCache(track, picked.Value.Candidate, picked.Value.Doc);
                }
            }
            catch
            {
                if (!IsCurrent(token)) return;
                MarkNotFound(token);
            }
        }

        private bool IsCurrent(int token) { lock (gate) return token == queueToken; }

        private void MarkNotFound(int token)
        {
            lock (gate)
            {
                if (token != queueToken) return;
                doc = null;
                rawDoc = null;
                matching = false;
                manual = false;
                status = "未找到歌词";
                Bump();
            }
        }

        /** 装上整份文档（先存原始文档 rawDoc，再套当前过滤规则得到 doc）。返回是否真的装上了。 */
        private bool ApplyDoc(LyricDoc value, bool isManual, string trackKey, int token)
        {
            lock (gate)
            {
                // 迟到的结果不能盖掉更新一轮的匹配/手动选择（token 在 SetTrack/Apply/Retry/ClearManual 时递增）。
                if (token >= 0 && token != queueToken) return false;
                if (trackKey != null && currentTrack != null && currentTrack.Key != trackKey) return false;
                // 手动匹配是用户明确选的，不让自动结果覆盖（对应 LyricRepo.setDoc 的 manual 锁）。
                if (!isManual && manual) return false;
                if (value == null || value.Lines == null || value.Lines.Count == 0) return false;
                var clean = DecodeDoc(value);
                rawDoc = clean;
                doc = LyricFilter.Apply(clean, filterSettings);
                manual = isManual;
                matching = false;
                status = (clean.Source ?? "") + (clean.WordLevel ? " · 逐字" : "");
                Bump();
                return true;
            }
        }

        private (LyricCandidate Candidate, LyricDoc Doc)? PickAndFetch(MediaTrack track, List<LyricCandidate> results, int token)
        {
            var grouped = new Dictionary<string, List<LyricCandidate>>();
            foreach (var candidate in results)
            {
                if (candidate == null || string.IsNullOrWhiteSpace(candidate.Title)) continue;
                var source = candidate.Source ?? "";
                if (!grouped.TryGetValue(source, out var list))
                {
                    list = new List<LyricCandidate>();
                    grouped[source] = list;
                }
                list.Add(candidate);
            }
            var ordered = SourceOrder.Where(grouped.ContainsKey).Concat(grouped.Keys.Where(key => !SourceOrder.Contains(key)));
            var scored = new List<(LyricCandidate Candidate, MatchScoreResult Match)>();
            foreach (var source in ordered)
            {
                // 与 2.3.5 一致：每个来源先按分数取最高的一首，不可信或低于 75 分整个来源跳过。
                var entries = grouped[source]
                    .Select(candidate => (Candidate: candidate, Match: LyricsSources.Score(candidate, track)))
                    .OrderByDescending(entry => entry.Match.Score)
                    .ToList();
                if (entries.Count == 0) continue;
                var best = entries[0];
                if (best.Match.Reliable && best.Match.Score >= AutoMatchMinScore) scored.Add(best);
            }
            scored = scored
                .OrderByDescending(entry => entry.Match.Score)
                .ThenByDescending(entry => entry.Candidate.WordLevel)
                .ToList();
            if (scored.Count == 0) return null;
            var topScore = scored[0].Match.Score;
            (LyricCandidate Candidate, LyricDoc Doc)? bestResult = null;
            var bestScore = -1;
            foreach (var entry in scored)
            {
                if (!IsCurrent(token)) return bestResult;
                LyricDoc fetched = null;
                try { fetched = LyricsSources.Fetch(entry.Candidate); } catch { fetched = null; }
                if (fetched == null || fetched.Lines == null || fetched.Lines.Count < 2) continue;
                // 逐字结果只有在它属于最高分那一档时才直接采用；低分逐字先留着，继续找更高分的。
                if (fetched.WordLevel && entry.Match.Score == topScore) return (entry.Candidate, fetched);
                if (entry.Match.Score > bestScore)
                {
                    bestResult = (entry.Candidate, fetched);
                    bestScore = entry.Match.Score;
                }
            }
            return bestResult;
        }

        // ---- 文档序列化 ----

        private static string LinesJson(LyricDoc value)
        {
            var array = new JsonArrayBuilder();
            if (value != null && value.Lines != null)
            {
                foreach (var line in value.Lines) array.Raw(LineJson(line));
            }
            return array.ToString();
        }

        public static string LineJson(LyricLine line)
        {
            var builder = new JsonObjectBuilder()
                .Num("s", line.Start)
                .Num("e", line.End)
                .Str("t", line.Text ?? "");
            if (!string.IsNullOrEmpty(line.Translation)) builder.Str("tr", line.Translation);
            if (!string.IsNullOrEmpty(line.Romanization)) builder.Str("ro", line.Romanization);
            if (line.Words != null && line.Words.Count > 1)
            {
                var words = new JsonArrayBuilder();
                foreach (var word in line.Words)
                {
                    words.Raw(new JsonObjectBuilder().Str("t", word.Text ?? "").Num("s", word.Start).Num("e", word.End).ToString());
                }
                builder.Raw("w", words.ToString());
            }
            return builder.ToString();
        }

        public string DocJson()
        {
            var stats = CacheStats();
            lock (gate)
            {
                var builder = new JsonObjectBuilder()
                    .Num("rev", revision)
                    .Str("source", status)
                    .Bool("manual", manual)
                    .Num("cacheSize", stats.Size)
                    .Num("cacheCount", stats.Count)
                    .Bool("matching", matching)
                    .Num("offset", offsetProvider())
                    .Bool("wordLevel", doc != null && doc.WordLevel)
                    .Str("trackKey", currentTrack != null ? (currentTrack.Key ?? "") : "");
                return builder.Raw("lines", LinesJson(doc)).ToString();
            }
        }

        /** 过滤之前的文档（歌词过滤窗口的预览要用它，不然被删掉的行看不见）。 */
        public string RawDocJson()
        {
            lock (gate)
            {
                var raw = rawDoc;
                var builder = new JsonObjectBuilder()
                    .Num("rev", revision)
                    .Str("source", raw != null ? (raw.Source ?? "") : status)
                    .Bool("manual", manual)
                    .Bool("matching", matching)
                    .Num("offset", offsetProvider())
                    .Bool("wordLevel", raw != null && raw.WordLevel)
                    .Str("trackKey", currentTrack != null ? (currentTrack.Key ?? "") : "");
                return builder.Raw("lines", LinesJson(raw)).ToString();
            }
        }

        // ---- 手动匹配 ----

        private List<LyricCandidate> RunManualSearch(string query, MediaTrack track)
        {
            var effective = string.IsNullOrWhiteSpace(query) && track != null
                ? LyricsSources.BuildSearchQuery(track.Title, track.Artist, track.Album)
                : (query ?? "");
            var duration = track != null ? track.Duration : 0;
            var results = LyricsSources.SearchAll(effective, duration, 15000);
            foreach (var candidate in results) RegisterCandidate(candidate);
            if (track != null)
            {
                // 匹配窗口按分数从高到低排：打开窗口第一屏直接是匹配率最高的。
                results = results.OrderByDescending(candidate => LyricsSources.Score(candidate, track).Score).ToList();
            }
            return results;
        }

        /** 发起手动搜索任务（供 NativeBridge.startSearch 直接转发）；返回轮询 token。 */
        public int StartSearch(string query)
        {
            return jobs.Start(query, CurrentTrackSnapshot());
        }

        /** 轮询手动搜索任务（供 NativeBridge.pollSearch 直接转发）；返回 {done,coversPending,items[]}。 */
        public string PollSearch(int token)
        {
            return jobs.Poll(token);
        }

        /** 旧版同步搜索入口：仍返回候选字典列表（已带 cover/wordLevel），但不再负责异步补封面。 */
        public List<object> Search(string query)
        {
            var results = RunManualSearch(query, CurrentTrackSnapshot());
            return results.Where(item => !string.IsNullOrEmpty(item.Title)).Select(item => (object)new Dictionary<string, object>
            {
                ["id"] = item.Id,
                ["source"] = item.Source,
                ["title"] = item.Title,
                ["artist"] = item.Artist,
                ["album"] = item.Album,
                ["duration"] = item.DurationMs,
                ["wordLevel"] = item.WordLevel,
                ["cover"] = CoverOf(item),
            }).ToList();
        }

        /** 候选是否带封面：优先已查到的真封面，其次音源自带封面，最后本地占位图。 */
        private static string CoverOf(LyricCandidate candidate)
        {
            var cached = CoverRepo.CachedCover(candidate.Title, candidate.Artist);
            if (cached != null) return cached;
            if (!string.IsNullOrWhiteSpace(candidate.Cover)) return candidate.Cover;
            return CoverRepo.FallbackCover(candidate.Title);
        }

        public static LyricCandidate CandidateFromId(string id)
        {
            var raw = id ?? "";
            var colon = raw.IndexOf(':');
            if (colon <= 0) return null;
            var kind = raw.Substring(0, colon);
            var rest = raw.Substring(colon + 1);
            if (rest.Length == 0) return null;
            switch (kind)
            {
                case "netease": return new LyricCandidate { Id = raw, Source = "网易云音乐", Extra = rest };
                case "qq": return new LyricCandidate { Id = raw, Source = "QQ 音乐", Extra = rest };
                case "kugou": return new LyricCandidate { Id = raw, Source = "酷狗音乐", Extra = rest };
                case "qishui": return new LyricCandidate { Id = raw, Source = "汽水音乐", Extra = rest, WordLevel = true };
                case "lrclib": return new LyricCandidate { Id = raw, Source = "LRCLIB", Extra = rest };
                default: return null;
            }
        }

        public string Preview(string id)
        {
            var candidate = FindCandidate(id) ?? CandidateFromId(id);
            if (candidate == null) return "";
            LyricDoc fetched = null;
            try { fetched = LyricsSources.Fetch(candidate); } catch { fetched = null; }
            if (fetched == null || fetched.Lines == null || fetched.Lines.Count == 0) return "";
            return new JsonObjectBuilder()
                .Num("rev", 0)
                .Str("source", fetched.Source ?? "")
                .Bool("manual", false)
                .Bool("matching", false)
                .Num("offset", offsetProvider())
                .Bool("wordLevel", fetched.WordLevel)
                .Raw("lines", LinesJson(fetched))
                .ToString();
        }

        public void Apply(string id, MediaTrack track)
        {
            var candidate = FindCandidate(id) ?? CandidateFromId(id);
            if (candidate == null) return;
            var target = track != null ? Snapshot(track) : CurrentTrackSnapshot();
            if (target == null) return;
            int token;
            lock (gate)
            {
                currentTrack = target;
                matchedKey = target.Key ?? "";
                manual = true;
                matching = true;
                status = "匹配中…";
                token = ++queueToken;
                Bump();
            }
            LyricDoc fetched = null;
            try { fetched = LyricsSources.Fetch(candidate); } catch { fetched = null; }
            if (!IsCurrent(token)) return;
            if (fetched == null || fetched.Lines == null || fetched.Lines.Count < 2)
            {
                lock (gate)
                {
                    if (token != queueToken) return;
                    matching = false;
                    status = "该来源没有歌词";
                    Bump();
                }
                return;
            }
            // 把候选信息对齐到当前曲目（缓存文件名按 track.Key，时长用于缓存校验）。
            candidate.Title = target.Title;
            candidate.Artist = target.Artist;
            candidate.Album = target.Album;
            candidate.DurationMs = target.Duration;
            RegisterCandidate(candidate);
            if (ApplyDoc(fetched, true, target.Key, token)) WriteCache(target, candidate, fetched);
        }

        public void ClearManual(MediaTrack track)
        {
            MediaTrack target = track != null ? Snapshot(track) : null;
            lock (gate)
            {
                if (target == null) target = Snapshot(currentTrack);
                manual = false;
                doc = null;
                rawDoc = null;
                matching = false;
                status = "等待播放";
                matchedKey = "";
                queueToken += 1;
                Bump();
            }
            if (target == null) return;
            try { File.Delete(CacheFile(target)); } catch { }
            SetTrack(target);
        }

        /** 重新匹配当前正在播的这一首（丢掉旧文档，重新走一遍自动匹配）。 */
        public void Retry()
        {
            MediaTrack track;
            lock (gate)
            {
                track = Snapshot(currentTrack);
                if (track == null) return;
                matchedKey = "";
                queueToken += 1;
            }
            SetTrack(track);
        }

        /** 网页推来新的过滤规则：重新过滤现有文档，版本号加一，所有界面一起换。 */
        public void SetFilter(string json)
        {
            var next = LyricFilter.Parse(json);
            lock (gate)
            {
                if (next.SameAs(filterSettings)) return;
                filterSettings = next;
                var raw = rawDoc;
                if (raw == null) return;
                doc = LyricFilter.Apply(raw, next);
                Bump();
            }
        }

        // ---- 缓存 ----

        public (long Size, int Count) CacheStats()
        {
            long size = 0;
            var count = 0;
            try
            {
                foreach (var file in Directory.GetFiles(cacheDir))
                {
                    try { size += new FileInfo(file).Length; count += 1; } catch { }
                }
            }
            catch { /* ignore */ }
            return (size, count);
        }

        public void ClearCache()
        {
            try
            {
                foreach (var file in Directory.GetFiles(cacheDir)) File.Delete(file);
            }
            catch { /* ignore */ }
            lock (gate) Bump();
        }

        private LyricDoc ReadCache(MediaTrack track)
        {
            try
            {
                var file = CacheFile(track);
                if (!File.Exists(file)) return null;
                var json = Json.ParseObject(File.ReadAllText(file, Encoding.UTF8));
                if (json == null) return null;
                // 旧版缓存没有歌曲身份/没有版本号：宁可删掉重拉，也不能把错匹配的歌词再放出来。
                if (Json.Long(json, "version", 0) != 5)
                {
                    try { File.Delete(file); } catch { }
                    return null;
                }
                var cachedDuration = Json.Long(json, "trackDuration", 0);
                if (cachedDuration > 0 && track.Duration > 0 && Math.Abs(cachedDuration - track.Duration) > 10000) return null;
                var docJson = json.TryGetValue("doc", out var d) ? d as Dictionary<string, object> : null;
                if (docJson == null) return null;
                var lines = Json.Arr(docJson, "lines");
                if (lines == null || lines.Count == 0) return null;
                return new LyricDoc
                {
                    Source = Json.Str(docJson, "source"),
                    Title = Json.Str(docJson, "title"),
                    Artist = Json.Str(docJson, "artist"),
                    Lines = LinesFromJson(lines),
                };
            }
            catch
            {
                return null;
            }
        }

        private static List<LyricLine> LinesFromJson(List<object> list)
        {
            var lines = new List<LyricLine>();
            foreach (var item in list)
            {
                var row = item as Dictionary<string, object>;
                if (row == null) continue;
                var line = new LyricLine
                {
                    Start = Json.Long(row, "s"),
                    End = Json.Long(row, "e"),
                    Text = Json.Str(row, "t"),
                    Translation = Json.Str(row, "tr"),
                    Romanization = Json.Str(row, "ro"),
                };
                var words = Json.Arr(row, "w");
                if (words != null)
                {
                    foreach (var wordItem in words)
                    {
                        var word = wordItem as Dictionary<string, object>;
                        if (word == null) continue;
                        line.Words.Add(new LyricWord { Text = Json.Str(word, "t"), Start = Json.Long(word, "s"), End = Json.Long(word, "e") });
                    }
                }
                lines.Add(line);
            }
            return lines;
        }

        private void WriteCache(MediaTrack track, LyricCandidate candidate, LyricDoc value)
        {
            try
            {
                var docJson = new JsonObjectBuilder()
                    .Str("source", value.Source ?? "")
                    .Str("title", value.Title ?? "")
                    .Str("artist", value.Artist ?? "")
                    .Raw("lines", LinesJson(value))
                    .ToString();
                var payload = new JsonObjectBuilder()
                    .Num("version", 5)
                    .Str("key", track.Key ?? "")
                    .Str("trackTitle", track.Title ?? "")
                    .Str("trackArtist", track.Artist ?? "")
                    .Str("trackAlbum", track.Album ?? "")
                    .Num("trackDuration", track.Duration)
                    .Num("hits", 0)
                    .Str("savedAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))
                    .Str("candidateId", candidate != null ? (candidate.Id ?? "") : "")
                    .Raw("doc", docJson)
                    .ToString();
                File.WriteAllText(CacheFile(track), payload, new UTF8Encoding(false));
                PruneCache();
            }
            catch { /* ignore */ }
        }

        private void PruneCache()
        {
            try
            {
                var files = Directory.GetFiles(cacheDir).Select(file => new FileInfo(file)).OrderBy(file => file.LastWriteTimeUtc).ToList();
                var total = files.Sum(file => file.Length);
                foreach (var file in files)
                {
                    if (total <= MaxCacheBytes) break;
                    total -= file.Length;
                    try { file.Delete(); } catch { }
                }
            }
            catch { /* ignore */ }
        }

        /** 统一还原 XML/HTML 实体，避免 &apos; 之类原样进入歌词（对应 LyricRepo.decodeDoc）。 */
        private static LyricDoc DecodeDoc(LyricDoc value)
        {
            if (value == null) return null;
            var copy = new LyricDoc
            {
                Source = value.Source ?? "",
                Title = LyricsParser.DecodeEntities(value.Title ?? ""),
                Artist = LyricsParser.DecodeEntities(value.Artist ?? ""),
                Lines = new List<LyricLine>(),
            };
            foreach (var line in value.Lines ?? new List<LyricLine>())
            {
                if (line == null) continue;
                var copyLine = new LyricLine
                {
                    Text = LyricsParser.DecodeEntities(line.Text ?? ""),
                    Start = line.Start,
                    End = line.End,
                    Translation = line.Translation == null ? null : LyricsParser.DecodeEntities(line.Translation),
                    Romanization = line.Romanization == null ? null : LyricsParser.DecodeEntities(line.Romanization),
                    Words = new List<LyricWord>(),
                };
                if (line.Words != null)
                {
                    foreach (var word in line.Words)
                    {
                        if (word == null) continue;
                        copyLine.Words.Add(new LyricWord { Text = LyricsParser.DecodeEntities(word.Text ?? ""), Start = word.Start, End = word.End });
                    }
                }
                copy.Lines.Add(copyLine);
            }
            return copy;
        }
    }
}
