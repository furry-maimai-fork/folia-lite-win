# Folia-Lite Windows 0.0.5

**安装器 / 卸载器安全修复**：安装必须选择上级目录并由安装器创建 `Folia-Lite` 子文件夹；卸载器只删除 `install-manifest.txt` 登记的文件，绝不递归删除目录或用户额外文件。修复了 0.0.4 及更早版本在有人安装到磁盘根目录后，卸载时递归删除整个目录的事故。

## 下载与安装

- 下载 `Folia-Lite-Win-Setup-v0.0.5.exe`，双击运行即可（单文件安装包，无需解压）。
- **安装时先选择上级目录**（默认 `%LOCALAPPDATA%\Programs`）：安装器会在所选目录下自动创建 `Folia-Lite` 子文件夹并安装进去。不能直接选择 `Folia-Lite` 文件夹本身；向导会预览最终目录 `所选目录\Folia-Lite`。
- 默认最终装到 `%LOCALAPPDATA%\Programs\Folia-Lite`，不需要管理员权限；首次运行需要 WebView2 运行时（安装向导可引导安装）。
- 安装包 SHA-256：`43b166fcb93ba1369a1bf80e354f5efa3fb7d3ae711ac6b8e9ca0de4dd4a71d8`
- 程序目录约 39.2 MB（含内置 PlayerCap），安装包约 20.7 MB；可直接覆盖安装到已有的 `Folia-Lite` 子文件夹。

## 0.0.5 安全更新

- **安装目录限制**：安装器只接受“上级目录”，固定在其中创建 `Folia-Lite` 子文件夹再安装；拒绝直接选 `Folia-Lite` 文件夹、拒绝把目标解析成磁盘根目录。不会再出现“选 D:\ 就把程序铺在 D:\ 根目录”的情况。
- **安装清单**：安装时写入安装目录下的 `install-manifest.txt`，逐行登记安装文件（相对路径）；升级时并集旧清单，绝不枚举安装目录（所以额外文件不会混进清单）。
- **只卸载登记文件**：卸载器只 `File.Delete` 安装清单里、且位于本安装目录内的文件；目录仅在做空时用非递归 `Directory.Delete(..., false)` 删除。用户自建文件、额外子目录一律保留。
- **不会误删根目录**：卸载器首先拒绝磁盘根目录；清单缺失/头格式不对时直接取消，不删除任何文件；清单里的 `..\` / 绝对路径 / 指向目录外的路径会被忽略。
- **安全清理自身**：卸载成功后才延迟 `del` 正在运行的 `Uninstall.exe`，再对空目录执行非递归 `rmdir`（没有 `/s`）；快捷方式仅在仍指向本安装目录时删除，卸载注册项仅在 `InstallLocation` 匹配时删除。
- **旧版事故处理**：0.0.4 及更早允许直接装在所选目录。如果之前装到了磁盘根目录（例如 `D:\`），旧的 `D:\Uninstall.exe` 仍可能递归删除 `D:\`，请**不要再运行它**。请在确认没有程序占用后手动删除旧文件，再用 0.0.5 选择 `D:\` 作为上级目录重新安装到 `D:\Folia-Lite`。
- 自测通过：安装到测试父目录只生成 `Folia-Lite` 子目录；卸载后额外文件保留、`..\outside.txt` 与绝对路径伪造条目对应的外部文件均保留；清单缺失时卸载器不删除任何文件；`Uninstall.exe` 延迟自删成功。
- 包含 0.0.4 的全部内容：Spotify / 酷狗 / 酷我 / COOL Radio 实验性 CDP 控制、网易云与汽水已实测 hook 控制、hook-only（无 SMTC/歌词 API/在线歌词兜底）、妙控窗透明度与拖动修复、歌词来源显示 `hook`、点击画面不隐藏鼠标、单文件 exe。

## 注意事项

- 0.0.5 仍没有代码签名：首次运行/安装可能被 SmartScreen 拦截，请选择「更多信息 → 仍要运行」。
- PlayerCap 为独立第三方（MIT）：首次启动会显示约 10 秒隐私提示，默认检查更新并上报匿名统计/崩溃诊断；可能重启播放器以接入调试端口。详见包内 `playerCap/THIRD_PARTY_NOTICES.md`。
- Spotify / 酷狗 / 酷我 / COOL Radio 的控制仍是实验性（本机未安装，未实机验证）；QQ 音乐 / Apple Music / 全民K歌仍为 hook 只读。

仓库：<https://github.com/furry-maimai-fork/folia-lite-win>
问题反馈：<https://github.com/furry-maimai-fork/folia-lite-win/issues>
