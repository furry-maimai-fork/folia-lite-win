# Folia-Lite Windows 0.0.7

修复 0.0.6 之后的几个实际使用问题：歌词恢复、模组下载、设置页误关闭、多端同步封面与随机样式。同步安卓 `ae026f6` 的 0.0.6 内容全部保留。

## 下载与安装

- 下载 `Folia-Lite-Win-Setup-v0.0.7.exe`，双击运行（单文件安装包，无需解压）。
- **先选择上级目录**（默认 `%LOCALAPPDATA%\Programs`）：安装器自动创建 `Folia-Lite` 子文件夹并安装进去；不能直接选择 `Folia-Lite` 文件夹。
- 安装包 SHA-256：`ed87895d6a2b236e8ddd87bbab708e169c6cb815a38a1ed1a1a9f95910bdbcb8`
- 大小约 20.7 MB；可直接覆盖安装到已有 `Folia-Lite` 子文件夹（`install-manifest.txt` 清单会自动并集旧记录）。

## 0.0.7 修复

- **歌词读取（PlayerCap 空闲卡死）**：对齐 `smtc-bridge` 0.7.6 的恢复逻辑。启动时读取 `127.0.0.1:8765/service-status`；若确认是 PlayerCap（有 version）但 `player_running: []`，说明它卡在 `waiting_process` 空闲态、之后打开播放器也接不上。此时按端口找到监听 PID、确认映像是 `Metabox-Nexus-PlayerCap.exe`，结束它并启动新的暂存实例。只针对默认 8765 端口、且 `playerCapConsent=true` 的空闲服务；正在运行播放器的服务照常复用。
- **模组下载 HTTP 404 / 超时**：系统代理（IE/HttpWebRequest 默认读取）会把大文件流卡到超时，之后回退到旧镜像得到 HTTP 404，掩盖官方源真正错误。下载请求改为 `Proxy = null` 直连；官方源失败的真实错误不再被镜像 404 覆盖。
- **Windows 防火墙**：被控端需要放行专用网络。曾点取消会留下 `folia-lite` Block 规则导致控制端扫描/扫码一直超时；本机已清理该规则并放行 Folia-Lite TCP `45871-45880` / UDP `45870`。README 增加了修复步骤。
- **设置页误关闭**：在设置面板内（含 Folia 多端同步折叠区）点击空白/面板外空白，不再关闭设置页或切换隐藏界面；请用关闭按钮/把手/返回键关闭。修复同时覆盖普通播放页与莫奈/立体景/町景的窗口级手势。
- **封面同步**：`PlayerCapClient.TrackSnapshot()` 现在带上 `cover`；LAN 被控端 `/api/state` 的 `track.cover` 会发送封面 URL。Windows 本机 `folia.local` 封面会转成 `data:image/...`（≤2MB）；Windows 控制端也接受 data URL 封面。手机端无需更新即可显示封面。
- **随机样式同步（需手机 2.3.7 测试包）**：被控端收到控制端发来的具体样式（`setStyle` 或带 `mode` 的 `applyStyle`）后会退出自身的“每首随机”，避免被控端继续随机换样式；`applyStyle` 还支持 `randomEnabled` / `randomModes` 可选字段。安卓 2.3.7 测试 APK 会在随机模式下把每首实际抽到的 `mode` 直发被控端（即使未开「同步两端样式」），让 Windows 被控端跟随手机的随机结果。
- 保留 0.0.5 安装/卸载安全限制、0.0.6 的模组目录异步加载、无歌提示层级与限帧记忆，以及 0.0.4 的 hook-only / 播放器控制。

## 已验证

- 0.0.7 应用：`version=0.0.7`，`latest=0.0.7`；PlayerCap 连接后歌词 26 行；`/api/state` 的 `track.cover` 已包含封面。
- 设置页空白点击后仍保持打开（面板不丢），配对窗口持续开启。
- 安装/卸载安全回归沿用 0.0.5：只删清单登记文件、额外文件保留。

## 注意事项

- 仍无代码签名：SmartScreen 提示请选择「更多信息 → 仍要运行」。
- 手机控制端请安装安卓 2.3.7 测试 APK（随机样式同步需要）；封面同步对旧手机端也生效。
- 被控端与控制端需在同一 Wi-Fi；被控端要停在「设置 → Folia 多端同步」并让配对窗口开启。若 Windows 防火墙曾拦截，见 README 的防火墙修复。
- PlayerCap 为独立第三方 MIT 组件：首次启动约 10 秒隐私提示，默认检查更新并上报匿名统计/崩溃诊断；详见包内 `playerCap/THIRD_PARTY_NOTICES.md`。
- 0.0.4 及更早若直接装到磁盘根目录（如 `D:\`），旧 `D:\Uninstall.exe` 仍可能递归删除该目录，请勿再运行；请手动清理后重装到 `D:\Folia-Lite`。

仓库：<https://github.com/furry-maimai-fork/folia-lite-win>
问题反馈：<https://github.com/furry-maimai-fork/folia-lite-win/issues>
