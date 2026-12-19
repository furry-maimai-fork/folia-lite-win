# Folia-Lite Windows 0.0.1

首个 Windows 版本，基于 Folia-Lite 2.3.5 的前端构建 + Windows 原生 C#/WebView2 外壳。

## 下载与安装

- 下载 `Folia-Lite-Win-Setup-v0.0.1.exe`，双击运行即可（单文件安装包，无需解压）。
- 默认装到 `%LOCALAPPDATA%\Programs\Folia-Lite`，不需要管理员权限；首次运行需要 WebView2 运行时（安装向导可引导安装）。
- 安装包 SHA-256：`ff912f1677f6bd365f94303535947539fbffc506383702219775eb76626c66d8`

## 本次内容

- **上游 UI 标题栏**：鼠标移到窗口顶部显示上游同款 WindowControls（妙控窗 / 全屏 / 最小化 / 最大化 / 关闭 + 点击穿透锁）。
- **播放页透明背景**：托盘「透明背景」或「设置 → 妙控窗与显示 → 播放页透明背景」；是主窗口自身透明，不是另开悬浮窗。
- **桌面集成**：托盘、妙控窗、壁纸模式（WorkerW）、窗口置顶、主窗口点击穿透（锁定自动置顶）。
- **内置 PlayerCap v4.0.11**：hook 优先歌词（逐字/翻译/音译，2.5 秒后网络兜底）、`/audio-ws` 频谱；退出后默认保留服务，下次启动快速重连。
- **汽水音乐控制**：播放/暂停、上一首/下一首、拖动进度走汽水自己的 inspector；不再出现拖动后回到第 1 秒。
- **单文件安装包**：Setup 安装向导与完整 payload 打进一个 exe，无需 zip 解压。
- **安卓版图标**：应用 exe / 安装器 / 托盘 / favicon 统一使用手机版 Folia-Lite 的启动图标。
- **更新检查**：默认读取 `https://api.github.com/repos/furry-maimai-fork/folia-lite-win/releases/latest`；关于页仓库地址指向本仓库。

## 支持的音乐平台

| 音乐平台 | 歌词 / 进度 hook | 上一首 / 下一首 / 暂停 / 拖动 | 备注 |
| --- | --- | --- | --- |
| 汽水音乐 `sodamusic` | ✅ 逐字 + 翻译 | ✅ 走汽水 inspector | 音译由酷狗匹配补；控制最完整 |
| 网易云音乐 `cloudmusicv3` | ✅ 3.x 官网版 | SMTC | 不支持微软商店版 |
| QQ 音乐 `qqmusic` | ✅ 收录版本 22.16–22.91 等 | SMTC | 主要支持官网版 |
| 酷狗音乐 `kugou` | ✅ 20.1.22.27795+ x64 | SMTC | 旧版/32 位不支持 |
| 酷我音乐 `kuwo` | ✅ 9.6.0.0 官网版 | SMTC | 部分翻译格式受限 |
| Apple Music `applemusic` | ⚠️ 需保持歌词面板打开 | SMTC | 歌词/翻译部分受限 |
| Spotify `spotify` | ✅ 官网版 | SMTC | 自动补调试参数并重启一次；不支持商店版 |
| 全民 K 歌 `wesing` | ✅ | SMTC | 读内存型接入，可能需管理员权限 |
| COOL Radio `coolradio` | ⚠️ 仅歌曲信息 | SMTC | 无歌词/进度 |
| 其他播放器 / 本地文件 | —（SMTC + 在线歌词匹配） | SMTC | 取决于播放器的 SMTC 能力 |

除汽水外的控制/seek 使用 Windows 系统媒体会话（SMTC），部分播放器可能不支持或延迟较高；逐字/翻译/音译能力由 PlayerCap 的接入方式决定，QQ 音乐/酷狗等内存读取型接入可能需要以管理员身份运行 Folia-Lite。不启用 hook 时，在线歌词匹配仍覆盖网易云 / QQ / 酷狗 / 汽水 / LRCLIB / AMLL 逐字兜底。

## 注意事项

- 0.0.1 是首个 Windows 版本，且没有代码签名：首次运行/安装可能被 SmartScreen 拦截，请选择「更多信息 → 仍要运行」。
- PlayerCap 为独立第三方（MIT）：首次启动会显示约 10 秒隐私提示，默认检查更新并上报匿名统计/崩溃诊断；可能重启汽水音乐等播放器以接入。详见包内 `playerCap/THIRD_PARTY_NOTICES.md`。
- 首次冷启动可能受 PlayerCap 启动耗时影响；之后服务常驻会快很多。
- 壁纸模式与透明背景的组合、Win11 WorkerW 兜底尚未完整验证。

仓库：<https://github.com/furry-maimai-fork/folia-lite-win>
问题反馈：<https://github.com/furry-maimai-fork/folia-lite-win/issues>
