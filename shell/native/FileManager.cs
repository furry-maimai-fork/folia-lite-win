// shell/native/FileManager.cs
// 文件管理（对应 Android 2.3.5 LiteFileManager.kt 的 fsList / fsCopy / fsExtractMod /
// fsInspectModZip / fsZipMod / fsDelete / fsHasAllFilesAccess / fsRequestAllFilesAccess）。
//
// Windows 适配：
//   - 路径都是绝对 Windows 路径；fsList("")（或 "此电脑"）返回各就绪盘符，作为浏览根。
//   - 没有 Android 的 MANAGE_EXTERNAL_STORAGE：fsHasAllFilesAccess() 恒 true，授权请求是空操作。
//   - 复制 / 移动只允许合法模组目录（mod.json 里有非空 id），与 Android 行为一致。
//   - 删除 / 写入额外加护栏：只允许用户主目录、应用数据目录、临时目录、公共目录或非系统盘内的路径；
//     系统目录（Windows / Program Files / ProgramData / 回收站 / 系统卷信息等）、盘符根、用户主目录本身、
//     应用安装目录及其祖先一律拒绝，避免文件管理误删系统或自身文件。

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace FoliaLite.Native
{
    internal sealed class FileManager
    {
        private const string VirtualRoot = "此电脑";
        private const long MaxManifestBytes = 1024 * 1024;
        private const int MaxManifestChars = 1024 * 1024;
        private const int MaxZipDepth = 64;

        private static readonly string[] DriveProtectedNames =
        {
            "Windows", "Program Files", "Program Files (x86)", "ProgramData",
            "System Volume Information", "$Recycle.Bin", "Recovery", "Boot", "PerfLogs",
            "Config.Msi", "MSOCache", "Documents and Settings", "$WinREAgent", "$SysReset", "OneDriveTemp",
        };

        private sealed class Entry
        {
            public string Name;
            public string Path;
            public bool Dir;
            public long Size;
            public bool Mod;
            public bool Zip;
        }

        private readonly string dataRoot;
        private readonly string modsRoot;
        private readonly Mods mods;
        private readonly string userProfile;
        private readonly string tempRoot;
        private readonly string publicRoot;
        private readonly string systemDriveRoot;
        private readonly string installDir;
        private readonly List<string> allowedBases = new List<string>();
        private readonly List<string> hardProtected = new List<string>();
        private readonly List<string> noDeleteRoots = new List<string>();

        public FileManager(string dataRoot, Mods mods)
        {
            if (mods == null) throw new ArgumentNullException("mods");
            this.mods = mods;
            this.dataRoot = Normalize(dataRoot) ?? Normalize(mods.DataRoot) ?? "";
            modsRoot = Normalize(mods.PathRoot) ?? "";
            userProfile = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? "";
            tempRoot = Normalize(Path.GetTempPath()) ?? "";
            publicRoot = Normalize(Environment.GetEnvironmentVariable("PUBLIC"))
                ?? Normalize(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments)) ?? "";
            var systemDirectory = Normalize(Environment.SystemDirectory) ?? "";
            systemDriveRoot = Normalize(Path.GetPathRoot(systemDirectory) ?? "") ?? "";
            if (systemDriveRoot.Length == 0)
            {
                var systemDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "";
                systemDriveRoot = systemDrive.Length > 0 ? Normalize(systemDrive + "\\") ?? "" : "";
            }

            // 允许读写的用户区域：主目录 / 应用数据 / 临时目录 / 公共目录 / OneDrive / 非系统盘。
            AddBase(allowedBases, userProfile);
            AddBase(allowedBases, this.dataRoot);
            AddBase(allowedBases, tempRoot);
            AddBase(allowedBases, publicRoot);
            AddBase(allowedBases, Normalize(Environment.GetEnvironmentVariable("OneDrive")));
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!drive.IsReady) continue;
                        var type = drive.DriveType;
                        if (type != DriveType.Fixed && type != DriveType.Removable && type != DriveType.Network) continue;
                        var driveRoot = Normalize(drive.RootDirectory.FullName);
                        if (driveRoot == null) continue;
                        if (systemDriveRoot.Length > 0 && string.Equals(driveRoot, systemDriveRoot, StringComparison.OrdinalIgnoreCase)) continue;
                        AddBase(allowedBases, driveRoot);
                    }
                    catch { }
                }
            }
            catch { }

            // 任何写入 / 删除都不能碰的目录。
            AddBase(hardProtected, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
            AddBase(hardProtected, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)));
            AddBase(hardProtected, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)));
            AddBase(hardProtected, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)));
            AddBase(hardProtected, Normalize(Environment.GetEnvironmentVariable("ProgramData")));
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!drive.IsReady) continue;
                        var driveRoot = Normalize(drive.RootDirectory.FullName);
                        if (driveRoot == null) continue;
                        foreach (var name in DriveProtectedNames)
                        {
                            var candidate = Normalize(Path.Combine(driveRoot, name));
                            if (candidate != null && Directory.Exists(candidate)) AddBase(hardProtected, candidate);
                        }
                    }
                    catch { }
                }
            }
            catch { }
            var baseDir = Normalize(AppDomain.CurrentDomain.BaseDirectory);
            if (baseDir != null && baseDir.Length > 0
                && !(tempRoot.Length > 0 && Mods.IsSameOrInside(baseDir, tempRoot))
                && (File.Exists(Path.Combine(baseDir, "Folia-Lite.exe")) || Directory.Exists(Path.Combine(baseDir, "webdist"))))
            {
                installDir = baseDir;
                AddBase(hardProtected, baseDir);
            }

            // 这些目录本身以及它们的祖先不能删，但内部允许（例如 Documents\my-mod 可以删）。
            AddBase(noDeleteRoots, userProfile);
            AddBase(noDeleteRoots, this.dataRoot);
            AddBase(noDeleteRoots, modsRoot);
            AddBase(noDeleteRoots, tempRoot);
            AddBase(noDeleteRoots, publicRoot);
            var oneDriveRoot = Normalize(Environment.GetEnvironmentVariable("OneDrive"));
            AddBase(noDeleteRoots, oneDriveRoot);
            if (!string.IsNullOrEmpty(oneDriveRoot))
            {
                // 重定向到 OneDrive 的桌面 / 文档 / 下载等壳目录本身也不能删。
                foreach (var name in new[] { "Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos" })
                {
                    AddBase(noDeleteRoots, Normalize(Path.Combine(oneDriveRoot, name)));
                }
            }
            if (userProfile.Length > 0)
            {
                AddBase(noDeleteRoots, Normalize(Path.GetDirectoryName(userProfile) ?? ""));
                AddBase(noDeleteRoots, Normalize(Path.Combine(userProfile, "Downloads")));
                AddBase(noDeleteRoots, Normalize(Path.Combine(userProfile, "Links")));
                AddBase(noDeleteRoots, Normalize(Path.Combine(userProfile, "Contacts")));
                AddBase(noDeleteRoots, Normalize(Path.Combine(userProfile, "Searches")));
                AddBase(noDeleteRoots, Normalize(Path.Combine(userProfile, "Saved Games")));
                AddBase(noDeleteRoots, Normalize(Path.Combine(userProfile, "AppData")));
                AddBase(noDeleteRoots, Normalize(Path.Combine(userProfile, "AppData\\Local")));
                AddBase(noDeleteRoots, Normalize(Path.Combine(userProfile, "AppData\\LocalLow")));
                AddBase(noDeleteRoots, Normalize(Path.Combine(userProfile, "AppData\\Roaming")));
                AddBase(noDeleteRoots, Normalize(Path.Combine(userProfile, "AppData\\Local\\Temp")));
                AddBase(noDeleteRoots, Normalize(Path.Combine(userProfile, "AppData\\Local\\Programs")));
            }
            AddBase(noDeleteRoots, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.Desktop)));
            AddBase(noDeleteRoots, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)));
            AddBase(noDeleteRoots, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)));
            AddBase(noDeleteRoots, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)));
            AddBase(noDeleteRoots, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)));
            AddBase(noDeleteRoots, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.Favorites)));
            AddBase(noDeleteRoots, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)));
            AddBase(noDeleteRoots, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
            AddBase(noDeleteRoots, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments)));
            AddBase(noDeleteRoots, Normalize(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)));
            if (systemDriveRoot.Length > 0) AddBase(noDeleteRoots, Normalize(Path.Combine(systemDriveRoot, "Users")));
            if (installDir != null) AddBase(noDeleteRoots, Normalize(Path.GetDirectoryName(installDir) ?? ""));
        }

        public string ModsRoot => modsRoot;

        // ---- 基础路径工具 ----

        private static void AddBase(List<string> list, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            foreach (var existing in list)
            {
                if (string.Equals(existing, path, StringComparison.OrdinalIgnoreCase)) return;
            }
            list.Add(path);
        }

        private static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try { return Mods.TrimTrailingSeparators(Path.GetFullPath(path.Trim())); }
            catch { return null; }
        }

        private static bool TryAbsolute(string raw, out string full)
        {
            full = null;
            var text = (raw ?? "").Trim();
            if (text.Length == 0) return false;
            if (!Path.IsPathRooted(text)) return false;
            // 拒绝 C: / C:foo 这类盘符相对路径，只接受 C:\... 或 UNC。
            if (text.Length >= 2 && text[1] == ':' && (text.Length == 2 || (text[2] != '\\' && text[2] != '/'))) return false;
            full = Normalize(text);
            return full != null;
        }

        private static bool IsDriveRoot(string full)
        {
            try
            {
                var root = Path.GetPathRoot(full);
                if (string.IsNullOrEmpty(root)) return false;
                return string.Equals(Mods.TrimTrailingSeparators(full), Mods.TrimTrailingSeparators(root), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static bool IsVirtualRoot(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return true;
            var value = text.Trim();
            return string.Equals(value, VirtualRoot, StringComparison.Ordinal)
                || string.Equals(value, "This PC", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "PC", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "computer", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", StringComparison.OrdinalIgnoreCase);
        }

        private static string Error(string code, string message, string name = null)
        {
            var builder = new JsonObjectBuilder()
                .Bool("ok", false)
                .Str("code", code ?? "generic")
                .Str("error", message ?? "");
            if (name != null) builder.Str("name", name);
            return builder.ToString();
        }

        private static string EntriesJson(List<Entry> entries)
        {
            var array = new JsonArrayBuilder();
            foreach (var entry in entries)
            {
                array.Raw(new JsonObjectBuilder()
                    .Str("name", entry.Name)
                    .Str("path", entry.Path)
                    .Bool("dir", entry.Dir)
                    .Num("size", entry.Size)
                    .Bool("mod", entry.Mod)
                    .Bool("zip", entry.Zip)
                    .ToString());
            }
            return array.ToString();
        }

        private static int CompareEntries(Entry left, Entry right)
        {
            if (left.Dir != right.Dir) return left.Dir ? -1 : 1;
            var compared = string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
            return compared != 0 ? compared : string.CompareOrdinal(left.Name, right.Name);
        }

        private static bool IsModDir(string directory)
        {
            try
            {
                if (!Directory.Exists(directory)) return false;
                var manifest = Path.Combine(directory, "mod.json");
                if (!File.Exists(manifest)) return false;
                if (new FileInfo(manifest).Length > MaxManifestBytes) return false;
                var json = Json.ParseObject(File.ReadAllText(manifest).TrimStart('\uFEFF'));
                return json != null && !string.IsNullOrWhiteSpace(Json.Str(json, "id"));
            }
            catch { return false; }
        }

        // ---- 护栏 ----

        private bool IsUnderProtectedRoot(string full)
        {
            foreach (var root in hardProtected)
            {
                if (!string.IsNullOrEmpty(root) && Mods.IsSameOrInside(full, root)) return true;
            }
            return false;
        }

        private bool IsUnderOrAncestorOfProtectedRoot(string full)
        {
            foreach (var root in hardProtected)
            {
                if (string.IsNullOrEmpty(root)) continue;
                if (Mods.IsSameOrInside(full, root) || Mods.IsSameOrInside(root, full)) return true;
            }
            return false;
        }

        /// <summary>目标目录（以及往它下面新建的模组文件夹）是否允许写入：用户区域 / 非系统盘，且不在系统目录里。</summary>
        private bool IsAllowedWrite(string path)
        {
            var full = Normalize(path);
            if (full == null) return false;
            if (systemDriveRoot.Length > 0 && IsDriveRoot(full) && string.Equals(full, systemDriveRoot, StringComparison.OrdinalIgnoreCase)) return false;
            if (IsUnderProtectedRoot(full)) return false;
            foreach (var basis in allowedBases)
            {
                if (Mods.IsSameOrInside(full, basis)) return true;
            }
            return false;
        }

        /// <summary>删除 / 移动源路径是否允许：必须在用户区域内，且不是盘符根、受保护目录、用户壳目录本身或它们的祖先、系统文件。</summary>
        private bool IsAllowedDelete(string path)
        {
            var full = Normalize(path);
            if (full == null) return false;
            if (IsDriveRoot(full)) return false;
            if (IsUnderOrAncestorOfProtectedRoot(full)) return false;
            foreach (var root in noDeleteRoots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                // full == root，或 full 是 root 的祖先 → 不能删；root 内部的普通文件不受影响。
                if (Mods.IsSameOrInside(root, full)) return false;
            }
            foreach (var basis in allowedBases)
            {
                if (Mods.IsSameOrInside(full, basis)) return true;
            }
            return false;
        }

        // ---- fsList ----

        /// <summary>浏览目录；空路径 / "此电脑" 返回盘符列表，盘符的 parent 也是 "此电脑"。</summary>
        public string List(string path)
        {
            var requested = (path ?? "").Trim();
            if (IsVirtualRoot(requested)) return ListDrives();
            if (requested.Length == 2 && requested[1] == ':') requested += "\\";
            if (!Path.IsPathRooted(requested)) return Error("no_dir", "目录不存在");
            var full = Normalize(requested);
            if (full == null) return Error("no_dir", "目录不存在");
            var isModsRoot = modsRoot.Length > 0 && string.Equals(full, modsRoot, StringComparison.OrdinalIgnoreCase);
            if (isModsRoot) full = modsRoot;
            try
            {
                if (File.Exists(full)) return Error("not_dir", "不是目录");
                if (!Directory.Exists(full)) return Error("no_dir", "目录不存在");
            }
            catch { return Error("no_dir", "目录不存在"); }
            string[] children;
            try { children = Directory.GetFileSystemEntries(full); }
            catch (UnauthorizedAccessException) { return Error("no_read_permission", "没有读取权限"); }
            catch (DirectoryNotFoundException) { return Error("no_dir", "目录不存在"); }
            catch (PathTooLongException) { return Error("read_failed", "路径过长"); }
            catch (IOException) { return Error("read_failed", "读取失败"); }
            catch { return Error("read_failed", "读取失败"); }
            var entries = new List<Entry>(children.Length);
            foreach (var child in children)
            {
                try
                {
                    var attributes = File.GetAttributes(child);
                    var isDir = (attributes & FileAttributes.Directory) != 0;
                    var name = Path.GetFileName(child);
                    if (string.IsNullOrEmpty(name)) continue;
                    long size = 0;
                    if (!isDir)
                    {
                        try { size = new FileInfo(child).Length; } catch { size = 0; }
                    }
                    entries.Add(new Entry
                    {
                        Name = name,
                        Path = child,
                        Dir = isDir,
                        Size = size,
                        Mod = isDir && IsModDir(child),
                        Zip = !isDir && string.Equals(Path.GetExtension(name), ".zip", StringComparison.OrdinalIgnoreCase),
                    });
                }
                catch { /* 个别条目没权限/读不到属性就当没看到 */ }
            }
            entries.Sort(CompareEntries);
            string parent;
            if (IsDriveRoot(full)) parent = VirtualRoot;
            else
            {
                try { parent = Normalize(Path.GetDirectoryName(full) ?? "") ?? VirtualRoot; }
                catch { parent = VirtualRoot; }
            }
            return new JsonObjectBuilder()
                .Bool("ok", true)
                .Str("path", full)
                .Str("parent", parent)
                .Raw("entries", EntriesJson(entries))
                .ToString();
        }

        private string ListDrives()
        {
            var entries = new List<Entry>();
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!drive.IsReady) continue;
                        var name = drive.Name;
                        entries.Add(new Entry { Name = name, Path = name, Dir = true, Size = 0, Mod = false, Zip = false });
                    }
                    catch { }
                }
            }
            catch { }
            entries.Sort(CompareEntries);
            return new JsonObjectBuilder()
                .Bool("ok", true)
                .Str("path", VirtualRoot)
                .Str("parent", VirtualRoot)
                .Raw("entries", EntriesJson(entries))
                .ToString();
        }

        // ---- fsCopy（只复制 / 移动合法模组目录） ----

        public string Copy(string src, string dst, bool move)
        {
            string source, destination;
            if (!TryAbsolute(src, out source)) return Error("no_source", "源文件不存在");
            if (!TryAbsolute(dst, out destination)) return Error("dest_not_dir", "目标不是目录");
            if (!Directory.Exists(source))
            {
                return File.Exists(source) ? Error("copy_dir_only", "只能复制模组文件夹") : Error("no_source", "源文件不存在");
            }
            if (!Directory.Exists(destination)) return Error("dest_not_dir", "目标不是目录");
            if (!IsModDir(source)) return Error("not_mod", "不是有效模组：缺少 mod.json");
            if (Mods.IsSameOrInside(destination, source)) return Error("copy_into_self", "不能复制到自身内部");
            if (!IsAllowedWrite(destination)) return Error("protected_path", "不能写入受保护的系统路径");
            if (move && !IsAllowedDelete(source)) return Error("protected_path", "不能移动受保护的系统路径");
            var name = Path.GetFileName(source);
            if (string.IsNullOrEmpty(name)) return Error("copy_dir_only", "只能复制模组文件夹");
            var target = Normalize(Path.Combine(destination, name));
            if (target == null || !Mods.IsSameOrInside(target, destination)) return Error("copy_failed", "复制失败");
            if (Directory.Exists(target) || File.Exists(target)) return Error("dest_exists", "目标已存在：" + name, name);
            var created = false;
            try
            {
                var moved = false;
                if (move)
                {
                    try { Directory.Move(source, target); moved = true; }
                    catch (IOException) { moved = false; }
                    catch (UnauthorizedAccessException) { moved = false; }
                    if (!moved && (Directory.Exists(target) || File.Exists(target)))
                        return Error("dest_exists", "目标已存在：" + name, name);
                }
                if (!moved)
                {
                    created = true;
                    CopyTree(source, target);
                    if (move)
                    {
                        try { DeleteTree(source); }
                        catch (Exception deleteError)
                        {
                            // 复制已完成；删除源失败时保留副本，别把已复制的 target 也删了。
                            return Error("copy_failed", "已复制但删除源失败：" + (string.IsNullOrEmpty(deleteError.Message) ? "删除失败" : deleteError.Message));
                        }
                    }
                }
                return new JsonObjectBuilder().Bool("ok", true).Str("target", target).ToString();
            }
            catch (Exception error)
            {
                if (created) { try { if (Directory.Exists(target)) DeleteTree(target); } catch { } }
                return Error("copy_failed", string.IsNullOrEmpty(error.Message) ? "复制失败" : error.Message);
            }
        }

        private static void CopyTree(string from, string to)
        {
            var attributes = File.GetAttributes(from);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("不能复制链接目录");
            Directory.CreateDirectory(to);
            foreach (var file in Directory.GetFiles(from))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), false);
            }
            foreach (var child in Directory.GetDirectories(from))
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                CopyTree(child, Path.Combine(to, Path.GetFileName(child)));
            }
        }

        /// <summary>递归删除；遇到符号链接 / 目录联接只删链接本身，不跟进去删目标内容。</summary>
        private static void DeleteTree(string path)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if ((attributes & FileAttributes.Directory) != 0) Directory.Delete(path, false);
                else File.Delete(path);
                return;
            }
            if ((attributes & FileAttributes.Directory) == 0)
            {
                if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                File.Delete(path);
                return;
            }
            foreach (var file in Directory.GetFiles(path)) DeleteTree(file);
            foreach (var child in Directory.GetDirectories(path)) DeleteTree(child);
            try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
            Directory.Delete(path, false);
        }

        // ---- fsZipMod / fsInspectModZip / fsExtractMod ----

        public string ZipMod(string src, string dst)
        {
            string source, destination;
            if (!TryAbsolute(src, out source)) return Error("export_dir_only", "只能导出有效模组文件夹");
            if (!TryAbsolute(dst, out destination)) return Error("dest_not_dir", "目标不是目录");
            if (!Directory.Exists(source) || !IsModDir(source)) return Error("export_dir_only", "只能导出有效模组文件夹");
            var parent = Path.GetDirectoryName(source);
            if (string.IsNullOrEmpty(parent)) return Error("bad_mod_path", "模组路径无效");
            if (!Directory.Exists(destination)) return Error("dest_not_dir", "目标不是目录");
            if (!IsAllowedWrite(destination)) return Error("protected_path", "不能写入受保护的系统路径");
            if (Mods.IsSameOrInside(destination, source)) return Error("export_into_self", "不能导出到自身内部");
            var name = Path.GetFileName(source);
            if (string.IsNullOrEmpty(name)) return Error("bad_mod_path", "模组路径无效");
            var zipName = name + ".zip";
            var target = Normalize(Path.Combine(destination, zipName));
            if (target == null || !Mods.IsSameOrInside(target, destination)) return Error("bad_mod_path", "模组路径无效");
            if (File.Exists(target) || Directory.Exists(target)) return Error("dest_exists", "目标已存在：" + zipName, zipName);
            try
            {
                using (var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    AddZipFiles(archive, source, parent, 0);
                }
                return new JsonObjectBuilder().Bool("ok", true).Str("target", target).ToString();
            }
            catch (Exception error)
            {
                try { if (File.Exists(target)) File.Delete(target); } catch { }
                return Error("export_failed", string.IsNullOrEmpty(error.Message) ? "导出失败" : error.Message);
            }
        }

        private static void AddZipFiles(ZipArchive archive, string directory, string parent, int depth)
        {
            if (depth > MaxZipDepth) throw new IOException("目录层级过深");
            foreach (var file in Directory.GetFiles(directory))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                var relative = file.Substring(parent.Length)
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Replace('\\', '/');
                if (relative.Length == 0) continue;
                var entry = archive.CreateEntry(relative, CompressionLevel.Optimal);
                using (var output = entry.Open())
                using (var input = File.OpenRead(file))
                {
                    input.CopyTo(output, 16 * 1024);
                }
            }
            foreach (var child in Directory.GetDirectories(directory))
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                AddZipFiles(archive, child, parent, depth + 1);
            }
        }

        /// <summary>只看 zip 里的 mod.json，确认 id 非空；不改动磁盘。</summary>
        public string InspectZip(string zipPath)
        {
            string zip;
            if (!TryAbsolute(zipPath, out zip)) return Error("pick_zip", "请选择一个 zip 文件");
            try
            {
                if (!File.Exists(zip) || !string.Equals(Path.GetExtension(zip), ".zip", StringComparison.OrdinalIgnoreCase))
                    return Error("pick_zip", "请选择一个 zip 文件");
            }
            catch { return Error("pick_zip", "请选择一个 zip 文件"); }
            try
            {
                using (var archive = ZipFile.OpenRead(zip))
                {
                    foreach (var entry in archive.Entries)
                    {
                        var name = (entry.FullName ?? "").Replace('\\', '/');
                        if (name.EndsWith("/", StringComparison.Ordinal)) continue;
                        var lastSlash = name.LastIndexOf('/');
                        var baseName = lastSlash >= 0 ? name.Substring(lastSlash + 1) : name;
                        if (!string.Equals(baseName, "mod.json", StringComparison.OrdinalIgnoreCase)) continue;
                        string text;
                        using (var stream = entry.Open())
                        using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                        {
                            var builder = new StringBuilder();
                            var buffer = new char[4096];
                            int read;
                            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                builder.Append(buffer, 0, read);
                                if (builder.Length > MaxManifestChars) return Error("invalid_zip", "mod.json 过大");
                            }
                            text = builder.ToString().TrimStart('\uFEFF');
                        }
                        var json = Json.ParseObject(text);
                        if (json == null) return Error("invalid_zip", "mod.json 无法解析");
                        var id = Json.Str(json, "id");
                        if (string.IsNullOrWhiteSpace(id)) return Error("mod_json_no_id", "mod.json 缺少 id");
                        if (!Mods.IsSafeModId(id)) return Error("mod_json_no_id", "mod.json 的 id 无效");
                        return new JsonObjectBuilder().Bool("ok", true).Str("id", id).ToString();
                    }
                }
                return Error("zip_no_manifest", "压缩包缺少 mod.json");
            }
            catch (InvalidDataException error)
            {
                return Error("invalid_zip", string.IsNullOrEmpty(error.Message) ? "不是有效模组压缩包" : error.Message);
            }
            catch (Exception error)
            {
                return Error("invalid_zip", string.IsNullOrEmpty(error.Message) ? "不是有效模组压缩包" : error.Message);
            }
        }

        /// <summary>解压模组 zip 到 mods 目录（走 Mods.ImportZip，会校验 zip-slip / id / mod.json）。</summary>
        public string ExtractMod(string zipPath)
        {
            string zip;
            if (!TryAbsolute(zipPath, out zip)) return Error("pick_zip", "请选择一个 zip 文件");
            try
            {
                if (!File.Exists(zip) || !string.Equals(Path.GetExtension(zip), ".zip", StringComparison.OrdinalIgnoreCase))
                    return Error("pick_zip", "请选择一个 zip 文件");
            }
            catch { return Error("pick_zip", "请选择一个 zip 文件"); }
            var result = mods.ImportZip(zip);
            var json = Json.ParseObject(result);
            if (json != null && Json.Flag(json, "ok"))
                return new JsonObjectBuilder().Bool("ok", true).Str("id", Json.Str(json, "id")).ToString();
            var code = Json.Str(json, "code", "extract_failed");
            var error = Json.Str(json, "error", "解压失败");
            if (code.Length == 0) code = "extract_failed";
            if (error.Length == 0) error = "解压失败";
            return Error(code, error);
        }

        // ---- fsDelete ----

        public string Delete(string path)
        {
            string full;
            if (!TryAbsolute(path, out full)) return Error("no_file", "文件不存在");
            FileAttributes attributes;
            try
            {
                if (!Directory.Exists(full) && !File.Exists(full)) return Error("no_file", "文件不存在");
                attributes = File.GetAttributes(full);
            }
            catch (Exception error)
            {
                return Error("no_file", string.IsNullOrEmpty(error.Message) ? "文件不存在" : error.Message);
            }
            if (IsDriveRoot(full)) return Error("protected_path", "不能删除磁盘根目录");
            if ((attributes & FileAttributes.System) != 0) return Error("protected_path", "不能删除系统文件");
            if (!IsAllowedDelete(full)) return Error("protected_path", "这是受保护的系统路径，不能在文件管理里删除");
            try
            {
                if ((attributes & FileAttributes.Directory) != 0) DeleteTree(full);
                else
                {
                    if ((attributes & FileAttributes.ReadOnly) != 0 && (attributes & FileAttributes.ReparsePoint) == 0)
                        File.SetAttributes(full, attributes & ~FileAttributes.ReadOnly);
                    File.Delete(full);
                }
                return new JsonObjectBuilder().Bool("ok", true).ToString();
            }
            catch (Exception error)
            {
                return Error("delete_failed", string.IsNullOrEmpty(error.Message) ? "删除失败" : error.Message);
            }
        }

        // ---- 权限（Windows 不需要 MANAGE_EXTERNAL_STORAGE） ----

        public bool HasAllFilesAccess() => true;

        public void RequestAllFilesAccess() { }
    }
}
