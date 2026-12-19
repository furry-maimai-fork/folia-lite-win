// shell/native/LanProtocol.cs
// LAN multi-device sync (Folia-Link v2) shared protocol helpers for Windows:
// private-network guards, LAN address enumeration, pair-link builder/parser, command tables,
// canonical JSON helpers, crypto random helpers and a dependency-free QR encoder (BMP data URL).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace FoliaLite.Native
{
    internal sealed class LanOptions
    {
        public int DiscoveryPort = 45870;
        public int PortStart = 45871;
        public int PortEnd = 45880;
        public string Platform = "win32";
        public int UdpWaitMs = 1300;
        public int ScanTimeoutMs = 420;
        public int PollMs = 700;
        public int ScanConcurrency = 32;
        public int ScanMaxWaitMs = 20000;
        public bool AutoScan = true;
    }

    internal sealed class LanInterfaceInfo
    {
        public string Name = "";
        public string Address = "";
        public string Netmask = "255.255.255.0";
        public string Broadcast = "";
        public string Network24 = "";
    }

    internal sealed class LanPairLink
    {
        public string Host = "";
        public int Port = 45871;
        public string Code = "";
        public string Name = "";
        public string DeviceId = "";
        public string Role = "host";
    }

    internal static class LanProtocol
    {
        public const int Proto = 2;
        public const string AppId = "folia-link";
        public const string Product = "folia-sync";
        public const string Magic = "sync";
        public const long CodeTtlMs = 5L * 60 * 1000;
        public const long PairWindowMs = 15L * 60 * 1000;
        public const long PairBlockMs = 60L * 1000;
        public const int PairMaxFailures = 5;
        public const long TokenTtlMs = 30L * 24 * 60 * 60 * 1000;
        public const int MaxTokens = 10;
        public const long ClientOnlineMs = 10000;
        public const int MaxCommands = 200;
        public const long CommandTtlMs = 120000;
        public const int MaxLyricsLines = 2000;
        public const int MaxLyricsWords = 400;
        public const int MaxBodyBytes = 512 * 1024;
        public const int MaxClientsList = 50;

        public static readonly string[] PermissionKeys =
        {
            "allowTransport", "allowVolume", "allowQueue", "allowLyrics", "allowTheme", "allowStyle", "allowPair",
        };

        public static readonly string[] CapabilityKeys =
        {
            "transport", "seek", "volume", "loop", "like", "queuePlayIndex", "queueShuffle", "styleWrite", "themeWrite", "lyricsWrite",
        };

        private static readonly Dictionary<string, string> CommandGroups = new Dictionary<string, string>
        {
            ["play"] = "transport", ["pause"] = "transport", ["toggle"] = "transport",
            ["next"] = "transport", ["prev"] = "transport", ["seek"] = "transport",
            ["seekLyric"] = "transport", ["loop"] = "transport", ["like"] = "transport",
            ["volume"] = "volume", ["mute"] = "volume",
            ["playIndex"] = "queue", ["shuffle"] = "queue",
            ["setLyrics"] = "lyrics", ["clearLyrics"] = "lyrics",
            ["setTheme"] = "theme",
            ["setStyle"] = "style", ["setBackground"] = "style", ["setIntensity"] = "style",
            ["setTuning"] = "style", ["resetStyle"] = "style", ["applyStyle"] = "style",
        };

        private static readonly Dictionary<string, string> CommandCapabilities = new Dictionary<string, string>
        {
            ["play"] = "transport", ["pause"] = "transport", ["toggle"] = "transport",
            ["next"] = "transport", ["prev"] = "transport", ["seek"] = "seek",
            ["seekLyric"] = "seek", ["loop"] = "loop", ["like"] = "like",
            ["volume"] = "volume", ["mute"] = "volume",
            ["playIndex"] = "queuePlayIndex", ["shuffle"] = "queueShuffle",
            ["setLyrics"] = "lyricsWrite", ["clearLyrics"] = "lyricsWrite",
            ["setTheme"] = "themeWrite",
            ["setStyle"] = "styleWrite", ["setBackground"] = "styleWrite", ["setIntensity"] = "styleWrite",
            ["setTuning"] = "styleWrite", ["resetStyle"] = "styleWrite", ["applyStyle"] = "styleWrite",
        };

        public static string CommandGroup(string cmd)
        {
            string group;
            return cmd != null && CommandGroups.TryGetValue(cmd, out group) ? group : null;
        }

        public static string CommandCapability(string cmd)
        {
            string cap;
            return cmd != null && CommandCapabilities.TryGetValue(cmd, out cap) ? cap : null;
        }

        public static string PermissionKeyForGroup(string group)
        {
            if (string.IsNullOrEmpty(group)) return "";
            return "allow" + char.ToUpperInvariant(group[0]) + group.Substring(1);
        }

        public static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        public static string RandomCode(RandomNumberGenerator rng, string previous = "")
        {
            var bytes = new byte[4];
            try
            {
                for (var attempt = 0; attempt < 20; attempt += 1)
                {
                    rng.GetBytes(bytes);
                    var value = BitConverter.ToUInt32(bytes, 0) % 1000000u;
                    var code = value.ToString("000000", CultureInfo.InvariantCulture);
                    if (code != previous) return code;
                }
            }
            catch { }
            return new Random().Next(0, 1000000).ToString("000000", CultureInfo.InvariantCulture);
        }

        /// <summary>24 random bytes, base64url without padding (32 chars) - matches Android LanHost token shape.</summary>
        public static string RandomToken(RandomNumberGenerator rng)
        {
            var bytes = new byte[24];
            rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public static string SanitizeName(string raw, string fallback, int max)
        {
            var text = (raw ?? "").Trim();
            var builder = new StringBuilder(text.Length);
            foreach (var ch in text)
            {
                if (!char.IsControl(ch)) builder.Append(ch);
            }
            text = builder.ToString().Trim();
            if (text.Length > max) text = text.Substring(0, max);
            return text.Length == 0 ? fallback : text;
        }

        public static string CleanClientId(string raw)
        {
            return ((raw ?? "").Trim()).Length > 64 ? raw.Trim().Substring(0, 64) : (raw ?? "").Trim();
        }

        public static string TrimTo(string raw, int max)
        {
            var value = raw ?? "";
            return value.Length > max ? value.Substring(0, max) : value;
        }

        /* ------------------------------------------------------------ private network guard */

        public static bool IsPrivateAddress(string address)
        {
            var value = (address ?? "").Trim();
            if (value.Length == 0) return false;
            var zone = value.IndexOf('%');
            if (zone >= 0) value = value.Substring(0, zone);
            if (value.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase)) value = value.Substring(7);
            if (value == "::1" || value == "localhost") return true;
            IPAddress parsed;
            if (!IPAddress.TryParse(value, out parsed)) return false;
            if (parsed.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = parsed.GetAddressBytes();
                return b[0] == 10 || b[0] == 127
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 169 && b[1] == 254);
            }
            if (parsed.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (parsed.IsIPv6LinkLocal || parsed.IsIPv6SiteLocal) return true;
                var b = parsed.GetAddressBytes();
                return (b[0] & 0xFE) == 0xFC; // fc00::/7 unique local
            }
            return false;
        }

        public static string NormalizeLoopback(IPAddress address)
        {
            if (address == null) return "";
            if (address.IsIPv4MappedToIPv6) return address.MapToIPv4().ToString();
            return address.ToString();
        }

        private static int PrivateRank(string address)
        {
            if (address.StartsWith("192.168.")) return 0;
            if (address.StartsWith("10.")) return 1;
            var parts = address.Split('.');
            if (parts.Length == 4 && parts[0] == "172")
            {
                int second;
                if (int.TryParse(parts[1], out second) && second >= 16 && second <= 31) return 2;
            }
            if (address.StartsWith("169.254.")) return 9;
            return 5;
        }

        private static bool IsLinkLocal(string address)
        {
            return address.StartsWith("169.254.");
        }

        public static List<LanInterfaceInfo> LanInterfaces(bool includeLinkLocal = false)
        {
            var result = new List<LanInterfaceInfo>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var props = nic.GetIPProperties();
                    foreach (var unicast in props.UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var address = unicast.Address.ToString();
                        if (!IsPrivateAddress(address)) continue;
                        if (!includeLinkLocal && IsLinkLocal(address)) continue;
                        int prefixLength;
                        try { prefixLength = unicast.PrefixLength; } catch { prefixLength = 24; }
                        var mask = unicast.IPv4Mask != null ? unicast.IPv4Mask.ToString() : "255.255.255.0";
                        if (unicast.IPv4Mask == null && prefixLength > 0 && prefixLength <= 32)
                        {
                            var n = prefixLength == 0 ? 0u : 0xFFFFFFFFu << (32 - prefixLength);
                            mask = new IPAddress(new[] { (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n }).ToString();
                        }
                        uint addressLong = IpToLong(address);
                        uint maskLong = IpToLong(mask);
                        var network = addressLong & maskLong;
                        var broadcast = network | ~maskLong;
                        result.Add(new LanInterfaceInfo
                        {
                            Name = nic.Name,
                            Address = address,
                            Netmask = mask,
                            Broadcast = LongToIp(broadcast),
                            Network24 = LongToIp(addressLong & 0xFFFFFF00u),
                        });
                    }
                }
            }
            catch { }
            return result;
        }

        public static uint IpToLong(string ip)
        {
            var parts = (ip ?? "").Split('.');
            uint value = 0;
            for (var i = 0; i < 4 && i < parts.Length; i += 1)
            {
                uint part;
                if (!uint.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out part)) return 0;
                value = (value << 8) | (part & 0xFF);
            }
            return value;
        }

        public static string LongToIp(uint value)
        {
            return ((value >> 24) & 255) + "." + ((value >> 16) & 255) + "." + ((value >> 8) & 255) + "." + (value & 255);
        }

        /// <summary>LAN IPv4 addresses, most-likely-home-network first, deduplicated.</summary>
        public static List<string> LanAddresses()
        {
            var entries = LanInterfaces()
                .Select(item => new { item.Address, Rank = PrivateRank(item.Address) })
                .OrderBy(item => item.Rank)
                .ThenBy(item => item.Address, StringComparer.Ordinal)
                .ToList();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<string>();
            foreach (var entry in entries)
            {
                if (seen.Add(entry.Address)) result.Add(entry.Address);
            }
            return result;
        }

        public static string PreferredAddress()
        {
            var list = LanAddresses();
            return list.Count > 0 ? list[0] : "127.0.0.1";
        }

        public static List<string> BroadcastTargets()
        {
            var set = new List<string>();
            Action<string> add = value =>
            {
                if (!string.IsNullOrEmpty(value) && !set.Contains(value)) set.Add(value);
            };
            add("255.255.255.255");
            add("127.0.0.1");
            foreach (var item in LanInterfaces())
            {
                if (!string.IsNullOrEmpty(item.Broadcast)) add(item.Broadcast);
            }
            return set;
        }

        /// <summary>HTTP fallback host table: each private NIC's /24 plus 127.0.0.1.</summary>
        public static List<string> ScanHosts()
        {
            var result = new List<string> { "127.0.0.1" };
            var seen = new HashSet<string>(StringComparer.Ordinal) { "127.0.0.1" };
            foreach (var item in LanInterfaces())
            {
                if (string.IsNullOrEmpty(item.Network24)) continue;
                for (var host = 1; host <= 254; host += 1)
                {
                    var ip = item.Network24 + "." + host;
                    if (seen.Add(ip)) result.Add(ip);
                }
            }
            return result;
        }

        /* ------------------------------------------------------------ pair link */

        public static string BuildLinkUrl(string host, int port, string code, string name, string deviceId)
        {
            return "https://dl.folia-ce.cn/#v=2&h=" + Uri.EscapeDataString(host ?? "")
                + "&p=" + port.ToString(CultureInfo.InvariantCulture)
                + "&c=" + Uri.EscapeDataString(code ?? "")
                + "&n=" + Uri.EscapeDataString(name ?? "")
                + "&d=" + Uri.EscapeDataString(deviceId ?? "")
                + "&r=host";
        }

        private static Dictionary<string, string> ParseQuery(string raw)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(raw)) return map;
            foreach (var pair in raw.Split('&'))
            {
                var index = pair.IndexOf('=');
                var key = index >= 0 ? pair.Substring(0, index) : pair;
                var value = index >= 0 ? pair.Substring(index + 1) : "";
                try { key = Uri.UnescapeDataString(key.Replace('+', ' ')); value = Uri.UnescapeDataString(value.Replace('+', ' ')); } catch { }
                map[key] = value;
            }
            return map;
        }

        /// <summary>Parse v2 https://...#v=2&amp;h=..&amp;p=..&amp;c=.. links and legacy ?h=&amp;p=&amp;c= links.</summary>
        public static LanPairLink ParsePairLink(string text)
        {
            var raw = (text ?? "").Trim();
            if (raw.Length == 0) return null;
            string query = null;
            var hash = raw.IndexOf('#');
            if (hash >= 0) query = raw.Substring(hash + 1);
            if (string.IsNullOrEmpty(query))
            {
                var question = raw.IndexOf('?');
                if (question >= 0) query = raw.Substring(question + 1);
                else if (raw.IndexOf('=') >= 0) query = raw;
            }
            if (string.IsNullOrEmpty(query)) return null;
            var map = ParseQuery(query);
            string host, code, portText;
            if (!map.TryGetValue("h", out host) || !map.TryGetValue("c", out code)) return null;
            map.TryGetValue("p", out portText);
            var port = 45871;
            if (!string.IsNullOrEmpty(portText)) int.TryParse(portText, out port);
            if (port < 1 || port > 65535) port = 45871;
            var link = new LanPairLink
            {
                Host = host.Trim(),
                Port = port,
                Code = new string((code ?? "").Where(char.IsDigit).ToArray()),
                Name = map.ContainsKey("n") ? map["n"] : "",
                DeviceId = map.ContainsKey("d") ? map["d"] : "",
                Role = map.ContainsKey("r") ? map["r"] : "host",
            };
            if (link.Host.Length == 0 || link.Code.Length == 0) return null;
            return link;
        }

        public static string DigitsOnly(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var builder = new StringBuilder(value.Length);
            foreach (var ch in value) if (ch >= '0' && ch <= '9') builder.Append(ch);
            return builder.ToString();
        }

        /* ------------------------------------------------------------ JSON value helpers */

        public static string Str(Dictionary<string, object> obj, string key, string fallback = "")
        {
            object value;
            if (obj == null || !obj.TryGetValue(key, out value) || value == null) return fallback;
            return value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture) ?? fallback;
        }

        public static long Long(Dictionary<string, object> obj, string key, long fallback = 0)
        {
            object value;
            if (obj == null || !obj.TryGetValue(key, out value) || value == null) return fallback;
            return ToLong(value, fallback);
        }

        public static double Num(Dictionary<string, object> obj, string key, double fallback = 0)
        {
            object value;
            if (obj == null || !obj.TryGetValue(key, out value) || value == null) return fallback;
            return ToDouble(value, fallback);
        }

        public static double ToDouble(object value, double fallback = 0)
        {
            if (value == null) return fallback;
            if (value is double) return (double)value;
            if (value is float) return (float)value;
            if (value is int) return (int)value;
            if (value is long) return (long)value;
            if (value is decimal) return (double)(decimal)value;
            double parsed;
            if (double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)) return parsed;
            return fallback;
        }

        public static long ToLong(object value, long fallback = 0)
        {
            if (value == null) return fallback;
            try { return Convert.ToInt64(value, CultureInfo.InvariantCulture); } catch { }
            double parsed;
            if (double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)) return (long)parsed;
            return fallback;
        }

        public static bool Flag(Dictionary<string, object> obj, string key, bool fallback = false)
        {
            object value;
            if (obj == null || !obj.TryGetValue(key, out value) || value == null) return fallback;
            return ToBool(value, fallback);
        }

        public static bool ToBool(object value, bool fallback = false)
        {
            if (value == null) return fallback;
            if (value is bool) return (bool)value;
            var text = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (text == null) return fallback;
            switch (text.Trim().ToLowerInvariant())
            {
                case "true": case "1": case "yes": case "on": return true;
                case "false": case "0": case "no": case "off": return false;
                default: return fallback;
            }
        }

        public static Dictionary<string, object> AsObject(object value)
        {
            return value as Dictionary<string, object>;
        }

        public static List<object> AsArray(object value)
        {
            return value as List<object>;
        }

        /// <summary>Object key order-independent canonical JSON for content comparisons (styleRev/themeRev etc.).</summary>
        public static string CanonicalJson(object value)
        {
            var builder = new StringBuilder();
            AppendCanonical(builder, value);
            return builder.ToString();
        }

        private static void AppendCanonical(StringBuilder builder, object value)
        {
            if (value == null) { builder.Append("null"); return; }
            var text = value as string;
            if (text != null) { builder.Append(Json.Quote(text)); return; }
            if (value is bool) { builder.Append((bool)value ? "true" : "false"); return; }
            if (value is long) { builder.Append(((long)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is int) { builder.Append(((int)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is double || value is float || value is decimal)
            {
                builder.Append(Json.Number(ToDouble(value)));
                return;
            }
            var map = value as Dictionary<string, object>;
            if (map != null)
            {
                builder.Append('{');
                var first = true;
                foreach (var key in map.Keys.OrderBy(item => item, StringComparer.Ordinal))
                {
                    if (!first) builder.Append(',');
                    first = false;
                    builder.Append(Json.Quote(key)).Append(':');
                    AppendCanonical(builder, map[key]);
                }
                builder.Append('}');
                return;
            }
            var list = value as List<object>;
            if (list != null)
            {
                builder.Append('[');
                for (var i = 0; i < list.Count; i += 1)
                {
                    if (i > 0) builder.Append(',');
                    AppendCanonical(builder, list[i]);
                }
                builder.Append(']');
                return;
            }
            var enumerable = value as System.Collections.IEnumerable;
            if (enumerable != null)
            {
                builder.Append('[');
                var first = true;
                foreach (var item in enumerable)
                {
                    if (!first) builder.Append(',');
                    first = false;
                    AppendCanonical(builder, item);
                }
                builder.Append(']');
                return;
            }
            builder.Append(Json.Quote(Convert.ToString(value, CultureInfo.InvariantCulture)));
        }

        public static Dictionary<string, object> CloneObject(Dictionary<string, object> value)
        {
            if (value == null) return null;
            return Json.ParseObject(Json.Serialize(value));
        }
    }

    /* =====================================================================================
     * Minimal synchronous HTTP helper for LAN (HttpWebRequest; no system proxy, no keep-alive).
     * ===================================================================================== */

    internal sealed class LanHttpResult
    {
        public int Status;
        public string Body = "";
        public string Error = "";
        public bool Ok { get { return Status >= 200 && Status < 300; } }
        public Dictionary<string, object> JsonObj { get { return Json.ParseObject(Body); } }
        public string ErrorCode
        {
            get
            {
                var obj = JsonObj;
                var error = obj == null ? "" : LanProtocol.Str(obj, "error");
                return error.Length > 0 ? error : (Status > 0 ? "http-" + Status : "network");
            }
        }
    }

    internal static class LanHttp
    {
        static LanHttp()
        {
            try
            {
                ServicePointManager.Expect100Continue = false;
                ServicePointManager.DefaultConnectionLimit = Math.Max(ServicePointManager.DefaultConnectionLimit, 64);
            }
            catch { }
        }

        public static LanHttpResult Request(string host, int port, string method, string path, string body, string token, int timeoutMs)
        {
            var result = new LanHttpResult();
            HttpWebRequest request = null;
            try
            {
                var address = host != null && host.IndexOf(':') >= 0 && !host.StartsWith("[") ? "[" + host + "]" : (host ?? "");
                var url = "http://" + address + ":" + port.ToString(CultureInfo.InvariantCulture) + path;
                request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = method ?? "GET";
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = timeoutMs;
                request.Proxy = null;
                request.KeepAlive = false;
                request.AllowAutoRedirect = false;
                request.Accept = "application/json";
                request.ServicePoint.Expect100Continue = false;
                if (!string.IsNullOrEmpty(token)) request.Headers["x-folia-token"] = token;
                if (body != null)
                {
                    var bytes = Encoding.UTF8.GetBytes(body);
                    request.ContentType = "application/json; charset=utf-8";
                    request.ContentLength = bytes.Length;
                    using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
                }
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    result.Status = (int)response.StatusCode;
                    using (var stream = response.GetResponseStream())
                    using (var reader = new StreamReader(stream ?? Stream.Null, Encoding.UTF8))
                    {
                        result.Body = reader.ReadToEnd();
                    }
                }
            }
            catch (WebException error)
            {
                var response = error.Response as HttpWebResponse;
                if (response != null)
                {
                    try
                    {
                        result.Status = (int)response.StatusCode;
                        using (var stream = response.GetResponseStream())
                        using (var reader = new StreamReader(stream ?? Stream.Null, Encoding.UTF8))
                        {
                            result.Body = reader.ReadToEnd();
                        }
                    }
                    catch { }
                    finally { try { response.Close(); } catch { } }
                }
                else
                {
                    result.Status = 0;
                    result.Error = error.Status == WebExceptionStatus.Timeout ? "timeout" : "unreachable";
                }
            }
            catch (Exception error)
            {
                result.Status = 0;
                result.Error = error.Message ?? "network";
            }
            return result;
        }
    }

    /* =====================================================================================
     * QR Code encoder (byte mode, ECC level L, versions 1..40), Nayuki-style implementation.
     * Renders a 1-bit BMP data URL so no imaging library is needed on .NET Framework 4.8.
     * ===================================================================================== */

    internal static class LanQr
    {
        private static readonly int[] EccPerBlockL =
        {
            -1, 7, 10, 15, 20, 26, 18, 20, 24, 30, 18, 20, 24, 26, 30, 22, 24, 28, 30, 28, 28, 28, 28, 30, 30, 26, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30,
        };

        private static readonly int[] NumBlocksL =
        {
            -1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4, 4, 4, 4, 4, 6, 6, 6, 6, 7, 8, 8, 9, 9, 10, 12, 12, 12, 13, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 24, 25,
        };

        private static int GetNumRawDataModules(int version)
        {
            var result = (16 * version + 128) * version + 64;
            if (version >= 2)
            {
                var numAlign = version / 7 + 2;
                result -= (25 * numAlign - 10) * numAlign - 55;
                if (version >= 7) result -= 36;
            }
            return result;
        }

        private static int GetNumDataCodewords(int version)
        {
            return GetNumRawDataModules(version) / 8 - EccPerBlockL[version] * NumBlocksL[version];
        }

        private static bool GetBit(int value, int index)
        {
            return ((value >> index) & 1) != 0;
        }

        private static void AppendBits(List<bool> bits, int value, int length)
        {
            for (var i = length - 1; i >= 0; i -= 1) bits.Add(((value >> i) & 1) != 0);
        }

        private static byte ReedSolomonMultiplyByte(int x, int y)
        {
            var z = 0;
            for (var i = 7; i >= 0; i -= 1)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }

        private static byte[] ReedSolomonComputeDivisor(int degree)
        {
            var result = new byte[degree];
            result[degree - 1] = 1;
            var root = 1;
            for (var i = 0; i < degree; i += 1)
            {
                for (var j = 0; j < degree; j += 1)
                {
                    result[j] = ReedSolomonMultiplyByte(result[j], root);
                    if (j + 1 < degree) result[j] ^= result[j + 1];
                }
                root = ReedSolomonMultiplyByte(root, 0x02);
            }
            return result;
        }

        private static byte[] ReedSolomonComputeRemainder(byte[] data, byte[] divisor)
        {
            var result = new byte[divisor.Length];
            foreach (var b in data)
            {
                var factor = b ^ result[0];
                Array.Copy(result, 1, result, 0, result.Length - 1);
                result[result.Length - 1] = 0;
                for (var i = 0; i < result.Length; i += 1)
                {
                    result[i] ^= ReedSolomonMultiplyByte(divisor[i], factor);
                }
            }
            return result;
        }

        private static byte[] AddEccAndInterleave(byte[] data, int version)
        {
            var numBlocks = NumBlocksL[version];
            var blockEccLen = EccPerBlockL[version];
            var rawCodewords = GetNumRawDataModules(version) / 8;
            var numShortBlocks = numBlocks - rawCodewords % numBlocks;
            var shortBlockLen = rawCodewords / numBlocks;

            var blocks = new byte[numBlocks][];
            var rsDiv = ReedSolomonComputeDivisor(blockEccLen);
            var k = 0;
            for (var i = 0; i < numBlocks; i += 1)
            {
                var datLen = shortBlockLen - blockEccLen + (i < numShortBlocks ? 0 : 1);
                var dat = new byte[datLen];
                Array.Copy(data, k, dat, 0, datLen);
                k += datLen;
                var ecc = ReedSolomonComputeRemainder(dat, rsDiv);
                var block = new byte[shortBlockLen + 1];
                Array.Copy(dat, 0, block, 0, datLen);
                Array.Copy(ecc, 0, block, block.Length - blockEccLen, blockEccLen);
                blocks[i] = block;
            }
            var result = new byte[rawCodewords];
            var index = 0;
            for (var i = 0; i < blocks[0].Length; i += 1)
            {
                for (var j = 0; j < blocks.Length; j += 1)
                {
                    if (i != shortBlockLen - blockEccLen || j >= numShortBlocks)
                    {
                        result[index] = blocks[j][i];
                        index += 1;
                    }
                }
            }
            return result;
        }

        private sealed class Matrix
        {
            public int Size;
            public bool[,] Modules;
            public bool[,] IsFunction;
            public Matrix(int size)
            {
                Size = size;
                Modules = new bool[size, size];
                IsFunction = new bool[size, size];
            }

            public void SetFunction(int x, int y, bool dark)
            {
                Modules[x, y] = dark;
                IsFunction[x, y] = true;
            }
        }

        private static int[] AlignmentPositions(int version)
        {
            if (version == 1) return new int[0];
            var numAlign = version / 7 + 2;
            var step = version == 32 ? 26 : (version * 4 + numAlign * 2 + 1) / (numAlign * 2 - 2) * 2;
            var result = new int[numAlign];
            result[0] = 6;
            for (int i = result.Length - 1, pos = version * 4 + 10; i >= 1; i -= 1, pos -= step) result[i] = pos;
            return result;
        }

        private static void DrawFinder(Matrix m, int cx, int cy)
        {
            for (var dy = -4; dy <= 4; dy += 1)
            {
                for (var dx = -4; dx <= 4; dx += 1)
                {
                    var x = cx + dx;
                    var y = cy + dy;
                    if (x < 0 || x >= m.Size || y < 0 || y >= m.Size) continue;
                    var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    m.SetFunction(x, y, dist != 2 && dist != 4);
                }
            }
        }

        private static void DrawAlignment(Matrix m, int cx, int cy)
        {
            for (var dy = -2; dy <= 2; dy += 1)
            {
                for (var dx = -2; dx <= 2; dx += 1)
                {
                    m.SetFunction(cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
                }
            }
        }

        private static void DrawFormatBits(Matrix m, int mask)
        {
            var data = (1 << 3) | mask; // ECC level L has format bits 01
            var rem = data;
            for (var i = 0; i < 10; i += 1) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            var bits = ((data << 10) | rem) ^ 0x5412;
            var size = m.Size;
            for (var i = 0; i <= 5; i += 1) m.SetFunction(8, i, GetBit(bits, i));
            m.SetFunction(8, 7, GetBit(bits, 6));
            m.SetFunction(8, 8, GetBit(bits, 7));
            m.SetFunction(7, 8, GetBit(bits, 8));
            for (var i = 9; i < 15; i += 1) m.SetFunction(14 - i, 8, GetBit(bits, i));
            for (var i = 0; i < 8; i += 1) m.SetFunction(size - 1 - i, 8, GetBit(bits, i));
            for (var i = 8; i < 15; i += 1) m.SetFunction(8, size - 15 + i, GetBit(bits, i));
            m.SetFunction(8, size - 8, true);
        }

        private static void DrawFunctionPatterns(Matrix m, int version)
        {
            var size = m.Size;
            for (var i = 0; i < size; i += 1)
            {
                m.SetFunction(6, i, i % 2 == 0);
                m.SetFunction(i, 6, i % 2 == 0);
            }
            DrawFinder(m, 3, 3);
            DrawFinder(m, size - 4, 3);
            DrawFinder(m, 3, size - 4);
            var positions = AlignmentPositions(version);
            var n = positions.Length;
            for (var i = 0; i < n; i += 1)
            {
                for (var j = 0; j < n; j += 1)
                {
                    if ((i == 0 && j == 0) || (i == 0 && j == n - 1) || (i == n - 1 && j == 0)) continue;
                    DrawAlignment(m, positions[i], positions[j]);
                }
            }
            DrawFormatBits(m, 0);
            if (version >= 7)
            {
                var rem = version;
                for (var i = 0; i < 12; i += 1) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
                var bits = (version << 12) | rem;
                for (var i = 0; i < 18; i += 1)
                {
                    var bit = GetBit(bits, i);
                    var a = size - 11 + i % 3;
                    var b = i / 3;
                    m.SetFunction(a, b, bit);
                    m.SetFunction(b, a, bit);
                }
            }
        }

        private static void DrawCodewords(Matrix m, byte[] data)
        {
            var size = m.Size;
            var i = 0;
            for (var right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (var vert = 0; vert < size; vert += 1)
                {
                    for (var j = 0; j < 2; j += 1)
                    {
                        var x = right - j;
                        var upward = ((right + 1) & 2) == 0;
                        var y = upward ? size - 1 - vert : vert;
                        if (!m.IsFunction[x, y] && i < data.Length * 8)
                        {
                            m.Modules[x, y] = GetBit(data[i >> 3], 7 - (i & 7));
                            i += 1;
                        }
                    }
                }
            }
        }

        private static bool MaskCondition(int mask, int x, int y)
        {
            switch (mask)
            {
                case 0: return (x + y) % 2 == 0;
                case 1: return y % 2 == 0;
                case 2: return x % 3 == 0;
                case 3: return (x + y) % 3 == 0;
                case 4: return (x / 3 + y / 2) % 2 == 0;
                case 5: return x * y % 2 + x * y % 3 == 0;
                case 6: return (x * y % 2 + x * y % 3) % 2 == 0;
                case 7: return ((x + y) % 2 + x * y % 3) % 2 == 0;
                default: return false;
            }
        }

        private static void ApplyMask(Matrix m, int mask)
        {
            for (var y = 0; y < m.Size; y += 1)
            {
                for (var x = 0; x < m.Size; x += 1)
                {
                    if (!m.IsFunction[x, y] && MaskCondition(mask, x, y)) m.Modules[x, y] = !m.Modules[x, y];
                }
            }
        }

        private static int PenaltyScore(Matrix m)
        {
            var size = m.Size;
            var result = 0;
            // N1: runs of 5+ same-color modules in rows and columns.
            for (var y = 0; y < size; y += 1)
            {
                var runColor = m.Modules[0, y];
                var runLen = 1;
                for (var x = 1; x < size; x += 1)
                {
                    if (m.Modules[x, y] == runColor) runLen += 1;
                    else
                    {
                        if (runLen >= 5) result += 3 + (runLen - 5);
                        runColor = m.Modules[x, y];
                        runLen = 1;
                    }
                }
                if (runLen >= 5) result += 3 + (runLen - 5);
            }
            for (var x = 0; x < size; x += 1)
            {
                var runColor = m.Modules[x, 0];
                var runLen = 1;
                for (var y = 1; y < size; y += 1)
                {
                    if (m.Modules[x, y] == runColor) runLen += 1;
                    else
                    {
                        if (runLen >= 5) result += 3 + (runLen - 5);
                        runColor = m.Modules[x, y];
                        runLen = 1;
                    }
                }
                if (runLen >= 5) result += 3 + (runLen - 5);
            }
            // N2: 2x2 blocks of same color.
            for (var y = 0; y < size - 1; y += 1)
            {
                for (var x = 0; x < size - 1; x += 1)
                {
                    var c = m.Modules[x, y];
                    if (c == m.Modules[x + 1, y] && c == m.Modules[x, y + 1] && c == m.Modules[x + 1, y + 1]) result += 3;
                }
            }
            // N3: finder-like pattern 1:1:3:1:1 with 4 light modules on either side.
            var pattern = new[] { true, false, true, true, true, false, true };
            for (var y = 0; y < size; y += 1)
            {
                for (var x = 0; x <= size - 7; x += 1)
                {
                    var match = true;
                    for (var k = 0; k < 7; k += 1) { if (m.Modules[x + k, y] != pattern[k]) { match = false; break; } }
                    if (!match) continue;
                    var before = true;
                    for (var k = 1; k <= 4; k += 1) { var xx = x - k; if (xx >= 0 && m.Modules[xx, y]) { before = false; break; } }
                    var after = true;
                    for (var k = 0; k < 4; k += 1) { var xx = x + 7 + k; if (xx < size && m.Modules[xx, y]) { after = false; break; } }
                    if (before || after) result += 40;
                }
            }
            for (var x = 0; x < size; x += 1)
            {
                for (var y = 0; y <= size - 7; y += 1)
                {
                    var match = true;
                    for (var k = 0; k < 7; k += 1) { if (m.Modules[x, y + k] != pattern[k]) { match = false; break; } }
                    if (!match) continue;
                    var before = true;
                    for (var k = 1; k <= 4; k += 1) { var yy = y - k; if (yy >= 0 && m.Modules[x, yy]) { before = false; break; } }
                    var after = true;
                    for (var k = 0; k < 4; k += 1) { var yy = y + 7 + k; if (yy < size && m.Modules[x, yy]) { after = false; break; } }
                    if (before || after) result += 40;
                }
            }
            // N4: balance of dark modules.
            var dark = 0;
            for (var y = 0; y < size; y += 1) for (var x = 0; x < size; x += 1) if (m.Modules[x, y]) dark += 1;
            var total = size * size;
            var k2 = (Math.Abs(dark * 20 - total * 10) + total - 1) / total;
            result += k2 * 10;
            return result;
        }

        /// <summary>Encode text into a QR matrix (ECC L, smallest version that fits); returns modules[x, y].</summary>
        public static bool[,] Encode(string text, int forcedMask = -1)
        {
            var bytes = Encoding.UTF8.GetBytes(text ?? "");
            var version = 1;
            for (; version <= 40; version += 1)
            {
                var capacityBits = GetNumDataCodewords(version) * 8;
                var countBits = version <= 9 ? 8 : 16;
                if (4 + countBits + bytes.Length * 8 <= capacityBits) break;
            }
            if (version > 40) throw new ArgumentException("QR payload too long");
            var dataCapacityBits = GetNumDataCodewords(version) * 8;
            var bits = new List<bool>(dataCapacityBits);
            AppendBits(bits, 0x4, 4);
            AppendBits(bits, bytes.Length, version <= 9 ? 8 : 16);
            foreach (var b in bytes) AppendBits(bits, b, 8);
            var terminator = Math.Min(4, dataCapacityBits - bits.Count);
            for (var i = 0; i < terminator; i += 1) bits.Add(false);
            while (bits.Count % 8 != 0) bits.Add(false);
            var usedBytes = bits.Count / 8;
            while (bits.Count < dataCapacityBits) bits.Add(false);
            var data = new byte[dataCapacityBits / 8];
            for (var i = 0; i < data.Length; i += 1)
            {
                var value = 0;
                for (var j = 0; j < 8; j += 1) value = (value << 1) | (bits[i * 8 + j] ? 1 : 0);
                data[i] = (byte)value;
            }
            for (int i = usedBytes, pad = 0xEC; i < data.Length; i += 1, pad ^= 0xEC ^ 0x11) data[i] = (byte)pad;

            var allCodewords = AddEccAndInterleave(data, version);
            var size = version * 4 + 17;
            Matrix best = null;
            var bestScore = int.MaxValue;
            for (var mask = 0; mask < 8; mask += 1)
            {
                if (forcedMask >= 0 && mask != forcedMask) continue;
                var m = new Matrix(size);
                DrawFunctionPatterns(m, version);
                DrawCodewords(m, allCodewords);
                ApplyMask(m, mask);
                DrawFormatBits(m, mask);
                var score = PenaltyScore(m);
                if (score < bestScore) { bestScore = score; best = m; }
            }
            return best.Modules;
        }

        /// <summary>Encode text as a black/white 1-bit BMP data URL (320px default).</summary>
        public static string EncodeBmpDataUrl(string text, int targetSize = 320, int quiet = 2)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(text)) return "";
                var modules = Encode(text);
                var count = modules.GetLength(0);
                var total = count + quiet * 2;
                var scale = Math.Max(2, targetSize / total);
                var pixels = total * scale;
                var rowBytes = ((pixels + 31) / 32) * 4;
                var imageBytes = rowBytes * pixels;
                var dataOffset = 14 + 40 + 8;
                var file = new byte[dataOffset + imageBytes];
                // BITMAPFILEHEADER
                file[0] = (byte)'B'; file[1] = (byte)'M';
                WriteU32(file, 2, (uint)(dataOffset + imageBytes));
                WriteU32(file, 10, (uint)dataOffset);
                // BITMAPINFOHEADER
                WriteU32(file, 14, 40);
                WriteU32(file, 18, (uint)pixels);
                WriteU32(file, 22, (uint)pixels);
                WriteU16(file, 26, 1);
                WriteU16(file, 28, 1);
                WriteU32(file, 30, 0);
                WriteU32(file, 34, (uint)imageBytes);
                WriteU32(file, 38, 2835);
                WriteU32(file, 42, 2835);
                WriteU32(file, 46, 2);
                WriteU32(file, 50, 2);
                // palette: index 0 = white, index 1 = dark (#101014)
                file[54] = 255; file[55] = 255; file[56] = 255; file[57] = 0;
                file[58] = 0x14; file[59] = 0x10; file[60] = 0x10; file[61] = 0;
                for (var py = 0; py < pixels; py += 1)
                {
                    var y = pixels - 1 - py; // bottom-up rows
                    var moduleRow = y / scale - quiet;
                    var rowOffset = dataOffset + py * rowBytes;
                    for (var px = 0; px < pixels; px += 1)
                    {
                        var moduleCol = px / scale - quiet;
                        var dark = moduleRow >= 0 && moduleRow < count && moduleCol >= 0 && moduleCol < count && modules[moduleCol, moduleRow];
                        if (!dark) continue;
                        var byteIndex = rowOffset + (px >> 3);
                        file[byteIndex] |= (byte)(0x80 >> (px & 7));
                    }
                }
                return "data:image/bmp;base64," + Convert.ToBase64String(file);
            }
            catch { return ""; }
        }

        private static void WriteU16(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
        }

        private static void WriteU32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
            buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
            buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
        }
    }
}
