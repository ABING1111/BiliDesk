<div align="center">

<img src="docs/logo_rounded.png" width="104" alt="BiliDesk 图标">

# BiliDesk

**干净、流畅的哔哩哔哩第三方 Windows 桌面客户端**

*WPF · .NET 10 · LibVLC*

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

- LibVLC 内核，DASH 音视频双流，最高 4K，HEVC 优先选流
- 默认画质可预选（该清晰度不可用时自动降级），线路跟随服务端（默认）或手动指定，免登录 1080P
- 倍速播放：0.25x–4.0x 预设，也可自定义输入任意倍速
- 视频「铺满窗口」与全屏
- 窗口置顶：顶栏图钉一键让播放器浮在其它窗口之上（再点取消，快捷键 <kbd>T</kbd>）
- 小窗播放：缩成置顶的 16:9 小窗浮在其它窗口之上（适合边打游戏边看攻略），按住上边缘可拖动，<kbd>Esc</kbd> 还原
- 上一个 / 下一个视频：顶栏箭头像浏览器一样在刚看过的视频间后退 / 前进（快捷键 <kbd>Alt</kbd>+<kbd>←</kbd> / <kbd>→</kbd>）
- 按住鼠标左键 / 长按 <kbd>→</kbd> 进入倍速播放：期间 <kbd>↑</kbd> / <kbd>↓</kbd> 或鼠标滚轮在 1.5x / 2x / 3x 间循环切档，松手恢复原速；切到的那一档会被记住，下次长按直接从它起步（首次为 2x）
- 听视频模式，把 B 站当播客用
- 短视频本地合流：≤ 1 分钟的视频自动下载 1080P 后合流为 MP4 缓存播放
- 视频下载：可选清晰度（最高 8K，DASH 双流无损合流，不再受 720P 限制），下载前显示保存位置并可更改
- SponsorBlock 跳过赞助片段（默认关闭，需手动开启；数据来自社区众筹标注，可随时撤回）
- 进度条画面预览：鼠标悬停 / 拖动时长条时，气泡里显示指针所指时刻的画面缩略图（B 站雪碧图，秒开不卡顿）
- 信息栏实时人数：视频信息栏发布时间右侧显示「N 人正在看」，约每 30 秒自动刷新（直播 / 本地文件不显示）
- 播完页：视频播完后整页展示「相关推荐」网格（按窗口宽度 2/3/4 列）、UP 主与关注、重播/点赞/投币/收藏/分享，右下角自动连播倒计时胶囊（本地文件只留「已播完 + 重播」）

**弹幕**

- 滚动 / 顶部 / 底部全类型渲染
- 智能屏蔽、彩色开关、显示区域调节
- 外观可调：不透明度 / 字号 / 速度
- 半透明圆角胶囊底衬（默认开启，压在明亮画面上也能看清；可一键关掉恢复纯文字）
- 直播间弹幕实时接收（WebSocket，与点播共用外观 / 过滤设置）
- 直播间发送弹幕（右侧聊天区底部输入，Enter 快速发送；登录后可发，单条 20 字）
- 直播间右侧弹幕列表（胶囊气泡 + 粉丝团 / 房管身份徽章）+ 清晰度切换（杜比 / 4K / 原画 / 蓝光 / 超清 / 高清 / 流畅）
- 直播间主播信息：头像 / 昵称（可进主页）/ 已开播时长 / 看过人数 / 分区

**浏览**

- 扫码登录，历史 / 收藏 / 稍后再看 / 动态 / 消息
- 首页推荐 / 热门 / 影视 / 直播 / 追番，分区浏览与搜索；动态页可按关键词筛选本页动态（标题 / 正文 / UP 名）
- UP 主主页：投稿 / 图文 / 合集和系列分栏，可按关键词搜索 TA 的投稿视频与图文（搜索入口默认收成一枚放大镜方块，点击展开），投稿列表支持按最新发布 / 最多播放 / 最多收藏排序

**个性化**

- 亮色 / 暗色 / 跟随系统三态主题，主题色可自定义
- 界面字体可自定义：系统字体任选（逐项预览），也可导入 .ttf / .otf / .ttc 字体文件，弹幕跟随同一字体
- 快捷键可自定义：设置 → 快捷键，可改绑播放器按键与 F5 刷新，支持清空、冲突检测与一键恢复默认
- 亚克力 / 云母窗口材质
- 托盘常驻，自动检查更新

## 📸 软件预览

<table>
  <tr>
    <td width="50%"><img width="100%" src="docs/preview-home.png" alt="首页推荐"></td>
    <td width="50%"><img width="100%" src="docs/preview-dark.png" alt="深色模式"></td>
  </tr>
  <tr>
    <td align="center"><b>首页推荐</b><br>排行榜 / 热门 / 直播 / 追番</td>
    <td align="center"><b>深色模式</b><br>亮色 / 暗色 / 跟随系统</td>
  </tr>
  <tr>
    <td width="50%"><img width="100%" src="docs/preview-search.png" alt="搜索结果"></td>
    <td width="50%"><img width="100%" src="docs/preview-category.png" alt="分区浏览"></td>
  </tr>
  <tr>
    <td align="center"><b>搜索结果</b><br>视频 / 直播间 / 番剧 / UP主</td>
    <td align="center"><b>分区浏览</b><br>全部分区浮层导航</td>
  </tr>
  <tr>
    <td width="50%"><img width="100%" src="docs/preview-dynamic.png" alt="动态"></td>
    <td width="50%"><img width="100%" src="docs/preview-settings.png" alt="应用设置"></td>
  </tr>
  <tr>
    <td align="center"><b>动态</b><br>关注 UP 动态流</td>
    <td align="center"><b>应用设置</b><br>主题 / 字体 / 快捷键</td>
  </tr>
  <tr>
    <td width="50%"><img width="100%" src="docs/preview-player.png" alt="播放器"></td>
    <td width="50%"><img width="100%" src="docs/preview-live.png" alt="直播间"></td>
  </tr>
  <tr>
    <td align="center"><b>播放器</b><br>弹幕 / 清晰度 / 相关信息</td>
    <td align="center"><b>直播间</b><br>实时弹幕 / 主播信息 / 清晰度</td>
  </tr>
</table>

## ⌨️ 快捷键

| 按键 | 功能 |
| :---: | :--- |
| <kbd>Space</kbd> | 播放 / 暂停 |
| <kbd>←</kbd> <kbd>→</kbd> | 快退 / 快进 5 秒（按住 <kbd>Shift</kbd> 为 30 秒；长按 <kbd>→</kbd> 为倍速播放，默认 2x，会记住上次选的档位） |
| <kbd>↑</kbd> <kbd>↓</kbd> | 音量增减（长按倍速期间改为切换 1.5x / 2x / 3x） |
| <kbd>滚轮</kbd> | 音量增减（长按倍速期间改为切换 1.5x / 2x / 3x） |
| <kbd>M</kbd> | 静音切换 |
| <kbd>F</kbd> | 全屏 |
| <kbd>T</kbd> | 窗口置顶切换 |
| <kbd>D</kbd> | 弹幕开关 |
| <kbd>L</kbd> | 点赞 |
| 长按点赞 | 一键三连（点赞 + 投币 2 枚 + 收藏到默认收藏夹） |
| <kbd>U</kbd> | 打开 UP 主主页 |
| <kbd>Alt</kbd>+<kbd>←</kbd> <kbd>→</kbd> | 上一个 / 下一个视频（浏览器式后退 / 前进） |
| <kbd>Esc</kbd> | 返回上一级：播放器里逐级返回（全屏 → 小窗 → 铺满窗口 → 关闭）；主界面在订阅 / 历史 / 收藏 / 稍后再看 / 离线缓存 / 私信 页回到上一级 |
| <kbd>鼠标侧键</kbd> | 后侧键 = 返回上一页，前侧键 = 前进下一页（浏览器式页面历史，导航页之间也能来回）；返回时优先收起动态详情 / 分区面板 / 内嵌的 UP 主主页 / 番剧详情等内层 |
| <kbd>中键</kbd> | 全局自动滚动：任意可滚动区域点按/按住进入，偏离锚点越远越快；再点一次退出 |
| <kbd>右键</kbd> | 播放器视频区：铺满窗口 / 收起右侧详情栏（再点还原） |
| <kbd>F5</kbd> | 刷新当前页面（首页 / 动态 / 分区 / 我的 / 历史 / 收藏 / 稍后再看 / 缓存 / 消息） |

> 以上为默认按键，可在 **设置 → 快捷键** 中逐项改绑或清空；鼠标手势（中键自动滚动、侧键返回 / 前进、长按左键倍速等）保持固定。

## 📥 下载安装

前往 [**Releases**](https://github.com/ABING1111/BiliDesk/releases/latest) 获取最新版本：

| 发行包 | 说明 |
| :--- | :--- |
| **便携版 zip** | 自包含，解压即用，无需安装 .NET 运行时 |
| **安装器** | 需要 .NET 10 或更高版本的桌面运行时（安装器会自动检测并引导下载；只装了 .NET 11 也可以直接用） |

## 🧰 从源码构建

需要 Windows 10+ 与 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（x64）。

```powershell
git clone https://github.com/ABING1111/BiliDesk.git
cd BiliDesk
dotnet build BiliDesk/BiliDesk.csproj -c Release
```

LibVLC 原生库由 NuGet 包（`VideoLAN.LibVLC.Windows`）自动部署，无需手动安装。
完整发布（便携版 zip + Inno 安装器载荷）运行仓库根目录的 `发布.ps1`。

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
