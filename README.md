# Folia-Lite · Windows 版（原生）

> **Windows 版 0.0.8**（基于 Folia-Lite 2.3.6）
> 仓库：<https://github.com/furry-maimai-fork/folia-lite-win> · [Releases](https://github.com/furry-maimai-fork/folia-lite-win/releases)

Folia-Lite 的桌面版：**WebView2 窗口 + 进程内 C# 服务**。没有 Electron，也没有 Node —— 界面沿用 Lite 2.3.6 的前端构建产物，PlayerCap hook、多端同步、模组、文件管理、AI 主题全部由 C# 原生实现，通过 WebView2 的同步宿主对象暴露给页面。

- 程序目录约 **39.2 MB**（含内置 PlayerCap），安装包约 **20.7 MB**。
- 对应当前 Folia-Lite **2.3.6**：去掉电台墙、设置搜索、统一动画、六语言界面、歌词过滤、汽水音乐逐字歌词、模组市场 2.3.x、多端同步（Folia Link 0.3.0+）、AI 主题云端缓存等。
- 图标换成**手机版 Folia-Lite 的 Android 启动图标**（`Folia-Lite/app/src/main/res/mipmap-xxxhdpi/ic_launcher.png`），应用 exe、安装器窗口/文件图标、托盘、快捷方式统一使用同一份 app.ico。

## 安装

1. 从 [Releases](https://github.com/furry-maimai-fork/folia-lite-win/releases) 下载 `Folia-Lite-Win-Setup-v0.0.8.exe`（单文件安装包，SHA-256：`7afbdc9bf762c2714145da522bd936c005dbe7e5714e4e4a04300f03b1c5bcb3`）。
2. 双击下载的 `Folia-Lite-Win-Setup-v0.0.8.exe`：向导会检测 **WebView2 运行时**（缺失可一键下载安装）。**请选择安装的上级目录**（默认 `%LOCALAPPDATA%\Programs`），安装器会在其中自动创建 `Folia-Lite` 子文件夹并安装进去（默认最终目录仍为 `%LOCALAPPDATA%\Programs\Folia-Lite`），不需要管理员权限；装完创建开始菜单快捷方式。
3. 启动即用：不需要 Node.js，不需要 .NET 运行时（Windows 自带 4.8）。

卸载：开始菜单 → Folia-Lite，或「设置 → 应用」，或安装目录下的 `Uninstall.exe`。

## 安装安全（0.0.5 起）

- 安装器只接受**上级目录**：会在所选目录里固定创建 `Folia-Lite` 子文件夹再安装。不能直接选择 `Folia-Lite` 文件夹本身（会提示选上一级）；也绝不会把文件直接铺到所选目录或磁盘根目录。
- 安装时会在安装目录写入 `install-manifest.txt`，只登记安装器写入的文件（相对路径；升级时并集旧清单）。**卸载器只删除清单登记的文件**；目录只在变空时删除（非递归）。你自己放进安装目录的额外文件、子目录会被保留。
- 卸载器拒绝在磁盘根目录运行；清单缺失或格式不正确时，不删除任何文件。快捷方式只有在仍指向本安装目录时才删除；卸载注册项也只在 `InstallLocation` 匹配时才删除。
- **旧版事故处理**：0.0.4 及更早允许直接装到所选目录。如果之前装到了磁盘根目录（例如 `D:\`），旧 `D:\Uninstall.exe` 可能仍在，请**不要再运行它**；请手动删除旧版文件，再用 0.0.5 选择 `D:\` 作为上级目录重新安装到 `D:\Folia-Lite`。
- 自测：0.0.5 安装到测试父目录后只生成 `Folia-Lite` 子目录；卸载只移除清单登记文件，额外文件与 `..\` / 绝对路径伪造条目均保留，`Uninstall.exe` 仅延迟删除自身并对空目录做非递归 `rmdir`。


## 多端同步（被控端）连不上 / 超时

- Windows 防火墙需要允许 Folia-Lite 通过**专用网络**。首次监听时 Windows 会弹窗，如果当时点了取消，系统会留下阻断规则，之后控制端扫描/扫码都会超时。
- 修复方法：Windows 安全中心 → 防火墙和网络保护 → 允许应用通过防火墙，勾选 Folia-Lite（专用）；或在管理员 PowerShell 执行 `Remove-NetFirewallRule -DisplayName folia-lite`，并放行 TCP `45871-45880` / UDP `45870`。
- 控制端需要和被控端在同一个 Wi-Fi（且路由器未开 AP 隔离）；被控端需停留在「设置 → Folia 多端同步」页面，让配对窗口保持开启；配对码约 5 分钟有效。
## 更新检查与下载
- 默认更新清单：`https://api.github.com/repos/furry-maimai-fork/folia-lite-win/releases/latest`；应用会在启动/进入「关于」时检查，有新版本时更新弹窗的下载按钮打开本仓库 Releases 的 Windows 安装包。
- 可用环境变量 `FOLIA_UPDATE_MANIFEST_URL` 或 `settings.json` 的 `updateManifestUrl` 指向自己的清单；不会读取 Android APK 更新源。
- 「关于」页的「本版本仓库」与「下载页」都指向 <https://github.com/furry-maimai-fork/folia-lite-win>。

## 支持的音乐平台

Windows 版 0.0.8 **只使用 PlayerCap hook**：曲目、播放进度、歌词、频谱全部来自 hook；**Windows 系统媒体（SMTC）与歌词 API 已完全删除**，在线歌词匹配也没有兜底。PlayerCap 未连接/无歌词时只显示空状态，不会回头读 SMTC 或在线搜歌词。

| 音乐平台 | 歌词 / 进度 hook | 上一首 / 下一首 / 暂停 / 拖动 | 说明 |
| --- | --- | --- | --- |
| 汽水音乐 `sodamusic` | ✅ 逐字 + 翻译 | ✅ 全部走 hook（汽水 inspector：seek / playNext / playPrevious / resume / suspend） | 音译由酷狗匹配补；支持全部 hook 控制 |
| 网易云音乐 `cloudmusicv3` | ✅ 3.x 官网版（不支持商店版） | ✅ 全部走 hook（网易云 CDP 9222：暂停/恢复、上一首/下一首、拖动） | 由 PlayerCap 带调试端口接入；与汽水一样支持控制 |
| QQ 音乐 `qqmusic` | ✅ 收录版本 22.16–22.91 等 | ❌ hook 只读 | 主要支持官网版 |
| 酷狗音乐 `kugou` | ✅ 20.1.22.27795+ x64 | 🧪 hook 控制（CDP 12233，实验性） | 旧版/32 位不支持；控制按底栏按钮标签启发式 |
| 酷我音乐 `kuwo` | ✅ 9.6.0.0 官网版 | 🧪 hook 控制（CDP 9224，实验性） | 部分翻译格式受限；控制按底栏按钮标签启发式 |
| Apple Music `applemusic` | ⚠️ 需保持歌词面板打开 | ❌ hook 只读 | 歌词/翻译部分受限 |
| Spotify `spotify` | ✅ 官网版（自动补调试参数并重启一次） | 🧪 hook 控制（CDP 9223，实验性） | 按 PlayerCap 验证过的播放条 testid 接入；本机未安装未实机验证 |
| 全民 K 歌 `wesing` | ✅ | ❌ hook 只读 | 需要管理员权限读内存 |
| COOL Radio `coolradio` | ⚠️ 仅歌曲信息，无歌词/进度 | 🧪 hook 控制（CDP 9225，实验性） | 已知 `#play-pause-btn`；切歌/拖动为启发式 |
| 其他播放器 / 本地文件 | ❌（只使用 hook，不再读系统媒体/在线歌词） | ❌ | 只支持 PlayerCap 接入的播放器 |

每张表的“上一首 / 下一首 / 暂停 / 拖动”列即全部控制能力：汽水音乐（inspector 9229）与网易云音乐（CDP 9222）已实测；Spotify（9223）、酷狗（12233）、酷我（9224）、COOL Radio（9225）已接入各自 CDP，但本机未安装这些客户端，属于**实验性**（未实机验证），可能随页面改版失效。QQ 音乐 / Apple Music / 全民K歌只有内存读取，仍只读无控制。所有路径均不回退 SMTC。逐字/翻译/音译的可用性由 PlayerCap 的播放器接入方式决定（细节见 `third_party/PlayerCap/README.md`）；QQ 音乐、酷狗等内存读取型接入可能需要**以管理员身份运行**。

## 界面缩放

桌面窗口默认固定 **100%**。Lite 原生的「自动」缩放是按整块屏幕宽度估算的，1920 屏幕会算成 150%，对 460px 宽的桌面窗口并不合适；Windows 版因此把默认值设为 1.0，不再自动放大。仍可在设置 → 界面缩放手动调节（60%–250%），松手确认后持久化；点「自动」也会按桌面 100% 处理。

## 本次更新（对齐 Folia-Lite 2.3.6）

> **0.0.8 修复**：AI 主题云缓存（`/api/ai-cache/*`）与测延迟改为 `Proxy = null` 直连，不再因系统代理卡住而显示「连不上（超时或被拦住了）」。若仍显示不可用，请查看错误码：当前 `api.folia-ce.cn` 服务端有返回 HTTP 502 的情况，属于云端维护而非本机网络。`

> **0.0.7 修复**：启动时自动识别并重启卡在 `player_running: []` 的空闲 PlayerCap（修复打开播放器后一直读不到歌词）；模组下载绕过会卡住大文件的系统代理并保留真正错误；设置页点面板外空白不再关闭设置页；被控端 `/api/state` 带封面，手机控制端可显示封面；控制端选具体样式时被控端退出“每首随机”，随机样式由手机随机结果驱动并同步。

> **0.0.6 同步**：对齐安卓 `ae026f6` / Folia-Lite 2.3.6——模组目录后台异步加载（新增 `modMarketCatalogAsync` 桥，同步入口只读缓存并后台刷新）、无歌提示挂进播放页层叠上下文（真正排在设置面板下方）、限帧记住上次档位。保留 0.0.5 的安装/卸载安全限制。

> **0.0.5 安全更新**：安装器必须先选择上级目录并自动创建 `Folia-Lite` 子文件夹；卸载器只删除 `install-manifest.txt` 登记的文件，绝不递归删除目录或用户额外文件（防误删磁盘根目录事故）。

> **0.0.4 新增**：把其余可用的 hook 调试通道也接进控制——Spotify（CDP 9223）、酷狗（12233）、酷我（9224）、COOL Radio（9225）支持上一首/下一首/暂停/拖动（实验性，本机未安装这些客户端，未实机验证）；汽水（inspector 9229）与网易云（CDP 9222）已实测。QQ / Apple / 全民K歌仍只读。

### 窗口与桌面集成（上游 UI）
- 主窗口改为无系统标题栏。鼠标移到窗口顶部（56px 内）会显示**上游 Folia 同款 WindowControls**：妙控窗、全屏、最小化、最大化、关闭，以及左侧的点击穿透锁；顶部空白区可拖动窗口，双击可最大化/还原。**之前那条自绘的“上一首/播放/下一首”悬浮控制条已彻底删除**，不再属于构建。
- 托盘（系统原生）：显示主界面、妙控窗 / 解锁妙控窗、壁纸模式、**透明背景**、主窗口点击穿透（锁定）、窗口置顶、退出（顺序与上游一致）。
- **点击穿透**：从顶部锁或托盘开启时会把主窗口同时设为**置顶**，不会一锁定就沉下去；鼠标移到窗口右上方热点会出现上游样式的解锁锁按钮（可点回来），也可随时从托盘解除。托盘新增独立的「窗口置顶」开关。
- **壁纸模式**：把主窗口挂到桌面 WorkerW（桌面图标下方，Win10 classic 实测）；托盘「显示主界面」或退出壁纸模式会还原窗口大小/样式/位置。壁纸模式下再按关闭不会把窗口藏到托盘；请用托盘退出。
- **妙控窗**：用上游 RemoteControlApp 页面开独立透明 WebView2 窗口；可拖动、调整缩放，锁定后点击穿透，再点托盘「解锁妙控窗」恢复。
- **播放页透明背景（上游同款「透明背景」）**：托盘「透明背景」或「设置 → 妙控窗与显示 → 播放页透明背景」把**主窗口自身**的底色和播放页背景/可视化背景变透明（不是再开一个悬浮窗）。透明由主窗口色键 + WebView2 透明底实现；可见的歌词/控件仍能点击，开启时按上游语义解除点击穿透；想整窗穿透再用「主窗口点击穿透（锁定）」。之前自建的全屏 OverlayWindow 已停用，不再创建第二块悬浮窗；Android 的「悬浮窗与唤醒」设置段在 Windows 上隐藏。
- **妙控窗透明度 / 拖动**：透明度滑块现在真正作用于原生 layered window 的 `LWA_ALPHA`（20%–100% 实时生效；之前只改 CSS，窗体不透明所以看起来不生效）。封面、歌曲标题、歌词和空白区都可以拖动妙控窗；按钮/进度条/弹层保留交互。WebView2 下已关闭 Electron 的 `app-region`，由 `RemoteWindow` 注入脚本接管拖动。
- **切歌/拖动进度**：上一首/下一首/暂停/拖动全部走 hook。汽水音乐走 PlayerCap 已打开的 inspector 的 queue / player 服务（`playNext` / `playPrevious` / `resume` / `suspend` / `seekSeconds`）；网易云音乐走 PlayerCap 已打开的渲染进程 CDP（9222），点击它自己的播放条按钮、拖动/设置页面进度 range。Spotify / 酷狗 / 酷我 / COOL Radio 也按各自 CDP 接入（实验性；本机未安装未实机验证）；QQ / Apple / 全民K歌只读。系统媒体（SMTC）已整体删除，不再有任何 SMTC 回退。

### 界面与交互
- 前端切换为 Lite 2.3.6 构建产物：移除电台墙，启动直接进播放页；无歌时只保留静态提示「请使用任意音乐播放器播放音乐」——已删除 10 秒自动唤起、原生连续点播放、把窗口拉回前台、「进入后自动拉起播放」和固定唤醒等入口。
- 设置搜索按分区索引定位；统一折叠/页签/弹层动画；滑杆竖直防误触；统一开关样式。
- 六种界面语言（简体中文、简体喵文、繁體中文、English、Bahasa Indonesia、Tiếng Việt）；「关于」页的版本标记显示为 Windows 原生版。
- 「歌词」页签只显示 PlayerCap hook 来源与时间轴偏移；在线搜歌/手动匹配/歌词 API 已移除，「歌词 API」设置项与搜索索引条目已删除。点击播放画面不再隐藏鼠标指针（界面仍可点击空白收起）。

### 歌词（hook-only）
- 歌词只来自 PlayerCap hook：逐字、翻译、音译随 `all_lyrics / lyric_update` 推送；2.5 秒宽限后仍未到就显示「未找到歌词」，不再启动在线歌词 API 匹配。
- 删除「歌词 API」功能：设置里的歌词 API 开关/模式、歌词 Tab 的接收模式与手动匹配入口、设置搜索索引条目一并移除。歌词时间轴偏移仍可保留。
- 删除 Windows 系统媒体（SMTC）功能：鼠标移出、无 PlayerCap 或连接断开时没有曲目/进度回落，也不再启动 PowerShell SMTC 轮询。`server/ps` 的 SMTC 脚本不再随安装包分发。

### 模组与文件管理
- 模组市场对齐 2.3.6：官方站/镜像探测并在失败时回退、缓存最新目录、搜索/筛选/更新提示所需字段保持完整。
- 市场安装改为异步任务：下载进度（已下载/总大小）、校验、安装、完成分阶段回报；保留 SHA-256 校验和路径校验。
- 新增两栏「文件管理」：浏览驱动器/目录、在模组目录和其它目录间复制/移动模组、导入 zip、检查 zip、导出模组 zip、删除；防止 zip-slip 与路径穿越。

### AI 主题
- 接入 2.3.6 的 AI 主题云端缓存（`api.folia-ce.cn`）：按 `md5("v1\ntheme\n\n歌名\n歌手")` 精确查询、按歌词高亮词匹配候选、上传生成结果、延迟检测；本地持久化最近 40 条预热缓存。
- AI 客户端对齐 2.3.6：默认 `https://api.openai.com/v1` / `gpt-4o-mini`，空白 API Key 保留旧值，`max_tokens=8192`，`temperature=0.7`，兼容 content 数组/Responses API 返回与错误信息。

### 内置 PlayerCap（hook-only）
- **PlayerCap v4.0.11 已随安装包内置**（`playerCap/`；MIT，见 `third_party/PlayerCap/THIRD_PARTY_NOTICES.md`）。首次启动弹一次启用确认（`playerCapConsent`）；同意后在后台自动启动（默认只监听 `127.0.0.1:8765`，`-addr` 覆盖配置里的 0.0.0.0）。**退出应用时默认保留 PlayerCap 服务**（`playerCapKeepRunning` 默认 true，下次启动秒接；设为 false 才在退出时结束进程树）；如果本机已有外部 PlayerCap 或上次的进程还在启动中就等待/复用，不重复拉起。支持 `FOLIA_PLAYERCAP_AUTOSTART=0` 禁用、`FOLIA_PLAYERCAP_HOST`/`playerCapHost` 改地址。
- 为避免工作区受限 ACL 影响，PlayerCap 会先把程序与资源复制到 `%TEMP%\Folia-Lite-Win\PlayerCap` 再启动；`FOLIA_PLAYERCAP_EXE` 可指向一个已在可运行位置的外部副本。PlayerCap 仍会按其上游默认设置显示约 10 秒隐私提示（写入日志末尾）、检查更新并上报匿名统计/崩溃诊断；它可能重启正在运行的汽水音乐等播放器以接入调试端口。部分播放器需要以管理员身份运行 Folia-Lite 才能读取内存。
- **只用 hook 取歌词**：PlayerCap 提供当前曲目时，等它的 `all_lyrics`（2.5 秒宽限，显示「PlayerCap · 歌词加载中…」）；有逐字/翻译/音译就直接显示，没有就显示「未找到歌词」，**不启动在线歌词匹配**。修复了汽水直播切歌时 `all_lyrics` 先于 `song_info_update` 到达导致歌词/时长/进度被清空的问题。
- 曲目、播放进度、歌名/歌手、逐字歌词、翻译、音译与封面前端映射全部来自 PlayerCap；逐字时间采用 `play_time` 基准（已含 PlayerCap 偏移），不再重复叠加。PlayerCap 断开/未运行时就是空状态（不回退 SMTC/在线歌词），重连后自动恢复。
- **频谱**：连接 PlayerCap 的 `/audio-ws`（约 25fps 二进制频谱帧），转换为 64 段 `window.__foliaSpectrum` 数据供可视化/模组使用；首次使用且从未配置过频谱来源时自动设为「系统音频 · PlayerCap 实时频谱」。手动切到文件/麦克风/内置模拟时不会被 hook 帧覆盖。
- **播放控制/跳转（全部走 hook）**：PlayerCap v4.0.11 没有控制/seek 接口（OpenAPI 只有读取端点），但汽水音乐可以通过 PlayerCap 已打开的 Node inspector（127.0.0.1:9229）调用它自己的 `player.seekSeconds / resume / suspend` 与 `queue.playNext / playPrevious`（`SodaTransport.cs`）。上一首/下一首/暂停/拖动只走 hook 通道：汽水（inspector 9229）与网易云（渲染进程 CDP 9222，`NetEaseTransport.cs`）均复用 PlayerCap 已打开的通道；其它平台只读，控制按钮不做任何事。系统媒体（SMTC）与 SMTC 回退均已删除。

### 多端同步（Folia Link 0.3.0+）
- Windows 版现在可当 **被控端** 或 **控制端**（设置 → 多端同步；默认「KT 版」不启动服务）。
- 被控端：UDP 45870 发现、HTTP 45871–45880 自动选端口、二维码/6 位码配对（5 分钟、限速、私有网段校验、可撤销 token）、权限开关、样式/主题覆盖、歌词回写；页面以宿主代理方式推送本机样式与主题。当前曲目/单条队列/歌词来自 PlayerCap hook。
- 控制端：UDP+HTTP 扫描设备、选择设备、6 位码配对/重连、接受歌词/主题开关；接管播放控制（播放/暂停/切歌/跳转；被控端为 hook-only：汽水音乐 / 网易云音乐已实测；Spotify / 酷狗 / 酷我 / COOL Radio 为实验性 CDP；其它平台只读）、队列显示、远端歌词/封面、主题跟随、样式回写与音量；`/api/ack` 回执。
- 受 hook-only 能力限制：控制支持汽水音乐 inspector、网易云音乐 CDP（已实测）与 Spotify / 酷狗 / 酷我 / COOL Radio CDP（实验性）的上一首/下一首/暂停/拖动；循环、喜欢、队列点播、打乱、音量等远控命令会按被控端 capabilities 如实标为不支持；队列只反映 PlayerCap 的当前曲目（单条）。二维码图片选择（相册/剪贴板）在 Windows 未实现，请用扫描到的设备列表 + 6 位码；设置页会显示被控端二维码供其它手机/电脑扫描。

### 其它
- Windows 更新默认读取本仓库 GitHub Releases API（`https://api.github.com/repos/furry-maimai-fork/folia-lite-win/releases/latest`，只检测稳定版，不检测预发布/测试版；不会读取 Android APK 更新源）；`main/update.json` 是同内容的静态备用清单。可用环境变量 `FOLIA_UPDATE_MANIFEST_URL` 或 `settings.json` 的 `updateManifestUrl` 覆盖。下载页/更新弹窗走本仓库 Releases。
- AI 云缓存端点可用 `FOLIA_AI_CLOUD_BASE_URL` 覆盖（默认 `https://api.folia-ce.cn`）。

## 已实现

| 功能 | 实现 |
| --- | --- |
| 播放页 / 面板 / 胶囊 | Lite 2.3.6 前端构建产物（`webdist`） |
| 当前播放（标题/歌手/专辑/时长/封面/进度/播放状态） | 仅内置 PlayerCap hook；无 SMTC、无歌词 API、无在线歌词兜底 |
| 歌词（逐字 / 翻译 / 音译） | 仅 PlayerCap hook；旧在线歌词匹配与「歌词 API」设置已移除 |
| 歌词样式 / 动画 / 背景 / 字幕 / 帧率 / 界面缩放 | 前端设置，localStorage；缩放默认 100% |
| 外部播放器歌词/进度/频谱（汽水音乐等） | 内置 PlayerCap v4.0.11，hook-only；`/audio-ws` 频谱；汽水 inspector + 网易云 CDP 已实测；Spotify / 酷狗 / 酷我 / COOL Radio CDP 实验性；其它只读 |
| 模组（安装、启停、zip 导入、市场搜索、SHA-256 校验、文件管理） | C# |
| AI 主题 + 云端缓存 | C# |
| 多端同步（被控端 / 控制端） | C# 原生 LAN v2 协议 |
| 字体 / 视频 / 图片 / 频谱音频选择 | C# 文件对话框 + 资源拦截路由 |
| 播放页透明背景 / 妙控窗 / 壁纸模式 / 托盘 / 点击穿透 / 窗口置顶 | 上游 UI：主窗口透明底、RemoteControlApp、WorkerW；WindowControls 标题栏 |
| 状态栏歌词 / 锁屏 / Android 应用过滤 | ⛔ Android 专属，接口返回无害值/不可用；「歌词 API」功能已删除 |
| 智能动感（Folia 舞台节拍） | ⛔ Windows 无 Folia 桥接，返回不可用 |

## 结构

```
shell/Program.cs         窗口、WebView2、虚拟主机、资源拦截、回调
shell/Setup.cs           安装向导 / 清单式安全卸载器（只删登记文件）
shell/shim.js            把宿主对象包装成 window.FoliaNative（与安卓同名同签名）
shell/build.ps1          编译外壳、拷贝资源、生成单文件安装包 exe
shell/native/
  NativeBridge.cs        [ComVisible] 的桥：state/lyric/control/... 全部方法
  Media.cs               hook-only 播放适配器（PlayerCap → 状态/LAN；无 SMTC）
  LyricsManager.cs       旧在线歌词匹配（hook-only 后自动匹配不再调用）
  LyricsSources.cs       旧在线歌词源（保留代码，hook-only 不使用）
  LyricsParser.cs        LRC / 逐字 LRC / YRC / KRC / QRC / TTML
  PlayerCapClient.cs     通用外部播放器接入：WebSocket 事件 → 逐字歌词/进度/封面
  PlayerCapRunner.cs     内置 PlayerCap：一次性同意、暂存到 TEMP、启动/退出
  PlayerCapAudio.cs      /audio-ws 频谱帧 → __foliaSpectrum
  SodaTransport.cs       汽水 inspector 控制/seek/上下曲（hook 控制）
  NetEaseTransport.cs    网易云 CDP 控制：暂停/切歌/拖动（hook 控制）
  PlayerCdpTransport.cs  Spotify/酷狗/酷我/COOL Radio CDP 控制（实验性）
  TrayController.cs      系统托盘菜单
  WallpaperHost.cs       壁纸模式 WorkerW 挂载
  OverlayWindow.cs       旧的全屏悬浮窗（已停用，不再创建）
  RemoteWindow.cs        妙控窗（?page=remote，透明 WebView2）
  FloatingWebViews.cs    浮窗共享的 WebView2 装配/资源拦截
  CoverRepo.cs           初叶 Meting API 封面 + 本地渐变占位图
  LyricSearchJobs.cs     手动搜索任务与异步补封面
  Mods.cs                模组与市场（镜像探测、缓存、异步安装进度）
  FileManager.cs         两栏文件管理（fsList/fsCopy/...）
  Ai.cs / AiCloud.cs     AI 主题与 AI 云缓存
  UpdateChecker.cs       Windows 更新检查（默认 GitHub Releases API；静态备用 main/update.json）
  LanService.cs          LAN 门面：角色/预置/状态覆盖/路由
  LanHost.cs             被控端 HTTP+UDP 服务、配对、权限、命令队列
  LanLink.cs             控制端发现、配对、轮询、远端状态、命令
  LanProtocol.cs         协议工具、QR 编码、JSON、网络工具
  LocalFiles.cs / Settings.cs / Json.cs / SelfTest.cs
server/                  Node 参考实现（旧版，保留用于对照；原生版不依赖它）
webdist/                 前端构建产物（Lite 2.3.6 + 去唤起 + 上游窗框，Windows 标题本地化）
third_party/PlayerCap/   内置 PlayerCap v4.0.11（MIT，含 LICENSE/NOTICES/默认 config）
web-patches/             前端补丁（windows-all.patch）、Windows 品牌替换脚本与说明
```

### 桥怎么接的

Android 用 `addJavascriptInterface(NativeBridge, "FoliaNative")` 提供**同步**方法；桌面端用 WebView2 的 `AddHostObjectToScript("FoliaNative", bridge)`，同样是同步调用。`shim.js` 在文档创建时注入，把 `chrome.webview.hostObjects.sync.FoliaNative` 的方法转发到 `window.FoliaNative`，前端 `bridge.ts` 一行没改。shim 只暴露宿主实际有的方法，旧接口缺失时前端自动走兼容分支。

原生回调（选完字体、模组导入、AI 返回、云缓存结果）优先走 `PostWebMessageAsJson` → shim 里 `eval` 执行页面上的 `__foliaXxx`；搜索/模组市场安装另提供同步轮询接口。

页面从虚拟主机 `https://folia.local/index.html` 加载；`/user` `/font` `/video` `/spectrum` `/mods` `/__cover` 由 `WebResourceRequested` 从本地目录读出来返回。

## 构建

```powershell
# 仓库已带构建好的 webdist，通常直接跑 build.ps1 即可。
# 需要改前端时：web-patches/windows-all.patch 是对 Folia-Lite clean HEAD 的完整补丁
#（去唤起 + 上游窗框 LiteWindowChrome + 播放页透明背景 + 关于页仓库地址）。
# 应用到 Folia-Lite 的 web/src，在 web 目录执行：
#   npx vite build --outDir <临时目录> --emptyOutDir
#   node web-patches/postbuild-windows.mjs <临时目录> webdist/favicon.ico
#   把产物复制回本仓库 webdist 后，git -C Folia-Lite checkout -- web/src 还原。
#
# 首次构建若 shell/packages/webview2 还没解压：
#   node fetch-webview2.mjs   # 下载 webview2-*.zip；build.ps1 会自动解压。
#
# 需要 Roslyn csc.exe（VS2022 的 MSBuild\Current\Bin\Roslyn\csc.exe，或在 PATH 中）。
powershell -ExecutionPolicy Bypass -File .\shell\build.ps1
```

构建脚本会清掉旧 `dist` 并生成 `dist\Folia-Lite\` 与单文件安装包 `dist\Folia-Lite-Win-Setup-v0.0.8.exe`（附 `.sha256`）。WebView2 SDK 的 zip 留在 `shell/packages/`（解压目录不入库）。

调试：`Folia-Lite.exe --selftest` 会把歌词源自检结果写到程序目录的 `selftest.log`；`--data <目录>` 可以换数据目录（便携模式）；`WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--remote-debugging-port=9223` 可开 WebView2 远程调试。

## 已知限制

- 只支持 Windows 10 1809+ / Windows 11；需要 WebView2 运行时（向导会引导安装）。
- 没有代码签名，首次运行可能被 SmartScreen 提示「更多信息 → 仍要运行」。
- 网易云搜索接口对部分网络会返回「操作频繁」；这时 QQ / 酷狗 / 汽水 / LRCLIB 仍能匹配（酷狗/汽水常给逐字歌词）。
- hook-only 只提供 PlayerCap 的当前曲目，没有完整播放器队列；上一首/下一首仅汽水音乐 / 网易云音乐（已实测）以及实验性的 Spotify / 酷狗 / 酷我 / COOL Radio 通过 hook 控制可用。多端同步被控端也只提供当前曲目（单条队列），队列点播/打乱不可用。
- 状态栏歌词 / 锁屏 / Android 应用过滤 / 旧「悬浮窗与唤醒」设置仍是 Android 专属，Windows 上已隐藏/不会生效；「歌词 API」功能已从 Windows 版删除。
- 「播放页透明背景」是主窗口透明（不是另开窗口）：透明色键下可见内容仍可点，透明区域也会接住点击；要点击穿透请配「主窗口点击穿透（锁定）」。Wayland/远程桌面等合成器不支持时可能看不到透明。壁纸模式与透明背景组合未做完整验证。
- 壁纸模式在 Win10 classic WorkerW 上实测；Win11 24H2 的 raised/Progman 兜底只写了代码未实测，Explorer 重启后需重新开启壁纸模式。
- PlayerCap v4.0.11 已内置；它没有统一的播放控制/seek API，汽水音乐（inspector）与网易云音乐（CDP）已实测，Spotify / 酷狗 / 酷我 / COOL Radio（CDP）为实验性；QQ / Apple / 全民K歌只读（不会回退 Windows SMTC）。首次启用确认后会按其默认设置检查更新、上报匿名统计与崩溃诊断（见 `third_party/PlayerCap/THIRD_PARTY_NOTICES.md`），部分播放器需要管理员权限；首次运行还会显示约 10 秒隐私倒计时。PlayerCap 在 `%TEMP%\Folia-Lite-Win\PlayerCap` 的运行时副本会随它自己的自动更新升级，下次启动只有在包内版本更高时才会覆盖。
- PlayerCap 的 `play_time` 已含它自身为播放器调的偏移，Lite 设置里的时间轴偏移仍会叠加；远程封面只在 PlayerCap 提供 `cover_base64` 或 https 封面 URL 时显示。
- 顶部自绘标题栏按钮默认只在鼠标移到窗口顶部时出现（与上游一致）；点击穿透时右上热点会临时恢复可交互，露出解锁按钮。多屏/高 DPI 下标题栏与热点仅按主屏/100% 标定过。
- 多端同步暂不支持在 Windows 控制端选择二维码图片或扫描二维码；请用扫描到的设备列表 + 6 位配对码，设置页可显示被控端二维码。
- 更新检查默认读取本仓库 GitHub Releases API（只检测稳定版）；`main/update.json` 是静态备用清单。离线或无网络时「关于」页会提示「检查更新失败」。可用 `FOLIA_UPDATE_MANIFEST_URL` 或 `updateManifestUrl` 覆盖，不会读取 Android 发布源。下载页打开本仓库 Releases。
- 手动选择的歌词在重启后由缓存继续生效（缓存 v5），但 `manual` 标记不再保持；旧 1.2.2 歌词缓存会自动失效并重新匹配。
- AI 主题无 multi-WebView 请求去重（Windows 有主界面/妙控窗等多个 WebView）；极慢的 AI 端点可能要等前端超时或 600 秒网络超时。

## 许可

AGPL-3.0。界面组件来自 [Folia](https://github.com/furry-maimai-fork/folia-major)，原生逻辑移植自 [Folia-Lite](https://github.com/furry-maimai-fork/folia-lite)。内置的 [Metabox-Nexus-PlayerCap](https://github.com/VTB-LINK/Metabox-Nexus-PlayerCap) v4.0.11 为 MIT 许可，全文见 `third_party/PlayerCap/LICENSE` 与 `THIRD_PARTY_NOTICES.md`。应用图标取自手机版 Folia-Lite 的 Android 启动图标（`app/src/main/res/mipmap-xxxhdpi/ic_launcher.png`）。
