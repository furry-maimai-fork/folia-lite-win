# Folia-Lite Windows 0.0.2

0.0.1 之后的 hook-only 修复版：只使用内置 PlayerCap hook，删除 Windows 系统媒体（SMTC）与歌词 API，并修复妙控窗透明度、拖动和鼠标指针隐藏。

## 下载与安装

- 下载 `Folia-Lite-Win-Setup-v0.0.2.exe`，双击运行即可（单文件安装包，无需解压）。
- 默认装到 `%LOCALAPPDATA%\Programs\Folia-Lite`，不需要管理员权限；首次运行需要 WebView2 运行时（安装向导可引导安装）。
- 安装包 SHA-256：`d44aa50344a9fc7fadec2e61c58cecf74cb44fdd27566db5023aee3b68c3a076`
- 程序目录约 39.2 MB（含内置 PlayerCap），安装包约 20.7 MB；0.0.2 可直接覆盖安装到 0.0.1 的安装目录。

## 0.0.2 更新

- **只使用 PlayerCap hook**：曲目、播放进度、歌词（逐字/翻译/音译）与 `/audio-ws` 频谱全部来自 PlayerCap；PlayerCap 断开/未连接时就是空状态。
- **完全删除系统媒体**：SMTC 轮询/控制、Windows 系统媒体脚本与在线歌词兜底全部移除；不再回退系统媒体。
- **删除歌词 API 功能**：设置里的「歌词 API」开关/模式、歌词页接收模式、在线搜歌/手动匹配入口与设置搜索项已移除。
- **播放控制全部走 hook**：上一首/下一首/暂停/拖动均由汽水音乐 inspector 执行（`player.seekSeconds / resume / suspend`、`queue.playNext / playPrevious`）；其它平台在 PlayerCap 中只读，按钮为无操作。
- **歌词来源显示为 hook**：歌词页来源/状态显示为 `hook` / `hook · 播放器名`。
- **点击画面不再隐藏鼠标**：点击空白仍可收起界面，但鼠标指针不再被设为隐藏。
- **妙控窗透明度修复**：滑块现在通过原生 layered window 的 `LWA_ALPHA` 控制整窗透明度（20%–100% 实时生效）。
- **妙控窗拖动修复**：封面、歌曲标题、歌词和空白区都能拖动窗口，只排除按钮/进度条/弹层；并关闭 WebView2 下无效的 Electron `app-region`。
- **继续单文件安装**：Setup 安装向导与完整 payload 打进一个 exe，无需 zip 解压。
- 包含 0.0.1 的全部内容：上游 WindowControls 标题栏、播放页透明背景、妙控窗、壁纸模式、托盘、内置 PlayerCap v4.0.11、安卓版图标、稳定版更新检查。

## 支持的音乐平台

| 音乐平台 | 歌词 / 进度 hook | 上一首 / 下一首 / 暂停 / 拖动 | 备注 |
| --- | --- | --- | --- |
| 汽水音乐 `sodamusic` | ✅ 逐字 + 翻译 | ✅ 全部走 hook（汽水 inspector） | 音译由酷狗匹配补；唯一支持控制的平台 |
| 网易云音乐 `cloudmusicv3` | ✅ 3.x 官网版 | ❌ hook 只读 | 不支持微软商店版 |
| QQ 音乐 `qqmusic` | ✅ 收录版本 22.16–22.91 等 | ❌ hook 只读 | 主要支持官网版 |
| 酷狗音乐 `kugou` | ✅ 20.1.22.27795+ x64 | ❌ hook 只读 | 旧版/32 位不支持 |
| 酷我音乐 `kuwo` | ✅ 9.6.0.0 官网版 | ❌ hook 只读 | 部分翻译格式受限 |
| Apple Music `applemusic` | ⚠️ 需保持歌词面板打开 | ❌ hook 只读 | 歌词/翻译部分受限 |
| Spotify `spotify` | ✅ 官网版 | ❌ hook 只读 | 自动补调试参数并重启一次；不支持商店版 |
| 全民 K 歌 `wesing` | ✅ | ❌ hook 只读 | 读内存型接入，可能需管理员权限 |
| COOL Radio `coolradio` | ⚠️ 仅歌曲信息 | ❌ hook 只读 | 无歌词/进度 |
| 其他播放器 / 本地文件 | ❌ | ❌ | 只支持 PlayerCap 接入的播放器；不再读 SMTC / 在线歌词 |

hook-only：歌词、进度、曲目信息与（汽水音乐）控制全部来自 PlayerCap。Windows 系统媒体（SMTC）与歌词 API/在线歌词匹配已完全删除；PlayerCap 未连接或无歌词时不显示曲目/歌词，也不回退。逐字/翻译/音译能力由 PlayerCap 的接入方式决定，QQ 音乐/酷狗等内存读取型接入可能需要以管理员身份运行 Folia-Lite。

## 注意事项

- 0.0.2 仍没有代码签名：首次运行/安装可能被 SmartScreen 拦截，请选择「更多信息 → 仍要运行」。
- PlayerCap 为独立第三方（MIT）：首次启动会显示约 10 秒隐私提示，默认检查更新并上报匿名统计/崩溃诊断；可能重启汽水音乐等播放器以接入。详见包内 `playerCap/THIRD_PARTY_NOTICES.md`。
- 首次冷启动可能受 PlayerCap 启动耗时影响；之后服务常驻会快很多。
- 壁纸模式与透明背景的组合、Win11 WorkerW 兜底尚未完整验证。

仓库：<https://github.com/furry-maimai-fork/folia-lite-win>
问题反馈：<https://github.com/furry-maimai-fork/folia-lite-win/issues>
