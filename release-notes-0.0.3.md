# Folia-Lite Windows 0.0.3

0.0.2 的 hook-only 基础上，补齐 **网易云音乐** 的 hook 控制：上一首、下一首、暂停/恢复、拖动进度都可以在应用里用了。

## 下载与安装

- 下载 `Folia-Lite-Win-Setup-v0.0.3.exe`，双击运行即可（单文件安装包，无需解压）。
- 默认装到 `%LOCALAPPDATA%\Programs\Folia-Lite`，不需要管理员权限；首次运行需要 WebView2 运行时（安装向导可引导安装）。
- 安装包 SHA-256：`2e38152b6c404934f86ae27636d23525881b2121463bf55325653c0490940ce2`
- 程序目录约 39.2 MB（含内置 PlayerCap），安装包约 20.7 MB；可直接覆盖安装 0.0.2 / 0.0.1。

## 0.0.3 更新

- **网易云音乐接入 hook 控制**：新增 `NetEaseTransport`，复用 PlayerCap 已打开的渲染进程 CDP（9222），点击网易云自己的播放条按钮（暂停/恢复、上一首、下一首）并设置它的进度 range（拖动）。与汽水一样，不读取也不控制 Windows 系统媒体（SMTC）。
- **汽水音乐控制保持**：上一首/下一首/暂停/拖动继续走 PlayerCap 已打开的 Node inspector（9229）。
- **多端同步**：被控端的播放控制同样支持网易云音乐。
- **其它平台**：QQ 音乐、酷狗、酷我、Apple Music、Spotify、全民K歌、COOL Radio 目前仍只有 hook 读取（PlayerCap 对部分平台虽有 CDP，但尚未接入控制）；按钮为无操作，不会回退 SMTC。
- 包含 0.0.2 的全部内容：hook-only（删除 SMTC、歌词 API 与在线歌词兜底）、歌词来源显示 `hook`、点击画面不隐藏鼠标、妙控窗透明度与拖动修复、单文件 exe、安卓版图标。

## 支持的音乐平台

| 音乐平台 | 歌词 / 进度 hook | 上一首 / 下一首 / 暂停 / 拖动 | 备注 |
| --- | --- | --- | --- |
| 汽水音乐 `sodamusic` | ✅ 逐字 + 翻译 | ✅ 全部走 hook（inspector 9229） | 音译由酷狗匹配补 |
| 网易云音乐 `cloudmusicv3` | ✅ 3.x 官网版 | ✅ 全部走 hook（CDP 9222） | 不支持微软商店版；由 PlayerCap 带调试端口接入 |
| QQ 音乐 `qqmusic` | ✅ 收录版本 22.16–22.91 等 | ❌ hook 只读 | 主要支持官网版 |
| 酷狗音乐 `kugou` | ✅ 20.1.22.27795+ x64 | ❌ hook 只读 | 旧版/32 位不支持 |
| 酷我音乐 `kuwo` | ✅ 9.6.0.0 官网版 | ❌ hook 只读 | 部分翻译格式受限 |
| Apple Music `applemusic` | ⚠️ 需保持歌词面板打开 | ❌ hook 只读 | 歌词/翻译部分受限 |
| Spotify `spotify` | ✅ 官网版 | ❌ hook 只读 | 自动补调试参数并重启一次；不支持商店版 |
| 全民 K 歌 `wesing` | ✅ | ❌ hook 只读 | 读内存型接入，可能需管理员权限 |
| COOL Radio `coolradio` | ⚠️ 仅歌曲信息 | ❌ hook 只读 | 无歌词/进度 |
| 其他播放器 / 本地文件 | ❌ | ❌ | 只支持 PlayerCap 接入的播放器；不再读 SMTC / 在线歌词 |

hook-only：歌词、进度、曲目信息全部来自 PlayerCap；控制只看 PlayerCap 已打开的播放器调试通道（汽水 9229、网易云 9222）。Windows 系统媒体（SMTC）与歌词 API/在线歌词匹配已完全删除，不回退。逐字/翻译/音译能力由 PlayerCap 的接入方式决定；QQ 音乐/酷狗等内存读取型接入可能需要以管理员身份运行 Folia-Lite。

## 注意事项

- 0.0.3 仍没有代码签名：首次运行/安装可能被 SmartScreen 拦截，请选择「更多信息 → 仍要运行」。
- PlayerCap 为独立第三方（MIT）：首次启动会显示约 10 秒隐私提示，默认检查更新并上报匿名统计/崩溃诊断；可能重启网易云/汽水音乐等播放器以接入调试端口。详见包内 `playerCap/THIRD_PARTY_NOTICES.md`。
- 网易云控制依赖它自己的页面 DOM（播放条和进度 range）；若网易云大版本改版导致选择器失效，控制可能暂时退回只读。
- 首次冷启动可能受 PlayerCap 启动耗时影响；之后服务常驻会快很多。

仓库：<https://github.com/furry-maimai-fork/folia-lite-win>
问题反馈：<https://github.com/furry-maimai-fork/folia-lite-win/issues>
