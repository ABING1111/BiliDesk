# libmpv 迁移 · 阶段 D（收尾：设置清理、缓冲映射、日志命名；2026-12-19）

阶段 C 已把 `PlayerWindow` 全部切到 libmpv 并删掉 LibVLC 依赖。阶段 D 负责把 VLC 时代遗留的
设置项、缓冲策略映射、诊断日志命名清理干净，并保留 HDR/DV、预览重写与真机完整回归的后续项。

## 已完成（2026-12-19）

### 1. VLC 专属设置项清理

- 删除 `AudioResamplerMode`（speex/any）与 `VideoOutputMode`（direct3d11/direct3d9/OpenGL）两个仅对 LibVLC 有意义的设置：
  - `Models/SessionModels.cs`：删除 `AudioResamplerMode`、`VideoOutputMode` 属性；
  - `Models/MiscModels.cs`：删除 `VideoOutputMode` 枚举；
  - `Models/AudioResamplerPreference.cs`、`BiliDesk.Tests/AudioResamplerPreferenceTests.cs`、`Services/AudioOutputProfile.cs` 删除；
  - `Services/SettingsStore.cs`：删除两属性的读写/夹取/持久化字段（老配置里的同名 JSON 字段被忽略，无需版本迁移）；
  - `ViewModels/SettingsViewModel.cs`：删除 `VideoOutputOptions/Selected/Hint` 与 `AudioResamplerOptions/Selected/Hint`；
  - `Views/Pages/Settings/SettingsTabs.xaml`：删除「音频重采样」与「视频输出」两行；「兼容性」组仅保留「硬件解码」（文案改为 libmpv 口径：`hwdec=auto-safe/no`、逐文件生效、无需重启）；
  - `Models/SettingsSearchCatalog.cs`：同步删除这两条的搜索索引（否则 `SettingsSearchTests.静态索引与SettingsTabs的行标题一致` 会失败）；
  - `Services/DiagnosticReportService.cs`：诊断导出删除「视频输出模块」「音频重采样」两行。
- 保留 `HardwareDecodingEnabled`（映射为逐文件 `hwdec`，见阶段 C）与 `NetworkCachingMs`/`AutoBufferPolicy`（见下）。

### 2. BufferPolicy → mpv 逐文件缓存选项

- `Services/BufferPolicy.cs` 新增纯函数 `BuildMpvCacheOptions(kind, mediaUrl, shortVideo, userMs, auto)`：
  - 目标预读毫秒：点播/聆听用 `Resolve`（自动 1000 / 聆听 2000，短篇封顶 1000，手动取用户值 300~3000 夹取），直播用 `ResolveLiveCaching`（自动 3000、手动保底 2000、断流两次加深 1000，范围 1000~10000）；
  - 输出 mpv 逐文件选项（经 `MpvPlayerEngine.Load` 的 `options/<name>` 写入，每次 `Load` 写全、覆盖粘性值）：
    - `cache=yes`；
    - `demuxer-readahead-secs` = 毫秒 / 1000（3 位小数，InvariantCulture；如 `1`、`3`、`0.3`）；
    - `demuxer-max-bytes` = 毫秒 × 16 MiB/s，夹在 `[5 MiB, 160 MiB]`（`BufferPolicy.MpvMinBytes/MpvMaxBytes`；16 MiB/s 约为 4K HEVC 高峰 1.1 MB/s 的 10 倍）。
- `PlayerWindow.Loading.cs`：`PlayLiveStream` 与 `BuildMedia` 调 `BuildMpvCacheOptions` 并把选项放进 `MpvPlaybackRequest.ExtraOptions`；新增 `BuildLocalMpvRequest`（本地文件也写全一组缓存选项，覆盖之前远程流留下的粘性值）；`PlayMedia` 把 `ExtraOptions` 与 `hwdec`/`vd-lavc-threads` 合并后交给 `engine.Load`；`[BufferPolicy]` 诊断日志改为 `mpv cache=yes readahead=…s max-bytes=…`。删除占位的 `network-caching`/`live-caching` 计算日志。
- 测试：新增 `BiliDesk.Tests/BufferPolicyMpvTests.cs`（5 条：自动点播 1s/16MiB、自动聆听 2s/32MiB、自动直播 3s+断流两次 4s/48→64MiB、手动 300ms→0.3s 且字节夹到下限 5MiB、手动直播保底 2s）。全量测试 **2109 通过**（原 2112 − 8 条已删除的 AudioResamplerPreferenceTests + 5 条新增 = 2109）。

### 3. 诊断日志命名清理

- 全代码库 `WriteLibVLCDebug` → `WritePlayerDebug`，日志文件 `vlc-debug.txt` → `player-debug.txt`，计数器/锁/上限字段一并更名；`.gitignore` 同步。
- 说明：旧 `vlc-debug.txt` 不再写入；历史文件可手动删除。

## 验证

- `dotnet build BiliDesk/BiliDesk.csproj -c Debug`：**0 警告 0 错误**（删 `bin/obj` 重建后输出目录仍无 `libvlc/`/`LibVLCSharp*`，仅 `libmpv-2.dll`）。
- `dotnet test BiliDesk.Tests/BiliDesk.Tests.csproj -c Debug`：**2109 通过 / 0 失败**。
  （含 `SettingsSearchTests` 索引与 XAML 标题一致性、XAML 资源契约等。）
- `playerprobe`（真实 `PlayerWindow` + 真实 `Svc.Api`）回归：
  - 点播 DASH `BV1pB15zkET9` 连续 3 次 **ALL_PASS**（`OptionFailures=[]`，`options/cache=yes`、`options/demuxer-readahead-secs=1.000000`、`options/demuxer-max-bytes=16777216` 生效；此前探针首个快照在 `core-idle` 刚翻转前会偶发误报 `IsPlaying=false`，已把探针起播判据补为 `&& !CoreIdle`，非产品代码问题）；
  - 直播房间 6 **ALL_PASS**（`[BufferPolicy] kind=Live mpv cache=yes readahead=3s max-bytes=50331648`，`OptionFailures=[]`）；
  - 探针诊断日志改为写入 `%LOCALAPPDATA%\BiliDesk\player-debug.txt`。


### 4. 播放器浅色背景模式移除（2026-12-19，用户要求：去掉播放器白色，只保留播放器组件浅色）

- `Themes/Colors.Light.xaml`：`PlayerChromeVideoBackdropBrush`、`PlayerChromeListenSurfaceBrush` 两键由 `#E5E5E5` 改为与深色色板同值（`#010101` 近黑 / `#141418` 近黑聆听底）；控制栏/弹层/小胶囊/文字等组件键保持浅色白面板。
- `Themes/Colors.Dark.xaml` 同步注释；`ThemeService` 从 `PlayerChromeKeys` 移除这两个背景键，删除 `SyncNativeLetterbox()` 及调用（不再随浅色/深色切边带笔刷）；`ThemeService.IsPlayerChromeLight` 只用于组件取色。
- `Helpers/PlayerLightTheme.cs` 删除；`VideoBackdropInterop` 固定单一近黑笔刷 `#010101`，删除 `LightLetterboxBrush/SetLetterboxLight/IsLetterboxLight`。
- `PlayerWindow.Fullscreen.cs`：`FullscreenBackdropBrush` 固定 `Brushes.Black`，删除 `FullscreenLightBrush`。
- `PlayerWindow.VideoArea.cs`：`ApplyVideoBackdropTint()` 只刷新原生宿主近黑底；聆听画布固定深色。
- `PlayerWindow.xaml`：
  - `LoadingOverlay` / `FailOverlay` 固定深底，在各自 `Resources` 里固定 `PlayerChromeTextTertiaryBrush=#99FFFFFF`、`ControlFillPressedBrush=#33FFFFFF`（转圈轨道），避免浅色组件配色下深字压深底；
  - `ListenOverlay` 固定深底，在 `Grid.Resources` 里固定整套深色组件色（文字白色/半透明、滑杆白色、选中底白透明等），保证聆听面板在白面板主题下仍可读；
  - 视频列底色与加载/失败遮罩仍绑同名背景键（现两套色板均深色）。
- 测试：删除 `PlayerLightThemeContractTests`，新增 `BiliDesk.Tests/PlayerBackdropContractTests.cs`（6 条：两套色板背景键同值深色；原生边带固定 `0x010101` 且无浅色切换；全屏底固定纯黑；`PlayerChromeKeys` 不含背景键；浅色组件白面板保持；固定深底的遮罩/聆听面板文字固定浅色）。
- `playerprobe chrome` 探针（真实 `PlayerWindow` + `ThemeService.SetPlayerChrome(Light)`）**ALL_PASS**：
  `IsPlayerChromeLight=True panel=#F2FFFFFF textPrimary=#E61A1A1A videoBackdrop=#FF010101 listenSurface=#FF141418`；
  `VideoColumnHost` 底色 `#FF010101`；`ListenOverlay` 底色 `#FF141418`、局部文字 `#F2FFFFFF`；`LoadingOverlay` 底色 `#FF010101`、局部文字 `#99FFFFFF`；全屏底 `#FF000000`。
- 全量测试 **2112 通过 / 0 失败**；构建 0 警告 0 错误。

## 阶段 D 剩余（下一轮）

1. **卡片悬停预览重写**：`VideoPreviewService` 仍为停用空 no-op；用 libmpv render API（`MPV_RENDER_API_TYPE_SW` + 独立无窗 `MpvPlayerEngine` 实例）写回 `IVideoPreviewTarget` 帧推送，旧 LibVLC vmem 实现备份在 `C:\Agent\Bilidesk-work\.libmpv\VideoPreviewService.vlc.cs.txt`。
2. **策略清理/重标定**：
   - `AudioHealthPolicy` 第 1 层依赖 LibVLC MediaStats（`AudioHealthPolicy.cs` 仍保留但 `ReadAudioStats()` 恒 null → 只会 `OnCannotSample`）；可删除该策略及其 `ExecuteAudioHealthAction`/字段，或改接 mpv 的 `audio-params`/`current-ao` 信号；
   - `AudioOutagePolicy`/`StallRecoveryPolicy`/`VoutFreezePolicy`/`PlaybackEndPolicy` 已按阶段 C 的 mpv 快照信号工作（探针覆盖起播/暂停/恢复/seek/EOF/换片/直播/软解切换），阈值保持旧值，后续按真机长时间播放数据再标定；
   - `SoftwareDecodeFallbackPolicy`/`SeekStabilityPolicy` 保留现有阈值（seek 已从 LibVLC 6–10s 降到 mpv ~1s）。
3. **HDR / 杜比视界档位**：仍被账号权限卡住（当前账号取流被降级 actualQn=80）；需有 4K/HDR/Dolby 权限账号后按 `QualityPreference` 125/126/127 逐档验证再解锁。
4. **真实桌面完整交互回归**：全屏/小窗/置顶/多屏 DPI/键盘鼠标/弹幕/字幕/聆听/连播/离线缓存页/设置页滚动等；以及发布脚本与许可声明复核（libmpv GPLv2+/FFmpeg GPL 已记录在阶段 B 文档，打包脚本需确认 `libmpv-2.dll` 随安装器/便携包分发）。
5. **注释与旧文档清理**：源码仍有少量历史注释提到 VlcCore/LibVLC/libvlc（仅注释，无代码依赖）；`docs/mpv-migration-stage-a/b/c.md` 保留为迁移记录。
