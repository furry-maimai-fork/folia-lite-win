// shell/native/SelfTest.cs
// 无界面自检：验证歌词解析与在线源（给 --selftest 用，输出到 %TEMP%\folia-lite-selftest.log）。

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace FoliaLite.Native
{
    internal static class SelfTest
    {
        public static void Run()
        {
            var log = new StringBuilder();
            void Line(string message) { log.AppendLine(message); }
            try
            {
                var cache = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest-lyrics");
                Directory.CreateDirectory(cache);
                var manager = new LyricsManager(cache, () => 0);

                Line("http probe:");
                foreach (var probe in new[]
                {
                    "https://music.163.com/api/search/get/web?s=%E4%B8%83%E9%87%8C%E9%A6%99&type=1&limit=1",
                    "https://c.y.qq.com/splcloud/fcgi-bin/smartbox_new.fcg?key=%E4%B8%83%E9%87%8C%E9%A6%99&format=json&inCharset=utf8&outCharset=utf-8",
                    "http://mobilecdn.kugou.com/api/v3/search/song?format=json&keyword=%E4%B8%83%E9%87%8C%E9%A6%99&page=1&pagesize=5&showtype=1",
                    "https://lrclib.net/api/search?q=%E4%B8%83%E9%87%8C%E9%A6%99",
                })
                {
                    var raw = LyricsHttp.Get(probe);
                    Line("  " + probe.Substring(0, Math.Min(48, probe.Length)) + " -> " + (raw == null ? "NULL" : raw.Length.ToString()));
                }
                Line("SecurityProtocol=" + System.Net.ServicePointManager.SecurityProtocol);
                var query = "七里香 周杰伦";
                Line("query=" + query);
                foreach (var source in new[]
                {
                    ("netease", (Func<List<LyricCandidate>>)(() => LyricsSources.SearchNetease(query, 299000))),
                    ("qq", () => LyricsSources.SearchQq(query, 299000)),
                    ("kugou", () => LyricsSources.SearchKugou(query, 299000)),
                    ("lrclib", () => LyricsSources.SearchLrclib(query, 299000)),
                })
                {
                    var list = source.Item2();
                    Line(source.Item1 + " results=" + list.Count + (list.Count > 0 ? " first=" + list[0].Title + " / " + list[0].Artist : ""));
                }

                var netease = LyricsSources.SearchNetease(query, 299000);
                if (netease.Count > 0)
                {
                    var doc = LyricsSources.FetchNetease(netease[0]);
                    Line("netease fetch: " + (doc == null ? "null" : doc.Source + " lines=" + doc.Lines.Count + " word=" + doc.WordLevel));
                    if (doc != null && doc.Lines.Count > 0) Line("  first line: " + doc.Lines[0].Start + " " + doc.Lines[0].Text);
                }

                var kugou = LyricsSources.SearchKugou(query, 299000);
                if (kugou.Count > 0)
                {
                    var doc = LyricsSources.FetchKugou(kugou[0]);
                    Line("kugou fetch: " + (doc == null ? "null" : doc.Source + " lines=" + doc.Lines.Count + " word=" + doc.WordLevel));
                    if (doc != null && doc.Lines.Count > 0)
                    {
                        var words = doc.Lines.SelectMany(line => line.Words).Count();
                        Line("  words=" + words + " first=" + doc.Lines[0].Text);
                    }
                }

                Line("manager.preview=" + manager.Preview(kugou.Count > 0 ? kugou[0].Id : "").Length);

                var track = new MediaTrack
                {
                    Key = "selftest-qilixiang",
                    Title = "七里香",
                    Artist = "周杰伦",
                    Album = "七里香",
                    Duration = 299000,
                };
                manager.SetTrack(track);
                var deadline = DateTime.UtcNow.AddSeconds(45);
                while (DateTime.UtcNow < deadline)
                {
                    var doc = Json.ParseObject(manager.DocJson());
                    var lines = Json.Arr(doc, "lines");
                    if (lines != null && lines.Count > 0) break;
                    if (manager.Status == "未找到歌词") break;
                    System.Threading.Thread.Sleep(300);
                }
                var final = Json.ParseObject(manager.DocJson());
                var finalLines = Json.Arr(final, "lines");
                Line("manager match: status=" + manager.Status + " lines=" + (finalLines == null ? 0 : finalLines.Count) + " manual=" + manager.Manual);
                Line("cache files=" + Directory.GetFiles(cache).Length);
            }
            catch (Exception error)
            {
                log.AppendLine("ERROR " + error);
            }
            var file = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest.log");
            File.WriteAllText(file, log.ToString(), Encoding.UTF8);
        }
    }
}