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

[下载](https://github.com/ABING1111/BiliDesk/releases/latest) · [功能特性](#-功能特性) · [软件预览](#-软件预览) · [快捷键](#-快捷键) · [从源码构建](#-从源码构建)

</div>

> [!IMPORTANT]
> 本项目为非官方、非商业的开源软件，与哔哩哔哩官方无任何关联；视频内容与版权归哔哩哔哩及各 UP 主所有。

## ✨ 功能特性

**播放**

- libmpv 内核，DASH 双流，最高 4K（HEVC 优先选流），免登录 1080P
- 画质预选（不可用时自动降级），线路跟随服务端或手动指定
- 倍速 0.25x–4.0x 预设，也可自定义任意倍速
- 铺满窗口 / 全屏 / 窗口置顶 / 小窗播放（16:9 置顶浮窗）
- 长按 <kbd>→</kbd> 倍速：<kbd>↑</kbd> <kbd>↓</kbd> 或滚轮在 1.5x / 2x / 3x 间切换，松手恢复
- 上一个 / 下一个视频（<kbd>Alt</kbd>+<kbd>←</kbd> / <kbd>→</kbd>）
- 听视频模式，把 B 站当播客用
- 短视频（≤ 1 分钟）自动下载合流为 MP4 缓存播放
- 视频下载：最高 8K，DASH 双流无损合流，下载前可选保存位置
- SponsorBlock 跳过赞助片段（默认关闭，手动开启）
- 进度条画面预览（雪碧图缩略图）、信息栏实时观看人数
- 播完页：相关推荐网格、UP 主与关注、一键三连、自动连播倒计时

**弹幕**

- 滚动 / 顶部 / 底部渲染，智能屏蔽、彩色开关、显示区域调节
- 外观可调：不透明度 / 字号 / 速度
- 半透明圆角胶囊底衬（可一键关闭）
- 直播间弹幕实时接收（WebSocket，与点播共用设置）
- 直播间发弹幕（登录后，单条 20 字）+ 右侧弹幕列表与身份徽章
- 直播间清晰度切换（杜比 / 4K / 原画 / 蓝光等）与主播信息

**浏览**

- 扫码登录；历史 / 收藏 / 稍后再看 / 动态 / 消息
- 首页推荐 / 热门 / 影视 / 直播 / 追番，分区浏览与搜索
- 动态页可按关键词筛选本页动态
- UP 主主页：投稿 / 图文 / 合集分栏，支持搜索与多维排序

**个性化**

- 亮色 / 暗色 / 跟随系统三态主题，主题色自定义
- 界面字体自定义（系统字体或导入 .ttf / .otf / .ttc），弹幕同字体
- 快捷键可自定义：改绑、冲突检测、一键恢复默认
- 亚克力 / 云母窗口材质
- 托盘常驻，自动检查更新

## 📸 软件预览

<table>
  <tr>
    <td width="50%"><img width="100%" src="docs/preview-home.png" alt="首页推荐"></td>
    <td width="50%"><img width="100%" src="docs/preview-dark.png" alt="深色模式"></td>
  </tr>
  <tr>
    <td align="center"><b>首页推荐</b> · 排行榜 / 热门 / 直播 / 追番</td>
    <td align="center"><b>深色模式</b> · 亮色 / 暗色 / 跟随系统</td>
  </tr>
  <tr>
    <td width="50%"><img width="100%" src="docs/preview-player.png" alt="播放器"></td>
    <td width="50%"><img width="100%" src="docs/preview-live.png" alt="直播间"></td>
  </tr>
  <tr>
    <td align="center"><b>播放器</b> · 弹幕 / 清晰度 / 相关信息</td>
    <td align="center"><b>直播间</b> · 实时弹幕 / 主播信息 / 清晰度</td>
  </tr>
</table>

## ⌨️ 快捷键

| 按键 | 功能 |
| :---: | :--- |
| <kbd>Space</kbd> | 播放 / 暂停 |
| <kbd>←</kbd> <kbd>→</kbd> | 快退 / 快进 5 秒（<kbd>Shift</kbd> 为 30 秒；长按 <kbd>→</kbd> 为倍速） |
| <kbd>↑</kbd> <kbd>↓</kbd> / 滚轮 | 音量增减（倍速期间改为切换 1.5x / 2x / 3x） |
| <kbd>M</kbd> | 静音 |
| <kbd>F</kbd> | 全屏 |
| <kbd>T</kbd> | 窗口置顶 |
| <kbd>D</kbd> | 弹幕开关 |
| <kbd>L</kbd> | 点赞（长按一键三连） |
| <kbd>U</kbd> | 打开 UP 主主页 |
| <kbd>Alt</kbd>+<kbd>←</kbd> <kbd>→</kbd> | 上一个 / 下一个视频 |
| <kbd>Esc</kbd> | 返回上一级（播放器逐级退出 / 主界面回到上一层） |
| 鼠标侧键 | 返回上一级；开启「页面翻页」后也可后退 / 前进页面（可在设置里关闭页面翻页） |
| <kbd>中键</kbd> | 全局自动滚动（再点退出） |
| <kbd>右键</kbd> | 铺满窗口 / 收起右侧详情栏 |
| <kbd>F5</kbd> | 刷新当前页面 |

> 默认按键可在 **设置 → 快捷键** 中逐项改绑或清空；鼠标侧键的返回 / 前进按键与页面翻页开关也在该页配置（中键自动滚动、长按左键倍速保持固定）。

## 📥 下载安装

从 [**Releases**](https://github.com/ABING1111/BiliDesk/releases/latest) 获取最新版本：

| 发行包 | 说明 |
| :--- | :--- |
| **便携版 7z**（`portable.7z`） | 自包含 + 内置界面字体（抖音美好体 / HarmonyOS Sans SC），解压即用，无需安装 .NET 运行时 |
| **精简便携版 7z**（`portable-lite.7z`） | 同便携版但不嵌内置字体，默认使用系统字体（微软雅黑），体积小约 12MB |
| **安装器**（`setup.exe`） | 需 .NET 10+ 桌面运行时（自动检测并引导下载），带内置字体 |

> 便携包采用 7z（LZMA2）格式，比 zip 每包小约 19MB：Windows 11 资源管理器可直接解压；Windows 10 请用 7-Zip / WinRAR 等解压。

## 🧰 从源码构建

需要 Windows 10+ 与 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（x64）。

```powershell
git clone https://github.com/ABING1111/BiliDesk.git
cd BiliDesk
dotnet build BiliDesk/BiliDesk.csproj -c Release
```

播放内核为 libmpv：构建前先把 `libmpv-2.dll` 放到 `BiliDesk/libmpv/win-x64/libmpv-2.dll`（该二进制不入库，见 `.gitignore`），
构建/发布会自动复制到输出目录根目录；**缺失时构建会直接报错**（避免产出没有播放内核、起播即失败的程序）。
当前使用的是自定义精简 LGPL 构建，来自
[ABING1111/mpv-winbuild-slim](https://github.com/ABING1111/mpv-winbuild-slim)（基于 zhongfly/mpv-winbuild + shinchiro/mpv-winbuild-cmake；
mpv v0.42.0 git `ec87451370` + FFmpeg git `ba1c5ca57`，仅保留 D3D11/FFmpeg 解码/字幕/网络，`libmpv-2.dll` 约 52.9 MiB）。
完整发布（完整便携版 7z + 精简便携版 7z + Inno 安装器）运行仓库根目录的 `发布.ps1`（需要 7-Zip 的 `7z.exe`）；精简便携版以 `-p:EmbedFonts=false` 发布（见 `BiliDesk/BiliDesk.csproj`）。

## ⭐ Star History

<a href="https://star-history.com/#ABING1111/BiliDesk&Date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=ABING1111/BiliDesk&type=Date&theme=dark" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=ABING1111/BiliDesk&type=Date" />
    <img alt="Star History Chart" src="https://api.star-history.com/svg?repos=ABING1111/BiliDesk&type=Date" width="100%" />
  </picture>
</a>

## ⚖️ 许可

本项目基于 [GPL-3.0](LICENSE) 协议开源。

第三方组件：libmpv（LGPLv2.1+）与 FFmpeg（LGPLv3 配置）。分发安装包/便携版时必须随附
`libmpv-2.dll` 对应的许可文本与源码获取方式，详见 [docs/third-party-notices.md](docs/third-party-notices.md)。
