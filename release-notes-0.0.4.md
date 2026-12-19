# Folia-Lite Windows 0.0.4

继续把其余 PlayerCap 已经打开调试通道的播放器接进 hook 控制：**Spotify、酷狗音乐、酷我音乐、COOL Radio**。

## 下载与安装

- 下载 `Folia-Lite-Win-Setup-v0.0.4.exe`，双击运行即可（单文件安装包，无需解压）。
- 默认装到 `%LOCALAPPDATA%\Programs\Folia-Lite`，不需要管理员权限；首次运行需要 WebView2 运行时（安装向导可引导安装）。
- 安装包 SHA-256：`98519f4759f8fd07c8f06b6756b8a3c1373a462ed624e491c3a77fe88d328ee8`
- 程序目录约 39.2 MB（含内置 PlayerCap），安装包约 20.7 MB；可直接覆盖安装 0.0.3 / 0.0.2 / 0.0.1。

## 0.0.4 更新

- **Spotify（CDP 9223）**：按 PlayerCap 用的 `data-testid` 点击 `control-button-playpause` / `control-button-skip-back` / `control-button-skip-forward`；拖动进度设置 `playback-progressbar` 的 range。
- **酷狗音乐（CDP 12233）**、**酷我音乐（CDP 9224）**：连接 PlayerCap 已开的 CDP 页面，按底栏按钮标签（上一首/下一首/播放/暂停）点击，并尝试设置底栏进度 range。
- **COOL Radio（CDP 9225）**：优先使用页面的 `#play-pause-btn`，其余按钮/进度按底栏标签启发式查找。
- **汽水音乐（inspector 9229）**、**网易云音乐（CDP 9222）**：保持 0.0.3 的控制与实测结果。
- **QQ 音乐、Apple Music、全民 K 歌**：PlayerCap 只有内存读取，没有可用调试页面，仍为只读，hook 没有控制接口。
- **实验性说明**：本机只安装并实测了汽水音乐与网易云音乐；Spotify / 酷狗 / 酷我 / COOL Radio 的 CDP 控制尚未在本机实机验证（播放器未安装）。它们按 PlayerCap 已验证的页面结构或通用底栏标签适配，若客户端页面改版可能暂时无效；请反馈具体平台与现象。
- 包含 0.0.3 的全部内容：网易云 hook 控制、hook-only（删除 SMTC、歌词 API 与在线歌词兜底）、歌词来源显示 `hook`、点击画面不隐藏鼠标、妙控窗透明度与拖动修复、单文件 exe。

## 支持的音乐平台

| 音乐平台 | 歌词 / 进度 hook | 上一首 / 下一首 / 暂停 / 拖动 | 备注 |
| --- | --- | --- | --- |
| 汽水音乐 `sodamusic` | ✅ 逐字 + 翻译 | ✅ hook 控制（inspector 9229，已实测） | 音译由酷狗匹配补 |
| 网易云音乐 `cloudmusicv3` | ✅ 3.x 官网版 | ✅ hook 控制（CDP 9222，已实测） | 不支持微软商店版 |
| QQ 音乐 `qqmusic` | ✅ 收录版本 22.16–22.91 等 | ❌ hook 只读 | 主要支持官网版；无 CDP 控制面 |
| 酷狗音乐 `kugou` | ✅ 20.1.22.27795+ x64 | 🧪 hook 控制（CDP 12233，实验性） | 旧版/32 位不支持 |
| 酷我音乐 `kuwo` | ✅ 9.6.0.0 官网版 | 🧪 hook 控制（CDP 9224，实验性） | 部分翻译格式受限 |
| Apple Music `applemusic` | ⚠️ 需保持歌词面板打开 | ❌ hook 只读 | 歌词/翻译部分受限；无 CDP 控制面 |
| Spotify `spotify` | ✅ 官网版 | 🧪 hook 控制（CDP 9223，实验性） | 不支持微软商店版 |
| 全民 K 歌 `wesing` | ✅ | ❌ hook 只读 | 需要管理员权限读内存；无 CDP 控制面 |
| COOL Radio `coolradio` | ⚠️ 仅歌曲信息 | 🧪 hook 控制（CDP 9225，实验性） | 无歌词/进度 |
| 其他播放器 / 本地文件 | ❌ | ❌ | 只支持 PlayerCap 接入的播放器；不再读 SMTC / 在线歌词 |

所有控制都复用 PlayerCap 已经打开的本地调试通道（汽水 inspector 9229、网易云 CDP 9222、Spotify 9223、酷狗 12233、酷我 9224、COOL Radio 9225），不读取也不控制 Windows 系统媒体（SMTC），也不会回退到 SMTC。

## 注意事项

- 0.0.4 仍没有代码签名：首次运行/安装可能被 SmartScreen 拦截，请选择「更多信息 → 仍要运行」。
- PlayerCap 为独立第三方（MIT）：首次启动会显示约 10 秒隐私提示，默认检查更新并上报匿名统计/崩溃诊断；可能重启网易云/汽水音乐等播放器以接入调试端口。详见包内 `playerCap/THIRD_PARTY_NOTICES.md`。
- Spotify / 酷狗 / 酷我 / COOL Radio 的控制是实验性的，未在本机实机验证；如果某个平台不生效，通常是页面按钮标签或进度条结构不同。
- 首次冷启动可能受 PlayerCap 启动耗时影响；之后服务常驻会快很多。

仓库：<https://github.com/furry-maimai-fork/folia-lite-win>
问题反馈：<https://github.com/furry-maimai-fork/folia-lite-win/issues>
