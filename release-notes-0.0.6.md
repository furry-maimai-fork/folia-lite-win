# Folia-Lite Windows 0.0.6

同步安卓 **ae026f6 / Folia-Lite 2.3.6**：模组目录后台异步加载、无歌提示层级修复、限帧记住上次档位。保留 0.0.5 的安装/卸载安全限制与全部 hook 功能。

## 下载与安装

- 下载 `Folia-Lite-Win-Setup-v0.0.6.exe`，双击运行即可（单文件安装包，无需解压）。
- **安装时先选择上级目录**（默认 `%LOCALAPPDATA%\Programs`）：安装器会自动创建 `Folia-Lite` 子文件夹并安装进去；不能直接选择 `Folia-Lite` 文件夹。
- 默认最终目录 `%LOCALAPPDATA%\Programs\Folia-Lite`，不需要管理员权限；首次运行需要 WebView2 运行时（安装向导可引导安装）。
- 安装包 SHA-256：`7599971b357ff539505236c25acd659843b9fdc80175433b1968eb8334663811`
- 程序目录约 39.2 MB（含内置 PlayerCap），安装包约 20.7 MB；可覆盖安装到已有 `Folia-Lite` 子文件夹。

## 0.0.6 更新（同步安卓 ae026f6）

- **模组目录后台异步加载**：前端对齐 2.3.6，新增 `fetchModMarketCatalogAsync` / `modMarketCatalogAsync` 桥；Windows 新增 `Mods.CatalogAsync`，结果经 `consumeCallback` 返回。同步入口 `modMarketCatalog()` 改为只读缓存并后台刷新，不再在 WebView UI 线程等网络；模组页更新检查/市场列表加载为异步，并带序号防过期结果。
- **无歌提示层级修复**：`LiteStatusToast` 按新逻辑挂进 `.lite-player` 层叠上下文，真正排在设置面板下方（ae026f6）。
- **限帧记住上次档位**：关闭限帧前记住当前档位，再次开启恢复到上次选择，不再重置回 60（2.3.6）。
- **Windows 桥补齐**：新增 `modMarketCatalogAsync`（shim 方法表 + NativeBridge + Mods.CatalogAsync），其余 Android 原生差异（Kotlin/Gecko）不适用于 Windows。
- **保留 0.0.5 安全修复**：安装器必须先选上级目录并自动创建 `Folia-Lite` 子文件夹；卸载器只删除 `install-manifest.txt` 登记的文件，不递归删目录、不删额外文件，拒绝磁盘根目录与清单缺失场景。
- 包含 0.0.4 的全部功能：网易云 / 汽水已实测 hook 控制，Spotify / 酷狗 / 酷我 / COOL Radio 实验性 CDP 控制；hook-only（无 SMTC/歌词 API/在线歌词兜底）；妙控窗透明度与拖动修复；歌词来源显示 `hook`；点击画面不隐藏鼠标。

## 注意事项

- 0.0.6 仍没有代码签名：首次运行/安装可能被 SmartScreen 拦截，请选择「更多信息 → 仍要运行」。
- PlayerCap 为独立第三方（MIT）：首次启动会显示约 10 秒隐私提示，默认检查更新并上报匿名统计/崩溃诊断；可能重启播放器以接入调试端口。详见包内 `playerCap/THIRD_PARTY_NOTICES.md`。
- Spotify / 酷狗 / 酷我 / COOL Radio 的控制仍是实验性（本机未安装，未实机验证）；QQ 音乐 / Apple Music / 全民K歌仍为 hook 只读。
- 如果之前用 0.0.4 及更早版本装到磁盘根目录（如 `D:\`），旧的 `D:\Uninstall.exe` 仍可能递归删除该目录，请不要再运行它；请手动删除旧文件后用 0.0.6 选择 `D:\` 作为上级目录重装到 `D:\Folia-Lite`。

仓库：<https://github.com/furry-maimai-fork/folia-lite-win>
问题反馈：<https://github.com/furry-maimai-fork/folia-lite-win/issues>
