# Folia-Lite Windows 0.0.8

修复 AI 主题云缓存延迟测试/查询被系统代理卡住而超时的问题；包含 0.0.7 的歌词、模组下载、设置页、封面/随机样式修复。

## 下载与安装

- `Folia-Lite-Win-Setup-v0.0.8.exe`（单文件）；选择上级目录，安装器自动创建 `Folia-Lite` 子文件夹。
- SHA-256：`7afbdc9bf762c2714145da522bd936c005dbe7e5714e4e4a04300f03b1c5bcb3`

## 0.0.8 修复

- **AI 主题云缓存 / 测延迟**：`AiCloud` 的 `/api/ai-cache` 请求（含 `songs?limit=1` 延迟测试）改为 `Proxy = null` 直连，与更新器一致。此前 HttpWebRequest 走系统代理 127.0.0.1:7897 会超时，界面显示「连不上（超时或被拦住了）」。
- 本机实测：改直连后延迟请求能在约 1.1 秒内拿到 HTTP 响应（不再是超时）；但当前 `https://api.folia-ce.cn/api/ai-cache/songs?limit=1` 服务端返回 **HTTP 502**（`error code: 502`，curl/Node 直连同样如此），所以界面仍可能提示不可用。这是云端服务端故障，需要服务端恢复；本机网络/代理已不再卡住。
- 包含 0.0.7 全部修复：PlayerCap 空闲 `player_running: []` 自动重启（读不到歌词）；模组下载 `Proxy = null` 与错误保留；设置页点空白不关闭；被控端 `/api/state` 带封面；控制端选具体样式/随机时被控端退出自己的随机并跟随。
- 包含 0.0.6 前端同步（ae026f6）、0.0.5 安装/卸载安全限制。

## 配套手机测试包

- 安卓 **2.3.7** 测试 APK：`D:\folia\Folia-Lite\Folia-Lite-2.3.7.apk`（标准 WebView 版，arm64，14.8 MB，SHA-256 `a4c087b9f8adbafd513dd3a4e787bf3f24c3cc1473610a05d0f5d3c92b3df77a`，与 2.3.6 同签名可覆盖安装）。
- 2.3.7 在前端新增：控制端开启「每首随机」时，把每首实际抽到的 mode 通过 `lanApplyStyle` 直发被控端（即使未开「同步两端样式」），Windows 被控端会跟随手机随机结果并退出自己的随机，避免两边各自随机。
- 封面同步由 Windows 0.0.8 被控端提供；手机端 2.3.6+ 已接受 https/data 封面。

## 注意事项

- Windows 防火墙：被控端需放行专用网络；控制端搜索不到/扫码超时见 README 的防火墙修复（清理名为 folia-lite 的 Block 规则，放行 TCP 45871-45880 / UDP 45870）。
- 无代码签名；SmartScreen 请选择「更多信息 → 仍要运行」。
