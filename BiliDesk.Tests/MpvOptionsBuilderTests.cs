using System;
using System.Collections.Generic;
using System.Linq;
using BiliDesk.Helpers;
using BiliDesk.Services.Playback;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// libmpv 选项/媒体源构造的契约测试。
///
/// 锁住的是"不用真跑 mpv 就能确定"的那部分：
///   · 禁止读用户配置/内置 OSD/键鼠绑定、关 ytdl、带 UA+Referer（阶段 A 实测的必要条件）；
///   · DASH 双流用逐文件的 audio-files（mpv 0.42 里 --audio-file 只是 CLI 别名，API 设不进去）；
///   · 续播位置走 mpv 文件级 start 选项，只有 ≥0.05 秒才写；
///   · 属性观察清单无重复、格式正确。
/// </summary>
public class MpvOptionsBuilderTests
{
    private const string AudioUrl = "https://upos-sz-estgoss.bilivideo.com/upgcxcode/a.m4s?orderid=1,3&uparams=e,gen,og&deadline=1";

    [Fact]
    public void 默认配置_禁用外部干扰并走无窗安全默认()
    {
        var o = MpvOptionsBuilder.BuildOptions(new MpvEngineConfig());

        Assert.Equal("no", o["config"]);
        Assert.Equal("no", o["load-scripts"]);
        Assert.Equal("no", o["osc"]);
        Assert.Equal("no", o["input-default-bindings"]);
        Assert.Equal("no", o["input-vo-keyboard"]);
        Assert.Equal("no", o["terminal"]);
        Assert.Equal("yes", o["idle"]);
        Assert.Equal("no", o["force-window"]);
        Assert.Equal("no", o["ytdl"]);
        Assert.Equal(HttpDefaults.UserAgent, o["user-agent"]);
        Assert.Equal("https://www.bilibili.com/", o["referrer"]);

        Assert.Equal("null", o["vo"]);
        Assert.Equal("auto-safe", o["hwdec"]);
        Assert.Equal("all=no", o["msg-level"]);
        Assert.False(o.ContainsKey("wid"));
        Assert.False(o.ContainsKey("ao"));
        Assert.False(o.ContainsKey("cache"));
        Assert.False(o.ContainsKey("target-colorspace-hint"));
        Assert.False(o.ContainsKey("gpu-api"));
    }

    [Fact]
    public void 有窗口句柄_默认gpu_next并写入十进制wid()
    {
        var o = MpvOptionsBuilder.BuildOptions(new MpvEngineConfig { WindowHandle = new IntPtr(0x1234) });
        Assert.Equal("gpu-next", o["vo"]);
        Assert.Equal("4660", o["wid"]);
    }

    [Fact]
    public void 显式vo与ao覆盖默认且显式vo优先于窗口默认()
    {
        var o1 = MpvOptionsBuilder.BuildOptions(new MpvEngineConfig { Vo = "gpu", Ao = "wasapi" });
        Assert.Equal("gpu", o1["vo"]);
        Assert.Equal("wasapi", o1["ao"]);

        var o2 = MpvOptionsBuilder.BuildOptions(new MpvEngineConfig { WindowHandle = new IntPtr(1), Vo = "gpu" });
        Assert.Equal("gpu", o2["vo"]);
    }

    [Fact]
    public void 硬件解码开关与模式映射()
    {
        Assert.Equal("no", MpvOptionsBuilder.BuildOptions(new MpvEngineConfig { HardwareDecoding = false })["hwdec"]);
        Assert.Equal("no", MpvOptionsBuilder.BuildOptions(new MpvEngineConfig { HardwareDecoding = false, HardwareDecodingMode = "d3d11va" })["hwdec"]);
        Assert.Equal("auto-safe", MpvOptionsBuilder.BuildOptions(new MpvEngineConfig { HardwareDecodingMode = "   " })["hwdec"]);
        Assert.Equal("d3d11va", MpvOptionsBuilder.BuildOptions(new MpvEngineConfig { HardwareDecodingMode = " d3d11va " })["hwdec"]);
    }

    [Fact]
    public void 音量均衡滤镜_参数合法且默认选项不擅自开启()
    {
        // 响度归一化目标/真峰上限/响度范围按 mpv lavfi 语法用冒号分隔
        Assert.Equal("loudnorm=I=-16:TP=-1.5:LRA=11", MpvOptionsBuilder.VolumeNormalizationFilter);
        // 默认配置不主动写 af: 音量均衡由用户在设置页开启后经引擎 SetVolumeNormalization 应用
        Assert.False(MpvOptionsBuilder.BuildOptions(new MpvEngineConfig()).ContainsKey("af"));
        Assert.False(new BiliDesk.Models.AppSettings().VolumeNormalization);
    }

    [Fact]
    public void 关闭缓存时写cache_no()
    {
        var o = MpvOptionsBuilder.BuildOptions(new MpvEngineConfig { EnableCache = false });
        Assert.Equal("no", o["cache"]);
    }

    [Fact]
    public void Hdr提示开启时同时写target_colorspace_hint与gpu_api()
    {
        var o = MpvOptionsBuilder.BuildOptions(new MpvEngineConfig { HdrColorspaceHint = true, WindowHandle = new IntPtr(7) });
        Assert.Equal("yes", o["target-colorspace-hint"]);
        Assert.Equal("d3d11", o["gpu-api"]);
    }

    [Fact]
    public void ExtraOptions最后写入_可覆盖内置项并追加新项()
    {
        var extra = new Dictionary<string, string>
        {
            ["vo"] = "gpu",
            ["demuxer-max-bytes"] = "200MiB",
        };
        var o = MpvOptionsBuilder.BuildOptions(new MpvEngineConfig { ExtraOptions = extra });
        Assert.Equal("gpu", o["vo"]);
        Assert.Equal("200MiB", o["demuxer-max-bytes"]);
        Assert.Equal("no", o["config"]);
    }

    [Theory]
    [InlineData(null, "no")]
    [InlineData("", "no")]
    [InlineData("no", "no")]
    [InlineData("warn", "warn")]
    [InlineData("WARNING", "warn")]
    [InlineData("info", "info")]
    [InlineData("v", "v")]
    [InlineData("verbose", "v")]
    [InlineData("all", "v")]
    [InlineData("debug", "no")]
    [InlineData("xyz", "no")]
    public void 日志级别归一化_未知值一律关闭(string? input, string expected)
    {
        Assert.Equal(expected, MpvOptionsBuilder.NormalizeLogLevel(input));
    }

    [Fact]
    public void 日志级别透传到msg_level()
    {
        Assert.Equal("all=v", MpvOptionsBuilder.BuildOptions(new MpvEngineConfig { LogLevel = "verbose" })["msg-level"]);
        Assert.Equal("all=warn", MpvOptionsBuilder.BuildOptions(new MpvEngineConfig { LogLevel = "warning" })["msg-level"]);
    }

    [Fact]
    public void 逐文件选项_DASH双流带完整audio_files并保留URL里的逗号()
    {
        var source = MpvMediaSource.VodDash("https://cdn.example/video.m4s?x=1,2", AudioUrl);
        var o = MpvOptionsBuilder.BuildPerFileOptions(source, 30.5);
        Assert.Equal(AudioUrl, o["audio-files"]);
        Assert.Equal("30.5", o["start"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.04)]
    [InlineData(-5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void 逐文件选项_不续播时不写start(double start)
    {
        var source = MpvMediaSource.VodDash("https://cdn.example/v.m4s", AudioUrl);
        var o = MpvOptionsBuilder.BuildPerFileOptions(source, start);
        Assert.Equal(AudioUrl, o["audio-files"]);
        Assert.False(o.ContainsKey("start"));
    }

    [Fact]
    public void 逐文件选项_单流直播本地文件不带audio_files()
    {
        foreach (var source in new[]
                 {
                     MpvMediaSource.Progressive("https://cdn.example/muxed.mp4"),
                     MpvMediaSource.Live("https://cdn.example/live.flv", 6),
                     MpvMediaSource.LocalFile(@"C:\cache\short.mp4"),
                 })
        {
            var empty = MpvOptionsBuilder.BuildPerFileOptions(source);
            Assert.Empty(empty);
            var withStart = MpvOptionsBuilder.BuildPerFileOptions(source, 12.25);
            Assert.Single(withStart);
            Assert.Equal("12.25", withStart["start"]);
        }
    }

    [Fact]
    public void 起播属性序列_最后一步先解除暂停再交给loadfile_issue207()
    {
        var source = MpvMediaSource.VodDash("https://v.example/video.m4s", AudioUrl);
        var extra = new Dictionary<string, string> { ["hwdec"] = "auto-safe" };
        var props = MpvOptionsBuilder.BuildLoadProperties(source, 123.5, "https://www.bilibili.com/video/BV1", extra);

        Assert.Equal("options/audio-files", props[0].Name);
        Assert.Equal(AudioUrl, props[0].Value);
        Assert.Equal(("options/start", "123.5"), props[1]);
        Assert.Equal(("referrer", "https://www.bilibili.com/video/BV1"), props[2]);
        Assert.Contains(("options/hwdec", "auto-safe"), props);
        Assert.Equal(("pause", "no"), props[^1]);
        Assert.Single(props, p => p.Name == "pause");
        Assert.DoesNotContain(props, p => p.Name == "options/pause");
    }

    [Fact]
    public void 起播属性序列_单流直播本地文件同样在末尾解除暂停()
    {
        foreach (var source in new[]
                 {
                     MpvMediaSource.Progressive("https://v.example/a.m4s"),
                     MpvMediaSource.Live("https://v.example/live.flv", 1),
                     MpvMediaSource.LocalFile(@"C:\cache\local.mp4"),
                 })
        {
            var props = MpvOptionsBuilder.BuildLoadProperties(source);
            Assert.Equal(("pause", "no"), props[^1]);
            Assert.Equal("none", props[1].Value);
        }
    }

    [Fact]
    public void 媒体源工厂_形态与标记正确()
    {
        var dash = MpvMediaSource.VodDash("https://v/1", "https://a/2");
        Assert.Equal(MpvMediaKind.VodDash, dash.Kind);
        Assert.True(dash.HasSeparateAudio);
        Assert.False(dash.IsLive);
        Assert.Equal("https://v/1", dash.VideoUrl);
        Assert.Equal("https://a/2", dash.AudioUrl);

        var prog = MpvMediaSource.Progressive("https://v/muxed.mp4");
        Assert.Equal(MpvMediaKind.Progressive, prog.Kind);
        Assert.False(prog.HasSeparateAudio);
        Assert.Null(prog.AudioUrl);

        var live = MpvMediaSource.Live("https://v/live.flv", 6);
        Assert.Equal(MpvMediaKind.Live, live.Kind);
        Assert.True(live.IsLive);
        Assert.Equal(6, live.RoomId);

        var local = MpvMediaSource.LocalFile(@"C:\cache\x.mp4");
        Assert.Equal(MpvMediaKind.LocalFile, local.Kind);
        Assert.Equal(@"C:\cache\x.mp4", local.VideoUrl);
    }

    [Fact]
    public void 媒体源工厂_空地址一律拒绝()
    {
        Assert.Throws<ArgumentException>(() => MpvMediaSource.VodDash("", "https://a"));
        Assert.Throws<ArgumentException>(() => MpvMediaSource.VodDash("https://v", null));
        Assert.Throws<ArgumentException>(() => MpvMediaSource.VodDash("https://v", "  "));
        Assert.Throws<ArgumentException>(() => MpvMediaSource.Progressive(" "));
        Assert.Throws<ArgumentException>(() => MpvMediaSource.Live(""));
        Assert.Throws<ArgumentException>(() => MpvMediaSource.LocalFile("  "));
    }

    [Fact]
    public void 观察属性清单_无重复_含关键项且格式不为None()
    {
        var list = MpvOptionsBuilder.ObservedProperties;
        Assert.Equal(list.Count, list.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.All(list, p => Assert.NotEqual(MpvFormat.None, p.Format));

        var map = list.ToDictionary(p => p.Name, p => p.Format);
        Assert.Equal(MpvFormat.Double, map["time-pos"]);
        Assert.Equal(MpvFormat.Double, map["duration"]);
        Assert.Equal(MpvFormat.Flag, map["pause"]);
        Assert.Equal(MpvFormat.Flag, map["paused-for-cache"]);
        Assert.Equal(MpvFormat.Flag, map["eof-reached"]);
        Assert.Equal(MpvFormat.String, map["current-ao"]);
        Assert.Equal(MpvFormat.String, map["aid"]);
        Assert.Equal(MpvFormat.String, map["hwdec-current"]);
        Assert.Equal(MpvFormat.Int64, map["estimated-frame-number"]);
    }

    [Theory]
    [InlineData(0, "eof")]
    [InlineData(2, "stop")]
    [InlineData(3, "quit")]
    [InlineData(4, "error")]
    [InlineData(5, "redirect")]
    [InlineData(-1, "unknown")]
    [InlineData(99, "unknown")]
    public void 文件结束原因描述(int reason, string expected)
    {
        Assert.Equal(expected, MpvEndReason.Describe(reason));
    }

    [Fact]
    public void 文件结束载荷_八个布尔标记只认对应原因()
    {
        var eof = new MpvEndFileInfo(MpvEndReason.Eof, 0, "eof", null);
        Assert.True(eof.IsEof);
        Assert.False(eof.IsError);
        Assert.False(eof.IsStop);

        var err = new MpvEndFileInfo(MpvEndReason.Error, -13, "error", "loading failed");
        Assert.True(err.IsError);
        Assert.False(err.IsEof);
        Assert.Equal("loading failed", err.ErrorText);

        var stop = new MpvEndFileInfo(MpvEndReason.Stop, 0, "stop", null);
        Assert.True(stop.IsStop);
        Assert.False(stop.IsEof);
        Assert.False(stop.IsError);
    }

    [Fact]
    public void 快照默认值_未起播时是安全空态()
    {
        var s = new MpvPlaybackSnapshot();
        Assert.True(double.IsNaN(s.TimePos));
        Assert.True(double.IsNaN(s.Duration));
        Assert.Equal(1, s.Speed);
        Assert.Equal(100, s.Volume);
        Assert.Equal(-1, s.EstimatedFrameNumber);
        Assert.Equal(-1, s.EndReason);
        Assert.False(s.FileLoaded);
        Assert.False(s.FileEnded);
        Assert.Null(s.EndReasonText);
        Assert.Null(s.ErrorText);
    }
}
