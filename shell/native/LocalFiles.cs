// shell/native/LocalFiles.cs
// 本地文件：字体 / 视频 / 图片 / 频谱音频。选完拷进 %APPDATA%\Folia-Lite-Win，页面走 /font /video /user /spectrum。

using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;

namespace FoliaLite.Native
{
    internal sealed class LocalFiles
    {
        private readonly string root;
        private readonly string fontDir;
        private readonly string videoDir;
        private readonly string userDir;
        private readonly string spectrumDir;

        public LocalFiles(string root)
        {
            this.root = root;
            fontDir = Path.Combine(root, "font");
            videoDir = Path.Combine(root, "video");
            userDir = Path.Combine(root, "user");
            spectrumDir = Path.Combine(root, "spectrum");
            foreach (var dir in new[] { fontDir, videoDir, userDir, spectrumDir }) Directory.CreateDirectory(dir);
        }

        public string FontDir => fontDir;
        public string VideoDir => videoDir;
        public string UserDir => userDir;
        public string SpectrumDir => spectrumDir;

        public static string PickFile(string title, string filter, bool multi = false)
        {
            using (var dialog = new OpenFileDialog())
            {
                dialog.Title = title;
                dialog.Filter = filter;
                dialog.Multiselect = multi;
                dialog.RestoreDirectory = true;
                if (dialog.ShowDialog() != DialogResult.OK) return null;
                return dialog.FileName;
            }
        }

        public string FontAsset()
        {
            var files = Directory.GetFiles(fontDir, "font.*");
            if (files.Length == 0) return "{}";
            var file = files[0];
            var info = new FileInfo(file);
            return new JsonObjectBuilder()
                .Bool("ok", true)
                .Str("name", info.Name)
                .Str("path", info.Name)
                .Num("size", info.Length)
                .ToString();
        }

        public void ClearFont()
        {
            foreach (var file in Directory.GetFiles(fontDir)) try { File.Delete(file); } catch { }
        }

        public void SaveFont(string source, out string result)
        {
            ClearFont();
            var name = "font" + Path.GetExtension(source).ToLowerInvariant();
            var target = Path.Combine(fontDir, name);
            File.Copy(source, target, true);
            var info = new FileInfo(target);
            result = new JsonObjectBuilder()
                .Bool("ok", true)
                .Str("name", Path.GetFileName(source))
                .Str("path", name)
                .Num("size", info.Length)
                .ToString();
        }

        public string VideoAsset()
        {
            var files = Directory.GetFiles(videoDir, "video.*");
            if (files.Length == 0) return "{}";
            var file = files[0];
            var info = new FileInfo(file);
            return new JsonObjectBuilder()
                .Bool("ok", true)
                .Str("name", info.Name)
                .Str("path", info.Name)
                .Num("size", info.Length)
                .ToString();
        }

        public void ClearVideo()
        {
            foreach (var file in Directory.GetFiles(videoDir)) try { File.Delete(file); } catch { }
        }

        public void SaveVideo(string source, out string result)
        {
            ClearVideo();
            var name = "video" + Path.GetExtension(source).ToLowerInvariant();
            var target = Path.Combine(videoDir, name);
            File.Copy(source, target, true);
            var info = new FileInfo(target);
            result = new JsonObjectBuilder()
                .Bool("ok", true)
                .Str("name", Path.GetFileName(source))
                .Str("path", name)
                .Num("size", info.Length)
                .ToString();
        }

        public string Cappella(string kind)
        {
            var prefix = (kind ?? "avatars") + "-";
            var items = new JsonArrayBuilder();
            foreach (var file in Directory.GetFiles(userDir))
            {
                var name = Path.GetFileName(file);
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                items.Raw(new JsonObjectBuilder().Str("name", name).Str("path", name).ToString());
            }
            return items.ToString();
        }

        public void ClearCappella(string kind)
        {
            var prefix = (kind ?? "avatars") + "-";
            foreach (var file in Directory.GetFiles(userDir))
            {
                if (Path.GetFileName(file).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }

        public string SaveCappella(string kind, IEnumerable<string> sources)
        {
            var items = new JsonArrayBuilder();
            var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var index = 0;
            foreach (var source in sources)
            {
                index += 1;
                var name = (kind ?? "avatars") + "-" + stamp + "-" + index + Path.GetExtension(source).ToLowerInvariant();
                var target = Path.Combine(userDir, name);
                try
                {
                    File.Copy(source, target, true);
                    items.Raw(new JsonObjectBuilder().Str("name", Path.GetFileName(source)).Str("path", name).ToString());
                }
                catch { }
            }
            return items.ToString();
        }

        public string SaveSpectrumAudio(string source, out string audioName)
        {
            foreach (var file in Directory.GetFiles(spectrumDir)) try { File.Delete(file); } catch { }
            audioName = "audio" + Path.GetExtension(source).ToLowerInvariant();
            File.Copy(source, Path.Combine(spectrumDir, audioName), true);
            return audioName;
        }

        public static string MimeOf(string file)
        {
            switch (Path.GetExtension(file).ToLowerInvariant())
            {
                case ".html": return "text/html; charset=utf-8";
                case ".js": return "text/javascript; charset=utf-8";
                case ".mjs": return "text/javascript; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".json": return "application/json; charset=utf-8";
                case ".png": return "image/png";
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".webp": return "image/webp";
                case ".gif": return "image/gif";
                case ".svg": return "image/svg+xml";
                case ".woff": return "font/woff";
                case ".woff2": return "font/woff2";
                case ".ttf": return "font/ttf";
                case ".otf": return "font/otf";
                case ".mp4": return "video/mp4";
                case ".webm": return "video/webm";
                case ".mkv": return "video/x-matroska";
                case ".mov": return "video/quicktime";
                case ".mp3": return "audio/mpeg";
                case ".m4a": return "audio/mp4";
                case ".wav": return "audio/wav";
                case ".flac": return "audio/flac";
                case ".ogg": return "audio/ogg";
                case ".wasm": return "application/wasm";
                default: return "application/octet-stream";
            }
        }
    }
}
