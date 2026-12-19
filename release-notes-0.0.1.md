# Folia-Lite Windows 0.0.1

首个 Windows 版本，基于 Folia-Lite 2.3.5 的前端构建 + Windows 原生 C#/WebView2 外壳。

## 下载与安装

- 下载 `Folia-Lite-Win-Setup-v0.0.1.exe`，双击运行即可（单文件安装包，无需解压）。
- 默认装到 `%LOCALAPPDATA%\Programs\Folia-Lite`，不需要管理员权限；首次运行需要 WebView2 运行时（安装向导可引导安装）。
- 安装包 SHA-256：`96d4a9c5d232bba89ccde266fa2e5506ad8dfd0d24aff9d7ea6ce7d575cc0f2a`

## 本次内容

- **上游 UI 标题栏**：鼠标移到窗口顶部显示上游同款 WindowControls（妙控窗 / 全屏 / 最小化 / 最大化 / 关闭 + 点击穿透锁）。
- **播放页透明背景**：托盘「透明背景」或「设置 → 妙控窗与显示 → 播放页透明背景」；是主窗口自身透明，不是另开悬浮窗。
- **桌面集成**：托盘、妙控窗、壁纸模式（WorkerW）、窗口置顶、主窗口点击穿透（锁定自动置顶）。
- **hook-only（只使用 PlayerCap）**：曲目、播放进度、歌词（逐字/翻译/音译）与 `/audio-ws` 频谱全部来自 PlayerCap hook；退出后默认保留服务，下次启动快速重连。
- **完全删除系统媒体**：SMTC 轮询/控制、Windows 系统媒体脚本与在线歌词兜底全部移除；PlayerCap 未连接时就是空状态，不再读系统媒体。
- **删除歌词 API 功能**：设置里的「歌词 API」开关/模式、歌词页接收模式、在线搜歌/手动匹配入口与设置搜索项已移除；歌词只来自 hook，未到歌词显示「未找到歌词」。
- **控制全部走 hook**：上一首/下一首/暂停/拖动均由汽水音乐 inspector 完成；其它平台 hook 只读，按钮为无操作（不回退 SMTC）。
- **点击画面不再隐藏鼠标**：点击空白仍可收起界面，但鼠标指针不再被设为隐藏。
- **妙控窗透明度修复**：透明度滑块现在走原生 layered window 的 `LWA_ALPHA`（20%–100% 实时生效）；此前只改了页面 CSS，原生窗体仍不透明，所以看起来不生效。
- **妙控窗拖动修复**：封面、歌曲标题、歌词和空白区都能拖动窗口，只排除按钮/进度条/弹层；并关闭 WebView2 下无效的 Electron `app-region`。
- **歌词来源显示为 hook**：歌词页的来源/状态改为 `hook` / `hook · 播放器名`，不再显示 PlayerCap 作为来源名。
- **单文件安装包**：Setup 安装向导与完整 payload 打进一个 exe，无需 zip 解压。
- **安卓版图标**：应用 exe / 安装器 / 托盘 / favicon 统一使用手机版 Folia-Lite 的启动图标。
- **更新检查**：默认读取 `https://api.github.com/repos/furry-maimai-fork/folia-lite-win/releases/latest`；关于页仓库地址指向本仓库。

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

- 0.0.1 是首个 Windows 版本，且没有代码签名：首次运行/安装可能被 SmartScreen 拦截，请选择「更多信息 → 仍要运行」。
- PlayerCap 为独立第三方（MIT）：首次启动会显示约 10 秒隐私提示，默认检查更新并上报匿名统计/崩溃诊断；可能重启汽水音乐等播放器以接入。详见包内 `playerCap/THIRD_PARTY_NOTICES.md`。
- 首次冷启动可能受 PlayerCap 启动耗时影响；之后服务常驻会快很多。
- 壁纸模式与透明背景的组合、Win11 WorkerW 兜底尚未完整验证。

仓库：<https://github.com/furry-maimai-fork/folia-lite-win>
问题反馈：<https://github.com/furry-maimai-fork/folia-lite-win/issues>
