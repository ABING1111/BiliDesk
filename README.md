<div align="center">

<img src="docs/logo_rounded.png" width="104" alt="BiliDesk 图标">

# BiliDesk

**干净、流畅的哔哩哔哩第三方 Windows 桌面客户端**

*WPF · .NET 10 · libmpv*

<br>

[![Release](https://img.shields.io/github/v/release/ABING1111/BiliDesk?style=flat-square)](https://github.com/ABING1111/BiliDesk/releases/latest)
[![Platform](https://img.shields.io/badge/Windows-10%2B-0078D4?logo=windows11&logoColor=white&style=flat-square)](#-下载安装)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white&style=flat-square)](#-从源码构建)
[![License](https://img.shields.io/github/license/ABING1111/BiliDesk?style=flat-square)](LICENSE)
[![Stars](https://img.shields.io/github/stars/ABING1111/BiliDesk?style=flat-square&label=Stars)](https://github.com/ABING1111/BiliDesk/stargazers)

[下载](https://github.com/ABING1111/BiliDesk/releases/latest) · [特性](#-特性) · [快捷键](#-快捷键) · [构建](#-从源码构建)

</div>

> [!IMPORTANT]
> 非官方、非商业开源软件，与哔哩哔哩官方无任何关联；视频内容与版权归哔哩哔哩及各 UP 主所有。

## ✨ 特性

| 模块 | 能力 |
| :--- | :--- |
| **播放** | libmpv + DASH 双流，最高 4K，免登录 1080P；倍速 0.25x–4.0x；全屏 / 置顶 / 小窗 / 听视频；最高 8K 无损下载；SponsorBlock；进度条预览；播完推荐与自动连播 |
| **弹幕** | 滚动 / 顶部 / 底部渲染，智能屏蔽与外观调节；直播间弹幕实时收发、清晰度切换与主播信息 |
| **浏览** | 扫码登录；历史 / 收藏 / 稍后再看 / 动态 / 消息；推荐 / 热门 / 影视 / 直播 / 追番；UP 主主页多维筛选与排序 |
| **体验** | 亮色 / 暗色 / 跟随系统主题与自定义主题色；界面与弹幕字体自定义；快捷键改绑与冲突检测；亚克力 / 云母材质；托盘常驻与自动更新 |

## ⌨️ 快捷键

| 按键 | 功能 |
| :---: | :--- |
| <kbd>Space</kbd> | 播放 / 暂停 |
| <kbd>←</kbd> <kbd>→</kbd> | 快退 / 快进 5 秒（<kbd>Shift</kbd> 为 30 秒；长按 <kbd>→</kbd> 倍速） |
| <kbd>↑</kbd> <kbd>↓</kbd> / 滚轮 | 音量（倍速期间切换 1.5x / 2x / 3x） |
| <kbd>F</kbd> / <kbd>T</kbd> / <kbd>D</kbd> | 全屏 / 窗口置顶 / 弹幕开关 |
| <kbd>M</kbd> / <kbd>L</kbd> / <kbd>U</kbd> | 静音 / 点赞（长按一键三连）/ UP 主主页 |
| <kbd>Alt</kbd>+<kbd>←</kbd> <kbd>→</kbd> | 上一个 / 下一个视频 |
| <kbd>Esc</kbd> / 鼠标侧键 | 返回上一级（侧键可关闭页面翻页） |
| <kbd>F5</kbd> / 中键 / 右键 | 刷新 / 自动滚动 / 铺满窗口或收起详情栏 |

> 默认按键可在 **设置 → 快捷键** 中逐项改绑或清空。

## 📥 下载安装

从 [**Releases**](https://github.com/ABING1111/BiliDesk/releases/latest) 获取最新版本：

| 发行包 | 说明 |
| :--- | :--- |
| `portable.7z` | 自包含 + 内置字体，解压即用，无需 .NET 运行时 |
| `portable-lite.7z` | 不嵌内置字体，默认微软雅黑，体积小约 12 MB |
| `setup.exe` | 需 .NET 10+ 桌面运行时（自动检测并引导下载），带内置字体 |

> 便携包为 7z（LZMA2），比 zip 小约 19 MB；Windows 11 可直接解压，Windows 10 请用 7-Zip / WinRAR。

## 🧰 从源码构建

需要 Windows 10+ 与 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（x64）。

```powershell
git clone https://github.com/ABING1111/BiliDesk.git
cd BiliDesk
dotnet build BiliDesk/BiliDesk.csproj -c Release
```

播放内核 `libmpv-2.dll` 不入库，构建前需放到 `BiliDesk/libmpv/win-x64/`，缺失会直接报错。当前使用精简 LGPL 构建：[ABING1111/mpv-winbuild-slim](https://github.com/ABING1111/mpv-winbuild-slim)。

完整发布（便携版 + 精简版 + Inno 安装器）运行根目录 `发布.ps1`（需 7-Zip）。

## ⭐ Star History

<a href="https://star-history.com/#ABING1111/BiliDesk&Date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=ABING1111/BiliDesk&type=Date&theme=dark" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=ABING1111/BiliDesk&type=Date" />
    <img alt="Star History Chart" src="https://api.star-history.com/svg?repos=ABING1111/BiliDesk&type=Date" width="100%" />
  </picture>
</a>

## ⚖️ 许可

基于 [GPL-3.0](LICENSE) 协议开源。

第三方组件：libmpv（LGPLv2.1+）与 FFmpeg（LGPLv3）。分发时需随附对应许可文本与源码获取方式，详见 [docs/third-party-notices.md](docs/third-party-notices.md)。
