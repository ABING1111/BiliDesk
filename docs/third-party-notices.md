# 第三方组件与许可声明（2026-12-19）

BiliDesk 本身以 **GPL-3.0** 发布（见仓库根目录 `LICENSE`）。运行期随程序分发的原生播放组件如下：

## libmpv / mpv

- **组件**：`libmpv-2.dll`（mpv v0.42.0-289-gaf46702b0，FFmpeg N-130314-g0fdbea2f6，client API 2.7，Windows x64）
- **来源**：`https://github.com/zhongfly/mpv-winbuild` Release `2026-12-19-af46702b05`，
  asset `mpv-dev-lgpl-x86_64-20261219-git-af46702b05.7z`
  （SHA-256 `af91fbd64da407caa519c5df7ac045e7306bba08fe71e839b154d835d08012c3`）
- **许可**：LGPL 构建——mpv 为 **LGPLv2.1+**，静态链接以 LGPLv3 配置编译的 FFmpeg；已禁用
  LGPLv2.1+ 不兼容的模块。与 BiliDesk 的 GPL-3.0 兼容。
- **源码获取**：
  - mpv 上游：`https://github.com/mpv-player/mpv`
  - FFmpeg 上游：`https://ffmpeg.org/download.html`（源码仓库 `https://git.ffmpeg.org/ffmpeg.git`）
  - Windows 构建脚本与补丁：`https://github.com/zhongfly/mpv-winbuild`（基于 `https://github.com/shinchiro/mpv-winbuild-cmake`）
- **分发要求**：随 BiliDesk 安装包/便携版分发 `libmpv-2.dll` 时，必须保留 mpv/FFmpeg 的版权与
  许可文本，并提供对应源码的获取方式（可附本文件或上游链接）。`发布.ps1` 会把本文件
  （改名 `THIRD-PARTY-NOTICES.md`）与仓库 `LICENSE` 一并放进三套产物。本仓库不分发 `libmpv-2.dll`
  本体（见 `.gitignore`：`BiliDesk/libmpv/win-x64/libmpv-2.dll` 需在构建前放置）。

## 字体（内置界面字体，`EmbedFonts=true` 时随包）

- 抖音美好体 / HarmonyOS Sans SC：许可见 `BiliDesk/Assets/Fonts/**/LICENSE*`。
- 精简便携版（`-p:EmbedFonts=false`）不嵌入字体，回落到系统字体。

## .NET / WPF / WebView2

- .NET 10 Desktop Runtime：MIT；WebView2：Microsoft 许可条款（由各自 NuGet 包/运行时提供）。
