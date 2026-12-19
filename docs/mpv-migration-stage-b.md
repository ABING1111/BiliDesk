# libmpv 迁移 · 阶段 B（引擎落地，2026-12-19）

范围：`BiliDesk/Services/Playback/` 新增 libmpv 引擎，**尚未接入 `PlayerWindow`**（阶段 C 做替换）。
探针与实测记录见 `C:\Agent\Bilidesk-work\mpvprobe\RESULTS.md`（§5）。

## 新增文件

| 文件 | 职责 |
| :--- | :--- |
| `Services/Playback/MpvNative.cs` | libmpv-2.dll 最小 P/Invoke 面（生命周期/选项与属性/命令/属性观察/日志/事件），对应 client API 2.7 |
| `Services/Playback/MpvMediaSource.cs` | 媒体源形态（`VodDash` / `Progressive` / `Live` / `LocalFile`）+ 快照 `MpvPlaybackSnapshot` + `MpvEndReason`/`MpvEndFileInfo` |
| `Services/Playback/MpvEngineConfig.cs` | 引擎构造参数（`WindowHandle`/硬件解码/vo/ao/缓存/HDR 提示/日志级别/`ExtraOptions`） |
| `Services/Playback/MpvOptionsBuilder.cs` | **纯逻辑**：初始化选项、日志级别归一化、逐文件选项、观察属性清单（单测覆盖） |
| `Services/Playback/MpvPlayerEngine.cs` | 唯一内核实现：加载/播放/暂停/seek/倍速/音量/静音/音轨/停止 + 属性观察 + 事件 + 快照 |
| `BiliDesk.Tests/MpvOptionsBuilderTests.cs` | 38 条契约测试 |
| `BiliDesk/BiliDesk.csproj` | 新增条件项：`libmpv\win-x64\libmpv-2.dll` → 输出根目录 `libmpv-2.dll`（DLL 123MB 不入库，见 `.gitignore`） |

## 与阶段 A 探针不同的关键实测结论

1. **不再用 `mpv_command_node` 传 `loadfile` 第 4 参（per-file options）**：在 mpv 0.42 实测 rc=0 但
   `audio-files` 与 `start` 都不生效（NODE_MAP 与 NODE_ARRAY 两种形态都试过）。
   引擎改为初始化后设属性再 `loadfile`：
   - `options/audio-files = <音轨 URL>`（无音轨写 `""` 清掉）；
   - `options/start = <秒>`（不续播写 `"none"`，`"no"` 被拒）。
   两者都是粘性选项 ⇒ **每次 `Load` 都必须显式重写这两个属性**。
2. `estimated-frame-number` 收不到属性变更通知（observe 也收不到）→ 引擎只在 `Snapshot` 读取时直读一次补齐；
   `SnapshotChanged` 事件里的快照保留观察值，需要精确帧号请读 `Snapshot`。
3. 逐文件选项失败不抛异常：记入引擎 `OptionFailures`（诊断用），继续放视频（与旧行为一致）。
4. 初始选项固定关闭外部干扰：`config/load-scripts/osc/input-default-bindings/input-vo-keyboard/terminal/ytdl = no`，
   全局带 `user-agent` + `referrer=https://www.bilibili.com/`（阶段 A 已验证）。

## 验收（探针 `MpvProbe.exe engine` 直接驱动引擎，不经过 WPF）

- 无窗 DASH 1080p HEVC + 独立音轨：`ALL_PASS`（firstPos ~0.8s，tracks=2/aid=1/aac，avgFps 29.8，stop 事件 ~38ms）
- WinForms `wid` + `gpu-next` + `wasapi` + 全套 transport：`ALL_PASS`
  （firstPos ~2.7s，hwdec d3d11va，display 120Hz；倍速 2x→59.9fps；暂停保持位置；恢复播放；精确 seek 200s 落地 23ms；音量/静音；stop 7ms）
- `--start=120` 续播：`ALL_PASS`（首位置 120.00s）
- `--audio=no`：`ALL_PASS`（tracks=1，确认 `options/audio-files=""` 清得掉）
- 直播 FLV（房间 6，gpu-next + wasapi）：`ALL_PASS`（firstPos ~1.15s，30fps，0 丢帧）

全量测试：`dotnet test BiliDesk.Tests/BiliDesk.Tests.csproj -c Debug` → **2144 通过**（含新增 38 条）；
`BiliDesk` 构建 0 警告 0 错误。

## 待办（阶段 C 起）

- 替换 `PlayerWindow` 26 个 partial 的 `_mp.*`/`LibVLCSharp`；新建 `MpvVideoView`（HwndHost + 透明浮层窗）并重做
  `VideoBackdropInterop`/`HwndPrune` 对 mpv 窗口树的白边/黑闪处理；删 `VlcCore`、LibVLCSharp 包与 `TrimLibVLCPlugins`。
- 策略重接（Stall/VoutFreeze/PlaybackEnd/SoftwareDecodeFallback/BufferPolicy/LiveReconnect/AudioHealth/AudioOutage）。
- `VideoPreviewService` 迁移期先禁用（入口在 `App.xaml.cs` / `VideoCard`），稳定后用 `MPV_RENDER_API_TYPE_SW` 重写。
- HDR/DV 逐档解锁仍被账号权限卡住（当前会话无 4K/杜比权限，见阶段 A 记录）。

## libmpv 原生库获取（不入库）

- 来源：`https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261210`
  asset `mpv-dev-x86_64-20261210-git-afd386480c.7z`（sha256 `9f7cb0c52e4e1297aa5ab2e33fe59273b81646a8d93b9361042d8d4c875d3af5`，实测约为 mpv v0.42.0-269-gafd386480）
- 解包后把 `libmpv-2.dll` 放到 `BiliDesk/libmpv/win-x64/libmpv-2.dll`（已在 `.gitignore` 中忽略）；
  构建/发布会自动复制到输出根目录 `libmpv-2.dll`。本机缓存见 `C:\Agent\Bilidesk-work\.libmpv\`。
- 许可：mpv 为 GPLv2+（构建的 FFmpeg 为 GPL 配置），与 BiliDesk GPL-3.0 兼容；分发时必须保留 mpv/FFmpeg 许可与源码获取方式。
- ★ 沙箱/低完整性进程读不到机器证书存储 → libmpv(curl) 报 `SSL peer certificate ... verify failed`；
  探针或 Debug 目录需 `icacls <dir> //setintegritylevel Medium //T //C`（正式安装版/便携版为 Medium 不受影响）。
