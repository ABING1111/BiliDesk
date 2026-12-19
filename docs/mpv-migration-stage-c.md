# libmpv 迁移 · 阶段 C（进行中，2026-12-19）

阶段 C 的目标是把 `PlayerWindow` 从 LibVLC 切到 libmpv 并移除 LibVLC 依赖。**当前完成的是第 1 个切片**
（WPF 视频宿主控件 + 卡片预览停用）；`PlayerWindow` 26 个 partial 的 `_mp.*` 替换尚未开始（仍在 LibVLC 上）。

## 已完成

### 1. `Views/Controls/MpvVideoView.cs`（新控件，替代 `LibVLCSharp.WPF.VideoView`）

- 自身是 `HwndHost`，`BuildWindowCore` 创建类名 `"Static"` 的原生子窗口（`HostHandle`）→ 交给
  `MpvPlayerEngine` 的 `MpvEngineConfig.WindowHandle`（mpv `wid`）；
- XAML `Content`（弹幕层/控制栏/遮罩）搬进独立的透明 WPF 浮层窗口 `ForegroundWindow`（`AllowsTransparency`、
  `Topmost=true`、`ShowActivated=false`）：未集成前按屏幕坐标自动跟随 `VideoView`；被 `SetParent` 成主窗口子
  HWND 后自动不再动几何（让位给 PlayerWindow 的布局同步）；
- `Content` 的 setter 里就建出浮层 Window 对象（不 Show），保证父窗口 `Loaded` 时 `ForegroundWindow` 非 null
  （`PlayerWindow.HookOverlayKeyboard` 在 `OnLoaded` 反射取它）；控件自身 `Loaded` 后才真正 Show；
- `Dispose()`（`new` 隐藏 `HwndHost.Dispose`）：关浮层 + 调基类释放宿主窗口，可重复调用；
- 提供 `ForegroundWindow` 属性（沿用旧反射/直接访问的成员名）。

**探针验证**（`C:\Agent\Bilidesk-work\wpfvideoprobe`，连续两次 ALL_PASS）：XAML 内容搬入浮层且 `x:Name` 字段可用；
mpv `wid` 嵌入后 gpu-next + wasapi 正常出帧（d3d11va、DASH 音轨 aac）；浮层贴合/跟随改窗口大小；`WindowFromPoint`
命中浮层；模拟 PlayerWindow 的 `SetParent` 集成后视频继续出帧且中心仍命中浮层；`Stop()` 发出 stop 事件。
详见 `mpvprobe/RESULTS.md` §6。

★ 实测注意：浮层只设 `Owner` 不设 `Topmost` 时，`WindowFromPoint` 会命中主窗口（浮层被压在下面）⇒ 必须 `Topmost=true`
（与旧 LibVLCSharp ForegroundWindow 的顶层浮层语义一致；集成成 WS_CHILD 后不再影响）。

### 2. `Services/VideoPreviewService.cs` 停用（迁移期先关）

按约定卡片悬停自动播放预览**先关闭**：去掉 LibVLCSharp vmem 实现，改成空操作单例（`Hover/Leave/Shutdown` 全 no-op，
保留 `IVideoPreviewTarget` 接口与 `VideoPreviewPolicy` 策略类及单测）；旧实现备份在
`C:\Agent\Bilidesk-work\.libmpv\VideoPreviewService.vlc.cs.txt`。稳定后用 `MPV_RENDER_API_TYPE_SW` 重写。

验证：`BiliDesk` 构建 0 警告 0 错误；全量 `dotnet test` **2144 通过**。

## 阶段 C 剩余（下一步）

1. `PlayerWindow.Fields.cs` / `.Ctor.cs`：去掉 `_libVLC`/`_mp`（LibVLCSharp 类型），改为持有 `MpvPlayerEngine`；
   `VideoView` 的 `MediaPlayer` 绑定改为把 `VideoView.HostHandle` 传给 `MpvEngineConfig.WindowHandle`（引擎需等宿主
   HWND 建好再创建，或惰性创建）；把 LibVLC 事件（Playing/Paused/EndReached/EncounteredError/TimeChanged/LengthChanged/Vout）
   对应到引擎快照/事件（`PlaybackRestart`、`SnapshotChanged`、`EndFile`）。
2. 替换 26 个 partial、约 400 处 `_mp.*` 调用（`Time/Length/IsPlaying/Rate/Volume/Mute/AudioTrack*` 等）与
   `Loading.cs` 里 6 处 `new Media(_libVLC,…)`/`AddOption` 媒体构建（DASH 双流→`MpvMediaSource.VodDash`；合流单流→
   `Progressive`；直播→`Live`；本地→`LocalFile`；`:http-referrer` 直播与 `:network-caching` 等改由
   `MpvEngineConfig.ExtraOptions`/默认选项承载）。
3. `VideoArea.FindVideoStaticWindow`：改为在 `VideoView is MpvVideoView` 时直接返回 `HostHandle`；白边/黑闪治理
   `VideoBackdropInterop` 沿用（宿主是 "Static" 窗口，接口兼容）；验证 mpv 子窗口类名不依赖 `VLC video main` 的兜底。
4. 删除 `VlcCore.cs`、`LibVLCSharp`/`LibVLCSharp.WPF`/`VideoLAN.LibVLC.Windows` 包引用、`TrimLibVLCPlugins` 目标、
   `VlcCoreArgumentsTests`（及依赖 VlcCore 的测试）；`SettingsStore/SettingsViewModel/SettingsTabs` 的
   `AudioResamplerMode`/`VideoOutputMode` 等 VLC 专属设置项迁移（阶段 D 一并处理）。
5. 策略重接与真实播放器回归（阶段 D）：见阶段 B 文档与计划。
