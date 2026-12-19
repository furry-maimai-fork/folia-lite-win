// shell/native/LyricsParser.cs
// 歌词解析：LRC / 逐字 LRC / KRC / YRC / QRC / TTML。移植自 LyricParser.kt / parser.mjs。

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FoliaLite.Native
{
    internal sealed class LyricWord
    {
        public string Text;
        public long Start;
        public long End;
    }

    internal sealed class LyricLine
    {
        public string Text;
        public long Start;
        public long End;
        public string Translation;
        public string Romanization;
        public List<LyricWord> Words = new List<LyricWord>();
    }

    internal sealed class LyricDoc
    {
        public string Source = "";
        public string Title = "";
        public string Artist = "";
        public List<LyricLine> Lines = new List<LyricLine>();
        public bool WordLevel => Lines.Any(line => line.Words != null && line.Words.Count > 1);
    }

    internal static class LyricsParser
    {
        private static readonly Regex TimeTag = new Regex(@"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);
        private static readonly Regex WordTag = new Regex(@"<(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?>", RegexOptions.Compiled);
        private static readonly Regex WordTagStrip = new Regex(@"<\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?>", RegexOptions.Compiled);

        public static long ToMs(string minute, string second, string fraction)
        {
            var m = long.TryParse(minute, out var parsedM) ? parsedM : 0;
            var s = long.TryParse(second, out var parsedS) ? parsedS : 0;
            var frac = fraction ?? "0";
            long millis;
            switch (frac.Length)
            {
                case 1: millis = (long.TryParse(frac, out var one) ? one : 0) * 100; break;
                case 2: millis = (long.TryParse(frac, out var two) ? two : 0) * 10; break;
                default: millis = long.TryParse((frac + "000").Substring(0, 3), out var three) ? three : 0; break;
            }
            return m * 60000 + s * 1000 + millis;
        }

        public static string DecodeEntities(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var value = text
                .Replace("&quot;", "\"")
                .Replace("&apos;", "'")
                .Replace("&#39;", "'")
                .Replace("&#x27;", "'")
                .Replace("&nbsp;", " ");
            value = Regex.Replace(value, @"&#(\d+);", match =>
            {
                return int.TryParse(match.Groups[1].Value, out var code) && code >= 0 && code <= 0x10FFFF ? char.ConvertFromUtf32(code) : match.Value;
            });
            value = Regex.Replace(value, @"&#x([0-9a-fA-F]+);", match =>
            {
                return int.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out var code) && code >= 0 && code <= 0x10FFFF ? char.ConvertFromUtf32(code) : match.Value;
            });
            return value.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&");
        }

        private sealed class Pending
        {
            public long TimeMs;
            public string Text;
            public List<LyricWord> Words;
        }

        public static List<LyricLine> ParseLrc(string raw, string translation = "", string romanization = "")
        {
            var pending = new List<Pending>();
            var translations = new Dictionary<long, string>();
            var romans = new Dictionary<long, string>();
            if (string.IsNullOrEmpty(raw)) return new List<LyricLine>();

            foreach (var sourceLine in raw.Replace("\r\n", "\n").Split('\n'))
            {
                var line = sourceLine.Trim();
                if (line.Length == 0) continue;
                var content = new StringBuilder();
                var stamps = new List<long>();
                var cursor = 0;
                var matches = TimeTag.Matches(line);
                if (matches.Count == 0) continue;
                foreach (Match match in matches)
                {
                    stamps.Add(ToMs(match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value));
                    cursor = match.Index + match.Length;
                }
                content.Append(line.Substring(cursor).Trim());
                var decoded = DecodeEntities(content.ToString());
                if (decoded.Length == 0) continue;
                var words = ParseWords(decoded);
                var plain = words.Count == 0 ? WordTagStrip.Replace(decoded, "") : string.Concat(words.Select(word => word.Text));
                if (string.IsNullOrWhiteSpace(plain)) continue;
                foreach (var stamp in stamps) pending.Add(new Pending { TimeMs = stamp, Text = plain, Words = words });
            }

            ParseSideLines(translation, translations);
            ParseSideLines(romanization, romans);

            var merged = new List<Pending>();
            var seen = new HashSet<long>();
            foreach (var entry in pending.OrderBy(item => item.TimeMs))
            {
                if (!seen.Add(entry.TimeMs)) continue;
                merged.Add(entry);
            }

            var lines = new List<LyricLine>();
            for (var index = 0; index < merged.Count; index += 1)
            {
                var entry = merged[index];
                var next = index + 1 < merged.Count
                    ? merged[index + 1].TimeMs
                    : entry.TimeMs + Math.Max(4000, (entry.Words.LastOrDefault()?.End ?? 0) - entry.TimeMs);
                var words = new List<LyricWord>();
                for (var wordIndex = 0; wordIndex < entry.Words.Count; wordIndex += 1)
                {
                    var word = entry.Words[wordIndex];
                    var end = wordIndex + 1 < entry.Words.Count ? entry.Words[wordIndex + 1].Start : next;
                    words.Add(new LyricWord { Text = word.Text, Start = word.Start, End = Math.Max(word.Start + 60, end) });
                }
                var lastEnd = words.Count > 0 ? words[words.Count - 1].End : next;
                lines.Add(new LyricLine
                {
                    Text = entry.Text,
                    Start = entry.TimeMs,
                    End = Math.Max(entry.TimeMs + 300, lastEnd),
                    Translation = translations.TryGetValue(entry.TimeMs, out var tr) ? tr : null,
                    Romanization = romans.TryGetValue(entry.TimeMs, out var ro) ? ro : null,
                    Words = words,
                });
            }
            return lines;
        }

        public static List<LyricWord> ParseWords(string content)
        {
            var result = new List<LyricWord>();
            if (string.IsNullOrEmpty(content) || content.IndexOf('<') < 0) return result;
            var matches = WordTag.Matches(content);
            if (matches.Count == 0) return result;
            for (var index = 0; index < matches.Count; index += 1)
            {
                var match = matches[index];
                var time = ToMs(match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value);
                var textStart = match.Index + match.Length;
                var textEnd = index + 1 < matches.Count ? matches[index + 1].Index : content.Length;
                if (textStart > textEnd) continue;
                var text = content.Substring(textStart, textEnd - textStart);
                if (text.Length == 0) continue;
                var end = index + 1 < matches.Count ? ToMs(matches[index + 1].Groups[1].Value, matches[index + 1].Groups[2].Value, matches[index + 1].Groups[3].Value) : time + 2000;
                result.Add(new LyricWord { Text = text, Start = time, End = Math.Max(time + 60, end) });
            }
            return result;
        }

        private static void ParseSideLines(string raw, Dictionary<long, string> into)
        {
            if (string.IsNullOrEmpty(raw)) return;
            foreach (var sourceLine in raw.Replace("\r\n", "\n").Split('\n'))
            {
                var match = TimeTag.Match(sourceLine);
                if (!match.Success) continue;
                var time = ToMs(match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value);
                var text = DecodeEntities(sourceLine.Substring(match.Index + match.Length).Trim());
                if (text.Length > 0) into[time] = text;
            }
        }

        public static List<LyricLine> ParseWordTimed(string raw, bool angleTags, bool relative)
        {
            var lines = new List<LyricLine>();
            if (string.IsNullOrWhiteSpace(raw)) return lines;
            var linePattern = new Regex(@"^\[(\d+),(\d+)](.*)$");
            var tagPattern = angleTags ? @"<(\d+),(\d+)(?:,\d+)?>" : @"\((\d+),(\d+)(?:,\d+)?\)";
            foreach (var sourceLine in raw.Replace("\uFEFF", "").Replace("\r\n", "\n").Split('\n'))
            {
                var line = sourceLine.Trim();
                var head = linePattern.Match(line);
                if (!head.Success) continue;
                var lineStart = long.TryParse(head.Groups[1].Value, out var parsedStart) ? parsedStart : 0;
                var lineDuration = long.TryParse(head.Groups[2].Value, out var parsedDuration) ? parsedDuration : 0;
                var body = head.Groups[3].Value;
                var tags = Regex.Matches(body, tagPattern);
                if (tags.Count == 0) continue;
                var words = new List<LyricWord>();
                var fullText = new StringBuilder();
                for (var index = 0; index < tags.Count; index += 1)
                {
                    var tag = tags[index];
                    var offset = long.TryParse(tag.Groups[1].Value, out var parsedOffset) ? parsedOffset : 0;
                    var duration = long.TryParse(tag.Groups[2].Value, out var parsedWordDuration) ? parsedWordDuration : 0;
                    var textStart = tag.Index + tag.Length;
                    var textEnd = index + 1 < tags.Count ? tags[index + 1].Index : body.Length;
                    if (textStart > textEnd) continue;
                    var text = body.Substring(textStart, textEnd - textStart);
                    if (text.Length == 0) continue;
                    var decoded = DecodeEntities(text);
                    var start = relative ? lineStart + offset : offset;
                    words.Add(new LyricWord { Text = decoded, Start = start, End = start + Math.Max(duration, 60) });
                    fullText.Append(decoded);
                }
                if (words.Count == 0 || string.IsNullOrWhiteSpace(fullText.ToString())) continue;
                var end = lineStart + Math.Max(Math.Max(lineDuration, words[words.Count - 1].End - lineStart), 500);
                lines.Add(new LyricLine { Text = fullText.ToString().Trim(), Start = lineStart, End = end, Words = words });
            }
            return lines.Count == 0 ? lines : Normalize(lines);
        }

        public static List<LyricLine> ParseYrc(string raw, string translation = "", string romanization = "") =>
            WithSides(ParseWordTimed(raw, false, false), translation, romanization);

        public static List<LyricLine> ParseQrc(string raw, string translation = "", string romanization = "") =>
            WithSides(ParseWordTimed(raw, false, false), translation, romanization);

        public static List<LyricLine> ParseKrc(string raw, string translation = "", string romanization = "") =>
            WithSides(ParseWordTimed(raw, true, true), translation, romanization);

        private static List<LyricLine> WithSides(List<LyricLine> lines, string translation, string romanization)
        {
            if (string.IsNullOrEmpty(translation) && string.IsNullOrEmpty(romanization)) return lines;
            var trans = ParseLrc(translation ?? "");
            var roman = ParseLrc(romanization ?? "");
            foreach (var line in lines)
            {
                line.Translation = trans.FirstOrDefault(item => Math.Abs(item.Start - line.Start) < 1000)?.Text;
                line.Romanization = roman.FirstOrDefault(item => Math.Abs(item.Start - line.Start) < 1000)?.Text;
            }
            return lines;
        }

        // ---- QRC（QQ 加密逐字；CipherLyric.kt 的 decodeQrc / parseQrcText 移植） ----

        public static List<LyricLine> DecodeQrc(string base64)
        {
            if (string.IsNullOrWhiteSpace(base64)) return null;
            byte[] bytes;
            try { bytes = Convert.FromBase64String(base64.Trim()); } catch { return null; }
            var plain = DecryptQrc(bytes);
            if (plain == null) return null;
            try { return ParseQrcText(Encoding.UTF8.GetString(plain)); } catch { return null; }
        }

        private static byte[] DecryptQrc(byte[] bytes)
        {
            var keys = new[]
            {
                new[] { "!@#)(*$%123ZXC!@!@#)(*$%", "DESede" },
                new[] { "!@#)(*$%123ZXC!@", "DES" },
                new[] { "1234567890123456", "DES" },
            };
            foreach (var entry in keys)
            {
                try
                {
                    var keyText = entry[0];
                    var algorithm = entry[1];
                    SymmetricAlgorithm cipher = algorithm == "DESede" ? (SymmetricAlgorithm)TripleDES.Create() : DES.Create();
                    using (cipher)
                    {
                        var length = algorithm == "DESede" ? 24 : 8;
                        var key = new byte[length];
                        var raw = Encoding.UTF8.GetBytes(keyText);
                        Array.Copy(raw, key, Math.Min(raw.Length, length));
                        cipher.Key = key;
                        cipher.Mode = CipherMode.ECB;
                        cipher.Padding = PaddingMode.PKCS7;
                        using (var decryptor = cipher.CreateDecryptor())
                        {
                            return decryptor.TransformFinalBlock(bytes, 0, bytes.Length);
                        }
                    }
                }
                catch { /* 换下一个 key */ }
            }
            return null;
        }

        public static List<LyricLine> ParseQrcText(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('[') < 0) return null;
            var lines = new List<LyricLine>();
            var linePattern = new Regex(@"\[(\d+),(\d+)]");
            foreach (var sourceLine in text.Replace("\r\n", "\n").Split('\n'))
            {
                var line = sourceLine.Trim();
                if (line.StartsWith("[ti:") || line.StartsWith("[ar:") || line.StartsWith("[al:") ||
                    line.StartsWith("[by:") || line.StartsWith("[offset:") || line.StartsWith("[language:")) continue;
                var head = linePattern.Match(line);
                if (!head.Success) continue;
                var start = long.TryParse(head.Groups[1].Value, out var parsedStart) ? parsedStart : 0;
                var duration = long.TryParse(head.Groups[2].Value, out var parsedDuration) ? parsedDuration : 0;
                var body = line.Substring(head.Index + head.Length);
                var plain = Regex.Replace(body, "<[^>]*>", "").Trim();
                if (string.IsNullOrWhiteSpace(plain)) continue;
                var words = new List<LyricWord>();
                var matches = Regex.Matches(body, @"<(\d+),(\d+),\d+>");
                for (var index = 0; index < matches.Count; index += 1)
                {
                    var match = matches[index];
                    var wordStart = long.TryParse(match.Groups[1].Value, out var parsedWordStart) ? parsedWordStart : start;
                    var wordDuration = long.TryParse(match.Groups[2].Value, out var parsedWordDuration) ? parsedWordDuration : 0;
                    var textStart = match.Index + match.Length;
                    var textEnd = index + 1 < matches.Count ? matches[index + 1].Index : body.Length;
                    if (textStart >= textEnd) continue;
                    var wordText = body.Substring(textStart, textEnd - textStart);
                    if (string.IsNullOrWhiteSpace(wordText)) continue;
                    words.Add(new LyricWord { Text = wordText, Start = wordStart, End = wordStart + Math.Max(wordDuration, 60) });
                }
                lines.Add(new LyricLine
                {
                    Text = plain,
                    Start = start,
                    End = start + Math.Max(duration, 500),
                    Words = words,
                });
            }
            return lines.Count == 0 ? null : Normalize(lines);
        }

        public static List<LyricLine> Normalize(List<LyricLine> lines)
        {
            var sorted = lines.Where(line => !string.IsNullOrWhiteSpace(line.Text)).OrderBy(line => line.Start).ToList();
            for (var index = 0; index < sorted.Count; index += 1)
            {
                var line = sorted[index];
                long? next = index + 1 < sorted.Count ? sorted[index + 1].Start : (long?)null;
                var end = next.HasValue && next.Value > line.Start ? next.Value : Math.Max(line.End, line.Start + 3200);
                line.End = Math.Max(line.Start + 200, end);
            }
            return sorted;
        }

        // ---- KRC ----

        private static readonly byte[] KrcKey =
        {
            0x40, 0x47, 0x61, 0x77, 0x5E, 0x32, 0x74, 0x47,
            0x51, 0x36, 0x31, 0x2D, 0xCE, 0xD2, 0x6E, 0x69,
        };

        public static List<LyricLine> DecodeKrc(string base64)
        {
            if (string.IsNullOrWhiteSpace(base64)) return null;
            byte[] bytes;
            try { bytes = Convert.FromBase64String(base64.Trim()); } catch { return null; }
            var offset = bytes.Length > 4 && Encoding.ASCII.GetString(bytes, 0, 4) == "krc1" ? 4 : 0;
            var payload = new byte[bytes.Length - offset];
            for (var index = 0; index < payload.Length; index += 1)
            {
                payload[index] = (byte)(bytes[offset + index] ^ KrcKey[index % KrcKey.Length]);
            }
            byte[] inflated;
            try
            {
                // 酷狗给的是 zlib（78 9C / 78 DA），DeflateStream 只吃裸 deflate，先跳过 2 字节头。
                var start = payload.Length > 2 && payload[0] == 0x78 ? 2 : 0;
                using (var input = new MemoryStream(payload, start, payload.Length - start))
                using (var deflate = new DeflateStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    deflate.CopyTo(output);
                    inflated = output.ToArray();
                }
            }
            catch
            {
                return null;
            }
            return ParseKrcText(Encoding.UTF8.GetString(inflated));
        }

        public static List<LyricLine> ParseKrcText(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('[') < 0) return null;
            var lines = new List<LyricLine>();
            var sides = ParseKrcLanguage(text);
            var linePattern = new Regex(@"\[(\d+),(\d+)]");
            foreach (var sourceLine in text.Replace("\r\n", "\n").Split('\n'))
            {
                if (sourceLine.StartsWith("krc1") || sourceLine.StartsWith("[id:") || sourceLine.StartsWith("[ar:") ||
                    sourceLine.StartsWith("[ti:") || sourceLine.StartsWith("[al:") || sourceLine.StartsWith("[by:") ||
                    sourceLine.StartsWith("[offset:") || sourceLine.StartsWith("[hash:")) continue;
                var head = linePattern.Match(sourceLine);
                if (!head.Success) continue;
                var start = long.TryParse(head.Groups[1].Value, out var parsedStart) ? parsedStart : 0;
                var duration = long.TryParse(head.Groups[2].Value, out var parsedDuration) ? parsedDuration : 0;
                var body = sourceLine.Substring(head.Index + head.Length);
                var plain = Regex.Replace(body, "<[^>]*>", "");
                if (string.IsNullOrWhiteSpace(plain)) continue;
                var words = new List<LyricWord>();
                var matches = Regex.Matches(body, @"<(\d+),(\d+),\d+>");
                for (var index = 0; index < matches.Count; index += 1)
                {
                    var match = matches[index];
                    var wordStart = (long.TryParse(match.Groups[1].Value, out var offset) ? offset : 0) + start;
                    var wordDuration = long.TryParse(match.Groups[2].Value, out var parsedWordDuration) ? parsedWordDuration : 0;
                    var textStart = match.Index + match.Length;
                    var textEnd = index + 1 < matches.Count ? matches[index + 1].Index : body.Length;
                    if (textStart >= textEnd) continue;
                    var wordText = body.Substring(textStart, textEnd - textStart);
                    if (string.IsNullOrWhiteSpace(wordText)) continue;
                    words.Add(new LyricWord { Text = wordText, Start = wordStart, End = wordStart + Math.Max(wordDuration, 60) });
                }
                lines.Add(new LyricLine
                {
                    Text = plain.Trim(),
                    Start = start,
                    End = start + Math.Max(duration, 500),
                    Translation = lines.Count < sides.Translations.Count && !string.IsNullOrWhiteSpace(sides.Translations[lines.Count]) ? sides.Translations[lines.Count] : null,
                    Romanization = lines.Count < sides.Romanizations.Count && !string.IsNullOrWhiteSpace(sides.Romanizations[lines.Count]) ? sides.Romanizations[lines.Count] : null,
                    Words = words,
                });
            }
            return lines.Count == 0 ? null : Normalize(lines);
        }

        private sealed class KrcSides
        {
            public List<string> Translations = new List<string>();
            public List<string> Romanizations = new List<string>();
        }

        private static KrcSides ParseKrcLanguage(string text)
        {
            var sides = new KrcSides();
            var match = Regex.Match(text, @"\[language:([^\]]*)]");
            if (!match.Success) return sides;
            try
            {
                var raw = Encoding.UTF8.GetString(Convert.FromBase64String(match.Groups[1].Value));
                var json = Json.ParseObject(raw);
                var content = Json.Arr(json, "content");
                if (content == null) return sides;
                foreach (var item in content)
                {
                    var track = item as Dictionary<string, object>;
                    if (track == null) continue;
                    var type = Json.Long(track, "type", -1);
                    var target = type == 1 ? sides.Translations : type == 0 ? sides.Romanizations : null;
                    if (target == null) continue;
                    var rows = Json.Arr(track, "lyricContent");
                    if (rows == null) continue;
                    foreach (var row in rows)
                    {
                        var parts = row as List<object>;
                        if (parts == null) continue;
                        target.Add(string.Concat(parts.Select(part => Convert.ToString(part) ?? "")));
                    }
                }
            }
            catch { /* 没有翻译轨 */ }
            return sides;
        }

        // ---- TTML ----

        public static List<LyricLine> ParseTtml(string raw)
        {
            var lines = new List<LyricLine>();
            if (string.IsNullOrEmpty(raw)) return lines;
            var pPattern = new Regex(@"<p\b([^>]*)>([\s\S]*?)</p>");
            var spanPattern = new Regex(@"<span\b([^>]*)>([\s\S]*?)</span>");
            var translationPattern = new Regex("<span\\b[^>]*(?:ttm:)?role\\s*=\\s*[\"']x-translation[\"'][^>]*>([\\s\\S]*?)</span>");
            var romanPattern = new Regex("<span\\b[^>]*(?:ttm:)?role\\s*=\\s*[\"']x-roman(?:ization)?[\"'][^>]*>([\\s\\S]*?)</span>");
            var roleSpanPattern = new Regex("<span\\b[^>]*(?:ttm:)?role\\s*=\\s*[\"'][^\"']+[\"'][^>]*>[\\s\\S]*?</span>");

            foreach (Match match in pPattern.Matches(raw))
            {
                var attrs = match.Groups[1].Value;
                var begin = TtmlTime(Attr(attrs, "begin"));
                if (!begin.HasValue) continue;
                var end = TtmlTime(Attr(attrs, "end")) ?? begin.Value + 3000;
                var fullBody = match.Groups[2].Value;
                var translation = Clean(translationPattern.Match(fullBody).Groups[1].Value);
                var romanization = Clean(romanPattern.Match(fullBody).Groups[1].Value);
                var body = roleSpanPattern.Replace(fullBody, "");
                var words = new List<LyricWord>();
                foreach (Match span in spanPattern.Matches(body))
                {
                    var spanAttrs = span.Groups[1].Value;
                    if (spanAttrs.Contains("x-translation") || spanAttrs.Contains("x-roman")) continue;
                    var spanBegin = TtmlTime(Attr(spanAttrs, "begin")) ?? begin.Value;
                    var spanEnd = TtmlTime(Attr(spanAttrs, "end")) ?? spanBegin + 200;
                    var text = Clean(span.Groups[2].Value, false);
                    if (text.Length > 0) words.Add(new LyricWord { Text = text, Start = spanBegin, End = spanEnd });
                }
                var lineText = Clean(body);
                if (lineText.Length == 0) lineText = string.Concat(words.Select(word => word.Text)).Trim();
                if (lineText.Length == 0) continue;
                lines.Add(new LyricLine
                {
                    Text = lineText,
                    Start = begin.Value,
                    End = Math.Max(end, begin.Value + 200),
                    Translation = string.IsNullOrWhiteSpace(translation) ? null : translation,
                    Romanization = string.IsNullOrWhiteSpace(romanization) ? null : romanization,
                    Words = words,
                });
            }
            return Normalize(lines);
        }

        private static string Attr(string attrs, string name)
        {
            var match = Regex.Match(attrs, name + "\\s*=\\s*\"([^\"]*)\"");
            return match.Success ? match.Groups[1].Value : null;
        }

        private static string Clean(string text, bool trim = true)
        {
            var cleaned = DecodeEntities(Regex.Replace(text ?? "", "<[^>]+>", ""));
            return trim ? cleaned.Trim() : cleaned;
        }

        private static long? TtmlTime(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var trimmed = value.Trim();
            if (trimmed.EndsWith("ms"))
            {
                return double.TryParse(trimmed.Substring(0, trimmed.Length - 2), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ms)
                    ? (long)ms : (long?)null;
            }
            if (trimmed.EndsWith("s"))
            {
                return double.TryParse(trimmed.Substring(0, trimmed.Length - 1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
                    ? (long)(seconds * 1000) : (long?)null;
            }
            var parts = trimmed.Split(':');
            if (parts.Length == 3)
            {
                var h = double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var hh) ? hh : 0;
                var m = double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mm) ? mm : 0;
                var s = double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ss) ? ss : 0;
                return (long)((h * 3600 + m * 60 + s) * 1000);
            }
            if (parts.Length == 2)
            {
                var m = double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mm) ? mm : 0;
                var s = double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ss) ? ss : 0;
                return (long)((m * 60 + s) * 1000);
            }
            return double.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value2)
                ? (long)(value2 * 1000) : (long?)null;
        }
    }
}