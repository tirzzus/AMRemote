# AMRemote — Apple Music Windows 遥控器

用 iPhone（或任何手机/平板的浏览器）遥控 Windows 版 Apple Music 的播放、暂停、切歌、音量、进度和当前歌曲信息。**只在局域网内工作**，不依赖云服务，不上传任何数据，不读取账号。

> 免责声明：本项目与 Apple 无关。"Apple Music" 是 Apple Inc. 的商标。需要你自己的 Apple Music 订阅。

---

## 功能

| 能力 | 状态 | 说明 |
|---|---|---|
| 读取歌曲名 / 艺人 / 专辑 | ✅ | 通过 SMTC 实时读取 |
| 封面大图 | ✅ | SMTC 缩略图，独立缓存端点 |
| 播放状态 / 进度 / 时长 | ✅ | 实时推送 |
| 播放 / 暂停 | ✅ | 实测生效 |
| 上一首 / 下一首 | ✅ | 实测生效 |
| 停止 | ✅ | SMTC 支持 |
| 音量增减 | ✅ | WASAPI 会话级（只调 Apple Music 音量），暂停时回退系统主音量 |
| 进度拖动 (seek) | ✅ | UI Automation（LCDScrubber Slider），实测跳转生效 |
| 随机 / 循环切换 | ✅ | UI Automation（ShuffleButton/RepeatButton），实测生效 |
| 断线重连 / 锁屏恢复 | ✅ | WebSocket 自动重连 + visibilitychange |
| Apple Music 未启动自动拉起 | ✅ | ShellExecute AUMID |
| 只跟随 Apple Music 会话 | ✅ | 按 AUMID 前缀过滤，不控制其他播放器 |
| PIN 配对 + 记住设备 | ✅ | 首次 PIN（随机生成），之后 token 免输 |
| 双语界面 | ✅ | 简体中文 / English，手机端可切换，桌面端跟随系统语言 |

---

## 架构

```
┌─────────────┐   WebSocket + HTTP    ┌──────────────────────────┐
│ iPhone Safari│ ◄──────────────────► │ Windows 服务端 (C# .NET 8) │
│  (PWA 网页)  │   局域网 :8675        │                          │
└─────────────┘                       │  ┌────────────────────┐  │
                                      │  │  SMTC 核心          │  │
                                      │  │  (WinRT 投影)       │  │
                                      │  └─────────┬──────────┘  │
                                      │            │ 读/控制     │
                                      │  ┌─────────▼──────────┐  │
                                      │  │ Apple Music for    │  │
                                      │  │ Windows (UWP)      │  │
                                      │  └────────────────────┘  │
                                      │  ┌────────────────────┐  │
                                      │  │ 音量 (IAudioEnd-   │  │
                                      │  │ pointVolume)       │  │
                                      │  └────────────────────┘  │
                                      │  ┌────────────────────┐  │
                                      │  │ 托盘图标 + 开机自启  │  │
                                      │  └────────────────────┘  │
                                      └──────────────────────────┘
```

**组件：**

- `Server/SmtcCore.cs` — SMTC 会话管理、状态读取、控制命令
- `Server/VolumeController.cs` — WASAPI 会话级音量（IAudioSessionControl2 + ISimpleAudioVolume，暂停回退主音量）
- `Server/AppleMusicLauncher.cs` — 自动拉起 + 封面读取
- `Server/StateHub.cs` — 状态轮询 + WebSocket 广播 + 封面缓存
- `Server/AppConfig.cs` — PIN 配对（随机生成）/ 设备记住 / 配置持久化
- `Server/MdnsResponder.cs` — 轻量 mDNS 响应器（amremote.local 备用域名）
- `Server/Program.cs` — HTTP/WebSocket 服务器 + 托盘 + 二维码运行时生成（QRCoder）
- `Server/wwwroot/` — 零依赖前端（HTML/CSS/JS PWA，双语）

---

## SMTC 原理

**SMTC（System Media Transport Controls）** 是 Windows 10/11 的系统级媒体控制接口。任何播放器（Apple Music、Spotify、浏览器等）播放时，都会向系统注册一个媒体会话，通过 `GlobalSystemMediaTransportControlsSessionManager` 可以：

1. **枚举所有会话**，识别哪个是 Apple Music（通过 `SourceAppUserModelId`，实测为 `AppleInc.AppleMusicWin_nzyj5cx40ttqa!App`）
2. **读取元数据**：歌名、艺人、专辑、封面缩略图
3. **读取播放状态**：Playing / Paused / Stopped
4. **读取进度**：position / endTime / minSeekTime / maxSeekTime
5. **发送控制命令**：`TryPlayAsync` / `TryPauseAsync` / `TrySkipNextAsync` / `TrySkipPreviousAsync` 等

这等价于耳机/键盘上的媒体键，**不需要官方 API、不需要账号密码、不注入进程**。

**为什么不用官方 API：** Apple Music for Windows 没有公开的本地控制 API（MusicKit 需要付费开发者账号且只用于曲库查询，不提供播放控制）。SMTC 是唯一合法、稳定的系统级方案。

---

## 已知限制（如实说明）

### SMTC 不暴露、但已用 UI Automation 补齐的能力

Apple Music 没有通过 SMTC 暴露以下能力，本工具通过 **UI Automation**（Windows 无障碍 API，按 `AutomationId` 语义化定位控件，**不是坐标点击**）补齐：

1. **进度拖动 (seek)**：定位进度条控件 `AutomationId="LCDScrubber"`（RangeValuePattern 可写），`SetValue` 驱动跳转，实测 145s→90s、39s→100s 真实生效。
2. **随机 (shuffle)**：定位 `ShuffleButton`（TogglePattern），`Toggle` 切换，实测状态 False↔True。
3. **循环 (repeat)**：定位 `RepeatButton`（InvokePattern），实测「不重复」→「全部重复」→「重复一首」循环切换。

> UI Automation 的代价：Apple Music 主窗口需在运行状态（最小化也可，但窗口不能完全销毁）。这是 BrimDeck 等成熟项目采用的同一方案。

### 其他限制

- **音量是"会话级"**：通过 WASAPI `ISimpleAudioVolume` 只调 Apple Music 进程音量，打游戏/看视频不受影响。但 Apple Music **暂停时不持有音频会话**（Windows 音量混音器里它的滑块也会消失），此时回退到系统主音量。这是 Windows 音频架构的固有行为。
- **点播需窗口可见**：从待播清单点歌播放需 Apple Music 窗口可见（最小化会自动还原弹一下）。
- **mDNS 备用域名可能不可靠**：某些 Windows 机器上 5353 端口被浏览器/ChatGPT/NVIDIA 等程序抢占，`amremote.local` 域名时灵时不灵。默认主推 IP 直连（100% 通），域名仅作备用。

---

## 安装

### 前置

- Windows 10 / 11（Apple Music for Windows 已从 Microsoft Store 安装并登录）
- 手机与电脑在同一局域网（访客网络若隔离设备则不可用）

### 方式一：绿色版 zip（推荐，无需编译）

1. 从 Release 下载 `AMRemote-windows-x64.zip`，解压到任意目录。
2. 双击 `setup.bat`（自动：复制到 `%LOCALAPPDATA%\AMRemote` + 防火墙放行 + 注册"随 Apple Music 拉起"计划任务）。
3. 打开 Apple Music，AMRemote 自动启动并驻留托盘。
4. iPhone Safari 打开托盘弹窗里的地址（或扫二维码），输入 PIN 配对。

### 方式二：从源码编译

1. 编译（需要 .NET 8 SDK）：
   ```bat
   scripts\build.bat
   ```
2. 一键安装（复制文件 + 防火墙放行 + 计划任务）：
   ```bat
   scripts\install.bat
   ```
3. 运行服务端（或打开 Apple Music 自动运行），托盘图标会显示**配对 PIN 码**。
4. iPhone Safari 打开 `http://<电脑局域网IP>:8675`，输入 PIN 配对，之后自动记住设备。

### 防火墙放行（手动，若脚本失败）

```
netsh advfirewall firewall add rule name="AMRemote" dir=in action=allow protocol=TCP localport=8675
```

> 端口默认 `8675`，可在 `%APPDATA%\AMRemote\config.json` 修改 `Port` 字段后重启。

### 卸载

```
scripts\uninstall.bat
```

> **换网络提示**：二维码和地址是**运行时按当前 IP 动态生成**的，源码不含任何硬编码 IP。换网络后点托盘图标重新看新地址/扫新码即可。

---

## 安全

- **仅局域网**：监听 `0.0.0.0` 但请用 Windows 防火墙限制到家庭/专用网络，**不要**做公网端口映射。
- **PIN 配对**：首次连接需输入 6 位 PIN（恒定时间比较防时序攻击），验证通过后服务端生成随机 token 持久化，之后前端带 token 免输。
- **WebSocket 首条消息认证**：token 只通过 WebSocket 消息发送，不进 URL，避免进服务器日志。
- **不收集任何数据**：不读取 Apple ID、不读取账号信息、不上传任何东西、无任何外部网络请求（除了你主动开的歌词等，本工具不含）。

---

## 验收自测（已在本机实测通过）

| 项 | 结果 |
|---|---|
| SMTC 识别 Apple Music 会话 | ✅ `AppleInc.AppleMusicWin_nzyj5cx40ttqa!App` |
| 读取歌名/艺人/封面/进度 | ✅ 实测（478KB 高清封面） |
| 播放/暂停真实生效 | ✅ 实测状态 `4→5→4` |
| 上一首/下一首真实切歌 | ✅ 实测 `Pure → 她和時間跳華爾茲` |
| 音量读写 | ✅ 实测 27%↔32% |
| WebSocket 配对→认证→推送→控制 | ✅ 端到端实测通过 |

---

## 参考的同类项目

- [zack-lz/Apple-Music-Remote](https://github.com/zack-lz/Apple-Music-Remote) — 架构最完整，PIN 放 URL fragment、WebSocket 首条消息认证等安全实践
- [Aryan221224/AppleMusicRemote](https://github.com/Aryan221224/AppleMusicRemote) — 浏览器模式 + UI Automation 模式双轨
- [BrimDeck](https://github.com/MoFeng2223/BrimDeck) — 明确文档：Apple Music 的 seek/shuffle/repeat 需 UI Automation
- [rightkit-remote-gateway](https://docs.rs/rightkit-remote-gateway) — Rust 实现，确认 Apple Music AUMID 匹配前缀
