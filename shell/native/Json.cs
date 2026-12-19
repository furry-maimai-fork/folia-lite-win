// shell/native/Json.cs
// 极简 JSON 工具：解析用内置 JavaScriptSerializer，输出用 StringBuilder 拼（state/lyric 每秒要生成好几次）。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Web.Script.Serialization;

namespace FoliaLite.Native
{
    internal static class Json
    {
        private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        public static object Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            try { return Normalize(Serializer.DeserializeObject(text)); } catch { return null; }
        }

        // JavaScriptSerializer 把数组解析成 object[]，其余代码都按 List<object> 用，这里统一转一次。
        private static object Normalize(object value)
        {
            if (value is object[] array)
            {
                var list = new List<object>(array.Length);
                foreach (var item in array) list.Add(Normalize(item));
                return list;
            }
            if (value is IDictionary<string, object> map)
            {
                var copy = new Dictionary<string, object>(map.Count);
                foreach (var pair in map) copy[pair.Key] = Normalize(pair.Value);
                return copy;
            }
            return value;
        }

        public static Dictionary<string, object> ParseObject(string text) => Parse(text) as Dictionary<string, object>;

        public static List<object> ParseArray(string text)
        {
            var value = Parse(text);
            return value as List<object>;
        }

        public static string Serialize(object value)
        {
            try { return Serializer.Serialize(value); } catch { return "null"; }
        }

        public static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var builder = new StringBuilder(value.Length + 8);
            foreach (var ch in value)
            {
                switch (ch)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\f': builder.Append("\\f"); break;
                    default:
                        if (ch < 0x20) builder.Append("\\u").Append(((int)ch).ToString("x4"));
                        else builder.Append(ch);
                        break;
                }
            }
            return builder.ToString();
        }

        public static string Quote(string value) => "\"" + Escape(value ?? string.Empty) + "\"";

        public static string Number(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return "0";
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

        public static string Bool(bool value) => value ? "true" : "false";

        public static string Str(Dictionary<string, object> obj, string key, string fallback = "")
        {
            if (obj == null || !obj.TryGetValue(key, out var value) || value == null) return fallback;
            return value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture) ?? fallback;
        }

        public static double Num(Dictionary<string, object> obj, string key, double fallback = 0)
        {
            if (obj == null || !obj.TryGetValue(key, out var value) || value == null) return fallback;
            try { return Convert.ToDouble(value, CultureInfo.InvariantCulture); } catch { return fallback; }
        }

        public static long Long(Dictionary<string, object> obj, string key, long fallback = 0)
        {
            if (obj == null || !obj.TryGetValue(key, out var value) || value == null) return fallback;
            try { return Convert.ToInt64(value, CultureInfo.InvariantCulture); } catch { return fallback; }
        }

        public static bool Flag(Dictionary<string, object> obj, string key, bool fallback = false)
        {
            if (obj == null || !obj.TryGetValue(key, out var value) || value == null) return fallback;
            if (value is bool flag) return flag;
            return bool.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var parsed) ? parsed : fallback;
        }

        public static List<object> Arr(Dictionary<string, object> obj, string key)
        {
            if (obj == null || !obj.TryGetValue(key, out var value)) return null;
            return value as List<object>;
        }
    }

    /// <summary>顺序拼 JSON 对象/数组，避免匿名类型和反射的开销。</summary>
    internal sealed class JsonObjectBuilder
    {
        private readonly StringBuilder builder = new StringBuilder(256);
        private bool first = true;

        public JsonObjectBuilder() { builder.Append('{'); }

        public JsonObjectBuilder Raw(string key, string rawJson)
        {
            if (!first) builder.Append(',');
            first = false;
            builder.Append(Json.Quote(key)).Append(':').Append(rawJson ?? "null");
            return this;
        }

        public JsonObjectBuilder Str(string key, string value) => Raw(key, Json.Quote(value));
        public JsonObjectBuilder Num(string key, double value) => Raw(key, Json.Number(value));
        public JsonObjectBuilder Num(string key, long value) => Raw(key, Json.Number(value));
        public JsonObjectBuilder Bool(string key, bool value) => Raw(key, value ? "true" : "false");
        public JsonObjectBuilder Null(string key) => Raw(key, "null");

        public override string ToString() => builder.ToString() + "}";
    }

    internal sealed class JsonArrayBuilder
    {
        private readonly StringBuilder builder = new StringBuilder(128);
        private bool first = true;

        public JsonArrayBuilder() { builder.Append('['); }

        public JsonArrayBuilder Raw(string rawJson)
        {
            if (!first) builder.Append(',');
            first = false;
            builder.Append(rawJson ?? "null");
            return this;
        }

        public override string ToString() => builder.ToString() + "]";
    }
}