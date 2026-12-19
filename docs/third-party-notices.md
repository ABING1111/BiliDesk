# 第三方组件与许可声明（2026-12-19）

BiliDesk 本身以 **GPL-3.0** 发布（见仓库根目录 `LICENSE`）。运行期随程序分发的原生播放组件如下：

## libmpv / mpv

- **组件**：`libmpv-2.dll`（自定义精简 LGPL 构建；mpv v0.42.0，git `ec87451370`；FFmpeg git `ba1c5ca57`；client API 2.7；Windows x64）
- **来源**：`https://github.com/ABING1111/mpv-winbuild-slim`（`zhongfly/mpv-winbuild` 的 fork，GitHub Actions 自编，
  裁剪补丁与工作流见该仓库 `slim-libmpv.patch` 与 `.github/workflows/mpv.yml`，提交 `778e6fc`），
  asset `mpv-dev-lgpl-x86_64-20261219-git-ec87451370.7z`
  （SHA-256 `2697B21C64C316A3569FCEA2B0B7653AECB95770AFA43A9D6BE85B2B0893673E`，解压后 `libmpv-2.dll` 55,463,936 字节）
- **精简内容**：仅保留 Windows D3D11 播放路径（libplacebo D3D11 渲染、FFmpeg D3D11VA 硬解、WASAPI、libass
  字幕、curl 网络、LuaJIT 内置脚本选项）；移除 Vulkan/OpenGL/EGL/ANGLE、VapourSynth、libarchive、libbluray、
  SDL2、sixel、zimg、jpeg、JavaScript/MuJS 等可选模块；FFmpeg 禁用全部编码器/封装器/设备与外围库，
  仅保留原生解码器/解封装器/滤镜以及 libopus、libdav1d、OpenSSL。与上游 LGPL 构建相比，`libmpv-2.dll`
  由 103,580,672 字节减至 55,463,936 字节（约 -46%）。
- **许可**：LGPL 构建——mpv 为 **LGPLv2.1+**，静态链接以 LGPLv3 配置编译的 FFmpeg；已禁用
  LGPLv2.1+ 不兼容的模块。与 BiliDesk 的 GPL-3.0 兼容。
- **源码获取**：
  - mpv 上游：`https://github.com/mpv-player/mpv`（本构建 `ec87451370`）
  - FFmpeg 上游：`https://ffmpeg.org/download.html`（源码仓库 `https://git.ffmpeg.org/ffmpeg.git`，本构建 `ba1c5ca57`）
  - Windows 构建脚本与裁剪补丁：`https://github.com/ABING1111/mpv-winbuild-slim`（基于 `https://github.com/zhongfly/mpv-winbuild` 与 `https://github.com/shinchiro/mpv-winbuild-cmake`）
- **分发要求**：随 BiliDesk 安装包/便携版分发 `libmpv-2.dll` 时，必须保留 mpv/FFmpeg 的版权与
  许可文本，并提供对应源码的获取方式（可附本文件或上游链接）。`发布.ps1` 会把本文件
  （改名 `THIRD-PARTY-NOTICES.md`）与仓库 `LICENSE` 一并放进三套产物。本仓库不分发 `libmpv-2.dll`
  本体（见 `.gitignore`：`BiliDesk/libmpv/win-x64/libmpv-2.dll` 需在构建前放置）。

## 字体（内置界面字体，`EmbedFonts=true` 时随包）

- 抖音美好体 / HarmonyOS Sans SC：许可见 `BiliDesk/Assets/Fonts/**/LICENSE*`。
- 精简便携版（`-p:EmbedFonts=false`）不嵌入字体，回落到系统字体。

## .NET / WPF / WebView2

- .NET 10 Desktop Runtime：MIT；WebView2：Microsoft 许可条款（由各自 NuGet 包/运行时提供）。
