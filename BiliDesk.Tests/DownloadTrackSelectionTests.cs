using System.Collections.Generic;
using BiliDesk.Helpers;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 下载轨道选择与弹幕/字幕附属文件格式的纯逻辑回归(2026-12-13 参照 BiliSail 增强下载时新增)。
///
/// 这些规则判错的表现都不在编译期暴露:
///   · 默认轨道选错 ⇒ 用户看到 1080P 却下到 360P;
///   · 音质降级选错 ⇒ 选了 192K 却拿 64K, 或干脆下不到音轨;
///   · 弹幕 XML 转义漏了 ⇒ 离线播放时 XML 解析失败, 弹幕全丢;
///   · SRT 时间解析错 ⇒ 字幕整体错位。
/// </summary>
public class DownloadTrackSelectionTests
{
    private static DownloadVideoTrack Track(int qn, string codecs, long bandwidth = 1_000_000) => new()
    {
        Qn = qn,
        Label = qn.ToString(),
        Codecs = codecs,
        CodecLabel = codecs.StartsWith("hev") ? "HEVC" : codecs.StartsWith("avc") ? "AVC" : "AV1",
        Bandwidth = bandwidth,
        Urls = new List<string> { "https://example.invalid/" + qn + codecs }
    };

    [Fact]
    public void 默认轨道按清晰度优先再按编码优先()
    {
        var tracks = new List<DownloadVideoTrack>
        {
            Track(80, "avc1.640032"),
            Track(80, "hev1.2.4.L150", 900_000),
            Track(64, "hev1.2.4.L120")
        };

        var picked = DownloadSelection.PickDefaultTrack(tracks, 80);
        Assert.NotNull(picked);
        Assert.Equal(80, picked!.Qn);
        Assert.Equal("HEVC", picked.CodecLabel);
    }

    [Fact]
    public void 默认轨道在偏好档缺失时取不高于它的最高档()
    {
        var tracks = new List<DownloadVideoTrack>
        {
            Track(120, "hev1.2.4.L150"),
            Track(64, "avc1.64001F")
        };

        Assert.Equal(64, DownloadSelection.PickDefaultTrack(tracks, 112)!.Qn);
    }

    [Fact]
    public void 默认轨道列表为空时返回空()
    {
        Assert.Null(DownloadSelection.PickDefaultTrack(new List<DownloadVideoTrack>(), 80));
        Assert.Null(DownloadSelection.PickDefaultTrack(null, 80));
    }

    [Fact]
    public void 音质精确命中优先()
    {
        var options = new List<DownloadAudioOption>
        {
            new() { Tier = AudioTier.HiRes, Bandwidth = 900_000 },
            new() { Tier = AudioTier.Aac192, Bandwidth = 320_000 },
            new() { Tier = AudioTier.Aac64, Bandwidth = 64_000 }
        };

        Assert.Equal(AudioTier.Aac192, DownloadSelection.PickAudio(options, AudioTier.Aac192)!.Tier);
    }

    [Fact]
    public void 音质缺失时按最高可用降级()
    {
        var options = new List<DownloadAudioOption>
        {
            new() { Tier = AudioTier.Aac132 },
            new() { Tier = AudioTier.Aac64 }
        };

        // 请求 192K 但接口只给 132K/64K ⇒ 取 132K, 不能取 64K 也不能返回空
        Assert.Equal(AudioTier.Aac132, DownloadSelection.PickAudio(options, AudioTier.Aac192)!.Tier);
    }

    [Fact]
    public void 音质自动取最高档()
    {
        var options = new List<DownloadAudioOption>
        {
            new() { Tier = AudioTier.Aac64 },
            new() { Tier = AudioTier.Dolby }
        };

        Assert.Equal(AudioTier.Dolby, DownloadSelection.PickAudio(options, AudioTier.Auto)!.Tier);
        Assert.Null(DownloadSelection.PickAudio(new List<DownloadAudioOption>(), AudioTier.Auto));
    }

    [Fact]
    public void 编码排序为HEVC高于AV1高于AVC()
    {
        Assert.True(DownloadSelection.CodecRank("hev1") > DownloadSelection.CodecRank("av01"));
        Assert.True(DownloadSelection.CodecRank("av01") > DownloadSelection.CodecRank("avc1"));
        Assert.Equal(0, DownloadSelection.CodecRank(null));
        Assert.Equal(0, DownloadSelection.CodecRank(""));
    }

    [Fact]
    public void 质量标签带编码且不留多余空格()
    {
        Assert.Equal("1080P HEVC", DownloadSelection.BuildQualityLabel("1080P", "HEVC"));
        Assert.Equal("1080P", DownloadSelection.BuildQualityLabel("1080P", ""));
        Assert.Equal("HEVC", DownloadSelection.BuildQualityLabel("", "HEVC"));
        Assert.Equal("", DownloadSelection.BuildQualityLabel(null, null));
    }
}

/// <summary>弹幕 XML 往返与转义。</summary>
public class DanmakuXmlTests
{
    [Fact]
    public void 写出再解析保持时间模式与颜色()
    {
        var source = new[]
        {
            new RawDanmaku(1.234, "第一条", 1, 0xFF0000),
            new RawDanmaku(9.5, "顶部弹幕", 5, 0xFFFFFF)
        };

        var parsed = DanmakuXml.Parse(DanmakuXml.Write(source));

        Assert.Equal(2, parsed.Count);
        Assert.Equal(1.234, parsed[0].Time, 3);
        Assert.Equal("第一条", parsed[0].Text);
        Assert.Equal(1, parsed[0].Mode);
        Assert.Equal(0xFF0000u, parsed[0].Color);
        Assert.Equal(5, parsed[1].Mode);
    }

    [Fact]
    public void 特殊字符被转义且能原样读回()
    {
        var text = "<script> & \"引号\" '单引号'";
        var parsed = DanmakuXml.Parse(DanmakuXml.Write(new[] { new RawDanmaku(1, text, 1) }));

        Assert.Single(parsed);
        Assert.Equal(text, parsed[0].Text);
    }

    [Fact]
    public void 坏数据跳过而不是整份失败()
    {
        const string xml = "<i>" +
                           "<d p=\"1.0,1,1,16777215,0,0,0,0\">好的一条</d>" +
                           "<d p=\"坏数据\">坏的</d>" +
                           "<d p=\"2.0,1,1\">字段不够</d>" +
                           "</i>";

        var parsed = DanmakuXml.Parse(xml);
        Assert.Single(parsed);
        Assert.Equal("好的一条", parsed[0].Text);
    }

    [Fact]
    public void 空输入返回空列表()
    {
        Assert.Empty(DanmakuXml.Parse(null));
        Assert.Empty(DanmakuXml.Parse(""));
        Assert.Empty(DanmakuXml.Parse("不是 XML"));
    }

    [Fact]
    public void 解析结果按时间升序()
    {
        var parsed = DanmakuXml.Parse(DanmakuXml.Write(new[]
        {
            new RawDanmaku(5, "后", 1),
            new RawDanmaku(1, "前", 1)
        }));

        Assert.Equal("前", parsed[0].Text);
        Assert.Equal("后", parsed[1].Text);
    }
}

/// <summary>SRT 解析(离线播放读随包字幕)。</summary>
public class SubtitleSrtParseTests
{
    [Fact]
    public void 解析时间轴与多行文本()
    {
        const string srt = "1\r\n00:00:01,234 --> 00:00:03,456\r\n第一行\r\n第二行\r\n\r\n" +
                           "2\r\n00:01:02,000 --> 00:01:04,500\r\n下一句\r\n";

        var cues = SubtitleParser.ParseSrt(srt);

        Assert.Equal(2, cues.Count);
        Assert.Equal(1_234, cues[0].FromMs);
        Assert.Equal(3_456, cues[0].ToMs);
        Assert.Equal("第一行\n第二行", cues[0].Content);
        Assert.Equal(62_000, cues[1].FromMs);
    }

    [Fact]
    public void 容忍点号毫秒与缺序号()
    {
        const string srt = "00:00:00.5 --> 00:00:01.000\n只有时间行\n\n" +
                           "00:00:02,000 --> 00:00:03,000\n第二条\n";

        var cues = SubtitleParser.ParseSrt(srt);

        Assert.Equal(2, cues.Count);
        Assert.Equal(500, cues[0].FromMs);
        Assert.Equal("只有时间行", cues[0].Content);
    }

    [Fact]
    public void 跳过无效区间与空文本()
    {
        const string srt = "1\n00:00:02,000 --> 00:00:01,000\n倒序\n\n" +
                           "2\n00:00:03,000 --> 00:00:04,000\n \n\n" +
                           "3\n00:00:05,000 --> 00:00:06,000\n有效\n";

        var cues = SubtitleParser.ParseSrt(srt);

        Assert.Single(cues);
        Assert.Equal("有效", cues[0].Content);
    }

    [Fact]
    public void 空输入返回空列表()
    {
        Assert.Empty(SubtitleParser.ParseSrt(null));
        Assert.Empty(SubtitleParser.ParseSrt(""));
    }
}
