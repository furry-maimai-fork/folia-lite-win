// shell/native/LyricSearchJobs.cs
// 手动歌词匹配的搜索任务：发起后轮询结果（移植自 Lite 2.3.5 LyricSearchJobs.kt）。
//
// 搜索结果先回来（封面先用 API 缓存 / 音源自带图 / 本地占位图），再并行通过初叶
// Meting API 补真实封面；每查到一张就更新快照，页面继续轮询就能逐张看到封面。
//
// `done` 表示搜索结果已经齐了；`coversPending` 表示后台还在补封面，页面要继续轮询。

using System;
using System.Collections.Generic;
using System.Threading;

namespace FoliaLite.Native
{
    internal sealed class LyricSearchJobs
    {
        /** 一次手动搜索最多补这么多张不同歌曲的封面，避免把公共接口打爆。 */
        private const int MaxCoverLookups = 48;
        private const int CoverThreads = 6;
        private const string EmptyPayload = "{\"done\":true,\"coversPending\":false,\"items\":[]}";
        private const string WaitingPayload = "{\"done\":false,\"coversPending\":false,\"items\":[]}";

        private readonly Func<string, MediaTrack, List<LyricCandidate>> searcher;
        private readonly object gate = new object();
        private readonly object publishLock = new object();
        private readonly Dictionary<int, string> results = new Dictionary<int, string>();
        private readonly SemaphoreSlim coverGate = new SemaphoreSlim(CoverThreads, CoverThreads);
        private int nextToken;
        private int latest;

        public LyricSearchJobs(Func<string, MediaTrack, List<LyricCandidate>> searcher)
        {
            this.searcher = searcher;
        }

        /** 发起一次搜索，返回轮询用的 token。旧 token 的快照会被丢弃。 */
        public int Start(string query, MediaTrack track)
        {
            var token = Interlocked.Increment(ref nextToken);
            Volatile.Write(ref latest, token);
            lock (gate)
            {
                results.Clear();
                results[token] = WaitingPayload;
            }
            var snapshot = track == null ? null : new MediaTrack
            {
                Key = track.Key ?? "",
                Title = track.Title ?? "",
                Artist = track.Artist ?? "",
                Album = track.Album ?? "",
                Duration = track.Duration,
            };
            var text = query ?? "";
            var worker = new Thread(() =>
            {
                List<LyricCandidate> candidates;
                try
                {
                    candidates = searcher != null ? searcher(text, snapshot) : new List<LyricCandidate>();
                }
                catch
                {
                    candidates = new List<LyricCandidate>();
                }
                if (candidates == null) candidates = new List<LyricCandidate>();
                if (!IsCurrent(token)) return;
                Publish(token, candidates, candidates.Count > 0);
                if (candidates.Count > 0) FillCovers(token, candidates);
            });
            worker.IsBackground = true;
            worker.Name = "lyric-search";
            worker.Start();
            return token;
        }

        /** 轮询结果；未知/已作废 token 返回 done:true 的空结果（与 Android 端一致）。 */
        public string Poll(int token)
        {
            lock (gate)
            {
                string value;
                return results.TryGetValue(token, out value) ? value : EmptyPayload;
            }
        }

        private bool IsCurrent(int token) => Volatile.Read(ref latest) == token;

        private void FillCovers(int token, List<LyricCandidate> candidates)
        {
            var targets = new List<LyricCandidate>();
            var seen = new HashSet<string>();
            foreach (var candidate in candidates)
            {
                if (candidate == null || string.IsNullOrWhiteSpace(candidate.Title)) continue;
                if (CoverRepo.CachedCover(candidate.Title, candidate.Artist) != null) continue;
                var key = (candidate.Title ?? "").Trim().ToLowerInvariant() + "|" + (candidate.Artist ?? "").Trim().ToLowerInvariant();
                if (!seen.Add(key)) continue;
                targets.Add(candidate);
                if (targets.Count >= MaxCoverLookups) break;
            }
            if (targets.Count == 0)
            {
                Publish(token, candidates, false);
                return;
            }
            var progress = new CoverProgress { Remaining = targets.Count };
            foreach (var target in targets)
            {
                var candidate = target;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    var acquired = false;
                    try
                    {
                        coverGate.Wait();
                        acquired = true;
                        if (IsCurrent(token)) CoverRepo.Lookup(candidate.Title, candidate.Artist);
                    }
                    catch { /* 查不到就保留占位图；CoverRepo 自己会记 miss，之后允许重试。 */ }
                    finally
                    {
                        if (acquired) coverGate.Release();
                        if (Interlocked.Decrement(ref progress.Remaining) == 0) Interlocked.Exchange(ref progress.Finished, 1);
                        PublishProgress(token, candidates, progress);
                    }
                });
            }
        }

        /** 用当前的封面缓存重新生成整份结果快照；新搜索开始后旧任务的快照直接丢弃。 */
        private void Publish(int token, List<LyricCandidate> candidates, bool coversPending)
        {
            lock (publishLock)
            {
                if (!IsCurrent(token)) return;
                lock (gate) results[token] = BuildPayload(candidates, coversPending);
            }
        }

        /** 每查完一张封面刷新一次。coversPending 在锁里读 finished，避免最后一个 false 被晚到的 true 覆盖。 */
        private void PublishProgress(int token, List<LyricCandidate> candidates, CoverProgress progress)
        {
            lock (publishLock)
            {
                if (!IsCurrent(token)) return;
                var pending = Volatile.Read(ref progress.Finished) == 0;
                lock (gate) results[token] = BuildPayload(candidates, pending);
            }
        }

        private static string BuildPayload(List<LyricCandidate> candidates, bool coversPending)
        {
            var items = new JsonArrayBuilder();
            foreach (var candidate in candidates)
            {
                if (candidate == null) continue;
                items.Raw(new JsonObjectBuilder()
                    .Str("id", candidate.Id ?? "")
                    .Str("source", candidate.Source ?? "")
                    .Str("title", candidate.Title ?? "")
                    .Str("artist", candidate.Artist ?? "")
                    .Str("album", candidate.Album ?? "")
                    .Num("duration", candidate.DurationMs)
                    .Bool("wordLevel", candidate.WordLevel)
                    .Str("cover", CoverOf(candidate))
                    .ToString());
            }
            return new JsonObjectBuilder()
                .Bool("done", true)
                .Bool("coversPending", coversPending)
                .Raw("items", items.ToString())
                .ToString();
        }

        /** 优先用新 API 查到的封面；还没查到时先显示音源自带封面，连自带的也没有才用本地占位图。 */
        private static string CoverOf(LyricCandidate candidate)
        {
            var cached = CoverRepo.CachedCover(candidate.Title, candidate.Artist);
            if (cached != null) return cached;
            if (!string.IsNullOrWhiteSpace(candidate.Cover)) return candidate.Cover;
            return CoverRepo.FallbackCover(candidate.Title);
        }

        private sealed class CoverProgress
        {
            public int Remaining;
            public int Finished;
        }
    }
}
