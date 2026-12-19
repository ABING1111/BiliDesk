# mpvprobe 阶段 A 结果（2026-12-19）

环境：Windows x64 本机（1920×1080 125% 缩放，120Hz 显示），mpv `v0.42.0-269-gafd386480` / client API 2.7，
libmpv-2.dll 来自 shinchiro 20261210 构建（来源与哈希见 `..\.libmpv\README.txt`）。

探针源码：`C:\Agent\Bilidesk-work\mpvprobe`（自带最小 P/Invoke 封装，无第三方绑定）。
运行前若 bin 是沙箱新构建的 Low 完整性，必须先 `icacls bin\Debug //setintegritylevel Medium //T //C`，否则 TLS 校验失败。

## 1. 实测结果

| 场景 | 输出/解码 | fileLoaded | 首帧/首位置 | 帧率 / 丢帧 | 备注 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| 点播 DASH 1080p HEVC（BV1pB15zkET9，90 分钟）无窗 | vo=null ao=null，d3d11va-copy | 432–1014 ms | firstPos 515–1099 ms | 30.1 fps，0 丢帧 | `audio-files` 音频正常：aid=1 / aac 48k / 2ch |
| 点播 DASH 1080p HEVC + WinForms `wid` | vo=gpu-next ao=wasapi，d3d11va | 930 ms | firstPos 2821 ms | 30.1 fps，0 丢帧 | current-vo=gpu-next，display-fps=120 |
| 点播 4K HEVC 3840×2160（BV1NGZtBwELa，qn=120）| vo=gpu-next ao=wasapi，d3d11va | 641 ms | firstPos 2510 ms | 30.0 fps，0 丢帧 | 码率 ~9.2 Mbps；免登录可拿到 actualQn=120 |
| 直播 FLV（房间 6，1080p AVC，蓝光 400）| vo=gpu-next ao=wasapi，d3d11va | 508 ms | firstPos 1047 ms | 30.0 fps，0 丢帧 | 2.4 Mbps；`fetchlive` 取流成功 |

### Seek（同一条 5438 秒视频，命令 `seek <t> absolute`，默认 hr-seek）

| 目标 | 无窗 restart / landed | WinForms+gpu-next restart / landed |
| ---: | :--- | :--- |
| 300 s | 128 / 132 ms | 68 / 74 ms |
| 3000 s | 450 / 454 ms | 393 / 395 ms |
| 5000 s | 629 / 633 ms | 510 / 511 ms |
| 回到 60 s | 69 / 73 ms | — |

对比 MEMORY.md 记录的 LibVLC 同片源深跳：受理后要 6–10 秒才出帧。

## 2. 关键发现（写引擎前必须知道）

1. **音频文件**：mpv 0.42 的 `--audio-file` 只是 CLI 别名；API 里 `mpv_set_option_string("audio-file"|"audio-files-append")` 被拒，
   property 设置报 `property not found`。初始化前 `mpv_set_option_string("audio-files", url)` 可用（探针走这条）。
   共享句柄按次加载要用 `loadfile <url> replace -1 <options>`，client API 走 `mpv_command_node` 的 `MPV_FORMAT_NODE_MAP`
   （`{"audio-files": "<audioUrl>"}`）——不能用逗号字符串，B 站 URL 自带逗号。
2. **ytdl_hook** 会对 B 站 URL 触发 youtube-dl 子进程（报错但无害）；必须设 `ytdl=no`。
3. **TLS / 完整性级别**：Low 完整性进程下 libmpv(curl) 报 `SSL peer certificate ... verify failed`，起播失败。
   和已有 GnuTLS 坑同源；探针需 `icacls ... //setintegritylevel Medium //T //C`。
4. **wid 嵌入**：WinForms `Form.Handle` 传给 `wid`，gpu-next + wasapi 正常出画面；WPF 的 HwndHost + 透明浮层窗版本
   还没做（下一阶段 `MpvVideoView` 时验证白边/黑闪/材质/DWM 行为）。
5. **属性名已确认可用**：`video-params/w|h|pixelformat|colormatrix|primaries|gamma|light|sig-peak`、`hwdec-current`、`current-vo`、
   `container-fps`、`estimated-vf-fps`、`display-fps`、`estimated-frame-number`、`decoder-frame-drop-count`、
   `vo-delayed-frame-count`、`frame-drop-count`、`video-codec`、`audio-codec-name`、`audio-params/samplerate|channel-count|format`、
   `current-ao`、`track-list/count`、`aid`、`cache-speed`、`demuxer-cache-time|duration`。
   注：`vo=null` 时 `audio-codec-name` 在没挂上音轨前不会出现（aid=no），挂上后 aid=1。

## 3. 未完成 / 待办

- **HDR / 杜比视界无法验证**：取 BV1nP24BtEaN（杜比视界 Profile 5 演示片）q=126/125 均被服务端降级为 actualQn=80，
  当前会话拿不到 4K/HDR/DV 流（需要带 4K/杜比权限的账号）。`--vo=gpu-next --target-colorspace-hint=yes` 已在探针里预留，
  换有权限账号后：看 `video-params/primaries|gamma|transfer|max-luma|scene-max-luma`、`--log=vo` 中 libplacebo 输出、
  以及 HDR 屏上的实际观感再逐档解锁 `QualityPreference`。
- **LibVLC 同机基线**：本探针未写 LibVLC 对照分支；目前对照值是 MEMORY.md 的历史记录。接入引擎后建议用同一批 streams JSON 跑一次。
- 音频杜比 / Hi-Res（FLAC）、倍速、缓存代理（PlaybackCacheService 重写 URL）未测：测试账号当前视频没有这些音轨。
- WPF 宿主 + 浮层叠放/键盘鼠标焦点/全屏/小窗/DWM 材质：阶段 C 做 `MpvVideoView` 时逐项探针验证。
- VideoPreviewService（卡片悬停预览）libmpv 软件渲染（`MPV_RENDER_API_TYPE_SW`）重写：按约定迁移期先关。

## 4. 复现命令

```
cd C:\Agent\Bilidesk-work\mpvprobe
dotnet build MpvProbe.csproj -c Debug
icacls "bin\Debug" //setintegritylevel Medium //T //C
cd work
..\bin\Debug\net10.0-windows\MpvProbe.exe fetch BV1pB15zkET9 80 auto streams-80.json
..\bin\Debug\net10.0-windows\MpvProbe.exe play  streams-80.json --seconds=8
..\bin\Debug\net10.0-windows\MpvProbe.exe play  streams-80.json --wid --vo=gpu-next --ao=wasapi --seconds=8
..\bin\Debug\net10.0-windows\MpvProbe.exe seek  streams-80.json 300 3000 5000 60
..\bin\Debug\net10.0-windows\MpvProbe.exe seek  streams-80.json --wid --vo=gpu-next --ao=wasapi 300 3000 5000
..\bin\Debug\net10.0-windows\MpvProbe.exe fetchlive 6 0 live2.json
..\bin\Debug\net10.0-windows\MpvProbe.exe play  live2.json --wid --vo=gpu-next --ao=wasapi --seconds=8
..\bin\Debug\net10.0-windows\MpvProbe.exe fetch BV1NGZtBwELa 120 hires hq-120.json
..\bin\Debug\net10.0-windows\MpvProbe.exe play  hq-120.json --wid --vo=gpu-next --ao=wasapi --seconds=8
```

探针其它开关：`--hwdec=no`、`--audio=no`、`--cache=no`、`--log=warn|info|v`、`--log-filter=vo,libplacebo`、`--opt=name=value`。
