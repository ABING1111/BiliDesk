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


### 5. 卡片悬停预览重写（libmpv SW render API，2026-12-19）

- 新增 `Services/Playback/MpvRenderContext.cs`（internal）：封装 `MPV_RENDER_API_TYPE_SW` 的最小 render API
  （`mpv_render_context_create/update/render/free`、更新回调、64 字节对齐的 BGR0 目标缓冲参数）；`MpvPlayerEngine` 新增
  `internal IntPtr NativeHandle` 供加载前挂上下文。
  ★ 实测踩坑：`MPV_RENDER_PARAM_SW_POINTER` 的 `param.data` **直接就是像素首地址**（render.h：Type: void*），
  传"存放指针的变量地址"会让 mpv 往 8 字节变量里写整帧 → 堆破坏 / 进程 Segmentation fault（rc=139）。
- `Services/VideoPreviewService.cs` 重写为 libmpv 版（保留 `IVideoPreviewTarget` / `Hover/Leave/Shutdown` /
  URL 缓存与 `VideoPreviewPolicy` 全套判据）：
  - 每个预览会话一个无窗 `MpvPlayerEngine`：无窗口（`WindowHandle=0`）、`Vo="libmpv"`、`Ao="null"`、软解（`HardwareDecoding=false`）、
    `ExtraOptions={"aid":"no"}`（不选音轨，不动系统 Mute/音量）；
  - `MpvRenderContext` 在 `Load` 前创建；mpv 更新回调只做 `Dispatcher.BeginInvoke(PumpFrame)`；
  - UI 线程 `PumpFrame`：`HasFrame()` → 按 `video-params/dw|dh`（含 rotate）用 `VideoPreviewPolicy.FitFrame` 算目标尺寸 →
    `bgr0` 渲染到 64 字节对齐非托管缓冲 → `WriteableBitmap(PixelFormats.Bgr32)` `WritePixels`，首帧/尺寸变化才
    `Target.OnPreviewStarted`；`OnLoopTick` 用快照 `TimePos` 判断 15s 循环并 `Engine.Seek(0, exact:true)`；
  - 收尾：`EndActive` 在 UI 线程置 `_disposed` 并 `OnPreviewEnded`，后台线程按 `MpvRenderContext.Dispose → Engine.Stop →
    Engine.Dispose` 顺序拆解（先免费渲染上下文，再释放 mpv core；含 `PlayerRuntime.Register/Unregister`）。
- 验证：`playerprobe preview BV1pB15zkET9` **ALL_PASS**：3.5s 出首帧 `480x270`、帧缓冲非全黑
  （518400 字节中 384200 非零、像素摘要变化确认持续刷新）、`Leave` 后 `OnPreviewEnded` 触发并安全拆解。

### 6. AudioHealthPolicy 清理 + 真机交互回归 + 许可/文档（2026-12-19）

- **删除 MediaStats 音频健康层**：`Services/AudioHealthPolicy.cs`、`BiliDesk.Tests/AudioHealthPolicyTests.cs` 删除；
  `PlayerWindow.Playback.cs` 的 `UpdateAudioHealthDetector` 精简重命名为 `UpdateAudioOutageDetector`（去掉 `ReadAudioStats`/
  `SafeRate`/`ExecuteAudioHealthAction`/`_audioPolicy` 相关调用；保留原生音量漂移校正与 `AudioOutagePolicy` 掉线兜底）；
  `PlayerWindow.Fields.cs` / `Loading.cs`（`ResetForNewMedia` + `PerMediaStateFields`）删除 `_audioPolicy`/`_audioGiveUpToasted`/
  `_audioStatsUnavailableLogged`；`AudioOutagePolicy` 注释改为当前唯一音频掉线自愈层。全量测试 **2101 通过**。
- **真机交互回归**（`playerprobe ui BV1pB15zkET9`，真实 `PlayerWindow`，**ALL_PASS**）：置顶开/关、铺满开/关、
  全屏开/退出（`state=Maximized`、黑底、播放继续）、小窗开/退出（`430x242` 置顶、播放继续）、
  听视频进入/退出（进入后 `vcodec=null / acodec=aac / aid=1`、`ListenOverlay=Visible`、位置推进；
  退出后恢复 `vcodec=H.265 / acodec=aac` 并继续推进）、清晰度切换 80→64（`kind=Progressive`、进度接续、播放推进；
  720P durl 首次打开+seek 约 7s，随后稳定推进）。
- **README / 打包与许可**：`README.md` 的 `LibVLC` 文案改为 `libmpv`、构建说明改为放置 `BiliDesk/libmpv/win-x64/libmpv-2.dll`；
  新增 `docs/third-party-notices.md`（mpv GPLv2+/FFmpeg GPL 构建来源、许可以及源码获取方式）；
  `发布.ps1` / `Publish/installer.iss` 中 VLC 残留注释更新为 libmpv（发布输出根目录 `libmpv-2.dll`）。

### 7. 2.0.4 发布打包实测 + 便携版更新分流 + 长时真机回归（2026-12-19）

- **版本同步 2.0.4**：`App.AppVersion`、`BiliDesk.csproj <Version>`、`Publish/installer.iss MyAppVersion`、
  `发布.ps1` 默认 `-Version` 四处同步，四套版本契约测试通过。
- **应用内更新按发行形态挑包（修复 lite/完整便携/安装器串台）**：
  - 新增 `UpdateDistribution { Installed, Portable, PortableLite }` 与 `UpdateDownloader.ResolveDistribution`；
    `CurrentDistribution`：编译期 `NO_BUILTIN_FONTS`（`UiFont.HasBuiltinFonts=false`）→ `PortableLite`；
    单文件便携布局（`AppContext.BaseDirectory` 旁没有托管 `BiliDesk.dll`）→ `Portable`；其余 → `Installed`。
  - `PickAsset(assets, distribution)`：安装版优先 `setup.exe`（回落到 `portable.zip`，跳过 lite）；
    完整便携版只拿 `*-portable.zip`；精简版只拿 `*-portable-lite.zip`；找不到对应包返回 `null`（按钮置灰，只留
    「打开下载页」），不混下错包。`UpdatePromptWindow` 传入 `CurrentDistribution`。
  - 新增 7 条单测（三种形态选包、资产顺序颠倒、缺失对应包不串台、`ResolveDistribution`）；全量测试 **2160 通过 / 0 失败**
    （默认与 `-p:EmbedFonts=false` 两种构建均通过）。
  - 端到端探针 `playerprobe update`（本机 mock Release + 更新镜像走本机 HTTP，真实 `UpdateChecker.CheckAsync` →
    `UpdatePromptWindow` → 点击下载 → 校验落盘字节）**ALL_PASS**：
    - 默认构建（`dist=Installed`）：选 `BiliDesk-9.9.9-setup.exe`，按钮「下载并安装 / 立即安装」；
    - 单文件发布探针（`PublishSingleFile`，无 `BiliDesk.dll`，`dist=Portable`）：选 `BiliDesk-9.9.9-portable.zip`，
      按钮「下载更新包 / 打开文件」；
    - 精简构建（`-p:EmbedFonts=false`，`dist=PortableLite`）：选 `BiliDesk-9.9.9-portable-lite.zip`，按钮「下载更新包 / 打开文件」；
    - 三者均只请求当前形态的那一个资产，下载内容与 mock 对应包逐字节一致；恢复直连后真实 GitHub 检查成功且
      当前 2.0.4 > 线上最新 v2.0.3 → 安静返回无更新（未在 GitHub 发布任何 2.0.4 Release）。
- **2.0.4 本地发布打包实测**（`发布.ps1` + `ISCC.exe Publish/installer.iss`，未上传 GitHub）：
  - 三套产物均含 `libmpv-2.dll`、`LICENSE`、`THIRD-PARTY-NOTICES.md`，无 `libvlc/`、无 `LibVLCSharp*`；
    `发布.ps1` 新增步骤 3.5 将 `LICENSE` 与 `docs/third-party-notices.md`（包内名 `THIRD-PARTY-NOTICES.md`）
    拷进三套产物；Inno 安装器一并收入。
  - 体积：`BiliDesk-2.0.4-portable.zip` 120,244,202 B、`BiliDesk-2.0.4-portable-lite.zip` 108,059,040 B、
    `BiliDesk-2.0.4-setup.exe` 49,896,689 B；两 zip `testzip` 通过，12 个条目与对应目录逐文件 SHA-256 一致；
    精简版 `BiliDesk.exe` 61.1MB vs 完整版 73.4MB（内置字体差）。
  - 三套 exe 实启 12 秒：主窗口 `BiliDesk` 正常创建，`%LOCALAPPDATA%\BiliDesk\errors.txt` 零新增。
  - 安装器静默安装 `/VERYSILENT /DIR=.tmp-test\installed-2.0.4` 退出码 0，安装目录含 exe/dll/libmpv/许可文件；
    安装版启动正常、零错误，`unins000.exe /VERYSILENT` 卸载退出码 0 且目录清空。
- **长时真机回归**（`playerprobe soak / livesoak`，真实 `PlayerWindow` + libmpv）：
  - 点播 `BV11RUezVEKJ`（1354s，`pay=0`，HEVC 硬解 `d3d11va`）连续 300 秒 **ALL_PASS**：
    `played=300.0s/300s`、每 15 秒 `ratio=1.00`、无 `coreIdle/PausedForCache/Paused`、`stalls=0`、
    `OptionFailures=[]`、UI 最大间隔 594ms、弹幕 `2035/2121` 条已加载；工作集 451→546MB、私有内存 543→628MB。
  - 直播房间 6 连续 180 秒 **ALL_PASS**：`played=180.1s/180s`、`ratio=1.00`、帧数 ~30fps 稳定增长、
    `stalls=0`、`isLive=true`、`OptionFailures=[]`、UI 最大间隔 312ms；工作集 293→343MB、私有内存 416→439MB。
  - 注：首次误选热门榜付费/独家视频 `BV1GFUizfE5s` 时，播放器正确停在失败遮罩并提示「DASH 与 durl 都没能取到
    可播放的地址(可能是大会员/付费专属, 或该清晰度无源)」并给「重试」按钮，未卡死；该条不是回归缺陷。

## 阶段 D 剩余（下一轮）

1. **HDR / 杜比视界档位**：当前账号无大会员，取流被降级 `actualQn=80`，无法实测解锁；保持未解锁（不凭猜测放开
   `QualityPreference` 125/126/127），待有 4K/HDR/Dolby 权限账号后再逐档验证。
2. **更广的手工/多屏回归**：多屏不同 DPI 下的窗口/全屏/小窗切换、字幕全链路、弹幕发送与设置变更、离线缓存页、
   自动连播/自动跳过赞助等（本轮已覆盖 300s 点播 + 180s 直播长时稳定性和三形态更新下载分流）。
3. **注释/旧文档清理**：源码仍有少量历史注释提到 VlcCore/LibVLC/libvlc（仅注释，无代码依赖）。
4. **2.0.4 正式发布**：本轮只在本地完成打包/安装/更新实测，未推 tag、未在 GitHub 建 Release；待确认后再发布
   三套 2.0.4 产物（注意本次 zips/setup 均由 libmpv 构建，体积显著大于 2.0.3 的 LibVLC 包）。
