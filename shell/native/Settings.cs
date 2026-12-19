// shell/native/Settings.cs
// 本地设置：%APPDATA%\Folia-Lite-Win\settings.json。字段与安卓 Prefs 对齐。

using System;
using System.Collections.Generic;
using System.IO;

namespace FoliaLite.Native
{
    internal sealed class Settings
    {
        private readonly string file;
        private readonly Dictionary<string, object> values = new Dictionary<string, object>();

        public Settings(string root)
        {
            Root = root;
            Directory.CreateDirectory(root);
            file = Path.Combine(root, "settings.json");
            Load();
        }

        public string Root { get; private set; }

        private void Load()
        {
            try
            {
                var parsed = Json.ParseObject(File.ReadAllText(file));
                if (parsed != null)
                {
                    foreach (var pair in parsed) values[pair.Key] = pair.Value;
                }
            }
            catch { /* 第一次运行 */ }
        }

        public void Save()
        {
            try { File.WriteAllText(file, Json.Serialize(values)); } catch { }
        }

        public bool Flag(string key, bool fallback = false)
        {
            if (!values.TryGetValue(key, out var value) || value == null) return fallback;
            if (value is bool flag) return flag;
            return bool.TryParse(Convert.ToString(value), out var parsed) ? parsed : fallback;
        }

        public void SetFlag(string key, bool value) { values[key] = value; Save(); }

        public int Int(string key, int fallback = 0)
        {
            if (!values.TryGetValue(key, out var value) || value == null) return fallback;
            try { return Convert.ToInt32(value); } catch { return fallback; }
        }

        public void SetInt(string key, int value) { values[key] = value; Save(); }

        public double Double(string key, double fallback = 0)
        {
            if (!values.TryGetValue(key, out var value) || value == null) return fallback;
            try { return Convert.ToDouble(value); } catch { return fallback; }
        }

        public void SetDouble(string key, double value) { values[key] = value; Save(); }

        public string Str(string key, string fallback = "")
        {
            if (!values.TryGetValue(key, out var value) || value == null) return fallback;
            return value as string ?? Convert.ToString(value) ?? fallback;
        }

        public void SetStr(string key, string value) { values[key] = value ?? string.Empty; Save(); }

        public IDictionary<string, object> Map(string key)
        {
            if (values.TryGetValue(key, out var value) && value is Dictionary<string, object> map) return map;
            var created = new Dictionary<string, object>();
            values[key] = created;
            return created;
        }

        public void SetMap(string key, IDictionary<string, object> map) { values[key] = new Dictionary<string, object>(map); Save(); }
    }
}
