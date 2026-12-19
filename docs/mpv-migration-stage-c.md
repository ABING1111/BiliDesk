# libmpv 迁移 · 阶段 C（`PlayerWindow` 切换完成，2026-12-19）

阶段 C 目标：把 `PlayerWindow` 从 LibVLC 切到 libmpv、移除 LibVLCSharp / VlcCore / LibVLC 包与打包裁剪。
**已完成**：播放器引擎、事件、媒体构建、宿主控件、浮层集成、全部 26 个 partial 的播放 API 替换、
`VlcCore` 删除、csproj 去掉 LibVLCSharp/LibVLCSharp.WPF/VideoLAN.LibVLC.Windows 包引用与 `TrimLibVLCPlugins`。
真机探针（`C:\Agent\Bilidesk-work\playerprobe`）驱动**真实 `PlayerWindow`** 全部 `ALL_PASS`。

## 1. 引擎层增量（`Services/Playback`）

| 文件 | 增量 |
| :--- | :--- |
| `MpvPlayerEngine.cs` | `Load(source, startSeconds, referrer, extraOptions)`：每次显式写 `referrer`（默认 bilibili，直播单独覆盖）与 `options/<name>` 逐文件选项；新增 `VideoReconfig` 事件（VIDEO_RECONFIG）；新增 `GetTracks()`（经 `track-list/<i>/type|id|title|lang|selected` 读取，供音轨自愈/诊断） |
| `MpvMediaSource.cs` | `LocalFile(path, audioPath = null)` 支持离线缓存分轨（视频文件 + 旁路音频 → `audio-files`）；新增 `MpvTrackInfo` record |
| `PlayerRuntime.cs`（新） | 取代 `VlcCore.HasLivePlayers/Register/Unregister/PrewarmOnDemand` 的对外职责：纯窗口存活计数（供 `MainWindow` 内存回收避让、卡片悬停空预热），不触碰任何原生库 |

★ 逐文件选项 `options/<name>` 是**粘性**的（与 `audio-files`/`start` 同理）：`PlayMedia` 每次 `Load` 都写全
`hwdec`（`auto-safe` 或 `no`）+ `vd-lavc-threads`（`0` 或软解上限）。探针实测：软解后 `hwdec-current=no`、
`vd-lavc-threads=2`；同窗口换片复位 `PlaybackCompatibility.ForceSoftwareDecode` 后恢复 `hwdec-current=d3d11va`、
`vd-lavc-threads=0`，且 `OptionFailures` 为空。

## 2. `PlayerWindow.Mpv.cs`（新 partial，约 480 行）

- **字段**：`_mpv`（`MpvPlayerEngine?`，替代 `_libVLC`/`_mp`）、`_runtimeRegistered`、`_pendingPlay`（宿主未就绪时的挂起请求）。
- **快照读取器**（供 26 个 partial 的既有播放逻辑使用，全部基于 `Snapshot`）：
  | 旧 LibVLC API | 新成员 | mpv 语义 |
  | :--- | :--- | :--- |
  | `_mp.Time`（ms，读/写=seek） | `EngineTimeMs` | `TimePos*1000`（NaN→-1）；写 = `Seek(exact:true)` |
  | `_mp.Length`（ms） | `EngineLengthMs` | `Duration*1000`（未知→0） |
  | `_mp.IsPlaying` | `EngineIsPlaying` | `FileLoaded && !FileEnded && !Paused && !CoreIdle && !EofReached` |
  | `_mp.Rate` / `SetRate` | `EngineRate` / `SetEngineRate` | `speed` 属性 / `SetSpeed` |
  | `_mp.Volume` / `Mute` | `EngineVolume` / `EngineMute` | `volume`/`mute`；`EngineVolume` 无音频链路（`current-ao`/`audio-codec-name` 均空）返回 -1（保住 AudioOutagePolicy 判据） |
  | `AudioTrackCount` | `EngineAudioTrackCount` | 真实音轨数+1（Disable 哨兵，与旧 AudioOutagePolicy `>1` 判据对齐）；纯视频 0 |
  | `AudioTrack` / `AudioTrackDescription` | `EngineAudioTrack` / `EngineAudioTrackIds()` | 直读 `aid`（`no`/空→-1）；列表含 `-1` 哨兵（`AudioTrackSelection.Pick` 兼容） |
  | `SetAudioTrack(id)` | `EngineSetAudioTrack(id)` | `id<0` 写 `aid=no`，否则写数字；写后直读 `aid` 核对返回 bool |
  | `_mp.State` | `EngineState`（`PlayerEngineState` 枚举） | `Opening/Buffering/Playing/Paused/Ended/Error` |
- **引擎生命周期**：`EnsureMpvEngine()` 在宿主 HWND 就绪后创建一次（`WindowHandle = MpvVideoView.HostHandle`、`Vo=gpu-next`、`Ao=wasapi`、`HardwareDecoding=true(默认 auto-safe)`、`LogLevel=no`），失败置 `_mpvCreationFailed` 并写 `vlc-debug.txt`；`InitMpvOnLoaded()` 在窗口 `Loaded` 调用（建引擎并兑现挂起请求）。
- **事件映射**（引擎事件线程 → `Dispatcher.BeginInvoke`，全部带 `_mediaEpoch` 丢弃旧 input 事件）：
  - `PlaybackRestart` → 旧 `Playing` 处理（`OnMpvPlaybackRestart`）：首帧耗时、音量/静音对齐、`NoteAoutReady`、续播位置校验/夹取/`EngineTimeMs=resume`、`HideLoading`、起播后守护、直播/聆听/控制栏倒计时；
  - `SnapshotChanged`（事件线程）：`Paused` 上升沿 → 旧 `Paused` 处理（`OnMpvPaused`）；`Duration` 变化 → 旧 `LengthChanged`（`OnMpvLengthChanged`：更新 `_totalMs`/刻度/气泡）；`TimePos` 变化按 **180ms 节流（跳跃>800ms 或回退立即派发）** → 旧 `TimeChanged`（`OnMpvTimeChanged`：`_lastKnownMs`、遮罩安全网、弹幕时钟校准、`DispatchDanmaku`、字幕刷新、进度上报）；
  - `EndFile`：`Eof(0)` → 先补 `OnMpvPaused`（旧 LibVLC EOF 时 Paused 与 EndReached 同来）再 `HandleEndReached()`；`Error(4)` → 旧 `EncounteredError` 处理（`OnMpvEncounteredError`）；`Stop/Quit/Redirect` 静默忽略；
  - `VideoReconfig` → 旧 `Vout` 处理：同步刷宿主窗口类背景 + UI 线程 `RestoreVideoAreaBackground()/StartVideoBackdropFix()`。

## 3. 媒体构建与播放（`PlayerWindow.Loading.cs` / `.Playback.cs`）

- 删除全部 6 处 `new Media(_libVLC, …)` 与 `Media.AddOption(":…")`，改为 `MpvPlaybackRequest`（`MpvMediaSource` + `StartSeconds` + 可选 `Referrer`）：
  - 远端 DASH 双流 → `MpvMediaSource.VodDash`；单流/聆听音轨单流 → `Progressive`；直播 → `Live(url, roomId)`（`Referrer=https://live.bilibili.com/{roomId}`）；本地/分轨 → `LocalFile(path[, audioPath])`；
  - 旧 `:start-time=` → `Load(..., startSeconds)`（仅远端流 `startMs>0`）；旧 `:input-slave` → `VodDash`/`LocalFile(path,audio)` 的 `audio-files`；
  - `:http-referrer`/`:http-user-agent` → 引擎全局 `referrer`（逐次写回）+ `user-agent`；`:demux=avformat`/`:http-reconnect`/`:no-video-title-show` 无对应项（mpv 固定 FFmpeg 解复用、无 VLC OSD）；`:network-caching`/`:live-caching` 阶段 C 只保留 `BufferPolicy` 计算与诊断日志（阶段 D 映射到 mpv 缓存选项）。
  - `PlayMedia` 增加挂起机制：`EnsureMpvEngine()` 为 null 且未失败时存 `_pendingPlay`，`OnLoaded` 的 `InitMpvOnLoaded` 建引擎后重放；每次成功起播 `++_mediaEpoch` 并复位节流游标。
  - 软解选项：`PlaybackCompatibility.ShouldDisableHardwareDecoding` 为真时逐文件写 `hwdec=no` + `vd-lavc-threads=SoftwareDecodePolicy.ThreadCount()`，否则写回 `auto-safe` + `0`。
- `PlayerWindow.Playback.cs`：`ReadDisplayedPictures()` 改读快照 `EstimatedFrameNumber`（VoutFreezePolicy 继续可用）；`ReadAudioStats()` 返回 null（mpv 无 MediaStats；AudioHealthPolicy 经 `OnCannotSample` 退场，AudioOutagePolicy 仍靠音轨数/aid/音量工作）；`OnTimeChanged/OnLengthChanged/OnEndReached` 改为 `OnMpvTimeChanged/OnMpvLengthChanged`（UI 线程、含 epoch 守卫）；删除 `OnEndReached` 订阅入口。

## 4. 宿主/浮层/生命周期/XAML/包清理

- `PlayerWindow.xaml`：`<vlc:VideoView>` → `<controls:MpvVideoView>`，删除 `xmlns:vlc`。
- `PlayerWindow.VideoArea.cs`：`FindVideoStaticWindow()` 对 `MpvVideoView` 直接返回 `HostHandle`；`HookOverlayKeyboard` 直接取 `VideoView.ForegroundWindow`（不再反射私有成员）。
- `PlayerWindow.Fullscreen.cs`：`ApplyVideoOverlayVisibility` 直接取 `ForegroundWindow`；`PlayerWindow.Ctor.cs`：删除 LibVLC 初始化与旧事件订阅（`_libVLC`/`_mp`/`VideoView.MediaPlayer`/`VlcCore`），末尾登记 `PlayerRuntime.RegisterPlayer()`；`PlayerWindow.Lifetime.cs`：后台 `engine.Stop()` → UI 线程释放 `VideoView.Content/Dispose()` → 后台 `engine.Dispose()`；失败兜底同样走 `_mpv`；`PlayerRuntime.UnregisterPlayer()`；`Playback.cs` / `Controls.cs` 等所有 `_mp.*` 调用替换为 `Engine*`/`SetEngineRate`/`EngineSetAudioTrack`/`EnginePlay/Pause/Stop`。
- 全部 `PlayerWindow*.cs` 删除 `using LibVLCSharp.*` / `MediaPlayer` alias。
- 删除 `BiliDesk/Services/VlcCore.cs`、`BiliDesk.Tests/VlcCoreArgumentsTests.cs`（32 条测试）；清理 `App.xaml.cs` 的 `VlcCore.Shutdown()`，`MainWindow.xaml.cs` 三处 `VlcCore.HasLivePlayers` → `Services.Playback.PlayerRuntime.HasLivePlayers`，`BangumiCard/DynamicCard/VideoCard` 的预热调用 → `PlayerRuntime.PrewarmOnDemand()`（空方法）。
- `BiliDesk.csproj`：删除 3 个 LibreVLC/LibVLCSharp 包引用与全部 `VlcWindows*` 属性、`TrimLibVLCPlugins` 目标及大段 LibVLC 部署说明；`bin` 清理重建后输出目录**不再有 `libvlc/` 或 `LibVLCSharp*.dll`**，只保留 `libmpv-2.dll`（条件复制自 `BiliDesk/libmpv/win-x64/`）。

## 5. 验证

- `dotnet build BiliDesk/BiliDesk.csproj -c Debug`：**0 警告 0 错误**（清空 bin/obj 重建）。
- `dotnet test BiliDesk.Tests/BiliDesk.Tests.csproj -c Debug`：**2112 通过 / 0 失败**（2144 − 32 条 VlcCoreArgumentsTests）。
- 真机探针 `C:\Agent\Bilidesk-work\playerprobe`（WPF `Application` + 真实 `PlayerWindow` + 真实 `Svc.Api`/缓存代理，跑前 `icacls … Medium`）：
  | 模式 | 结果 |
  | :--- | :--- |
  | 默认（点播 DASH 1080p `BV1pB15zkET9`） | ALL_PASS：2.7s 起播（检查项：pos→`1.10`、`d3d11va`、`gpu-next`、`wasapi`、`aac`、`aid=1`、`tracks=2`）；PlayerWindow.IsPlaying=true；_totalMs=5437674、_lastKnownMs 回写；Load 遮罩收起；覆盖层集成成子 HWND 且有内容；暂停保持位置、恢复播放；SeekTo(30000) 落到 33.0s 且 `_pendingSeekMs=-1`；音轨数=2/当前=1、禁用(-1)/重选(1) 成功；音量/倍速写入生效；Close() 22ms 返回、后台拆解 ~380ms |
  | `switch BV1pB15zkET9 BV1NGZtBwELa` | ALL_PASS：同窗口换片后新片（4K HEVC）起播、`_mediaEpoch` 2→4、新片音轨 `aid=1 aac`、播放继续推进 |
  | `local test16x9.mp4` | ALL_PASS：本地 H.264 起播、`_isLocalPlayback=true`、`_isReliableSeekSource=true`、推进；分轨文件 `split.video.mp4` + 旁路 `split.video.m4a` 也起播且 `acodec=aac aid=1`（分轨时 `_isReliableSeekSource=false` 为预期） |
  | `live`（房间 6） | ALL_PASS：FLV 直播起播（`vcodec=H.264 aac aid=1 gpu-next`）、`_isLive=true`、推进正常、`OptionFailures=[]`（`Referrer=https://live.bilibili.com/6` 生效） |
  | `end test16x9.mp4` | ALL_PASS：Seek 到片尾 → mpv EndFile `eof` → `_ended=true`、`_endPageVisible=true`、`EndOverlay=Visible`、无失败遮罩；点播放键=重播从头起播（`_mediaEpoch` 推进、`_ended=false`） |
  | `soft BV1pB15zkET9 BV1NGZtBwELa` | ALL_PASS：`UseSoftwareDecode` 后 `hwdec-current=no vd-lavc-threads=2`；复位后换片恢复 `d3d11va vd-lavc-threads=0`，无选项失败 |
- 构建/测试注意：本机测试须把 `TEMP`/`TMP` 显式设为 `…\.tmp-test\testtemp`（否则文件系统类测试失败）；`git` 行尾为 LF（Python 写入需统一 `.replace(b'\r\n', b'\n')`，否则源码契约测试的 `\n    {` 匹配失败）。

## 6. 阶段 D 待办（下一步）

1. **策略重接**：`StallRecoveryPolicy` / `VoutFreezePolicy` / `PlaybackEndPolicy` / `AudioHealthPolicy` / `AudioOutagePolicy` / `SoftwareDecodeFallbackPolicy` / `SeekStabilityPolicy` / `BufferPolicy` 以 mpv 快照信号（`paused-for-cache`/`core-idle`/`demuxer-cache-*`/`estimated-frame-number` 等）重新标定；`BufferPolicy` 映射到 mpv 缓存选项（`cache`/`demuxer-max-bytes`/`demuxer-readahead-secs`），替换占位的 `network-caching`/`live-caching` 日志。
2. **设置/UI 清理**：VLC 专属设置 `AudioResamplerMode`（speex/any）、`VideoOutputMode`（direct3d11/direct3d9/openGL）及其设置页/诊断导出项；`AudioOutputProfile`/`AudioResamplerPreference` 评估保留或移除；`WriteLibVLCDebug`/`vlc-debug.txt` 命名清理。
3. **打包**：清理注释/构建脚本中残留 VlcCore 文案；按发布脚本复核 `libmpv-2.dll` 随包/许可声明（mpv GPLv2+/FFmpeg GPL）。
4. **卡片悬停预览**：用 libmpv render API（`MPV_RENDER_API_TYPE_SW`）重写 `VideoPreviewService`（旧 LibVLC vmem 实现备份在 `C:\Agent\Bilidesk-work\.libmpv\VideoPreviewService.vlc.cs.txt`）。
5. **HDR/杜比视界档位**：仍被账号权限卡住（当前取流被降级 actualQn=80）；换有 4K/HDR/Dolby 权限账号后按 `QualityPreference` 逐档真机验证再解锁。
6. 真实桌面完整交互回归（全屏/小窗/置顶/多屏 DPI/键盘鼠标/弹幕/字幕/聆听/连播/离线缓存页），并把 `MpvEngineConfig.ExtraOptions` 用于用户级可调缓存选项。
